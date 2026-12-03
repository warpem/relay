/**
 * The pca3d explorer's latent plot: a 2D histogram of copy-0 posterior means with 1D marginals
 * above (X) and right of it (Y), population-density contours, gates, a pin, and the selection
 * modes (Rectangle, Lasso, Slab). In every mode the pointer hovers, a click pins, and the draft
 * slabs' edges can be dragged; the view is fixed to the data's extent.
 *
 * Hover reports the exact latent coordinate under the pointer (continuous, never a bin centre);
 * the histogram only counts rows. The plot draws what it is given and reports what the user
 * does; the explorer (pca3d-explorer.js) owns the data, the worker and the gates.
 *
 * Pure helpers (exported, node-tested) come first; createLatentPlot needs a DOM.
 */

// ── Layout ───────────────────────────────────────────────────────────────────

/**
 * Plot rectangle insets inside the plot canvas, CSS px: room for the tick labels and, beyond them, the axis titles
 * (the x title under the tick labels, the y title left of the widest tick label).
 */
export const PLOT_INSETS = Object.freeze({ left: 60, right: 6, top: 6, bottom: 40 });
/** Marginal canvases: X uses the plot's left/right insets, Y its top/bottom ones, so bins line up. */
export const MARGIN_X_INSETS = Object.freeze({ left: 60, right: 6, top: 4, bottom: 2 });
export const MARGIN_Y_INSETS = Object.freeze({ left: 2, right: 4, top: 6, bottom: 40 });

const CLICK_PX = 4, CLICK_MS = 500, LASSO_STEP_PX = 2, MIN_DRAG_PX = 4, MIN_LASSO_AREA = 16;
const HANDLE_PX = 5;

export function insetRect(width, height, insets) {
    return {
        left: insets.left, top: insets.top,
        width: Math.max(0, width - insets.left - insets.right),
        height: Math.max(0, height - insets.top - insets.bottom)
    };
}

/** Latent (x, y) → pixel in a rect {left, top, width, height}; y grows upward. */
export function latentToPixel(extent, rect, x, y) {
    const px = rect.left + (x - extent.x0) / (extent.x1 - extent.x0) * rect.width;
    const py = y == null || extent.y0 == null ? NaN
        : rect.top + rect.height - (y - extent.y0) / (extent.y1 - extent.y0) * rect.height;
    return { x: px, y: py };
}

/** Pixel → latent; the exact inverse of latentToPixel. */
export function pixelToLatent(extent, rect, px, py) {
    const x = extent.x0 + (px - rect.left) / rect.width * (extent.x1 - extent.x0);
    const y = extent.y0 == null ? NaN : extent.y0 + (rect.top + rect.height - py) / rect.height * (extent.y1 - extent.y0);
    return { x, y };
}

// ── Numbers ──────────────────────────────────────────────────────────────────

/** What gate geometry and amplitude filters store: 7 significant digits, −0 → 0. */
export function roundCoordinate(v) {
    const r = Number(Number(v).toPrecision(7));
    return r === 0 ? 0 : r;
}

/**
 * "Nice" ticks in [lo, hi]: the smallest step of 1, 2 or 5 × 10ⁿ giving at most maxCount ticks.
 * @returns {{step: number, values: number[]}}
 */
export function niceTicks(lo, hi, maxCount = 8) {
    if (!(hi > lo) || !Number.isFinite(lo) || !Number.isFinite(hi)) return { step: NaN, values: [] };
    maxCount = Math.max(2, Math.floor(maxCount));
    const span = hi - lo;
    let exponent = Math.floor(Math.log10(span / maxCount)) - 1;
    for (let guard = 0; guard < 40; guard++, exponent++) {
        for (const m of [1, 2, 5]) {
            const step = m * 10 ** exponent;
            const first = Math.ceil(lo / step - 1e-9), last = Math.floor(hi / step + 1e-9);
            if (last - first + 1 <= maxCount) {
                const values = [];
                for (let k = first; k <= last; k++) {
                    const v = Number((k * step).toPrecision(12));
                    values.push(v === 0 ? 0 : v);
                }
                return { step, values };
            }
        }
    }
    return { step: span, values: [lo, hi] };
}

/** A tick label: as many decimals as the step needs, Unicode minus, no "−0". */
export function formatTick(v, step) {
    const decimals = Number.isFinite(step) && step > 0 ? Math.max(0, Math.min(12, -Math.floor(Math.log10(step) + 1e-9))) : 3;
    let text = Number(v).toFixed(decimals);
    if (Number(text) === 0) text = (0).toFixed(decimals);
    return text.replace('-', '−');
}

/** Histogram scaling to t ∈ [0, 1]: log1p(c)/log1p(max), sqrt(c)/sqrt(max) or c/max. */
export function scaleCount(c, max, mode = 'log') {
    if (!(c > 0) || !(max > 0)) return 0;
    const t = mode === 'linear' ? c / max : mode === 'sqrt' ? Math.sqrt(c) / Math.sqrt(max) : Math.log1p(c) / Math.log1p(max);
    return t > 1 ? 1 : t;
}

// ── Geometry ─────────────────────────────────────────────────────────────────

function pointSegmentDistance(p, a, b) {
    const dx = b[0] - a[0], dy = b[1] - a[1];
    const len2 = dx * dx + dy * dy;
    if (len2 === 0) return Math.hypot(p[0] - a[0], p[1] - a[1]);
    let t = ((p[0] - a[0]) * dx + (p[1] - a[1]) * dy) / len2;
    t = t < 0 ? 0 : t > 1 ? 1 : t;
    return Math.hypot(p[0] - a[0] - t * dx, p[1] - a[1] - t * dy);
}

/** Ramer–Douglas–Peucker on an open polyline of [x, y]; both endpoints are kept. */
export function rdpSimplify(points, epsilon) {
    const n = points.length;
    if (n <= 2) return points.map(p => [p[0], p[1]]);
    const keep = new Uint8Array(n);
    keep[0] = keep[n - 1] = 1;
    const stack = [[0, n - 1]];
    while (stack.length) {
        const [a, b] = stack.pop();
        let worst = -1, at = -1;
        for (let i = a + 1; i < b; i++) {
            const d = pointSegmentDistance(points[i], points[a], points[b]);
            if (d > worst) { worst = d; at = i; }
        }
        if (at >= 0 && worst > epsilon) {
            keep[at] = 1;
            stack.push([a, at], [at, b]);
        }
    }
    const out = [];
    for (let i = 0; i < n; i++) if (keep[i]) out.push([points[i][0], points[i][1]]);
    return out;
}

function farthestPair(points) {
    const n = points.length;
    let best = -1, a = 0, b = 1;
    if (n <= 2048) {
        for (let i = 0; i < n; i++)
            for (let j = i + 1; j < n; j++) {
                const d = (points[i][0] - points[j][0]) ** 2 + (points[i][1] - points[j][1]) ** 2;
                if (d > best) { best = d; a = i; b = j; }
            }
        return [a, b];
    }
    // Two sweeps: the farthest from vertex 0, then the farthest from that one.
    const farthestFrom = i => {
        let far = i, d = -1;
        for (let j = 0; j < n; j++) {
            const e = (points[i][0] - points[j][0]) ** 2 + (points[i][1] - points[j][1]) ** 2;
            if (e > d) { d = e; far = j; }
        }
        return far;
    };
    a = farthestFrom(0);
    b = farthestFrom(a);
    return a < b ? [a, b] : [b, a];
}

/**
 * Simplifies a closed ring (no repeated closing vertex needed) to at most maxVertices
 * vertices: split at the two farthest vertices, RDP on both halves, rejoin; ε starts at
 * startEpsilon and grows ×1.5 until the ring fits. Returns the ring without a closing duplicate.
 */
export function simplifyPolygon(points, maxVertices = 128, startEpsilon = 0.75) {
    let ring = points.map(p => [p[0], p[1]]);
    while (ring.length > 1 && ring[0][0] === ring.at(-1)[0] && ring[0][1] === ring.at(-1)[1]) ring.pop();
    // Drop consecutive duplicates.
    ring = ring.filter((p, i) => i === 0 || p[0] !== ring[i - 1][0] || p[1] !== ring[i - 1][1]);
    if (ring.length <= 3) return ring;
    maxVertices = Math.max(3, Math.floor(maxVertices));
    const [a, b] = farthestPair(ring);
    const first = ring.slice(a, b + 1);
    const second = [...ring.slice(b), ...ring.slice(0, a + 1)];
    let epsilon = startEpsilon > 0 ? startEpsilon : 0.75;
    for (let guard = 0; guard < 200; guard++) {
        const one = rdpSimplify(first, epsilon), two = rdpSimplify(second, epsilon);
        const joined = [...one.slice(0, -1), ...two.slice(0, -1)];
        if (joined.length >= 3 && joined.length <= maxVertices) return joined;
        if (joined.length < 3) break;
        epsilon *= 1.5;
    }
    // Both halves collapsed to the chord: keep the vertex farthest from it, unless the ring is flat.
    let c = -1, far = 0;
    for (let i = 0; i < ring.length; i++) {
        const d = pointSegmentDistance(ring[i], ring[a], ring[b]);
        if (d > far) { far = d; c = i; }
    }
    if (c < 0) return [ring[a], ring[b]];
    return [a, b, c].sort((u, v) => u - v).map(i => ring[i]);
}

/** Signed shoelace area of a ring of [x, y]. */
export function polygonArea(points) {
    let area = 0;
    for (let i = 0, n = points.length; i < n; i++) {
        const p = points[i], q = points[(i + 1) % n];
        area += p[0] * q[1] - q[0] * p[1];
    }
    return area / 2;
}

/** Joins marching-squares segments [x0, y0, x1, y1, …] into polylines (Float64Array of x, y, …). */
export function chainSegments(segments) {
    const count = Math.floor(segments.length / 4);
    const key = (x, y) => `${x},${y}`;
    const ends = new Map();
    const add = (k, s) => { const list = ends.get(k); if (list) list.push(s); else ends.set(k, [s]); };
    for (let s = 0; s < count; s++) {
        add(key(segments[4 * s], segments[4 * s + 1]), s);
        add(key(segments[4 * s + 2], segments[4 * s + 3]), s);
    }
    const used = new Uint8Array(count);
    const take = (k, from) => {
        const list = ends.get(k);
        if (!list) return -1;
        for (const s of list) if (!used[s] && s !== from) return s;
        return -1;
    };
    const lines = [];
    for (let s0 = 0; s0 < count; s0++) {
        if (used[s0]) continue;
        used[s0] = 1;
        const xs = [segments[4 * s0], segments[4 * s0 + 2]], ys = [segments[4 * s0 + 1], segments[4 * s0 + 3]];
        // Forward from the end, then backward from the start.
        for (const forward of [true, false]) {
            for (;;) {
                const x = forward ? xs.at(-1) : xs[0], y = forward ? ys.at(-1) : ys[0];
                const s = take(key(x, y), -1);
                if (s < 0) break;
                used[s] = 1;
                const startMatches = segments[4 * s] === x && segments[4 * s + 1] === y;
                const nx = startMatches ? segments[4 * s + 2] : segments[4 * s];
                const ny = startMatches ? segments[4 * s + 3] : segments[4 * s + 1];
                if (forward) { xs.push(nx); ys.push(ny); } else { xs.unshift(nx); ys.unshift(ny); }
            }
        }
        const line = new Float64Array(xs.length * 2);
        for (let i = 0; i < xs.length; i++) { line[2 * i] = xs[i]; line[2 * i + 1] = ys[i]; }
        lines.push(line);
    }
    return lines;
}

// ── Gates ────────────────────────────────────────────────────────────────────

/** A rect gate from two pixel corners, or null when either side is under 4 px. */
export function rectGateFromPixels(extent, rect, a, b, axisX, axisY) {
    if (Math.abs(b.x - a.x) < MIN_DRAG_PX || Math.abs(b.y - a.y) < MIN_DRAG_PX) return null;
    const p = pixelToLatent(extent, rect, a.x, a.y), q = pixelToLatent(extent, rect, b.x, b.y);
    const x0 = roundCoordinate(Math.min(p.x, q.x)), x1 = roundCoordinate(Math.max(p.x, q.x));
    const y0 = roundCoordinate(Math.min(p.y, q.y)), y1 = roundCoordinate(Math.max(p.y, q.y));
    return { shape: 'rect', axisX, axisY, rect: { x0, x1, y0, y1 } };
}

/**
 * A polygon gate from a pixel path ([{x, y}] or [[x, y]]): simplified in pixels to at most
 * maxVertices, converted to latent units, rounded, consecutive duplicates dropped. Null when
 * fewer than 3 vertices remain or the simplified ring covers under 16 px².
 */
export function polygonGateFromPixels(extent, rect, path, axisX, axisY, maxVertices = 128) {
    const pixels = path.map(p => Array.isArray(p) ? [p[0], p[1]] : [p.x, p.y]);
    const ring = simplifyPolygon(pixels, maxVertices);
    if (ring.length < 3 || Math.abs(polygonArea(ring)) < MIN_LASSO_AREA) return null;
    const points = [];
    for (const [px, py] of ring) {
        const l = pixelToLatent(extent, rect, px, py);
        const p = [roundCoordinate(l.x), roundCoordinate(l.y)];
        const last = points.at(-1);
        if (!last || last[0] !== p[0] || last[1] !== p[1]) points.push(p);
    }
    while (points.length > 1 && points[0][0] === points.at(-1)[0] && points[0][1] === points.at(-1)[1]) points.pop();
    if (points.length < 3) return null;
    return { shape: 'polygon', axisX, axisY, points };
}

/**
 * A slab gate from a drag between pixel positions a and b along role 'x' (vertical lines) or
 * 'y' (horizontal lines), or null when the drag is under 4 px along that role.
 */
export function slabGateFromPixels(extent, rect, a, b, role, axis) {
    const pa = role === 'y' ? a.y : a.x, pb = role === 'y' ? b.y : b.x;
    if (Math.abs(pb - pa) < MIN_DRAG_PX) return null;
    const la = pixelToLatent(extent, rect, a.x, a.y), lb = pixelToLatent(extent, rect, b.x, b.y);
    const va = role === 'y' ? la.y : la.x, vb = role === 'y' ? lb.y : lb.x;
    return { shape: 'slab', axisX: axis, slab: { lo: roundCoordinate(Math.min(va, vb)), hi: roundCoordinate(Math.max(va, vb)) } };
}

/**
 * The pin's other markers worth drawing (its other site relabellings, drawn hollow): the finite [x, y] of `mates`
 * that do not coincide with the pin or an earlier mate (to 1e-9 of the larger coordinate), at most 64.
 */
export function pinMates(pin, mates) {
    if (!pin || !Array.isArray(mates)) return [];
    const out = [];
    const same = (a, b) => Math.abs(a[0] - b[0]) <= 1e-9 * Math.max(1, Math.abs(a[0]), Math.abs(b[0])) &&
        Math.abs(a[1] - b[1]) <= 1e-9 * Math.max(1, Math.abs(a[1]), Math.abs(b[1]));
    for (const mate of mates) {
        if (!mate || !Number.isFinite(mate[0]) || !Number.isFinite(mate[1])) continue;
        const p = [mate[0], mate[1]];
        if (Number.isFinite(pin[0]) && Number.isFinite(pin[1]) && same(p, pin)) continue;
        if (out.some(q => same(q, p))) continue;
        out.push(p);
        if (out.length >= 64) break;
    }
    return out;
}

/**
 * How a gate shows on the displayed axes: { gate, transposed } for a rect/polygon whose axes
 * are the displayed pair (in either order), { gate, role: 'x'|'y' } for a slab on a displayed
 * axis, or null.
 */
export function gatePlacement(gate, axisX, axisY) {
    if (gate.shape === 'slab') {
        if (gate.axisX === axisX) return { gate, role: 'x' };
        if (axisY != null && gate.axisX === axisY) return { gate, role: 'y' };
        return null;
    }
    if (axisY == null) return null;
    if (gate.axisX === axisX && gate.axisY === axisY) return { gate, transposed: false };
    if (gate.axisX === axisY && gate.axisY === axisX) return { gate, transposed: true };
    return null;
}

/**
 * The draft slab handle under a pixel: { gateId, edge: 'lo'|'hi', role } or null. source is
 * 'plot', 'marginX' or 'marginY'; rect is that canvas' data rect; extent the current view.
 * Export outlines have no handles. The nearest line within tolerance wins.
 */
export function hitSlabHandle(gates, { axisX, axisY, extent, rect, source }, px, py, tolerance = HANDLE_PX) {
    let best = null, bestDistance = tolerance;
    for (const gate of gates) {
        if (gate.kind === 'export') continue;
        const placement = gatePlacement(gate, axisX, axisY);
        if (!placement || placement.role == null) continue;
        const role = placement.role;
        if ((source === 'marginX' && role !== 'x') || (source === 'marginY' && role !== 'y')) continue;
        for (const edge of ['lo', 'hi']) {
            const v = gate.slab[edge];
            const p = role === 'x' ? latentToPixel(extent, rect, v, null).x : latentToPixel(extent, rect, 0, v).y;
            const d = Math.abs((role === 'x' ? px : py) - p);
            const across = role === 'x' ? py : px;
            const lo = role === 'x' ? rect.top : rect.left, hi = lo + (role === 'x' ? rect.height : rect.width);
            if (d <= bestDistance && across >= lo - tolerance && across <= hi + tolerance) {
                bestDistance = d;
                best = { gateId: gate.id, edge, role };
            }
        }
    }
    return best;
}

/** binsX = binsY = clamp(round(plotCssPx / 2), 64, 512). */
export function preferredBinsFor(plotCssPx) {
    const b = Math.min(512, Math.max(64, Math.round((plotCssPx || 0) / 2)));
    return { binsX: b, binsY: b };
}

/** The bin of a latent value in [lo, hi) with `bins` bins (as the worker bins), or −1. */
export function binOf(v, lo, hi, bins) {
    if (!(v >= lo && v < hi)) return -1;
    const b = Math.floor((v - lo) * bins / (hi - lo));
    return b < bins ? b : bins - 1;
}

// ── Colour ───────────────────────────────────────────────────────────────────

const LIGHT_STOPS = ['#cde2fb', '#86b6ef', '#3987e5', '#1c5cab', '#0d366b'];
const DARK_STOPS = ['#104281', '#1c5cab', '#3987e5', '#86b6ef', '#cde2fb'];

/** Gate colour slots in assignment order; the stored colour is `light`. */
export const GATE_PALETTE = Object.freeze([
    { name: 'Orange', light: '#eb6834', dark: '#d95926' },
    { name: 'Aqua', light: '#1baf7a', dark: '#199e70' },
    { name: 'Yellow', light: '#eda100', dark: '#c98500' },
    { name: 'Magenta', light: '#e87ba4', dark: '#d55181' },
    { name: 'Green', light: '#008300', dark: '#0ca30c' },
    { name: 'Violet', light: '#6250d6', dark: '#9085e9' },
    { name: 'Red', light: '#e34948', dark: '#e66767' }
].map(Object.freeze));

/** The colour to draw a stored gate colour with: a palette slot's dark value on dark surfaces. */
export function gateDisplayColor(hex, isDark) {
    const h = String(hex ?? '').toLowerCase();
    const slot = GATE_PALETTE.find(s => s.light === h || s.dark === h);
    if (!slot) return hex;
    return isDark ? slot.dark : slot.light;
}

export function parseColor(css) {
    const s = String(css ?? '').trim().toLowerCase();
    let m = /^#([0-9a-f]{3,8})$/.exec(s);
    if (m) {
        let h = m[1];
        if (h.length === 3 || h.length === 4) h = [...h].map(c => c + c).join('');
        if (h.length !== 6 && h.length !== 8) return null;
        return [parseInt(h.slice(0, 2), 16), parseInt(h.slice(2, 4), 16), parseInt(h.slice(4, 6), 16)];
    }
    m = /^rgba?\(\s*([\d.]+)[\s,]+([\d.]+)[\s,]+([\d.]+)/.exec(s);
    if (m) return [Number(m[1]), Number(m[2]), Number(m[3])];
    return null;
}

const toLinear = c => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);
const fromLinear = c => (c <= 0.0031308 ? 12.92 * c : 1.055 * c ** (1 / 2.4) - 0.055);

/** WCAG relative luminance of a CSS colour below 0.5 (an unreadable colour counts as light). */
export function isDarkSurface(cssColor) {
    const rgb = parseColor(cssColor);
    if (!rgb) return false;
    const [r, g, b] = rgb.map(c => toLinear(c / 255));
    return 0.2126 * r + 0.7152 * g + 0.0722 * b < 0.5;
}

/** sRGB [0, 255] → OKLab [L, a, b]. */
export function rgbToOklab([r8, g8, b8]) {
    const r = toLinear(r8 / 255), g = toLinear(g8 / 255), b = toLinear(b8 / 255);
    const l = Math.cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
    const m = Math.cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
    const s = Math.cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
    return [
        0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
        1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
        0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s
    ];
}

/** OKLab → sRGB [0, 255] (unclamped floats). */
export function oklabToRgb([L, A, B]) {
    const l = (L + 0.3963377774 * A + 0.2158037573 * B) ** 3;
    const m = (L - 0.1055613458 * A - 0.0638541728 * B) ** 3;
    const s = (L - 0.0894841775 * A - 1.2914855480 * B) ** 3;
    return [
        4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s,
        -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s,
        -0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s
    ].map(c => 255 * fromLinear(Math.min(1, Math.max(0, c))));
}

const rampCache = new Map();

/**
 * The single-hue blue histogram ramp, 256 RGBA entries (t = i/255) interpolated in OKLab
 * through five equally spaced stops; reversed (from #104281) on dark surfaces. Opaque.
 */
export function sequentialRamp(isDark) {
    const key = isDark ? 'dark' : 'light';
    if (rampCache.has(key)) return rampCache.get(key).slice();
    const stops = (isDark ? DARK_STOPS : LIGHT_STOPS).map(h => rgbToOklab(parseColor(h)));
    const lut = new Uint8ClampedArray(1024);
    // Lightness falls along the light ramp and rises along the dark one. Rounding to 8 bits can
    // tie or reverse neighbours, so each entry is the nearest 8-bit colour (within ±2 per
    // channel of the rounded one) that keeps the lightness strictly monotone.
    const direction = isDark ? 1 : -1;
    let previous = NaN;
    for (let i = 0; i < 256; i++) {
        const t = i / 255 * (stops.length - 1);
        const s = Math.min(stops.length - 2, Math.floor(t)), u = t - s;
        const lab = [0, 1, 2].map(c => stops[s][c] + (stops[s + 1][c] - stops[s][c]) * u);
        const target = oklabToRgb(lab);
        const rounded = target.map(Math.round);
        let best = rounded, bestError = Infinity;
        for (let dr = -2; dr <= 2; dr++)
            for (let dg = -2; dg <= 2; dg++)
                for (let db = -2; db <= 2; db++) {
                    const c = [rounded[0] + dr, rounded[1] + dg, rounded[2] + db];
                    if (c.some(v => v < 0 || v > 255)) continue;
                    const L = rgbToOklab(c)[0];
                    if (i > 0 && !((L - previous) * direction > 0)) continue;
                    const error = (c[0] - target[0]) ** 2 + (c[1] - target[1]) ** 2 + (c[2] - target[2]) ** 2;
                    if (error < bestError) { bestError = error; best = c; }
                }
        previous = rgbToOklab(best)[0];
        lut[4 * i] = best[0];
        lut[4 * i + 1] = best[1];
        lut[4 * i + 2] = best[2];
        lut[4 * i + 3] = 255;
    }
    rampCache.set(key, lut);
    return lut.slice();
}

// ── The plot ─────────────────────────────────────────────────────────────────

const FALLBACK = {
    '--colorNeutralForeground1': '#242424', '--colorNeutralForeground3': '#616161',
    '--colorNeutralStroke1': '#d1d1d1', '--colorNeutralBackground1': '#ffffff', '--colorBrandForeground1': '#0f6cbd',
    '--fontFamilyBase': "'Segoe UI', -apple-system, BlinkMacSystemFont, Roboto, 'Helvetica Neue', sans-serif",
    '--fontSizeBase200': '12px', '--fontSizeBase100': '10px'
};

const CONTOUR_DASH = new Map([[0.5, []], [0.9, [6, 4]], [0.99, [2, 3]]]);

function contourDash(mass) {
    for (const [m, dash] of CONTOUR_DASH) if (Math.abs(m - mass) < 1e-9) return dash;
    return [];
}

function cssColorWithAlpha(color, alpha) {
    const rgb = parseColor(color);
    return rgb ? `rgba(${rgb[0]}, ${rgb[1]}, ${rgb[2]}, ${alpha})` : color;
}

function now() {
    return globalThis.performance?.now?.() ?? Date.now();
}

/**
 * Creates the plot on three canvases (marginX above the plot, marginY right of it; either
 * may be null). Callbacks (all optional):
 *   onHover({ source: 'plot'|'marginX'|'marginY', latent: [x, y|null] (marginY: [null, y]), bin: {ix, iy, count} | null })
 *   onLeave()                       the pointer left every data rect
 *   onClick({ source, latent })     a press of < 4 px movement and < 500 ms, in any mode
 *   onViewChange({ extent })        a resize that changes preferredBins()
 *   onGateDrawn({ shape, axisX, axisY?, rect | points | slab })   rounded with roundCoordinate
 *   onSlabPreview({ gateId, slab }) during a slab handle drag (the original slab again on Escape)
 *   onSlabEdit({ gateId, slab })    at handle release
 * Option maxPolygonVertices (default 128) bounds lasso simplification.
 */
export function createLatentPlot({ plot, marginX = null, marginY = null }, options = {}) {
    const callbacks = options;
    const maxPolygonVertices = options.maxPolygonVertices ?? 128;
    const canvases = { plot, marginX, marginY };
    const st = {
        axisX: 0, axisY: 1, labelX: 'PC1', labelY: 'PC2',
        extent: { x0: -1, x1: 1, y0: -1, y1: 1 },
        histogram: null, image: null, imageKey: '', scale: 'log',
        contours: null, curves: null, gates: [], pin: null, pinMates: [], marker: null, tool: 'rect', drawColor: GATE_PALETTE[0].light,
        drag: null, hovering: false,
        sizes: { plot: { w: 0, h: 0 }, marginX: { w: 0, h: 0 }, marginY: { w: 0, h: 0 } },
        lastBins: null, frame: 0, viewChangePending: false, disposed: false, dpr: 1
    };
    const is1D = () => st.axisY == null;

    // ── Tokens and sizes ──
    function token(name) {
        let v = '';
        try { v = globalThis.getComputedStyle?.(plot)?.getPropertyValue(name)?.trim() ?? ''; } catch { v = ''; }
        return v || FALLBACK[name];
    }
    function theme() {
        const background = token('--colorNeutralBackground1');
        const fontFamily = token('--fontFamilyBase');
        return {
            isDark: isDarkSurface(background), background,
            fg1: token('--colorNeutralForeground1'), fg3: token('--colorNeutralForeground3'),
            stroke: token('--colorNeutralStroke1'), brand: token('--colorBrandForeground1'),
            font: `${token('--fontSizeBase200')} ${fontFamily}`, smallFont: `600 ${token('--fontSizeBase100')} ${fontFamily}`
        };
    }
    function measure(name) {
        const canvas = canvases[name];
        if (!canvas) return { w: 0, h: 0 };
        return { w: canvas.clientWidth || 0, h: canvas.clientHeight || 0 };
    }
    function dataRect(name) {
        const { w, h } = st.sizes[name];
        return insetRect(w, h, name === 'plot' ? PLOT_INSETS : name === 'marginX' ? MARGIN_X_INSETS : MARGIN_Y_INSETS);
    }
    function prepare(name) {
        const canvas = canvases[name];
        if (!canvas) return null;
        const size = st.sizes[name] = measure(name);
        if (size.w === 0 || size.h === 0) return null;
        const dpr = Math.min(2, globalThis.devicePixelRatio || 1);
        const pw = Math.round(size.w * dpr), ph = Math.round(size.h * dpr);
        if (canvas.width !== pw) canvas.width = pw;
        if (canvas.height !== ph) canvas.height = ph;
        const ctx = canvas.getContext('2d');
        ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
        ctx.clearRect(0, 0, size.w, size.h);
        st.dpr = dpr;
        return ctx;
    }

    // ── Scheduling ──
    const raf = globalThis.requestAnimationFrame?.bind(globalThis) ?? (f => setTimeout(() => f(now()), 16));
    const caf = globalThis.cancelAnimationFrame?.bind(globalThis) ?? clearTimeout;
    function schedule() {
        if (st.frame || st.disposed) return;
        st.frame = raf(() => {
            st.frame = 0;
            if (st.disposed) return;
            if (st.viewChangePending) {
                st.viewChangePending = false;
                callbacks.onViewChange?.({ extent: { ...st.extent } });
            }
            draw();
        });
    }
    function viewChanged() {
        st.viewChangePending = true;
        schedule();
    }

    // ── Histogram image ──
    function buildImage(th) {
        const h = st.histogram;
        if (!h || !h.counts) { st.image = null; return; }
        const key = `${st.scale}|${th.isDark}|${h.__serial}`;
        if (key === st.imageKey && st.image) return;
        const { binsX, binsY, counts, max } = h;
        const lut = sequentialRamp(th.isDark);
        const canvas = typeof OffscreenCanvas !== 'undefined' ? new OffscreenCanvas(binsX, binsY)
            : Object.assign(globalThis.document.createElement('canvas'), { width: binsX, height: binsY });
        const ctx = canvas.getContext('2d');
        const image = ctx.createImageData(binsX, binsY);
        const px = image.data;
        for (let row = 0; row < binsY; row++) {
            const iy = binsY - 1 - row;
            for (let ix = 0; ix < binsX; ix++) {
                const c = counts[iy * binsX + ix];
                if (!(c > 0)) continue;
                const e = Math.min(255, Math.round(scaleCount(c, max, st.scale) * 255)) * 4;
                const o = (row * binsX + ix) * 4;
                px[o] = lut[e]; px[o + 1] = lut[e + 1]; px[o + 2] = lut[e + 2]; px[o + 3] = 255;
            }
        }
        ctx.putImageData(image, 0, 0);
        st.image = canvas;
        st.imageKey = key;
    }
    let histogramSerial = 0;

    function rampColor(th, t) {
        const lut = sequentialRamp(th.isDark), e = Math.round(t * 255) * 4;
        return `rgb(${lut[e]}, ${lut[e + 1]}, ${lut[e + 2]})`;
    }

    // ── Drawing ──
    function draw() {
        const th = theme();
        drawPlot(th);
        drawMarginX(th);
        drawMarginY(th);
    }

    function clipTo(ctx, r) {
        ctx.beginPath();
        ctx.rect(r.left, r.top, r.width, r.height);
        ctx.clip();
    }

    function drawPlot(th) {
        const ctx = prepare('plot');
        if (!ctx) return;
        const rect = dataRect('plot');
        if (rect.width <= 0 || rect.height <= 0) return;
        const ext = st.extent;
        ctx.save();
        clipTo(ctx, rect);
        if (is1D()) drawBars1D(ctx, th, rect);
        else drawHistogram(ctx, th, rect);
        if (!is1D()) drawContours(ctx, th, rect);
        drawGates(ctx, th, rect, 'plot', 'export');
        drawGates(ctx, th, rect, 'plot', 'draft');
        ctx.restore();
        drawGateLabels(ctx, th, rect);
        drawPin(ctx, th, rect);
        drawMarker(ctx, th, rect, 'plot');
        ctx.save();
        clipTo(ctx, rect);
        drawInProgress(ctx, th, rect, 'plot');
        ctx.restore();
        drawAxes(ctx, th, rect, ext);
    }

    function histogramPlacement(rect) {
        const h = st.histogram;
        const a = latentToPixel(st.extent, rect, h.extent.x0, h.extent.y1 ?? 0);
        const b = latentToPixel(st.extent, rect, h.extent.x1, h.extent.y0 ?? 0);
        return { x: a.x, y: a.y, w: b.x - a.x, h: b.y - a.y };
    }

    function drawHistogram(ctx, th, rect) {
        if (!st.histogram?.counts) return;
        buildImage(th);
        if (!st.image) return;
        const p = histogramPlacement(rect);
        ctx.imageSmoothingEnabled = false;
        ctx.drawImage(st.image, p.x, p.y, p.w, p.h);
    }

    function curveMax(values) {
        let m = 0;
        if (values) for (const v of values) if (v > m) m = v;
        return m;
    }

    // Bars of one marginal along `role` inside rect; base at the bottom (x) or left (y). mode scales the bars and the
    // curve: the marginals are always linear (a log scale flattens a 64 px deep histogram into a block), the 1D plot
    // of a single component follows the scale control.
    function drawBars(ctx, th, rect, role, counts, countsMax, lo, hi, curve, mode = 'linear') {
        const span = role === 'x' ? st.extent.x1 - st.extent.x0 : st.extent.y1 - st.extent.y0;
        const n = counts.length;
        const max = Math.max(countsMax, curveMax(curve?.values));
        if (!(max > 0) || !(span > 0)) return;
        ctx.fillStyle = rampColor(th, 0.75);
        const toPx = v => role === 'x' ? latentToPixel(st.extent, rect, v, null).x : latentToPixel(st.extent, rect, 0, v).y;
        // Bar edges on device pixels, so neighbouring bars share an edge and leave no seams.
        const dpr = st.dpr || 1, snap = v => Math.round(v * dpr) / dpr;
        for (let i = 0; i < n; i++) {
            const c = counts[i];
            if (!(c > 0)) continue;
            const t = scaleCount(c, max, mode);
            const a = snap(toPx(lo + (hi - lo) * i / n)), b = snap(toPx(lo + (hi - lo) * (i + 1) / n));
            const from = Math.min(a, b), size = Math.max(1 / dpr, Math.abs(b - a));
            if (role === 'x') {
                const hgt = t * rect.height;
                ctx.fillRect(from, rect.top + rect.height - hgt, size, hgt);
            } else {
                ctx.fillRect(rect.left, from, t * rect.width, size);
            }
        }
        if (curve?.values) {
            const values = curve.values, m = values.length;
            ctx.strokeStyle = th.fg1;
            ctx.lineWidth = 1.5;
            ctx.setLineDash([]);
            ctx.beginPath();
            for (let i = 0; i < m; i++) {
                const v = curve.lo + (curve.hi - curve.lo) * (i + 0.5) / m;
                const t = scaleCount(values[i], max, mode);
                const along = toPx(v);
                const x = role === 'x' ? along : rect.left + t * rect.width;
                const y = role === 'x' ? rect.top + rect.height - t * rect.height : along;
                if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
            }
            ctx.stroke();
        }
    }

    function curveFor(role) {
        const c = st.curves;
        if (!c) return null;
        const values = role === 'x' ? c.x : c.y;
        if (!values) return null;
        return { values, lo: role === 'x' ? c.extent.x0 : c.extent.y0, hi: role === 'x' ? c.extent.x1 : c.extent.y1 };
    }

    function drawBars1D(ctx, th, rect) {
        const h = st.histogram;
        if (!h?.marginX) return;
        drawBars(ctx, th, rect, 'x', h.marginX, h.marginXMax, h.extent.x0, h.extent.x1, curveFor('x'), st.scale);
    }

    function drawContours(ctx, th, rect) {
        if (!st.contours) return;
        ctx.strokeStyle = cssColorWithAlpha(th.fg1, 0.85);
        ctx.lineWidth = 1.5;
        for (const set of st.contours) {
            ctx.setLineDash(contourDash(set.mass));
            ctx.beginPath();
            for (const line of set.lines) {
                for (let i = 0; i < line.length; i += 2) {
                    const p = latentToPixel(st.extent, rect, line[i], line[i + 1]);
                    if (i === 0) ctx.moveTo(p.x, p.y); else ctx.lineTo(p.x, p.y);
                }
            }
            ctx.stroke();
        }
        ctx.setLineDash([]);
    }

    function displayedGates(kind) {
        const out = [];
        for (const gate of st.gates) {
            if ((gate.kind === 'export' ? 'export' : 'draft') !== kind) continue;
            const placement = gatePlacement(previewed(gate), st.axisX, st.axisY);
            if (placement) out.push(placement);
        }
        return out;
    }

    // A draft slab being dragged shows its preview geometry.
    function previewed(gate) {
        const d = st.drag;
        if (d?.kind === 'handle' && d.gateId === gate.id) return { ...gate, slab: d.slab };
        return gate;
    }

    // Adds the gate's outline to the current path (begin: start a new path first).
    function gatePath(ctx, rect, placement, { begin = true } = {}) {
        const g = placement.gate;
        const toPx = (x, y) => placement.transposed ? latentToPixel(st.extent, rect, y, x) : latentToPixel(st.extent, rect, x, y);
        if (begin) ctx.beginPath();
        if (g.shape === 'rect') {
            const a = toPx(g.rect.x0, g.rect.y0), b = toPx(g.rect.x1, g.rect.y1);
            ctx.rect(Math.min(a.x, b.x), Math.min(a.y, b.y), Math.abs(b.x - a.x), Math.abs(b.y - a.y));
        } else if (g.shape === 'polygon') {
            g.points.forEach(([x, y], i) => {
                const p = toPx(x, y);
                if (i === 0) ctx.moveTo(p.x, p.y); else ctx.lineTo(p.x, p.y);
            });
            ctx.closePath();
        }
    }

    // Slab band on a data rect for role x (vertical lines) or y (horizontal lines).
    function slabPixels(rect, role, slab) {
        if (role === 'x') {
            const a = latentToPixel(st.extent, rect, slab.lo, null).x, b = latentToPixel(st.extent, rect, slab.hi, null).x;
            return { a, b };
        }
        const a = latentToPixel(st.extent, rect, 0, slab.lo).y, b = latentToPixel(st.extent, rect, 0, slab.hi).y;
        return { a, b };
    }

    const FAR = 1e5;

    /**
     * Clips the context to where an earlier gate does not own particles, so a later gate's fill shows only what it
     * owns (a particle in several gates belongs to the first). Only gates drawn on this canvas can clip: on a
     * marginal, the earlier slabs of that marginal's axis.
     */
    function clipOutside(ctx, rect, source, placement) {
        const g = placement.gate;
        ctx.beginPath();
        if (g.shape === 'slab') {
            const role = placement.role;
            if ((source === 'marginX' && role !== 'x') || (source === 'marginY' && role !== 'y')) return;
            const { a, b } = slabPixels(rect, role, g.slab);
            const lo = Math.min(a, b), hi = Math.max(a, b);
            if (g.invert) {
                if (role === 'x') ctx.rect(lo, -FAR, hi - lo, 2 * FAR); else ctx.rect(-FAR, lo, 2 * FAR, hi - lo);
            } else if (role === 'x') {
                ctx.rect(-FAR, -FAR, lo + FAR, 2 * FAR);
                ctx.rect(hi, -FAR, FAR, 2 * FAR);
            } else {
                ctx.rect(-FAR, -FAR, 2 * FAR, lo + FAR);
                ctx.rect(-FAR, hi, 2 * FAR, FAR);
            }
            ctx.clip();
            return;
        }
        if (source !== 'plot') return;
        // Even-odd membership: inside the outline is a member; adding a frame around everything flips that.
        if (!g.invert) ctx.rect(-FAR, -FAR, 2 * FAR, 2 * FAR);
        gatePath(ctx, rect, placement, { begin: false });
        ctx.clip('evenodd');
    }

    function fillGate(ctx, th, rect, source, placement, earlier) {
        const g = placement.gate;
        if (g.invert) return;
        // A marginal shows only the slabs of its own axis; 2D gates are filled on the plot alone.
        if (g.shape === 'slab' ? (source === 'marginX' && placement.role !== 'x') || (source === 'marginY' && placement.role !== 'y') : source !== 'plot') return;
        ctx.save();
        for (const other of earlier) clipOutside(ctx, rect, source, other);
        ctx.fillStyle = cssColorWithAlpha(gateDisplayColor(g.color, th.isDark), 0.08);
        if (g.shape === 'slab') {
            const { a, b } = slabPixels(rect, placement.role, g.slab);
            if (placement.role === 'x') ctx.fillRect(Math.min(a, b), rect.top, Math.abs(b - a), rect.height);
            else ctx.fillRect(rect.left, Math.min(a, b), rect.width, Math.abs(b - a));
        } else {
            gatePath(ctx, rect, placement);
            ctx.fill('evenodd');
        }
        ctx.restore();
    }

    function strokeGate(ctx, th, placement, pathFn, kind) {
        const g = placement.gate;
        const color = gateDisplayColor(g.color, th.isDark);
        if (kind === 'export') {
            // An earlier export: its gate colour, thin, dashed and faded, so it reads as a gate and not as a contour.
            ctx.setLineDash([3, 3]);
            ctx.lineWidth = g.highlighted ? 2.5 : 1.5;
            ctx.strokeStyle = cssColorWithAlpha(color, g.highlighted ? 1 : 0.7);
            pathFn();
            ctx.stroke();
            ctx.setLineDash([]);
            return;
        }
        const width = g.highlighted ? 3 : 2;
        ctx.setLineDash(g.invert ? [5, 3] : []);
        pathFn();
        ctx.strokeStyle = th.background;
        ctx.lineWidth = width + 2;
        ctx.stroke();
        ctx.strokeStyle = color;
        ctx.lineWidth = width;
        ctx.stroke();
        ctx.setLineDash([]);
    }

    function drawGates(ctx, th, rect, source, kind) {
        const placements = displayedGates(kind);
        if (kind === 'draft')
            placements.forEach((placement, i) => fillGate(ctx, th, rect, source, placement, placements.slice(0, i)));
        for (const placement of placements) {
            const g = placement.gate;
            if (g.shape === 'slab') {
                const role = placement.role;
                if ((source === 'marginX' && role !== 'x') || (source === 'marginY' && role !== 'y')) continue;
                const { a, b } = slabPixels(rect, role, g.slab);
                const lines = () => {
                    ctx.beginPath();
                    for (const p of [a, b]) {
                        if (role === 'x') { ctx.moveTo(p, rect.top); ctx.lineTo(p, rect.top + rect.height); }
                        else { ctx.moveTo(rect.left, p); ctx.lineTo(rect.left + rect.width, p); }
                    }
                };
                strokeGate(ctx, th, placement, lines, kind);
            } else if (source === 'plot') {
                strokeGate(ctx, th, placement, () => gatePath(ctx, rect, placement), kind);
            }
        }
    }

    function gateLabel(g) {
        const base = g.label ?? String(g.number ?? '');
        return g.kind !== 'export' && g.invert ? `not ${base}` : base;
    }

    // A gate's bounding box in plot pixels: { left, top, right, bottom }.
    function gateBox(rect, placement) {
        const g = placement.gate;
        if (g.shape === 'slab') {
            const { a, b } = slabPixels(rect, placement.role, g.slab);
            return placement.role === 'x'
                ? { left: Math.min(a, b), right: Math.max(a, b), top: rect.top, bottom: rect.top + rect.height }
                : { left: rect.left, right: rect.left + rect.width, top: Math.min(a, b), bottom: Math.max(a, b) };
        }
        const toPx = (x, y) => placement.transposed ? latentToPixel(st.extent, rect, y, x) : latentToPixel(st.extent, rect, x, y);
        const points = g.shape === 'rect'
            ? [toPx(g.rect.x0, g.rect.y0), toPx(g.rect.x1, g.rect.y1)]
            : g.points.map(([x, y]) => toPx(x, y));
        return {
            left: Math.min(...points.map(p => p.x)), right: Math.max(...points.map(p => p.x)),
            top: Math.min(...points.map(p => p.y)), bottom: Math.max(...points.map(p => p.y))
        };
    }

    // Draft numbers sit at a gate's top left (a lasso's first vertex), an earlier export's "J123·1" at its bottom
    // right, so the two never share a corner.
    function drawGateLabels(ctx, th, rect) {
        ctx.save();
        clipTo(ctx, { left: rect.left - 2, top: rect.top - 2, width: rect.width + 4, height: rect.height + 4 });
        ctx.font = th.smallFont;
        for (const kind of ['export', 'draft']) {
            for (const placement of displayedGates(kind)) {
                const g = placement.gate;
                const text = gateLabel(g);
                if (!text) continue;
                const box = gateBox(rect, placement);
                let p;
                if (kind === 'export') {
                    ctx.textAlign = 'right';
                    ctx.textBaseline = 'bottom';
                    p = { x: Math.min(box.right, rect.left + rect.width) - 3, y: Math.min(box.bottom, rect.top + rect.height) - 3 };
                } else {
                    ctx.textAlign = 'left';
                    ctx.textBaseline = 'top';
                    if (g.shape === 'polygon') {
                        const toPx = (x, y) => placement.transposed ? latentToPixel(st.extent, rect, y, x) : latentToPixel(st.extent, rect, x, y);
                        const q = toPx(g.points[0][0], g.points[0][1]);
                        p = { x: q.x + 3, y: q.y + 3 };
                    } else {
                        p = { x: Math.max(box.left, rect.left) + 3, y: Math.max(box.top, rect.top) + 3 };
                    }
                }
                const color = gateDisplayColor(g.color, th.isDark);
                ctx.lineWidth = 3;
                ctx.strokeStyle = th.background;
                ctx.strokeText(text, p.x, p.y);
                ctx.fillStyle = kind === 'export' ? cssColorWithAlpha(color, 0.85) : color;
                ctx.fillText(text, p.x, p.y);
            }
        }
        ctx.restore();
    }

    // The walked component's current value: a dot on the plot, a line on its marginal (and on a 1D plot).
    function drawMarker(ctx, th, rect, source) {
        const m = st.marker;
        if (!m) return;
        const x = Number.isFinite(m.x) ? m.x : null, y = Number.isFinite(m.y) ? m.y : null;
        ctx.save();
        clipTo(ctx, rect);
        const line = (horizontal, v) => {
            const p = horizontal ? latentToPixel(st.extent, rect, 0, v).y : latentToPixel(st.extent, rect, v, null).x;
            for (const [color, width] of [[th.background, 3.5], [th.brand, 1.5]]) {
                ctx.strokeStyle = color;
                ctx.lineWidth = width;
                ctx.beginPath();
                if (horizontal) { ctx.moveTo(rect.left, p); ctx.lineTo(rect.left + rect.width, p); }
                else { ctx.moveTo(p, rect.top); ctx.lineTo(p, rect.top + rect.height); }
                ctx.stroke();
            }
        };
        if (source === 'marginX') {
            if (m.axis === 'x' && x != null) line(false, x);
        } else if (source === 'marginY') {
            if (m.axis === 'y' && y != null) line(true, y);
        } else if (source === 'plot') {
            if (is1D()) {
                if (x != null) line(false, x);
            } else if (x != null && y != null) {
                const p = latentToPixel(st.extent, rect, x, y);
                ctx.fillStyle = th.brand;
                ctx.strokeStyle = th.background;
                ctx.lineWidth = 2;
                ctx.beginPath();
                ctx.arc(p.x, p.y, 4.5, 0, 2 * Math.PI);
                ctx.fill();
                ctx.stroke();
            }
        }
        ctx.restore();
    }

    function drawPin(ctx, th, rect) {
        if (!st.pin) return;
        const [x, y] = st.pin;
        if (!Number.isFinite(x)) return;
        ctx.save();
        clipTo(ctx, rect);
        // The pin at its other site relabellings (decision A counts them too): hollow, under the pin itself.
        if (!is1D() && st.pinMates.length) {
            for (const [color, width] of [[th.background, 3.5], [th.fg1, 1.25]]) {
                ctx.strokeStyle = color;
                ctx.lineWidth = width;
                ctx.beginPath();
                for (const [mx, my] of st.pinMates) {
                    const p = latentToPixel(st.extent, rect, mx, my);
                    ctx.moveTo(p.x + 4, p.y);
                    ctx.arc(p.x, p.y, 4, 0, 2 * Math.PI);
                }
                ctx.stroke();
            }
        }
        if (is1D() || y == null || !Number.isFinite(y)) {
            const px = latentToPixel(st.extent, rect, x, null).x;
            for (const [color, width] of [[th.background, 4], [th.fg1, 1.5]]) {
                ctx.strokeStyle = color;
                ctx.lineWidth = width;
                ctx.beginPath();
                ctx.moveTo(px, rect.top);
                ctx.lineTo(px, rect.top + rect.height);
                ctx.stroke();
            }
        } else {
            const p = latentToPixel(st.extent, rect, x, y);
            for (const [color, width] of [[th.background, 4], [th.fg1, 1.5]]) {
                ctx.strokeStyle = color;
                ctx.lineWidth = width;
                ctx.beginPath();
                ctx.arc(p.x, p.y, 6, 0, 2 * Math.PI);
                ctx.moveTo(p.x - 10, p.y); ctx.lineTo(p.x - 3, p.y);
                ctx.moveTo(p.x + 3, p.y); ctx.lineTo(p.x + 10, p.y);
                ctx.moveTo(p.x, p.y - 10); ctx.lineTo(p.x, p.y - 3);
                ctx.moveTo(p.x, p.y + 3); ctx.lineTo(p.x, p.y + 10);
                ctx.stroke();
            }
        }
        ctx.restore();
    }

    function drawInProgress(ctx, th, rect, source) {
        const d = st.drag;
        if (!d) return;
        const color = gateDisplayColor(st.drawColor, th.isDark);
        ctx.strokeStyle = color;
        ctx.fillStyle = cssColorWithAlpha(color, 0.12);
        ctx.lineWidth = 2;
        ctx.setLineDash([4, 3]);
        if (d.kind === 'rect' && source === 'plot') {
            const x = Math.min(d.start.x, d.current.x), y = Math.min(d.start.y, d.current.y);
            const w = Math.abs(d.current.x - d.start.x), h = Math.abs(d.current.y - d.start.y);
            ctx.fillRect(x, y, w, h);
            ctx.strokeRect(x, y, w, h);
        } else if (d.kind === 'lasso' && source === 'plot' && d.path.length > 1) {
            ctx.beginPath();
            d.path.forEach((p, i) => (i === 0 ? ctx.moveTo(p.x, p.y) : ctx.lineTo(p.x, p.y)));
            ctx.stroke();
        } else if (d.kind === 'slab') {
            // The band shows on the source canvas and across the plot.
            const role = d.role;
            const show = source === 'plot' || source === d.source;
            if (show) {
                const toLocal = v => role === 'x' ? latentToPixel(st.extent, rect, v, null).x : latentToPixel(st.extent, rect, 0, v).y;
                const a = toLocal(d.startLatent), b = toLocal(d.currentLatent);
                if (role === 'x') { ctx.fillRect(Math.min(a, b), rect.top, Math.abs(b - a), rect.height); }
                else { ctx.fillRect(rect.left, Math.min(a, b), rect.width, Math.abs(b - a)); }
                ctx.beginPath();
                for (const p of [a, b]) {
                    if (role === 'x') { ctx.moveTo(p, rect.top); ctx.lineTo(p, rect.top + rect.height); }
                    else { ctx.moveTo(rect.left, p); ctx.lineTo(rect.left + rect.width, p); }
                }
                ctx.stroke();
            }
        }
        ctx.setLineDash([]);
    }

    function drawAxes(ctx, th, rect, ext) {
        ctx.save();
        ctx.strokeStyle = th.stroke;
        ctx.fillStyle = th.fg3;
        ctx.lineWidth = 1;
        ctx.font = th.font;
        ctx.setLineDash([]);
        const bottom = rect.top + rect.height;
        ctx.beginPath();
        ctx.moveTo(rect.left - 0.5, rect.top);
        ctx.lineTo(rect.left - 0.5, bottom + 0.5);
        ctx.lineTo(rect.left + rect.width, bottom + 0.5);
        ctx.stroke();
        const maxX = Math.max(4, Math.min(8, Math.floor(rect.width / 45)));
        const tx = niceTicks(ext.x0, ext.x1, maxX);
        ctx.textAlign = 'center';
        ctx.textBaseline = 'top';
        ctx.beginPath();
        for (const v of tx.values) {
            const x = latentToPixel(ext, rect, v, null).x;
            ctx.moveTo(x, bottom + 0.5);
            ctx.lineTo(x, bottom + 4.5);
        }
        ctx.stroke();
        for (const v of tx.values) ctx.fillText(formatTick(v, tx.step), latentToPixel(ext, rect, v, null).x, bottom + 5);
        ctx.textBaseline = 'alphabetic';
        ctx.fillText(st.labelX ?? '', rect.left + rect.width / 2, bottom + PLOT_INSETS.bottom - 2);
        if (is1D()) {
            ctx.save();
            ctx.translate(2, rect.top + rect.height / 2);
            ctx.rotate(-Math.PI / 2);
            ctx.textAlign = 'center';
            ctx.textBaseline = 'top';
            ctx.fillText(st.labelY ?? '', 0, 0);
            ctx.restore();
        } else {
            const maxY = Math.max(4, Math.min(8, Math.floor(rect.height / 45)));
            const ty = niceTicks(ext.y0, ext.y1, maxY);
            ctx.textAlign = 'right';
            ctx.textBaseline = 'middle';
            ctx.beginPath();
            for (const v of ty.values) {
                const y = latentToPixel(ext, rect, 0, v).y;
                ctx.moveTo(rect.left - 0.5, y);
                ctx.lineTo(rect.left - 4.5, y);
            }
            ctx.stroke();
            let widest = 0;
            for (const v of ty.values) {
                const label = formatTick(v, ty.step);
                widest = Math.max(widest, ctx.measureText(label).width);
                ctx.fillText(label, rect.left - 6, latentToPixel(ext, rect, 0, v).y);
            }
            // The title left of the widest tick label (rotated, so its height is the font's): clear of "−0.022".
            const titleHeight = parseFloat(th.font) || 12;
            ctx.save();
            ctx.translate(Math.max(1, rect.left - 6 - widest - 4 - titleHeight), rect.top + rect.height / 2);
            ctx.rotate(-Math.PI / 2);
            ctx.textAlign = 'center';
            ctx.textBaseline = 'top';
            ctx.fillText(st.labelY ?? '', 0, 0);
            ctx.restore();
        }
        ctx.restore();
    }

    function drawMarginX(th) {
        const ctx = prepare('marginX');
        if (!ctx || is1D()) return;
        const rect = dataRect('marginX');
        if (rect.width <= 0 || rect.height <= 0) return;
        ctx.save();
        clipTo(ctx, rect);
        const h = st.histogram;
        if (h?.marginX) drawBars(ctx, th, rect, 'x', h.marginX, h.marginXMax, h.extent.x0, h.extent.x1, curveFor('x'));
        drawGates(ctx, th, rect, 'marginX', 'export');
        drawGates(ctx, th, rect, 'marginX', 'draft');
        drawInProgress(ctx, th, rect, 'marginX');
        drawMarker(ctx, th, rect, 'marginX');
        ctx.restore();
    }

    function drawMarginY(th) {
        const ctx = prepare('marginY');
        if (!ctx || is1D()) return;
        const rect = dataRect('marginY');
        if (rect.width <= 0 || rect.height <= 0) return;
        ctx.save();
        clipTo(ctx, rect);
        const h = st.histogram;
        if (h?.marginY) drawBars(ctx, th, rect, 'y', h.marginY, h.marginYMax, h.extent.y0, h.extent.y1, curveFor('y'));
        drawGates(ctx, th, rect, 'marginY', 'export');
        drawGates(ctx, th, rect, 'marginY', 'draft');
        drawInProgress(ctx, th, rect, 'marginY');
        drawMarker(ctx, th, rect, 'marginY');
        ctx.restore();
    }

    // ── Pointer ──
    function local(canvas, event) {
        const r = canvas.getBoundingClientRect();
        return { x: event.clientX - r.left, y: event.clientY - r.top };
    }
    function inside(rect, p, slack = 0) {
        return p.x >= rect.left - slack && p.x <= rect.left + rect.width + slack && p.y >= rect.top - slack && p.y <= rect.top + rect.height + slack;
    }
    function clampTo(rect, p) {
        return {
            x: Math.min(rect.left + rect.width, Math.max(rect.left, p.x)),
            y: Math.min(rect.top + rect.height, Math.max(rect.top, p.y))
        };
    }
    function latentAt(source, p) {
        const rect = dataRect(source);
        const l = pixelToLatent(st.extent, rect, p.x, p.y);
        if (source === 'marginX' || is1D()) return [l.x, null];
        if (source === 'marginY') return [null, l.y];
        return [l.x, l.y];
    }
    function binAt(source, latent) {
        const h = st.histogram;
        if (!h) return null;
        const [x, y] = latent;
        if (source === 'plot' && !is1D()) {
            if (!h.counts) return null;
            const ix = binOf(x, h.extent.x0, h.extent.x1, h.binsX), iy = binOf(y, h.extent.y0, h.extent.y1, h.binsY);
            return ix < 0 || iy < 0 ? null : { ix, iy, count: h.counts[iy * h.binsX + ix] };
        }
        if (source === 'marginY') {
            if (!h.marginY) return null;
            const iy = binOf(y, h.extent.y0, h.extent.y1, h.binsY);
            return iy < 0 ? null : { ix: null, iy, count: h.marginY[iy] };
        }
        if (!h.marginX) return null;
        const ix = binOf(x, h.extent.x0, h.extent.x1, h.binsX);
        return ix < 0 ? null : { ix, iy: null, count: h.marginX[ix] };
    }
    function hoverAllowed(source) {
        if (source !== 'plot' || is1D()) return true;
        return st.tool !== 'slab';
    }
    function leave() {
        if (!st.hovering) return;
        st.hovering = false;
        callbacks.onLeave?.();
    }
    function hover(source, p) {
        const rect = dataRect(source);
        if (!inside(rect, p) || !hoverAllowed(source)) { leave(); return; }
        const latent = latentAt(source, p);
        st.hovering = true;
        callbacks.onHover?.({ source, latent, bin: binAt(source, latent) });
    }
    function handleAt(source, p) {
        const rect = dataRect(source);
        return hitSlabHandle(st.gates, { axisX: st.axisX, axisY: st.axisY, extent: st.extent, rect, source }, p.x, p.y);
    }
    function setCursor(canvas, cursor) {
        if (canvas && canvas.style.cursor !== cursor) canvas.style.cursor = cursor;
    }
    function idleCursor(source, p) {
        const handle = inside(dataRect(source), p, HANDLE_PX) ? handleAt(source, p) : null;
        setCursor(canvases[source], handle ? (handle.role === 'x' ? 'ew-resize' : 'ns-resize') : 'crosshair');
    }

    /** Whether a press is drawing or dragging a slab edge (not a possible click). */
    function isDrawing() {
        return !!st.drag && st.drag.kind !== 'pending' && (st.drag.drawing || st.drag.kind === 'handle');
    }

    function slabRole(source) {
        if (source === 'marginX') return 'x';
        if (source === 'marginY') return 'y';
        return is1D() ? 'x' : null;
    }

    function onPointerDown(source, event) {
        if (event.button !== 0 || st.disposed) return;
        // preventDefault below also stops the browser from focusing what was pressed; the plot takes focus itself,
        // so Escape and the tool keys reach the explorer after a click.
        try { plot.focus?.({ preventScroll: true, focusVisible: false }); } catch { /* not focusable */ }
        const canvas = canvases[source];
        const p = local(canvas, event);
        const rect = dataRect(source);
        // Every press starts as a possible click (start, startTime); a draft slab's edge is dragged in any mode.
        const press = { source, start: p, startTime: now(), drawing: false };
        const handle = inside(rect, p, HANDLE_PX) ? handleAt(source, p) : null;
        let drag = null;
        if (handle) {
            const gate = st.gates.find(g => g.id === handle.gateId);
            drag = { ...press, kind: 'handle', gateId: handle.gateId, edge: handle.edge, role: handle.role,
                original: { ...gate.slab }, slab: { ...gate.slab } };
        } else if (!inside(rect, p)) {
            return;
        } else if (st.tool === 'rect' && source === 'plot' && !is1D()) {
            drag = { ...press, kind: 'rect', current: p };
        } else if (st.tool === 'lasso' && source === 'plot' && !is1D()) {
            drag = { ...press, kind: 'lasso', path: [p] };
        } else if (st.tool === 'slab' && slabRole(source)) {
            const role = slabRole(source);
            const l = pixelToLatent(st.extent, rect, p.x, p.y);
            const v = role === 'x' ? l.x : l.y;
            drag = { ...press, kind: 'slab', role, current: p, startLatent: v, currentLatent: v };
        } else {
            drag = { ...press, kind: 'pending' };
        }
        st.drag = drag;
        // A press keeps the hovered map until it moves far enough to draw.
        if (drag.kind === 'handle') leave();
        try { canvas.setPointerCapture?.(event.pointerId); } catch { /* not capturable */ }
        event.preventDefault?.();
        schedule();
    }

    function onPointerMove(source, event) {
        if (st.disposed) return;
        const d = st.drag;
        const canvas = canvases[source];
        const p = local(canvas, event);
        if (!d) {
            idleCursor(source, p);
            hover(source, p);
            return;
        }
        if (d.source !== source) return;
        const rect = dataRect(source);
        if (!d.drawing && Math.hypot(p.x - d.start.x, p.y - d.start.y) > CLICK_PX) {
            d.drawing = true;
            leave();
        }
        switch (d.kind) {
            case 'pending':
                // A press that moved where this mode draws nothing is not a click.
                break;
            case 'rect':
                d.current = clampTo(rect, p);
                schedule();
                break;
            case 'lasso': {
                const q = clampTo(rect, p), last = d.path.at(-1);
                if (Math.hypot(q.x - last.x, q.y - last.y) >= LASSO_STEP_PX) { d.path.push(q); schedule(); }
                break;
            }
            case 'slab': {
                d.current = clampTo(rect, p);
                const l = pixelToLatent(st.extent, rect, d.current.x, d.current.y);
                d.currentLatent = d.role === 'x' ? l.x : l.y;
                schedule();
                break;
            }
            case 'handle': {
                const l = pixelToLatent(st.extent, rect, p.x, p.y);
                const v = roundCoordinate(d.role === 'x' ? l.x : l.y);
                const other = d.edge === 'lo' ? d.original.hi : d.original.lo;
                d.slab = { lo: Math.min(v, other), hi: Math.max(v, other) };
                callbacks.onSlabPreview?.({ gateId: d.gateId, slab: { ...d.slab } });
                schedule();
                break;
            }
        }
    }

    function finishDrag(source, event, cancelled) {
        const d = st.drag;
        if (!d) return;
        st.drag = null;
        const canvas = canvases[d.source];
        try { canvas?.releasePointerCapture?.(event?.pointerId); } catch { /* released */ }
        const rect = dataRect(d.source);
        if (cancelled) {
            if (d.kind === 'handle') callbacks.onSlabPreview?.({ gateId: d.gateId, slab: { ...d.original } });
            schedule();
            return;
        }
        if (!d.drawing && d.kind !== 'handle') {
            if (now() - d.startTime < CLICK_MS) callbacks.onClick?.({ source: d.source, latent: latentAt(d.source, d.start) });
            schedule();
            return;
        }
        switch (d.kind) {
            case 'rect': {
                const gate = rectGateFromPixels(st.extent, rect, d.start, d.current, st.axisX, st.axisY);
                if (gate) callbacks.onGateDrawn?.(gate);
                break;
            }
            case 'lasso': {
                const gate = polygonGateFromPixels(st.extent, rect, d.path, st.axisX, st.axisY, maxPolygonVertices);
                if (gate) callbacks.onGateDrawn?.(gate);
                break;
            }
            case 'slab': {
                const axis = d.role === 'x' ? st.axisX : st.axisY;
                const gate = slabGateFromPixels(st.extent, rect, d.start, d.current, d.role, axis);
                if (gate) callbacks.onGateDrawn?.(gate);
                break;
            }
            case 'handle':
                callbacks.onSlabEdit?.({ gateId: d.gateId, slab: { ...d.slab } });
                break;
        }
        if (event && canvas) {
            const p = local(canvas, event);
            idleCursor(d.source, p);
        }
        schedule();
    }

    function onPointerUp(source, event) {
        if (st.drag?.source === source) finishDrag(source, event, false);
    }
    function onPointerCancel(source, event) {
        if (st.drag?.source === source) finishDrag(source, event, true);
    }
    function onPointerLeave(source) {
        if (!st.drag) leave();
    }

    function onKeyDown(event) {
        if (event.key !== 'Escape' || !st.drag || !isDrawing()) return;
        event.preventDefault();
        event.stopImmediatePropagation();
        finishDrag(st.drag.source, null, true);
    }

    const listeners = [];
    function listen(target, type, handler, opts) {
        if (!target?.addEventListener) return;
        target.addEventListener(type, handler, opts);
        listeners.push(() => target.removeEventListener(type, handler, opts));
    }
    for (const source of ['plot', 'marginX', 'marginY']) {
        const canvas = canvases[source];
        if (!canvas) continue;
        canvas.style.touchAction = 'none';
        listen(canvas, 'pointerdown', e => onPointerDown(source, e));
        listen(canvas, 'pointermove', e => onPointerMove(source, e));
        listen(canvas, 'pointerup', e => onPointerUp(source, e));
        listen(canvas, 'pointercancel', e => onPointerCancel(source, e));
        listen(canvas, 'lostpointercapture', e => { if (st.drag?.source === source) finishDrag(source, e, true); });
        listen(canvas, 'pointerleave', () => onPointerLeave(source));
    }
    if (!plot.getAttribute?.('role')) plot.setAttribute?.('role', 'img');
    listen(globalThis.window, 'keydown', onKeyDown, { capture: true });

    // Theme: Relay's Fluent bundle stamps body data-theme and fires themeChanged on body.
    const body = globalThis.document?.body;
    listen(body, 'themeChanged', () => { st.imageKey = ''; schedule(); });
    let themeObserver = null;
    if (body && typeof MutationObserver !== 'undefined') {
        themeObserver = new MutationObserver(() => { st.imageKey = ''; schedule(); });
        themeObserver.observe(body, { attributes: true, attributeFilter: ['data-theme'] });
    }
    let resizeObserver = null;
    if (typeof ResizeObserver !== 'undefined') {
        resizeObserver = new ResizeObserver(() => {
            for (const name of Object.keys(canvases)) st.sizes[name] = measure(name);
            const bins = api.preferredBins();
            if (st.lastBins && (bins.binsX !== st.lastBins.binsX || bins.binsY !== st.lastBins.binsY)) st.viewChangePending = true;
            st.lastBins = bins;
            schedule();
        });
        for (const canvas of Object.values(canvases)) if (canvas) resizeObserver.observe(canvas);
    }

    const api = {
        /** { axisX, axisY (null = 1D), labelX, labelY }. New axes clear the histogram, contours and curves. */
        setAxes({ axisX, axisY = null, labelX = '', labelY = '' }) {
            if (axisX !== st.axisX || axisY !== st.axisY) {
                st.histogram = null;
                st.image = null;
                st.contours = null;
                st.curves = null;
                if (st.drag && isDrawing()) finishDrag(st.drag.source, null, true);
            }
            st.axisX = axisX;
            st.axisY = axisY;
            st.labelX = labelX;
            st.labelY = labelY;
            schedule();
        },
        setExtent(extent) {
            st.extent = { ...extent };
            schedule();
        },
        getExtent() {
            return { ...st.extent };
        },
        /** A 'binned' reply of the latent worker; ignored when its axes are not the displayed ones. */
        setHistogram(reply) {
            if (!reply) { st.histogram = null; st.image = null; schedule(); return; }
            if (reply.axisX !== st.axisX || (reply.axisY ?? null) !== st.axisY) return;
            st.histogram = { ...reply, __serial: ++histogramSerial };
            st.lastBins = { binsX: reply.binsX, binsY: reply.binsY ?? reply.binsX };
            schedule();
        },
        setScale(mode) {
            st.scale = mode === 'linear' || mode === 'sqrt' ? mode : 'log';
            schedule();
        },
        /** pca3d-density contours() output (latent units on the displayed axes), or null. */
        setContours(sets) {
            st.contours = sets ? sets.map(s => ({ mass: s.mass, level: s.level, lines: chainSegments(s.segments) })) : null;
            schedule();
        },
        /**
         * Expected counts per bin of the marginals, aligned with the current histogram's bins:
         * { x: Float64Array | null, y: Float64Array | null }. Drawn with the same scaling as the bars.
         */
        setMarginalCurves(curves) {
            const h = st.histogram;
            st.curves = curves && h ? { x: curves.x ?? null, y: curves.y ?? null, extent: { ...h.extent } } : null;
            schedule();
        },
        /** [{ id, number, name, color, shape, axisX, axisY, rect, points, slab, invert, kind, label, highlighted }] */
        setGates(gates) {
            st.gates = Array.isArray(gates) ? gates : [];
            schedule();
        },
        /**
         * The pin [x, y] (y null in 1D) or null; mates: the pin's other site relabellings [[x, y], …], drawn as hollow
         * markers (pinMates drops those on the pin).
         */
        setPin(pin, mates = null) {
            st.pin = pin ? [pin[0], pin[1] ?? null] : null;
            st.pinMates = st.pin ? pinMates(st.pin, mates) : [];
            schedule();
        },
        /**
         * A component walk's current position on the displayed axes: { x, y, axis: 'x' | 'y' } in latent units (axis:
         * the walked one), or null. Drawn as a dot on the plot (a line on a 1D plot) and a line on that axis' marginal.
         */
        setMarker(marker) {
            const next = marker && Number.isFinite(marker.x)
                ? { x: marker.x, y: Number.isFinite(marker.y) ? marker.y : null, axis: marker.axis === 'y' ? 'y' : 'x' } : null;
            if (next?.x === st.marker?.x && next?.y === st.marker?.y && next?.axis === st.marker?.axis) return;
            st.marker = next;
            schedule();
        },
        /** The colour (a palette hex) of the selection being drawn: the one it will get. */
        setDrawColor(hex) {
            st.drawColor = hex;
        },
        setTool(tool) {
            // 'none': no drawing (the selection limit), presses still hover, pin and drag slab edges.
            const next = ['rect', 'lasso', 'slab', 'none'].includes(tool) ? tool : 'none';
            if (next !== st.tool && st.drag) finishDrag(st.drag.source, null, true);
            st.tool = next;
            schedule();
        },
        preferredBins() {
            const size = measure('plot');
            return preferredBinsFor(insetRect(size.w, size.h, PLOT_INSETS).width);
        },
        /** Client (viewport) px of a latent point in the plot. */
        latentToClient(x, y) {
            const r = plot.getBoundingClientRect();
            const size = measure('plot');
            const p = latentToPixel(st.extent, insetRect(size.w, size.h, PLOT_INSETS), x, y);
            return { x: r.left + p.x, y: r.top + (Number.isFinite(p.y) ? p.y : PLOT_INSETS.top + insetRect(size.w, size.h, PLOT_INSETS).height / 2) };
        },
        /** Cancels a drawing or handle drag in progress; true when there was one. */
        cancelDrawing() {
            if (!isDrawing()) return false;
            finishDrag(st.drag.source, null, true);
            return true;
        },
        isDrawing,
        redraw() {
            st.imageKey = '';
            schedule();
        },
        dispose() {
            if (st.disposed) return;
            st.disposed = true;
            if (st.frame) caf(st.frame);
            st.frame = 0;
            for (const off of listeners.splice(0)) off();
            themeObserver?.disconnect();
            resizeObserver?.disconnect();
            st.drag = null;
            st.histogram = st.image = null;
        }
    };
    schedule();
    return api;
}
