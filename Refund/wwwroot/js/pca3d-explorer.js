/**
 * Browser-side explorer of a finished Beam pca3d run, shown by BeamPca3DExpandedView:
 *
 *   const explorer = createExplorer(host, data, dotnet);   // data: Pca3DExplorerData (camelCase)
 *   explorer.setExports(exports);                           // Pca3DExportSummary[] of this run's export jobs
 *   explorer.dispose();
 *
 * Everything interactive runs here: the embedding, density and maps come from Relay's file API (HTTP ranges) and
 * exploring never calls the server. Only "Export selection…" does, through dotnet.invokeMethodAsync('ExportSelection',
 * request), which creates a Pca3DSelect job that streams the particles. Gate drafts live in this browser
 * (localStorage) until then.
 *
 * The run's latent layout (pca3d-layout.js) comes from the embedding: G symmetry sites × K generators = D latents per
 * particle (site-major), and A axes — the D latent columns and, under symmetry, one sum axis per generator (signed by
 * its symmetry character when that is not trivial). Plots count every site relabelling of every particle; plotted
 * pairs and gates are canonical (their first site axis reads site 1). An older Beam's copy-format results are one
 * site, as in round 2.
 *
 * Hovering shows S(z) at the minimum-norm latent z whose displayed axes read the pointer's exact coordinates; under
 * symmetry through the viewer's hover plane (setPlane once per displayed pair, setCoordinates per pointer move). No
 * particle is averaged for hovering; the only particle averages are the gate means that define an export's reference
 * maps, previewed by a gate's "Show reference".
 */

import { createRangeHistogram } from '../Components/Histogram/Histogram.razor.js';
import { createViewer } from '../Components/IsosurfaceViewer/IsosurfaceViewer.razor.js';
import { renderSlice, signedWindow, unsignedWindow } from './map-slices.js';
import { compileSelection } from './pca3d-gates.js';
import {
    CONFIRM_DOWNLOAD_BYTES, axisTitle, badgeText, fscMaskText, defaultAxes, describeAxes, describeMean,
    loadSummary, openBasis, openPca3DEmbedding, starLatentsText
} from './pca3d-data.js';
import { createLatentEngine } from './pca3d-latent.js';
import { adaptiveBins, defaultExtent } from './pca3d-latent-core.js';
import { axisSd, contours, hpdLevels, loadDensity, marginal, marginalPdf } from './pca3d-density.js';
import { axisValue, canonicalizeGate, informativeAxis, planeCoefficients, singleSiteLayout } from './pca3d-layout.js';
import { GATE_PALETTE, createLatentPlot, gateDisplayColor, isDarkSurface, roundCoordinate } from './pca3d-plot.js';
import * as S from './pca3d-explorer-state.js';

const CSS_ID = 'pca3d-explorer-css';
const SAVE_DELAY = 300;
const WALK_PERIOD = 3000;
const COUNTING_DELAY = 200;
const SUMMARY_WAIT = 3000;
const AXES = ['xy', 'xz', 'yz'];
// Population sd at which a component card shows its map, as far as its walk goes.
const CARD_SD = 2;
const SHAPE_NAMES = { rect: 'Rectangle', polygon: 'Lasso', slab: 'Slab' };
const TOOL_KEYS = { r: 'rect', l: 'lasso', s: 'slab' };
const TOOL_NAMES = { rect: 'Rectangle', lasso: 'Lasso', slab: 'Slab' };
const FLUENT_TAGS = ['fluent-button', 'fluent-dropdown', 'fluent-message-bar', 'fluent-radio-group', 'fluent-switch',
    'fluent-text-input', 'fluent-toggle-button', 'fluent-dialog', 'fluent-badge', 'fluent-menu', 'fluent-tooltip'];
const POSE_LABELS = { repose: 'Re-posed copies · one row per matching site', original: 'Original poses · one row per particle' };

let instanceCounter = 0;

function ensureStylesheet() {
    if (typeof document === 'undefined' || document.getElementById(CSS_ID)) return;
    const link = document.createElement('link');
    link.id = CSS_ID;
    link.rel = 'stylesheet';
    link.href = new URL('../css/pca3d-explorer.css', import.meta.url).href;
    document.head.append(link);
}

function isAbort(error) {
    return error?.name === 'AbortError';
}

/** Element helper: el('div', { class, text, title, … attributes }, ...children). */
function el(tag, attrs = {}, ...children) {
    const element = document.createElement(tag);
    for (const [key, value] of Object.entries(attrs)) {
        if (value == null || value === false) continue;
        if (key === 'class') element.className = value;
        else if (key === 'text') element.textContent = value;
        else if (value === true) element.setAttribute(key, '');
        else element.setAttribute(key, String(value));
    }
    for (const child of children.flat(Infinity)) {
        if (child == null || child === false) continue;
        element.append(child instanceof Node ? child : String(child));
    }
    return element;
}

function button(text, { appearance, size = 'small', title, onClick, iconOnly = false, label, slot } = {}) {
    const b = el('fluent-button', { appearance, size, title, 'icon-only': iconOnly, 'aria-label': label, slot }, text);
    if (onClick) b.addEventListener('click', onClick);
    return b;
}

function setDisabled(element, disabled) {
    if (!element) return;
    element.disabled = disabled;
    element.toggleAttribute('disabled', disabled);
}

/**
 * Sets a fluent-toggle-button the explorer owns the state of. A pressed button is drawn primary (Relay's ToggleButton
 * convention): Fluent's own pressed style barely differs from the plain one. Fluent's click handler flips `pressed`
 * after the element's own listeners, so the explorer listens for these clicks on a parent (bubbling, after Fluent)
 * and sets the state from there.
 */
function syncToggle(button, pressed) {
    try { button.pressed = pressed; } catch { /* not upgraded */ }
    button.toggleAttribute('pressed', pressed);
    if (pressed) button.setAttribute('appearance', 'primary');
    else button.removeAttribute('appearance');
}

/** Line breaks, tabs and other control characters become spaces: gate and job names are one line. */
function oneLine(text) {
    return String(text ?? '').replace(/[\u0000-\u001f\u007f-\u009f]/g, ' ');
}

const SVG_NS = 'http://www.w3.org/2000/svg';

function svgElement(tag, attrs) {
    const node = document.createElementNS(SVG_NS, tag);
    for (const [k, v] of Object.entries(attrs)) node.setAttribute(k, String(v));
    return node;
}

/** A short line sample for the legend, in the text colour: dash [] (solid), [6, 4], [2, 3] as on the plot. */
function lineSample(dash) {
    const svg = svgElement('svg', { class: 'pca3d-line-sample', width: 22, height: 8, 'aria-hidden': 'true' });
    const line = svgElement('line', { x1: 1, y1: 4, x2: 21, y2: 4, stroke: 'currentColor', 'stroke-width': 1.5 });
    if (dash.length) line.setAttribute('stroke-dasharray', dash.join(' '));
    svg.append(line);
    return svg;
}

/** The hollow marker of a pin's other site relabellings, as the plot draws it. */
function pinMateSample() {
    const svg = svgElement('svg', { class: 'pca3d-pin-mate', width: 12, height: 12, 'aria-hidden': 'true' });
    svg.append(svgElement('circle', { cx: 6, cy: 6, r: 4, fill: 'none', stroke: 'currentColor', 'stroke-width': 1.25 }));
    return svg;
}

function field(labelText, control, { after = false } = {}) {
    control.setAttribute('slot', 'input');
    return el('fluent-field', { 'label-position': after ? 'after' : null }, el('label', { slot: 'label' }, labelText), control);
}

function radioGroup(name, options, label, { orientation = 'horizontal' } = {}) {
    const group = el('fluent-radio-group', { orientation, name, 'aria-label': label });
    for (const option of options)
        group.append(field(option.label, el('fluent-radio', { value: option.value }), { after: true }));
    return group;
}

function dropdown(options, label, { title } = {}) {
    const dd = el('fluent-dropdown', { size: 'small', 'aria-label': label, title });
    const list = el('fluent-listbox');
    for (const option of options) list.append(el('fluent-option', { value: option.value, title: option.tooltip }, option.text));
    dd.append(list);
    return dd;
}

function setDropdownValue(dd, value) {
    const v = String(value);
    for (const option of dd.querySelectorAll('fluent-option')) {
        try { option.selected = option.getAttribute('value') === v; } catch { /* not upgraded */ }
    }
    try { dd.value = v; } catch { /* not upgraded */ }
}

/**
 * Selects a radio of a fluent-radio-group. The group learns of its radios asynchronously after they connect, so the
 * radio is checked directly and the group's value set again once it has.
 */
function setRadioValue(group, value) {
    const v = String(value);
    const apply = () => {
        for (const radio of group.querySelectorAll('fluent-radio')) {
            try { radio.checked = radio.getAttribute('value') === v; } catch { /* not upgraded */ }
        }
        try { group.value = v; } catch { /* not upgraded */ }
    };
    apply();
    requestAnimationFrame(apply);
}

function formatLatent(v) {
    const text = (Math.abs(v) < 5e-4 ? 0 : v).toFixed(3);
    return text.startsWith('-') ? `−${text.slice(1)}` : text;
}

function formatBytes(bytes) {
    return `${Math.ceil(bytes / (1024 * 1024)).toLocaleString('en-US')} MB`;
}

function latentKey(z) {
    let key = '';
    for (let k = 0; k < z.length; k++) key += (k ? ',' : '') + z[k];
    return key;
}

function sameVector(a, b) {
    if (a.length !== b.length) return false;
    for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
    return true;
}

/** A call that may return a promise: a rejection only warns (the viewer reports its own failures). */
function quiet(result, what) {
    if (result && typeof result.catch === 'function') result.catch(error => { if (!isAbort(error)) console.warn(`pca3d ${what}:`, error); });
    return result;
}

/** Message bars by key: one bar per key, replaced when set again. */
class Bars {
    constructor(container) {
        this.container = container;
        this.bars = new Map();
    }

    set(key, { intent = 'info', text, content, actions = [], dismissible = true } = {}) {
        this.remove(key);
        const bar = el('fluent-message-bar', { intent, class: 'pca3d-bar', 'data-key': key });
        if (content) bar.append(content);
        else bar.append(el('span', { class: 'pca3d-bar-text', text }));
        for (const action of actions)
            bar.append(button(action.label, { slot: 'actions', appearance: action.appearance ?? 'secondary', onClick: action.onClick }));
        if (dismissible)
            bar.append(button('✕', { slot: 'dismiss', appearance: 'transparent', iconOnly: true, label: 'Dismiss', onClick: () => this.remove(key) }));
        this.container.append(bar);
        this.bars.set(key, bar);
        return bar;
    }

    remove(key) {
        const bar = this.bars.get(key);
        if (!bar) return;
        bar.remove();
        this.bars.delete(key);
    }

    has(key) {
        return this.bars.has(key);
    }

    /** A bar's text, changed in place (it keeps its position); false when there is no such bar. */
    update(key, text) {
        const node = this.bars.get(key)?.querySelector('.pca3d-bar-text');
        if (!node) return false;
        node.textContent = text;
        return true;
    }
}

/** localStorage, where every access may fail (private windows, blocked storage): failures only lose persistence. */
const storage = {
    get(key) { try { return globalThis.localStorage?.getItem(key) ?? null; } catch { return null; } },
    set(key, value) { try { globalThis.localStorage?.setItem(key, value); } catch { /* persistence only */ } },
    remove(key) { try { globalThis.localStorage?.removeItem(key); } catch { /* persistence only */ } },
    keys() {
        try {
            const ls = globalThis.localStorage;
            if (!ls) return [];
            return Array.from({ length: ls.length }, (_, i) => ls.key(i)).filter(k => k != null);
        } catch { return []; }
    }
};

class Explorer {
    constructor(host, data, dotnet) {
        this.host = host;
        this.data = data;
        this.dotnet = dotnet ?? null;
        this.instance = ++instanceCounter;
        this.idCounter = 0;
        this.abort = new AbortController();
        this.disposed = false;
        // Generators the run reported; the layout (from the embedding) replaces the guess.
        this.K = Math.max(1, data.componentCount | 0);
        this.layout = null;
        this.axesInfo = [];
        this.meanInfo = describeMean(data);
        this.limits = S.normalizeLimits(data.limits);
        this.reducedMotion = !!globalThis.matchMedia?.('(prefers-reduced-motion: reduce)')?.matches;

        // View
        this.axisX = 0;
        this.axisY = null;
        this.scale = 'log';
        this.showContours = true;
        this.showExports = true;
        this.tool = 'rect';
        this.extent = null;
        this.defaultExtentValue = null;

        // Selection draft
        this.gates = [];
        this.filters = { amplitudeMin: null, amplitudeMax: null, halves: null };
        this.nextGateNumber = 1;
        this.poses = S.DEFAULT_POSES;
        this.slabPreview = null;
        this.counts = null;
        this.countsByPoses = null;
        this.gateMeansByPoses = null;
        this.invariantGates = [];
        this.meansPending = null;
        this.evalSerial = 0;
        this.evalApplied = 0;
        this.evalShown = 0; // serial of the counts on screen: any newer reply is shown, the latest ends "pending"
        this.exportPending = false;

        // Display
        this.hover = null;
        this.walk = null;
        this.pin = null;
        this.raf = 0;
        this.sentKey = null;
        this.basisPlane = null; // key of the hover plane the viewer holds
        this.planes = new Map();
        this.planeBroken = false;
        this.lastDisplay = null;
        this.readoutKey = null;
        this.highlightedGate = null;
        this.highlightedExport = null;

        // Loaded state
        this.loaded = null;
        this.axisStats = null;
        this.columnsInfo = null;
        this.density = null;
        this.densityCache = new Map();
        this.walkSds = new Map();
        this.basis = null;
        this.basisInfo = null;
        this.summary = null;
        this.summaryPromise = Promise.resolve(null);
        this.lastBinned = null;
        this.exports = [];
        this.plot = null;
        this.viewer = null;
        this.engine = null;

        this.timers = new Set();
        this.cleanups = [];
        this.cards = [];
    }

    get G() { return this.layout?.sites ?? 1; }
    get A() { return this.layout?.axisCount ?? this.K; }
    get D() { return this.layout?.dimension ?? this.K; }
    get symmetric() { return this.G > 1; }
    /** The pose mode the counts and references follow ('original' with one site, where both are the same). */
    get posesNow() { return S.effectivePoses(this.layout, this.poses); }
    get is2D() { return this.A > 1 && this.axisY != null; }
    /** Gate means come with every evaluation while particles × sites × latents ≤ 5·10⁷; above that on demand. */
    get withMeans() { return (this.loaded?.particles ?? 0) * this.G * this.D <= S.MEANS_WITH_EVALUATION; }

    // ── Lifecycle ───────────────────────────────────────────────────────────

    start() {
        ensureStylesheet();
        this.buildSkeleton();
        this.setState('loading');
        this.init().catch(error => {
            if (!this.disposed && !isAbort(error)) this.fail(error);
        });
    }

    async init() {
        // Fluent registers its elements before Blazor starts; outside Relay give it a moment.
        if (typeof customElements !== 'undefined') {
            const pending = FLUENT_TAGS.filter(tag => !customElements.get(tag)).map(tag => customElements.whenDefined(tag));
            if (pending.length) await Promise.race([Promise.all(pending), new Promise(r => this.later(r, 3000))]);
        }
        if (this.disposed) return;
        this.buildChrome();
        const signal = this.abort.signal;

        // Requests first: creating the viewer's WebGL context can block this thread for a while (software GL).
        this.engine = createLatentEngine();
        const openedPromise = openPca3DEmbedding(this.data, { signal });
        this.summaryPromise = loadSummary(this.data, { signal }).then(summary => {
            if (this.disposed) return null;
            this.summary = summary;
            this.renderLegend();
            return summary;
        }, () => null);
        this.createViewer();

        const opened = await openedPromise;
        if (this.disposed) return;
        // The density's orbit closure is rebuilt with the layout, so it follows the embedding's headers.
        const densityPromise = this.data.densityUrl
            ? loadDensity(this.data.densityUrl, { signal, layout: opened.layout ?? null }).catch(error => {
                if (!isAbort(error) && !this.disposed)
                    this.bars.set('density', { intent: 'warning', text: `The population density could not be loaded: ${error.message}` });
                return null;
            })
            : Promise.resolve(null);
        this.setLayout(opened.layout ?? singleSiteLayout(opened.componentCount, opened.hasCopy ? 'copies' : 'plain'));
        const latentBytes = opened.latentBytes ?? 4 * this.D * opened.rowsInFile;
        if (latentBytes > S.MAX_LATENT_BYTES) {
            this.bars.set('error', { intent: 'error', dismissible: false, text: S.latentLimitText(latentBytes) });
            this.setState('error');
            return;
        }
        if (opened.downloadBytes > CONFIRM_DOWNLOAD_BYTES) await this.confirmDownload(opened.downloadBytes);
        if (this.disposed) return;
        this.showProgress(0, opened.downloadBytes);
        const columns = await opened.load({ signal, onProgress: (loaded, total) => this.showProgress(loaded, total) });
        if (this.disposed) return;
        this.columnsInfo = {
            particles: columns.particles, rowsRead: columns.rowsRead, copiesDropped: columns.copiesDropped,
            hasHalf: columns.half !== null, hasAmplitude: columns.amplitude !== null
        };
        // Read here: the engine may take the columns' buffers.
        this.signalScale = columns.amplitude ? S.signalScaleHistogram(columns.amplitude, columns.valid) : null;
        const closure = this.closureStatistics();
        this.loaded = await this.engine.load({ ...columns, layout: columns.layout ?? this.layout }, { closure });
        if (this.disposed) return;
        this.axisStats = this.loaded.axisStats ?? this.loaded.stats;
        const density = await densityPromise;
        if (this.disposed) return;
        this.setDensity(density);
        this.becomeReady();
    }

    /** The generators' closure statistics ({rank, gram}) the layout's sign characters come from, or null. */
    closureStatistics() {
        const closure = this.data.closure;
        if (!Array.isArray(closure) || closure.length !== this.K) return null;
        return closure.map(c => (c && typeof c === 'object' ? { rank: c.rank, gram: c.gram } : null));
    }

    /** The layout is known (from the embedding's headers): axes, strip, readout, symmetry bars and the maps. */
    setLayout(layout) {
        if ((this.data.componentCount | 0) > 0 && layout.generators !== this.K)
            throw new Error(layout.sites > 1
                ? `The embedding has ${layout.generators} generators; the run reported ${this.K}.`
                : `The embedding has ${layout.generators} components; the run reported ${this.K}.`);
        this.layout = layout;
        this.K = layout.generators;
        this.axesInfo = describeAxes(this.data, layout);
        this.planes.clear();
        this.root.dataset.dims = this.A === 1 ? '1' : '2';
        this.root.dataset.sites = String(this.G);
        const [x, y] = defaultAxes(this.axesInfo, layout);
        this.axisX = x;
        this.axisY = this.A === 1 ? null : y;
        // The 2D histogram starts on a log scale; a single axis' 1D histogram reads best linear.
        this.scale = this.A === 1 ? 'linear' : 'log';
        this.buildReadoutValues();
        this.buildStrip();
        this.setSymmetryBars();
        this.loadBasis();
    }

    confirmDownload(bytes) {
        return new Promise(resolve => {
            this.bars.set('confirm', {
                intent: 'warning', dismissible: false,
                text: `The embedding is large: ${formatBytes(bytes)} to download, kept in this browser while you explore.`,
                actions: [{ label: `Load (${formatBytes(bytes)})`, appearance: 'primary', onClick: () => { this.bars.remove('confirm'); resolve(); } }]
            });
        });
    }

    showProgress(loaded, total) {
        if (this.disposed) return;
        if (!this.progressBar) {
            this.progressText = el('span', { class: 'pca3d-bar-text' });
            this.progressBar = el('fluent-progress-bar', { class: 'pca3d-progress' });
            this.bars.set('progress', { intent: 'info', dismissible: false, content: el('div', { class: 'pca3d-progress-box' }, this.progressText, this.progressBar) });
        }
        this.progressText.textContent = `Loading the embedding: ${formatBytes(loaded)} of ${formatBytes(total)}`;
        try {
            this.progressBar.max = Math.max(1, total);
            this.progressBar.value = Math.min(loaded, total);
        } catch { /* not upgraded */ }
        this.progressBar.setAttribute('max', String(Math.max(1, total)));
        this.progressBar.setAttribute('value', String(Math.min(loaded, total)));
    }

    fail(error) {
        if (this.disposed) return;
        this.bars.remove('progress');
        this.progressBar = null;
        this.bars.set('error', { intent: 'error', dismissible: false, text: `The explorer could not load the results: ${error?.message ?? error}` });
        this.setState('error');
    }

    setState(state) {
        this.root.dataset.state = state;
        this.host.dataset.state = state;
    }

    later(fn, ms) {
        const timer = setTimeout(() => { this.timers.delete(timer); fn(); }, ms);
        this.timers.add(timer);
        return timer;
    }

    dispose() {
        if (this.disposed) return;
        this.flushSaves();
        this.disposed = true;
        this.abort.abort();
        if (this.raf) cancelAnimationFrame(this.raf);
        this.raf = 0;
        for (const timer of this.timers) clearTimeout(timer);
        this.timers.clear();
        for (const cleanup of this.cleanups.splice(0)) {
            try { cleanup(); } catch { /* best effort */ }
        }
        try { this.dialog?.hide?.(); } catch { /* not open */ }
        try { this.engine?.dispose(); } catch { /* already gone */ }
        try { this.plot?.dispose(); } catch { /* already gone */ }
        try { this.viewer?.dispose(); } catch { /* already gone */ }
        this.engine = this.plot = this.viewer = this.basis = null;
        delete this.host.pca3dDebug;
        delete this.host.dataset.state;
        this.host.replaceChildren();
    }

    listen(target, type, handler, options) {
        target.addEventListener(type, handler, options);
        this.cleanups.push(() => target.removeEventListener(type, handler, options));
    }

    nextId(prefix) {
        return `pca3d-${this.instance}-${prefix}-${++this.idCounter}`;
    }

    tooltip(anchor, text) {
        if (!anchor.id) anchor.id = this.nextId('anchor');
        const tip = el('fluent-tooltip', { anchor: anchor.id }, text);
        anchor.after(tip);
        return tip;
    }

    // ── DOM ─────────────────────────────────────────────────────────────────

    buildSkeleton() {
        const guess = (this.data.sites ?? 0) > 1 ? 2 : this.K;
        this.root = el('div', { class: 'pca3d-x', 'data-state': 'loading', 'data-dims': guess === 1 ? '1' : '2' });
        this.barsBox = el('div', { class: 'pca3d-bars' });
        this.bars = new Bars(this.barsBox);
        this.toolsBox = el('div', { class: 'pca3d-tools' });
        this.plotPanel = el('section', { class: 'pca3d-plot-panel pca3d-panel', 'aria-label': 'Latent space' },
            el('p', { class: 'pca3d-placeholder', text: 'Loading the particles\' latents…' }));
        this.viewerPanel = el('section', { class: 'pca3d-viewer-panel pca3d-panel', 'aria-label': 'Map at the shown latent' });
        this.side = el('aside', { class: 'pca3d-side pca3d-panel', 'aria-label': 'Selection' });
        this.strip = el('div', { class: 'pca3d-strip', role: 'list', 'aria-label': 'Mean and components' });
        this.root.append(this.barsBox, this.toolsBox, this.plotPanel, this.viewerPanel, this.side, this.strip);
        this.host.replaceChildren(this.root);
        this.listen(this.root, 'keydown', e => this.onKeyDown(e));
    }

    buildChrome() {
        this.viewerDiv = el('div', { class: 'pca3d-viewer' });
        this.readoutSource = el('span', { class: 'pca3d-readout-source', text: 'Mean (z = 0)' });
        this.readoutValues = el('span', { class: 'pca3d-readout-values' });
        this.readoutCount = el('span', { class: 'pca3d-readout-count' });
        this.unpinButton = button('Unpin', { appearance: 'subtle', onClick: () => this.unpin() });
        this.unpinButton.hidden = true;
        this.readout = el('div', { class: 'pca3d-readout', 'aria-live': 'off' },
            el('div', { class: 'pca3d-readout-line' }, this.readoutSource, this.readoutCount, this.unpinButton),
            this.readoutValues);
        this.viewerPanel.append(this.viewerDiv, this.readout);
    }

    /** One site: a value per axis (round 2). Under symmetry: a line per generator, rendered per frame. */
    buildReadoutValues() {
        this.zSpans = [];
        this.readoutValues.replaceChildren();
        this.readoutValues.classList.toggle('pca3d-readout-lines', this.symmetric);
        if (this.symmetric) return;
        this.zSpans = this.axesInfo.map(a => {
            const span = el('span', { class: 'pca3d-z' }, el('span', { class: 'pca3d-z-label', text: a.label }), ' ', el('span', { class: 'pca3d-z-value', text: '0.000' }));
            this.readoutValues.append(span);
            return span;
        });
    }

    setSymmetryBars() {
        this.bars.remove('symmetry');
        if (this.layout.format === 'copies' && (this.data.symmetryOperators ?? 1) > 1) {
            this.bars.set('symmetry', { intent: 'warning', text: S.LEGACY_COPIES_TEXT });
        }
    }

    createViewer() {
        try {
            this.viewer = createViewer(this.viewerDiv, {
                miniMode: false,
                syncCamera: false,
                storageKey: S.viewerKey(this.data),
                onError: error => {
                    if (!this.disposed && !isAbort(error))
                        this.bars.set('viewer', { intent: 'error', text: `The 3D view failed: ${error?.message ?? error}` });
                }
            });
        } catch (error) {
            this.viewer = null;
            this.bars.set('viewer', { intent: 'error', text: `The 3D view is not available here: ${error?.message ?? error}` });
        }
    }

    loadBasis() {
        if (!this.viewer) return;
        openBasis(this.viewer, this.data, this.layout).then(basis => {
            if (this.disposed) return;
            this.basis = basis;
            this.basisInfo = basis.info;
            this.sentKey = null;
            this.basisPlane = null;
            this.markDirty();
            this.rerenderCards();
        }, error => {
            if (this.disposed || isAbort(error)) return;
            this.bars.set('viewer', { intent: 'error', text: `The maps could not be loaded: ${error?.message ?? error}` });
            for (const card of this.cards) card.slices.dataset.state = 'error';
        });
    }

    // ── Ready: plot, side panel, drafts ─────────────────────────────────────

    becomeReady() {
        this.bars.remove('progress');
        this.progressBar = null;
        const P = this.loaded.particles;
        if (P !== this.data.particles)
            this.bars.set('particles', {
                intent: 'warning',
                text: `The embedding holds ${S.formatCount(P)} particles; the run reported ${S.formatCount(this.data.particles)}.`
            });
        const generatorsResolved = Array.from({ length: this.K }, (_, k) => !!this.axesInfo[k]?.resolved);
        if (this.A >= 2 && !generatorsResolved.some(Boolean))
            this.bars.set('unresolved', {
                intent: 'warning',
                text: 'No component is resolved beyond the null-artefact shell; the latents likely describe noise.'
            });

        // View preferences (for these results), then the draft.
        const view = S.restoreView(storage.get(S.viewKey(this.data)), this.layout, this.data.resultStamp, {
            axes: [this.axisX, this.axisY], scale: this.scale, contours: this.showContours, exports: this.showExports
        });
        [this.axisX, this.axisY] = view.axes;
        this.scale = view.scale;
        this.showContours = view.contours;
        this.showExports = view.exports;
        this.restoreDraftFromStorage();

        this.buildTools();
        this.buildPlot();
        this.buildSide();
        this.setState('ready');
        this.applyAxes({ resetExtent: true });
        this.renderGateList();
        this.renderFilters();
        this.renderPoses();
        this.renderExports();
        // A draft whose gates were made canonical is saved so, or its note would return on every load.
        this.selectionChanged({ save: this.restoredCanonicalized === true });
        this.renderLegend();
        this.watchTheme();
        this.installDebug();
        this.markDirty();
    }

    restoreDraftFromStorage() {
        for (const key of S.staleDraftKeys(storage.keys(), this.data)) storage.remove(key);
        let key = S.draftKey(this.data);
        let text = storage.get(key);
        // A round-2 draft of the same results (one site only: round 2 had no other).
        if (text == null && !this.symmetric) {
            key = S.legacyDraftKey(this.data);
            text = storage.get(key);
        }
        if (!text) return;
        const draft = S.restoreDraft(text, this.layout, this.limits);
        if (!draft) {
            // Removed, so the note shows once and not on every load.
            storage.remove(key);
            this.bars.set('draft', { intent: 'info', text: 'A saved draft could not be restored.' });
            return;
        }
        this.applySelection(draft.selection, draft.nextGateNumber);
        this.poses = draft.poses;
        this.restoredCanonicalized = draft.canonicalized > 0;
        if (draft.canonicalized)
            this.bars.set('draft', {
                intent: 'info',
                text: `${draft.canonicalized === 1 ? 'A restored gate now reads' : `${draft.canonicalized} restored gates now read`} site 1 first; ` +
                    'selections hold the same particles that way, with the matched site as site 1.'
            });
    }

    buildTools() {
        this.swapButton = button('⇄', {
            iconOnly: true, appearance: 'subtle', label: 'Swap axes', title: 'Swap axes',
            onClick: () => this.setAxes(...S.swapAxes(this.layout, this.axisX, this.axisY))
        });
        let axisBox;
        if (this.symmetric) {
            this.pickers = { x: this.buildPicker('x'), y: this.buildPicker('y') };
            // Each axis (its label and both dropdowns) wraps as one unit in a narrow container.
            axisBox = el('div', { class: 'pca3d-axis-pick' },
                el('span', { class: 'pca3d-axis-role' }, el('span', { class: 'pca3d-secondary', text: 'X' }), this.pickers.x.box),
                this.swapButton,
                el('span', { class: 'pca3d-axis-role' }, el('span', { class: 'pca3d-secondary', text: 'Y' }), this.pickers.y.box));
        } else {
            const options = this.axesInfo.map(a => ({ value: String(a.index), text: axisTitle(a) }));
            this.xDropdown = dropdown(options, 'Horizontal axis');
            this.yDropdown = dropdown(options, 'Vertical axis');
            this.xDropdown.addEventListener('change', () => this.chooseAxis('x', Number(this.xDropdown.value)));
            this.yDropdown.addEventListener('change', () => this.chooseAxis('y', Number(this.yDropdown.value)));
            axisBox = el('div', { class: 'pca3d-axis-pick' }, el('span', { class: 'pca3d-secondary', text: 'X' }), this.xDropdown);
            if (this.A > 1) axisBox.append(this.swapButton, el('span', { class: 'pca3d-secondary', text: 'Y' }), this.yDropdown);
        }

        this.scaleDropdown = dropdown([{ value: 'log', text: 'Log' }, { value: 'sqrt', text: 'Sqrt' }, { value: 'linear', text: 'Linear' }], 'Scale');
        this.scaleDropdown.addEventListener('change', () => {
            const value = this.scaleDropdown.value;
            if (!['log', 'sqrt', 'linear'].includes(value) || value === this.scale) return;
            this.scale = value;
            this.plot?.setScale(value);
            this.saveView();
        });
        const scaleBox = el('div', { class: 'pca3d-tool-pick' }, el('span', { class: 'pca3d-secondary', text: 'Scale' }), this.scaleDropdown);

        // One latent axis draws slabs only.
        this.tools = this.A === 1 ? ['slab'] : ['rect', 'lasso', 'slab'];
        if (!this.tools.includes(this.tool)) this.tool = this.tools[0];
        this.toolDropdown = dropdown(this.tools.map(t => ({ value: t, text: TOOL_NAMES[t] })), 'Selection mode');
        this.toolDropdown.addEventListener('change', () => {
            if (!this.syncingTool && this.tools.includes(this.toolDropdown.value)) this.setTool(this.toolDropdown.value);
        });
        this.toolBox = el('div', { class: 'pca3d-tool-pick' }, el('span', { class: 'pca3d-secondary', text: 'Selection mode' }), this.toolDropdown);

        // Contours on the plot and the 1D curves on the marginals: Beam's deconvolved population density.
        this.contourSwitch = el('fluent-switch');
        this.contourSwitch.addEventListener('change', () => {
            this.showContours = !!this.contourSwitch.checked;
            this.updateContours();
            if (this.lastBinned) this.updateMarginalCurves(this.lastBinned);
            this.renderLegend();
            this.saveView();
        });
        this.contourField = field('Population density', this.contourSwitch, { after: true });
        this.contourField.classList.add('pca3d-contour-switch');
        this.contourField.hidden = !this.density;
        this.exportsSwitch = el('fluent-switch');
        this.exportsSwitch.addEventListener('change', () => {
            this.showExports = !!this.exportsSwitch.checked;
            this.updatePlotGates();
            this.saveView();
        });
        this.exportsField = field('Exports', this.exportsSwitch, { after: true });
        this.exportsField.classList.add('pca3d-exports-switch');

        this.toolsBox.append(axisBox, scaleBox, this.toolBox);
        this.toolLimitTip = this.tooltip(this.toolDropdown, `At most ${this.limits.maxGates} selections; delete one to draw another.`);
        this.toolLimitTip.hidden = true;

        this.renderAxisControls();
        setDropdownValue(this.scaleDropdown, this.scale);
        this.contourSwitch.checked = this.showContours;
        this.exportsSwitch.checked = this.showExports;
        this.updateToolButtons();
    }

    /**
     * One plot axis' picker under symmetry (contract §3.2): a Component and a Site dropdown, offering only canonical
     * pairs. The Site options depend on the other axis, so that dropdown is rebuilt when they change.
     */
    buildPicker(role) {
        const name = role === 'x' ? 'Horizontal' : 'Vertical';
        const component = dropdown(S.componentOptions(this.layout, this.axesInfo), `${name} axis component`);
        component.addEventListener('change', () => this.pickerChanged(role, 'component'));
        const box = el('div', { class: 'pca3d-axis-picker', 'data-role': role }, component);
        return { role, name, box, component, site: null, siteKey: null };
    }

    renderPicker(picker) {
        const layout = this.layout;
        const axis = picker.role === 'x' ? this.axisX : this.axisY;
        const other = picker.role === 'x' ? null : this.axisX;
        const { generator, site } = S.pickerFromAxis(layout, axis);
        const options = S.siteOptions(layout, generator, picker.role, other);
        const key = JSON.stringify(options);
        const siteTitle = S.siteDropdownTooltip(layout, picker.role, other);
        if (key !== picker.siteKey) {
            const fresh = dropdown(options, `${picker.name} axis site`, { title: siteTitle });
            fresh.addEventListener('change', () => this.pickerChanged(picker.role, 'site'));
            if (picker.site) picker.site.replaceWith(fresh);
            else picker.box.append(fresh);
            picker.site = fresh;
            picker.siteKey = key;
        }
        setDropdownValue(picker.component, generator);
        const value = site == null ? 'sum' : String(site);
        setDropdownValue(picker.site, value);
        // The chosen option's tooltip (a signed sum's character, or the site numbering) on the dropdown itself.
        const chosen = options.find(o => o.value === value);
        const title = chosen?.tooltip ?? siteTitle;
        if (title) picker.site.setAttribute('title', title);
        else picker.site.removeAttribute('title');
    }

    pickerChanged(role, part) {
        const picker = this.pickers?.[role];
        if (!picker || this.syncingAxes) return;
        const layout = this.layout;
        const current = S.pickerFromAxis(layout, role === 'x' ? this.axisX : this.axisY);
        const other = role === 'x' ? null : this.axisX;
        let generator = current.generator, site = current.site;
        if (part === 'component') {
            const g = Number(picker.component.value);
            if (!Number.isInteger(g)) return;
            generator = g;
        } else {
            const v = picker.site.value;
            if (v == null || v === '') return;
            site = v === 'sum' ? null : Number(v);
            if (site != null && !Number.isInteger(site)) return;
        }
        let axis = S.axisFromPicker(layout, generator, site, role, other);
        if (axis == null) axis = S.axisFromPicker(layout, generator, null, role, other);
        if (axis == null) return;
        this.setAxes(...S.choosePickerAxis(layout, role, axis, this.axisX, this.axisY));
        this.renderAxisControls();
    }

    renderAxisControls() {
        // Setting the dropdowns must not count as a choice (should a dropdown report it as a change).
        this.syncingAxes = true;
        try {
            if (this.pickers) {
                this.renderPicker(this.pickers.x);
                this.renderPicker(this.pickers.y);
            } else if (this.xDropdown) {
                setDropdownValue(this.xDropdown, this.axisX);
                if (this.A > 1) setDropdownValue(this.yDropdown, this.axisY);
            }
        } finally {
            this.syncingAxes = false;
        }
    }

    buildPlot() {
        this.plotCanvas = el('canvas', { class: 'pca3d-plot', role: 'img', tabindex: '0' });
        this.marginXCanvas = el('canvas', { class: 'pca3d-margin-x', 'aria-hidden': 'true' });
        this.marginYCanvas = el('canvas', { class: 'pca3d-margin-y', 'aria-hidden': 'true' });
        this.legend = el('div', { class: 'pca3d-legend' });
        const grid = el('div', { class: 'pca3d-plot-grid' },
            el('div', { class: 'pca3d-cell pca3d-cell-mx' }, this.marginXCanvas),
            el('div', { class: 'pca3d-cell pca3d-cell-corner' }),
            el('div', { class: 'pca3d-cell pca3d-cell-plot' }, this.plotCanvas),
            el('div', { class: 'pca3d-cell pca3d-cell-my' }, this.marginYCanvas));
        this.plotOptions = el('div', { class: 'pca3d-plot-options' }, this.contourField, this.exportsField);
        this.plotPanel.replaceChildren(this.plotOptions, grid, this.legend);
        this.plot = createLatentPlot({ plot: this.plotCanvas, marginX: this.marginXCanvas, marginY: this.marginYCanvas }, {
            onHover: event => this.onPlotHover(event),
            onLeave: () => { this.hover = null; this.markDirty(); },
            onClick: event => this.onPlotClick(event),
            onViewChange: ({ extent }) => this.viewChanged(extent),
            onGateDrawn: gate => this.addGate(gate),
            onSlabPreview: ({ gateId, slab }) => this.previewSlab(gateId, slab),
            onSlabEdit: ({ gateId, slab }) => this.editSlab(gateId, slab),
            maxPolygonVertices: this.limits.maxPolygonVertices
        });
        this.plot.setScale(this.scale);
        this.updateToolButtons();
    }

    buildSide() {
        this.gateList = el('div', { class: 'pca3d-gate-list', role: 'list' });
        // Invert toggles, listened to here (after Fluent's own handler, see syncToggle).
        this.gateList.addEventListener('click', event => {
            const b = event.target?.closest?.('fluent-toggle-button[data-action="invert"]');
            if (!b) return;
            const gate = this.gates.find(g => g.id === b.closest('.pca3d-gate-row')?.dataset.gateId);
            if (!gate) return;
            gate.invert = !gate.invert;
            this.renderGateList();
            this.selectionChanged();
        });
        this.gateHint = el('p', { class: 'pca3d-secondary pca3d-hint', text: 'None' });
        const gates = el('section', { class: 'pca3d-gates' }, el('h3', { text: 'Selections' }), this.gateList, this.gateHint);

        // Signal scale thresholds: Relay's range histogram (Components/Histogram), with text inputs for the bounds.
        // Text inputs with a decimal keypad: Fluent's type="number" input rewrites "0." to "0" while typing.
        const range = this.signalScale;
        const numberInput = (placeholder, label) => el('fluent-text-input', {
            type: 'text', inputmode: 'decimal', size: 'small', placeholder, autocomplete: 'off', 'aria-label': label
        });
        this.ampMin = numberInput(range ? range.lo.toPrecision(3) : null, 'Signal scale minimum');
        this.ampMax = numberInput(range ? range.hi.toPrecision(3) : null, 'Signal scale maximum');
        this.ampMin.addEventListener('change', () => this.setAmplitude('amplitudeMin', this.ampMin));
        this.ampMax.addEventListener('change', () => this.setAmplitude('amplitudeMax', this.ampMax));
        const signalBox = el('div', { class: 'pca3d-signal-scale' },
            el('span', { class: 'pca3d-secondary', text: 'Signal scale' }),
            el('div', { class: 'histogram-range-inputs' }, this.ampMin, this.ampMax));
        this.signalHistogram = range ? createRangeHistogram(signalBox, {
            onRangeChanged: (start, end) => {
                const { min, max } = S.signalScaleBounds(range, start, end);
                this.filters.amplitudeMin = min == null ? null : roundCoordinate(min);
                this.filters.amplitudeMax = max == null ? null : roundCoordinate(max);
                this.renderFilters();
                this.filtersChanged();
            }
        }) : null;
        if (this.signalHistogram) this.cleanups.push(() => this.signalHistogram.dispose());
        this.halvesGroup = radioGroup(`pca3d-halves-${this.instance}`, [
            { value: 'both', label: 'Both' }, { value: '0', label: 'Half 1' }, { value: '1', label: 'Half 2' }], 'Halves');
        this.halvesGroup.addEventListener('change', () => {
            const value = this.halvesGroup.value;
            this.filters.halves = value === '0' ? [0] : value === '1' ? [1] : null;
            this.filtersChanged();
        });
        const filterRows = el('div', { class: 'pca3d-filter-rows' });
        if (this.columnsInfo.hasAmplitude)
            filterRows.append(signalBox);
        if (this.columnsInfo.hasHalf)
            filterRows.append(el('div', { class: 'pca3d-halves' }, el('span', { class: 'pca3d-secondary', text: 'Halves' }), this.halvesGroup));
        const filters = el('section', { class: 'pca3d-filters' }, el('h3', { text: 'Filters' }), filterRows);
        filters.hidden = !this.columnsInfo.hasAmplitude && !this.columnsInfo.hasHalf;

        // The counts card is the plot's text alternative; it is redrawn on every change, so only a short summary is
        // announced, and only when it changes (countsAnnouncement).
        this.countingNote = el('span', { class: 'pca3d-counting pca3d-secondary', text: 'Counting…', hidden: true });
        const countsHead = el('h3', { class: 'pca3d-counts-head' }, 'Counts', ' ', this.countingNote);
        this.posesBox = null;
        if (this.symmetric) {
            this.posesGroup = radioGroup(`pca3d-poses-${this.instance}`,
                S.POSES.map(p => ({ value: p, label: POSE_LABELS[p] })), 'Poses', { orientation: 'vertical' });
            this.posesGroup.addEventListener('change', () => {
                const value = this.posesGroup.value;
                if (S.POSES.includes(value)) this.setPoses(value);
            });
            this.posesBox = el('div', { class: 'pca3d-poses' }, el('span', { class: 'pca3d-secondary', text: 'Poses' }), this.posesGroup);
        }
        this.countsBody = el('div', { class: 'pca3d-counts-body' });
        this.countsLive = el('span', { class: 'pca3d-sr-only', role: 'status', 'aria-live': 'polite' });

        this.exportButton = button('Export selected…', { appearance: 'primary', size: 'medium', onClick: () => this.startExport() });
        this.exportWrap = el('span', { class: 'pca3d-export-wrap' }, this.exportButton);
        this.exportHint = el('p', { class: 'pca3d-secondary pca3d-hint' });
        const exportBox = el('div', { class: 'pca3d-export' }, this.exportWrap, this.exportHint);
        this.countsCard = el('section', { class: 'pca3d-counts' }, countsHead, this.posesBox, this.countsBody, this.countsLive, exportBox);

        this.exportsList = el('div', { class: 'pca3d-exports-list' });
        this.exportsSection = el('section', { class: 'pca3d-exports' }, el('h3', { text: 'Exports' }), this.exportsList);

        this.dialog = el('fluent-dialog', { type: 'modal', class: 'pca3d-export-dialog' });
        this.dialog.addEventListener('toggle', event => {
            // Closed by Cancel, Escape or the backdrop: the export button comes back (unless a request is out).
            if (event.detail?.newState === 'closed' && !this.exportBusy) {
                this.exportPending = false;
                this.updateExportButton();
            }
        });
        this.root.append(this.dialog);

        this.side.append(gates, filters, this.countsCard, this.exportsSection);
        this.exportTip = this.tooltip(this.exportWrap, '');
    }

    // ── Component strip ─────────────────────────────────────────────────────

    /** The mean and one card per generator (its map V_k, site 1), each walking along the generator's informative axis. */
    buildStrip() {
        this.cards = [];
        this.strip.replaceChildren();
        const shell = (this.data.nullArtefactShell ?? 6) - 1;
        const channels = [{ source: 'mean', channel: 0, info: this.meanInfo },
            ...Array.from({ length: this.K }, (_, k) => ({ source: k, channel: k + 1, info: this.axesInfo[k] }))];
        const observer = typeof IntersectionObserver !== 'undefined'
            ? new IntersectionObserver(entries => {
                for (const entry of entries) {
                    if (!entry.isIntersecting) continue;
                    const card = this.cards.find(c => c.element === entry.target);
                    if (!card || card.visible) continue;
                    card.visible = true;
                    observer.unobserve(entry.target);
                    this.renderCard(card);
                }
            }, { rootMargin: '200px 0px' })
            : null;
        if (observer) this.cleanups.push(() => observer.disconnect());
        for (const { source, channel, info } of channels) {
            const resolved = info.resolved;
            // Tint for both: Fluent's ghost (and outline) subtle badge is white on white in light themes. Unresolved
            // is a warning: the card's slices fade, its badge does not.
            const badge = el('fluent-badge', {
                appearance: 'tint', color: resolved ? 'brand' : 'warning', size: 'small', title: fscMaskText(info)
            }, badgeText(info));
            const label = source === 'mean' ? 'Mean' : this.symmetric ? `PC${source + 1}` : info.label;
            const canvases = Object.fromEntries(AXES.map(axis => [axis, el('canvas', { class: 'pca3d-slice', 'aria-label': `${label} ${axis.toUpperCase()} slice` })]));
            const slices = el('div', { class: 'pca3d-card-slices', 'data-state': 'pending' }, ...AXES.map(a => canvases[a]));
            const closure = source === 'mean' ? null : this.closureBox(source, info);
            const element = el('div', {
                class: 'pca3d-card', role: 'listitem', tabindex: '0', 'data-source': String(source),
                'data-resolved': resolved ? 'true' : 'false',
                'aria-label': source === 'mean' ? 'Mean map: hover to show it' : `${label}: hover to walk along it`,
                title: resolved || source === 'mean' ? null : `Not resolved beyond shell ${shell}, as far as null data reach: likely noise`
            }, el('div', { class: 'pca3d-card-head' }, el('span', { class: 'pca3d-card-label', text: label }), badge), slices, closure);
            const card = { source, channel, info, label, element, canvases, slices, visible: !observer, rendered: false };
            const enter = () => this.startWalk(source === 'mean' ? null : source);
            const leave = () => this.stopWalk(source === 'mean' ? null : source);
            element.addEventListener('pointerenter', enter);
            element.addEventListener('pointerleave', leave);
            element.addEventListener('focus', enter);
            element.addEventListener('blur', leave);
            this.cards.push(card);
            this.strip.append(element);
            observer?.observe(element);
        }
        if (!observer) for (const card of this.cards) this.renderCard(card);
    }

    /** A generator card's closure lines under symmetry (contract §3.4), or null. */
    closureBox(k, info) {
        if (!this.symmetric) return null;
        const closure = info?.closure ?? this.data.closure?.[k] ?? null;
        const card = S.closureCard(this.layout, k, closure);
        if (!card || (!card.line && !card.status && !card.overlap)) return null;
        return el('div', { class: 'pca3d-closure' },
            card.line ? el('div', { class: 'pca3d-closure-line', text: card.line, title: S.CLOSURE_LINE_HELP }) : null,
            card.status ? el('div', { class: 'pca3d-closure-status', text: card.status }) : null,
            card.overlap ? el('fluent-badge', { appearance: 'tint', color: 'warning', size: 'small', title: 'Beam: the two may describe one motion' }, card.overlap) : null);
    }

    /**
     * A card's display window. The mean keeps its own (unsigned, from its masked statistics). The component cards
     * share one grey scale centred on 0: each shows V_k at CARD_SD population sd along its site-1 axis (the walk's
     * extent), and the window is the widest of the resolved components' own signed windows at that scale, so their
     * contrasts compare. null until the latents' spread is known (the posterior means' sd stands in without a
     * population density).
     */
    cardWindow(source) {
        const info = this.basisInfo;
        if (!info) return null;
        if (source === 'mean') return info.maskedStats ? unsignedWindow(info.maskedStats) : null;
        if (!this.density && !this.axisStats) return null;
        const scale = k => CARD_SD * this.walkSdOf(k);
        const widths = Array.from({ length: this.K }, (_, k) => {
            const stats = info.componentStats?.[k];
            return { k, c: stats ? signedWindow(stats)[1] * scale(k) : NaN, resolved: !!this.axesInfo[k]?.resolved };
        }).filter(w => Number.isFinite(w.c) && w.c > 0);
        const pool = widths.some(w => w.resolved) ? widths.filter(w => w.resolved) : widths;
        const c = pool.length ? Math.max(...pool.map(w => w.c)) : 1;
        return [-c / scale(source), c / scale(source)];
    }

    /** Draws every card again: the shared scale changed (the maps, the latents' spread or the density arrived). */
    rerenderCards() {
        for (const card of this.cards ?? []) {
            card.rendered = false;
            if (card.visible) this.renderCard(card);
        }
    }

    async renderCard(card) {
        if (!this.basis || card.rendered) return;
        const window = this.cardWindow(card.source);
        if (!window) return;
        card.rendered = true;
        const mode = card.source === 'mean' ? 'unsigned' : 'signed';
        try {
            for (const axis of AXES) {
                const slice = await this.basis.slice(card.source, axis);
                if (this.disposed) return;
                renderSlice(card.canvases[axis], slice, { mode, window });
            }
            card.slices.title = card.source === 'mean' ? 'Mean' : `${card.label} at ${CARD_SD} sd, on the components' shared grey scale`;
            card.slices.dataset.state = 'ready';
        } catch (error) {
            if (this.disposed || isAbort(error)) return;
            card.rendered = false;
            card.slices.dataset.state = 'error';
        }
    }

    // ── Axes, extent, histogram, contours ───────────────────────────────────

    /** One site: round 2's dropdowns (choosing the other axis swaps them). */
    chooseAxis(which, axis) {
        if (!Number.isInteger(axis) || this.syncingAxes) return;
        this.setAxes(...S.choosePickerAxis(this.layout, which, axis, this.axisX, this.axisY));
    }

    setAxes(x, y) {
        if (this.A === 1) y = null;
        else [x, y] = S.canonicalPair(this.layout, x, y);
        if (x === this.axisX && y === this.axisY) { this.renderAxisControls(); return; }
        this.axisX = x;
        this.axisY = y;
        this.applyAxes({ resetExtent: true });
        this.renderGateList();
        this.saveView();
    }

    axisLabelOf(a) {
        return this.axesInfo[a]?.label ?? S.labelOf(this.layout, a);
    }

    applyAxes({ resetExtent }) {
        if (!this.plot) return;
        this.renderAxisControls();
        const ax = this.axesInfo[this.axisX];
        const ay = this.is2D ? this.axesInfo[this.axisY] : null;
        this.plot.setAxes({ axisX: this.axisX, axisY: this.is2D ? this.axisY : null, labelX: axisTitle(ax), labelY: ay ? axisTitle(ay) : 'Particles' });
        if (resetExtent || !this.extent) {
            const stats = this.axisStats;
            this.defaultExtentValue = defaultExtent(stats[this.axisX], this.is2D ? stats[this.axisY] : null);
            this.plot.setExtent(this.defaultExtentValue);
            this.viewChanged(this.plot.getExtent?.() ?? this.defaultExtentValue, { force: true });
        }
        this.updatePlotGates();
        this.updatePin();
        this.markDirty();
    }

    viewChanged(extent, { force = false } = {}) {
        if (!extent) return;
        // The plot also reports a resize that changes its preferred bins, with the same extent.
        const bins = this.plot?.preferredBins?.();
        const key = JSON.stringify([extent, bins?.binsX, bins?.binsY]);
        if (!force && key === this.extentKey) return;
        this.extentKey = key;
        this.extent = { ...extent };
        this.requestBin();
        this.updateContours();
    }

    binFilters() {
        return S.plainFilters(this.filters);
    }

    requestBin() {
        if (!this.plot || !this.engine || !this.extent) return;
        const plotBins = this.plot.preferredBins();
        // Bins follow how many points the view holds (the previous reply's, else every eligible point; contract §3.3).
        // Results of an older Beam (copy rows) keep round 2's bins: their explorer is round 2's (§2.1).
        const points = Number.isFinite(this.lastBinned?.inside) ? this.lastBinned.inside : (this.loaded?.validCount ?? 0) * this.G;
        const adaptive = this.layout?.format !== 'copies';
        const binsX = adaptive ? adaptiveBins(points, plotBins.binsX) : plotBins.binsX;
        const binsY = this.is2D ? (adaptive ? adaptiveBins(points, plotBins.binsY) : plotBins.binsY) : 1;
        const request = {
            axisX: this.axisX, axisY: this.is2D ? this.axisY : null, extent: this.extent,
            binsX, binsY, filters: this.binFilters(), pointBudget: S.POINT_BUDGET
        };
        this.engine.bin(request).then(reply => {
            if (this.disposed || !this.plot) return;
            if (reply.axisX !== this.axisX || (reply.axisY ?? null) !== (this.is2D ? this.axisY : null)) return;
            this.lastBinned = reply;
            this.plot.setHistogram(reply);
            this.updateMarginalCurves(reply);
            this.renderLegend();
            this.updateAria();
        }, error => {
            if (!isAbort(error) && !this.disposed) this.bars.set('bin', { intent: 'error', text: `The histogram failed: ${error.message}` });
        });
    }

    setDensity(density) {
        const dimension = density ? (density.dimension ?? density.componentCount) : null;
        if (density && dimension !== this.D) {
            this.bars.set('density', {
                intent: 'warning',
                text: this.symmetric
                    ? `The population density has ${dimension} dimensions but the latents ${this.D}; it is not shown.`
                    : `The population density has ${dimension} components but the embedding ${this.D}; it is not shown.`
            });
            density = null;
        }
        if (density?.skipped) {
            const bytes = density.skipped.bytes;
            this.bars.set('density', {
                intent: 'info',
                text: `The population density's covariances ${Number.isFinite(bytes) ? `need ${S.formatSize(bytes)}, ` : ''}too much to load here; its contours and curves are not shown.`
            });
            density = null;
        }
        this.density = density;
        this.densityCache.clear();
        this.walkSds.clear();
        this.rerenderCards();
    }

    cachedMarginal(axes) {
        const key = `m:${axes.join(',')}`;
        if (!this.densityCache.has(key)) this.densityCache.set(key, marginal(this.density, axes, this.layout));
        return this.densityCache.get(key);
    }

    cachedLevels(i, j) {
        const key = `l:${Math.min(i, j)},${Math.max(i, j)}`;
        if (!this.densityCache.has(key)) this.densityCache.set(key, hpdLevels(this.cachedMarginal([i, j])));
        return this.densityCache.get(key);
    }

    updateContours() {
        if (!this.plot) return;
        if (!this.density || !this.showContours || !this.is2D || !this.extent) {
            this.plot.setContours(null);
            return;
        }
        try {
            const m = this.cachedMarginal([this.axisX, this.axisY]);
            this.plot.setContours(contours(m, this.extent, this.cachedLevels(this.axisX, this.axisY)));
        } catch (error) {
            console.warn('pca3d contours:', error);
            this.plot.setContours(null);
        }
    }

    expectedCounts(axis, lo, hi, bins, points) {
        const m = this.cachedMarginal([axis]);
        const width = (hi - lo) / bins;
        const out = new Float64Array(bins);
        for (let b = 0; b < bins; b++) out[b] = marginalPdf(m, lo + (b + 0.5) * width) * points * width;
        return out;
    }

    updateMarginalCurves(reply) {
        if (!this.density || !this.showContours) {
            this.plot.setMarginalCurves({ x: null, y: null });
            return;
        }
        try {
            const e = reply.extent;
            // Expected points per bar: every relabelling of the particles binned (the sample's, when sampled).
            const points = S.binnedPoints(reply, this.G).drawn;
            const x = this.expectedCounts(reply.axisX, e.x0, e.x1, reply.binsX, points);
            const y = reply.axisY != null ? this.expectedCounts(reply.axisY, e.y0, e.y1, reply.binsY, points) : null;
            this.plot.setMarginalCurves({ x, y });
        } catch (error) {
            console.warn('pca3d marginal curves:', error);
            this.plot.setMarginalCurves({ x: null, y: null });
        }
    }

    renderLegend() {
        if (!this.legend || !this.loaded) return;
        // How Beam computed the latents it wrote (summary.json), per particle image.
        const latents = starLatentsText(this.data.starLatents ? this.data : this.summary);
        const what = latents ? latents[0].toUpperCase() + latents.slice(1) : 'Posterior means';
        const fraction = this.lastBinned ? S.binnedPoints(this.lastBinned, this.G).fraction : 1;
        const entries = [el('span', { text: S.pointsLegend({ what, sites: this.G, fraction }) })];
        if (this.density && this.showContours) {
            entries.push(this.is2D
                ? el('span', { class: 'pca3d-legend-contours' }, 'Population density ', lineSample([]), ' 50 % ', lineSample([6, 4]), ' 90 % ',
                    lineSample([2, 3]), ' 99 %')
                : el('span', { class: 'pca3d-legend-contours' }, lineSample([]), ' Population density'));
        }
        if (this.symmetric && this.pin && this.is2D)
            entries.push(el('span', {}, pinMateSample(), ' pin at other relabellings'));
        this.legend.replaceChildren(...entries);
    }

    updateAria() {
        if (!this.plotCanvas) return;
        const ax = this.axisLabelOf(this.axisX);
        const axes = this.is2D ? `${ax} against ${this.axisLabelOf(this.axisY)}` : ax;
        const c = this.counts;
        let text;
        if (this.symmetric) {
            const binned = this.lastBinned ? S.binnedPoints(this.lastBinned, this.G) : null;
            text = `Histogram of particle latents at every site relabelling, ${axes}` +
                (binned ? `: ${S.formatCount(binned.particles)} eligible particles × ${this.G} relabellings` : '') +
                (c && this.gates.length ? `, ${S.formatCount(c.unionParticles ?? c.union)} particles selected` : '') + '.';
        } else {
            const eligible = this.lastBinned?.eligible ?? c?.eligible;
            text = `Histogram of particle latents, ${axes}` + (eligible != null ? `: ${S.formatCount(eligible)} eligible particles` : '') +
                (c?.union != null && this.gates.length ? `, ${S.formatCount(c.union)} selected` : '') + '.';
        }
        this.plotCanvas.setAttribute('aria-label', text);
    }

    // ── Hover, pin, walk, readout ───────────────────────────────────────────

    onPlotHover({ source, latent, bin }) {
        this.hover = { source, latent: [latent?.[0] ?? null, latent?.[1] ?? null], count: bin?.count ?? null };
        this.markDirty();
    }

    onPlotClick({ source, latent }) {
        const shown = this.shownFor(source, latent);
        if (!shown.length) return;
        this.pin = { z: this.hoverLatent(shown), label: 'Pinned' };
        this.updatePin();
        this.markDirty();
    }

    shownFor(source, latent) {
        const x = latent?.[0], y = latent?.[1];
        const shown = [];
        if (source === 'plot') {
            if (Number.isFinite(x)) shown.push({ axis: this.axisX, value: x });
            if (this.is2D && Number.isFinite(y)) shown.push({ axis: this.axisY, value: y });
        } else if (source === 'marginX') {
            if (Number.isFinite(x)) shown.push({ axis: this.axisX, value: x });
        } else if (source === 'marginY' && this.is2D) {
            const v = Number.isFinite(y) ? y : x;
            if (Number.isFinite(v)) shown.push({ axis: this.axisY, value: v });
        }
        return shown;
    }

    hoverLatent(shown) {
        return S.composeHoverLatent({ layout: this.layout, shown });
    }

    /** The hover plane of axes (a, b | null), cached: { key, cx, cy } with minNormLatent = x·cx + y·cy. */
    planeFor(a, b = null) {
        const key = `${a},${b ?? '-'}`;
        let plane = this.planes.get(key);
        if (!plane) {
            plane = { key, ...planeCoefficients(this.layout, a, b) };
            this.planes.set(key, plane);
        }
        return plane;
    }

    /**
     * The plane and coordinates that show a pointer latent: the displayed pair's plane; on a marginal (one shown axis)
     * the pair's plane too when that axis alone gives the same coefficients, else the axis' own plane.
     */
    hoverPlane(shown) {
        const pair = this.planeFor(this.axisX, this.is2D ? this.axisY : null);
        if (shown.length === 2) return { ...pair, x: shown[0].value, y: shown[1].value };
        const [only] = shown;
        const single = this.planeFor(only.axis);
        if (only.axis === this.axisX && sameVector(single.cx, pair.cx)) return { ...pair, x: only.value, y: 0 };
        if (this.is2D && only.axis === this.axisY && sameVector(single.cx, pair.cy)) return { ...pair, x: 0, y: only.value };
        return { ...single, x: only.value, y: 0 };
    }

    /** The axis a generator's card walks along: its informative axis (the sum when only that is informative). */
    walkAxis(k) {
        return this.symmetric ? informativeAxis(this.layout, k) : k;
    }

    walkSdOf(axis) {
        if (!this.walkSds.has(axis)) {
            let sd = null;
            if (this.density) {
                try { sd = axisSd(this.density, this.layout, axis); } catch { sd = null; }
            }
            if (!(sd > 0)) sd = this.axisStats?.[axis]?.sd;
            this.walkSds.set(axis, sd > 0 ? sd : 1);
        }
        return this.walkSds.get(axis);
    }

    walkCoordinate(now, axis) {
        const sd = this.walkSdOf(axis);
        const elapsed = now - this.walk.start;
        if (this.reducedMotion) {
            const steps = [-2, 0, 2];
            return steps[Math.floor(elapsed / 1000) % steps.length] * sd;
        }
        return 2 * sd * Math.sin(2 * Math.PI * elapsed / WALK_PERIOD);
    }

    /** What the viewer shows now: the pointer, a component walk, the pin, or the mean, in that order. */
    currentDisplay(now = performance.now()) {
        const D = this.D;
        if (this.hover && this.layout) {
            const shown = this.shownFor(this.hover.source, this.hover.latent);
            if (shown.length) return {
                z: this.hoverLatent(shown), source: 'Pointer', shown: shown.map(s => s.axis),
                count: this.hover.source === 'plot' ? this.hover.count : null,
                plane: this.symmetric ? this.hoverPlane(shown) : null
            };
        }
        if (this.walk && this.layout) {
            if (this.walk.k == null) return { z: new Float64Array(D), source: 'Mean (z = 0)', walk: null, mean: true };
            const axis = this.walkAxis(this.walk.k);
            const t = this.walkCoordinate(now, axis);
            const plane = this.planeFor(axis);
            const z = plane.cx.map(c => c * t);
            return {
                z, source: S.walkLabel(this.layout, axis, { population: !!this.density }), walk: axis,
                plane: this.symmetric ? { ...plane, x: t, y: 0 } : null
            };
        }
        if (this.pin) return { z: this.pin.z, source: this.pin.label };
        if (this.meansPending) return { z: new Float64Array(D), source: `Selection ${this.meansPending.number} reference: averaging its rows…`, mean: true };
        return { z: new Float64Array(D), source: 'Mean (z = 0)', mean: true };
    }

    markDirty() {
        if (this.disposed || this.raf || typeof requestAnimationFrame === 'undefined') return;
        this.raf = requestAnimationFrame(now => this.frame(now));
    }

    frame(now) {
        this.raf = 0;
        if (this.disposed) return;
        const display = this.currentDisplay(now);
        this.lastDisplay = display;
        if (this.basis) this.showOnViewer(display);
        this.renderReadout(display);
        this.updateWalkMarker(display);
        if (this.walk?.k != null) this.markDirty();
    }

    get planeUsable() {
        return this.symmetric && !this.planeBroken && typeof this.basis?.setPlane === 'function' &&
            typeof this.basis?.setCoordinates === 'function';
    }

    /**
     * Sends the display to the viewer. Under symmetry, pointer and walk latents go through the hover plane (one plane
     * per displayed pair or walked axis, then only coordinates); pins and references are composed in full
     * (setLatent); the mean is the plane at (0, 0) when one is set. One site: setLatent, as round 2.
     */
    showOnViewer(display) {
        try {
            if (display.plane && this.planeUsable) {
                const plane = display.plane;
                if (this.basisPlane !== plane.key) {
                    quiet(this.basis.setPlane(plane.cx, plane.cy), 'setPlane');
                    this.basisPlane = plane.key;
                    this.sentKey = null;
                }
                const key = `p:${plane.key}:${plane.x},${plane.y}`;
                if (key !== this.sentKey) {
                    quiet(this.basis.setCoordinates(plane.x, plane.y), 'setCoordinates');
                    this.sentKey = key;
                }
                return;
            }
            if (display.mean && this.basisPlane && this.planeUsable) {
                const key = `p:${this.basisPlane}:0,0`;
                if (key !== this.sentKey) {
                    quiet(this.basis.setCoordinates(0, 0), 'setCoordinates');
                    this.sentKey = key;
                }
                return;
            }
            const key = `z:${latentKey(display.z)}`;
            if (key !== this.sentKey) {
                quiet(this.basis.setLatent(Array.from(display.z)), 'setLatent');
                this.sentKey = key;
            }
        } catch (error) {
            if (display.plane && this.planeUsable) {
                // The plane path failed (an older viewer, or maps it cannot rotate): compose latents instead.
                console.warn('pca3d hover plane:', error);
                this.planeBroken = true;
                this.basisPlane = null;
                this.sentKey = null;
                this.showOnViewer({ ...display, plane: null });
                return;
            }
            console.warn('pca3d setLatent:', error);
        }
    }

    /** A walk along a displayed axis shows where it is: a dot on the plot, a line on that axis' marginal. */
    updateWalkMarker(display) {
        if (!this.plot || !this.layout) return;
        const axis = display.walk;
        const role = axis == null ? null : axis === this.axisX ? 'x' : this.is2D && axis === this.axisY ? 'y' : null;
        this.plot.setMarker(role ? {
            x: axisValue(this.layout, display.z, this.axisX),
            y: this.is2D ? axisValue(this.layout, display.z, this.axisY) : null,
            axis: role
        } : null);
    }

    renderReadout(display) {
        if (!this.readoutSource) return;
        const setText = (node, text) => { if (node.textContent !== text) node.textContent = text; };
        setText(this.readoutSource, display.source);
        if (this.symmetric) this.renderReadoutLines(display.z);
        else {
            for (let k = 0; k < this.zSpans.length; k++) {
                const span = this.zSpans[k];
                const hidden = display.shown ? !display.shown.includes(k) : false;
                span.classList.toggle('pca3d-z-hidden', hidden);
                setText(span.children[0], (hidden ? '·' : '') + this.axesInfo[k].label);
                setText(span.children[1], formatLatent(display.z[k]));
            }
        }
        const count = display.count == null ? ''
            : this.symmetric ? `${S.formatCount(display.count)} point${display.count === 1 ? '' : 's'}` : `bin count ${S.formatCount(display.count)}`;
        setText(this.readoutCount, count);
        this.unpinButton.hidden = !this.pin;
    }

    /**
     * "PC1  Σ/√2 0.503 · s1 0.712 · s2 0.000" per generator with a nonzero coordinate (contract §3.4; the sum axis is the
     * site sum over √G, said so, or the sum reads smaller than its own terms).
     */
    renderReadoutLines(z) {
        const key = latentKey(z);
        if (key === this.readoutKey) return;
        this.readoutKey = key;
        const lines = S.readoutLines(this.layout, z).map(line => {
            const parts = [`${line.sumLabel}${line.sumScale ?? ''} ${formatLatent(line.sum)}`, ...line.sites.map(s => `s${s.site + 1} ${formatLatent(s.value)}`)];
            if (line.truncated) parts.push('…');
            return el('span', { class: 'pca3d-z', title: S.sumAxisTooltip(this.layout, line.generator) },
                el('span', { class: 'pca3d-z-label', text: line.label }), ' ', el('span', { class: 'pca3d-z-value', text: parts.join(' · ') }));
        });
        this.readoutValues.replaceChildren(...lines);
    }

    updatePin() {
        if (!this.plot) return;
        if (!this.pin || !this.is2D) {
            this.plot.setPin(null);
        } else {
            const [first, ...mates] = S.pinMarkers(this.layout, this.pin.z, this.axisX, this.axisY);
            this.plot.setPin([first.x, first.y], mates.map(m => [m.x, m.y]));
        }
        this.renderLegend();
    }

    unpin() {
        this.pin = null;
        this.updatePin();
        this.markDirty();
    }

    startWalk(k) {
        this.walk = { k, start: performance.now() };
        this.markDirty();
    }

    stopWalk(k) {
        if (this.walk && this.walk.k === k) this.walk = null;
        this.markDirty();
    }

    showReference(index) {
        if (this.evaluationPending) {
            this.bars.set('reference', { intent: 'info', text: 'The particles are still being counted; show the reference again in a moment.' });
            return;
        }
        this.bars.remove('reference');
        const count = this.counts?.perGate?.[index] ?? 0;
        if (!(count > 0)) {
            this.bars.set('reference', {
                intent: 'info',
                text: `This selection holds no ${this.symmetric ? 'rows' : 'particles'} of its own, so it has no reference map yet.`
            });
            return;
        }
        const means = this.gateMeansByPoses?.[this.posesNow]?.[index];
        if (!means) {
            // Means of large selections are computed on demand (the menu item shows a spinner until they arrive).
            if (!this.withMeans) this.requestMeans(index);
            else this.bars.set('reference', { intent: 'info', text: 'This selection has no mean latent yet; show the reference again in a moment.' });
            return;
        }
        // The pin follows its gate: recounted after every change of the draft (refreshReferencePin).
        this.pin = { z: S.gateReferenceLatent(means, this.layout, this.posesNow), gateId: this.gates[index].id, count };
        this.refreshReferencePin();
    }

    /** Asks the worker for the gate means of the current draft; then shows gate `index`'s reference (unless quiet). */
    requestMeans(index, { quiet: silent = false } = {}) {
        const gate = this.gates[index];
        if (!gate || !this.engine) return;
        if (this.evaluationPending) {
            // Asked again once the counts of the current draft are in (evaluate → meansAfterEvaluation).
            if (!silent) this.meansWanted = gate.id;
            return;
        }
        let selection;
        try { selection = compileSelection(this.selection(), this.layout).source; }
        catch { return; }
        const serial = this.evalSerial;
        const pending = { gateId: gate.id, number: index + 1, serial, silent };
        this.meansPending = pending;
        if (!silent) this.renderGateList(); // the menu item's spinner
        this.markDirty();
        const settle = () => {
            if (this.meansPending !== pending) return false;
            this.meansPending = null;
            if (!silent) this.renderGateList();
            this.markDirty();
            return true;
        };
        this.engine.means(selection).then(reply => {
            if (this.disposed || !settle()) return;
            const i = this.gates.findIndex(g => g.id === pending.gateId);
            if (serial !== this.evalSerial) {
                // The draft changed meanwhile: these means are of another selection.
                if (silent) this.refreshReferencePin();
                else if (i >= 0) this.requestMeans(i);
                return;
            }
            this.gateMeansByPoses = reply.gateMeansByPoses ?? null;
            if (silent) this.refreshReferencePin();
            else if (i >= 0) this.showReference(i);
        }, error => {
            if (this.disposed || !settle()) return;
            if (isAbort(error) || error?.aborted) {
                // Stopped by a newer evaluation: ask again for its draft.
                if (!silent && this.gates.some(g => g.id === pending.gateId)) this.meansWanted = pending.gateId;
                return;
            }
            this.bars.set('reference', { intent: 'error', text: `The selection means could not be computed: ${error?.message ?? error}` });
        });
    }

    /** After the latest counts are in: a reference asked for while they were pending is asked for again. */
    meansAfterEvaluation() {
        const wanted = this.meansWanted;
        if (!wanted || this.evaluationPending) return;
        this.meansWanted = null;
        const i = this.gates.findIndex(g => g.id === wanted);
        if (i >= 0) this.showReference(i);
    }

    /**
     * A gate reference pin after a change of the draft: relabelled with the gate's number, its reference latent and
     * count taken from the latest counts once they are in (means of large selections asked for again), and dropped
     * with its gate (or once the gate owns no rows).
     */
    refreshReferencePin() {
        const pin = this.pin;
        if (!pin?.gateId) return;
        const index = this.gates.findIndex(g => g.id === pin.gateId);
        if (index < 0) { this.unpin(); return; }
        if (!this.evaluationPending && this.counts?.perGate?.length === this.gates.length) {
            const count = this.counts.perGate[index];
            if (!(count > 0)) { this.unpin(); return; }
            const means = this.gateMeansByPoses?.[this.posesNow]?.[index];
            pin.count = count;
            if (means) {
                pin.z = S.gateReferenceLatent(means, this.layout, this.posesNow);
                pin.stale = false;
            } else if (!this.withMeans) {
                pin.stale = true;
                if (!this.meansPending) this.requestMeans(index, { quiet: true });
            } else {
                this.unpin();
                return;
            }
        }
        pin.label = S.referenceLabel(index, pin.count, this.posesNow, this.G, { invariant: !!this.gateInvariant(this.gates[index]) }) + (pin.stale ? ' (updating…)' : '');
        this.updatePin();
        this.markDirty();
    }

    // ── Tools and keys ──────────────────────────────────────────────────────

    setTool(tool) {
        if (!this.tools?.includes(tool)) return;
        this.tool = tool;
        this.updateToolButtons();
    }

    updateToolButtons() {
        const full = this.gates.length >= this.limits.maxGates;
        this.plot?.setTool(full ? 'none' : this.tool);
        this.plot?.setDrawColor(S.nextGateColor(this.gates, this.nextGateNumber));
        if (this.toolDropdown) {
            this.syncingTool = true;
            try { setDropdownValue(this.toolDropdown, this.tool); } finally { this.syncingTool = false; }
            setDisabled(this.toolDropdown, full);
        }
        if (this.toolLimitTip) this.toolLimitTip.hidden = !full;
        // The slab tool draws on the marginals only: the stylesheet highlights them and dims the 2D plot.
        if (this.root) this.root.dataset.tool = this.tool;
    }

    onKeyDown(event) {
        const target = event.target;
        const typing = target?.closest?.('fluent-text-input, input, textarea, fluent-dropdown, fluent-dialog');
        if (event.key === 'Escape') {
            // Escape in a field, list, menu or the dialog belongs to that control, not to the pin.
            if (typing || target?.closest?.('fluent-menu')) return;
            // The plot cancels a drawing in progress itself (before this handler); otherwise Escape unpins.
            if (this.plot?.cancelDrawing?.()) return;
            if (this.pin) this.unpin();
            return;
        }
        if (typing || event.ctrlKey || event.metaKey || event.altKey || !this.plot) return;
        const tool = TOOL_KEYS[event.key?.toLowerCase()];
        if (tool && this.tools?.includes(tool)) {
            this.setTool(tool);
            event.preventDefault();
        }
    }

    // ── Gates, filters, counts ──────────────────────────────────────────────

    selection({ preview = true } = {}) {
        const gates = this.gates.map(g => (preview && this.slabPreview && g.id === this.slabPreview.gateId ? { ...g, slab: this.slabPreview.slab } : g));
        return { gates, combine: 'union', filters: S.plainFilters(this.filters) };
    }

    applySelection(selection, nextGateNumber) {
        const plain = S.plainSelection(selection);
        for (const gate of plain.gates) gate.name = oneLine(gate.name);
        this.gates = plain.gates;
        this.filters = {
            amplitudeMin: plain.filters.amplitudeMin ?? null,
            amplitudeMax: plain.filters.amplitudeMax ?? null,
            halves: plain.filters.halves ?? null
        };
        this.nextGateNumber = Math.max(nextGateNumber ?? 1, 1);
    }

    addGate(drawn) {
        if (this.gates.length >= this.limits.maxGates) {
            this.bars.set('limit', { intent: 'warning', text: `An export holds at most ${this.limits.maxGates} selections; delete one to draw another.` });
            return;
        }
        if (drawn.shape === 'polygon' && !S.lassoFits(this.gates, drawn.points?.length ?? 0, this.limits)) {
            const total = this.gates.reduce((n, g) => n + (g.shape === 'polygon' ? g.points.length : 0), 0) + (drawn.points?.length ?? 0);
            this.bars.set('limit', {
                intent: 'warning',
                text: `This lasso would bring the lassos to ${S.formatCount(total)} vertices, more than the ${S.formatCount(this.limits.maxTotalVertices)} an export carries. Draw it with fewer turns or remove a lasso.`
            });
            return;
        }
        // A slab drawn on another site's marginal reads site 1 first: same particles, the matched site as site 1.
        const canonical = this.symmetric ? canonicalizeGate(this.layout, drawn).gate : drawn;
        const number = this.nextGateNumber;
        const gate = S.plainGate({
            ...canonical,
            id: this.uniqueGateId(),
            name: `Selection ${number}`,
            color: S.nextGateColor(this.gates, number),
            invert: false
        });
        try {
            compileSelection({ gates: [...this.gates, gate], combine: 'union', filters: S.plainFilters(this.filters) }, this.layout);
        } catch (error) {
            this.bars.set('limit', { intent: 'warning', text: `That selection could not be added: ${error.message}` });
            return;
        }
        this.gates.push(gate);
        this.nextGateNumber = number + 1;
        this.bars.remove('limit');
        this.updateToolButtons();
        this.renderGateList();
        this.selectionChanged();
    }

    uniqueGateId() {
        const ids = new Set(this.gates.map(g => g.id));
        let id;
        do { id = S.newGateId(); } while (ids.has(id));
        return id;
    }

    previewSlab(gateId, slab) {
        const gate = this.gates.find(g => g.id === gateId);
        if (!gate) return;
        // A cancelled handle drag previews the original slab again: nothing is pending then.
        const same = Math.min(slab.lo, slab.hi) === Math.min(gate.slab.lo, gate.slab.hi) && Math.max(slab.lo, slab.hi) === Math.max(gate.slab.lo, gate.slab.hi);
        this.slabPreview = same ? null : { gateId, slab: { lo: slab.lo, hi: slab.hi } };
        this.updatePlotGates();
        this.evaluate();
    }

    editSlab(gateId, slab) {
        this.slabPreview = null;
        const gate = this.gates.find(g => g.id === gateId);
        if (!gate) return;
        gate.slab = { lo: roundCoordinate(Math.min(slab.lo, slab.hi)), hi: roundCoordinate(Math.max(slab.lo, slab.hi)) };
        this.renderGateList();
        this.selectionChanged();
    }

    setAmplitude(key, input) {
        const text = String(input.value ?? '').trim();
        let value = null;
        if (text !== '') {
            const parsed = Number(text);
            if (!Number.isFinite(parsed) || Math.abs(parsed) > 1e30) {
                input.value = this.filters[key] == null ? '' : String(this.filters[key]);
                return;
            }
            value = roundCoordinate(parsed);
        }
        if (value === this.filters[key]) return;
        this.filters[key] = value;
        this.renderFilters();
        this.filtersChanged();
    }

    renderFilters() {
        if (!this.ampMin) return;
        this.ampMin.value = this.filters.amplitudeMin == null ? '' : String(this.filters.amplitudeMin);
        this.ampMax.value = this.filters.amplitudeMax == null ? '' : String(this.filters.amplitudeMax);
        const range = this.signalScale;
        if (this.signalHistogram && range) {
            const clamp = v => Math.min(range.hi, Math.max(range.lo, v));
            this.signalHistogram.update({
                binSizes: range.binSizes, minRange: range.lo, maxRange: range.hi, stepSize: range.step, minGap: 1,
                selectedRangeStart: clamp(this.filters.amplitudeMin ?? range.lo),
                selectedRangeEnd: clamp(this.filters.amplitudeMax ?? range.hi),
                rangeSelectionEnabled: true, color: '#0078D4'
            });
        }
        const halves = this.filters.halves;
        setRadioValue(this.halvesGroup, halves?.length === 1 ? String(halves[0]) : 'both');
    }

    filtersChanged() {
        this.requestBin();
        this.selectionChanged();
    }

    renderPoses() {
        if (this.posesGroup) setRadioValue(this.posesGroup, this.posesNow);
    }

    /** The draft's pose mode (under symmetry): the counts shown, the references and the export follow it. */
    setPoses(poses) {
        const value = S.normalizePoses(poses);
        if (value === this.poses) { this.renderPoses(); return; }
        this.poses = value;
        this.counts = this.countsByPoses?.[this.posesNow] ?? null;
        this.renderPoses();
        this.renderCounts();
        this.updateExportButton();
        this.updateAria();
        this.refreshReferencePin();
        this.scheduleDraftSave();
    }

    /** After any change of the draft: plot outlines, storage, counts. */
    selectionChanged({ save = true } = {}) {
        this.updatePlotGates();
        this.updateToolButtons();
        if (save) this.scheduleDraftSave();
        this.evaluate();
    }

    evaluate() {
        if (!this.engine || !this.loaded) return;
        const serial = ++this.evalSerial;
        this.updateExportButton();
        let selection;
        try { selection = compileSelection(this.selection(), this.layout).source; }
        catch (error) {
            this.evalApplied = serial;
            this.bars.set('selection', { intent: 'error', text: `The selection is invalid: ${error.message}` });
            this.updateExportButton();
            return;
        }
        // "Counting…" when an evaluation takes a while (latest-wins: shown until the latest one is in).
        this.later(() => { if (!this.disposed && this.evalApplied < serial && this.countingNote) this.countingNote.hidden = false; }, COUNTING_DELAY);
        this.engine.evaluate(selection, { withMeans: this.withMeans }).then(reply => {
            // Any reply newer than the counts on screen is shown, so they keep up while a slab handle drags on a
            // large set (every move asks again); only the latest one ends "pending", which blocks exporting.
            if (this.disposed || serial <= this.evalShown) return;
            this.evalShown = serial;
            if (serial === this.evalSerial) {
                this.evalApplied = serial;
                if (this.countingNote) this.countingNote.hidden = true;
            }
            this.applyEvaluation(reply);
            this.bars.remove('selection');
            this.renderCounts();
            this.updateExportButton();
            this.updateAria();
            this.refreshReferencePin();
            this.meansAfterEvaluation();
        }, error => {
            if (isAbort(error) || this.disposed) return;
            if (serial === this.evalSerial) {
                this.evalApplied = serial;
                if (this.countingNote) this.countingNote.hidden = true;
                this.bars.set('selection', { intent: 'error', text: `The particles could not be counted: ${error.message}` });
                this.updateExportButton();
            }
        });
    }

    /** Counts of both pose modes from an 'evaluated' reply (round-2 replies: one set, for both). */
    countsOf(reply) {
        return reply.countsByPoses ?? (reply.counts ? { repose: reply.counts, original: reply.counts } : null);
    }

    applyEvaluation(reply) {
        this.countsByPoses = this.countsOf(reply);
        this.invariantGates = reply.invariantGates ?? this.gates.map(g => S.gateIsInvariant(this.layout, g));
        this.gateMeansByPoses = reply.gateMeansByPoses ?? (reply.gateMeans ? { repose: reply.gateMeans, original: reply.gateMeans } : null);
        this.counts = this.countsByPoses?.[this.posesNow] ?? null;
    }

    get evaluationPending() {
        return this.evalApplied !== this.evalSerial;
    }

    /** The gate as the plot draws it on the displayed axes, or null (pca3d-explorer-state gateDisplay). */
    displayGateOf(gate) {
        try { return S.gateDisplay(this.layout, gate, this.axisX, this.is2D ? this.axisY : null); }
        catch { return null; }
    }

    displayedGate(gate) {
        return this.displayGateOf(gate) != null;
    }

    updatePlotGates() {
        if (!this.plot) return;
        const shown = [];
        // An export gate the draft holds too (after exporting the draft, or copying an export to it) is drawn once,
        // as the draft's; hovering the export's row still shows its outline.
        const draftKeys = new Set(this.selection().gates.map(S.gateGeometryKey));
        if (this.showExports) {
            for (const exp of this.currentExports()) {
                (exp.selection?.gates ?? []).forEach((gate, index) => {
                    const placed = this.displayGateOf(gate);
                    if (!placed) return;
                    if (this.highlightedExport !== exp.jobId && draftKeys.has(S.gateGeometryKey(gate))) return;
                    shown.push({
                        ...S.plainGate(placed), id: `export:${exp.jobId}:${gate.id}`, number: index + 1, kind: 'export',
                        label: `J${exp.jobId}·${index + 1}`, highlighted: this.highlightedExport === exp.jobId
                    });
                });
            }
        }
        this.selection().gates.forEach((gate, index) => {
            const placed = this.displayGateOf(gate);
            if (!placed) return;
            shown.push({
                ...placed, number: index + 1, kind: 'draft', label: String(index + 1), // the plot prefixes "not " when inverted
                highlighted: this.highlightedGate === gate.id
            });
        });
        this.plot.setGates(shown);
    }

    isDark() {
        const surface = this.side?.isConnected ? getComputedStyle(this.side).backgroundColor : null;
        try { return surface ? isDarkSurface(surface) : false; } catch { return false; }
    }

    swatchColor(hex) {
        try { return gateDisplayColor(hex, this.isDark()); } catch { return hex; }
    }

    /** Whether a gate holds whole particles (trivial-χ sum axes only; contract §2.3). */
    gateInvariant(gate) {
        return this.symmetric && S.gateIsInvariant(this.layout, gate);
    }

    gateShapeText(gate, index) {
        const ax = this.axisLabelOf(gate.axisX);
        const text = gate.shape === 'slab' ? `${SHAPE_NAMES.slab} · ${ax}` : `${SHAPE_NAMES[gate.shape]} · ${ax} × ${this.axisLabelOf(gate.axisY)}`;
        return this.gateInvariant(gate, index) ? `${text} · whole particle` : text;
    }

    /** Labels of the unresolved components a gate is drawn on ([] when all are resolved). */
    unresolvedAxesOf(gate) {
        const axes = gate.shape === 'slab' ? [gate.axisX] : [gate.axisX, gate.axisY];
        return axes.filter(a => this.axesInfo[a] && !this.axesInfo[a].resolved).map(a => this.axesInfo[a].label);
    }

    /**
     * Which control of the gate list has the focus, as { gateId, role, index } (role: name, invert or menu; a menu
     * item counts as its menu), or null: renderGateList rebuilds the rows and puts the focus back.
     */
    gateListFocus() {
        const active = document.activeElement;
        if (!active || !this.gateList?.contains(active)) return null;
        const row = active.closest('.pca3d-gate-row');
        if (!row) return null;
        const role = active.closest('fluent-menu') ? 'menu' : active.closest('[data-action="invert"]') ? 'invert' : 'name';
        return { gateId: row.dataset.gateId, role, index: [...this.gateList.children].indexOf(row) };
    }

    restoreGateListFocus(focus) {
        if (!focus) return;
        const rows = [...this.gateList.children];
        // The same gate's control; for a deleted gate, the menu of the gate now in its place (or the one before).
        let row = rows.find(r => r.dataset.gateId === focus.gateId);
        let role = focus.role;
        if (!row) {
            row = rows[Math.min(focus.index, rows.length - 1)];
            role = 'menu';
        }
        const target = !row ? this.plotCanvas
            : role === 'invert' ? row.querySelector('[data-action="invert"]')
                : role === 'menu' ? row.querySelector('.pca3d-gate-menu [slot="trigger"]')
                    : row.querySelector('fluent-text-input');
        try { target?.focus({ preventScroll: true }); } catch { /* not focusable */ }
    }

    renderGateList() {
        if (!this.gateList) return;
        this.updateToolButtons();
        const focus = this.gateListFocus();
        this.gateRows = [];
        this.gateList.replaceChildren();
        this.gateHint.hidden = this.gates.length > 0;
        // The pose mode decides what the gates' counts and exports hold: shown once there is a gate.
        if (this.posesBox) this.posesBox.hidden = this.gates.length === 0;
        this.gates.forEach((gate, index) => {
            const number = el('span', { class: 'pca3d-gate-number', text: String(index + 1), 'aria-hidden': 'true' });
            number.style.background = this.swatchColor(gate.color);
            const name = el('fluent-text-input', { size: 'small', maxlength: String(this.limits.maxNameLength), 'aria-label': `Name of selection ${index + 1}` });
            name.value = gate.name;
            name.addEventListener('input', () => {
                gate.name = oneLine(name.value).slice(0, this.limits.maxNameLength);
                this.scheduleDraftSave();
                this.renderCounts();
                this.updateExportButton();
            });
            name.addEventListener('change', () => {
                if (!String(gate.name).trim()) {
                    gate.name = `Selection ${index + 1}`;
                    name.value = gate.name;
                    this.scheduleDraftSave();
                    this.renderCounts();
                    this.updateExportButton();
                }
            });
            const shape = el('span', {
                class: 'pca3d-gate-shape pca3d-secondary', text: this.gateShapeText(gate, index),
                title: this.symmetric ? S.gateAxesTooltip(this.layout, gate) : null
            });
            const meta = el('div', { class: 'pca3d-gate-meta' }, shape);
            const unresolved = this.unresolvedAxesOf(gate);
            if (unresolved.length)
                meta.append(el('fluent-badge', {
                    appearance: 'tint', color: 'warning', size: 'small',
                    title: `${unresolved.join(' and ')} ${unresolved.length === 1 ? 'is' : 'are'} not resolved beyond the null-artefact shell: this selection likely selects by noise.`
                }, `uses unresolved ${unresolved.join(', ')}`));
            // Per-site axes of a rank-1 component: its sites move as one, so they show noise.
            const noise = this.symmetric ? S.noiseSiteAxes(this.layout, gate) : [];
            if (noise.length)
                meta.append(el('fluent-badge', {
                    appearance: 'tint', color: 'warning', size: 'small',
                    title: `${noise.map(a => a.label).join(' and ')}: PC${noise[0].generator + 1} has closure rank 1, so its sites move as one ` +
                        `and a per-site coordinate shows noise, not a state. Use ${noise[0].sum} instead.`
                }, `${noise.map(a => a.label).join(', ')}: per-site noise`));
            // Particles this gate shares with earlier gates at other site relabellings (re-posed rows): renderCounts.
            const sharedBox = el('span', { class: 'pca3d-gate-shared' });
            if (this.symmetric) meta.append(sharedBox);
            if (!this.displayedGate(gate))
                meta.append(button('Show', { appearance: 'subtle', title: 'Show these axes', onClick: () => this.showGateAxes(gate) }));
            const counts = el('span', { class: 'pca3d-gate-counts' });
            const invertTitle = this.symmetric && !this.gateInvariant(gate, index)
                ? `Select the relabellings outside this selection (${S.PER_SITE_INVERT_TEXT})`
                : 'Select the particles outside this selection';
            const invert = el('fluent-toggle-button', { size: 'small', title: invertTitle, 'data-action': 'invert' }, 'Invert');
            const menu = this.gateMenu(gate, index);
            const row = el('div', { class: 'pca3d-gate-row', role: 'listitem', 'data-gate-id': gate.id },
                number, name, invert, menu, meta, counts);
            row.addEventListener('pointerenter', () => { this.highlightedGate = gate.id; this.updatePlotGates(); });
            row.addEventListener('pointerleave', () => { if (this.highlightedGate === gate.id) { this.highlightedGate = null; this.updatePlotGates(); } });
            this.gateList.append(row);
            syncToggle(invert, gate.invert);
            this.gateRows.push({ gate, counts, swatch: number, sharedBox, sharedKey: null });
        });
        this.restoreGateListFocus(focus);
        this.renderCounts();
    }

    gateMenu(gate, index) {
        const item = (text, onClick, { disabled = false, start = null, end = null, checked = null } = {}) => {
            const mi = el('fluent-menu-item', { disabled, role: checked == null ? null : 'menuitemradio', checked: checked === true }, start, text, end);
            mi.addEventListener('click', () => { if (!disabled) onClick(); });
            return mi;
        };
        const list = el('fluent-menu-list');
        const computing = this.meansPending?.gateId === gate.id;
        list.append(
            item('Show reference', () => this.showReference(index), {
                end: computing ? el('fluent-spinner', { size: 'tiny', slot: 'end', 'aria-label': 'Averaging the selection\'s rows' }) : null
            }),
            item('Show axes', () => this.showGateAxes(gate), { disabled: this.displayedGate(gate) }),
            item('Move up', () => this.moveGate(index, -1), { disabled: index === 0 }),
            item('Move down', () => this.moveGate(index, 1), { disabled: index === this.gates.length - 1 }),
            el('fluent-divider'));
        S.GATE_COLORS.forEach((color, slot) => {
            const swatch = el('span', { class: 'pca3d-swatch', slot: 'start', 'aria-hidden': 'true' });
            swatch.style.background = this.swatchColor(color);
            const name = GATE_PALETTE[slot]?.name ?? `Colour ${slot + 1}`;
            list.append(item(name, () => { gate.color = color; this.renderGateList(); this.selectionChanged(); },
                { start: swatch, checked: gate.color.toLowerCase() === color.toLowerCase() }));
        });
        list.append(el('fluent-divider'), item('Delete', () => this.deleteGate(index)));
        // A plain button: Fluent's menu button adds a chevron beside the "⋯".
        const trigger = el('fluent-button', { slot: 'trigger', appearance: 'subtle', size: 'small', 'icon-only': true, 'aria-label': `More actions for selection ${index + 1}`, 'aria-haspopup': 'menu' }, '⋯');
        return el('fluent-menu', { class: 'pca3d-gate-menu' }, trigger, list);
    }

    showGateAxes(gate) {
        if (this.A === 1) return;
        this.setAxes(...S.showAxesFor(this.layout, gate, this.axisX, this.axisY));
    }

    moveGate(index, delta) {
        const to = index + delta;
        if (to < 0 || to >= this.gates.length) return;
        const [gate] = this.gates.splice(index, 1);
        this.gates.splice(to, 0, gate);
        this.renderGateList();
        this.selectionChanged();
        this.refreshReferencePin();
    }

    deleteGate(index) {
        const previous = { selection: this.selection({ preview: false }), nextGateNumber: this.nextGateNumber };
        const [gate] = this.gates.splice(index, 1);
        if (!gate) return;
        if (this.highlightedGate === gate.id) this.highlightedGate = null;
        if (this.slabPreview?.gateId === gate.id) this.slabPreview = null;
        this.renderGateList();
        this.selectionChanged();
        this.refreshReferencePin();
        this.bars.set('deleted', {
            intent: 'info', text: `Deleted ${gate.name || `gate ${index + 1}`}.`,
            actions: [{
                label: 'Undo', onClick: () => {
                    this.applySelection(previous.selection, previous.nextGateNumber);
                    this.slabPreview = null;
                    this.renderGateList();
                    this.renderFilters();
                    this.selectionChanged();
                    this.bars.remove('deleted');
                }
            }]
        });
    }

    renderCounts() {
        if (!this.countsBody) return;
        const c = this.counts;
        const P = this.loaded?.particles ?? 0;
        const several = this.gates.length > 1;
        const sites = this.G, poses = this.posesNow;
        const ready = c && c.perGate.length === this.gates.length;
        const shared = ready && this.symmetric && poses === 'repose' ? S.sharedParticles(this.countsByPoses) : [];
        for (const [g, row] of (this.gateRows ?? []).entries()) {
            this.renderSharedBadge(row, shared[g] ?? null);
            if (!ready) { row.counts.textContent = '…'; continue; }
            const n = c.perGate[g];
            const invariant = this.gateInvariant(row.gate, g);
            const line = S.gateLine(c, g, { sites, poses, invariant });
            row.counts.textContent = `${line.value} · ${S.formatPercent(this.symmetric ? c.perGateParticles?.[g] ?? n : n, c.eligible)}`;
            row.counts.classList.toggle('pca3d-empty', !(n >= 1));
            // An invariant gate's rows, and every gate's at original poses, are particles.
            const unit = !this.symmetric || invariant || poses === 'original' ? 'particles' : 'rows';
            row.counts.title = n >= 1
                ? several ? `Own ${unit}: one in several selections belongs to the first` : ''
                : `No ${unit} of its own: empty or covered by earlier selections`;
        }
        if (!c) { this.countsBody.replaceChildren(el('p', { class: 'pca3d-secondary', text: 'Counting…' })); return; }
        const rows = [];
        if (this.gates.length) {
            const table = S.countsTable(c, ready ? this.gates.length : 0, { sites, poses });
            const tr = (label, cells, cls) => el('tr', { class: cls },
                el('th', { scope: 'row', text: label }), ...cells.map(text => el('td', { text })));
            const body = [tr('Selected', table.selected, 'pca3d-count-selected')];
            table.gates.forEach((cells, g) => body.push(tr(`${g + 1} ${this.gates[g].name}`, cells, 'pca3d-count-gate')));
            body.push(tr('Complement', table.complement, 'pca3d-count-complement'));
            rows.push(el('table', { class: 'pca3d-count-table' },
                el('thead', {}, el('tr', {}, el('th', {}), ...table.columns.map(text => el('th', { scope: 'col', text })))),
                el('tbody', {}, ...body)));
        }
        rows.push(el('div', { class: 'pca3d-count-eligible pca3d-secondary', text: `${S.formatCount(c.eligible)} / ${S.formatCount(P)} eligible particles` }));
        this.countsBody.replaceChildren(...rows);
        let announcement;
        if (!this.gates.length) announcement = `${S.formatCount(c.eligible)} eligible particles.`;
        else if (this.symmetric && poses === 'repose')
            announcement = `${S.formatCount(c.union)} rows from ${S.formatCount(c.unionParticles)} particles selected, ${S.formatCount(c.complement)} in the complement, of ${S.formatCount(c.eligible)} eligible particles.`;
        else announcement = `${S.formatCount(c.unionParticles ?? c.union)} particles selected, ${S.formatCount(c.complement)} in the complement, of ${S.formatCount(c.eligible)} eligible.`;
        this.announceCounts(announcement);
    }

    /**
     * A gate row's chip for the particles it shares with earlier gates at other site relabellings (re-posed rows):
     * a warning when they are all of its particles (a mirrored gate: the same state seen from another site).
     */
    renderSharedBadge(row, shared) {
        if (!row.sharedBox) return;
        const key = shared && shared.shared > 0 ? `${shared.shared}/${shared.particles}` : '';
        if (key === row.sharedKey) return;
        row.sharedKey = key;
        if (!key) { row.sharedBox.replaceChildren(); return; }
        const n = S.formatCount(shared.particles);
        row.sharedBox.replaceChildren(shared.all
            ? el('fluent-badge', {
                appearance: 'tint', color: 'warning', size: 'small', 'data-shared': 'all',
                title: `All ${n} of this selection's particles are in earlier selections too, at other site relabellings: its re-posed rows ` +
                    'are the same images at other poses. A selection that mirrors an earlier one (swapped sites, or the other side ' +
                    'of 0 on a Σ± axis) is that selection\'s state seen from another site, not a second state.'
            }, 'same particles as earlier selections')
            : el('fluent-badge', {
                appearance: 'tint', color: 'informative', size: 'small', 'data-shared': 'some',
                title: `${S.formatCount(shared.shared)} of this selection's ${n} particles are in earlier selections too, at other site relabellings.`
            }, `${S.formatCount(shared.shared)} shared with earlier selections`));
    }

    /** Announces the counts' summary once it has settled for a moment, and only when it changed. */
    announceCounts(text) {
        if (!this.countsLive) return;
        if (this.announceTimer) { clearTimeout(this.announceTimer); this.timers.delete(this.announceTimer); }
        this.announceTimer = this.later(() => {
            this.announceTimer = null;
            if (this.countsLive.textContent !== text) this.countsLive.textContent = text;
        }, 600);
    }

    // ── Drafts and view preferences ─────────────────────────────────────────

    scheduleDraftSave() {
        if (this.draftTimer) clearTimeout(this.draftTimer);
        this.timers.delete(this.draftTimer);
        this.draftTimer = this.later(() => { this.draftTimer = null; this.saveDraft(); }, SAVE_DELAY);
    }

    saveDraft() {
        if (!this.loaded) return;
        storage.set(S.draftKey(this.data), S.serializeDraft(this.selection({ preview: false }), this.nextGateNumber, this.poses));
    }

    saveView() {
        if (this.viewTimer) clearTimeout(this.viewTimer);
        this.timers.delete(this.viewTimer);
        this.viewTimer = this.later(() => { this.viewTimer = null; this.writeView(); }, SAVE_DELAY);
    }

    writeView() {
        if (!this.loaded) return;
        storage.set(S.viewKey(this.data), S.serializeView({
            axes: [this.axisX, this.axisY], scale: this.scale, contours: this.showContours, exports: this.showExports
        }, this.data.resultStamp));
    }

    flushSaves() {
        if (this.draftTimer) { clearTimeout(this.draftTimer); this.draftTimer = null; this.saveDraft(); }
        if (this.viewTimer) { clearTimeout(this.viewTimer); this.viewTimer = null; this.writeView(); }
    }

    // ── Existing exports ────────────────────────────────────────────────────

    setExports(exports) {
        this.exports = Array.isArray(exports) ? exports : [];
        if (!this.exportsList) return;
        this.renderExports();
        this.updatePlotGates();
    }

    currentExports() {
        const stamp = String(this.data.resultStamp ?? '');
        return this.exports.filter(e => String(e.sourceResultStamp ?? '') === stamp);
    }

    renderExports() {
        if (!this.exportsList) return;
        const stamp = String(this.data.resultStamp ?? '');
        const current = this.exports.filter(e => String(e.sourceResultStamp ?? '') === stamp);
        const earlier = this.exports.filter(e => String(e.sourceResultStamp ?? '') !== stamp);
        this.exportsSection.hidden = this.exports.length === 0;
        const badge = status => {
            const color = status === 'Finished' ? 'success' : status === 'Failed' ? 'danger' : 'informative';
            return el('fluent-badge', { appearance: 'tint', color, size: 'small' }, status ?? '');
        };
        const row = (exp, isCurrent) => {
            const counts = S.exportCountsText(exp);
            const exported = exp.selectedCount != null || exp.complementCount != null
                ? `Exported ${exp.selectedCount != null ? S.formatCount(exp.selectedCount) : '–'} · ${exp.complementCount != null ? S.formatCount(exp.complementCount) : '–'}`
                : '';
            const item = el('div', { class: 'pca3d-export-row', role: 'listitem', 'data-job-id': String(exp.jobId) },
                el('div', { class: 'pca3d-export-head' }, el('span', { class: 'pca3d-export-name', text: `J${exp.jobId} ${exp.name ?? ''}` }), badge(exp.status)),
                counts ? el('div', { class: 'pca3d-secondary', text: counts }) : null,
                exported ? el('div', { class: 'pca3d-secondary', text: exported }) : null);
            if (isCurrent) {
                item.append(button('Copy to draft', { appearance: 'subtle', onClick: () => this.copyExport(exp) }));
                item.addEventListener('pointerenter', () => { this.highlightedExport = exp.jobId; this.updatePlotGates(); });
                item.addEventListener('pointerleave', () => { if (this.highlightedExport === exp.jobId) { this.highlightedExport = null; this.updatePlotGates(); } });
            }
            return item;
        };
        const list = rows => el('div', { class: 'pca3d-exports-items', role: 'list' }, rows);
        const children = current.length ? [list(current.map(e => row(e, true)))] : [];
        if (earlier.length)
            children.push(el('h4', { class: 'pca3d-secondary', text: 'From earlier results' }), list(earlier.map(e => row(e, false))));
        this.exportsList.replaceChildren(...children);
        // The plot's export outlines are of the current results only.
        if (this.exportsField) this.exportsField.hidden = current.length === 0;
        this.updateExportButton();
    }

    copyExport(exp) {
        let copied;
        try {
            copied = S.copyExportToDraft(exp);
            compileSelection(copied.selection, this.layout);
        } catch (error) {
            this.bars.set('copy', { intent: 'error', text: `J${exp.jobId}'s selection could not be copied: ${error.message}` });
            return;
        }
        const previous = { selection: this.selection({ preview: false }), nextGateNumber: this.nextGateNumber, poses: this.poses };
        const restore = state => {
            this.applySelection(state.selection, state.nextGateNumber);
            if (this.symmetric) this.poses = state.poses;
            this.slabPreview = null;
            this.renderGateList();
            this.renderFilters();
            this.renderPoses();
            this.requestBin();
            this.selectionChanged();
        };
        restore({ selection: copied.selection, nextGateNumber: Math.max(this.nextGateNumber, copied.selection.gates.length + 1), poses: copied.poses });
        this.bars.set('copy', {
            intent: 'success', text: `Draft replaced by J${exp.jobId}'s selection.`,
            actions: [{ label: 'Undo', onClick: () => { restore(previous); this.bars.remove('copy'); } }]
        });
    }

    // ── Export ──────────────────────────────────────────────────────────────

    exportBlocker() {
        if (!this.dotnet) return 'Export needs Relay.';
        if (this.exportPending) return 'An export is being created…';
        return S.exportBlocker({ canExport: this.data.canExport === true, gates: this.gates, counts: this.counts, pending: this.evaluationPending, sites: this.G })
            ?? S.checkLimits(this.selection(), this.limits);
    }

    updateExportButton() {
        if (!this.exportButton) return;
        const blocker = this.exportBlocker();
        setDisabled(this.exportButton, blocker != null);
        // Not a blocker: exporting the same selection again is allowed, but rarely meant.
        const same = blocker ? null : S.matchingExport(this.selection({ preview: false }), this.currentExports(), this.symmetric ? this.posesNow : null);
        const hint = this.gates.length === 0 ? null : blocker ?? (same ? `Same selection as J${same.jobId}; exporting again makes a copy.` : null);
        this.exportHint.textContent = hint ?? '';
        this.exportHint.hidden = hint == null;
        if (this.exportTip) {
            this.exportTip.textContent = blocker ?? '';
            this.exportTip.hidden = !blocker;
        }
    }

    /**
     * Whether the run's particles are tilt series: Relay's own answer (data.tiltSeries) when it has one, else the
     * summary's plan.modality, waiting a little for it; null when neither says (the dialog then warns conditionally).
     */
    async isTiltSeries() {
        if (typeof this.data.tiltSeries === 'boolean') return this.data.tiltSeries;
        const summary = this.summary ?? await Promise.race([this.summaryPromise, new Promise(r => this.later(() => r(null), SUMMARY_WAIT))]);
        const modality = summary?.plan?.modality;
        return typeof modality === 'string' ? /tilt/i.test(modality) : null;
    }

    requestFor(frozen, countsByPoses, poses, alias) {
        return S.buildExportRequest({
            resultStamp: this.data.resultStamp, alias, poses, layout: this.layout, selection: frozen,
            counts: countsByPoses[S.effectivePoses(this.layout, poses)]
        });
    }

    async startExport() {
        if (this.exportBlocker()) return;
        let frozen;
        try { frozen = compileSelection(this.selection({ preview: false }), this.layout).source; }
        catch (error) {
            this.bars.set('export', { intent: 'error', text: `The selection is invalid: ${error.message}` });
            return;
        }
        const problem = S.checkLimits(frozen, this.limits);
        if (problem) {
            this.bars.set('export', { intent: 'error', text: problem });
            return;
        }
        this.exportPending = true;
        this.updateExportButton();
        let countsByPoses, isTilt = false;
        try {
            const evaluated = await this.engine.evaluate(frozen, { withMeans: false });
            countsByPoses = this.countsOf(evaluated);
            if (this.symmetric) isTilt = await this.isTiltSeries();
        } catch (error) {
            this.exportPending = false;
            this.updateExportButton();
            if (!this.disposed && !isAbort(error)) this.bars.set('export', { intent: 'error', text: `The particles could not be counted: ${error.message}` });
            return;
        }
        if (this.disposed) return;
        const alias = S.defaultAlias(frozen.gates.map(g => g.name), this.limits.maxAliasLength);
        // Refused here only when no pose mode can be exported; the dialog checks the chosen one.
        const modes = this.symmetric ? S.POSES : ['original'];
        const blockers = modes.map(p => S.exportBlocker({ canExport: true, gates: frozen.gates, counts: countsByPoses?.[p], pending: false, sites: this.G }));
        const tooLarge = blockers.every(Boolean)
            ? blockers[Math.max(0, modes.indexOf(this.posesNow))]
            : S.checkRequestSize(this.requestFor(frozen, countsByPoses, this.posesNow, alias), this.limits);
        if (tooLarge) {
            this.exportPending = false;
            this.updateExportButton();
            this.bars.set('export', { intent: 'error', text: tooLarge });
            return;
        }
        this.openExportDialog(frozen, countsByPoses, { alias, isTilt });
    }

    openExportDialog(frozen, countsByPoses, { alias: defaultName, isTilt }) {
        const symmetric = this.symmetric;
        let poses = this.posesNow;
        const alias = el('fluent-text-input', { size: 'medium', maxlength: String(this.limits.maxAliasLength), 'aria-label': 'Job name' });
        alias.value = defaultName;
        const error = el('p', { class: 'pca3d-dialog-error', hidden: true });
        const cancel = button('Cancel', { slot: 'action', appearance: 'secondary', size: 'medium' });
        const create = button('Create export job', { slot: 'action', appearance: 'primary', size: 'medium' });
        const gatesBox = el('div', { class: 'pca3d-dialog-gates' });
        const outputs = el('div', { class: 'pca3d-dialog-outputs' });
        const written = el('div', { class: 'pca3d-dialog-written' });
        const invariant = frozen.gates.map(g => S.gateIsInvariant(this.layout, g));

        // What the filters leave out of both outputs, said where the export is decided.
        const filters = S.describeFilters(frozen.filters);
        const notes = [];
        const renderStatic = counts => {
            notes.length = 0;
            const valid = this.loaded?.validCount ?? counts.rows;
            const filtered = Math.max(0, valid - counts.eligible);
            if (filters.length)
                notes.push(el('p', { class: 'pca3d-dialog-note' }, el('strong', { text: 'Filters' }),
                    ` ${filters.join(' · ')}: ${S.formatCount(filtered)} valid particle${filtered === 1 ? ' is' : 's are'} outside them and in neither output.`));
            const halves = frozen.filters.halves;
            if (halves?.length === 1)
                notes.push(el('p', { class: 'pca3d-dialog-warning' },
                    `Both outputs hold half ${halves[0] + 1} only, so a gold-standard refinement of them has no second half. Set Halves to Both to export both.`));
            const unresolved = frozen.gates.map((gate, g) => [g, this.unresolvedAxesOf(gate)]).filter(([, axes]) => axes.length);
            if (unresolved.length)
                notes.push(el('p', { class: 'pca3d-dialog-warning' },
                    `${unresolved.map(([g, axes]) => `Selection ${g + 1} uses ${axes.join(' and ')}`).join('; ')}, not resolved beyond the null-artefact shell: those classes likely follow noise.`));
        };
        const classNote = frozen.gates.length > 1 ? ', class = selection number' : '';
        // Gates selecting one site's state (their symmetrized references blur it) and gates on per-site noise axes.
        const siteGates = symmetric ? invariant.map((inv, g) => (inv ? -1 : g)).filter(g => g >= 0) : [];
        const noiseGates = symmetric
            ? frozen.gates.map((gate, g) => ({ gate: g, axes: S.noiseSiteAxes(this.layout, gate) })).filter(n => n.axes.length)
            : [];
        const render = () => {
            const counts = countsByPoses[S.effectivePoses(this.layout, poses)];
            gatesBox.replaceChildren(...frozen.gates.map((gate, g) => {
                const swatch = el('span', { class: 'pca3d-gate-number', text: String(g + 1) });
                swatch.style.background = this.swatchColor(gate.color);
                const value = symmetric
                    ? S.gateLine(counts, g, { sites: this.G, poses, invariant: invariant[g] }).value
                    : S.formatCount(counts.perGate[g]);
                // An inverted site gate holds the relabellings outside it, not the particles outside it.
                const inverted = !gate.invert ? '' : symmetric && !invariant[g] ? 'outside ' : 'not ';
                return el('div', { class: 'pca3d-dialog-gate' }, swatch,
                    el('span', { class: 'pca3d-dialog-gate-name', text: inverted + gate.name }),
                    el('span', { class: 'pca3d-count-value', text: value }));
            }));
            const what = S.describeWritten(countsByPoses, poses, this.layout, { isTilt, siteGates, noiseGates });
            const piece = (text, extra = '') => {
                const at = text.indexOf(': ');
                return el('div', {}, el('strong', { text: text.slice(0, at) }), ` ${text.slice(at + 2)}${extra}`);
            };
            outputs.replaceChildren(piece(what.selected, classNote), piece(what.complement), piece(what.references));
            written.replaceChildren(
                ...what.notes.map(text => el('p', { class: 'pca3d-dialog-note', text })),
                ...what.warnings.map(text => el('p', { class: 'pca3d-dialog-warning', text })));
            const blocker = S.exportBlocker({ canExport: true, gates: frozen.gates, counts, pending: false, sites: this.G });
            error.textContent = blocker ?? '';
            error.hidden = !blocker;
            if (!this.exportBusy) setDisabled(create, !!blocker);
        };
        renderStatic(countsByPoses[poses] ?? countsByPoses.original);

        let posesField = null;
        if (symmetric) {
            const group = radioGroup(`pca3d-dialog-poses-${this.instance}`,
                S.POSES.map(p => ({ value: p, label: POSE_LABELS[p] })), 'Poses', { orientation: 'vertical' });
            group.addEventListener('change', () => {
                const value = group.value;
                if (!S.POSES.includes(value) || value === poses) return;
                poses = value;
                // Bound to the draft's pose mode: the counts card follows.
                this.setPoses(value);
                render();
            });
            posesField = el('div', { class: 'pca3d-poses pca3d-dialog-poses' }, el('strong', { text: 'Poses' }), group);
            setRadioValue(group, poses);
        }

        render();
        const body = el('fluent-dialog-body', {},
            el('span', { slot: 'title', text: 'Export selected' }),
            el('div', { class: 'pca3d-dialog-content' },
                gatesBox,
                posesField,
                outputs,
                written,
                notes,
                field('Job name', alias),
                error),
            cancel, create);
        this.dialog.replaceChildren(body);
        const close = () => {
            try { this.dialog.hide(); } catch { /* closed */ }
            this.exportPending = false;
            this.updateExportButton();
        };
        cancel.addEventListener('click', () => { if (!this.exportBusy) close(); });
        create.addEventListener('click', async () => {
            if (this.exportBusy) return;
            const counts = countsByPoses[S.effectivePoses(this.layout, poses)];
            const blocker = S.exportBlocker({ canExport: true, gates: frozen.gates, counts, pending: false, sites: this.G });
            if (blocker) { error.textContent = blocker; error.hidden = false; return; }
            const name = oneLine(alias.value).trim().slice(0, this.limits.maxAliasLength) || defaultName;
            const final = this.requestFor(frozen, countsByPoses, poses, name);
            const tooLarge = S.checkRequestSize(final, this.limits);
            if (tooLarge) { error.textContent = tooLarge; error.hidden = false; return; }
            this.exportBusy = true;
            setDisabled(create, true);
            setDisabled(cancel, true);
            let reply;
            try {
                reply = await this.dotnet.invokeMethodAsync('ExportSelection', final);
            } catch {
                reply = undefined;
            }
            this.exportBusy = false;
            if (this.disposed) return;
            close();
            if (reply === undefined) {
                this.bars.set('export', { intent: 'error', text: 'Relay could not be reached; no export was created.' });
            } else if (reply?.ok) {
                const created = reply.jobName && String(reply.jobName).startsWith(`J${reply.jobId}`) ? reply.jobName : `J${reply.jobId} ${reply.jobName ?? ''}`.trim();
                this.bars.set('export', { intent: 'success', text: `Created ${created}; it runs on the local queue.` });
            } else {
                this.bars.set('export', { intent: 'error', text: `No export was created: ${reply?.error ?? 'Relay refused the request.'}` });
            }
        });
        try { this.dialog.show(); } catch (e) { close(); throw e; }
    }

    // ── Theme and debug ─────────────────────────────────────────────────────

    watchTheme() {
        const redraw = () => {
            if (this.disposed) return;
            this.plot?.redraw();
            for (const row of this.gateRows ?? []) row.swatch.style.background = this.swatchColor(row.gate.color);
        };
        if (typeof document === 'undefined' || !document.body) return;
        this.listen(document.body, 'themeChanged', () => requestAnimationFrame(redraw));
        if (typeof MutationObserver !== 'undefined') {
            const observer = new MutationObserver(() => requestAnimationFrame(redraw));
            observer.observe(document.body, { attributes: true, attributeFilter: ['data-theme'] });
            this.cleanups.push(() => observer.disconnect());
        }
        const media = globalThis.matchMedia?.('(prefers-color-scheme: dark)');
        if (media?.addEventListener) this.listen(media, 'change', () => requestAnimationFrame(redraw));
    }

    installDebug() {
        if (globalThis.__pca3dDebug !== true) return;
        this.host.pca3dDebug = {
            lastLatent: () => Array.from(this.currentDisplay().z),
            lastSource: () => this.currentDisplay().source,
            counts: () => this.counts,
            countsByPoses: () => this.countsByPoses,
            gateMeans: () => this.gateMeansByPoses?.[this.posesNow] ?? null,
            gateMeansByPoses: () => this.gateMeansByPoses,
            poses: () => this.posesNow,
            setPoses: poses => this.setPoses(poses),
            layout: () => this.layout,
            axisInfo: () => this.axesInfo,
            plane: () => this.basisPlane,
            pinMarkers: () => (this.pin ? S.pinMarkers(this.layout, this.pin.z, this.axisX, this.is2D ? this.axisY : null) : null),
            extent: () => (this.extent ? { ...this.extent } : null),
            axes: () => [this.axisX, this.axisY],
            draft: () => this.selection({ preview: false }),
            latentToClient: (x, y) => this.plot?.latentToClient(x, y),
            setAxes: (x, y) => this.setAxes(x, y),
            evaluationPending: () => this.evaluationPending,
            engine: this.engine
        };
    }
}

/**
 * Builds the explorer into `host` (emptied first) and starts loading. dotnet is the view's DotNetObjectReference
 * (ExportSelection), or null where exporting is not offered. Returns { setExports(exports), dispose() }.
 */
export function createExplorer(host, data, dotnet = null) {
    if (!host) throw new TypeError('createExplorer needs a host element');
    if (!data) throw new TypeError('createExplorer needs the explorer data');
    const explorer = new Explorer(host, data, dotnet);
    explorer.start();
    return {
        setExports: exports => explorer.setExports(exports),
        dispose: () => explorer.dispose()
    };
}
