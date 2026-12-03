/**
 * Module worker behind IsosurfaceViewer's basis (morph) mode.
 *
 * Fetches and keeps a basis (mean map, K component maps, optional mask, optional symmetry
 * operators) in worker memory, composes the structure at a latent on request and contours
 * the composite with the shared marching cubes. The main thread never holds the basis.
 *
 * One site (no operators, or the identity alone): the structure at z (K values) is
 * mean + Σ_k z[k]·component[k], exactly as in round 2. Under symmetry (G operators, identity
 * first, cubic maps) the latent has G·K site-major coordinates and the structure is
 * S(z) = m + Σ_g h_g·(Σ_k z[gK + k]·V_k) (symmetry-rotate.js: exact gathers for signed
 * permutations, trilinear with zero fill otherwise), composed without keeping any rotated map;
 * its block bounds come from the composite itself. The hover plane (setPlane) keeps two maps
 * P_x = Σ_g h_g·(Σ_k cx[gK + k]·V_k) and P_y, so a pointer move costs m + x·P_x + y·P_y.
 *
 * Messages received:
 *   { type: 'loadBasis', basisId, meanUrl, componentUrls: string[], maskUrl: string|null,
 *     operators?: number[G][3][3] | null }
 *       URLs must be absolute (they resolve against this worker's URL otherwise).
 *   { type: 'compose', seq, basisId, z?: number[], plane?: { id, x, y }, sigma: number,
 *     wantMesh?: boolean (default true), wantVolume?: boolean, wantSlice?: { axis: 'xy'|'xz'|'yz', index?: number } }
 *       z: a latent (at most G·K values, missing = 0); plane: m + x·P_x + y·P_y of hover plane `id`.
 *       wantSlice returns one slice of the composite (what a 2D view shows), wantVolume a copy of all of it.
 *   { type: 'setPlane', basisId, planeId, cx: number[], cy: number[] }   (G·K coefficients each)
 *   { type: 'slice', requestId, basisId, source: 'mean'|'composite'|'mask'|number, axis: 'xy'|'xz'|'yz', index?: number }
 *       A number selects a component, 0-based (0 = pca3d_component001), unrotated.
 *   { type: 'releaseBasis' }
 *
 * Messages sent:
 *   { type: 'basisProgress', basisId, fraction }
 *   { type: 'basisLoaded', basisId, dims, pixelSize, componentCount, sites, latentCount, exact: boolean[G], hasMask,
 *     maskedStats: {mean,std,rms,min,max,count},   // mean map inside the mask: σ reference
 *     meanStats: {min,max,mean,std},               // mean map, whole box
 *     componentStats: [{mean,std,rms,min,max,count}] }  // each component inside the mask
 *   { type: 'basisError', basisId, message }
 *   { type: 'planeReady', basisId, planeId, timings: {build, blocks, total} }
 *   { type: 'planeError', basisId, planeId, message }
 *   { type: 'composed', seq, basisId, sigma, threshold, vertexCount,
 *     positions: Float32Array|null, normals: Float32Array|null,   // length >= vertexCount × 3
 *     volume: Float32Array|null, slice: { data: Float32Array, width, height, axis, index }|null,
 *     timings: {compose, blocks, contour, total} }   (buffers transferred)
 *   { type: 'composeError', seq, basisId, message }
 *   { type: 'slice', requestId, basisId, source, axis, index, width, height, data: Float32Array }
 *   { type: 'sliceError', requestId, basisId, message }
 */

import { parseHeader, readData, MRCDataType } from './mrc-parser.js';
import { buildBlockMinMax, marchingCubes } from './marching-cubes.js';
import { extractSlice } from './map-slices.js';
import {
    MASK_THRESHOLD, maskedStats, volumeStats, checkSameGrid,
    sigmaToThreshold, normalizeLatent, latentKey, composeInto, composeBlockBounds
} from './isosurface-basis.js';
import { prepareOperators, gatherAdd, composeStructure } from './symmetry-rotate.js';

const FETCH_CONCURRENCY = 3;
const PROGRESS_INTERVAL_MS = 100;

/**
 * Decode an MRC file. Float32 data on a 4-byte boundary is a view into `buffer` (no copy).
 * @returns {{ header, dims: {x,y,z}, pixelSize: {x,y,z}, data: Float32Array }}
 */
export function decodeVolume(buffer, name = 'map') {
    if (!(buffer.byteLength >= 1024)) throw new Error(`${name} is too short to be an MRC file`);
    const header = parseHeader(buffer);
    const { x, y, z } = header.dimensions;
    const n = x * y * z;
    if (!(x > 0 && y > 0 && z > 0)) throw new Error(`${name} has invalid dimensions ${x}×${y}×${z}`);
    if (header.mode === MRCDataType.FloatComplex || header.mode === MRCDataType.ShortComplex || header.mode === MRCDataType.RGB)
        throw new Error(`${name} does not hold real-valued voxels (MRC mode ${header.mode})`);
    const offset = header.headerSize;
    let data;
    if (header.mode === MRCDataType.Float) {
        if (buffer.byteLength < offset + n * 4) throw new Error(`${name} is truncated`);
        data = offset % 4 === 0
            ? new Float32Array(buffer, offset, n)
            : new Float32Array(buffer.slice(offset, offset + n * 4));
    } else {
        if (buffer.byteLength < offset + n * header.bytesPerElement) throw new Error(`${name} is truncated`);
        data = readData(buffer, header);
    }
    return { header, dims: { x, y, z }, pixelSize: { ...header.pixelSize }, data };
}

/**
 * Fetch an MRC file into a single buffer of its announced size (no chunk list, no
 * second copy) and decode it.
 */
export async function fetchVolume(url, { fetch: fetchImpl = (...args) => globalThis.fetch(...args), signal, onProgress, name = url } = {}) {
    const response = await fetchImpl(url, { signal });
    if (!response.ok) throw new Error(`Could not fetch ${name}: ${response.status} ${response.statusText ?? ''}`.trim());
    const total = Number(response.headers?.get?.('Content-Length')) || 0;
    let buffer;
    if (total > 0 && response.body?.getReader) {
        let bytes = new Uint8Array(total);
        let received = 0;
        const reader = response.body.getReader();
        for (;;) {
            const { done, value } = await reader.read();
            if (done) break;
            if (received + value.length > bytes.length) {
                const grown = new Uint8Array(Math.max(bytes.length * 2, received + value.length));
                grown.set(bytes.subarray(0, received));
                bytes = grown;
            }
            bytes.set(value, received);
            received += value.length;
            onProgress?.(Math.min(1, received / total));
        }
        buffer = received === bytes.length ? bytes.buffer : bytes.buffer.slice(0, received);
    } else {
        buffer = await response.arrayBuffer();
    }
    onProgress?.(1);
    return decodeVolume(buffer, name);
}

async function mapLimit(items, limit, fn) {
    const results = new Array(items.length);
    let next = 0;
    const run = async () => {
        while (next < items.length) {
            const i = next++;
            results[i] = await fn(items[i], i);
        }
    };
    await Promise.all(Array.from({ length: Math.min(limit, items.length) }, run));
    return results;
}

/**
 * The symmetry operators of a loadBasis message as G nested 3×3 arrays of finite numbers, identity first; null for
 * none. Throws on anything else.
 */
export function checkOperators(operators) {
    if (operators == null) return null;
    if (!Array.isArray(operators) || operators.length === 0) throw new Error('Symmetry operators must be a non-empty list');
    const ops = operators.map((h, g) => {
        if (!h || h.length !== 3 || [0, 1, 2].some((i) => !h[i] || h[i].length !== 3))
            throw new Error(`Symmetry operator ${g + 1} is not 3×3`);
        return [0, 1, 2].map((i) => [0, 1, 2].map((j) => {
            const v = Number(h[i][j]);
            if (!Number.isFinite(v)) throw new Error(`Symmetry operator ${g + 1} holds a value that is not a finite number`);
            return v;
        }));
    });
    for (let i = 0; i < 3; i++) for (let j = 0; j < 3; j++)
        if (Math.abs(ops[0][i][j] - (i === j ? 1 : 0)) > 1e-6) throw new Error('The first symmetry operator must be the identity');
    return ops;
}

/**
 * Σ_g h_g·(Σ_k c[gK + k]·V_k) as float32 in `out`, accumulated in float64 (one rounding per voxel): a hover-plane map.
 * plans: prepareOperators of the G operators, or null for one site. A site with a single nonzero coefficient is one
 * scaled gather of its component; sites without nonzero coefficients cost nothing.
 *
 * @param {Float32Array[]} components - K maps
 * @param {object[]|null} plans
 * @param {ArrayLike<number>} coefficients - G·K values, site-major
 * @param {Float32Array} out
 * @returns {{ out: Float32Array, gathers: number }}
 */
export function buildPlaneMap(components, plans, coefficients, out) {
    const K = components.length;
    const G = plans ? plans.length : 1;
    if (coefficients.length !== G * K) throw new RangeError(`Plane coefficients have ${coefficients.length} values, not ${G * K}`);
    const size = out.length;
    const sum = new Float64Array(size);
    let work = null, gathers = 0;
    for (let g = 0; g < G; g++) {
        const terms = [];
        for (let k = 0; k < K; k++) {
            const c = Number(coefficients[g * K + k]);
            if (c !== 0) terms.push([k, c]);
        }
        if (terms.length === 0) continue;
        const plan = plans ? plans[g] : null;
        const direct = !plan || plan.kind === 'identity';
        if (direct || terms.length === 1) {
            for (const [k, c] of terms) {
                if (direct) { const v = components[k]; for (let i = 0; i < size; i++) sum[i] += c * v[i]; }
                else { gatherAdd(sum, components[k], plan, c); gathers++; }
            }
            continue;
        }
        work ??= new Float64Array(size);
        work.fill(0);
        for (const [k, c] of terms) { const v = components[k]; for (let i = 0; i < size; i++) work[i] += c * v[i]; }
        gatherAdd(sum, work, plan, 1);
        gathers++;
    }
    out.set(sum);
    return { out, gathers };
}

function abortError() {
    const error = new Error('Superseded');
    error.name = 'AbortError';
    return error;
}

/**
 * The worker's message handler, separated from the worker globals for tests.
 *
 * @param {(message: object, transfer?: Transferable[]) => void} post
 * @param {{ fetch?: Function, now?: () => number }} [options]
 */
export function createBasisEngine(post, options = {}) {
    const fetchImpl = options.fetch ?? ((...args) => globalThis.fetch(...args));
    const now = options.now ?? (() => (globalThis.performance ?? Date).now());
    let basis = null;
    let loading = null; // { basisId, controller }
    let lastVertexCount = 0;

    async function loadBasis(msg) {
        const { basisId } = msg;
        loading?.controller.abort();
        const controller = new AbortController();
        loading = { basisId, controller };
        basis = null;
        lastVertexCount = 0;

        const componentUrls = msg.componentUrls ?? [];
        let operators;
        try {
            operators = checkOperators(msg.operators ?? null);
        } catch (error) {
            loading = null;
            post({ type: 'basisError', basisId, message: error?.message ?? String(error) });
            return;
        }
        const sites = operators ? operators.length : 1;
        const entries = [
            { url: msg.meanUrl, name: 'mean map' },
            ...componentUrls.map((url, k) => ({ url, name: `component ${k + 1}` })),
            ...(msg.maskUrl ? [{ url: msg.maskUrl, name: 'mask' }] : [])
        ];
        const fractions = new Float64Array(entries.length);
        let lastPost = -Infinity;
        const progress = (i, f) => {
            fractions[i] = f;
            const t = now();
            if (t - lastPost < PROGRESS_INTERVAL_MS) return;
            lastPost = t;
            let sum = 0;
            for (const v of fractions) sum += v;
            post({ type: 'basisProgress', basisId, fraction: sum / entries.length });
        };

        try {
            if (!msg.meanUrl) throw new Error('No mean map given');
            let meanVolume = null;
            const volumes = await mapLimit(entries, FETCH_CONCURRENCY, async (entry, i) => {
                if (controller.signal.aborted) throw abortError();
                const volume = await fetchVolume(entry.url, {
                    fetch: fetchImpl, signal: controller.signal, name: entry.name,
                    onProgress: (f) => progress(i, f)
                });
                // Fail early on a mismatched grid instead of after every download
                if (i === 0) meanVolume = volume;
                else if (meanVolume) checkSameGrid(meanVolume, volume, entry.name);
                return volume;
            }).catch((error) => { controller.abort(); throw error; });
            if (loading?.basisId !== basisId) return;

            const reference = volumes[0];
            for (let i = 1; i < volumes.length; i++) checkSameGrid(reference, volumes[i], entries[i].name);
            const mean = reference.data;
            const components = volumes.slice(1, 1 + componentUrls.length).map((v) => v.data);
            const mask = msg.maskUrl ? volumes[volumes.length - 1].data : null;

            const masked = maskedStats(mean, mask);
            if (masked.count === 0) throw new Error(`The mask selects no voxels (none above ${MASK_THRESHOLD})`);
            if (!(masked.std > 0)) throw new Error('The mean map is constant inside the mask');
            const { x, y, z } = reference.dims;
            if (sites > 1 && !(x === y && y === z))
                throw new Error(`Symmetry needs cubic maps, but the mean map is ${x}×${y}×${z} voxels`);
            // Plans once per basis; one site keeps round 2's composition exactly.
            const plans = sites > 1 ? prepareOperators(operators, x) : null;

            basis = {
                id: basisId,
                dims: reference.dims,
                pixelSize: reference.pixelSize,
                mean, components, mask,
                sites,
                plans,
                latentCount: sites * components.length,
                maskedStats: masked,
                // Per-map block ranges, so a one-site composite's block bounds cost O(blocks × K)
                meanBlocks: buildBlockMinMax(mean, reference.dims),
                componentBlocks: sites > 1 ? null : components.map((c) => buildBlockMinMax(c, reference.dims)),
                composite: new Float32Array(mean.length),
                compositeKey: null,
                blocks: null,
                boundsBuffer: null,
                scratch: null,   // two N³ work maps for composeStructure (G > 1), allocated on first use
                plane: null      // { id, maps: [P_x, P_y], blocks: [..] }
            };
            post({
                type: 'basisLoaded', basisId,
                dims: { ...basis.dims }, pixelSize: { ...basis.pixelSize },
                componentCount: components.length, sites, latentCount: basis.latentCount,
                exact: plans ? plans.map((p) => p.kind !== 'trilinear') : [true],
                hasMask: !!mask,
                maskedStats: masked,
                meanStats: volumeStats(mean),
                componentStats: components.map((c) => maskedStats(c, mask))
            });
        } catch (error) {
            if (controller.signal.aborted && error?.name === 'AbortError') return;
            if (loading?.basisId !== basisId) return;
            post({ type: 'basisError', basisId, message: error?.message ?? String(error) });
        } finally {
            if (loading?.basisId === basisId) loading = null;
        }
    }

    function compose(msg) {
        const { seq, basisId } = msg;
        try {
            if (!basis || basis.id !== basisId) throw new Error('Basis not loaded');
            const sigma = Number(msg.sigma);
            if (!Number.isFinite(sigma)) throw new RangeError('Threshold σ is not a finite number');
            const t0 = now();
            const state = composeState(msg);
            if (state.key !== basis.compositeKey) {
                state.compose();
                basis.compositeKey = state.key;
                basis.blocks = null;
            }
            const t1 = now();
            const threshold = sigmaToThreshold(sigma, basis.maskedStats);
            const reply = {
                type: 'composed', seq, basisId, sigma, threshold, vertexCount: 0,
                positions: null, normals: null, volume: null, slice: null, timings: null
            };
            const transfer = [];
            let t2 = t1, t3 = t1;
            if (msg.wantMesh !== false) {
                if (!basis.blocks) basis.blocks = state.blocks();
                if (state.reusesBounds) basis.boundsBuffer = basis.blocks.minMax;
                t2 = now();
                const mesh = marchingCubes(basis.composite, basis.dims, basis.pixelSize, threshold, {
                    blocks: basis.blocks, trim: false, capacityHint: Math.ceil(lastVertexCount * 1.2)
                });
                t3 = now();
                lastVertexCount = mesh.vertexCount;
                reply.vertexCount = mesh.vertexCount;
                reply.positions = mesh.vertexCount ? mesh.positions : new Float32Array(0);
                reply.normals = mesh.vertexCount ? mesh.normals : new Float32Array(0);
                transfer.push(reply.positions.buffer, reply.normals.buffer);
            }
            if (msg.wantVolume) {
                reply.volume = basis.composite.slice();
                transfer.push(reply.volume.buffer);
            }
            if (msg.wantSlice) {
                // What a 2D view shows: one slice instead of a copy of the whole composite per state
                const s = extractSlice(basis.composite, basis.dims, msg.wantSlice.axis ?? 'xy', msg.wantSlice.index ?? null);
                reply.slice = { data: s.data, width: s.width, height: s.height, axis: s.axis, index: s.index };
                transfer.push(s.data.buffer);
            }
            reply.timings = { compose: t1 - t0, blocks: t2 - t1, contour: t3 - t2, total: now() - t0 };
            post(reply, transfer);
        } catch (error) {
            post({ type: 'composeError', seq, basisId, message: error?.message ?? String(error) });
        }
    }

    // What a compose request shows: { key, compose(), blocks(), reusesBounds }. Keys tell latents and plane points
    // apart, so a composite is never mistaken for another state's.
    function composeState(msg) {
        if (msg.plane != null) {
            const { id } = msg.plane;
            const x = Number(msg.plane.x), y = Number(msg.plane.y);
            if (!Number.isFinite(x) || !Number.isFinite(y)) throw new RangeError('Plane coordinates must be finite numbers');
            const plane = basis.plane;
            if (!plane || plane.id !== id) throw new Error(`Hover plane ${id} is not set`);
            return {
                key: `plane:${id}:${x},${y}`,
                compose: () => composeInto(basis.composite, basis.mean, plane.maps, [x, y]),
                blocks: () => composeBlockBounds(basis.meanBlocks, plane.blocks, [x, y], basis.boundsBuffer ?? null),
                reusesBounds: true
            };
        }
        const z = normalizeLatent(msg.z ?? [], basis.latentCount, latentNoun());
        const key = `z:${latentKey(z)}`;
        if (basis.sites === 1) {
            return {
                key,
                compose: () => composeInto(basis.composite, basis.mean, basis.components, z),
                blocks: () => composeBlockBounds(basis.meanBlocks, basis.componentBlocks, z, basis.boundsBuffer ?? null),
                reusesBounds: true
            };
        }
        return {
            key,
            compose: () => {
                // Two work maps: pairs of sites share each sweep over the generator maps (same result as one)
                basis.scratch ??= [new Float32Array(basis.mean.length), new Float32Array(basis.mean.length)];
                composeStructure(basis.mean, basis.components, basis.dims.x, basis.plans, z,
                    { out: basis.composite, scratch: basis.scratch });
            },
            // Bounds of V_k do not bound h_g·V_k: the composite's own block ranges
            blocks: () => buildBlockMinMax(basis.composite, basis.dims),
            reusesBounds: false
        };
    }

    function latentNoun() {
        return basis.sites === 1 ? 'components'
            : `latent coordinates (${basis.sites} sites × ${basis.components.length} components)`;
    }

    function setPlane(msg) {
        const { basisId, planeId } = msg;
        try {
            if (!basis || basis.id !== basisId) throw new Error('Basis not loaded');
            const t0 = now();
            const cx = normalizeLatent(msg.cx ?? [], basis.latentCount, latentNoun());
            const cy = normalizeLatent(msg.cy ?? [], basis.latentCount, latentNoun());
            // Reuse the previous plane's buffers; a composite made from them can no longer be reproduced, so its key
            // never matches again, but it is still what the viewer shows (and what a 'composite' slice cuts).
            const previous = basis.plane;
            basis.plane = null;
            if (basis.compositeKey?.startsWith('plane:')) basis.compositeKey = `superseded:${basis.compositeKey}`;
            const maps = [0, 1].map((i) => previous?.maps[i] ?? new Float32Array(basis.mean.length));
            buildPlaneMap(basis.components, basis.plans, cx, maps[0]);
            buildPlaneMap(basis.components, basis.plans, cy, maps[1]);
            const t1 = now();
            const blocks = maps.map((m) => buildBlockMinMax(m, basis.dims));
            basis.plane = { id: planeId, maps, blocks };
            const t2 = now();
            post({ type: 'planeReady', basisId, planeId, timings: { build: t1 - t0, blocks: t2 - t1, total: t2 - t0 } });
        } catch (error) {
            post({ type: 'planeError', basisId, planeId, message: error?.message ?? String(error) });
        }
    }

    function sourceVolume(source) {
        if (source === 'mean') return basis.mean;
        if (source === 'composite') return basis.compositeKey === null ? basis.mean : basis.composite;
        if (source === 'mask') {
            if (!basis.mask) throw new Error('This basis has no mask');
            return basis.mask;
        }
        if (Number.isInteger(source) && source >= 0 && source < basis.components.length) return basis.components[source];
        throw new RangeError(`Unknown slice source ${JSON.stringify(source)}`);
    }

    function slice(msg) {
        const { requestId, basisId } = msg;
        try {
            if (!basis || basis.id !== basisId) throw new Error('Basis not loaded');
            const s = extractSlice(sourceVolume(msg.source), basis.dims, msg.axis ?? 'xy', msg.index ?? null);
            post({
                type: 'slice', requestId, basisId, source: msg.source, axis: s.axis, index: s.index,
                width: s.width, height: s.height, data: s.data
            }, [s.data.buffer]);
        } catch (error) {
            post({ type: 'sliceError', requestId, basisId, message: error?.message ?? String(error) });
        }
    }

    return {
        handle(msg) {
            switch (msg?.type) {
                case 'loadBasis': return loadBasis(msg);
                case 'compose': return compose(msg);
                case 'setPlane': return setPlane(msg);
                case 'slice': return slice(msg);
                case 'releaseBasis':
                    loading?.controller.abort();
                    loading = null;
                    basis = null;
                    return undefined;
                default: return undefined;
            }
        },
        /** For tests: the loaded basis (null while loading). */
        get basis() { return basis; }
    };
}

// Wire up only inside a dedicated worker (not when imported by tests or a page).
if (typeof WorkerGlobalScope !== 'undefined' && typeof self !== 'undefined' && self instanceof WorkerGlobalScope) {
    const engine = createBasisEngine((message, transfer) => self.postMessage(message, transfer ?? []));
    self.onmessage = ({ data }) => { engine.handle(data); };
}
