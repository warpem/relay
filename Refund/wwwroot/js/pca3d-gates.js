/**
 * Membership of pca3d latent-space gates.
 *
 * The browser shows the counts this module computes; the export job writes the rows that
 * Refund/Utils/Pca3DGates.cs selects. Both implement the rules below exactly. Round-2 (one site)
 * results are pinned by Refund.Tests/TestData/pca3d/gates-golden.json, the symmetry-site rules by
 * closure-gates-golden.json (node:test and xUnit read both).
 *
 * Rules:
 * - Latents and amplitudes are float64 values rounded to float32 (Math.fround) before any
 *   comparison. Gate geometry stays float64. All arithmetic is float64, in the order written.
 * - A row is eligible when it is valid, is copy 0 (symmetry copies are never members and
 *   never in the complement), satisfies amplitudeMin <= amplitude < amplitudeMax for the
 *   bounds that are set, and its half (0-based, as in the npz) is listed in halves when set.
 * - A gate contains nothing whose rounded coordinate on one of its axes is NaN or infinite,
 *   inverted or not.
 * - rect: x0 <= x < x1 && y0 <= y < y1, with each pair of bounds sorted.
 * - slab: lo <= v < hi on axisX, bounds sorted.
 * - polygon: even-odd crossings. Edge k runs from vertex k (i) to vertex (k + 1) mod n (j);
 *   it is crossed when (yi > y) !== (yj > y) && x < xi + (y - yi) * (xj - xi) / (yj - yi).
 * - invert flips containment.
 * - The class of an eligible row is 1 + the index of the first gate containing it, else 0.
 *   Ineligible rows have class 0 too; evaluateSelection also returns the eligibility mask.
 *
 * Symmetry sites (a layout from pca3d-layout.js with G > 1 sites; contract §2.3–§2.5):
 * - Every eligible particle i is classified under each site relabelling w = 0 … G−1: a site axis
 *   a = g·K + k reads latent column table[g][w]·K + k; a sum axis D + k reads χ_k(w)·u_k, with
 *   u_k = float32((Σ_g χ_k(g)·z[g·K + k], float64, g ascending) / √G) (layout.siteSum's rule).
 *   classes are particle-major: classes[i·G + w].
 * - A gate is invariant when it reads only sum axes with a trivial character: it holds every
 *   relabelling of a particle or none, and writes one row per particle.
 * - With G > 1 every gate must be canonical (its first site axis reads site 1, or it reads only
 *   sum axes); compileSelection refuses others.
 * - Rows (planRows): 'repose' writes (w, gate) for every relabelling a gate owns (an invariant
 *   gate only at the first one it owns), 'original' one row (0, the smallest owning gate) per
 *   matched particle. Eligible particles that no gate owns under any relabelling are the
 *   complement (one row at the original pose in both modes).
 * - Gate means add the unpermuted float32 latents (as float64) of a gate's rows per relabelling
 *   w in row order, then sum over w (ascending) the partial sums read through p_w, and divide by
 *   the gate's row count (gateMeans). The export job (C#) reproduces them bit for bit.
 *
 * Gate numbers (bounds, vertices, amplitude bounds) must be finite with magnitude <= 1e30.
 * Polygons have 3 to 256 vertices; a selection has at most 255 gates.
 */

// No imports: pages, workers and tests load this module on its own. Layouts are made by
// pca3d-layout.js (makeLayout); this module reads their fields (sites, generators, dimension,
// axisCount, table, characters, signed) with that module's rules, which the goldens pin.

export const MAX_GATES = 255;
export const MAX_POLYGON_VERTICES = 256;
export const COORDINATE_LIMIT = 1e30;

const SHAPE_RECT = 1;
const SHAPE_POLYGON = 2;
const SHAPE_SLAB = 3;
const SHAPES = Object.freeze({ rect: SHAPE_RECT, polygon: SHAPE_POLYGON, slab: SHAPE_SLAB });

// Edge table and bounding-box prefilter. Neither changes a result: a row's bucket is found
// with the same monotone function that placed every edge, so all edges spanning its y are
// in it; rows outside the y range cross no edge; rows farther than xMargin left or right of
// the x range cross every edge at their y (an even number) or none. The margin exceeds the
// rounding error of the crossing formula many times over; it is disabled (Infinity) when an
// edge is so flat that dividing by its height could amplify underflow.
const MAX_BUCKETS = 256;
// About 160 KB of edge table per gate at most, whatever the polygon's shape.
const MAX_EDGE_ENTRIES = 4096;
const X_MARGIN_RELATIVE = 2 ** -40;
const X_MARGIN_ABSOLUTE = 1e-200;
const MIN_EDGE_HEIGHT = 1e-100;

const COMPILED_GATE = Symbol('pca3d compiled gate');
const COMPILED_SELECTION = Symbol('pca3d compiled selection');

function fail(message) {
    throw new Error(`pca3d selection: ${message}`);
}

function bound(value, what) {
    if (typeof value !== 'number' || !Number.isFinite(value) || Math.abs(value) > COORDINATE_LIMIT)
        fail(`${what} must be a finite number with magnitude at most 1e30`);
    return value;
}

function axisIndex(value, what, componentCount, unit = 'components') {
    if (!Number.isInteger(value) || value < 0)
        fail(`${what} must be a component index >= 0`);
    if (componentCount != null && value >= componentCount)
        fail(`${what} ${value} is out of range for ${componentCount} ${unit}`);
    return value;
}

function bucketIndex(v, low, scale, buckets) {
    const b = Math.floor((v - low) * scale);
    return b >= 0 ? (b < buckets ? b : buckets - 1) : 0;
}

function compilePolygon(points, compiled) {
    if (!Array.isArray(points) || points.length < 3 || points.length > MAX_POLYGON_VERTICES)
        fail(`a polygon needs 3 to ${MAX_POLYGON_VERTICES} points`);
    const n = points.length;
    const xs = new Float64Array(n), ys = new Float64Array(n);
    let xMin = Infinity, xMax = -Infinity, yMin = Infinity, yMax = -Infinity;
    for (let k = 0; k < n; k++) {
        const p = points[k];
        if (!Array.isArray(p) || p.length !== 2)
            fail(`polygon point ${k} must be [x, y]`);
        const x = bound(p[0], `polygon point ${k} x`), y = bound(p[1], `polygon point ${k} y`);
        xs[k] = x;
        ys[k] = y;
        if (x < xMin) xMin = x;
        if (x > xMax) xMax = x;
        if (y < yMin) yMin = y;
        if (y > yMax) yMax = y;
    }

    // Horizontal edges are never crossed: (yi > y) === (yj > y) when yi === yj.
    const edges = [];
    let minHeight = Infinity;
    for (let k = 0; k < n; k++) {
        const j = k + 1 === n ? 0 : k + 1;
        if (ys[k] === ys[j]) continue;
        edges.push(k);
        const height = Math.abs(ys[j] - ys[k]);
        if (height < minHeight) minHeight = height;
    }

    const xMargin = minHeight >= MIN_EDGE_HEIGHT
        ? X_MARGIN_RELATIVE * (Math.max(Math.abs(xMin), Math.abs(xMax)) + (xMax - xMin)) + X_MARGIN_ABSOLUTE
        : Infinity;

    let buckets = Math.min(MAX_BUCKETS, Math.max(1, edges.length));
    let scale = buckets / (yMax - yMin);
    if (!(yMax > yMin) || !Number.isFinite(scale)) {
        buckets = 1;
        scale = 0;
    }

    // Each edge is listed in every bucket its y span touches, so edges spanning many buckets (in
    // a zigzag every edge can span all of them) halve the bucket count until the table holds at
    // most MAX_EDGE_ENTRIES. That changes no result: edges and rows are bucketed by the same
    // function for any count. Mirrors Pca3DGates.cs.
    const first = new Int32Array(edges.length), last = new Int32Array(edges.length);
    for (;;) {
        let spans = 0;
        edges.forEach((k, e) => {
            const j = k + 1 === n ? 0 : k + 1;
            first[e] = bucketIndex(Math.min(ys[k], ys[j]), yMin, scale, buckets);
            last[e] = bucketIndex(Math.max(ys[k], ys[j]), yMin, scale, buckets);
            spans += last[e] - first[e] + 1;
        });
        if (spans <= MAX_EDGE_ENTRIES || buckets === 1) break;
        buckets = Math.floor(buckets / 2);
        scale = buckets / (yMax - yMin);
    }
    const start = new Int32Array(buckets + 1);
    for (let e = 0; e < edges.length; e++)
        for (let b = first[e]; b <= last[e]; b++) start[b + 1]++;
    for (let b = 0; b < buckets; b++) start[b + 1] += start[b];

    const entries = start[buckets];
    const exi = new Float64Array(entries), eyi = new Float64Array(entries), eyj = new Float64Array(entries);
    const edx = new Float64Array(entries), edy = new Float64Array(entries);
    const cursor = start.slice(0, buckets);
    edges.forEach((k, e) => {
        const j = k + 1 === n ? 0 : k + 1;
        for (let b = first[e]; b <= last[e]; b++) {
            const at = cursor[b]++;
            exi[at] = xs[k];
            eyi[at] = ys[k];
            eyj[at] = ys[j];
            edx[at] = xs[j] - xs[k];
            edy[at] = ys[j] - ys[k];
        }
    });

    Object.assign(compiled, {
        xLow: xMin - xMargin, xHigh: xMax + xMargin, yLow: yMin, yHigh: yMax,
        buckets, scale, start, exi, eyi, eyj, edx, edy
    });
}

// A deep, frozen copy of plain data (objects, arrays and primitives), so a compiled gate or
// selection keeps describing what it evaluates when the caller edits its input afterwards.
function snapshot(value) {
    if (value === null || typeof value !== 'object') return value;
    if (value[COMPILED_GATE] || value[COMPILED_SELECTION]) return value.source;
    if (Array.isArray(value)) return Object.freeze(value.map(snapshot));
    const copy = {};
    for (const key of Object.keys(value)) copy[key] = snapshot(value[key]);
    return Object.freeze(copy);
}

/**
 * Validates a gate and builds its evaluator. Pass componentCount (the number of axes) to check
 * the axes; unit names them in messages. Accepts an already compiled gate. Throws on any invalid field. The compiled gate's
 * `source` is a frozen copy of the gate it was compiled from.
 */
export function compileGate(gate, componentCount, unit = 'components') {
    if (gate && gate[COMPILED_GATE]) {
        if (componentCount != null && Math.max(gate.axisX, gate.axisY) >= componentCount)
            fail(`gate axes are out of range for ${componentCount} ${unit}`);
        return gate;
    }
    if (!gate || typeof gate !== 'object' || Array.isArray(gate))
        fail('a gate must be an object');
    // Compile from a copy, which becomes `source`: editing the input later changes neither.
    gate = snapshot(gate);
    const shape = Object.hasOwn(SHAPES, gate.shape) ? SHAPES[gate.shape] : 0;
    if (shape === 0)
        fail(`unknown gate shape ${JSON.stringify(gate.shape)}`);
    if (gate.invert !== undefined && typeof gate.invert !== 'boolean')
        fail('invert must be true or false');
    for (const key of ['id', 'name', 'color'])
        if (gate[key] != null && typeof gate[key] !== 'string')
            fail(`${key} must be a string`);

    const compiled = {
        [COMPILED_GATE]: true,
        source: gate,
        shape,
        axisX: axisIndex(gate.axisX, 'axisX', componentCount, unit),
        axisY: -1,
        invert: gate.invert === true
    };
    if (shape === SHAPE_SLAB) {
        const slab = gate.slab;
        if (!slab || typeof slab !== 'object')
            fail('a slab gate needs slab: {lo, hi}');
        const lo = bound(slab.lo, 'slab.lo'), hi = bound(slab.hi, 'slab.hi');
        compiled.lo = Math.min(lo, hi);
        compiled.hi = Math.max(lo, hi);
    } else {
        compiled.axisY = axisIndex(gate.axisY, 'axisY', componentCount, unit);
        if (shape === SHAPE_RECT) {
            const rect = gate.rect;
            if (!rect || typeof rect !== 'object')
                fail('a rect gate needs rect: {x0, x1, y0, y1}');
            const x0 = bound(rect.x0, 'rect.x0'), x1 = bound(rect.x1, 'rect.x1');
            const y0 = bound(rect.y0, 'rect.y0'), y1 = bound(rect.y1, 'rect.y1');
            compiled.x0 = Math.min(x0, x1);
            compiled.x1 = Math.max(x0, x1);
            compiled.y0 = Math.min(y0, y1);
            compiled.y1 = Math.max(y0, y1);
        } else {
            compilePolygon(gate.points, compiled);
        }
    }
    return Object.freeze(compiled);
}

// x and y are rounded and finite.
function polygonContains(c, x, y) {
    if (y < c.yLow || y >= c.yHigh || x < c.xLow || x > c.xHigh) return false;
    const b = bucketIndex(y, c.yLow, c.scale, c.buckets);
    const exi = c.exi, eyi = c.eyi, eyj = c.eyj, edx = c.edx, edy = c.edy;
    let inside = false;
    for (let e = c.start[b], end = c.start[b + 1]; e < end; e++) {
        const yi = eyi[e];
        if ((yi > y) !== (eyj[e] > y) && x < exi[e] + (y - yi) * edx[e] / edy[e]) inside = !inside;
    }
    return inside;
}

/**
 * Whether the gate contains the point. x and y are latent values on the gate's axisX and
 * axisY (y is ignored for slabs); they are rounded to float32 here. A raw gate is compiled on
 * every call (nothing is cached, so gates may be edited in place); pass a compiled gate in
 * hot code. Compiled gates and selections snapshot their source.
 */
export function contains(gate, x, y) {
    const c = compileGate(gate);
    const fx = Math.fround(x);
    if (fx - fx !== 0) return false;
    if (c.shape === SHAPE_SLAB) return (c.lo <= fx && fx < c.hi) !== c.invert;
    const fy = Math.fround(y);
    if (fy - fy !== 0) return false;
    const inside = c.shape === SHAPE_RECT
        ? c.x0 <= fx && fx < c.x1 && c.y0 <= fy && fy < c.y1
        : polygonContains(c, fx, fy);
    return inside !== c.invert;
}

// --- Layout readers (pca3d-layout.js rules) ------------------------------------------------

// A one-site layout of D latent columns (round 2), with the fields this module reads.
function oneSiteLayout(D) {
    return Object.freeze({
        format: 'plain', symmetry: null, sites: 1, generators: D, dimension: D, axisCount: D,
        table: Int32Array.of(0), inverse: Int32Array.of(0), exact: Uint8Array.of(1),
        characters: new Int8Array(D).fill(1), characterStatus: Object.freeze(new Array(D).fill('none')),
        signed: new Uint8Array(D)
    });
}

function usedAxes(gate) {
    return [gate.axisX, gate.axisY].filter(a => a != null && a >= 0);
}

// pca3d-layout.js isInvariantGate: G > 1 and every axis a sum axis with a trivial character.
function invariantIn(layout, gate) {
    if (layout.sites === 1) return false;
    const axes = usedAxes(gate);
    return axes.length > 0 && axes.every(a => a >= layout.dimension && layout.signed[a - layout.dimension] !== 1);
}

// The site of the first site axis (X, else Y), or -1 when the gate reads only sum axes.
function firstSite(layout, gate) {
    for (const a of usedAxes(gate)) if (a < layout.dimension) return Math.floor(a / layout.generators);
    return -1;
}

// pca3d-layout.js isCanonicalGate.
function canonicalIn(layout, gate) {
    return layout.sites === 1 || firstSite(layout, gate) <= 0;
}

// pca3d-layout.js relabelIndex: p_w[g·K + k] = table[g][w]·K + k.
function relabelling(layout, w) {
    const { sites: G, generators: K, table } = layout;
    const p = new Int32Array(G * K);
    for (let g = 0; g < G; g++) for (let k = 0; k < K; k++) p[g * K + k] = table[g * G + w] * K + k;
    return p;
}

// pca3d-layout.js siteSum: float32((Σ_g χ_k(g)·row[g·K + k], float64, g ascending) / √G).
function sumAxisValue(row, layout, k) {
    const { sites: G, generators: K, characters } = layout;
    let sum = 0;
    for (let g = 0; g < G; g++) sum += characters[k * G + g] * Number(row[g * K + k]);
    return Math.fround(sum / Math.sqrt(G));
}

// pca3d-layout.js symmetrize: sym(z)[g·K + k] = (Σ_g' z[g'·K + k]) / G.
function groupAverage(z, layout) {
    const { sites: G, generators: K } = layout;
    const out = new Float64Array(G * K);
    for (let k = 0; k < K; k++) {
        let sum = 0;
        for (let g = 0; g < G; g++) sum += Number(z[g * K + k]);
        const mean = sum / G;
        for (let g = 0; g < G; g++) out[g * K + k] = mean;
    }
    return out;
}

function isLayout(value) {
    return value != null && typeof value === 'object' && Number.isInteger(value.axisCount) && value.table instanceof Int32Array;
}

/**
 * Validates a selection {gates, combine: 'union', filters: {validOnly, amplitudeMin,
 * amplitudeMax, halves}} and compiles its gates. The second argument is the number of latent
 * components (round 2: one site, axes are columns) or a layout (pca3d-layout.js makeLayout):
 * then axes must be < layout.axisCount and, with G > 1 sites, every gate must be canonical.
 * Accepts an already compiled selection (compiled again when it was compiled for another layout).
 * The compiled selection's `source` is a frozen copy of what it was compiled from; `invariant`
 * says per gate whether it reads only sum axes with a trivial character (isInvariantGate).
 */
export function compileSelection(selection, layoutOrComponentCount) {
    const layout = isLayout(layoutOrComponentCount) ? layoutOrComponentCount : null;
    const componentCount = layout ? layout.axisCount : layoutOrComponentCount;
    if (selection && selection[COMPILED_SELECTION]) {
        if (layout !== null && selection.layout !== layout) return compileSelection(selection.source, layout);
        if (componentCount != null && selection.componentsUsed > componentCount)
            fail(`selection axes are out of range for ${componentCount} components`);
        return selection;
    }
    if (!selection || typeof selection !== 'object' || Array.isArray(selection))
        fail('a selection must be an object');
    const gates = selection.gates ?? [];
    if (!Array.isArray(gates))
        fail('gates must be an array');
    if (gates.length > MAX_GATES)
        fail(`at most ${MAX_GATES} gates`);
    if (selection.combine != null && selection.combine !== 'union')
        fail(`unsupported combine ${JSON.stringify(selection.combine)}; only 'union' is defined`);

    const filters = selection.filters ?? {};
    if (typeof filters !== 'object' || Array.isArray(filters))
        fail('filters must be an object');
    if (filters.validOnly !== undefined && filters.validOnly !== true)
        fail('validOnly is always true: invalid rows are never selected');
    const amplitudeMin = filters.amplitudeMin == null ? null : bound(filters.amplitudeMin, 'amplitudeMin');
    const amplitudeMax = filters.amplitudeMax == null ? null : bound(filters.amplitudeMax, 'amplitudeMax');
    let halves = null;
    if (filters.halves != null) {
        if (!Array.isArray(filters.halves) || !filters.halves.every(Number.isInteger))
            fail('halves must be an array of integers');
        halves = Object.freeze([...filters.halves]);
    }

    const unit = layout ? 'axes' : 'components';
    const compiled = gates.map(g => compileGate(g, componentCount, unit));
    if (layout !== null && layout.sites > 1) {
        compiled.forEach((g, i) => {
            if (!canonicalIn(layout, g.source))
                fail(`Selection ${i + 1} reads site ${firstSite(layout, g.source) + 1} first; a selection must read site 1 first (or only sum axes).`);
        });
    }
    const invariant = compiled.map(g => layout !== null && invariantIn(layout, g.source));
    const componentsUsed = compiled.reduce((m, g) => Math.max(m, g.axisX + 1, g.axisY + 1), 0);
    return Object.freeze({
        [COMPILED_SELECTION]: true,
        // A frozen copy, with each gate as compiled: what an export must send to select these rows.
        source: snapshot({ ...selection, gates: compiled.map(g => g.source) }),
        gates: Object.freeze(compiled),
        invariant: Object.freeze(invariant),
        layout,
        amplitudeMin,
        amplitudeMax,
        halves,
        componentsUsed
    });
}

function halfAllowed(halves, h) {
    for (let k = 0; k < halves.length; k++) if (halves[k] === h) return true;
    return false;
}

/**
 * Eligibility of one row (valid, copy 0, amplitude and half filters). copy and half may be
 * numbers or BigInts (an npz read as 'bigint64'); copy defaults to 0.
 */
export function isEligible(selection, amplitude, half, valid, copy) {
    const s = compileSelection(selection);
    if (!valid || Number(copy ?? 0) !== 0) return false;
    if (s.amplitudeMin !== null || s.amplitudeMax !== null) {
        const a = Math.fround(Number(amplitude));
        if (s.amplitudeMin !== null && !(a >= s.amplitudeMin)) return false;
        if (s.amplitudeMax !== null && !(a < s.amplitudeMax)) return false;
    }
    return s.halves === null || halfAllowed(s.halves, Number(half));
}

/**
 * Class of one row: 1 + the first containing gate's index, or 0 (also for ineligible rows).
 * latentRow holds the row's latents (float64 or float32) by component. Mirrors
 * Pca3DSelectionEvaluator.Evaluate in C#.
 */
export function classifyRow(selection, latentRow, amplitude, half, valid, copy) {
    const s = compileSelection(selection);
    if (latentRow.length < s.componentsUsed)
        fail(`a latent row needs at least ${s.componentsUsed} components`);
    if (!isEligible(s, amplitude, half, valid, copy)) return 0;
    for (let g = 0; g < s.gates.length; g++) {
        const c = s.gates[g];
        if (contains(c, latentRow[c.axisX], c.axisY >= 0 ? latentRow[c.axisY] : 0)) return g + 1;
    }
    return 0;
}

function float32Column(column, cache) {
    if (column instanceof Float32Array) return column;
    let converted = cache.get(column);
    if (!converted) {
        converted = Float32Array.from(column);
        cache.set(column, converted);
    }
    return converted;
}

// BigInt columns as float64 numbers: exact below 2^53, and never wrapped into another value
// (a large copy stays nonzero, a large half matches no listed half).
function numberColumn(column) {
    if (typeof BigInt64Array !== 'undefined' && (column instanceof BigInt64Array || column instanceof BigUint64Array))
        return Float64Array.from(column, Number);
    return column;
}

// ---------------------------------------------------------------------------------------------
// Symmetry sites: per-particle classes over relabellings, bitset kernels, rows, counts, means
// ---------------------------------------------------------------------------------------------

const LITTLE_ENDIAN = new Uint8Array(new Uint32Array([1]).buffer)[0] === 1;
// NIBBLE_BYTES[b] has byte j = 0xff where bit j of b is set.
const NIBBLE_BYTES = Int32Array.from({ length: 16 }, (_, b) =>
    (b & 1 ? 0xff : 0) | (b & 2 ? 0xff00 : 0) | (b & 4 ? 0xff0000 : 0) | (b & 8 ? 0xff000000 : 0));

function checkPoses(poses) {
    if (poses !== 'repose' && poses !== 'original') fail(`poses must be 'repose' or 'original', not ${JSON.stringify(poses)}`);
    return poses;
}

function invariantFlags(invariant, gateCount) {
    const flags = new Uint8Array(gateCount);
    if (invariant != null) for (let g = 0; g < gateCount; g++) flags[g] = invariant[g] ? 1 : 0;
    return flags;
}

/**
 * Classes of one particle under every relabelling w (contract §2.3): out[w] = 1 + the first gate
 * containing the particle's point under w, else 0; all 0 when the particle is not eligible.
 * latentRow holds the particle's D latents (float64 values are rounded to float32 first).
 * Mirrors Pca3DSelectionEvaluator.Classify in C#. → Uint8Array(G)
 */
export function classifyParticle(selection, latentRow, layout, amplitude, half, valid) {
    const s = compileSelection(selection, layout);
    const { sites: G, generators: K, dimension: D } = layout;
    if (latentRow.length < D) fail(`a latent row needs ${D} values`);
    const out = new Uint8Array(G);
    if (!isEligible(s, amplitude, half, valid, 0)) return out;
    const row = Float32Array.from({ length: D }, (_, j) => latentRow[j]);
    const sums = new Float64Array(K);
    if (G > 1) for (let k = 0; k < K; k++) sums[k] = sumAxisValue(row, layout, k);
    const value = (a, w) => {
        if (a < D) return row[layout.table[Math.floor(a / K) * G + w] * K + a % K];
        const k = a - D;
        return layout.characters[k * G + w] * sums[k];
    };
    for (let w = 0; w < G; w++) {
        for (let g = 0; g < s.gates.length; g++) {
            const c = s.gates[g];
            if (contains(c, value(c.axisX, w), c.axisY >= 0 ? value(c.axisY, w) : 0)) {
                out[w] = g + 1;
                break;
            }
        }
    }
    return out;
}

/**
 * The Selected rows of one eligible particle (contract §2.4), in output order: [w, gate] with
 * gate the 1-based gate number. classes[offset + w] are its G classes; invariant[g] whether gate
 * g + 1 is invariant. 'repose': every relabelling a gate owns, an invariant gate only at the
 * first relabelling it owns; 'original': one row [0, smallest owning gate]. No owner: [].
 */
export function planRows(classes, offset, G, invariant, poses) {
    checkPoses(poses);
    const rows = [];
    if (poses === 'original') {
        let min = 0;
        for (let w = 0; w < G; w++) {
            const c = classes[offset + w];
            if (c !== 0 && (min === 0 || c < min)) min = c;
        }
        if (min !== 0) rows.push([0, min]);
        return rows;
    }
    const seen = new Set();
    for (let w = 0; w < G; w++) {
        const c = classes[offset + w];
        if (c === 0) continue;
        if (invariant?.[c - 1]) {
            if (seen.has(c)) continue;
            seen.add(c);
        }
        rows.push([w, c]);
    }
    return rows;
}

/** Number of 32-bit words of a bitset over n particles × G relabellings (bit i·G + w). */
export function bitsetWords(n, G) {
    return Math.ceil(n * G / 32);
}

// Sets bits [start, start + count).
function setRun(bits, start, count) {
    const end = start + count;
    for (let b = start; b < end;) {
        const offset = b & 31, take = Math.min(32 - offset, end - b);
        bits[b >>> 5] |= take === 32 ? -1 : ((1 << take) - 1) << offset;
        b += take;
    }
}

/**
 * The (particle, relabelling) bitset of eligible particles: bits i·G … i·G + G − 1 set when
 * eligible[i] is truthy. → Uint32Array(bitsetWords(n, G))
 */
export function eligiblePairs(eligible, n, G, out = null) {
    const bits = out ?? new Uint32Array(bitsetWords(n, G));
    bits.fill(0);
    if (G === 1) {
        for (let i = 0; i < n; i++) if (eligible[i]) bits[i >>> 5] |= 1 << (i & 31);
        return bits;
    }
    for (let i = 0; i < n; i++) if (eligible[i]) setRun(bits, i * G, G);
    return bits;
}

// Kernels: set bit (i·stride + offset) of `out` for every particle i < n whose point is contained. They are
// branch-free (comparisons combined as 0/1), which is several times faster than branching on points that fall
// unpredictably on either side of a bound; every bit is still decided by the rules above. Non-finite coordinates are
// never contained: without invert the comparisons with finite bounds already fail, inverted gates test finiteness.
function hitsRect(c, xs, ys, out, n, stride, offset) {
    const x0 = c.x0, x1 = c.x1, y0 = c.y0, y1 = c.y1;
    if (!c.invert) {
        for (let i = 0, b = offset; i < n; i++, b += stride) {
            const x = xs[i], y = ys[i];
            out[b >>> 5] |= ((x0 <= x) & (x < x1) & (y0 <= y) & (y < y1)) << (b & 31);
        }
        return;
    }
    for (let i = 0, b = offset; i < n; i++, b += stride) {
        const x = xs[i], y = ys[i];
        const inside = (x0 <= x) & (x < x1) & (y0 <= y) & (y < y1);
        out[b >>> 5] |= ((x - x === 0) & (y - y === 0) & (inside ^ 1)) << (b & 31);
    }
}

function hitsSlab(c, xs, out, n, stride, offset) {
    const lo = c.lo, hi = c.hi;
    if (!c.invert) {
        for (let i = 0, b = offset; i < n; i++, b += stride) {
            const x = xs[i];
            out[b >>> 5] |= ((lo <= x) & (x < hi)) << (b & 31);
        }
        return;
    }
    for (let i = 0, b = offset; i < n; i++, b += stride) {
        const x = xs[i];
        out[b >>> 5] |= ((x - x === 0) & (((lo <= x) & (x < hi)) ^ 1)) << (b & 31);
    }
}

// Polygon scans go through a grid over the polygon's bounding box whose cells are proven to lie wholly inside or wholly
// outside it: no edge (horizontal ones included) comes within a margin of the cell, so every point of the cell has the
// even-odd parity of its centre, and the crossing formula's rounding (about 1e-16 of the coordinates) is far below the
// margin, so the rule above gives each such point that parity too. Only points in the other cells (near an edge), or
// outside the grid, take the exact test. No grid for degenerate boxes or when the x prefilter is off (very flat edges).
const GRID_CELLS = 128;
const GRID_INSIDE = 1, GRID_EDGE = 2;
const polygonGrids = new WeakMap();

function crossings(c, x, y) {
    const k = bucketIndex(y, c.yLow, c.scale, c.buckets);
    let inside = 0;
    for (let e = c.start[k], last = c.start[k + 1]; e < last; e++) {
        const yi = c.eyi[e];
        inside ^= ((yi > y) !== (c.eyj[e] > y)) & (x < c.exi[e] + (y - yi) * c.edx[e] / c.edy[e]);
    }
    return inside;
}

function polygonGrid(c) {
    if (polygonGrids.has(c)) return polygonGrids.get(c);
    const points = c.source.points;
    let gx0 = Infinity, gx1 = -Infinity;
    for (const [x] of points) { if (x < gx0) gx0 = x; if (x > gx1) gx1 = x; }
    const gy0 = c.yLow, gy1 = c.yHigh;
    let grid = null;
    if (Number.isFinite(c.xLow) && gx1 > gx0 && gy1 > gy0) {
        const nx = GRID_CELLS, ny = GRID_CELLS;
        const sx = nx / (gx1 - gx0), sy = ny / (gy1 - gy0);
        if (Number.isFinite(sx) && Number.isFinite(sy)) {
            const cells = new Uint8Array(nx * ny);
            const dx = (gx1 - gx0) / nx * 1e-3 + X_MARGIN_RELATIVE * (Math.max(Math.abs(gx0), Math.abs(gx1)) + (gx1 - gx0)) + X_MARGIN_ABSOLUTE;
            const dy = (gy1 - gy0) / ny * 1e-3 + X_MARGIN_RELATIVE * (Math.max(Math.abs(gy0), Math.abs(gy1)) + (gy1 - gy0)) + X_MARGIN_ABSOLUTE;
            const clampX = v => Math.min(nx - 1, Math.max(0, Math.floor((v - gx0) * sx)));
            const clampY = v => Math.min(ny - 1, Math.max(0, Math.floor((v - gy0) * sy)));
            for (let k = 0; k < points.length; k++) {
                const [ax, ay] = points[k], [bx, by] = points[k + 1 === points.length ? 0 : k + 1];
                const ylo = Math.min(ay, by) - dy, yhi = Math.max(ay, by) + dy;
                for (let r = clampY(ylo), r1 = clampY(yhi); r <= r1; r++) {
                    // The edge's x range over this row of cells (widened by the margins), clipped to the edge.
                    const b0 = Math.max(ylo, gy0 + r / sy - dy), b1 = Math.min(yhi, gy0 + (r + 1) / sy + dy);
                    let xa, xb;
                    if (ay === by) {
                        xa = Math.min(ax, bx);
                        xb = Math.max(ax, bx);
                    } else {
                        const t0 = Math.min(1, Math.max(0, (b0 - ay) / (by - ay)));
                        const t1 = Math.min(1, Math.max(0, (b1 - ay) / (by - ay)));
                        const p = ax + t0 * (bx - ax), q = ax + t1 * (bx - ax);
                        xa = Math.min(p, q);
                        xb = Math.max(p, q);
                    }
                    for (let col = clampX(xa - dx), c1 = clampX(xb + dx); col <= c1; col++) cells[r * nx + col] = GRID_EDGE;
                }
            }
            for (let r = 0; r < ny; r++) {
                const yc = gy0 + (r + 0.5) / sy;
                for (let col = 0; col < nx; col++) {
                    if (cells[r * nx + col] === GRID_EDGE) continue;
                    cells[r * nx + col] = crossings(c, gx0 + (col + 0.5) / sx, yc) ? GRID_INSIDE : 0;
                }
            }
            grid = { gx0, gy0, sx, sy, nx, ny, cells };
        }
    }
    polygonGrids.set(c, grid);
    return grid;
}

// Three passes: the finite points inside the bounding box are collected without branches; those take the answer of
// their grid cell when it is proven, the rest (near an edge, or no grid) the exact even-odd crossings of the rule above.
// A point in the box but just outside the grid (within the x margin, or rounded onto the far edge) is counted in the
// nearest border cell: no border cell is proven inside (the polygon's extreme vertices lie on the grid's sides, so an
// edge runs within the margin of any inside point there), and every point beyond the polygon's extent is outside.
function hitsPolygon(c, xs, ys, out, n, stride, offset, scratch) {
    const invert = c.invert ? 1 : 0, xLow = c.xLow, xHigh = c.xHigh, yLow = c.yLow, yHigh = c.yHigh;
    if (scratch.candidates === null || scratch.candidates.length < n) scratch.candidates = new Int32Array(n);
    if (scratch.exact === null || scratch.exact.length < n) scratch.exact = new Int32Array(n);
    const candidates = scratch.candidates, exact = scratch.exact;
    let m = 0;
    if (invert) {
        for (let i = 0, bit = offset; i < n; i++, bit += stride) {
            const x = xs[i], y = ys[i];
            const finite = (x - x === 0) & (y - y === 0);
            const box = (y >= yLow) & (y < yHigh) & (x >= xLow) & (x <= xHigh) & finite;
            candidates[m] = i;
            m += box;
            out[bit >>> 5] |= (finite & (box ^ 1)) << (bit & 31);
        }
    } else {
        for (let i = 0; i < n; i++) {
            const x = xs[i], y = ys[i];
            candidates[m] = i;
            m += (y >= yLow) & (y < yHigh) & (x >= xLow) & (x <= xHigh) & (x - x === 0) & (y - y === 0);
        }
    }
    const grid = polygonGrid(c);
    let e = 0;
    if (grid === null) {
        exact.set(candidates.subarray(0, m));
        e = m;
    } else {
        const { gx0, gy0, sx, sy, nx, ny, cells } = grid;
        const nx1 = nx - 1, ny1 = ny - 1;
        for (let t = 0; t < m; t++) {
            const i = candidates[t];
            // x − gx0 is at least −margin here and y − gy0 at least 0: truncation is the floor, or 0 just left of the grid.
            const ix = Math.min(nx1, ((xs[i] - gx0) * sx) | 0), iy = Math.min(ny1, ((ys[i] - gy0) * sy) | 0);
            const state = cells[iy * nx + ix];
            exact[e] = i;
            e += state >> 1;
            const bit = i * stride + offset;
            out[bit >>> 5] |= (((state & GRID_INSIDE) ^ invert) & ((state >> 1) ^ 1)) << (bit & 31);
        }
    }
    const buckets = c.buckets, scale = c.scale, start = c.start;
    const exi = c.exi, eyi = c.eyi, eyj = c.eyj, edx = c.edx, edy = c.edy;
    for (let t = 0; t < e; t++) {
        const i = exact[t], x = xs[i], y = ys[i];
        const k = bucketIndex(y, yLow, scale, buckets);
        let inside = 0;
        for (let q = start[k], last = start[k + 1]; q < last; q++) {
            const yi = eyi[q];
            inside ^= ((yi > y) !== (eyj[q] > y)) & (x < exi[q] + (y - yi) * edx[q] / edy[q]);
        }
        const bit = i * stride + offset;
        out[bit >>> 5] |= (inside ^ invert) << (bit & 31);
    }
}

function scanInto(c, xs, ys, out, n, stride, offset, scratch) {
    if (c.shape === SHAPE_RECT) hitsRect(c, xs, ys, out, n, stride, offset);
    else if (c.shape === SHAPE_SLAB) hitsSlab(c, xs, out, n, stride, offset);
    else hitsPolygon(c, xs, ys, out, n, stride, offset, scratch);
}

const negatedColumns = new WeakMap();

/** −u, cached per column (a signed sum axis reads −u_k under relabellings with χ_k(w) = −1). */
export function negatedColumn(column) {
    let negated = negatedColumns.get(column);
    if (!negated) {
        negated = new Float32Array(column.length);
        for (let i = 0; i < column.length; i++) negated[i] = -column[i];
        negatedColumns.set(column, negated);
    }
    return negated;
}

/**
 * The float32 column axis a reads under relabelling w: latents[table[g][w]·K + k] for a site
 * axis, siteSums[k] or its negation (χ_k(w) = −1) for a sum axis. columns: {latents:
 * Float32Array[D], siteSums: Float32Array[K] (u_k, signed by χ_k: siteSumColumns)}.
 */
export function axisColumnArray(columns, layout, a, w) {
    const { sites: G, generators: K, dimension: D } = layout;
    if (a < D) return columns.latents[layout.table[Math.floor(a / K) * G + w] * K + a % K];
    const k = a - D;
    const u = columns.siteSums?.[k];
    if (!u) fail(`sum axis ${a} needs columns.siteSums`);
    if (layout.characters[k * G + w] === 1) return u;
    return columns.negatedSums?.[k] ?? negatedColumn(u);
}

/**
 * Containment of one compiled gate over n particles × G relabellings: a Uint32Array of
 * bitsetWords(n, G) words with bit i·G + w set when the gate contains particle i's point under
 * relabelling w (eligibility not applied). An invariant gate is tested once per particle and its
 * bit replicated over the G relabellings.
 */
export function gateHits(gate, columns, layout, n, out = null) {
    const c = compileGate(gate, layout.axisCount, 'axes');
    const G = layout.sites;
    const bits = out ?? new Uint32Array(bitsetWords(n, G));
    if (bits.length < bitsetWords(n, G)) fail('the hit bitset is too short');
    bits.fill(0);
    const column = (a, w) => {
        const col = axisColumnArray(columns, layout, a, w);
        if (col.length < n) fail('a latent column is shorter than the particle count');
        return col;
    };
    const scratch = { candidates: null, exact: null };
    if (G > 1 && invariantIn(layout, c.source)) {
        const once = new Uint32Array(bitsetWords(n, 1));
        scanInto(c, column(c.axisX, 0), c.axisY >= 0 ? column(c.axisY, 0) : null, once, n, 1, 0, scratch);
        for (let t = 0; t < once.length; t++) {
            let m = once[t];
            while (m !== 0) {
                const low = m & -m;
                setRun(bits, ((t << 5) + 31 - Math.clz32(low)) * G, G);
                m ^= low;
            }
        }
        return bits;
    }
    for (let w = 0; w < G; w++)
        scanInto(c, column(c.axisX, w), c.axisY >= 0 ? column(c.axisY, w) : null, bits, n, G, w, scratch);
    return bits;
}

/**
 * Classes from per-gate hit bitsets (in gate order): out[i·G + w] = 1 + the first gate whose bit
 * i·G + w is set, for eligible particles; 0 otherwise. eligible is a per-particle mask
 * (Uint8Array(n)) or an eligiblePairs bitset. → Uint8Array(n·G)
 */
export function combineHits(hits, eligible, n, G, out = null) {
    const total = n * G, words = bitsetWords(n, G);
    const classes = out ?? new Uint8Array(total);
    if (classes.length < total) fail('the classes array is too short');
    classes.fill(0, 0, total);
    const allowed = eligible instanceof Uint32Array ? eligible : eligiblePairs(eligible, n, G);
    // Whole words of 32 classes are written 4 at a time: each nibble of a gate's (disjoint) bits becomes 4 bytes.
    const quads = LITTLE_ENDIAN && classes.byteOffset % 4 === 0 ? new Uint32Array(classes.buffer, classes.byteOffset, total >>> 2) : null;
    const wholeWords = quads === null ? 0 : total >>> 5;
    for (let t = 0; t < words; t++) {
        let rest = allowed[t];
        if (rest === 0) continue;
        const base = t << 5;
        for (let g = 0; g < hits.length && rest !== 0; g++) {
            let m = hits[g][t] & rest;
            if (m === 0) continue;
            rest &= ~m;
            const v = g + 1;
            if (t < wholeWords) {
                const bytes = v * 0x01010101;
                for (let q = t << 3, bits = m >>> 0; bits !== 0; bits >>>= 4, q++) quads[q] |= NIBBLE_BYTES[bits & 15] & bytes;
                continue;
            }
            while (m !== 0) {
                const low = m & -m;
                classes[base + 31 - Math.clz32(low)] = v;
                m ^= low;
            }
        }
    }
    return classes;
}

/**
 * Counts of both pose modes (contract §2.4) from particle-major classes. half: 0-based halves
 * (per-half counts include halves 0 and 1 only) or null. → { repose: Counts, original: Counts,
 * reposedRows } (reposedRows: repose-mode rows at a relabelling w > 0, the rows the export re-poses;
 * outside the Counts objects, which stay the contract's §2.4 shape)
 * Counts = {rows, eligible, union, unionParticles, complement, perGate, perGateParticles,
 * unionByHalf, unionParticlesByHalf, complementByHalf, perGateByHalf}. Up to 32 gates count
 * through per-particle gate masks; options.general takes the per-relabelling loop (the same counts).
 */
export function countRows(classes, eligible, half, n, G, invariant, { general = false } = {}) {
    const gateCount = invariant.length;
    const inv = invariantFlags(invariant, gateCount);
    if (gateCount <= 32 && !general) return countRowsByMask(classes, eligible, half, n, G, inv);
    const perGate = new Float64Array(gateCount + 1), perGateParticles = new Float64Array(gateCount + 1);
    const perGateByHalf = new Float64Array(2 * (gateCount + 1));
    const perGateOriginal = new Float64Array(gateCount + 1), perGateOriginalByHalf = new Float64Array(2 * (gateCount + 1));
    const stamp = new Int32Array(gateCount + 1).fill(-1);
    const unionByHalf = [0, 0], unionParticlesByHalf = [0, 0], complementByHalf = [0, 0];
    let eligibleCount = 0, union = 0, unionParticles = 0, complement = 0, atZero = 0;
    for (let i = 0, base = 0; i < n; i++, base += G) {
        if (!eligible[i]) continue;
        eligibleCount++;
        if (classes[base] !== 0) atZero++;
        const hv = half === null ? -1 : Number(half[i]);
        const h = hv === 0 || hv === 1 ? hv : -1;
        let min = 256, rows = 0;
        for (let w = 0; w < G; w++) {
            const c = classes[base + w];
            if (c === 0) continue;
            if (c < min) min = c;
            if (stamp[c] !== i) {
                stamp[c] = i;
                perGateParticles[c]++;
            } else if (inv[c - 1] === 1) {
                continue;
            }
            perGate[c]++;
            rows++;
            if (h >= 0) perGateByHalf[2 * c + h]++;
        }
        if (min === 256) {
            complement++;
            if (h >= 0) complementByHalf[h]++;
            continue;
        }
        union += rows;
        unionParticles++;
        perGateOriginal[min]++;
        if (h >= 0) {
            unionByHalf[h] += rows;
            unionParticlesByHalf[h]++;
            perGateOriginalByHalf[2 * min + h]++;
        }
    }
    const list = a => Array.from({ length: gateCount }, (_, g) => a[g + 1]);
    const pairs = a => Array.from({ length: gateCount }, (_, g) => [a[2 * g + 2], a[2 * g + 3]]);
    const repose = {
        rows: n, eligible: eligibleCount, union, unionParticles, complement,
        perGate: list(perGate), perGateParticles: list(perGateParticles),
        unionByHalf, unionParticlesByHalf, complementByHalf, perGateByHalf: pairs(perGateByHalf)
    };
    const original = {
        rows: n, eligible: eligibleCount, union: unionParticles, unionParticles, complement,
        perGate: list(perGateOriginal), perGateParticles: list(perGateOriginal),
        unionByHalf: [...unionParticlesByHalf], unionParticlesByHalf: [...unionParticlesByHalf],
        complementByHalf: [...complementByHalf], perGateByHalf: pairs(perGateOriginalByHalf)
    };
    return { repose, original, reposedRows: union - atZero };
}

// countRows for up to 32 gates: per particle, a histogram of its classes by half and the set of gates it holds (a bit
// mask). A site gate's rows are its relabellings, an invariant gate's its particles; the smallest gate is the
// original-pose row. The same counts as the general loop above, without its per-relabelling branches.
function countRowsByMask(classes, eligible, half, n, G, inv) {
    const gateCount = inv.length, slots = gateCount + 1;
    const bit = new Int32Array(slots);
    for (let c = 1; c < slots; c++) bit[c] = 1 << (c - 1);
    // Index 0, 1: halves 0 and 1; 2: any other half value (or no half column).
    const pairs = [new Float64Array(slots), new Float64Array(slots), new Float64Array(slots)];
    const holders = [new Float64Array(slots), new Float64Array(slots), new Float64Array(slots)];
    const smallest = [new Float64Array(slots), new Float64Array(slots), new Float64Array(slots)];
    const matched = [0, 0, 0], unmatched = [0, 0, 0];
    let eligibleCount = 0, atZero = 0;
    for (let i = 0, base = 0; i < n; i++, base += G) {
        if (!eligible[i]) continue;
        eligibleCount++;
        if (classes[base] !== 0) atZero++;
        const hv = half === null ? -1 : Number(half[i]);
        const h = hv === 0 ? 0 : hv === 1 ? 1 : 2;
        const hist = pairs[h];
        let mask = 0;
        for (let w = 0; w < G; w++) {
            const c = classes[base + w];
            hist[c]++;
            mask |= bit[c];
        }
        if (mask === 0) {
            unmatched[h]++;
            continue;
        }
        matched[h]++;
        smallest[h][32 - Math.clz32(mask & -mask)]++;
        const held = holders[h];
        for (let m = mask; m !== 0;) {
            const low = m & -m;
            held[32 - Math.clz32(low)]++;
            m ^= low;
        }
    }
    const byGate = tallies => tallies.map(t => t.subarray(1));
    const rows = [0, 1, 2].map(h => Float64Array.from({ length: gateCount }, (_, g) => (inv[g] === 1 ? holders[h][g + 1] : pairs[h][g + 1])));
    return countsFrom(n, eligibleCount, rows, byGate(holders), byGate(smallest), matched, unmatched, atZero);
}

/**
 * countRows(combineHits(hits, eligible, n, G), eligible, half, n, G, invariant) without the classes: each eligible
 * particle's G bits are read from every gate's bitset in turn, each gate owning the bits no earlier gate took (up to
 * 32 relabellings and 32 gates; otherwise through the classes). eligible: Uint8Array(n). The classes taken beyond
 * that go into options.classes (Uint8Array(n·G)) when given, combined with options.pairs (eligiblePairs) when given,
 * so a caller holding scratch buffers allocates neither. → { repose, original, reposedRows }
 */
export function countHits(hits, eligible, half, n, G, invariant, { classes = null, pairs = null } = {}) {
    const gateCount = hits.length;
    if (G > 32 || gateCount > 32)
        return countRows(combineHits(hits, pairs ?? eligible, n, G, classes), eligible, half, n, G, invariant);
    const inv = invariantFlags(invariant, gateCount);
    const full = G === 32 ? -1 : (1 << G) - 1;
    const rows = [new Float64Array(gateCount), new Float64Array(gateCount), new Float64Array(gateCount)];
    const holders = [new Float64Array(gateCount), new Float64Array(gateCount), new Float64Array(gateCount)];
    const smallest = [new Float64Array(gateCount), new Float64Array(gateCount), new Float64Array(gateCount)];
    const matched = [0, 0, 0], unmatched = [0, 0, 0];
    let eligibleCount = 0, atZero = 0;
    for (let i = 0, start = 0; i < n; i++, start += G) {
        if (!eligible[i]) continue;
        eligibleCount++;
        const hv = half === null ? -1 : Number(half[i]);
        const h = hv === 0 ? 0 : hv === 1 ? 1 : 2;
        const word = start >>> 5, shift = start & 31, spans = shift + G > 32;
        const tally = rows[h];
        let rest = full, mask = 0;
        // Without branches on the (unpredictable) ownership: a gate owning nothing adds 0.
        for (let g = 0; g < gateCount; g++) {
            const bits = hits[g];
            let field = bits[word] >>> shift;
            if (spans) field |= bits[word + 1] << (32 - shift);
            const owned = field & rest;
            rest ^= owned;
            const any = (owned !== 0) | 0, count = popcount(owned);
            mask |= any << g;
            tally[g] += count + (any - count) * inv[g];
        }
        if (mask === 0) {
            unmatched[h]++;
            continue;
        }
        matched[h]++;
        atZero += ~rest & 1; // some gate owns relabelling 0: the particle's row at its original pose
        smallest[h][31 - Math.clz32(mask & -mask)]++;
        for (let m = mask; m !== 0;) {
            const low = m & -m;
            holders[h][31 - Math.clz32(low)]++;
            m ^= low;
        }
    }
    return countsFrom(n, eligibleCount, rows, holders, smallest, matched, unmatched, atZero);
}

// Both modes' Counts from per-half (0, 1, other) tallies indexed by gate (0-based): rows, holders (particles holding the
// gate), smallest (particles whose smallest gate it is), matched / unmatched particles; atZero: particles with a row at
// relabelling 0 (every other repose-mode row is re-posed).
function countsFrom(n, eligibleCount, rows, holders, smallest, matched, unmatched, atZero) {
    const gateCount = rows[0].length;
    const perGate = [], perGateParticles = [], perGateByHalf = [], perGateOriginal = [], perGateOriginalByHalf = [];
    let union = 0;
    const unionByHalf = [0, 0];
    for (let g = 0; g < gateCount; g++) {
        const total = rows[0][g] + rows[1][g] + rows[2][g];
        perGate.push(total);
        union += total;
        perGateByHalf.push([rows[0][g], rows[1][g]]);
        unionByHalf[0] += rows[0][g];
        unionByHalf[1] += rows[1][g];
        perGateParticles.push(holders[0][g] + holders[1][g] + holders[2][g]);
        perGateOriginal.push(smallest[0][g] + smallest[1][g] + smallest[2][g]);
        perGateOriginalByHalf.push([smallest[0][g], smallest[1][g]]);
    }
    const unionParticles = matched[0] + matched[1] + matched[2];
    const complement = unmatched[0] + unmatched[1] + unmatched[2];
    const repose = {
        rows: n, eligible: eligibleCount, union, unionParticles, complement,
        perGate, perGateParticles, unionByHalf, unionParticlesByHalf: [matched[0], matched[1]],
        complementByHalf: [unmatched[0], unmatched[1]], perGateByHalf
    };
    const original = {
        rows: n, eligible: eligibleCount, union: unionParticles, unionParticles, complement,
        perGate: perGateOriginal, perGateParticles: [...perGateOriginal],
        unionByHalf: [matched[0], matched[1]], unionParticlesByHalf: [matched[0], matched[1]],
        complementByHalf: [unmatched[0], unmatched[1]], perGateByHalf: perGateOriginalByHalf
    };
    return { repose, original, reposedRows: union - atZero };
}

/**
 * Partial sums behind the gate means, for both pose modes at once, fed particle ranges in order
 * (the worker adds 65,536 particles at a time and can stop in between):
 *   const acc = createMeansAccumulator(layout, invariant);   // gateCount = invariant.length
 *   acc.add(latents, classes, start, end); …                  // every particle once, ascending
 *   acc.means('repose')                                       // (Float64Array(D) | null)[]
 * For gate c and relabelling w, P[c][w][j] adds (float64) z_i[j] of the gate's rows with that w
 * in row order; mean[c][j] = (Σ_w P[c][w][p_w[j]], w ascending) / rows of c ('original': w = 0
 * only). latents: Float32Array[D] (other arrays are rounded to float32 first).
 */
export function createMeansAccumulator(layout, invariant) {
    const { sites: G, dimension: D } = layout;
    const gateCount = invariant.length;
    const inv = invariantFlags(invariant, gateCount);
    const sums = { repose: new Float64Array(gateCount * G * D), original: new Float64Array(gateCount * D) };
    const rowCounts = { repose: new Float64Array(gateCount), original: new Float64Array(gateCount) };
    const stamp = new Int32Array(gateCount + 1).fill(-1);
    let particle = new Int32Array(0), slot = new Int32Array(0), particleO = new Int32Array(0), slotO = new Int32Array(0);
    let next = 0;
    const float32 = new WeakMap();
    const column = c => {
        if (c instanceof Float32Array) return c;
        let f = float32.get(c);
        if (!f) float32.set(c, f = Float32Array.from(c));
        return f;
    };

    function add(latents, classes, start, end) {
        if (start !== next) fail(`gate means need particles in order: expected ${next}, got ${start}`);
        if (latents.length !== D) fail(`gate means need ${D} latent columns`);
        const span = end - start;
        if (particle.length < span * G) {
            particle = new Int32Array(span * G);
            slot = new Int32Array(span * G);
        }
        if (particleO.length < span) {
            particleO = new Int32Array(span);
            slotO = new Int32Array(span);
        }
        let rows = 0, rowsO = 0;
        for (let i = start, base = start * G; i < end; i++, base += G) {
            let min = 256;
            for (let w = 0; w < G; w++) {
                const c = classes[base + w];
                if (c === 0) continue;
                if (c < min) min = c;
                if (stamp[c] !== i) stamp[c] = i;
                else if (inv[c - 1] === 1) continue;
                particle[rows] = i;
                slot[rows++] = ((c - 1) * G + w) * D;
                rowCounts.repose[c - 1]++;
            }
            if (min !== 256) {
                particleO[rowsO] = i;
                slotO[rowsO++] = (min - 1) * D;
                rowCounts.original[min - 1]++;
            }
        }
        const P = sums.repose, PO = sums.original;
        for (let j = 0; j < D; j++) {
            const col = column(latents[j]);
            for (let m = 0; m < rows; m++) P[slot[m] + j] += col[particle[m]];
            for (let m = 0; m < rowsO; m++) PO[slotO[m] + j] += col[particleO[m]];
        }
        next = end;
    }

    const tables = Array.from({ length: G }, (_, w) => relabelling(layout, w));
    function means(poses) {
        checkPoses(poses);
        const P = sums[poses], counts = rowCounts[poses];
        return Array.from({ length: gateCount }, (_, c) => {
            const m = counts[c];
            if (!(m > 0)) return null;
            const total = new Float64Array(D);
            if (poses === 'original') {
                for (let j = 0; j < D; j++) total[j] += P[c * D + j];
            } else {
                for (let w = 0; w < G; w++) {
                    const p = tables[w], at = (c * G + w) * D;
                    for (let j = 0; j < D; j++) total[j] += P[at + p[j]];
                }
            }
            for (let j = 0; j < D; j++) total[j] /= m;
            return total;
        });
    }

    return { add, means, get next() { return next; }, rowCounts };
}

/**
 * Gate means of one pose mode (contract §2.5) from particle-major classes over n particles:
 * (Float64Array(D) | null)[gateCount], null for a gate without rows. Bit-identical to C#.
 */
export function gateMeans(columns, classes, n, layout, invariant, gateCount, poses) {
    checkPoses(poses);
    const flags = Array.from({ length: gateCount }, (_, g) => !!invariant?.[g]);
    const acc = createMeansAccumulator(layout, flags);
    acc.add(columns.latents ?? columns, classes, 0, n);
    return acc.means(poses);
}

/**
 * The latent of a gate's References map (contract §2.5): the mean itself in repose mode, its
 * group average sym(mean) in original mode. null stays null. → Float64Array(D) | null
 */
export function referenceLatent(mean, layout, poses) {
    checkPoses(poses);
    if (mean == null) return null;
    return poses === 'original' ? groupAverage(mean, layout) : Float64Array.from(mean);
}

/**
 * The key a gate's hit bitset is cached under: its shape, axes, normalized geometry and invert
 * (not its id, name or colour).
 */
export function gateKey(gate) {
    const c = compileGate(gate);
    const geometry = c.shape === SHAPE_SLAB ? [c.lo, c.hi]
        : c.shape === SHAPE_RECT ? [c.x0, c.x1, c.y0, c.y1]
            : c.source.points;
    return JSON.stringify([c.source.shape, c.axisX, c.axisY, geometry, c.invert]);
}

/**
 * A least-recently-used cache of hit bitsets holding at most maxBytes (default 256 MiB); Map-like
 * get/set/has/delete/clear, plus bytes.
 */
export function createHitCache(maxBytes = 256 * 1024 * 1024) {
    const entries = new Map();
    let bytes = 0;
    return {
        get(key) {
            const value = entries.get(key);
            if (value === undefined) return undefined;
            entries.delete(key);
            entries.set(key, value);
            return value;
        },
        has: key => entries.has(key),
        set(key, value) {
            if (entries.has(key)) {
                bytes -= entries.get(key).byteLength;
                entries.delete(key);
            }
            entries.set(key, value);
            bytes += value.byteLength;
            while (bytes > maxBytes && entries.size > 1) {
                const [oldest, old] = entries.entries().next().value;
                entries.delete(oldest);
                bytes -= old.byteLength;
            }
            return this;
        },
        delete(key) {
            if (!entries.has(key)) return false;
            bytes -= entries.get(key).byteLength;
            return entries.delete(key);
        },
        clear() { entries.clear(); bytes = 0; },
        get size() { return entries.size; },
        get bytes() { return bytes; }
    };
}

function popcount(v) {
    v -= (v >>> 1) & 0x55555555;
    v = (v & 0x33333333) + ((v >>> 2) & 0x33333333);
    return Math.imul((v + (v >>> 4)) & 0x0f0f0f0f, 0x01010101) >>> 24;
}

/**
 * Sum-axis columns u_k (Float32Array[K]) of float32 latent columns by layout.siteSum's rule
 * (float64, g ascending, divided by √G, rounded to float32): what gates and the worker compare.
 * Equal to pca3d-layout.js siteSumColumns, computed column by column.
 */
export function siteSumArrays(latents, layout, n = latents[0]?.length ?? 0) {
    const { sites: G, generators: K, dimension: D, characters } = layout;
    if (latents.length !== D) fail(`expected ${D} latent columns, got ${latents.length}`);
    const root = Math.sqrt(G);
    const acc = new Float64Array(n);
    return Array.from({ length: K }, (_, k) => {
        acc.fill(0);
        for (let g = 0; g < G; g++) {
            const col = latents[g * K + k], chi = characters[k * G + g];
            if (chi === 1) for (let i = 0; i < n; i++) acc[i] += col[i];
            else for (let i = 0; i < n; i++) acc[i] += -col[i];
        }
        const out = new Float32Array(n);
        for (let i = 0; i < n; i++) out[i] = acc[i] / root;
        return out;
    });
}

// Eligibility (valid, copy 0, amplitude bounds, halves) of rows [0, n) into eligible, one filter per pass without
// branches. A NaN amplitude fails every amplitude bound that is set.
function fillEligibility(s, valid, copy, amplitude, half, n, eligible) {
    for (let i = 0; i < n; i++) eligible[i] = valid[i] ? 1 : 0;
    if (copy !== null) for (let i = 0; i < n; i++) eligible[i] &= copy[i] === 0;
    const aMin = s.amplitudeMin, aMax = s.amplitudeMax;
    if (amplitude !== null && aMin !== null && aMax !== null) {
        for (let i = 0; i < n; i++) {
            const a = amplitude[i];
            eligible[i] &= (a >= aMin) & (a < aMax);
        }
    } else if (amplitude !== null && aMin !== null) {
        for (let i = 0; i < n; i++) eligible[i] &= amplitude[i] >= aMin;
    } else if (amplitude !== null && aMax !== null) {
        for (let i = 0; i < n; i++) eligible[i] &= amplitude[i] < aMax;
    }
    const halves = s.halves;
    if (halves === null) return;
    if (halves.length === 1) {
        const h0 = halves[0];
        for (let i = 0; i < n; i++) eligible[i] &= half[i] === h0;
    } else if (halves.length === 2) {
        const h0 = halves[0], h1 = halves[1];
        for (let i = 0; i < n; i++) {
            const h = half[i];
            eligible[i] &= (h === h0) | (h === h1);
        }
    } else {
        for (let i = 0; i < n; i++) if (eligible[i] && !halfAllowed(halves, half[i])) eligible[i] = 0;
    }
}

/**
 * The eligibility of every row of columns ({valid, copy?, half?, amplitude?, rowCount?}) under a selection's filters
 * (or a filters object): exactly evaluateSelection's. → Uint8Array(rowCount) (out when given)
 */
export function eligibleRows(selectionOrFilters, columns, out = null) {
    const selection = selectionOrFilters && Array.isArray(selectionOrFilters.gates)
        ? selectionOrFilters : { gates: [], filters: { ...(selectionOrFilters ?? {}), validOnly: true } };
    const s = compileSelection({ ...selection, gates: [] });
    const valid = columns.valid;
    if (!valid || typeof valid.length !== 'number') fail('columns.valid is required');
    const n = columns.rowCount ?? valid.length;
    const copy = columns.copy == null ? null : numberColumn(columns.copy);
    const half = columns.half == null ? null : numberColumn(columns.half);
    if (s.halves !== null && half === null) fail('the halves filter needs the half column');
    const filterAmplitude = s.amplitudeMin !== null || s.amplitudeMax !== null;
    if (filterAmplitude && columns.amplitude == null) fail('the amplitude filters need the amplitude column');
    const amplitude = filterAmplitude ? float32Column(columns.amplitude, new Map()) : null;
    for (const [column, what] of [[copy, 'copy'], [half, 'half'], [amplitude, 'amplitude']])
        if (column !== null && column.length < n) fail(`the ${what} column is shorter than rowCount`);
    const eligible = out ?? new Uint8Array(n);
    fillEligibility(s, valid, copy, amplitude, half, n, eligible);
    return eligible;
}

/**
 * Evaluates a selection over columns:
 *   latents   array of per-latent columns (Float32Array preferred; others are rounded): D of them
 *   siteSums  optional Float32Array[K] of sum-axis values (siteSumArrays); computed when absent
 *   valid     truthy per valid row (npz 'valid' / STAR bmPca3dValid)
 *   copy      optional symmetry copy, 0-based (legacy copy-format results); absent means copy 0
 *   half      optional 0-based half; needed for the halves filter, and counted per half when present
 *   amplitude optional; needed for the amplitude filters
 *   rowCount  optional; defaults to valid.length
 * opts: layout (default: one site of latents.length columns, round-2 semantics), poses
 * ('repose' | 'original', which mode `counts` reports; default 'repose'), hits (a Map or
 * createHitCache() of gate bitsets for these columns, by gateKey), classes (Uint8Array(n·G) to
 * reuse), eligible (Uint8Array(n) to reuse), rawCounts (also count every gate's eligible points
 * ignoring overlaps: counts.rawPerGate), onGateScan(gateIndex) (called when a gate is scanned
 * rather than read from opts.hits).
 * Returns {classes (n·G, particle-major), eligible, invariant, countsByPoses: {repose,
 * original, reposedRows}, counts: countsByPoses[poses]}. With one site both modes give round 2's counts plus
 * unionParticles = union, perGateParticles = perGate, unionParticlesByHalf = unionByHalf.
 */
export function evaluateSelection(selection, columns, opts = {}) {
    if (!columns || !Array.isArray(columns.latents))
        fail('columns.latents must be an array of per-latent columns');
    const layout = opts.layout ?? oneSiteLayout(Math.max(1, columns.latents.length));
    const poses = checkPoses(opts.poses ?? 'repose');
    if (columns.latents.length !== layout.dimension)
        fail(`columns.latents has ${columns.latents.length} columns; the layout has ${layout.dimension}`);
    const s = compileSelection(selection, layout);
    const valid = columns.valid;
    if (!valid || typeof valid.length !== 'number')
        fail('columns.valid is required');
    const n = columns.rowCount ?? valid.length;
    if (!Number.isInteger(n) || n < 0 || valid.length < n)
        fail('rowCount must not exceed the valid column');
    const G = layout.sites;

    const copy = columns.copy == null ? null : numberColumn(columns.copy);
    const half = columns.half == null ? null : numberColumn(columns.half);
    if (copy !== null && copy.length < n) fail('the copy column is shorter than rowCount');
    if (half !== null && half.length < n) fail('the half column is shorter than rowCount');
    if (s.halves !== null && half === null) fail('the halves filter needs the half column');
    const filterAmplitude = s.amplitudeMin !== null || s.amplitudeMax !== null;
    if (filterAmplitude && columns.amplitude == null) fail('the amplitude filters need the amplitude column');

    const cache = new Map();
    const amplitude = filterAmplitude ? float32Column(columns.amplitude, cache) : null;
    if (amplitude !== null && amplitude.length < n) fail('the amplitude column is shorter than rowCount');

    const classes = opts.classes ?? new Uint8Array(n * G);
    const eligible = opts.eligible ?? new Uint8Array(n);
    if (!(classes instanceof Uint8Array) || classes.length < n * G || !(eligible instanceof Uint8Array) || eligible.length < n)
        fail('opts.classes and opts.eligible must be Uint8Arrays of at least rowCount × sites and rowCount');

    fillEligibility(s, valid, copy, amplitude, half, n, eligible);

    const gateCount = s.gates.length;
    let hitColumns = null;
    const hitColumnsOf = () => {
        if (hitColumns !== null) return hitColumns;
        const latents = columns.latents.map(c => float32Column(c, cache));
        for (const c of latents) if (c.length < n) fail('a latent column is shorter than rowCount');
        const siteSums = G === 1 ? [] : columns.siteSums ?? siteSumArrays(latents, layout, n);
        return (hitColumns = { latents, siteSums, negatedSums: columns.negatedSums });
    };
    const hits = s.gates.map((gate, g) => {
        const key = opts.hits ? gateKey(gate) : null;
        let bits = key !== null ? opts.hits.get(key) : undefined;
        if (!(bits instanceof Uint32Array) || bits.length !== bitsetWords(n, G)) {
            bits = gateHits(gate, hitColumnsOf(), layout, n);
            opts.onGateScan?.(g);
            if (key !== null) opts.hits.set(key, bits);
        }
        return bits;
    });
    const allowed = eligiblePairs(eligible, n, G);
    combineHits(hits, allowed, n, G, classes);
    const countsByPoses = countRows(classes, eligible, half, n, G, s.invariant);
    if (opts.rawCounts === true) {
        const raw = hits.map(bits => {
            let total = 0;
            for (let t = 0; t < bits.length; t++) total += popcount(bits[t] & allowed[t]);
            return total;
        });
        countsByPoses.repose.rawPerGate = raw;
        countsByPoses.original.rawPerGate = [...raw];
    }
    return {
        classes, eligible, invariant: [...s.invariant], countsByPoses, counts: countsByPoses[poses]
    };
}

/**
 * Splits a row-major [rowCount, componentCount] embedding into float32 columns. With keep (one
 * truthy or falsy entry per row, e.g. from firstCopyRows), the columns hold only the kept rows,
 * in order.
 */
export function latentColumns(embedding, rowCount, componentCount, keep = null) {
    if (embedding.length < rowCount * componentCount)
        fail('the embedding is shorter than rowCount * componentCount');
    if (keep !== null && !(keep.length >= rowCount))
        fail('keep needs an entry per row');
    let kept = rowCount;
    if (keep !== null) {
        kept = 0;
        for (let i = 0; i < rowCount; i++) if (keep[i]) kept++;
    }
    const columns = Array.from({ length: componentCount }, () => new Float32Array(kept));
    for (let i = 0, o = 0; i < rowCount; i++) {
        if (keep !== null && !keep[i]) continue;
        for (let k = 0, at = i * componentCount; k < componentCount; k++, at++) columns[k][o] = embedding[at];
        o++;
    }
    return columns;
}

/**
 * The rows that are particles: copy 0 of each (npz 'copy'; STAR bmPca3dSymmetryCopy - 1).
 * Symmetry copies are redundant and never selected, so the explorer can drop them while
 * reading (npz-reader's keep option) instead of holding every copy. Without a copy column,
 * every row is a particle. Returns a Uint8Array mask; numbers or BigInts.
 */
export function firstCopyRows(copy, rowCount = copy?.length ?? 0) {
    const keep = new Uint8Array(rowCount);
    if (copy == null) return keep.fill(1);
    if (copy.length < rowCount) fail('the copy column is shorter than rowCount');
    for (let i = 0; i < rowCount; i++) keep[i] = Number(copy[i]) === 0 ? 1 : 0;
    return keep;
}
