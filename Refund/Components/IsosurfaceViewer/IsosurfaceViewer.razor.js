/**
 * IsosurfaceViewer - Client-side WebGL2 isosurface renderer.
 *
 * Loads MRC volumes, generates isosurface meshes via marching cubes (Web Worker),
 * renders with Blinn-Phong shading. Quaternion-based orbit camera with free rotation
 * (no gimbal lock), camera and threshold sync across instances, Euler angle display
 * in cryo-EM convention.
 *
 * 2D mode (XY/XZ/YZ) shows raw orthogonal slices with a contrast range shared by all
 * orientations. View mode and slice position sync with the camera lock; contrast syncs
 * with the threshold lock. All of it persists per map in localStorage.
 *
 * Basis (morph) mode shows mean + Σ z[k]·component[k] for a latent vector z, or under
 * symmetry (operators given) S(z) = m + Σ_g h_g·(Σ_k z[gK + k]·component[k]) for a site-major
 * latent of G·K coordinates. The basis lives in isosurface-basis-worker.js, which composes and
 * contours each state; thresholds are fixed in σ of the mean map inside the mask. There is no
 * occlusion bake in this mode (every vertex is fully lit), so a new state costs only
 * composition, contouring and one buffer upload. Pages drive it from JS without Blazor:
 *
 *   const viewer = createViewer(container, { miniMode: true, storageKey: 'pca3d:<path>' });
 *   const info = await viewer.loadBasis({ meanUrl, componentUrls, maskUrl, operators });
 *   viewer.setLatent([z1, z2, ...]);   // coalesced: latest wins
 *   viewer.setPlane(cx, cy);           // hover plane: m + x·P_x + y·P_y, built once per axis pair
 *   viewer.setCoordinates(x, y);       // a point of it, cheap on every pointer move
 *   viewer.setThreshold(1.5);          // σ of the masked mean
 *   viewer.dispose();
 */

import { fetchMRC } from '../../js/mrc-parser.js';
import {
    createLatestWins, latentKey, normalizeLatent, sigmaToThreshold, thresholdToSigma
} from '../../js/isosurface-basis.js';
import {
    compileShader,
    buildOccupancyTexture,
    BAKE_VERTEX_SHADER,
    BAKE_FRAGMENT_SHADER,
    SH_EVALUATE_GLSL,
    initBakeResources,
    bakeSHCoefficients
} from '../../js/webgl-isosurface-shared.js';

// ── Module-level sync ───────────────────────────────────────────────────────

const _defaultOrientation = [0, 0, 0, 1]; // identity = looking along -Z

const globalCamera = {
    orientation: [..._defaultOrientation],
    distance: 300, panX: 0, panY: 0
};
let globalThreshold = null;
let globalContrast = null; // [lo, hi] in map values, shared by all 2D orientations

// View mode + slice positions travel with the camera lock. Slice positions are in
// Angstroms relative to the box center so maps with different boxes stay aligned.
const globalView = { mode: '3d', slice: { x: 0, y: 0, z: 0 } };

const VIEW_MODES = ['3d', 'xy', 'xz', 'yz'];
const MODE_LABELS = { '3d': '3D', xy: 'XY', xz: 'XZ', yz: 'YZ' };
// n = axis normal to the slice, h/v = in-plane axes shown horizontally/vertically
const SLICE_AXES = {
    xy: { n: 'z', h: 'x', v: 'y' },
    xz: { n: 'y', h: 'x', v: 'z' },
    yz: { n: 'x', h: 'y', v: 'z' }
};
const WHEEL_STEP = 40; // accumulated pixel delta per slice for smooth (trackpad) scrolling

const syncedCameraInstances = new Set();
const syncedThresholdInstances = new Set();
const instances = new Map();

// ── Settings persistence (localStorage) ──────────────────────────────────────

const STORAGE_PREFIX = 'isosurface-viewer:';

function saveSettings(state) {
    if (!state.storageKey) return;
    // Nothing to save while a map or basis loads: its threshold is not known yet, and a record
    // without it would replace the stored one that the load is about to restore.
    if (!state.header || (state.basis && !state.basis.ready)) return;
    try {
        const data = {
            camera: {
                orientation: [...state.camera.orientation],
                distance: state.camera.distance,
                panX: state.camera.panX,
                panY: state.camera.panY
            },
            threshold: state.threshold,
            contrast: state.contrast ? [...state.contrast] : null,
            viewMode: state.viewMode,
            slicePos: { ...state.slicePos },
            cameraSynced: state.cameraSynced,
            isoSynced: state.isoSynced
        };
        if (state.basis && Number.isFinite(state.basis.sigma)) data.thresholdSigma = state.basis.sigma;
        localStorage.setItem(STORAGE_PREFIX + state.storageKey, JSON.stringify(data));
    } catch { /* quota exceeded or unavailable — ignore */ }
}

function loadSettings(storageKey) {
    if (!storageKey) return null;
    try {
        const raw = localStorage.getItem(STORAGE_PREFIX + storageKey);
        if (!raw) return null;
        return JSON.parse(raw);
    } catch { return null; }
}

function scheduleSave(state) {
    clearTimeout(state._saveTimer);
    state._saveTimer = setTimeout(() => saveSettings(state), 500);
}

function broadcastCamera(sourceId, cam) {
    globalCamera.orientation = [...cam.orientation];
    globalCamera.distance = cam.distance;
    globalCamera.panX = cam.panX;
    globalCamera.panY = cam.panY;

    for (const id of syncedCameraInstances) {
        if (id === sourceId) continue;
        const s = instances.get(id);
        if (s) {
            s.camera.orientation = [...globalCamera.orientation];
            s.camera.distance = globalCamera.distance;
            s.camera.panX = globalCamera.panX;
            s.camera.panY = globalCamera.panY;
            requestRender(s);
        }
    }
}

function broadcastThreshold(sourceId, threshold) {
    globalThreshold = threshold;
    for (const id of syncedThresholdInstances) {
        if (id === sourceId) continue;
        const s = instances.get(id);
        // Basis viewers count thresholds in σ of their own mean map, so they never sync
        if (s && s.header && !s.basis) {
            s.threshold = threshold;
            updateThresholdUI(s);
            regenerateMesh(s);
        }
    }
}

function broadcastContrast(sourceId, contrast) {
    globalContrast = [...contrast];
    for (const id of syncedThresholdInstances) {
        if (id === sourceId) continue;
        const s = instances.get(id);
        if (s && s.header) {
            s.contrast = [...contrast];
            updateContrastUI(s);
            if (s.viewMode !== '3d') requestRender(s);
            scheduleSave(s);
        }
    }
}

function broadcastView(sourceId, state) {
    globalView.mode = state.viewMode;
    globalView.slice = { ...state.slicePos };
    for (const id of syncedCameraInstances) {
        if (id === sourceId) continue;
        const s = instances.get(id);
        if (s) {
            applyView(s, globalView.mode, globalView.slice);
            scheduleSave(s);
        }
    }
}

// ── Exported functions ──────────────────────────────────────────────────────

export function initialize(container, dotNetRef, fileUrl, options) {
    const elementId = container.id;
    if (instances.has(elementId)) dispose(elementId);

    const state = createState(elementId, container, dotNetRef, fileUrl, options);
    instances.set(elementId, state);
    if (state.cameraSynced) syncedCameraInstances.add(elementId);
    if (state.isoSynced) syncedThresholdInstances.add(elementId);

    createUI(state);
    setupMouseHandlers(state);
    setupResizeObserver(state);

    if (fileUrl) {
        loadVolume(state);
    }
}

export function loadVolumeByUrl(elementId, url, storageKey) {
    const state = instances.get(elementId);
    if (!state) return;

    if (state.basis) leaveBasisMode(state);
    state.fileUrl = url;
    state.storageKey = storageKey || null;
    state.header = null;
    state.volumeData = null;
    state.mesh = null;
    state._sliceKey = null;
    updateSliceUI(state);
    showLoading(state, 0, 'Loading volume...');
    loadVolume(state);
}

export function dispose(elementId) {
    const state = instances.get(elementId);
    if (!state) return;

    state.disposed = true;
    if (state.abortController) state.abortController.abort();
    if (state.resizeObserver) state.resizeObserver.disconnect();
    if (state.basis) rejectBasisRequests(state, 'Viewer disposed');
    stopWorker(state);
    if (state._onFullscreenChange) {
        document.removeEventListener('fullscreenchange', state._onFullscreenChange);
    }

    const canvas = state.canvas;
    if (canvas) {
        canvas.removeEventListener('mousedown', state._boundMouseDown);
        canvas.removeEventListener('wheel', state._boundWheel);
        canvas.removeEventListener('contextmenu', state._boundContextMenu);
        canvas.removeEventListener('mouseup', state._boundCanvasMouseUp);
        canvas.removeEventListener('click', state._boundCanvasClick);
        canvas.removeEventListener('mousemove', state._boundTooltipMove);
        canvas.removeEventListener('mouseleave', state._boundTooltipLeave);
    }
    document.removeEventListener('mousemove', state._boundMouseMove);
    document.removeEventListener('mouseup', state._boundMouseUp);
    document.removeEventListener('pointerdown', state._boundDocPointerDown, true);
    if (state._tooltipRaf) cancelAnimationFrame(state._tooltipRaf);
    // JS-created viewers free their WebGL context now instead of waiting for GC
    // (browsers cap live contexts at about 16 per page).
    if (state.options.releaseContextOnDispose) state.gl?.getExtension('WEBGL_lose_context')?.loseContext();

    syncedCameraInstances.delete(elementId);
    syncedThresholdInstances.delete(elementId);
    instances.delete(elementId);
}

// ── JS API (pages that drive the viewer without Blazor) ─────────────────────

let jsViewerCounter = 0;
let basisCounter = 0;

/**
 * Create a viewer in `container` and return a handle to it.
 *
 * options: what initialize() takes (miniMode, showEulerAngles, minWidth, minHeight,
 * storageKey: localStorage key for camera, view mode and threshold), plus
 *   syncCamera = true       join the page-wide camera / view-mode lock
 *   syncThreshold = false   join the threshold / contrast lock (single-map mode only)
 *   volumeUrl               load a single map right away (single-map mode)
 *   thresholdSigma          initial basis threshold in σ (else stored, else that of 0.3 × max of the mean)
 *   onBasisProgress(fraction)          while basis maps download
 *   onFrame({ seq, sigma, threshold, vertexCount, hasMesh, hasSlice, timings })    per applied frame
 *   onThresholdChange(sigma)           when the user changes the threshold in the toolbar
 *   onError(error)                     basis load, worker or composition failures
 *
 * Handle: loadVolume(url, storageKey?), loadBasis(spec) → Promise<info>, setLatent(z),
 * setPlane(cx, cy) → Promise<{timings}>, setCoordinates(x, y), setThreshold(sigma),
 * getThreshold() → σ, getBasisInfo() → info, getSlice(source, axis, index) → Promise<slice>,
 * dispose(). See the functions of the same names below.
 */
export function createViewer(container, options = {}) {
    if (!container || typeof container.appendChild !== 'function')
        throw new TypeError('createViewer needs a container element');
    const assignedId = !container.id;
    if (assignedId) container.id = `isosurface-viewer-js-${++jsViewerCounter}`;
    const elementId = container.id;
    const containerStyle = container.getAttribute('style');
    initialize(container, null, options.volumeUrl ?? null, {
        ...options,
        syncThreshold: options.syncThreshold ?? false,
        releaseContextOnDispose: true
    });
    let disposed = false;
    return {
        elementId,
        container,
        loadVolume: (url, storageKey = options.storageKey) => loadVolumeByUrl(elementId, url, storageKey),
        loadBasis: (spec) => loadBasis(elementId, { thresholdSigma: options.thresholdSigma, ...spec }),
        setLatent: (z) => setLatent(elementId, z),
        setPlane: (cx, cy) => setPlane(elementId, cx, cy),
        setCoordinates: (x, y) => setCoordinates(elementId, x, y),
        setThreshold: (sigma) => setThreshold(elementId, sigma),
        getThreshold: () => getThreshold(elementId),
        getBasisInfo: () => getBasisInfo(elementId),
        getSlice: (source, axis, index) => getBasisSlice(elementId, source, axis, index),
        dispose() {
            if (disposed) return;
            disposed = true;
            dispose(elementId);
            container.replaceChildren();
            if (containerStyle === null) container.removeAttribute('style');
            else container.setAttribute('style', containerStyle);
            if (assignedId) container.removeAttribute('id');
        }
    };
}

/**
 * Switch the viewer to basis mode and load a basis. The worker fetches the maps itself
 * (URLs are made absolute here), checks that they share one grid and voxel size, and
 * computes the mean's statistics inside the mask (mask > 0.5) that σ refers to.
 *
 * spec: { meanUrl, componentUrls: string[] (component001 first), maskUrl?: string|null,
 *         operators?: number[G][3][3] | null (symmetry operators, identity first; G > 1 needs cubic maps),
 *         thresholdSigma?: number }
 * Resolves with info: { dims, pixelSize, componentCount (K maps), sites (G), latentCount (G·K),
 *   exact (per site: an exact voxel permutation rather than trilinear), hasMask,
 *   maskedStats {mean,std,rms,min,max,count} (mean map inside the mask: the σ reference),
 *   meanStats {min,max,mean,std} (mean map, whole box),
 *   componentStats [{mean,std,rms,min,max,count}] (each component inside the mask; use
 *   ±3·rms as the default signed window of map-slices.js) }.
 * Rejects with an AbortError when superseded by another loadBasis or by dispose.
 */
export function loadBasis(elementId, spec = {}) {
    const state = instances.get(elementId);
    if (!state) return Promise.reject(new Error(`No isosurface viewer '${elementId}'`));
    const { meanUrl, componentUrls = [], maskUrl = null, thresholdSigma = null, operators = null } = spec;
    if (!meanUrl) return Promise.reject(new TypeError('loadBasis needs meanUrl'));
    if (!Array.isArray(componentUrls)) return Promise.reject(new TypeError('componentUrls must be an array'));
    if (operators != null && !Array.isArray(operators)) return Promise.reject(new TypeError('operators must be an array'));

    enterBasisMode(state);
    const b = state.basis;
    rejectBasisRequests(state, 'Superseded by a new basis');
    b.scheduler.invalidate();
    b.id = ++basisCounter;
    b.ready = false;
    b.info = null;
    b.lastRequestKey = null;
    b.meshKey = null;
    b.sliceKey = null;
    b.firstFrame = false;
    b.plane = null; // a plane belongs to its basis' layout: set one again for this basis (until then, latents)
    if (Number.isFinite(thresholdSigma)) b.requestedSigma = thresholdSigma;

    state.header = null;
    state.mesh = null;
    state.volumeData = null;
    state.basisSlice = null;
    state._sliceKey = null;
    state._pickDirty = false;
    updateSliceUI(state);
    requestRender(state);
    showLoading(state, 0, 'Loading maps...');

    const promise = new Promise((resolve, reject) => { b.pendingLoad = { id: b.id, resolve, reject }; });
    state.worker.postMessage({
        type: 'loadBasis', basisId: b.id,
        meanUrl: absoluteUrl(meanUrl),
        componentUrls: componentUrls.map(absoluteUrl),
        maskUrl: maskUrl ? absoluteUrl(maskUrl) : null,
        operators: operators ? operators.map((h) => Array.from(h, (row) => Array.from(row, Number))) : null
    });
    return promise;
}

/**
 * Show the structure at latent z: mean + Σ z[k]·component[k] for one site, S(z) under
 * symmetry. z has at most latentCount (G·K, site-major) entries (missing = 0), all finite.
 * Cheap to call on every pointer move: at most one composition is in flight, newer calls
 * replace a queued one, and the latest state is always shown in the end. Before the basis
 * has loaded, the last z is kept and shown first.
 */
export function setLatent(elementId, z) {
    const state = instances.get(elementId);
    if (!state) return;
    const b = state.basis;
    if (!b) throw new Error('setLatent needs loadBasis first');
    b.mode = 'latent';
    if (!b.ready) {
        b.pendingZ = normalizeLatent(z, z?.length ?? 0);
        return;
    }
    b.z = normalizeLatent(z, b.info.latentCount, latentNoun(b.info));
    requestBasisFrame(state);
}

/**
 * Set the hover plane: two coefficient vectors (G·K values each, missing = 0) whose maps
 * P_x = Σ_g h_g·(Σ_k cx[gK + k]·V_k) and P_y the worker builds once (at most 2·G rotations),
 * so that setCoordinates(x, y) shows m + x·P_x + y·P_y = S(x·cx + y·cy) at the cost of a
 * two-map sum. Does not change what is shown until setCoordinates. Resolves with the build
 * timings once the worker has the plane; rejects on an error (also reported to onError), or
 * with an AbortError when a new basis replaces it. Callers may ignore the promise.
 */
export function setPlane(elementId, cx, cy) {
    const state = instances.get(elementId);
    if (!state) return Promise.resolve(null);
    const b = state.basis;
    if (!b) throw new Error('setPlane needs loadBasis first');
    const count = b.ready ? b.info.latentCount : Math.max(cx?.length ?? 0, cy?.length ?? 0);
    const plane = {
        id: ++b.planeCounter,
        cx: normalizeLatent(cx, count, b.ready ? latentNoun(b.info) : undefined),
        cy: normalizeLatent(cy, count, b.ready ? latentNoun(b.info) : undefined)
    };
    b.plane = plane;
    // Before the basis loads only the latest plane is ever sent
    if (!b.ready) rejectPlaneRequests(b, 'Superseded by a newer plane', plane.id);
    const promise = new Promise((resolve, reject) => { b.planeWaiters.set(plane.id, { resolve, reject }); });
    promise.catch(() => {}); // ignoring the promise is fine: errors also reach onError
    if (b.ready) {
        sendPlane(state, plane);
        // A queued frame of the previous plane would reach the worker after this plane replaced it
        if (b.scheduler.hasQueued && b.scheduler.queuedPayload?.message?.plane) requestBasisFrame(state);
    }
    return promise;
}

/** Show the point (x, y) of the hover plane (setPlane first). Coalesced like setLatent. */
export function setCoordinates(elementId, x, y) {
    const state = instances.get(elementId);
    if (!state) return;
    const b = state.basis;
    if (!b) throw new Error('setCoordinates needs loadBasis first');
    if (!b.plane) throw new Error('setCoordinates needs setPlane first');
    const cx = Number(x), cy = Number(y);
    if (!Number.isFinite(cx) || !Number.isFinite(cy)) throw new RangeError('Plane coordinates must be finite numbers');
    b.mode = 'plane';
    b.coordinates = { x: cx, y: cy };
    requestBasisFrame(state);
}

/** Set the basis threshold in σ of the mean map inside the mask (re-contours the current state). */
export function setThreshold(elementId, sigma) {
    const state = instances.get(elementId);
    if (!state) return;
    const b = state.basis;
    if (!b) throw new Error('setThreshold takes σ of a basis; call loadBasis first');
    if (!Number.isFinite(sigma)) throw new RangeError('Threshold σ must be a finite number');
    if (!b.ready) {
        b.requestedSigma = sigma;
        return;
    }
    b.sigma = sigma;
    state.threshold = sigmaToThreshold(sigma, b.info.maskedStats);
    updateThresholdUI(state);
    scheduleSave(state);
    requestBasisFrame(state);
}

/** Current basis threshold in σ (null outside basis mode or before the first load). */
export function getThreshold(elementId) {
    const b = instances.get(elementId)?.basis;
    const sigma = b ? (b.ready ? b.sigma : b.requestedSigma) : null;
    return Number.isFinite(sigma) ? sigma : null;
}

function latentNoun(info) {
    return info.sites > 1 ? `latent coordinates (${info.sites} sites × ${info.componentCount} components)` : 'components';
}

function sendPlane(state, plane) {
    const b = state.basis;
    state.worker.postMessage({
        type: 'setPlane', basisId: b.id, planeId: plane.id, cx: Array.from(plane.cx), cy: Array.from(plane.cy)
    });
}

// Settle pending setPlane promises of an older plane or basis.
function rejectPlaneRequests(b, reason, below = Infinity) {
    for (const [id, waiter] of b.planeWaiters) {
        if (id >= below) continue;
        b.planeWaiters.delete(id);
        waiter.reject(reason instanceof Error ? reason : abortError(reason));
    }
}

/** The info loadBasis resolved with, or null while loading / outside basis mode. */
export function getBasisInfo(elementId) {
    const info = instances.get(elementId)?.basis?.info;
    return info ? structuredClone(info) : null;
}

/**
 * One orthogonal slice of a basis map, cut in the worker (the page never holds the maps).
 * source: 'mean' | 'composite' (the latest state the worker composed) | 'mask' | k
 * (0-based component index: 0 = component001). axis: 'xy' | 'xz' | 'yz'. index: slice
 * along the normal axis, default central (n / 2). Resolves with { data: Float32Array,
 * width, height, axis, index, source } in map-slices.js orientation.
 */
export function getBasisSlice(elementId, source, axis = 'xy', index = null) {
    const state = instances.get(elementId);
    const b = state?.basis;
    if (!b?.ready) return Promise.reject(new Error('No basis loaded'));
    const requestId = ++b.sliceCounter;
    return new Promise((resolve, reject) => {
        b.slices.set(requestId, { resolve, reject });
        state.worker.postMessage({ type: 'slice', requestId, basisId: b.id, source, axis, index });
    });
}

// ── Basis (morph) mode ──────────────────────────────────────────────────────

// DC coefficient that makes evaluateSH() return 1 in every direction (fully lit)
const SH_DC = Math.sqrt(4.0 * Math.PI);

function absoluteUrl(url) {
    return new URL(url, document.baseURI).href;
}

function abortError(message) {
    try { return new DOMException(message, 'AbortError'); }
    catch { const e = new Error(message); e.name = 'AbortError'; return e; }
}

// Stop a worker and ignore anything it had already posted (a classic result could otherwise
// still upload its mesh or hide the loading overlay of what replaced it).
function stopWorker(state) {
    if (!state.worker) return;
    state.worker.onmessage = null;
    state.worker.onerror = null;
    state.worker.terminate();
    state.worker = null;
}

function enterBasisMode(state) {
    if (state.basis) return;
    if (state.abortController) state.abortController.abort(); // a single-map load in progress
    stopWorker(state);

    const worker = new Worker(new URL('../../js/isosurface-basis-worker.js', import.meta.url), { type: 'module' });
    const b = {
        id: 0, ready: false, info: null,
        z: new Float64Array(0), pendingZ: null,
        mode: 'latent', plane: null, coordinates: null, planeCounter: 0, planeWaiters: new Map(),
        sigma: NaN, requestedSigma: null,
        scheduler: createLatestWins((seq, request) => worker.postMessage({ type: 'compose', seq, ...request.message })),
        lastRequestKey: null, meshKey: null, sliceKey: null,
        firstFrame: false, pendingLoad: null,
        slices: new Map(), sliceCounter: 0
    };
    state.basis = b;
    state.worker = worker;
    worker.onmessage = (e) => onBasisMessage(state, e.data);
    worker.onerror = (e) => onBasisWorkerError(state, e);

    // σ of this basis' own mean: never part of the threshold / contrast lock. Set without the
    // toggle's handler, which would save settings before the basis has a threshold.
    if (state.isoSynced) state.toolbar.isoLockBtn?.setActive(false, { notify: false });
    state.isoSynced = false;
    syncedThresholdInstances.delete(state.elementId);
    state._meshDirty = false;
    setShArrays(state, false);
    applyBasisToolbar(state);
    applyModeUI(state);
}

function leaveBasisMode(state) {
    if (!state.basis) return;
    rejectBasisRequests(state, 'Viewer left basis mode');
    state.basis.scheduler.invalidate();
    stopWorker(state);
    state.basis = null;
    state.mesh = null;
    state.header = null;
    state.volumeData = null;
    state.basisSlice = null;
    state._sliceKey = null;
    state._pickDirty = false;
    setShArrays(state, true);
    rebuildToolbar(state, document.fullscreenElement === state.container ? false : undefined);
}

// Settle every pending loadBasis and getBasisSlice promise: with an AbortError for a reason
// string, or with the given Error.
function rejectBasisRequests(state, reason) {
    const b = state.basis;
    if (!b) return;
    const error = () => (reason instanceof Error ? reason : abortError(reason));
    if (b.pendingLoad) {
        const pending = b.pendingLoad;
        b.pendingLoad = null;
        pending.reject(error());
    }
    for (const pending of b.slices.values()) pending.reject(error());
    b.slices.clear();
    rejectPlaneRequests(b, error());
}

// Per-vertex SH arrays off: the generic attribute values from setConstantSH apply instead,
// so no SH buffer is filled per frame and nothing is baked.
function setShArrays(state, enabled) {
    const gl = state.gl;
    if (!gl || !state.vao) return;
    gl.bindVertexArray(state.vao);
    for (const location of [2, 3, 4]) {
        if (enabled) gl.enableVertexAttribArray(location);
        else gl.disableVertexAttribArray(location);
    }
    gl.bindVertexArray(null);
}

function setConstantSH(gl) {
    gl.vertexAttrib4f(2, SH_DC, 0, 0, 0);
    gl.vertexAttrib4f(3, 0, 0, 0, 0);
    gl.vertexAttrib1f(4, 0);
}

function applyBasisToolbar(state) {
    const t = state.toolbar;
    const title = 'Threshold in standard deviations (σ) of the mean map inside the mask';
    if (t.isoLockBtn) t.isoLockBtn.style.display = 'none';
    if (t.slider) t.slider.title = title;
    if (t.threshInput) {
        t.threshInput.step = '0.1';
        t.threshInput.title = title;
    }
}

// Copy what fits of a latent vector into `count` coordinates (a carried-over or early z).
function fitLatent(z, count) {
    const out = new Float64Array(count);
    if (z) out.set(z.length > count ? z.subarray(0, count) : z);
    return out;
}

function applyBasisLoaded(state, msg) {
    const b = state.basis;
    const sites = msg.sites ?? 1;
    const info = {
        dims: { ...msg.dims },
        pixelSize: { ...msg.pixelSize },
        componentCount: msg.componentCount,
        sites,
        latentCount: msg.latentCount ?? sites * msg.componentCount,
        exact: msg.exact ?? [true],
        hasMask: msg.hasMask,
        maskedStats: msg.maskedStats,
        meanStats: msg.meanStats,
        componentStats: msg.componentStats
    };
    b.info = info;
    if (b.pendingZ && b.pendingZ.length > info.latentCount)
        console.warn(`Latent vector has ${b.pendingZ.length} coordinates; the basis has ${info.latentCount} ${latentNoun(info)}`);
    b.z = fitLatent(b.pendingZ ?? b.z, info.latentCount);
    b.pendingZ = null;
    // A plane set while this basis loaded is built now.
    if (b.plane) {
        if (b.plane.cx.length > info.latentCount)
            console.warn(`Plane coefficients have ${b.plane.cx.length} coordinates; the basis has ${info.latentCount} ${latentNoun(info)}`);
        b.plane = { id: b.plane.id, cx: fitLatent(b.plane.cx, info.latentCount), cy: fitLatent(b.plane.cy, info.latentCount) };
        sendPlane(state, b.plane);
    } else if (b.mode === 'plane') {
        b.mode = 'latent';
    }

    state.header = { basis: true, dimensions: { ...info.dims }, pixelSize: { ...info.pixelSize } };
    state.dims = { ...info.dims };
    state.pixelSize = { ...info.pixelSize };
    state.stats = { ...info.meanStats }; // slider and 2D contrast ranges follow the mean map

    const defaultSigma = thresholdToSigma(0.3 * info.meanStats.max, info.maskedStats);
    const saved = restoreSettings(state, state.stats, sigmaToThreshold(defaultSigma, info.maskedStats));
    // Explicit > stored > this viewer's previous basis > default
    let sigma = b.requestedSigma;
    if (!Number.isFinite(sigma) && Number.isFinite(saved?.thresholdSigma)) sigma = saved.thresholdSigma;
    if (!Number.isFinite(sigma) && Number.isFinite(b.sigma)) sigma = b.sigma;
    if (!Number.isFinite(sigma)) sigma = defaultSigma;
    b.requestedSigma = null;
    b.sigma = sigma;
    state.threshold = sigmaToThreshold(sigma, info.maskedStats);

    updateThresholdUI(state);
    updateContrastUI(state);
    if (state.cameraSynced) {
        broadcastCamera(state.elementId, state.camera);
        broadcastView(state.elementId, state);
    }
    updateSliceUI(state);

    b.ready = true;
    showLoading(state, 0.92, state.viewMode === '3d' ? 'Generating surface...' : 'Composing map...');
    requestBasisFrame(state);

    if (b.pendingLoad?.id === b.id) {
        const pending = b.pendingLoad;
        b.pendingLoad = null;
        pending.resolve(structuredClone(info));
    }
}

// Ask for what the current view shows: the mesh in 3D, the displayed slice of the composite in
// 2D (one slice per state, not a copy of the whole composite).
function requestBasisFrame(state) {
    const b = state.basis;
    if (!b || !b.ready || state.disposed) return;
    const plane = b.mode === 'plane' && b.plane && b.coordinates
        ? { id: b.plane.id, x: b.coordinates.x, y: b.coordinates.y } : null;
    const zKey = plane ? `plane:${plane.id}:${plane.x},${plane.y}` : `z:${latentKey(b.z)}`;
    const want3d = state.viewMode === '3d';
    const meshKey = `${zKey}|${b.sigma}`;
    const wantSlice = want3d ? null
        : { axis: state.viewMode, index: sliceIndex(state, SLICE_AXES[state.viewMode].n) };
    const sliceKey = wantSlice ? `${zKey}|${wantSlice.axis}:${wantSlice.index}` : null;
    const requestKey = want3d ? `mesh:${meshKey}` : `slice:${sliceKey}`;
    if (requestKey === b.lastRequestKey) return; // queued, in flight or shown already
    b.lastRequestKey = requestKey;
    // Already on screen, and nothing in flight that could replace it
    if (!b.scheduler.busy && (want3d ? b.meshKey === meshKey : b.sliceKey === sliceKey)) return;
    b.scheduler.submit({
        message: {
            basisId: b.id, ...(plane ? { plane } : { z: Array.from(b.z) }), sigma: b.sigma,
            wantMesh: want3d, wantSlice
        },
        zKey, meshKey, sliceKey
    });
}

function setBasisThresholdFromUI(state, value, commit) {
    const b = state.basis;
    if (!b?.ready) return;
    b.sigma = thresholdToSigma(value, b.info.maskedStats);
    state.threshold = value;
    requestBasisFrame(state);
    if (commit) state.options.onThresholdChange?.(b.sigma);
}

function onBasisMessage(state, msg) {
    const b = state.basis;
    if (!b || state.disposed) return;
    switch (msg.type) {
        case 'basisProgress':
            if (msg.basisId !== b.id || b.ready) return;
            showLoading(state, 0.9 * msg.fraction, 'Downloading maps...');
            state.options.onBasisProgress?.(msg.fraction);
            return;
        case 'basisLoaded':
            if (msg.basisId === b.id) applyBasisLoaded(state, msg);
            return;
        case 'basisError':
            if (msg.basisId === b.id) failBasisLoad(state, new Error(msg.message));
            return;
        case 'composed': {
            const request = b.scheduler.settle(msg.seq);
            if (request && msg.basisId === b.id) applyBasisFrame(state, msg, request);
            return;
        }
        case 'composeError': {
            const request = b.scheduler.settle(msg.seq);
            if (request && msg.basisId === b.id) {
                b.lastRequestKey = null; // let the next change retry
                reportBasisError(state, new Error(msg.message));
            }
            return;
        }
        case 'planeReady':
        case 'planeError': {
            if (msg.basisId !== b.id) return;
            const waiter = b.planeWaiters.get(msg.planeId);
            b.planeWaiters.delete(msg.planeId);
            // Older planes the worker has replaced resolve too: their maps were built
            if (msg.type === 'planeReady') waiter?.resolve({ planeId: msg.planeId, timings: msg.timings });
            else {
                const error = new Error(msg.message);
                waiter?.reject(error);
                if (b.plane?.id === msg.planeId) reportBasisError(state, error);
            }
            return;
        }
        case 'slice':
        case 'sliceError': {
            const pending = b.slices.get(msg.requestId);
            if (!pending) return;
            b.slices.delete(msg.requestId);
            if (msg.type === 'slice') {
                pending.resolve({
                    data: msg.data, width: msg.width, height: msg.height,
                    axis: msg.axis, index: msg.index, source: msg.source
                });
            } else {
                pending.reject(new Error(msg.message));
            }
            return;
        }
        default:
            return;
    }
}

function applyBasisFrame(state, msg, request) {
    const b = state.basis;
    if (msg.positions) {
        uploadBasisMesh(state, msg.positions, msg.normals, msg.vertexCount);
        b.meshKey = request.meshKey;
    }
    if (msg.slice) {
        state.basisSlice = { ...msg.slice, key: `${msg.slice.axis}:${msg.slice.index}` };
        state._sliceKey = null;
        b.sliceKey = request.sliceKey;
        if (state._hoverPos) updateSliceReadout(state, state._hoverPos.x, state._hoverPos.y);
    }
    if (!b.firstFrame) {
        b.firstFrame = true;
        hideLoading(state);
    }
    requestRender(state);
    state.options.onFrame?.({
        seq: msg.seq, sigma: msg.sigma, threshold: msg.threshold, vertexCount: msg.vertexCount,
        hasMesh: !!msg.positions, hasSlice: !!msg.slice, timings: msg.timings
    });
}

// Positions and normals arrive with spare capacity; upload only the used part.
// No SH buffer: setShArrays(state, false) supplies constant, fully lit SH.
function uploadBasisMesh(state, positions, normals, vertexCount) {
    const gl = state.gl;
    if (!gl) return;
    const n = vertexCount * 3;
    gl.bindBuffer(gl.ARRAY_BUFFER, state.posBuffer);
    gl.bufferData(gl.ARRAY_BUFFER, positions.subarray(0, n), gl.DYNAMIC_DRAW);
    gl.bindBuffer(gl.ARRAY_BUFFER, state.normBuffer);
    gl.bufferData(gl.ARRAY_BUFFER, normals.subarray(0, n), gl.DYNAMIC_DRAW);
    gl.bindBuffer(gl.ARRAY_BUFFER, null);
    state.mesh = { vertexCount };
    state._pickDirty = true;
}

function failBasisLoad(state, error) {
    const b = state.basis;
    showLoading(state, 0, 'Error: ' + error.message);
    if (b?.pendingLoad) {
        const pending = b.pendingLoad;
        b.pendingLoad = null;
        pending.reject(error);
    }
    reportBasisError(state, error);
}

function reportBasisError(state, error) {
    console.error('Isosurface basis:', error);
    // Before the first frame the overlay still says what it was waiting for; say why it stopped.
    if (state.basis?.ready && !state.basis.firstFrame) showLoading(state, 0, 'Error: ' + error.message);
    state.options.onError?.(error);
}

function onBasisWorkerError(state, event) {
    const b = state.basis;
    if (!b || state.disposed) return;
    event.preventDefault?.();
    b.scheduler.abandon();
    b.lastRequestKey = null;
    const error = new Error(event.message || 'Basis worker failed');
    // Requests in flight get no reply from a failed worker
    rejectBasisRequests(state, error);
    if (!b.ready) failBasisLoad(state, error);
    else reportBasisError(state, error);
}

// ── State factory ───────────────────────────────────────────────────────────

function createState(elementId, container, dotNetRef, fileUrl, options) {
    return {
        elementId, dotNetRef, container, fileUrl,
        storageKey: options?.storageKey || null,

        // MRC
        header: null, volumeData: null, basisSlice: null,
        stats: { min: 0, max: 1, mean: 0, std: 1 },
        dims: { x: 0, y: 0, z: 0 },
        pixelSize: { x: 1, y: 1, z: 1 },

        // Mesh
        threshold: 0,
        mesh: null,
        _meshDirty: false, // threshold changed while in 2D; regenerate on return to 3D

        // 2D slices
        viewMode: globalView.mode,
        slicePos: { ...globalView.slice },
        contrast: null,
        sliceProgram: null, sliceVAO: null, sliceTex: null, sliceUniforms: {},
        _sliceKey: null,
        _sliceRect: null, // CSS-pixel rect of the drawn slice, for hover readout
        _wheelAccum: 0,
        sliceNav: null,

        // WebGL
        gl: null, canvas: null, program: null,
        vao: null, posBuffer: null, normBuffer: null, shBuffer: null,
        uniforms: {},
        surfaceColor: [1.0, 1.0, 1.0],

        // Pick (position readback)
        pickFBO: null, pickColorRB: null, pickPosTex: null, pickDepthRB: null,
        _pickSize: { w: 0, h: 0 },
        _hasFloatColorBuffer: false,
        _tooltip: null, _tooltipRaf: null,

        // SH bake (GPU)
        bakeProgram: null, bakeVAO: null, transformFeedback: null,
        bakeUniforms: {}, occTexture: null,

        // Camera (quaternion-based, Angstrom units)
        camera: {
            orientation: [...globalCamera.orientation],
            distance: globalCamera.distance,
            panX: globalCamera.panX,
            panY: globalCamera.panY
        },
        cameraSynced: options?.syncCamera ?? true,
        isoSynced: options?.syncThreshold ?? true,

        // Worker
        worker: null,

        // Basis (morph) mode: null, or see enterBasisMode
        basis: null,
        _pickDirty: false, // basis mode renders the pick pass only when the tooltip reads it
        disposed: false,

        // UI
        toolbar: {},
        loadingOverlay: null,

        // Interaction
        _isDragging: false,
        _dragButton: -1,
        _dragShift: false,
        _lastMouse: { x: 0, y: 0 },
        _arcballStart: [0, 0, 1],
        _arcballOrientation: [0, 0, 0, 1],

        // Cleanup
        abortController: null,
        resizeObserver: null,
        _renderQueued: false,
        _boundMouseDown: null, _boundMouseMove: null, _boundMouseUp: null,
        _boundWheel: null, _boundContextMenu: null,
        _boundTooltipMove: null, _boundTooltipLeave: null,

        options: {
            minWidth: options?.minWidth || 400,
            minHeight: options?.minHeight || 400,
            showEulerAngles: options?.showEulerAngles ?? true,
            miniMode: options?.miniMode ?? false,
            releaseContextOnDispose: options?.releaseContextOnDispose ?? false,
            // Basis mode callbacks (JS API only)
            onBasisProgress: typeof options?.onBasisProgress === 'function' ? options.onBasisProgress : null,
            onFrame: typeof options?.onFrame === 'function' ? options.onFrame : null,
            onThresholdChange: typeof options?.onThresholdChange === 'function' ? options.onThresholdChange : null,
            onError: typeof options?.onError === 'function' ? options.onError : null
        }
    };
}

// ── UI Creation ─────────────────────────────────────────────────────────────

function createUI(state) {
    const c = state.container;
    c.innerHTML = '';
    c.style.display = 'flex';
    c.style.flexDirection = 'column';
    c.style.overflow = 'hidden';
    c.style.background = 'var(--colorNeutralBackground1)';
    c.style.userSelect = 'none';

    const toolbar = createToolbar(state);
    c.appendChild(toolbar);

    // Canvas container — theme-aware background shows through transparent WebGL
    const canvasContainer = document.createElement('div');
    canvasContainer.style.cssText = 'flex:1; min-width:0; min-height:0; position:relative; overflow:hidden; background:var(--colorNeutralBackground1);';
    c.appendChild(canvasContainer);

    // 2D readout strip below the canvas: a layout row, so it never covers the slice
    state.sliceStatus = createSliceStatus();
    c.appendChild(state.sliceStatus.root);

    const canvas = document.createElement('canvas');
    // Drawing-buffer dimensions must never contribute to the flex item's intrinsic size.
    canvas.style.cssText = 'position:absolute; inset:0; width:100%; height:100%; display:block;';
    canvasContainer.appendChild(canvas);
    state.canvas = canvas;

    const tooltip = document.createElement('div');
    tooltip.style.cssText = `
        position: absolute; pointer-events: none; display: none;
        background: var(--colorNeutralBackground1); border: 1px solid var(--colorNeutralStroke1);
        border-radius: 4px; padding: 4px 8px; font-size: 11px; font-family: monospace;
        color: var(--colorNeutralForeground1); white-space: nowrap; z-index: 10;
        box-shadow: var(--shadow4); line-height: 1.4;
    `;
    canvasContainer.appendChild(tooltip);
    state._tooltip = tooltip;

    state.sliceNav = createSliceNav(state);
    canvasContainer.appendChild(state.sliceNav.root);

    initWebGL(state);

    state.loadingOverlay = createLoadingOverlay();
    c.appendChild(state.loadingOverlay.root);

    setupFullscreenListener(state);
    applyModeUI(state);
}

function createSliceStatus() {
    const root = document.createElement('div');
    root.style.cssText = `
        display: none; flex-wrap: wrap; column-gap: 14px; row-gap: 0; flex-shrink: 0;
        padding: 2px 8px; font-size: 10.5px; line-height: 1.5; font-family: monospace;
        color: var(--colorNeutralForeground2); background: var(--colorNeutralBackground1);
        border-top: 1px solid var(--colorNeutralStroke2);
    `;
    for (const type of ['click', 'mousedown', 'mouseup']) {
        root.addEventListener(type, (e) => e.stopPropagation());
    }
    // Fixed minimum widths keep wrapping (and thus the strip height) stable as values change
    const makeItem = (label, minCh) => {
        const item = document.createElement('span');
        item.style.cssText = `white-space: pre; min-width: ${minCh}ch;`;
        const l = document.createElement('span');
        l.textContent = label + ' ';
        l.style.color = 'var(--colorNeutralForeground3)';
        const v = document.createElement('span');
        item.append(l, v);
        root.appendChild(item);
        return v;
    };
    // voxel + value fit on one line even in mini viewers (~240 px); Å wraps below there
    const voxel = makeItem('voxel', 19);
    const value = makeItem('value', 13);
    const angstrom = makeItem('Å', 24);
    const clear = () => { voxel.textContent = '–'; angstrom.textContent = '–'; value.textContent = '–'; };
    clear();
    return { root, voxel, angstrom, value, clear };
}

// Top-left overlay in 2D mode: ‹ Z 64 / 127 ›
function createSliceNav(state) {
    const root = document.createElement('div');
    root.style.cssText = `
        position: absolute; top: 6px; left: 6px; display: none; align-items: center; gap: 2px;
        padding: 1px; z-index: 5; border-radius: 4px;
        background: rgb(from var(--colorNeutralBackground1) r g b / 80%);
        border: 1px solid var(--colorNeutralStroke1);
        font-size: 11px; font-family: monospace; color: var(--colorNeutralForeground1);
    `;
    for (const type of ['click', 'mousedown', 'mouseup', 'dblclick', 'contextmenu']) {
        root.addEventListener(type, (e) => e.stopPropagation());
    }
    root.addEventListener('wheel', (e) => state._boundWheel?.(e), { passive: false });

    const makeChevron = (dir) => {
        const btn = document.createElement('button');
        btn.title = dir < 0 ? 'Previous slice' : 'Next slice';
        btn.style.cssText = `
            width: 20px; height: 20px; padding: 0; border: none; border-radius: 3px; cursor: pointer;
            background: transparent; color: inherit; display: flex; align-items: center; justify-content: center;
        `;
        btn.innerHTML = dir < 0
            ? '<svg width="10" height="10" viewBox="0 0 10 10"><path d="M6.5 1.5 L3 5 L6.5 8.5" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"/></svg>'
            : '<svg width="10" height="10" viewBox="0 0 10 10"><path d="M3.5 1.5 L7 5 L3.5 8.5" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"/></svg>';
        btn.addEventListener('click', () => stepSlice(state, dir));
        return btn;
    };

    const prev = makeChevron(-1);
    const next = makeChevron(1);
    const label = document.createElement('span');
    label.style.cssText = 'padding: 0 2px; white-space: pre; text-align: center;';
    root.append(prev, label, next);
    return { root, prev, next, label };
}

function createToolbar(state, miniOverride) {
    const mini = miniOverride !== undefined ? miniOverride : state.options.miniMode;

    const toolbar = document.createElement('div');
    toolbar.style.cssText = mini
        ? `display: flex; align-items: center; gap: 4px; padding: 3px 6px;
           background: var(--colorNeutralBackground1); box-shadow: var(--shadow4); flex-shrink: 0;`
        : `display: flex; flex-wrap: wrap; align-items: flex-end; gap: 8px 16px; padding: 6px 12px;
           background: var(--colorNeutralBackground1); box-shadow: var(--shadow4); flex-shrink: 0;`;

    // Stop clicks/mousedowns on toolbar from propagating to parent components
    toolbar.addEventListener('click', (e) => e.stopPropagation());
    toolbar.addEventListener('mousedown', (e) => e.stopPropagation());

    // ── Threshold slider ──
    const slider = document.createElement('input');
    slider.type = 'range';
    slider.min = '0';
    slider.max = '100';
    slider.value = '30';
    slider.style.cssText = mini
        ? 'flex:1; min-width:24px; height:4px; cursor:pointer; accent-color:var(--colorBrandBackground);'
        : 'width:60px; height:4px; cursor:pointer; accent-color:var(--colorBrandBackground);';

    // ── Threshold number input (full mode only) ──
    let threshInput = null;
    if (!mini) {
        threshInput = document.createElement('input');
        threshInput.type = 'number';
        threshInput.step = '0.001';
        threshInput.value = '0';
        threshInput.style.cssText = 'width:72px; height:24px; font-size:11px; font-family:monospace; border:1px solid var(--colorNeutralStroke1); border-radius:4px; padding:0 4px; text-align:right; background:var(--colorNeutralBackground1); color:var(--colorNeutralForeground1);';
    }

    // Slider drag → update display only (basis mode re-contours live: requests coalesce)
    slider.addEventListener('input', () => {
        const pct = parseFloat(slider.value) / 100;
        const val = state.stats.min + pct * (state.stats.max - state.stats.min);
        state.threshold = val;
        if (state.basis) setBasisThresholdFromUI(state, val, false);
        if (threshInput) threshInput.value = thresholdDisplayValue(state);
    });

    // Slider release → regenerate mesh + broadcast + save
    slider.addEventListener('change', () => {
        const pct = parseFloat(slider.value) / 100;
        state.threshold = state.stats.min + pct * (state.stats.max - state.stats.min);
        if (state.basis) setBasisThresholdFromUI(state, state.threshold, true);
        if (threshInput) threshInput.value = thresholdDisplayValue(state);
        if (state.header) regenerateMesh(state);
        if (state.isoSynced) broadcastThreshold(state.elementId, state.threshold);
        scheduleSave(state);
    });

    // Number input → regenerate + broadcast + save (full mode only). Basis mode: σ.
    if (threshInput) {
        threshInput.addEventListener('change', () => {
            let val = parseFloat(threshInput.value);
            if (isNaN(val)) return;
            if (state.basis) {
                if (!state.basis.info) return;
                val = sigmaToThreshold(val, state.basis.info.maskedStats);
                setBasisThresholdFromUI(state, val, true);
            }
            state.threshold = val;
            threshInput.value = thresholdDisplayValue(state);
            const range = state.stats.max - state.stats.min;
            if (range > 0) {
                slider.value = ((val - state.stats.min) / range) * 100;
            }
            if (state.header) regenerateMesh(state);
            if (state.isoSynced) broadcastThreshold(state.elementId, state.threshold);
            scheduleSave(state);
        });
    }

    // ── Contrast range (2D mode) ──
    const contrastFromFractions = (lo, hi) => {
        const range = state.stats.max - state.stats.min;
        return [state.stats.min + lo * range, state.stats.min + hi * range];
    };
    const contrastSlider = createRangeSlider(mini, {
        onInput: (lo, hi) => {
            if (!state.header) return;
            setContrast(state, contrastFromFractions(lo, hi), false);
        },
        onCommit: (lo, hi) => {
            if (!state.header) return;
            setContrast(state, contrastFromFractions(lo, hi), true);
        },
        onReset: () => {
            if (!state.header) return;
            setContrast(state, defaultContrast(state.stats), true);
        }
    });

    let contrastLoInput = null, contrastHiInput = null;
    if (!mini) {
        const makeInput = (title) => {
            const input = document.createElement('input');
            input.type = 'number';
            input.step = '0.001';
            input.title = title;
            input.style.cssText = threshInput.style.cssText;
            return input;
        };
        contrastLoInput = makeInput('Black level');
        contrastHiInput = makeInput('White level');
        const onInputChange = () => {
            if (!state.header || !state.contrast) return;
            let lo = parseFloat(contrastLoInput.value);
            let hi = parseFloat(contrastHiInput.value);
            if (isNaN(lo)) lo = state.contrast[0];
            if (isNaN(hi)) hi = state.contrast[1];
            if (lo > hi) [lo, hi] = [hi, lo];
            setContrast(state, [lo, hi], true);
        };
        contrastLoInput.addEventListener('change', onInputChange);
        contrastHiInput.addEventListener('change', onInputChange);
    }

    // ── Threshold / contrast lock ──
    const isoLockBtn = createLockToggle(state.isoSynced, (active) => {
        state.isoSynced = active;
        if (active) {
            syncedThresholdInstances.add(state.elementId);
            if (globalThreshold !== null && state.header) {
                state.threshold = globalThreshold;
                updateThresholdUI(state);
                regenerateMesh(state);
            }
            if (globalContrast !== null && state.header) {
                state.contrast = [...globalContrast];
                updateContrastUI(state);
                requestRender(state);
            }
        } else {
            syncedThresholdInstances.delete(state.elementId);
        }
        scheduleSave(state);
    });
    isoLockBtn.title = 'Sync threshold and contrast across viewers';

    // ── Camera / view lock ──
    const camLockBtn = createLockToggle(state.cameraSynced, (active) => {
        state.cameraSynced = active;
        if (active) {
            syncedCameraInstances.add(state.elementId);
            state.camera.orientation = [...globalCamera.orientation];
            state.camera.distance = globalCamera.distance;
            state.camera.panX = globalCamera.panX;
            state.camera.panY = globalCamera.panY;
            applyView(state, globalView.mode, globalView.slice);
            requestRender(state);
        } else {
            syncedCameraInstances.delete(state.elementId);
        }
        scheduleSave(state);
    });
    camLockBtn.title = 'Sync camera, view mode and slice across viewers';

    // ── View mode (3D / XY / XZ / YZ) ──
    const modeBtn = createModeButton(state);

    // ── Fullscreen button (shared by both modes) ──
    const fullscreenBtn = document.createElement('button');
    fullscreenBtn.textContent = '\u26F6';
    fullscreenBtn.title = 'Toggle fullscreen';
    fullscreenBtn.style.cssText = `
        width: 24px; height: 24px; font-size: 14px; line-height: 1;
        border: 1px solid var(--colorNeutralStroke1);
        border-radius: 4px; cursor: pointer; background: var(--colorNeutralBackground1);
        color: var(--colorNeutralForeground1); display: flex; align-items: center; justify-content: center;
        padding: 0;
    `;
    fullscreenBtn.addEventListener('click', () => toggleFullscreen(state));

    state.toolbar = {};
    state.toolbar.slider = slider;
    state.toolbar.threshInput = threshInput;
    state.toolbar.contrastSlider = contrastSlider;
    state.toolbar.contrastLoInput = contrastLoInput;
    state.toolbar.contrastHiInput = contrastHiInput;
    state.toolbar.isoLockBtn = isoLockBtn;
    state.toolbar.camLockBtn = camLockBtn;
    state.toolbar.fullscreenBtn = fullscreenBtn;
    state.toolbar.modeBtn = modeBtn;

    if (mini) {
        // Mini mode: mode + slider + iso lock + cam lock + fullscreen — flat, no groups/labels
        toolbar.append(modeBtn.root, slider, contrastSlider.root, isoLockBtn, camLockBtn, fullscreenBtn);
    } else {
        // Full mode: grouped layout with all controls
        const threshGroup = createToolbarGroup('Threshold');
        state.toolbar.threshLabel = threshGroup.firstChild;
        const threshRow = document.createElement('div');
        threshRow.style.cssText = 'display:flex; gap:6px; align-items:center;';
        threshRow.append(slider, threshInput, contrastSlider.root, contrastLoInput, contrastHiInput, isoLockBtn);
        threshGroup.appendChild(threshRow);
        toolbar.appendChild(threshGroup);

        toolbar.appendChild(createSeparator());

        const viewGroup = createToolbarGroup('View');
        const viewRow = document.createElement('div');
        viewRow.style.cssText = 'display:flex; gap:6px; align-items:center;';

        let eulerDisplay = null;
        if (state.options.showEulerAngles) {
            eulerDisplay = document.createElement('span');
            eulerDisplay.style.cssText = 'font-size:10px; font-family:monospace; color:var(--colorNeutralForeground3); white-space:nowrap;';
            eulerDisplay.textContent = '0.0, 0.0, 0.0';
        }

        const resetBtn = document.createElement('button');
        resetBtn.innerHTML = '&#x21bb;';
        resetBtn.title = 'Reset camera';
        resetBtn.style.cssText = `
            width: 24px; height: 24px; font-size: 14px; line-height: 1;
            border: 1px solid var(--colorNeutralStroke1);
            border-radius: 4px; cursor: pointer; background: var(--colorNeutralBackground1);
            color: var(--colorNeutralForeground1); display: flex; align-items: center; justify-content: center;
            padding: 0;
        `;
        resetBtn.addEventListener('click', () => {
            if (state.viewMode !== '3d') {
                setSlicePosition(state, SLICE_AXES[state.viewMode].n, 0);
                return;
            }
            resetCamera(state);
            if (state.cameraSynced) broadcastCamera(state.elementId, state.camera);
            scheduleSave(state);
            requestRender(state);
        });

        viewRow.appendChild(modeBtn.root);
        if (eulerDisplay) viewRow.appendChild(eulerDisplay);
        viewRow.append(camLockBtn, resetBtn, fullscreenBtn);
        viewGroup.appendChild(viewRow);
        toolbar.appendChild(viewGroup);

        state.toolbar.eulerDisplay = eulerDisplay;
        state.toolbar.resetBtn = resetBtn;
    }

    if (state.basis) applyBasisToolbar(state);
    return toolbar;
}

function createLockToggle(initialActive, onToggle) {
    const btn = document.createElement('button');
    let active = initialActive;

    function applyStyle() {
        btn.innerHTML = active ? '&#x1F512;' : '&#x1F513;';
        if (active) {
            btn.style.background = 'var(--colorBrandBackground)';
            btn.style.color = 'var(--colorNeutralForegroundOnBrand)';
            btn.style.borderColor = 'var(--colorBrandBackground)';
        } else {
            btn.style.background = 'var(--colorNeutralBackground1)';
            btn.style.color = 'var(--colorNeutralForeground1)';
            btn.style.borderColor = 'var(--colorNeutralStroke1)';
        }
    }

    btn.style.cssText = `
        width: 24px; height: 24px; font-size: 12px; line-height: 1;
        border: 1px solid; border-radius: 4px; cursor: pointer;
        display: flex; align-items: center; justify-content: center; padding: 0;
    `;
    applyStyle();

    btn.addEventListener('click', () => {
        active = !active;
        applyStyle();
        onToggle(active);
    });

    // notify: false only restyles; the caller updates the state the handler would.
    btn.setActive = (value, { notify = true } = {}) => {
        active = value;
        applyStyle();
        if (notify) onToggle(active);
    };

    return btn;
}

// Overloaded button: shows the current mode with a south-east corner marker; clicking
// opens a flyout with the other modes.
function createModeButton(state) {
    const root = document.createElement('div');
    root.style.cssText = 'position:relative; flex-shrink:0;';

    const btnStyle = `
        position: relative; min-width: 30px; height: 24px; padding: 0 7px; box-sizing: border-box;
        font-size: 11px; font-weight: 600; line-height: 1; letter-spacing: 0.3px;
        border: 1px solid var(--colorNeutralStroke1); border-radius: 4px; cursor: pointer;
        background: var(--colorNeutralBackground1); color: var(--colorNeutralForeground1);
        display: flex; align-items: center; justify-content: center;
    `;

    const btn = document.createElement('button');
    btn.title = 'View mode: 3D isosurface or 2D slices';
    btn.style.cssText = btnStyle;
    const label = document.createElement('span');
    const corner = document.createElement('span');
    corner.style.cssText = `
        position: absolute; right: 2px; bottom: 2px; width: 0; height: 0; pointer-events: none;
        border-style: solid; border-width: 0 0 5px 5px;
        border-color: transparent transparent currentColor transparent; opacity: 0.6;
    `;
    btn.append(label, corner);

    const flyout = document.createElement('div');
    flyout.style.cssText = `
        position: absolute; top: calc(100% + 4px); left: 0; display: none; gap: 2px; padding: 2px;
        background: var(--colorNeutralBackground1); border: 1px solid var(--colorNeutralStroke1);
        border-radius: 5px; box-shadow: var(--shadow8); z-index: 200;
    `;

    let open = false;
    const close = () => { open = false; flyout.style.display = 'none'; };
    const show = () => {
        flyout.innerHTML = '';
        for (const mode of VIEW_MODES) {
            if (mode === state.viewMode) continue;
            const opt = document.createElement('button');
            opt.textContent = MODE_LABELS[mode];
            opt.title = mode === '3d' ? 'Isosurface' : `${MODE_LABELS[mode]} slices`;
            opt.style.cssText = btnStyle;
            opt.addEventListener('click', () => {
                close();
                setViewMode(state, mode);
            });
            flyout.appendChild(opt);
        }
        open = true;
        flyout.style.display = 'flex';
    };

    btn.addEventListener('click', () => (open ? close() : show()));
    root.addEventListener('keydown', (e) => { if (e.key === 'Escape') close(); });
    root.append(btn, flyout);

    return {
        root,
        isOpen: () => open,
        close,
        setMode: (mode) => {
            label.textContent = MODE_LABELS[mode];
            const is2D = mode !== '3d';
            btn.style.background = is2D ? 'var(--colorBrandBackground)' : 'var(--colorNeutralBackground1)';
            btn.style.color = is2D ? 'var(--colorNeutralForegroundOnBrand)' : 'var(--colorNeutralForeground1)';
            btn.style.borderColor = is2D ? 'var(--colorBrandBackground)' : 'var(--colorNeutralStroke1)';
            if (open) show();
        }
    };
}

// Two-thumb range slider. Fractions in [0, 1]. Drag a thumb to move one end, drag the
// filled span to move the window, double-click to reset.
function createRangeSlider(mini, { onInput, onCommit, onReset }) {
    const THUMB = 12, HALF = THUMB / 2;
    const root = document.createElement('div');
    root.style.cssText = (mini ? 'flex:1; min-width:24px;' : 'width:100px; flex-shrink:0;') +
        ' position:relative; height:14px; cursor:pointer; touch-action:none;';
    root.title = 'Contrast range (drag the span to shift, double-click to reset)';

    const track = document.createElement('div');
    track.style.cssText = `position:absolute; left:${HALF}px; right:${HALF}px; top:5px; height:4px; border-radius:2px; background:var(--colorNeutralStroke1);`;
    const fill = document.createElement('div');
    fill.style.cssText = 'position:absolute; top:5px; height:4px; background:var(--colorBrandBackground);';
    const makeThumb = () => {
        const t = document.createElement('div');
        t.style.cssText = `
            position:absolute; top:1px; width:${THUMB}px; height:${THUMB}px; margin-left:-${HALF}px;
            box-sizing:border-box; border-radius:50%; background:var(--colorBrandBackground);
            border:2px solid var(--colorNeutralBackground1); box-shadow:0 0 0 1px var(--colorBrandBackground);
        `;
        return t;
    };
    const thumbLo = makeThumb();
    const thumbHi = makeThumb();
    root.append(track, fill, thumbLo, thumbHi);

    let lo = 0, hi = 1;
    const pos = (f) => `calc(${HALF}px + ${f} * (100% - ${THUMB}px))`;
    const layout = () => {
        thumbLo.style.left = pos(lo);
        thumbHi.style.left = pos(hi);
        fill.style.left = pos(lo);
        fill.style.width = `calc(${hi - lo} * (100% - ${THUMB}px))`;
    };
    layout();

    const clamp01 = (v) => Math.min(1, Math.max(0, v));
    let drag = null; // { kind: 'lo'|'hi'|'span', startF, startLo, startHi }

    const fractionAt = (clientX) => {
        const rect = root.getBoundingClientRect();
        const usable = rect.width - THUMB;
        return usable > 0 ? clamp01((clientX - rect.left - HALF) / usable) : 0;
    };

    root.addEventListener('pointerdown', (e) => {
        if (e.button !== 0) return;
        e.preventDefault();
        e.stopPropagation();
        const f = fractionAt(e.clientX);
        const rect = root.getBoundingClientRect();
        const pxPerUnit = Math.max(1, rect.width - THUMB);
        const dLo = Math.abs(f - lo) * pxPerUnit;
        const dHi = Math.abs(f - hi) * pxPerUnit;

        let kind;
        if (dLo <= HALF + 2 || dHi <= HALF + 2) kind = dLo < dHi || (dLo === dHi && f < lo) ? 'lo' : 'hi';
        else if (f > lo && f < hi) kind = 'span';
        else kind = f < lo ? 'lo' : 'hi';

        drag = { kind, startF: f, startLo: lo, startHi: hi };
        root.setPointerCapture(e.pointerId);
        if (kind !== 'span') move(f);
    });

    const move = (f) => {
        if (drag.kind === 'lo') lo = Math.min(f, hi);
        else if (drag.kind === 'hi') hi = Math.max(f, lo);
        else {
            const width = drag.startHi - drag.startLo;
            const newLo = Math.min(1 - width, Math.max(0, drag.startLo + f - drag.startF));
            lo = newLo;
            hi = newLo + width;
        }
        layout();
        onInput(lo, hi);
    };

    root.addEventListener('pointermove', (e) => {
        if (!drag) return;
        move(fractionAt(e.clientX));
    });
    const end = (e) => {
        if (!drag) return;
        drag = null;
        if (root.hasPointerCapture(e.pointerId)) root.releasePointerCapture(e.pointerId);
        onCommit(lo, hi);
    };
    root.addEventListener('pointerup', end);
    root.addEventListener('pointercancel', end);
    root.addEventListener('dblclick', (e) => { e.stopPropagation(); onReset(); });

    return {
        root,
        set: (newLo, newHi) => {
            lo = clamp01(newLo);
            hi = Math.max(lo, clamp01(newHi));
            layout();
        }
    };
}

// ── View mode / slice / contrast state ─────────────────────────────────────

function applyModeUI(state) {
    const t = state.toolbar;
    const is2D = state.viewMode !== '3d';
    if (t.slider) t.slider.style.display = is2D ? 'none' : '';
    if (t.threshInput) t.threshInput.style.display = is2D ? 'none' : '';
    if (t.contrastSlider) t.contrastSlider.root.style.display = is2D ? '' : 'none';
    if (t.contrastLoInput) t.contrastLoInput.style.display = is2D ? '' : 'none';
    if (t.contrastHiInput) t.contrastHiInput.style.display = is2D ? '' : 'none';
    if (t.threshLabel) {
        t.threshLabel.textContent = is2D ? 'Contrast' : 'Threshold';
        if (state.basis && !is2D) {
            // The header is uppercased; keep σ lowercase (Σ would read as a sum)
            const sigma = document.createElement('span');
            sigma.style.textTransform = 'none';
            sigma.textContent = ' (σ)';
            t.threshLabel.appendChild(sigma);
        }
    }
    if (t.eulerDisplay) t.eulerDisplay.style.display = is2D ? 'none' : '';
    if (t.resetBtn) t.resetBtn.title = is2D ? 'Center slice' : 'Reset camera';
    if (t.modeBtn) t.modeBtn.setMode(state.viewMode);
    if (state.sliceStatus) {
        state.sliceStatus.root.style.display = is2D ? 'flex' : 'none';
        state.sliceStatus.clear();
    }
    updateSliceUI(state);
}

function applyView(state, mode, slice) {
    const prevMode = state.viewMode;
    state.viewMode = mode;
    state.slicePos = { ...slice };
    if (prevMode !== mode) {
        applyModeUI(state);
        if (state._tooltip) state._tooltip.style.display = 'none';
        // Basis mode: 3D needs the current mesh, 2D the displayed slice of the composite
        if (state.basis) requestBasisFrame(state);
        else if (mode === '3d' && state._meshDirty) regenerateMesh(state);
    } else {
        updateSliceUI(state);
        if (state.basis) requestBasisFrame(state); // a synced viewer moved the slice
    }
    requestRender(state);
}

function setViewMode(state, mode) {
    if (mode === state.viewMode) return;
    applyView(state, mode, state.slicePos);
    if (state.cameraSynced) broadcastView(state.elementId, state);
    scheduleSave(state);
}

function sliceIndex(state, axis) {
    const n = state.dims[axis];
    if (!n) return 0;
    const i = Math.round(state.slicePos[axis] / state.pixelSize[axis] + n * 0.5);
    return Math.min(n - 1, Math.max(0, i));
}

function setSlicePosition(state, axis, posA) {
    state.slicePos = { ...state.slicePos, [axis]: posA };
    updateSliceUI(state);
    if (state.basis) requestBasisFrame(state); // the worker cuts each displayed slice
    if (state._hoverPos) updateSliceReadout(state, state._hoverPos.x, state._hoverPos.y);
    requestRender(state);
    if (state.cameraSynced) broadcastView(state.elementId, state);
    scheduleSave(state);
}

function stepSlice(state, delta) {
    if (state.viewMode === '3d' || !state.header) return;
    const axis = SLICE_AXES[state.viewMode].n;
    const n = state.dims[axis];
    const current = sliceIndex(state, axis);
    const next = Math.min(n - 1, Math.max(0, current + delta));
    if (next === current) return;
    setSlicePosition(state, axis, (next - n * 0.5) * state.pixelSize[axis]);
}

function updateSliceUI(state) {
    const nav = state.sliceNav;
    if (!nav) return;
    if (state.viewMode === '3d' || !state.header) {
        nav.root.style.display = 'none';
        return;
    }
    const axis = SLICE_AXES[state.viewMode].n;
    const n = state.dims[axis];
    const i = sliceIndex(state, axis);
    nav.root.style.display = 'flex';
    // Displayed coordinates are 1-based (1..n); internal indices stay 0-based. Figure-space padding keeps width stable.
    nav.label.textContent = `${axis.toUpperCase()} ${String(i + 1).padStart(String(n).length, ' ')} / ${n}`;
    nav.label.title = `${((i - n * 0.5) * state.pixelSize[axis]).toFixed(1)} Å from box center`;
    nav.prev.disabled = i <= 0;
    nav.next.disabled = i >= n - 1;
    nav.prev.style.opacity = i <= 0 ? '0.35' : '1';
    nav.next.style.opacity = i >= n - 1 ? '0.35' : '1';
}

function defaultContrast(stats) {
    let lo = Math.max(stats.min, stats.mean - 3 * stats.std);
    let hi = Math.min(stats.max, stats.mean + 3 * stats.std);
    if (!(hi > lo)) { lo = stats.min; hi = stats.max; }
    return [lo, hi];
}

function setContrast(state, contrast, commit) {
    state.contrast = [...contrast];
    updateContrastUI(state);
    requestRender(state);
    if (state.isoSynced) broadcastContrast(state.elementId, state.contrast);
    if (commit) scheduleSave(state);
}

function updateContrastUI(state) {
    const t = state.toolbar;
    if (!state.contrast || !t.contrastSlider) return;
    const range = state.stats.max - state.stats.min;
    if (range > 0) {
        t.contrastSlider.set(
            (state.contrast[0] - state.stats.min) / range,
            (state.contrast[1] - state.stats.min) / range);
    }
    if (t.contrastLoInput) t.contrastLoInput.value = formatThresholdValue(state.contrast[0]);
    if (t.contrastHiInput) t.contrastHiInput.value = formatThresholdValue(state.contrast[1]);
}

function createToolbarGroup(label) {
    const group = document.createElement('div');
    group.style.cssText = 'display:flex; flex-direction:column;';
    const header = document.createElement('span');
    header.textContent = label;
    header.style.cssText = 'font-size:10px; color:var(--colorNeutralForeground3); text-transform:uppercase; letter-spacing:0.5px; margin-bottom:2px;';
    group.appendChild(header);
    return group;
}

function createSeparator() {
    const sep = document.createElement('div');
    sep.style.cssText = 'width:1px; height:36px; background:var(--colorNeutralStroke1); align-self:center;';
    return sep;
}

function createLoadingOverlay() {
    const root = document.createElement('div');
    root.style.cssText = `
        position:absolute; top:0; left:0; width:100%; height:100%;
        display:flex; flex-direction:column; align-items:center; justify-content:center;
        background:rgb(from var(--colorNeutralBackground1) r g b / 85%); z-index:100; pointer-events:none;
        transition: opacity 0.3s;
    `;
    const text = document.createElement('div');
    text.style.cssText = 'font-size:13px; color:var(--colorNeutralForeground3); margin-bottom:8px;';
    text.textContent = 'Loading...';
    const barOuter = document.createElement('div');
    barOuter.style.cssText = 'width:200px; height:4px; background:var(--colorNeutralStroke1); border-radius:2px; overflow:hidden;';
    const barInner = document.createElement('div');
    barInner.style.cssText = 'width:0%; height:100%; background:var(--colorBrandBackground); transition:width 0.15s;';
    barOuter.appendChild(barInner);
    root.append(text, barOuter);
    root.style.display = 'none';
    return { root, text, barInner };
}

function showLoading(state, pct, msg) {
    const ol = state.loadingOverlay;
    ol.root.style.display = 'flex';
    ol.root.style.opacity = '1';
    ol.text.textContent = msg || 'Loading...';
    ol.barInner.style.width = `${Math.round(pct * 100)}%`;
}

function hideLoading(state) {
    const ol = state.loadingOverlay;
    ol.root.style.opacity = '0';
    setTimeout(() => { ol.root.style.display = 'none'; }, 300);
}

// ── WebGL Setup ─────────────────────────────────────────────────────────────

const VERTEX_SHADER = `#version 300 es
precision highp float;

layout(location = 0) in vec3 aPosition;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec4 aSH_A;
layout(location = 3) in vec4 aSH_B;
layout(location = 4) in float aSH_C;

uniform mat4 uModelViewProjection;
uniform mat4 uModelView;
uniform mat3 uNormalMatrix;
uniform vec3 uLightDir;
uniform float uModelExtent;

out vec3 vNormal;
out vec3 vPosition;
out vec3 vModelPosition;
out float vVis0;
out float vVis1;
out float vVis2;
out float vAmbientVis;
out float vSky;

${SH_EVALUATE_GLSL}

void main() {
    vec4 viewPos = uModelView * vec4(aPosition, 1.0);
    vPosition = viewPos.xyz;
    vNormal = uNormalMatrix * aNormal;
    vModelPosition = aPosition;

    mat3 viewToModel = transpose(uNormalMatrix);
    vec3 N_model = normalize(aNormal);
    vec3 L0_model = normalize(viewToModel * normalize(uLightDir));
    vec3 L1_model = normalize(viewToModel * normalize(vec3(-0.7, 0.5, 0.4)));
    vec3 L2_model = normalize(viewToModel * normalize(vec3(0.3, -0.2, -0.8)));

    vVis0 = evaluateSH(L0_model, aSH_A, aSH_B, aSH_C);
    vVis1 = evaluateSH(L1_model, aSH_A, aSH_B, aSH_C);
    vVis2 = evaluateSH(L2_model, aSH_A, aSH_B, aSH_C);
    vAmbientVis = evaluateSH(N_model, aSH_A, aSH_B, aSH_C);

    vSky = clamp(viewPos.y / uModelExtent * 0.5 + 0.5, 0.0, 1.0);
    gl_Position = uModelViewProjection * vec4(aPosition, 1.0);
}
`;

const FRAGMENT_SHADER = `#version 300 es
precision highp float;

in vec3 vNormal;
in vec3 vPosition;
in vec3 vModelPosition;
in float vVis0;
in float vVis1;
in float vVis2;
in float vAmbientVis;
in float vSky;

uniform vec3 uColor;
uniform vec3 uLightDir;

layout(location = 0) out vec4 fragColor;
layout(location = 1) out vec4 fragPosition;

void main() {
    vec3 V = normalize(-vPosition);
    vec3 N = normalize(vNormal);
    if (dot(N, V) < 0.0) N = -N;

    float diff0 = max(dot(N, normalize(uLightDir)), 0.0);
    float diff1 = max(dot(N, normalize(vec3(-0.7, 0.5, 0.4))), 0.0);
    float diff2 = max(dot(N, normalize(vec3(0.3, -0.2, -0.8))), 0.0);

    float ambientLevel = mix(0.15, 0.35, vSky) * 0.9 + 0.1;

    vec3 color = uColor * ambientLevel * vAmbientVis
               + uColor * 0.65 * diff0 * vVis0
               + uColor * 0.20 * diff1 * vVis1
               + uColor * 0.40 * diff2 * vVis2;

    fragColor = vec4(color, 1.0);
    fragPosition = vec4(vModelPosition, 1.0);
}
`;

function initWebGL(state) {
    const gl = state.canvas.getContext('webgl2', { antialias: true, alpha: true, premultipliedAlpha: true });
    if (!gl) { console.error('WebGL2 not supported'); return; }
    state.gl = gl;

    gl.enable(gl.DEPTH_TEST);
    gl.disable(gl.CULL_FACE);
    gl.clearColor(0, 0, 0, 0); // transparent — CSS background shows through

    state._hasFloatColorBuffer = !!gl.getExtension('EXT_color_buffer_float');

    const vs = compileShader(gl, gl.VERTEX_SHADER, VERTEX_SHADER);
    const fs = compileShader(gl, gl.FRAGMENT_SHADER, FRAGMENT_SHADER);
    const program = gl.createProgram();
    gl.attachShader(program, vs);
    gl.attachShader(program, fs);
    gl.linkProgram(program);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS)) {
        console.error('Shader link error:', gl.getProgramInfoLog(program));
        return;
    }
    state.program = program;

    state.uniforms = {
        modelViewProjection: gl.getUniformLocation(program, 'uModelViewProjection'),
        modelView: gl.getUniformLocation(program, 'uModelView'),
        normalMatrix: gl.getUniformLocation(program, 'uNormalMatrix'),
        color: gl.getUniformLocation(program, 'uColor'),
        lightDir: gl.getUniformLocation(program, 'uLightDir'),
        modelExtent: gl.getUniformLocation(program, 'uModelExtent')
    };

    state.vao = gl.createVertexArray();
    gl.bindVertexArray(state.vao);

    state.posBuffer = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, state.posBuffer);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 3, gl.FLOAT, false, 0, 0);

    state.normBuffer = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, state.normBuffer);
    gl.enableVertexAttribArray(1);
    gl.vertexAttribPointer(1, 3, gl.FLOAT, false, 0, 0);

    state.shBuffer = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, state.shBuffer);
    gl.enableVertexAttribArray(2);
    gl.vertexAttribPointer(2, 4, gl.FLOAT, false, 36, 0);   // SH_A at offset 0
    gl.enableVertexAttribArray(3);
    gl.vertexAttribPointer(3, 4, gl.FLOAT, false, 36, 16);  // SH_B at offset 16
    gl.enableVertexAttribArray(4);
    gl.vertexAttribPointer(4, 1, gl.FLOAT, false, 36, 32);  // SH_C at offset 32

    gl.bindVertexArray(null);
    resizeCanvas(state);
    setupPickFBO(state);

    initBakeProgram(state);
    initSliceProgram(state);
}

// compileShader, buildOccupancyTexture, BAKE shaders, initBakeResources,
// bakeSHCoefficients — all imported from webgl-isosurface-shared.js

function initBakeProgram(state) {
    const gl = state.gl;
    if (!gl) return;
    const res = initBakeResources(gl, state.posBuffer, state.normBuffer);
    if (!res) return;
    state.bakeProgram = res.program;
    state.bakeUniforms = res.uniforms;
    state.bakeVAO = res.vao;
    state.transformFeedback = res.transformFeedback;
}

// ── 2D slice rendering ──────────────────────────────────────────────────────

const SLICE_VERTEX_SHADER = `#version 300 es
precision highp float;
layout(location = 0) in vec2 aCorner; // unit quad, (0,0) = bottom-left
uniform vec4 uRect;                   // x0, y0, x1, y1 in NDC
out vec2 vUV;
void main() {
    vUV = aCorner;
    gl_Position = vec4(mix(uRect.xy, uRect.zw, aCorner), 0.0, 1.0);
}
`;

const SLICE_FRAGMENT_SHADER = `#version 300 es
precision highp float;
uniform highp sampler2D uSlice;
uniform vec2 uContrast; // black, white
in vec2 vUV;
layout(location = 0) out vec4 fragColor;

// Catmull-Rom weights for taps at -1, 0, +1, +2 relative to floor(p)
vec4 cubicWeights(float f) {
    return vec4(
        f * (-0.5 + f * (1.0 - 0.5 * f)),
        1.0 + f * f * (-2.5 + 1.5 * f),
        f * (0.5 + f * (2.0 - 1.5 * f)),
        f * f * (-0.5 + 0.5 * f));
}

// Manual bicubic: R32F is not hardware-filterable in WebGL2 without an extension
float sampleBicubic(vec2 uv) {
    ivec2 size = textureSize(uSlice, 0);
    vec2 p = uv * vec2(size) - 0.5;
    vec2 base = floor(p);
    vec2 f = p - base;
    vec4 wx = cubicWeights(f.x);
    vec4 wy = cubicWeights(f.y);
    ivec2 maxIdx = size - 1;
    float sum = 0.0;
    for (int j = 0; j < 4; j++) {
        int y = clamp(int(base.y) + j - 1, 0, maxIdx.y);
        float row = 0.0;
        for (int i = 0; i < 4; i++) {
            int x = clamp(int(base.x) + i - 1, 0, maxIdx.x);
            row += wx[i] * texelFetch(uSlice, ivec2(x, y), 0).r;
        }
        sum += wy[j] * row;
    }
    return sum;
}

void main() {
    float v = sampleBicubic(vUV);
    float t = clamp((v - uContrast.x) / max(uContrast.y - uContrast.x, 1e-30), 0.0, 1.0);
    fragColor = vec4(vec3(t), 1.0);
}
`;

function initSliceProgram(state) {
    const gl = state.gl;
    const vs = compileShader(gl, gl.VERTEX_SHADER, SLICE_VERTEX_SHADER);
    const fs = compileShader(gl, gl.FRAGMENT_SHADER, SLICE_FRAGMENT_SHADER);
    const program = gl.createProgram();
    gl.attachShader(program, vs);
    gl.attachShader(program, fs);
    gl.linkProgram(program);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS)) {
        console.error('Slice shader link error:', gl.getProgramInfoLog(program));
        return;
    }
    state.sliceProgram = program;
    state.sliceUniforms = {
        rect: gl.getUniformLocation(program, 'uRect'),
        contrast: gl.getUniformLocation(program, 'uContrast'),
        slice: gl.getUniformLocation(program, 'uSlice')
    };

    state.sliceVAO = gl.createVertexArray();
    gl.bindVertexArray(state.sliceVAO);
    const buf = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, buf);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([0, 0, 1, 0, 0, 1, 1, 1]), gl.STATIC_DRAW);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);
    gl.bindVertexArray(null);

    state.sliceTex = gl.createTexture();
    gl.bindTexture(gl.TEXTURE_2D, state.sliceTex);
    // Sampled with texelFetch only (bicubic in the shader); filter modes are irrelevant.
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.NEAREST);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.NEAREST);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    gl.bindTexture(gl.TEXTURE_2D, null);
}

// Voxel index of in-plane pixel (ih, iv) on slice k, for the current 2D mode.
function sliceVoxel(mode, k, ih, iv) {
    switch (mode) {
        case 'xy': return { x: ih, y: iv, z: k };
        case 'xz': return { x: ih, y: k, z: iv };
        default: return { x: k, y: ih, z: iv }; // yz
    }
}

function uploadSlice(state) {
    const gl = state.gl;
    const mode = state.viewMode;
    const axes = SLICE_AXES[mode];
    const k = sliceIndex(state, axes.n);
    const key = `${mode}:${k}`;
    if (state._sliceKey === key) return;

    const { x: nx, y: ny } = state.dims;
    const data = state.volumeData;
    const w = state.dims[axes.h], h = state.dims[axes.v];
    let pixels;
    if (state.basis) {
        // Basis mode gets each slice from the worker; until this one arrives, the last stays up
        const s = state.basisSlice;
        if (!s || s.key !== key || s.width !== w || s.height !== h) return;
        pixels = s.data;
    } else if (mode === 'xy') {
        pixels = data.subarray(k * nx * ny, (k + 1) * nx * ny);
    } else {
        pixels = new Float32Array(w * h);
        const sliceStride = nx * ny;
        if (mode === 'xz') {
            for (let z = 0; z < h; z++) {
                const src = z * sliceStride + k * nx;
                pixels.set(data.subarray(src, src + nx), z * w);
            }
        } else { // yz
            let o = 0;
            for (let z = 0; z < h; z++)
                for (let y = 0; y < w; y++)
                    pixels[o++] = data[z * sliceStride + y * nx + k];
        }
    }

    gl.bindTexture(gl.TEXTURE_2D, state.sliceTex);
    gl.pixelStorei(gl.UNPACK_ALIGNMENT, 4);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.R32F, w, h, 0, gl.RED, gl.FLOAT, pixels);
    gl.bindTexture(gl.TEXTURE_2D, null);
    state._sliceKey = key;
}

function renderSlice(state) {
    const gl = state.gl;
    state._sliceRect = null;
    // Basis mode draws once the worker has cut a slice of this orientation (its index may lag)
    const hasData = state.basis ? state.basisSlice?.axis === state.viewMode : !!state.volumeData;
    if (!state.sliceProgram || !hasData || !state.header || !state.contrast) return;

    uploadSlice(state);

    const axes = SLICE_AXES[state.viewMode];
    const physW = state.dims[axes.h] * state.pixelSize[axes.h];
    const physH = state.dims[axes.v] * state.pixelSize[axes.v];
    const cw = state.canvas.width, ch = state.canvas.height;
    const scale = 0.96 * Math.min(cw / physW, ch / physH);
    const halfW = physW * scale / cw, halfH = physH * scale / ch;

    gl.disable(gl.DEPTH_TEST);
    gl.useProgram(state.sliceProgram);
    gl.uniform4f(state.sliceUniforms.rect, -halfW, -halfH, halfW, halfH);
    gl.uniform2f(state.sliceUniforms.contrast, state.contrast[0], state.contrast[1]);
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, state.sliceTex);
    gl.uniform1i(state.sliceUniforms.slice, 0);
    gl.bindVertexArray(state.sliceVAO);
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
    gl.bindVertexArray(null);
    gl.bindTexture(gl.TEXTURE_2D, null);
    gl.enable(gl.DEPTH_TEST);

    const cssW = state.canvas.clientWidth, cssH = state.canvas.clientHeight;
    state._sliceRect = {
        left: cssW * (1 - halfW) / 2, top: cssH * (1 - halfH) / 2,
        width: cssW * halfW, height: cssH * halfH
    };
}

function updateSliceReadout(state, cssX, cssY) {
    const status = state.sliceStatus;
    if (!status) return;
    state._hoverPos = cssX == null ? null : { x: cssX, y: cssY };
    const r = state._sliceRect;
    if (cssX == null || !r || !(state.basis ? state.basisSlice : state.volumeData)) { status.clear(); return; }

    const u = (cssX - r.left) / r.width;
    const v = 1 - (cssY - r.top) / r.height;
    if (u < 0 || u >= 1 || v < 0 || v >= 1) { status.clear(); return; }

    const axes = SLICE_AXES[state.viewMode];
    const ih = Math.floor(u * state.dims[axes.h]);
    const iv = Math.floor(v * state.dims[axes.v]);
    const k = sliceIndex(state, axes.n);
    const vox = sliceVoxel(state.viewMode, k, ih, iv);
    const { x: nx, y: ny } = state.dims;
    let value = null;
    if (!state.basis) value = state.volumeData[vox.z * nx * ny + vox.y * nx + vox.x];
    else if (state.basisSlice.key === `${state.viewMode}:${k}`) value = state.basisSlice.data[iv * state.basisSlice.width + ih];
    const toA = (axis) => ((vox[axis] - state.dims[axis] * 0.5) * state.pixelSize[axis]).toFixed(1);

    status.voxel.textContent = `${vox.x + 1}, ${vox.y + 1}, ${vox.z + 1}`;
    status.angstrom.textContent = `${toA('x')}, ${toA('y')}, ${toA('z')}`;
    // Basis mode: blank until the worker has cut this slice
    status.value.textContent = value === null ? '' : formatThresholdValue(value);
}

function bakeSH(state) {
    const gl = state.gl;
    // Never in basis mode: every latent change would re-bake (see setConstantSH)
    if (state.basis) return;
    if (!gl || !state.bakeProgram || !state.mesh || state.mesh.vertexCount === 0 || !state.volumeData) return;
    state.occTexture = bakeSHCoefficients(
        gl, { program: state.bakeProgram, vao: state.bakeVAO, transformFeedback: state.transformFeedback, uniforms: state.bakeUniforms },
        state.shBuffer, state.volumeData, state.dims, state.pixelSize, state.threshold,
        state.mesh.vertexCount, state.occTexture
    );
}

// ── Rendering ───────────────────────────────────────────────────────────────

function requestRender(state) {
    if (state._renderQueued) return;
    state._renderQueued = true;
    requestAnimationFrame(() => {
        state._renderQueued = false;
        renderScene(state);
    });
}

function renderScene(state) {
    const gl = state.gl;
    if (!gl || !state.program) return;

    const w = state.canvas.width;
    const h = state.canvas.height;
    if (w === 0 || h === 0) return;

    gl.viewport(0, 0, w, h);
    gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);

    if (state.viewMode !== '3d') {
        renderSlice(state);
        return;
    }

    updateEulerDisplay(state);

    if (!state.mesh || state.mesh.vertexCount === 0) return;

    bindMeshProgram(state, w, h);

    gl.bindVertexArray(state.vao);
    gl.drawArrays(gl.TRIANGLES, 0, state.mesh.vertexCount);
    gl.bindVertexArray(null);

    // Pick pass — only when not dragging (tooltip is hidden during drag). Basis mode
    // redraws on every latent change, so it defers the pass until the tooltip reads it.
    if (state.basis) state._pickDirty = true;
    else if (state.pickFBO && !state._isDragging) drawPickPass(state, w, h);
}

// Program + uniforms for the mesh (shared by the colour pass and the pick pass).
function bindMeshProgram(state, w, h) {
    const gl = state.gl;
    gl.useProgram(state.program);

    const aspect = w / h;
    const fov = Math.PI / 6;
    const near = state.camera.distance * 0.01;
    const far = state.camera.distance * 10;
    const projection = mat4_perspective(fov, aspect, near, far);

    const viewMatrix = computeViewMatrix(state.camera);
    const mvp = mat4_multiply(projection, viewMatrix);
    const normalMat = mat3_normalFromMat4(viewMatrix);

    gl.uniformMatrix4fv(state.uniforms.modelViewProjection, false, mvp);
    gl.uniformMatrix4fv(state.uniforms.modelView, false, viewMatrix);
    gl.uniformMatrix3fv(state.uniforms.normalMatrix, false, normalMat);
    gl.uniform3fv(state.uniforms.color, state.surfaceColor);
    gl.uniform3fv(state.uniforms.lightDir, [0, 0, 1]);
    const maxExtent = Math.max(
        state.dims.x * state.pixelSize.x,
        state.dims.y * state.pixelSize.y,
        state.dims.z * state.pixelSize.z
    );
    gl.uniform1f(state.uniforms.modelExtent, maxExtent * 0.5);
    if (state.basis) setConstantSH(gl);
}

function drawPickPass(state, w, h) {
    const gl = state.gl;
    gl.bindFramebuffer(gl.FRAMEBUFFER, state.pickFBO);
    gl.viewport(0, 0, w, h);
    gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
    gl.bindVertexArray(state.vao);
    gl.drawArrays(gl.TRIANGLES, 0, state.mesh.vertexCount);
    gl.bindVertexArray(null);
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
}

// Basis mode's deferred pick pass, drawn right before a tooltip readback.
function renderPickPassIfDirty(state) {
    if (!state._pickDirty) return;
    state._pickDirty = false;
    const gl = state.gl;
    const w = state.canvas.width, h = state.canvas.height;
    if (!gl || !state.program || !state.pickFBO || !state.mesh || state.mesh.vertexCount === 0 || w === 0 || h === 0) return;
    bindMeshProgram(state, w, h);
    drawPickPass(state, w, h);
    gl.viewport(0, 0, w, h);
}

// ── Camera ──────────────────────────────────────────────────────────────────

function computeViewMatrix(cam) {
    const rot = quat_toMatrix3(cam.orientation);
    // Columns of the 3x3: right, up, back (camera axes in world space)
    const r0 = rot[0], r1 = rot[1], r2 = rot[2];
    const u0 = rot[3], u1 = rot[4], u2 = rot[5];
    const b0 = rot[6], b1 = rot[7], b2 = rot[8];

    // Eye = pan offset (in screen-aligned plane) + back * distance
    const ex = r0 * cam.panX + u0 * cam.panY + b0 * cam.distance;
    const ey = r1 * cam.panX + u1 * cam.panY + b1 * cam.distance;
    const ez = r2 * cam.panX + u2 * cam.panY + b2 * cam.distance;

    // View matrix = [R^T | -R^T * eye] in column-major
    return new Float32Array([
        r0, u0, b0, 0,
        r1, u1, b1, 0,
        r2, u2, b2, 0,
        -(r0 * ex + r1 * ey + r2 * ez),
        -(u0 * ex + u1 * ey + u2 * ez),
        -(b0 * ex + b1 * ey + b2 * ez),
        1
    ]);
}

function resetCamera(state) {
    const maxExtent = Math.max(
        state.dims.x * state.pixelSize.x,
        state.dims.y * state.pixelSize.y,
        state.dims.z * state.pixelSize.z
    );
    state.camera.distance = maxExtent > 0 ? maxExtent * 1.5 : 300;
    state.camera.orientation = [..._defaultOrientation];
    state.camera.panX = 0;
    state.camera.panY = 0;
}

function updateEulerDisplay(state) {
    if (!state.toolbar.eulerDisplay) return;
    const rot3 = quat_toMatrix3(state.camera.orientation);
    const [alpha, beta, gamma] = eulerFromMatrix3(rot3);
    const toDeg = 180 / Math.PI;
    state.toolbar.eulerDisplay.textContent =
        `${(alpha * toDeg).toFixed(1)}, ${(beta * toDeg).toFixed(1)}, ${(gamma * toDeg).toFixed(1)}`;
}

// ── Arcball (Shoemake) ──────────────────────────────────────────────────────

function mapToSphere(cx, cy, width, height) {
    // Map pixel position to normalized coords using min(w,h) as sphere diameter
    const dim = Math.min(width, height);
    const x = (2 * cx - width) / dim;
    const y = (height - 2 * cy) / dim;

    const r2 = x * x + y * y;
    let z;
    if (r2 <= 0.5) {
        // On the sphere
        z = Math.sqrt(1.0 - r2);
    } else {
        // Hyperbolic sheet — C1 continuous at r² = 0.5
        z = 0.5 / Math.sqrt(r2);
    }

    // Normalize to unit sphere (sphere branch is already unit length,
    // hyperbolic branch is not)
    const len = Math.sqrt(r2 + z * z);
    return [x / len, y / len, z / len];
}

// ── Mouse interaction ───────────────────────────────────────────────────────

function setupMouseHandlers(state) {
    const canvas = state.canvas;

    state._boundMouseDown = (e) => {
        state._isDragging = true;
        state._dragButton = e.button;
        state._dragShift = e.shiftKey;
        state._lastMouse = { x: e.clientX, y: e.clientY };

        // Capture arcball start for left-button rotation
        if (e.button === 0 && !e.shiftKey) {
            const rect = state.canvas.getBoundingClientRect();
            state._arcballStart = mapToSphere(
                e.clientX - rect.left, e.clientY - rect.top,
                rect.width, rect.height
            );
            state._arcballOrientation = [...state.camera.orientation];
        }

        if (state._tooltip) state._tooltip.style.display = 'none';
        e.preventDefault();
        e.stopPropagation();
    };

    state._boundMouseMove = (e) => {
        if (!state._isDragging) return;
        if (state.viewMode !== '3d') return;

        const dx = e.clientX - state._lastMouse.x;
        const dy = e.clientY - state._lastMouse.y;
        state._lastMouse = { x: e.clientX, y: e.clientY };

        const isPan = state._dragButton === 2 || (state._dragButton === 0 && state._dragShift);

        if (isPan) {
            const fov = Math.PI / 6;
            const scale = state.camera.distance * Math.tan(fov / 2) * 2 / state.canvas.clientHeight;
            state.camera.panX -= dx * scale;
            state.camera.panY += dy * scale;
        } else if (state._dragButton === 0) {
            // Shoemake arcball — no precession from circular mouse motion
            const rect = state.canvas.getBoundingClientRect();
            const p1 = mapToSphere(
                e.clientX - rect.left, e.clientY - rect.top,
                rect.width, rect.height
            );
            const p0 = state._arcballStart;

            // Inverse arcball rotation (p1 → p0) so the object follows the cursor
            const drag = quat_normalize([
                p1[1] * p0[2] - p1[2] * p0[1],
                p1[2] * p0[0] - p1[0] * p0[2],
                p1[0] * p0[1] - p1[1] * p0[0],
                p0[0] * p1[0] + p0[1] * p1[1] + p0[2] * p1[2]
            ]);

            state.camera.orientation = quat_normalize(
                quat_multiply(state._arcballOrientation, drag)
            );
        }

        if (state.cameraSynced) broadcastCamera(state.elementId, state.camera);
        requestRender(state);
    };

    state._boundMouseUp = () => {
        if (state._isDragging) scheduleSave(state);
        state._isDragging = false;
        state._dragButton = -1;
    };

    // Canvas-level mouseup: stop propagation when finishing a drag so parent
    // components don't react to it. Fires before the document-level handler
    // in the bubbling phase; stopPropagation prevents the document handler
    // from running, so we duplicate the cleanup here.
    state._boundCanvasMouseUp = (e) => {
        if (state._isDragging) {
            e.stopPropagation();
            state._wasDragging = true;
            scheduleSave(state);
        }
        state._isDragging = false;
        state._dragButton = -1;
    };

    // Suppress the click event that fires after a drag release
    state._boundCanvasClick = (e) => {
        if (state._wasDragging) {
            e.stopPropagation();
            state._wasDragging = false;
        }
    };

    state._boundWheel = (e) => {
        e.preventDefault();
        e.stopPropagation();
        if (state.viewMode !== '3d') {
            // One slice per wheel notch; accumulate small trackpad deltas.
            // Shift+wheel arrives as deltaX on some platforms.
            let d = e.deltaY !== 0 ? e.deltaY : e.deltaX;
            if (e.deltaMode === 1) d *= WHEEL_STEP;
            else if (e.deltaMode === 2) d *= WHEEL_STEP * 10;
            let steps;
            if (Math.abs(d) >= WHEEL_STEP) {
                steps = Math.sign(d);
                state._wheelAccum = 0;
            } else {
                state._wheelAccum += d;
                steps = Math.trunc(state._wheelAccum / WHEEL_STEP);
                state._wheelAccum -= steps * WHEEL_STEP;
            }
            if (steps !== 0) stepSlice(state, -steps * (e.shiftKey ? 10 : 1));
            return;
        }
        const factor = Math.pow(1.1, -e.deltaY / 100);
        state.camera.distance = Math.max(1, state.camera.distance * factor);
        if (state.cameraSynced) broadcastCamera(state.elementId, state.camera);
        scheduleSave(state);
        requestRender(state);
    };

    state._boundContextMenu = (e) => { e.preventDefault(); e.stopPropagation(); };

    // Tooltip: read position under cursor when not dragging
    state._boundTooltipMove = (e) => {
        const tooltip = state._tooltip;
        if (!tooltip) return;

        if (state.viewMode !== '3d') {
            tooltip.style.display = 'none';
            const rect = state.canvas.getBoundingClientRect();
            updateSliceReadout(state, e.clientX - rect.left, e.clientY - rect.top);
            return;
        }

        // No surface, no position: the pick buffer would still hold the last surface's
        if (state._isDragging || !state.pickFBO || !state.mesh || state.mesh.vertexCount === 0) {
            tooltip.style.display = 'none';
            return;
        }

        if (state._tooltipRaf) return; // already scheduled

        const clientX = e.clientX;
        const clientY = e.clientY;

        state._tooltipRaf = requestAnimationFrame(() => {
            state._tooltipRaf = null;
            if (!state.gl || !state.pickFBO) return;
            if (!state.mesh || state.mesh.vertexCount === 0 || state.viewMode !== '3d') {
                tooltip.style.display = 'none';
                return;
            }

            const rect = state.canvas.getBoundingClientRect();
            const cssX = clientX - rect.left;
            const cssY = clientY - rect.top;
            const dpr = window.devicePixelRatio || 1;
            const px = Math.round(cssX * dpr);
            const py = state.canvas.height - Math.round(cssY * dpr) - 1;

            if (px < 0 || py < 0 || px >= state.canvas.width || py >= state.canvas.height) {
                tooltip.style.display = 'none';
                return;
            }

            const gl = state.gl;
            renderPickPassIfDirty(state);
            const buf = new Float32Array(4);
            gl.bindFramebuffer(gl.FRAMEBUFFER, state.pickFBO);
            gl.readBuffer(gl.COLOR_ATTACHMENT1);
            gl.readPixels(px, py, 1, 1, gl.RGBA, gl.FLOAT, buf);
            gl.bindFramebuffer(gl.FRAMEBUFFER, null);

            if (buf[3] < 0.5) { // background — no geometry
                tooltip.style.display = 'none';
                return;
            }

            // Model-space position (angstroms, centered on volume)
            const posA = [buf[0], buf[1], buf[2]];

            // Voxel coordinates
            const vx = buf[0] / state.pixelSize.x + state.dims.x * 0.5;
            const vy = buf[1] / state.pixelSize.y + state.dims.y * 0.5;
            const vz = buf[2] / state.pixelSize.z + state.dims.z * 0.5;

            tooltip.innerHTML =
                `<span style="color:var(--colorNeutralForeground3)">\u00C5</span> ${posA[0].toFixed(1)}, ${posA[1].toFixed(1)}, ${posA[2].toFixed(1)}<br>` +
                `<span style="color:var(--colorNeutralForeground3)">voxel</span> ${Math.round(vx) + 1}, ${Math.round(vy) + 1}, ${Math.round(vz) + 1}`;
            tooltip.style.display = 'block';

            // Position tooltip, flip if near right/bottom edge
            const containerRect = state.canvas.parentElement.getBoundingClientRect();
            const cw = containerRect.width;
            const ch = containerRect.height;
            let tipX = cssX + 16;
            let tipY = cssY + 16;
            if (tipX + 150 > cw) tipX = cssX - 160;
            if (tipY + 40 > ch) tipY = cssY - 44;
            tooltip.style.left = tipX + 'px';
            tooltip.style.top = tipY + 'px';
        });
    };

    state._boundTooltipLeave = () => {
        if (state._tooltip) state._tooltip.style.display = 'none';
        updateSliceReadout(state, null);
        if (state._tooltipRaf) {
            cancelAnimationFrame(state._tooltipRaf);
            state._tooltipRaf = null;
        }
    };

    state._boundDocPointerDown = (e) => {
        const m = state.toolbar.modeBtn;
        if (m && m.isOpen() && !m.root.contains(e.target)) m.close();
    };
    document.addEventListener('pointerdown', state._boundDocPointerDown, true);

    canvas.addEventListener('mousedown', state._boundMouseDown);
    document.addEventListener('mousemove', state._boundMouseMove);
    document.addEventListener('mouseup', state._boundMouseUp);
    canvas.addEventListener('wheel', state._boundWheel, { passive: false });
    canvas.addEventListener('contextmenu', state._boundContextMenu);
    canvas.addEventListener('mouseup', state._boundCanvasMouseUp);
    canvas.addEventListener('click', state._boundCanvasClick);
    canvas.addEventListener('mousemove', state._boundTooltipMove);
    canvas.addEventListener('mouseleave', state._boundTooltipLeave);
}

// ── Resize ──────────────────────────────────────────────────────────────────

function setupResizeObserver(state) {
    let resizeTimeout = null;
    state.resizeObserver = new ResizeObserver(() => {
        clearTimeout(resizeTimeout);
        resizeTimeout = setTimeout(() => {
            resizeCanvas(state);
            requestRender(state);
        }, 50);
    });
    state.resizeObserver.observe(state.canvas.parentElement);
}

function resizeCanvas(state) {
    const canvas = state.canvas;
    const parent = canvas.parentElement;
    if (!parent) return;
    const dpr = window.devicePixelRatio || 1;
    const width = Math.round(parent.clientWidth * dpr);
    const height = Math.round(parent.clientHeight * dpr);
    if (canvas.width === width && canvas.height === height) return;
    canvas.width = width;
    canvas.height = height;
    setupPickFBO(state);
}

function setupPickFBO(state) {
    const gl = state.gl;
    if (!gl || !state._hasFloatColorBuffer) return;

    const w = state.canvas.width;
    const h = state.canvas.height;
    if (w === 0 || h === 0) return;
    if (state._pickSize.w === w && state._pickSize.h === h) return;

    // Clean up old resources
    if (state.pickFBO) {
        gl.deleteFramebuffer(state.pickFBO);
        gl.deleteRenderbuffer(state.pickColorRB);
        gl.deleteTexture(state.pickPosTex);
        gl.deleteRenderbuffer(state.pickDepthRB);
    }

    // Dummy color renderbuffer at COLOR_ATTACHMENT0 (receives fragColor, never read)
    state.pickColorRB = gl.createRenderbuffer();
    gl.bindRenderbuffer(gl.RENDERBUFFER, state.pickColorRB);
    gl.renderbufferStorage(gl.RENDERBUFFER, gl.RGBA8, w, h);

    // Position texture at COLOR_ATTACHMENT1 (RGBA32F — model-space position + alpha flag)
    state.pickPosTex = gl.createTexture();
    gl.bindTexture(gl.TEXTURE_2D, state.pickPosTex);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA32F, w, h, 0, gl.RGBA, gl.FLOAT, null);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.NEAREST);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.NEAREST);

    // Depth renderbuffer
    state.pickDepthRB = gl.createRenderbuffer();
    gl.bindRenderbuffer(gl.RENDERBUFFER, state.pickDepthRB);
    gl.renderbufferStorage(gl.RENDERBUFFER, gl.DEPTH_COMPONENT24, w, h);

    // Framebuffer — standard MRT: location 0 → attachment 0, location 1 → attachment 1
    state.pickFBO = gl.createFramebuffer();
    gl.bindFramebuffer(gl.FRAMEBUFFER, state.pickFBO);
    gl.framebufferRenderbuffer(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.RENDERBUFFER, state.pickColorRB);
    gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT1, gl.TEXTURE_2D, state.pickPosTex, 0);
    gl.framebufferRenderbuffer(gl.FRAMEBUFFER, gl.DEPTH_ATTACHMENT, gl.RENDERBUFFER, state.pickDepthRB);
    gl.drawBuffers([gl.COLOR_ATTACHMENT0, gl.COLOR_ATTACHMENT1]);

    const status = gl.checkFramebufferStatus(gl.FRAMEBUFFER);
    if (status !== gl.FRAMEBUFFER_COMPLETE) {
        console.warn('Pick FBO incomplete:', status);
        gl.deleteFramebuffer(state.pickFBO);
        state.pickFBO = null;
    }

    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    state._pickSize = { w, h };
}

// ── Fullscreen ───────────────────────────────────────────────────────────────

function toggleFullscreen(state) {
    if (document.fullscreenElement === state.container) {
        document.exitFullscreen();
    } else {
        state._preFullscreenWidth = state.container.offsetWidth;
        state._preFullscreenHeight = state.container.offsetHeight;
        state.container.requestFullscreen();
    }
}

function rebuildToolbar(state, miniOverride) {
    const oldToolbar = state.container.firstChild;
    if (oldToolbar) state.container.removeChild(oldToolbar);

    const newToolbar = createToolbar(state, miniOverride);
    state.container.insertBefore(newToolbar, state.container.firstChild);

    updateThresholdUI(state);
    updateContrastUI(state);
    applyModeUI(state);
}

function setupFullscreenListener(state) {
    state._onFullscreenChange = () => {
        const isFs = document.fullscreenElement === state.container;

        if (isFs) {
            // Entering fullscreen: always show full UI
            if (state.options.miniMode) {
                rebuildToolbar(state, false);
            }
        } else {
            // Exiting fullscreen: restore original UI mode
            if (state.options.miniMode) {
                rebuildToolbar(state, true);
            }
            // Restore pre-fullscreen dimensions
            if (state._preFullscreenWidth != null) {
                state.container.style.width = state._preFullscreenWidth + 'px';
                state.container.style.height = state._preFullscreenHeight + 'px';
                state._preFullscreenWidth = null;
                state._preFullscreenHeight = null;
            }
        }

        // Update fullscreen button style (after potential toolbar rebuild)
        const btn = state.toolbar.fullscreenBtn;
        if (btn) {
            btn.style.background = isFs ? 'var(--colorBrandBackground)' : 'var(--colorNeutralBackground1)';
            btn.style.color = isFs ? 'var(--colorNeutralForegroundOnBrand)' : 'var(--colorNeutralForeground1)';
            btn.style.borderColor = isFs ? 'var(--colorBrandBackground)' : 'var(--colorNeutralStroke1)';
        }
    };
    document.addEventListener('fullscreenchange', state._onFullscreenChange);
}

// ── Volume loading ──────────────────────────────────────────────────────────

async function loadVolume(state) {
    if (state.abortController) state.abortController.abort();
    state.abortController = new AbortController();
    const signal = state.abortController.signal;

    try {
        showLoading(state, 0, 'Loading volume...');

        const { header, data } = await fetchMRC(state.fileUrl, {
            signal,
            onProgress: (received, total) => {
                if (total > 0) showLoading(state, received / total, 'Downloading volume...');
            }
        });
        if (signal.aborted) return;

        state.header = header;
        state.dims = { x: header.dimensions.x, y: header.dimensions.y, z: header.dimensions.z };
        state.pixelSize = { x: header.pixelSize.x, y: header.pixelSize.y, z: header.pixelSize.z };

        showLoading(state, 0.8, 'Computing statistics...');
        const stats = computeStats(data);
        state.stats = stats;

        restoreSettings(state, stats, 0.3 * stats.max);
        updateThresholdUI(state);
        updateContrastUI(state);
        if (state.cameraSynced) {
            broadcastCamera(state.elementId, state.camera);
            broadcastView(state.elementId, state);
        }

        showLoading(state, 0.85, 'Preparing worker...');
        stopWorker(state);
        const worker = new Worker('_content/Refund/js/marching-cubes-worker.js');
        state.worker = worker;

        worker.onmessage = (e) => {
            const msg = e.data;
            if (msg.type === 'progress') {
                showLoading(state, 0.85 + 0.12 * (msg.percent / 100), 'Generating surface...');
            } else if (msg.type === 'result') {
                const lod = msg.lods[0];
                uploadMesh(state, lod.positions, lod.normals);
                showLoading(state, 0.97, 'Baking directional occlusion...');
                // Allow browser to paint loading text, then bake synchronously on GPU
                setTimeout(() => {
                    // Replaced meanwhile (basis mode, another map or dispose): its overlay is not ours
                    if (state.disposed || state.worker !== worker) return;
                    bakeSH(state);
                    hideLoading(state);
                    requestRender(state);
                }, 0);
            }
        };

        state.volumeData = data; // Keep on main thread for GPU SH bake and 2D slices
        state._sliceKey = null;
        state.worker.postMessage(
            { type: 'setVolume', volume: data, dims: state.dims, pixelSize: state.pixelSize }
        );

        updateSliceUI(state);
        if (state.viewMode === '3d') {
            regenerateMesh(state);
        } else {
            // Defer marching cubes until the user switches to 3D
            state._meshDirty = true;
            hideLoading(state);
            requestRender(state);
        }

    } catch (err) {
        if (err.name === 'AbortError') return;
        console.error('Failed to load volume:', err);
        showLoading(state, 0, 'Error: ' + err.message);
    }
}

// Restore settings after a load: stored > current (re-load in the same viewer) > defaults.
// Returns the stored record, if any. Basis mode takes its σ from the record itself.
function restoreSettings(state, stats, defaultThreshold) {
    const isFirstLoad = !state._hasLoadedVolume;
    state._hasLoadedVolume = true;
    const saved = loadSettings(state.storageKey);
    if (saved) {
        state.threshold = saved.threshold;
        if (saved.camera) {
            // Apply to both instance and global so the sync
            // callback doesn't overwrite with stale defaults
            state.camera.orientation = [...saved.camera.orientation];
            state.camera.distance = saved.camera.distance;
            state.camera.panX = saved.camera.panX;
            state.camera.panY = saved.camera.panY;
            globalCamera.orientation = [...saved.camera.orientation];
            globalCamera.distance = saved.camera.distance;
            globalCamera.panX = saved.camera.panX;
            globalCamera.panY = saved.camera.panY;
        }
        if (saved.viewMode && VIEW_MODES.includes(saved.viewMode)) {
            const slice = { ...state.slicePos, ...(saved.slicePos || {}) };
            // Mirror the camera: update global first so the lock re-sync below keeps it
            globalView.mode = saved.viewMode;
            globalView.slice = { ...slice };
            applyView(state, saved.viewMode, slice);
        }
        if (saved.contrast) state.contrast = [...saved.contrast];
        else if (isFirstLoad || !state.contrast) state.contrast = defaultContrast(stats);
        if (saved.cameraSynced !== undefined)
            state.toolbar.camLockBtn.setActive(saved.cameraSynced);
        if (saved.isoSynced !== undefined && !state.basis) // basis viewers never sync thresholds
            state.toolbar.isoLockBtn.setActive(saved.isoSynced);
    } else if (isFirstLoad) {
        // First load with no stored settings — use defaults
        state.threshold = defaultThreshold;
        state.contrast = defaultContrast(stats);
        resetCamera(state);
    } else if (!state.contrast) {
        state.contrast = defaultContrast(stats);
    }
    // else: re-load in same viewer — keep current camera, threshold & contrast
    return saved;
}

function computeStats(data) {
    let min = Infinity, max = -Infinity, sum = 0;
    const n = data.length;
    for (let i = 0; i < n; i++) {
        const v = data[i];
        if (v < min) min = v;
        if (v > max) max = v;
        sum += v;
    }
    const mean = sum / n;
    let sqSum = 0;
    for (let i = 0; i < n; i++) { const d = data[i] - mean; sqSum += d * d; }
    return { min, max, mean, std: Math.sqrt(sqSum / n) };
}

function uploadMesh(state, positions, normals) {
    const gl = state.gl;
    if (!gl) return;
    gl.bindBuffer(gl.ARRAY_BUFFER, state.posBuffer);
    gl.bufferData(gl.ARRAY_BUFFER, positions, gl.STATIC_DRAW);
    gl.bindBuffer(gl.ARRAY_BUFFER, state.normBuffer);
    gl.bufferData(gl.ARRAY_BUFFER, normals, gl.STATIC_DRAW);
    // Default SH: DC = sqrt(4*PI) makes evaluateSH() return 1.0 for any direction (fully lit)
    const vertexCount = positions.length / 3;
    const dc = Math.sqrt(4.0 * Math.PI);
    const defaultSH = new Float32Array(vertexCount * 9);
    for (let i = 0; i < vertexCount; i++) defaultSH[i * 9] = dc;
    gl.bindBuffer(gl.ARRAY_BUFFER, state.shBuffer);
    gl.bufferData(gl.ARRAY_BUFFER, defaultSH, gl.STATIC_DRAW);
    state.mesh = { vertexCount };
}

function regenerateMesh(state) {
    if (state.basis) {
        requestBasisFrame(state);
        return;
    }
    if (!state.worker) return;
    if (state.viewMode !== '3d') {
        state._meshDirty = true;
        return;
    }
    state._meshDirty = false;
    showLoading(state, 0.85, 'Generating surface...');
    // Only LOD 0 is drawn here; the coarser LODs are for TomogramViewerJs
    state.worker.postMessage({ type: 'generate', threshold: state.threshold, lods: false });
}

function updateThresholdUI(state) {
    if (!state.toolbar.slider) return;
    const range = state.stats.max - state.stats.min;
    if (range > 0) {
        state.toolbar.slider.value = ((state.threshold - state.stats.min) / range) * 100;
    }
    if (state.toolbar.threshInput) {
        state.toolbar.threshInput.value = thresholdDisplayValue(state);
    }
}

// The number shown in the threshold box: map units, or σ in basis mode.
function thresholdDisplayValue(state) {
    if (state.basis) return Number.isFinite(state.basis.sigma) ? state.basis.sigma.toFixed(2) : '';
    return formatThresholdValue(state.threshold);
}

function formatThresholdValue(val) {
    if (val === 0) return '0';
    const abs = Math.abs(val);
    if (abs >= 100) return val.toFixed(1);
    if (abs >= 1) return val.toFixed(3);
    if (abs >= 0.001) return val.toFixed(4);
    // For very small values, find enough decimal places to show 3 significant figures
    const digits = Math.max(1, -Math.floor(Math.log10(abs)) + 2);
    return val.toFixed(digits);
}

// ── Quaternion math ─────────────────────────────────────────────────────────

function quat_fromAxisAngle(axis, angle) {
    const ha = angle * 0.5;
    const s = Math.sin(ha);
    return [axis[0] * s, axis[1] * s, axis[2] * s, Math.cos(ha)];
}

function quat_multiply(a, b) {
    return [
        a[3] * b[0] + a[0] * b[3] + a[1] * b[2] - a[2] * b[1],
        a[3] * b[1] - a[0] * b[2] + a[1] * b[3] + a[2] * b[0],
        a[3] * b[2] + a[0] * b[1] - a[1] * b[0] + a[2] * b[3],
        a[3] * b[3] - a[0] * b[0] - a[1] * b[1] - a[2] * b[2]
    ];
}

function quat_normalize(q) {
    const len = Math.sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
    if (len < 1e-10) return [0, 0, 0, 1];
    const inv = 1 / len;
    return [q[0] * inv, q[1] * inv, q[2] * inv, q[3] * inv];
}

function quat_rotateVector(q, v) {
    // Efficient q*v*q^-1 via: result = v + 2*w*(qxyz x v) + 2*(qxyz x (qxyz x v))
    const qx = q[0], qy = q[1], qz = q[2], qw = q[3];
    const tx = 2 * (qy * v[2] - qz * v[1]);
    const ty = 2 * (qz * v[0] - qx * v[2]);
    const tz = 2 * (qx * v[1] - qy * v[0]);
    return [
        v[0] + qw * tx + qy * tz - qz * ty,
        v[1] + qw * ty + qz * tx - qx * tz,
        v[2] + qw * tz + qx * ty - qy * tx
    ];
}

function quat_toMatrix3(q) {
    // Returns column-major 3x3 rotation matrix
    const [x, y, z, w] = q;
    const xx = x * x, yy = y * y, zz = z * z;
    const xy = x * y, xz = x * z, yz = y * z;
    const wx = w * x, wy = w * y, wz = w * z;
    return [
        1 - 2 * (yy + zz), 2 * (xy + wz), 2 * (xz - wy),       // column 0: right
        2 * (xy - wz), 1 - 2 * (xx + zz), 2 * (yz + wx),         // column 1: up
        2 * (xz + wy), 2 * (yz - wx), 1 - 2 * (xx + yy)          // column 2: back
    ];
}

// ── Euler extraction (cryo-EM ZYZ convention, from WarpLib Matrix3) ─────────

function eulerFromMatrix3(m) {
    // Column-major m[]: m[0]=M11, m[1]=M21, m[2]=M31, m[3]=M12, m[4]=M22, m[5]=M32,
    //                    m[6]=M13, m[7]=M23, m[8]=M33
    // Returns [rot, tilt, psi] in radians (ZYZ Euler angles)
    const M13 = m[6], M23 = m[7], M33 = m[8];
    const M31 = m[2], M32 = m[5];
    const M11 = m[0], M21 = m[1];

    let alpha, beta, gamma;
    const abs_sb = Math.sqrt(M13 * M13 + M23 * M23);

    if (abs_sb > 16 * 1.192092896e-07) {
        gamma = Math.atan2(M23, -M13);
        alpha = Math.atan2(M32, M31);
        let sign_sb;
        if (Math.abs(Math.sin(gamma)) < 1.192092896e-07)
            sign_sb = Math.sign(-M13 / Math.cos(gamma));
        else
            sign_sb = Math.sin(gamma) > 0 ? Math.sign(M23) : -Math.sign(M23);
        beta = Math.atan2(sign_sb * abs_sb, M33);
    } else {
        if (Math.sign(M33) > 0) {
            alpha = 0;
            beta = 0;
            gamma = Math.atan2(-M21, M11);
        } else {
            alpha = 0;
            beta = Math.PI;
            gamma = Math.atan2(M21, -M11);
        }
    }

    return [alpha, beta, gamma];
}

// ── Matrix math ─────────────────────────────────────────────────────────────

function mat4_perspective(fov, aspect, near, far) {
    const f = 1 / Math.tan(fov / 2);
    const nf = 1 / (near - far);
    return new Float32Array([
        f / aspect, 0, 0, 0,
        0, f, 0, 0,
        0, 0, (far + near) * nf, -1,
        0, 0, 2 * far * near * nf, 0
    ]);
}

function mat4_multiply(a, b) {
    const out = new Float32Array(16);
    for (let i = 0; i < 4; i++) {
        for (let j = 0; j < 4; j++) {
            out[j * 4 + i] =
                a[0 * 4 + i] * b[j * 4 + 0] +
                a[1 * 4 + i] * b[j * 4 + 1] +
                a[2 * 4 + i] * b[j * 4 + 2] +
                a[3 * 4 + i] * b[j * 4 + 3];
        }
    }
    return out;
}

function mat3_normalFromMat4(m) {
    return new Float32Array([
        m[0], m[1], m[2],
        m[4], m[5], m[6],
        m[8], m[9], m[10]
    ]);
}
