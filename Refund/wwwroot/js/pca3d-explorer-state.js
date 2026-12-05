/**
 * Pure state of the pca3d explorer: browser drafts and view preferences, gate ids and colours, the latent shown
 * for a pointer position, the axis picker, the texts that describe a run's symmetry and an export, and the export
 * request with its limits. No DOM, no network; node-tested.
 *
 * Drafts live only in this browser (localStorage) until an export freezes them into the export job's parameters.
 * Keys carry the project, space and job, and drafts and views also the result stamp, so a rerun's latents (another
 * gauge) never meet an old draft or old axes.
 *
 * Under symmetry (G sites, K generators: contract §2.2) every axis index is a layout axis (pca3d-layout.js): latent
 * columns a < D and sum axes D + k. Gates and plotted pairs are canonical: their first site axis reads site 1.
 */

import { compileSelection } from './pca3d-gates.js';
import {
    axisKind, axisLabel, axisTooltip, axisValue, canonicalizeGate, characterSites, isCanonicalGate, isInvariantGate,
    minNormLatent, siteList, singleSiteLayout, sitesMoveAsOne, symmetricShare, symmetrize
} from './pca3d-layout.js';

export const DRAFT_VERSION = 2;
/** Round-2 drafts (one site only), read when no round-3 draft exists. */
export const LEGACY_DRAFT_VERSION = 1;
export const VIEW_VERSION = 2;

/** Pose modes of an export (contract §2.4): re-posed copies, one per matching site, or one row per particle. */
export const POSES = Object.freeze(['repose', 'original']);
export const DEFAULT_POSES = 'repose';

/** Gate means come with every evaluation while particles × sites × latents stays at most this (contract §4.5). */
export const MEANS_WITH_EVALUATION = 5e7;

/** Histograms bin at most this many points; above it they bin a sample of particles (contract §3.3). */
export const POINT_BUDGET = 4194304;

/** The explorer refuses embeddings whose latents need more than this many bytes (4·D per particle; §3.1). */
export const MAX_LATENT_BYTES = 1.5 * 1024 * 1024 * 1024;

/** Limits of what one export may carry, as Relay's Pca3DExportLimits (used when the server sends none). */
export const DEFAULT_LIMITS = Object.freeze({
    maxGates: 32,
    maxPolygonVertices: 128,
    maxTotalVertices: 1024,
    maxNameLength: 64,
    maxAliasLength: 80,
    maxRequestBytes: 49152
});

/** Light display values of the gate palette, in slot order (stored colours are these hexes). */
export const GATE_COLORS = Object.freeze(['#eb6834', '#1baf7a', '#eda100', '#e87ba4', '#008300', '#6250d6', '#e34948']);

/** The 'Sites' option tooltip of the vertical axis beside a site axis on X. */
export const SITE_NUMBERING_TOOLTIP = "Sites are numbered from the X axis' site";

/** The 'Sites' tooltip of the vertical axis beside a sum axis on X, which offers site 1 only. */
export const SITE_ONE_TOOLTIP = 'With a site sum on X, Site 1 stands for every site: another site shows the same ' +
    'points (mirrored across 0 on a Σ± axis)';

/** Texts of a run written by an older Beam (one embedding row per symmetry copy). */
export const LEGACY_COPIES_TEXT = 'Written by an older Beam with one row per symmetry copy: each particle is shown by ' +
    'its first copy. Rerun with the current Beam to explore every site.';

/** The re-posed tilt-series export warning (lead decision L2). */
export const TILT_REPOSE_WARNING = 'Re-posed copies are renamed <name>/symN: per-particle data keyed by the old ' +
    'names (RELION 5 per-particle motion, Warp/M trajectories) must be re-refined.';

/** Inverted site gates (contract §2.3): the Invert tooltip. */
export const PER_SITE_INVERT_TEXT = 'per site: a relabelling counts when it lies outside, so a particle can be in a ' +
    'selection and in its inverse';

/** The tilt-series warning when the export cannot tell whether the particles are tilt series. */
export const TILT_UNKNOWN_WARNING = 'If these are tilt-series particles: ' + TILT_REPOSE_WARNING.charAt(0).toLowerCase() +
    TILT_REPOSE_WARNING.slice(1);

/**
 * What the numbers of a component card's closure line mean (its tooltip; contract §3.4 and Beam's summary).
 */
export const CLOSURE_LINE_HELP = 'cos: how this component at site 1 lines up with itself at the other sites (+1 the ' +
    'same shape, −1 the opposite, 0 independent). rank: how many independent shapes its site copies span (1: the ' +
    'sites move as one, through the site sum; full: each site can move on its own). symmetric: the share of the ' +
    'component that the symmetry leaves unchanged. cross-site |corr|: the largest correlation, over the particles, ' +
    'between it at one site and any component at another site. At full rank a value above 0.2 (Beam warns) means ' +
    'the sites move together across particles, a sign of cooperativity: look at its s1 × s2 scatter. Below full rank ' +
    'a large value is expected and says nothing about cooperativity.';

const SCALES = new Set(['log', 'sqrt', 'linear']);
const COLOR = /^#[0-9a-fA-F]{6}$/;
const GATE_ID = /^[A-Za-z0-9_-]{1,32}$/;

/** The server's limits, each falling back to the default when missing or not a positive integer. */
export function normalizeLimits(limits) {
    const out = {};
    for (const [key, value] of Object.entries(DEFAULT_LIMITS)) {
        const given = limits?.[key];
        out[key] = Number.isInteger(given) && given > 0 ? given : value;
    }
    return Object.freeze(out);
}

/** A layout from a layout or a number of one-site axes (round-2 callers). */
function layoutOf(layoutOrCount) {
    if (layoutOrCount && typeof layoutOrCount === 'object') return layoutOrCount;
    return singleSiteLayout(Math.max(1, Number(layoutOrCount) | 0));
}

/** 'repose' or 'original' (anything else: the default). */
export function normalizePoses(poses) {
    return POSES.includes(poses) ? poses : DEFAULT_POSES;
}

/** The pose mode that applies: the chosen one under symmetry; 'original' with one site, where both are the same. */
export function effectivePoses(layout, poses) {
    return (layout?.sites ?? 1) > 1 ? normalizePoses(poses) : 'original';
}

function scope(data) {
    return `P${data?.projectId ?? 0}:S${data?.spaceId ?? 0}:J${data?.jobId ?? 0}`;
}

const draftPrefix = (version, data) => `relay:pca3d:draft:v${version}:${scope(data)}:`;

/** localStorage key of the draft for these results. */
export function draftKey(data) {
    return draftPrefix(DRAFT_VERSION, data) + (data?.resultStamp ?? '');
}

/** localStorage key a round-2 explorer kept the draft of these results under (read for one-site layouts only). */
export function legacyDraftKey(data) {
    return draftPrefix(LEGACY_DRAFT_VERSION, data) + (data?.resultStamp ?? '');
}

/** localStorage key of the view preferences of this job (axes, scale, switches; the axes for one result stamp). */
export function viewKey(data) {
    return `relay:pca3d:view:v${VIEW_VERSION}:${scope(data)}`;
}

/** Storage key the 3D viewer keeps its camera and threshold under. */
export function viewerKey(data) {
    return `relay:pca3d:viewer:${scope(data)}`;
}

/**
 * Keys of drafts of the same project, space and job made for other results (either draft version), which can no
 * longer be restored.
 */
export function staleDraftKeys(keys, data) {
    const prefixes = [draftPrefix(DRAFT_VERSION, data), draftPrefix(LEGACY_DRAFT_VERSION, data)];
    const current = new Set([draftKey(data), legacyDraftKey(data)]);
    return [...keys].filter(key => typeof key === 'string' && prefixes.some(p => key.startsWith(p)) && !current.has(key));
}

function plainNumber(value) {
    return Object.is(value, -0) ? 0 : value;
}

/** A plain, mutable copy of a gate, with the fields an export carries in their export order. */
export function plainGate(gate) {
    const out = {
        id: String(gate.id ?? ''),
        name: String(gate.name ?? ''),
        color: String(gate.color ?? ''),
        shape: gate.shape,
        axisX: gate.axisX
    };
    if (gate.shape !== 'slab') out.axisY = gate.axisY;
    if (gate.shape === 'rect')
        out.rect = { x0: plainNumber(gate.rect.x0), x1: plainNumber(gate.rect.x1), y0: plainNumber(gate.rect.y0), y1: plainNumber(gate.rect.y1) };
    else if (gate.shape === 'polygon')
        out.points = gate.points.map(([x, y]) => [plainNumber(x), plainNumber(y)]);
    else if (gate.shape === 'slab')
        out.slab = { lo: plainNumber(gate.slab.lo), hi: plainNumber(gate.slab.hi) };
    out.invert = gate.invert === true;
    return out;
}

/** Plain filters: validOnly is always true; bounds and halves only when set. */
export function plainFilters(filters) {
    const out = { validOnly: true };
    if (filters?.amplitudeMin != null) out.amplitudeMin = plainNumber(filters.amplitudeMin);
    if (filters?.amplitudeMax != null) out.amplitudeMax = plainNumber(filters.amplitudeMax);
    if (filters?.halves != null) out.halves = [...filters.halves];
    return out;
}

/** A plain, mutable selection: { gates, combine: 'union', filters }. */
export function plainSelection(selection) {
    return {
        gates: (selection?.gates ?? []).map(plainGate),
        combine: 'union',
        filters: plainFilters(selection?.filters)
    };
}

/**
 * The filters that restrict a selection, as phrases for the export dialog: "0.8 ≤ signal scale < 1.25" (or one bound),
 * "half 1 only". [] when only invalid particles are left out.
 */
export function describeFilters(filters) {
    const out = [];
    const min = filters?.amplitudeMin, max = filters?.amplitudeMax;
    if (min != null && max != null) out.push(`${min} ≤ signal scale < ${max}`);
    else if (min != null) out.push(`signal scale ≥ ${min}`);
    else if (max != null) out.push(`signal scale < ${max}`);
    const halves = filters?.halves;
    if (halves?.length === 1) out.push(`half ${halves[0] + 1} only`);
    else if (halves?.length === 0) out.push('no half');
    return out;
}

/** A key of what a gate selects: shape, axes, geometry and invert, not its id, name or colour. */
export function gateGeometryKey(gate) {
    const g = plainGate(gate);
    return JSON.stringify([g.shape, g.axisX, g.axisY ?? null, g.rect ?? null, g.points ?? null, g.slab ?? null, g.invert]);
}

/** The pose mode of an export summary: 'repose' or 'original' (round-2 exports, written before poses, are 'original'). */
export function exportPoses(exportSummary) {
    return exportSummary?.poses === 'repose' ? 'repose' : 'original';
}

/**
 * The first of `exports` (Pca3DExportSummary) whose gates, in order, and filters select exactly what `selection`
 * does, or null. Names and colours do not count; the order does (it sets the class numbers). With `poses` (under
 * symmetry) the export's pose mode must match too.
 */
export function matchingExport(selection, exports, poses = null) {
    const key = s => JSON.stringify([(s?.gates ?? []).map(gateGeometryKey), plainFilters(s?.filters)]);
    if (!selection?.gates?.length) return null;
    const target = key(selection);
    return (exports ?? []).find(e => e?.selection && key(e.selection) === target &&
        (poses == null || exportPoses(e) === poses)) ?? null;
}

/** Draft text for localStorage: { version: 2, savedAt, nextGateNumber, poses, selection }. */
export function serializeDraft(selection, nextGateNumber, poses = DEFAULT_POSES, now = new Date()) {
    if (poses instanceof Date) { now = poses; poses = DEFAULT_POSES; }
    return JSON.stringify({
        version: DRAFT_VERSION,
        savedAt: now.toISOString(),
        nextGateNumber,
        poses: normalizePoses(poses),
        selection: plainSelection(selection)
    });
}

/** Why the gates of a selection cannot be shown or exported as they are, or null. */
function gateFieldsProblem(gates, limits) {
    const ids = new Set();
    for (const gate of gates) {
        // As Relay checks an export's gate ids (Pca3DSelect.CheckSelection).
        if (typeof gate.id !== 'string' || !GATE_ID.test(gate.id) || ids.has(gate.id)) return 'selection ids must be unique short words';
        ids.add(gate.id);
        if (typeof gate.name !== 'string' || gate.name.length > limits.maxNameLength) return 'selection names must be short strings';
        if (typeof gate.color !== 'string' || !COLOR.test(gate.color)) return 'selection colours must be #rrggbb';
    }
    if (gates.length > limits.maxGates) return 'too many selections';
    return null;
}

/**
 * The canonical form of a stored gate (contract §2.2), or null when its axes are not axes of this layout. Signed sum
 * axes have their geometry negated where canonicalizeGate says so.
 */
function canonicalStoredGate(layout, gate) {
    if (!gate || typeof gate !== 'object' || Array.isArray(gate)) return null;
    if (layout.sites === 1) return { gate, changed: false };
    try {
        const { gate: canonical, relabellingMap } = canonicalizeGate(layout, gate);
        return { gate: canonical, changed: relabellingMap[0] !== 0 };
    } catch {
        return null;
    }
}

/**
 * The draft in `text` for these results: { selection (plain), nextGateNumber, poses, canonicalized } or null when the
 * text is no valid draft or its gates do not fit the layout's axes. Round-3 drafts (version 2) are read for every
 * layout; round-2 drafts (version 1) only for one-site layouts, with poses 'repose'. Every gate is put in its canonical
 * form first (canonicalized counts the gates that changed), so a hand-edited or foreign draft still reads site 1 first.
 * layoutOrCount: a layout, or the number of one-site axes.
 */
export function restoreDraft(text, layoutOrCount, limits = DEFAULT_LIMITS) {
    if (typeof text !== 'string' || text === '') return null;
    const layout = layoutOf(layoutOrCount);
    let draft;
    try { draft = JSON.parse(text); }
    catch { return null; }
    if (!draft || typeof draft !== 'object') return null;
    const legacy = draft.version === LEGACY_DRAFT_VERSION;
    if (!(draft.version === DRAFT_VERSION || (legacy && layout.sites === 1))) return null;
    const source = draft.selection;
    if (!source || typeof source !== 'object' || !Array.isArray(source.gates ?? [])) return null;
    let selection;
    let canonicalized = 0;
    try {
        const gates = [];
        for (const gate of source.gates ?? []) {
            const result = canonicalStoredGate(layout, gate);
            if (!result) return null;
            if (result.changed) canonicalized++;
            gates.push(result.gate);
        }
        const canonical = { ...source, gates };
        compileSelection(canonical, layout);
        selection = plainSelection(canonical);
        compileSelection(selection, layout);
    } catch {
        return null;
    }
    if (gateFieldsProblem(selection.gates, normalizeLimits(limits))) return null;
    const minimum = selection.gates.length + 1;
    const next = Number.isInteger(draft.nextGateNumber) && draft.nextGateNumber >= 1 ? draft.nextGateNumber : minimum;
    const poses = legacy ? DEFAULT_POSES : normalizePoses(draft.poses);
    return { selection, nextGateNumber: next, poses, canonicalized };
}

/** View preferences text: { version: 2, resultStamp, axisX, axisY, scale, contours, exports }. */
export function serializeView(view, resultStamp = null) {
    const [axisX, axisY] = view.axes ?? [view.axisX, view.axisY];
    return JSON.stringify({
        version: VIEW_VERSION,
        resultStamp: resultStamp == null ? null : String(resultStamp),
        axisX,
        axisY: axisY ?? null,
        scale: view.scale,
        contours: view.contours,
        exports: view.exports
    });
}

/**
 * Stored view preferences, each field falling back to `defaults` ({ axes, scale, contours, exports }; axes the
 * default pair) when missing or invalid. The stored axes count only for the same result stamp (another run is another
 * gauge), must be axes of the layout and are put in their canonical form. → { axes: [x, y | null], scale, contours,
 * exports }. layoutOrCount: a layout, or the number of one-site axes.
 */
export function restoreView(text, layoutOrCount, resultStamp, defaults) {
    const layout = layoutOf(layoutOrCount);
    const view = { ...defaults, axes: [...defaults.axes] };
    let stored = null;
    try { stored = typeof text === 'string' && text ? JSON.parse(text) : null; }
    catch { stored = null; }
    if (!stored || typeof stored !== 'object' || stored.version !== VIEW_VERSION) return view;
    const A = layout.axisCount;
    const isAxis = a => Number.isInteger(a) && a >= 0 && a < A;
    const sameRun = resultStamp != null && stored.resultStamp === String(resultStamp);
    if (sameRun) {
        const x = stored.axisX, y = stored.axisY;
        if (A === 1) {
            if (isAxis(x)) view.axes = [x, null];
        } else if (isAxis(x) && isAxis(y) && x !== y) {
            view.axes = canonicalPair(layout, x, y);
        }
    }
    if (SCALES.has(stored.scale)) view.scale = stored.scale;
    if (typeof stored.contours === 'boolean') view.contours = stored.contours;
    if (typeof stored.exports === 'boolean') view.exports = stored.exports;
    return view;
}

function defaultRandom(bytes) {
    return globalThis.crypto.getRandomValues(bytes);
}

/** "g" + 8 hex characters; random(Uint8Array) fills the array (crypto.getRandomValues by default). */
export function newGateId(random = defaultRandom) {
    const bytes = new Uint8Array(4);
    random(bytes);
    return 'g' + Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
}

/** Colour of a new gate: the first palette slot no gate uses, else slot (number − 1) mod 7. */
export function nextGateColor(gates, number, palette = GATE_COLORS) {
    const used = new Set((gates ?? []).map(g => String(g.color ?? '').toLowerCase()));
    const free = palette.find(color => !used.has(color.toLowerCase()));
    if (free) return free;
    const slot = ((Math.max(1, number) - 1) % palette.length + palette.length) % palette.length;
    return palette[slot];
}

/** Default export alias: the gate names joined by " + ", cut at `max` characters with "…". */
export function defaultAlias(names, max = DEFAULT_LIMITS.maxAliasLength) {
    const joined = (names ?? []).map(n => String(n ?? '').trim()).filter(Boolean).join(' + ');
    if (joined.length <= max) return joined;
    return joined.slice(0, Math.max(0, max - 1)).trimEnd() + '…';
}

/**
 * The latent vector shown for a pointer position (decision D): the minimum-norm latent whose displayed axes read the
 * pointer's exact coordinates (pca3d-layout minNormLatent). With one site it is the pointer's coordinates on the
 * shown axes and 0 elsewhere. No particle is averaged here.
 *
 * shown: [{ axis, value }] (one or two); non-finite values count as 0. layout, or componentCount for one site.
 * Returns a Float64Array(D).
 */
export function composeHoverLatent({ layout = null, componentCount = null, shown }) {
    const l = layout ?? layoutOf(componentCount);
    return minNormLatent(l, (shown ?? []).map(({ axis, value }) => ({ axis, value: Number.isFinite(value) ? value : 0 })));
}

/** Plain counts in the export's field order (contract §2.4). Round-2 counts (one site) get the particle fields. */
export function plainCounts(counts) {
    const pair = p => [Number(p?.[0] ?? 0), Number(p?.[1] ?? 0)];
    const perGate = Array.from(counts.perGate ?? [], Number);
    return {
        rows: Number(counts.rows),
        eligible: Number(counts.eligible),
        union: Number(counts.union),
        unionParticles: Number(counts.unionParticles ?? counts.union),
        complement: Number(counts.complement),
        perGate,
        perGateParticles: counts.perGateParticles ? Array.from(counts.perGateParticles, Number) : [...perGate],
        unionByHalf: pair(counts.unionByHalf),
        unionParticlesByHalf: pair(counts.unionParticlesByHalf ?? counts.unionByHalf),
        complementByHalf: pair(counts.complementByHalf),
        perGateByHalf: Array.from(counts.perGateByHalf ?? [], pair)
    };
}

/**
 * The request ExportSelection receives (Relay's Pca3DExportRequest, camelCase, contract §3.6): resultStamp, alias,
 * poses, sites, characters, selection, counts. Under symmetry (sites > 1) poses is the chosen mode and characters the
 * layout's K·G signs (characters[k·G + g] = χ_k(g)); with one site poses is 'original', sites 1 and characters null.
 * Pass sites and characters, or layout.
 */
export function buildExportRequest({ resultStamp, alias, poses = DEFAULT_POSES, sites = null, characters = null, layout = null, selection, counts }) {
    const G = layout ? layout.sites : Math.max(1, Number(sites ?? 1) | 0);
    const signs = layout ? layout.characters : characters;
    const symmetric = G > 1;
    return {
        resultStamp: String(resultStamp),
        alias: String(alias ?? ''),
        poses: symmetric ? normalizePoses(poses) : 'original',
        sites: symmetric ? G : 1,
        characters: symmetric && signs != null ? Array.from(signs, Number) : null,
        selection: plainSelection(selection),
        counts: plainCounts(counts)
    };
}

/**
 * Bytes the request costs on the hub: UTF-8 length of the argument array serialized twice, which bounds the
 * escaping of either hub protocol.
 */
export function requestBytes(request) {
    return new TextEncoder().encode(JSON.stringify(JSON.stringify([request]))).length;
}

function polygonVertices(gates) {
    return gates.reduce((sum, g) => sum + (g.shape === 'polygon' ? g.points.length : 0), 0);
}

/** Why a selection exceeds the limits, as a sentence, or null. */
export function checkLimits(selection, limits = DEFAULT_LIMITS) {
    const l = normalizeLimits(limits);
    const gates = selection?.gates ?? [];
    if (gates.length > l.maxGates) return `An export holds at most ${l.maxGates} selections; there are ${gates.length}.`;
    for (let g = 0; g < gates.length; g++) {
        const gate = gates[g];
        const name = String(gate.name ?? '').trim();
        if (!name) return `Selection ${g + 1} needs a name.`;
        if (name.length > l.maxNameLength) return `The name of selection ${g + 1} is longer than ${l.maxNameLength} characters.`;
        if (gate.shape === 'polygon' && gate.points.length > l.maxPolygonVertices)
            return `Selection '${name}' has ${gate.points.length} vertices; a lasso may have at most ${l.maxPolygonVertices}.`;
    }
    const total = polygonVertices(gates);
    if (total > l.maxTotalVertices)
        return `The lassos have ${total} vertices in all; an export may have at most ${l.maxTotalVertices}.`;
    return null;
}

/** Whether adding a lasso of `count` vertices would pass the total vertex limit. */
export function lassoFits(gates, count, limits = DEFAULT_LIMITS) {
    const l = normalizeLimits(limits);
    return count <= l.maxPolygonVertices && polygonVertices(gates ?? []) + count <= l.maxTotalVertices;
}

/** Why the request is too large to send, or null. */
export function checkRequestSize(request, limits = DEFAULT_LIMITS) {
    const l = normalizeLimits(limits);
    const bytes = requestBytes(request);
    if (bytes <= l.maxRequestBytes) return null;
    return `This selection is too large to send (${Math.ceil(bytes / 1024)} KB of at most ${Math.floor(l.maxRequestBytes / 1024)} KB). ` +
        'Remove selections or redraw lassos with fewer vertices.';
}

/**
 * Why the selection cannot be exported now, or null: no results, no gates, an empty gate, or counts still pending.
 * counts are those of the pose mode to export; sites > 1 says "rows" (a gate may hold rows in one mode only).
 */
export function exportBlocker({ canExport, gates, counts, pending, sites = 1 }) {
    if (!canExport) return 'Export needs the finished results.';
    if (!gates?.length) return 'Draw a selection to export its particles.';
    if (pending || !counts || counts.perGate?.length !== gates.length) return 'Counting particles…';
    const empty = gates.findIndex((_, g) => !(counts.perGate[g] >= 1));
    if (empty >= 0) {
        const name = String(gates[empty].name ?? '').trim() || `Selection ${empty + 1}`;
        return `Selection '${name}' holds no ${sites > 1 ? 'rows' : 'particles'} of its own: it is empty or covered by earlier selections.`;
    }
    return null;
}

/**
 * A draft from an export's frozen selection: { selection (new gate ids; names, colours, shapes and filters kept),
 * poses (the export's) }.
 */
export function copyExportToDraft(exportSummary, random = defaultRandom) {
    const source = plainSelection(exportSummary?.selection);
    const ids = new Set();
    source.gates = source.gates.map(gate => {
        let id;
        do { id = newGateId(random); } while (ids.has(id));
        ids.add(id);
        return { ...gate, id };
    });
    return { selection: source, poses: exportPoses(exportSummary) };
}

/**
 * The signal scale's histogram for the threshold control: { binSizes, lo, hi, step } over the valid, finite values
 * (valid: a 0/1 array, or null for all). lo and hi are the 0.1 and 99.9 percentiles; values beyond count in the edge
 * bins, and a threshold at either end leaves that side open. null when there are no such values.
 */
export function signalScaleHistogram(values, valid = null, bins = 100) {
    const kept = [];
    for (let i = 0; i < values.length; i++) {
        const v = values[i];
        if ((valid == null || valid[i]) && Number.isFinite(v)) kept.push(v);
    }
    if (!kept.length) return null;
    const sorted = Float64Array.from(kept).sort();
    const quantile = q => sorted[Math.min(sorted.length - 1, Math.max(0, Math.round(q * (sorted.length - 1))))];
    let lo = quantile(0.001), hi = quantile(0.999);
    if (!(hi > lo)) { lo -= 0.5; hi += 0.5; }
    const step = (hi - lo) / bins;
    const binSizes = new Array(bins).fill(0);
    for (const v of sorted) binSizes[Math.min(bins - 1, Math.max(0, Math.floor((v - lo) / step)))]++;
    return { binSizes, lo, hi, step };
}

/**
 * The filter bounds of a threshold range on that histogram: { min, max } to the bin width's precision, null where the
 * range reaches the end (half a bin from it), so the particles beyond the percentiles stay in.
 */
export function signalScaleBounds(histogram, start, end) {
    const open = histogram.step / 2;
    // Two digits beyond the bin width's first significant one.
    const digits = Math.max(0, Math.ceil(-Math.log10(histogram.step)) + 1);
    const round = v => Number(v.toFixed(digits));
    return {
        min: start <= histogram.lo + open ? null : round(start),
        max: end >= histogram.hi - open ? null : round(end)
    };
}

/** "1.8 GiB" / "740 MiB". */
export function formatSize(bytes) {
    const gib = bytes / 1024 ** 3;
    return gib >= 1 ? `${gib.toFixed(1)} GiB` : `${Math.round(bytes / 1024 ** 2)} MiB`;
}

/** The error bar of latents above MAX_LATENT_BYTES (contract §3.1). */
export function latentLimitText(latentBytes) {
    return `These latents need ${formatSize(latentBytes)}, more than a browser tab can hold. Run the job with fewer ` +
        'particles (Maximum particles) to explore it.';
}

/** "1,707". */
export function formatCount(n) {
    return Math.round(Number(n)).toLocaleString('en-US');
}

/** "44.2 %" of part in whole, or "–" when whole is 0. */
export function formatPercent(part, whole) {
    // A no-break space: "96.2 %" never breaks before its sign.
    return whole > 0 ? `${(100 * part / whole).toFixed(1)} %` : '–';
}

const plural = (n, one, many) => `${formatCount(n)} ${Number(n) === 1 ? one : many}`;

/** "+0.89", "−0.12", "0.00": two decimals with a sign. */
export function formatSigned(v, digits = 2) {
    const text = Number(v).toFixed(digits);
    if (Number(text) === 0) return (0).toFixed(digits);
    return text.startsWith('-') ? `−${text.slice(1)}` : `+${text}`;
}

/** "94 %" (no "−0 %"; a no-break space before the sign). */
function formatShare(share) {
    const p = Math.round(100 * share);
    return `${p === 0 ? 0 : p} %`;
}

// ── Axes: picker, canonical pairs, gates on the plot ─────────────────────────

/** The canonical form of a displayed pair (contract §2.2); a one-axis pair as it is. → [x, y] */
export function canonicalPair(layout, axisX, axisY) {
    if (axisY == null || layout.sites === 1) return [axisX, axisY ?? null];
    const { gate } = canonicalizeGate(layout, { axisX, axisY });
    return [gate.axisX, gate.axisY];
}

/**
 * The swapped pair, canonical: (s_c PCj, s1 PCi) becomes (s1 PCj, s_{inverse[c]} PCi), the transposed plot of the same
 * points; a pair with a sum axis is canonical either way round.
 */
export function swapAxes(layout, axisX, axisY) {
    if (axisY == null) return [axisX, null];
    return canonicalPair(layout, axisY, axisX);
}

/**
 * The pair after choosing `axis` for role 'x' or 'y' (R2: choosing the other axis swaps them), canonical. → [x, y]
 */
export function choosePickerAxis(layout, role, axis, axisX, axisY) {
    if (axisY == null) return [axis, null];
    if (role === 'x') {
        if (axis === axisX) return [axisX, axisY];
        return axis === axisY ? swapAxes(layout, axisX, axisY) : canonicalPair(layout, axis, axisY);
    }
    if (axis === axisY) return [axisX, axisY];
    return axis === axisX ? swapAxes(layout, axisX, axisY) : canonicalPair(layout, axisX, axis);
}

/** The picker's choice for axis a: { generator, site } (site null for a sum axis, 0 with one site). */
export function pickerFromAxis(layout, a) {
    const { kind, site, generator } = axisKind(layout, a);
    return { generator, site: kind === 'sum' ? null : site };
}

/**
 * The sites the picker offers for a role: X offers the sum and site 1; Y offers the sum and every site when X is a
 * site axis, the sum and site 1 when X is a sum axis (only canonical pairs, contract §3.2). [0] with one site.
 * → (number | null)[] (null = Σ)
 */
export function pickerSites(layout, role, otherAxis = null) {
    const G = layout.sites;
    if (G === 1) return [0];
    if (role === 'y' && otherAxis != null && axisKind(layout, otherAxis).kind === 'site')
        return [null, ...Array.from({ length: G }, (_, g) => g)];
    return [null, 0];
}

/**
 * The axis of a picker choice: generator k at `site` (null = its sum axis) for role 'x' or 'y' beside otherAxis, or
 * null when the picker does not offer it there.
 */
export function axisFromPicker(layout, generator, site, role, otherAxis = null) {
    const K = layout.generators;
    if (!Number.isInteger(generator) || generator < 0 || generator >= K) return null;
    if (!pickerSites(layout, role, otherAxis).includes(site)) return null;
    if (layout.sites === 1) return generator;
    return site == null ? layout.dimension + generator : site * K + generator;
}

/** The Σ option of generator k: "Σ all sites" or "Σ± all sites (signed)". */
function sumOptionText(layout, k) {
    return layout.signed[k] ? 'Σ± all sites (signed)' : 'Σ all sites';
}

/**
 * The tooltip of generator k's sum axis: what it sums (a signed sum's character, axisTooltip) and its scale, the sum
 * divided by √G, so a structure with every site at v (signed: at ±v) reads v·√G. null with one site.
 */
export function sumAxisTooltip(layout, k) {
    const G = layout.sites;
    if (G === 1) return null;
    const scale = `divided by √${G}, so every site at ${layout.signed[k] ? '±' : ''}v reads v·√${G} ` +
        `(${(Math.sqrt(G)).toFixed(2)}·v)`;
    const signed = axisTooltip(layout, layout.dimension + k);
    return signed ? `${signed}. The sum is ${scale}` : `Sum of PC${k + 1} over the ${G} sites, ${scale}`;
}

/**
 * The Site dropdown's tooltip for a role: Y beside a site axis numbers its sites from X's site; Y beside a sum axis
 * offers site 1 only, which stands for every site; X has none.
 */
export function siteDropdownTooltip(layout, role, otherAxis = null) {
    if (role !== 'y' || layout.sites === 1) return null;
    return otherAxis != null && axisKind(layout, otherAxis).kind === 'site' ? SITE_NUMBERING_TOOLTIP : SITE_ONE_TOOLTIP;
}

/**
 * The picker's Site options of generator k for a role: [{ value: 'sum' | '0' … , site, text, tooltip }] (tooltip:
 * the sum axis' sumAxisTooltip; Y's sites siteDropdownTooltip). A generator of closure rank 1 moves its sites as one,
 * so its site options read "Site 1 · noise".
 */
export function siteOptions(layout, generator, role, otherAxis = null) {
    const noise = sitesMoveAsOne(layout, generator) ? ' · noise' : '';
    return pickerSites(layout, role, otherAxis).map(site => site == null
        ? { value: 'sum', site: null, text: sumOptionText(layout, generator), tooltip: sumAxisTooltip(layout, generator) }
        : { value: String(site), site, text: `Site ${site + 1}${noise}`, tooltip: siteDropdownTooltip(layout, role, otherAxis) });
}

/**
 * The tooltip of the axes a gate uses (sum axes: sumAxisTooltip), one sentence per sum axis, or null when it uses
 * site axes only (or one site).
 */
export function gateAxesTooltip(layout, gate) {
    if (layout.sites === 1) return null;
    const texts = [];
    for (const a of gateAxes(gate)) {
        if (a == null) continue;
        let info;
        try { info = axisKind(layout, a); } catch { continue; }
        if (info.kind === 'sum') texts.push(`${axisLabel(layout, a)}: ${sumAxisTooltip(layout, info.generator)}.`);
    }
    return texts.length ? texts.join(' ') : null;
}

/**
 * The site axes of a gate whose generator has closure rank 1 (status trivial or signed): its sites move as one, so a
 * per-site coordinate shows noise, not a state (contract §3.1's bars). → [{ label, generator, sum }] (sum: the label
 * of the generator's informative sum axis)
 */
export function noiseSiteAxes(layout, gate) {
    if (layout.sites === 1) return [];
    const out = [];
    for (const a of gateAxes(gate)) {
        if (a == null) continue;
        let info;
        try { info = axisKind(layout, a); } catch { continue; }
        if (info.kind === 'site' && sitesMoveAsOne(layout, info.generator))
            out.push({ label: axisLabel(layout, a), generator: info.generator, sum: axisLabel(layout, layout.dimension + info.generator) });
    }
    return out;
}

/**
 * Per gate, how many of its particles (re-posed mode) also belong to an earlier gate at another site relabelling:
 * the gate's particles minus those whose first gate it is (its original-mode particles). [{ shared, particles,
 * all }] (all: every one of them, and at least one). Zeros with one site or without both modes' counts.
 */
export function sharedParticles(countsByPoses) {
    const repose = countsByPoses?.repose, original = countsByPoses?.original;
    const held = repose?.perGateParticles ?? repose?.perGate ?? [];
    const first = original?.perGateParticles ?? original?.perGate ?? [];
    return held.map((particles, g) => {
        const shared = Math.max(0, Number(particles) - Number(first[g] ?? particles));
        return { shared, particles: Number(particles), all: shared > 0 && shared === Number(particles) };
    });
}

/** "Selection 2", "Selections 2 and 4", "Selections 1, 2 and 4" of 0-based indices. */
export function gatesPhrase(indices) {
    const names = indices.map(g => String(g + 1));
    return names.length === 1 ? `Selection ${names[0]}` : `Selections ${nameList(names)}`;
}

/** "12.2 Å", "≤12.2 Å" (band-limited), or null. */
function resolutionText(info) {
    if (!info || !(typeof info.resolution === 'number' && Number.isFinite(info.resolution))) return null;
    return `${info.bandLimited ? '≤' : ''}${info.resolution.toFixed(1)} Å`;
}

/**
 * The picker's Component options: [{ value: '0' …, generator, text: 'PC1 · 12.2 Å · rank 1' }] from the AxisInfo of
 * each generator's site-1 axis (axes[k]: resolution, resolved, bandLimited, closure.rank).
 */
export function componentOptions(layout, axes) {
    return Array.from({ length: layout.generators }, (_, k) => {
        const info = axes?.[k] ?? null;
        const resolution = info?.resolved ? resolutionText(info) : null;
        let text = `PC${k + 1} · ${resolution ?? 'unresolved'}`;
        if (layout.sites > 1 && info?.closure?.rank === 1) text += ' · rank 1';
        return { value: String(k), generator: k, text };
    });
}

/** The axes a gate uses: [axisX] for a slab, [axisX, axisY] otherwise. */
export function gateAxes(gate) {
    return gate.shape === 'slab' ? [gate.axisX] : [gate.axisX, gate.axisY];
}

/**
 * How a gate (canonical) shows on the displayed axes, as the plot draws it, or null: the gate with its axes as the
 * plot reads them. A rect or lasso shows on its own pair, the plainly transposed pair, and its swapped canonical pair
 * (the transposed plot of the same points: drawn transposed). A slab shows on a displayed axis that is its own, or
 * (a slab on a site axis) on a displayed site axis of the same generator, whose marginal pools the same points.
 */
export function gateDisplay(layout, gate, axisX, axisY = null) {
    if (gate.shape === 'slab') {
        if (gate.axisX === axisX || (axisY != null && gate.axisX === axisY)) return gate;
        if (layout.sites === 1) return null;
        const own = axisKind(layout, gate.axisX);
        if (own.kind !== 'site') return null;
        for (const displayed of [axisX, axisY]) {
            if (displayed == null) continue;
            const d = axisKind(layout, displayed);
            if (d.kind === 'site' && d.generator === own.generator) return { ...gate, axisX: displayed };
        }
        return null;
    }
    if (axisY == null) return null;
    if ((gate.axisX === axisX && gate.axisY === axisY) || (gate.axisX === axisY && gate.axisY === axisX)) return gate;
    if (layout.sites === 1) return null;
    const [sx, sy] = swapAxes(layout, gate.axisX, gate.axisY);
    if (sx === axisX && sy === axisY) return { ...gate, axisX: axisY, axisY: axisX };
    return null;
}

/** The (canonical) pair "Show axes" switches to for a gate: its own pair, or a slab's axis beside a displayed one. */
export function showAxesFor(layout, gate, axisX, axisY) {
    if (layout.axisCount === 1) return [gate.axisX, null];
    let x = gate.axisX, y;
    if (gate.shape === 'slab') y = gate.axisX === axisY ? axisX : axisY;
    else y = gate.axisY;
    if (y == null || y === x) y = x === 0 ? 1 : 0;
    return canonicalPair(layout, x, y);
}

// ── Pins, readouts, references ──────────────────────────────────────────────

/**
 * Where latent z lies at every site relabelling on the displayed axes (decision A counts them all): G markers
 * [{ w, x, y }] (y null in 1D), w = 0 first (the pin itself, drawn filled; the others hollow).
 */
export function pinMarkers(layout, z, axisX, axisY = null) {
    return Array.from({ length: layout.sites }, (_, w) => ({
        w,
        x: axisValue(layout, z, axisX, w),
        y: axisY == null ? null : axisValue(layout, z, axisY, w)
    }));
}

/**
 * The readout of a latent under symmetry: one line per generator with any nonzero coordinate, [{ generator, label:
 * 'PC1', sumLabel: 'Σ' | 'Σ±', sum, sites: [{ site, value }], truncated }]. G ≤ 4: every site; G > 4: the nonzero
 * sites, at most maxSites, truncated when more were left out. [] with one site.
 */
export function readoutLines(layout, z, { maxSites = 8 } = {}) {
    const { sites: G, generators: K, dimension: D } = layout;
    if (G === 1) return [];
    const lines = [];
    for (let k = 0; k < K; k++) {
        const values = Array.from({ length: G }, (_, g) => Number(z[g * K + k]));
        if (!values.some(v => v !== 0)) continue;
        let sites = values.map((value, site) => ({ site, value }));
        let truncated = false;
        if (G > 4) {
            const nonzero = sites.filter(s => s.value !== 0);
            truncated = nonzero.length > maxSites;
            sites = nonzero.slice(0, maxSites);
        }
        // The sum axis is the site sum divided by √G: said so, or "Σ 0.49 · s1 0.35 · s2 0.35" reads as a wrong sum.
        lines.push({
            generator: k, label: `PC${k + 1}`, sumLabel: layout.signed[k] ? 'Σ±' : 'Σ', sumScale: `/√${G}`,
            sum: axisValue(layout, z, D + k, 0), sites, truncated
        });
    }
    return lines;
}

/**
 * The reference latent of a gate (contract §2.5) from its mean latent: the mean itself for re-posed rows, its group
 * average sym(mean) for rows at their original poses. One site: the mean.
 */
export function gateReferenceLatent(mean, layout, poses) {
    if (!mean) return null;
    if (layout.sites > 1 && poses === 'original') return symmetrize(mean, layout);
    return Float64Array.from(mean, Number);
}

/**
 * The readout source of a pinned gate reference (index 0-based, count its rows or particles in that mode). A gate that
 * is not invariant (a site gate, or one on a Σ± axis) says that the group average blurs its state at original poses.
 */
export function referenceLabel(index, count, poses, sites = 1, { invariant = true } = {}) {
    if (sites <= 1) return `Selection ${index + 1} reference · mean of ${plural(count, 'particle', 'particles')}`;
    if (poses === 'original')
        return `Selection ${index + 1} reference · group average of ${plural(count, 'particle', 'particles')}` +
            (invariant ? '' : ' · site state blurred');
    return `Selection ${index + 1} reference · mean of ${plural(count, 'row', 'rows')}`;
}

/** "PC1 walk (±2 sd, population)", "PC1 walk (site sum, …)", "PC2 walk (signed site sum, …)", "PC1 walk (site 1, …)". */
export function walkLabel(layout, axis, { population = true } = {}) {
    const { kind, generator, signed } = axisKind(layout, axis);
    const spread = population ? '±2 sd, population' : '±2 sd, posterior means';
    if (layout.sites === 1) return `PC${generator + 1} walk (${spread})`;
    const what = kind === 'sum' ? (signed ? 'signed site sum' : 'site sum') : 'site 1';
    return `PC${generator + 1} walk (${what}, ${spread})`;
}

// ── Counts ───────────────────────────────────────────────────────────────────

/**
 * The counts table: { columns, selected, gates: [cells per selection], complement }, each a list of cells in column
 * order. columns are ['Particles', '%'], or ['Rows', 'Particles', '%'] for re-posed copies under symmetry (the rows an
 * export writes: one per matching site, one per particle in the complement). % is of the eligible particles. A
 * selection's counts are its own (a row or particle in several belongs to the first); gates: the selections' count.
 */
export function countsTable(counts, gates, { sites = 1, poses = DEFAULT_POSES } = {}) {
    const c = plainCounts(counts);
    const rows = sites > 1 && poses === 'repose';
    const cells = (rowCount, particles) => [...(rows ? [formatCount(rowCount)] : []), formatCount(particles), formatPercent(particles, c.eligible)];
    return {
        columns: rows ? ['Rows', 'Particles', '%'] : ['Particles', '%'],
        selected: cells(c.union, c.unionParticles),
        gates: Array.from({ length: gates }, (_, g) => cells(c.perGate[g] ?? 0, (sites > 1 ? c.perGateParticles[g] : c.perGate[g]) ?? 0)),
        complement: cells(c.complement, c.complement)
    };
}

/**
 * A selection's own count, as the export dialog lists it: "1,844 rows · 1,763 particles" (re-posed under symmetry),
 * "828 particles (whole)" (an invariant selection), "1,763 particles" (original poses), or the plain count (one site).
 */
export function gateLine(counts, g, { sites = 1, poses = DEFAULT_POSES, invariant = false } = {}) {
    const c = plainCounts(counts);
    if (sites <= 1) return { value: formatCount(c.perGate[g]) };
    const particles = plural(c.perGateParticles[g] ?? 0, 'particle', 'particles');
    if (invariant) return { value: `${particles} (whole)` };
    if (poses === 'original') return { value: particles };
    return { value: `${plural(c.perGate[g] ?? 0, 'row', 'rows')} · ${particles}` };
}

/**
 * An existing export's counts line (contract §3.7): "5,385 rows (3,697 particles) · 145 complement · re-posed", "3,697
 * particles · 145 complement · original poses" under symmetry, round 2's "734 selected · 3,131 complement" otherwise;
 * '' without shown counts.
 */
export function exportCountsText(exportSummary) {
    const c = exportSummary?.shownCounts;
    if (!c) return '';
    if (!((exportSummary.sites ?? 1) > 1))
        return `${formatCount(c.union)} selected · ${formatCount(c.complement)} complement`;
    const particles = c.unionParticles ?? c.union;
    if (exportPoses(exportSummary) === 'repose')
        return `${plural(c.union, 'row', 'rows')} (${plural(particles, 'particle', 'particles')}) · ${formatCount(c.complement)} complement · re-posed`;
    return `${plural(particles, 'particle', 'particles')} · ${formatCount(c.complement)} complement · original poses`;
}

// ── Symmetry texts: cards, legend, the export dialog ──────────────────────────

/** "+0.89" (G = 2: closure_gram[1]) or "−0.12…+0.89" (G > 2: over g ≥ 1), or null when unknown. */
export function closureCosText(closure, G) {
    const gram = closure?.gram;
    if (!gram || gram.length !== G || G < 2) return null;
    const rest = Array.from(gram).slice(1).map(Number);
    if (!rest.every(Number.isFinite)) return null;
    if (G === 2) return formatSigned(rest[0]);
    const lo = formatSigned(Math.min(...rest)), hi = formatSigned(Math.max(...rest));
    return lo === hi ? lo : `${lo}…${hi}`;
}

function nameList(names) {
    if (names.length <= 1) return names.join('');
    return `${names.slice(0, -1).join(', ')} and ${names.at(-1)}`;
}

/**
 * The closure line of generator k's card (G > 1; contract §3.4): { line, status, overlap }. line "closure rank 1 of 2 ·
 * cos +0.89 · symmetric 94 % · cross-site |corr| ≤ 0.33" (the largest cross-site correlation with any generator);
 * status the consequence of a rank-1 closure or null; overlap the warning chip text when cross_closure_overlap > 0.5,
 * or null. closure: { rank, gram, crossSiteCorrelation, crossClosureOverlap } (any may be missing). null with one site.
 */
export function closureCard(layout, k, closure) {
    const G = layout.sites;
    if (G === 1) return null;
    const parts = [];
    const rank = closure?.rank;
    if (Number.isInteger(rank) && rank >= 0) parts.push(`closure rank ${rank} of ${G}`);
    const cos = closureCosText(closure, G);
    if (cos) parts.push(`cos ${cos}`);
    const share = symmetricShare(closure);
    if (share != null) parts.push(`symmetric ${formatShare(share)}`);
    const corr = closure?.crossSiteCorrelation;
    if (typeof corr === 'number' && Number.isFinite(corr)) parts.push(`cross-site |corr| ≤ ${corr.toFixed(2)}`);
    let status = null;
    switch (layout.characterStatus[k]) {
        case 'trivial': status = `sites move as one: use ΣPC${k + 1}`; break;
        case 'signed': {
            const { plus, minus } = characterSites(layout, k);
            status = `sites move oppositely (+ ${siteList(plus)}, − ${siteList(minus)}): use Σ±PC${k + 1}`;
            break;
        }
        case 'invalid': status = 'closure signs are not a group character'; break;
        default: break;
    }
    const overlap = closure?.crossClosureOverlap;
    return {
        line: parts.length ? parts.join(' · ') : null,
        status,
        overlap: typeof overlap === 'number' && overlap > 0.5 ? `overlaps another generator's copies (${overlap.toFixed(2)})` : null
    };
}

/**
 * The points of a 'binned' reply (contract §3.3): { particles E (eligible), points E·G, drawn (points binned: all,
 * or the sample's), fraction (of particles binned) }. Round-2 replies count particles only.
 */
export function binnedPoints(reply, G = 1) {
    const points = Number.isFinite(reply?.points) ? reply.points : Number(reply?.eligible ?? 0) * G;
    const particles = G > 0 ? points / G : points;
    const fraction = Number.isFinite(reply?.sampleFraction) ? Math.min(1, reply.sampleFraction) : 1;
    const drawn = Number.isFinite(reply?.sampledParticles) && fraction < 1 ? reply.sampledParticles * G : points;
    return { particles, points, drawn, fraction };
}

/**
 * The first legend entry under the plot: "Posterior means · ×2 site relabellings · 1-in-2 sample" (what: how Beam
 * computed the latents; the relabelling count with sites > 1, the sample when the histogram is drawn from one).
 */
export function pointsLegend({ what = 'Posterior means', sites: G = 1, fraction = 1 }) {
    const parts = [what];
    if (G > 1) parts.push(`×${G} site relabellings`);
    if (fraction < 1 && fraction > 0) parts.push(`1-in-${Math.round(1 / fraction)} sample`);
    return parts.join(' · ');
}

/**
 * What an export will write (contract §3.6), from the frozen evaluation's counts of both pose modes:
 * { selected, complement, references, summary, notes: string[], warnings: string[] }. summary is "Selected: 5,385 rows
 * from 3,697 particles (2,278 re-posed) · Complement: 145 particles · References: 4 maps (mean states)" (re-posed;
 * "(… re-posed)" only when countsByPoses (or its repose counts) carries reposedRows) or "Selected: 3,697 particles at
 * their original poses · Complement: 145 particles · References: 4 symmetrized maps (group averages)"; notes the expansion advice
 * (re-posed) and the trilinear references; warnings the tilt-series one (lead decision L2, re-posed tilt-series data
 * only). One site: "Selected: 3,697 particles · Complement: 145 particles · References: 4 maps (mean states)".
 * trilinearSites: sites whose operator is not exact (default: from the layout).
 */
export function describeWritten(countsByPoses, poses, layout, {
    isTilt = false, trilinearSites = null, siteGates = [], noiseGates = []
} = {}) {
    const G = layout.sites;
    const mode = effectivePoses(layout, poses);
    const raw = countsByPoses?.[mode] ?? countsByPoses?.repose ?? countsByPoses?.original;
    const c = plainCounts(raw);
    const gates = c.perGate.length;
    const notes = [], warnings = [];
    let selected, complement, references;
    if (G <= 1) {
        selected = `Selected: ${plural(c.union, 'particle', 'particles')}`;
        complement = `Complement: ${plural(c.complement, 'particle', 'particles')}`;
        references = `References: ${gates === 1 ? '1 map (mean state)' : `${formatCount(gates)} maps (mean states)`}`;
    } else if (mode === 'repose') {
        // The engine reports re-posed rows beside the two modes' counts (countsByPoses.reposedRows).
        const reposedRows = countsByPoses?.reposedRows ?? raw?.reposedRows;
        const reposed = Number.isFinite(reposedRows) ? ` (${formatCount(reposedRows)} re-posed)` : '';
        selected = `Selected: ${plural(c.union, 'row', 'rows')} from ${plural(c.unionParticles, 'particle', 'particles')}${reposed}`;
        complement = `Complement: ${plural(c.complement, 'particle', 'particles')}`;
        references = `References: ${gates === 1 ? '1 map (mean state)' : `${formatCount(gates)} maps (mean states)`}`;
        notes.push(`${isTilt ? 'Particles' : 'Images'} repeat up to ${G}×: refine without symmetry and do not deduplicate.`);
        if (isTilt === true) warnings.push(TILT_REPOSE_WARNING);
        else if (isTilt == null) warnings.push(TILT_UNKNOWN_WARNING);
        // Gates whose particles are all in earlier gates, at other site relabellings (decision A counts every one).
        const shared = sharedParticles(countsByPoses);
        const all = shared.map((s, g) => (s.all ? g : -1)).filter(g => g >= 0);
        if (all.length)
            warnings.push(`${gatesPhrase(all)} ${all.length === 1 ? 'holds' : 'hold'} only particles of earlier selections at other ` +
                'site relabellings: the same state seen from another site.');
        const some = shared.map((s, g) => (s.shared > 0 && !s.all ? g : -1)).filter(g => g >= 0);
        if (some.length) {
            const counts = some.map(g => formatCount(shared[g].shared));
            const last = shared[some.at(-1)].shared;
            notes.push(`${gatesPhrase(some)} ${some.length === 1 ? 'shares' : 'share'} ${nameList(counts)} ` +
                `${last === 1 && some.length === 1 ? 'particle' : 'particles'} with earlier selections at other site relabellings; ` +
                'they are in both classes.');
        }
    } else {
        selected = `Selected: ${plural(c.unionParticles, 'particle', 'particles')} at their original poses`;
        complement = `Complement: ${plural(c.complement, 'particle', 'particles')}`;
        references = `References: ${gates === 1 ? '1 symmetrized map (group average)' : `${formatCount(gates)} symmetrized maps (group averages)`}`;
        if (siteGates.length)
            warnings.push(`${gatesPhrase(siteGates)} ${siteGates.length === 1 ? 'selects' : 'select'} one site's state: the ` +
                'group-averaged reference blurs it (cancels it on a Σ± axis). Re-posed copies keep it.');
    }
    if (G > 1 && noiseGates.length)
        warnings.push(noiseGates.map(({ gate, axes }) => `Selection ${gate + 1} uses ${nameList(axes.map(a => a.label))}`).join('; ') +
            `: per-site noise (closure rank 1). Use ${nameList([...new Set(noiseGates.flatMap(n => n.axes.map(a => a.sum)))])} instead.`);
    if (G > 1) {
        const trilinear = trilinearSites ?? Array.from(layout.exact).filter(e => !e).length;
        if (trilinear > 0) notes.push(`References use trilinear rotation for ${trilinear} of ${G} sites (slightly smoothed).`);
    }
    return { selected, complement, references, summary: [selected, complement, references].join(' · '), notes, warnings };
}

/** Whether a gate is invariant (whole particle) in this layout; false for gates that do not fit it. */
export function gateIsInvariant(layout, gate) {
    try { return isInvariantGate(layout, gate); } catch { return false; }
}

/** Whether a gate or axis pair is canonical in this layout (false for axes that do not fit it). */
export function gateIsCanonical(layout, gate) {
    try { return isCanonicalGate(layout, gate); } catch { return false; }
}

/** The label of axis a (layout labels: 'PC1', 's2PC1', 'ΣPC1', 'Σ±PC2'). */
export function labelOf(layout, a) {
    try { return axisLabel(layout, a); } catch { return `axis ${a}`; }
}
