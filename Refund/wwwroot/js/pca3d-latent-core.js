/**
 * Column arithmetic behind the pca3d explorer's latent worker: per-axis statistics, eligibility
 * masks, particle sampling, 2D/1D histograms of posterior means over site relabellings, and the
 * round-2 gate means. Pure (no DOM, no worker globals), so node:test can check it directly;
 * pca3d-latent-worker.js holds the columns and calls these.
 *
 * Columns (as pca3d-data.js loads them, one entry per particle):
 *   { latents: Float32Array[D], valid: Uint8Array, half: Int8Array | null, amplitude: Float32Array | null }
 * With a layout of G > 1 sites (pca3d-layout.js) the worker adds the sum-axis columns u_k
 * (siteSums, pca3d-gates siteSumArrays) and their negations for signed sums.
 *
 * Histograms count points: one per eligible particle and relabelling w (contract §3.3), at the
 * axis values that relabelling reads (a sum axis χ_k(w)·u_k). Nothing here averages latents per
 * bin; the gate means that define the exported References maps are in pca3d-gates.js.
 */

import { axisColumnArray, eligibleRows, negatedColumn } from './pca3d-gates.js';
import { axisKind } from './pca3d-layout.js';

const STATS_BINS = 4096;

/** Most points a histogram bins; above that it bins a deterministic sample of particles (§3.3). */
export const POINT_BUDGET = 4194304;

const NO_STATS = Object.freeze({ count: 0, mean: NaN, sd: NaN, min: NaN, max: NaN, p005: NaN, p995: NaN });

/**
 * Statistics of the values of several columns pooled, over rows that are valid (truthy, when
 * valid is given) and finite: { count, mean, sd (population), min, max, p005, p995 }. Percentiles
 * are read from a 4096-bin histogram over [min, max], linearly within the bin. All NaN when no
 * value counts. Columns are added in order, each row by row; one column gives columnStats.
 */
export function pooledStats(columns, valid = null) {
    let count = 0, sum = 0, min = Infinity, max = -Infinity;
    for (const column of columns) {
        const n = column.length;
        for (let i = 0; i < n; i++) {
            if (valid !== null && !valid[i]) continue;
            const v = column[i];
            if (v - v !== 0) continue;
            count++;
            sum += v;
            if (v < min) min = v;
            if (v > max) max = v;
        }
    }
    if (count === 0) return { ...NO_STATS };
    const mean = sum / count;
    let squares = 0;
    const histogram = new Float64Array(STATS_BINS);
    const width = max - min, scale = width > 0 ? STATS_BINS / width : 0;
    for (const column of columns) {
        const n = column.length;
        for (let i = 0; i < n; i++) {
            if (valid !== null && !valid[i]) continue;
            const v = column[i];
            if (v - v !== 0) continue;
            const d = v - mean;
            squares += d * d;
            let b = Math.floor((v - min) * scale);
            if (b >= STATS_BINS) b = STATS_BINS - 1;
            histogram[b]++;
        }
    }
    const quantile = p => {
        if (!(width > 0)) return min;
        const target = p * count;
        let cumulative = 0;
        for (let b = 0; b < STATS_BINS; b++) {
            const next = cumulative + histogram[b];
            if (next >= target && histogram[b] > 0) {
                const fraction = (target - cumulative) / histogram[b];
                return min + (b + Math.min(1, Math.max(0, fraction))) * (width / STATS_BINS);
            }
            cumulative = next;
        }
        return max;
    };
    return { count, mean, sd: Math.sqrt(squares / count), min, max, p005: quantile(0.005), p995: quantile(0.995) };
}

/**
 * Statistics of a column over rows that are valid (truthy, when valid is given) and finite:
 * { count, mean, sd (population), min, max, p005, p995 } (pooledStats of one column).
 */
export function columnStats(column, valid = null) {
    return pooledStats([column], valid);
}

/**
 * Statistics per axis a < layout.axisCount of the points the histograms count (valid particles,
 * every relabelling): a site axis pools its generator's G site columns (the same for every site of
 * a generator), a sum axis with a trivial character uses u_k, a signed sum pools u_k and −u_k
 * (half of the relabellings read each, so its mean is 0). columns: {latents, siteSums,
 * negatedSums?}. With one site: columnStats of each latent column. → columnStats[A]
 */
export function axisStats(columns, layout, valid = null) {
    const { sites: G, generators: K, dimension: D, axisCount: A } = layout;
    const pooled = Array.from({ length: K }, (_, k) =>
        pooledStats(Array.from({ length: G }, (_, g) => columns.latents[g * K + k]), valid));
    return Array.from({ length: A }, (_, a) => {
        if (a < D) return G === 1 ? pooled[a] : { ...pooled[a % K] };
        const k = a - D;
        const u = columns.siteSums[k];
        if (layout.signed[k] !== 1) return columnStats(u, valid);
        return pooledStats([u, columns.negatedSums?.[k] ?? negatedColumn(u)], valid);
    });
}

/**
 * The default extent of an axis: symmetric about 0, half-width 1.1·max(|p0.5|, |p99.5|) of its
 * valid rows (columnStats), at least 1e-6.
 */
export function defaultHalfWidth(stats) {
    const h = 1.1 * Math.max(Math.abs(stats?.p005 ?? NaN), Math.abs(stats?.p995 ?? NaN));
    return Number.isFinite(h) && h >= 1e-6 ? h : Number.isFinite(h) ? 1e-6 : 1;
}

/** {x0, x1, y0, y1} from columnStats of the X and Y axes (statsY null in 1D: y0/y1 omitted). */
export function defaultExtent(statsX, statsY = null) {
    const hx = defaultHalfWidth(statsX);
    if (statsY == null) return { x0: -hx, x1: hx };
    const hy = defaultHalfWidth(statsY);
    return { x0: -hx, x1: hx, y0: -hy, y1: hy };
}

/**
 * Bins per histogram axis for `points` points (§3.3): clamp(round(2·cbrt(points)), 24, plotBins),
 * never more than plotBins (the pixel rule's count).
 */
export function adaptiveBins(points, plotBins) {
    const wanted = Math.round(2 * Math.cbrt(Math.max(0, Number(points) || 0)));
    return Math.min(plotBins, Math.max(24, wanted));
}

/** Whether particle i is in the deterministic sample of fraction f (§3.3). */
export function sampled(i, fraction) {
    return (Math.imul(i, 0x9E3779B1) >>> 0) / 4294967296 < fraction;
}

/**
 * The particles a histogram bins: eligible ones with (Math.imul(i, 0x9E3779B1) >>> 0) / 2³² <
 * fraction (all eligible ones when fraction ≥ 1). → Uint8Array(n)
 */
export function sampleMask(n, eligible, fraction) {
    const mask = new Uint8Array(n);
    if (fraction >= 1) {
        for (let i = 0; i < n; i++) mask[i] = eligible[i] ? 1 : 0;
        return mask;
    }
    for (let i = 0; i < n; i++) if (eligible[i] && (Math.imul(i, 0x9E3779B1) >>> 0) / 4294967296 < fraction) mask[i] = 1;
    return mask;
}

/** Indices of the truthy entries of a mask, ascending. → Int32Array */
export function maskIndices(mask, n = mask.length) {
    let count = 0;
    for (let i = 0; i < n; i++) if (mask[i]) count++;
    const out = new Int32Array(count);
    for (let i = 0, o = 0; i < n; i++) if (mask[i]) out[o++] = i;
    return out;
}

/** The fraction of particles to bin so that E eligible particles × G relabellings fit the budget. */
export function sampleFraction(eligibleCount, G, budget = POINT_BUDGET) {
    const points = eligibleCount * G;
    return points > budget ? budget / points : 1;
}

/** A stable key of the filters that eligibility depends on (cache key). */
export function filtersKey(filters) {
    const f = filters ?? {};
    const halves = Array.isArray(f.halves) ? [...f.halves].sort((a, b) => a - b) : null;
    return JSON.stringify([f.amplitudeMin ?? null, f.amplitudeMax ?? null, halves]);
}

/**
 * Eligibility (valid, amplitude range, halves) of every row: exactly what evaluateSelection
 * computes for a selection without gates. columns as above; filters = selection.filters.
 * opts.out reuses a Uint8Array.
 */
export function eligibleMask(columns, filters, opts = {}) {
    return eligibleRows({ ...(filters ?? {}), validOnly: true }, {
        valid: columns.valid, half: columns.half ?? null, amplitude: columns.amplitude ?? null, rowCount: columns.valid.length
    }, opts.out ?? null);
}

function binIndex(v, lo, hi, bins) {
    // Half-open [lo, hi); NaN fails both comparisons.
    if (!(v >= lo && v < hi)) return -1;
    const b = Math.floor((v - lo) * bins / (hi - lo));
    return b < bins ? b : bins - 1;
}

/**
 * 2D histogram of eligible rows over extent {x0, x1, y0, y1}: bin ix = floor((x − x0)·binsX /
 * (x1 − x0)), rows with x ∉ [x0, x1) (or y) or non-finite are skipped. Row-major, iy = 0 at y0.
 * @returns {{counts: Float32Array, max: number, inside: number}}
 */
export function bin2D(xs, ys, eligible, extent, binsX, binsY) {
    const { x0, x1, y0, y1 } = extent;
    const counts = new Float32Array(binsX * binsY);
    const n = xs.length;
    let inside = 0;
    for (let i = 0; i < n; i++) {
        if (eligible !== null && eligible[i] === 0) continue;
        const ix = binIndex(xs[i], x0, x1, binsX);
        if (ix < 0) continue;
        const iy = binIndex(ys[i], y0, y1, binsY);
        if (iy < 0) continue;
        counts[iy * binsX + ix]++;
        inside++;
    }
    return { counts, max: maxOf(counts), inside };
}

/** 1D histogram of eligible rows over [x0, x1), same bin rule. */
export function bin1D(xs, eligible, x0, x1, bins) {
    const counts = new Float32Array(bins);
    const n = xs.length;
    for (let i = 0; i < n; i++) {
        if (eligible !== null && eligible[i] === 0) continue;
        const ix = binIndex(xs[i], x0, x1, bins);
        if (ix >= 0) counts[ix]++;
    }
    return { counts, max: maxOf(counts) };
}

function maxOf(counts) {
    let max = 0;
    for (let i = 0; i < counts.length; i++) if (counts[i] > max) max = counts[i];
    return max;
}

function columnId(layout, a, w) {
    const { kind, generator } = axisKind(layout, a);
    if (kind === 'sum') return layout.characters[generator * layout.sites + w] === 1 ? `u${generator}` : `-u${generator}`;
    return `c${layout.table[Math.floor(a / layout.generators) * layout.sites + w] * layout.generators + generator}`;
}

/**
 * The distinct column pairs the G relabellings read on (axisX, axisY) (axisY null: one axis), in
 * order of the first relabelling reading each, with how many relabellings read it:
 * [{ xs, ys | null, weight }]. Two sum axes with trivial characters give one pair of weight G; a
 * signed sum splits by sign; site axes read a different column for each relabelling.
 * columns: {latents, siteSums, negatedSums?}.
 */
export function relabelledPairs(columns, layout, axisX, axisY = null) {
    const pairs = new Map();
    for (let w = 0; w < layout.sites; w++) {
        const key = axisY == null ? columnId(layout, axisX, w) : `${columnId(layout, axisX, w)}|${columnId(layout, axisY, w)}`;
        const pair = pairs.get(key);
        if (pair) {
            pair.weight++;
            continue;
        }
        pairs.set(key, {
            xs: axisColumnArray(columns, layout, axisX, w),
            ys: axisY == null ? null : axisColumnArray(columns, layout, axisY, w),
            weight: 1
        });
    }
    return [...pairs.values()];
}

/**
 * The plot histogram and both marginals in one pass (what the worker's 'bin' replies), in two
 * forms:
 * - round 2: binWithMarginals(xs, ys, eligible, extent, binsX, binsY): one point per eligible row;
 * - relabelled: binWithMarginals({ pairs, indices }, extent, binsX, binsY): every particle of
 *   indices (Int32Array, ascending) adds `weight` points per pair of relabelledPairs.
 * counts (null when ys is null / pairs have no ys), marginX over [x0, x1) of every point
 * whatever its y, marginY over [y0, y1) whatever its x. Same bins as bin2D/bin1D. eligible =
 * rows (particles) binned; inside = points inside the plot (the x range in 1D).
 */
export function binWithMarginals(xs, ys, eligible, extent, binsX, binsY) {
    if (xs && !ArrayBuffer.isView(xs) && Array.isArray(xs.pairs)) return binPairs(xs.pairs, xs.indices, ys, eligible, extent);
    const { x0, x1 } = extent;
    const n = xs.length;
    const marginX = new Float32Array(binsX);
    let eligibleCount = 0, inside = 0;
    if (ys === null) {
        for (let i = 0; i < n; i++) {
            if (eligible !== null && eligible[i] === 0) continue;
            eligibleCount++;
            const ix = binIndex(xs[i], x0, x1, binsX);
            if (ix >= 0) { marginX[ix]++; inside++; }
        }
        const marginXMax = maxOf(marginX);
        return { counts: null, max: marginXMax, inside, eligible: eligibleCount, marginX, marginXMax, marginY: null, marginYMax: 0 };
    }
    const { y0, y1 } = extent;
    const counts = new Float32Array(binsX * binsY), marginY = new Float32Array(binsY);
    for (let i = 0; i < n; i++) {
        if (eligible !== null && eligible[i] === 0) continue;
        eligibleCount++;
        const ix = binIndex(xs[i], x0, x1, binsX);
        const iy = binIndex(ys[i], y0, y1, binsY);
        if (ix >= 0) marginX[ix]++;
        if (iy >= 0) marginY[iy]++;
        if (ix >= 0 && iy >= 0) { counts[iy * binsX + ix]++; inside++; }
    }
    return {
        counts, max: maxOf(counts), inside, eligible: eligibleCount,
        marginX, marginXMax: maxOf(marginX), marginY, marginYMax: maxOf(marginY)
    };
}

// The relabelled form: (pairs, indices, extent, binsX, binsY) after binWithMarginals' shift.
function binPairs(pairs, indices, extent, binsX, binsY) {
    const m = indices.length;
    const { x0, x1 } = extent, wx = x1 - x0;
    const marginX = new Float32Array(binsX);
    const oneD = pairs.length === 0 || pairs[0].ys == null;
    let inside = 0;
    if (oneD) {
        for (const { xs, weight } of pairs) {
            for (let t = 0; t < m; t++) {
                const x = xs[indices[t]];
                if (!(x >= x0 && x < x1)) continue;
                let ix = Math.floor((x - x0) * binsX / wx);
                if (ix >= binsX) ix = binsX - 1;
                marginX[ix] += weight;
                inside += weight;
            }
        }
        const marginXMax = maxOf(marginX);
        return { counts: null, max: marginXMax, inside, eligible: m, marginX, marginXMax, marginY: null, marginYMax: 0 };
    }
    const { y0, y1 } = extent, wy = y1 - y0;
    const counts = new Float32Array(binsX * binsY), marginY = new Float32Array(binsY);
    for (const { xs, ys, weight } of pairs) {
        for (let t = 0; t < m; t++) {
            const i = indices[t];
            const x = xs[i], y = ys[i];
            let ix = -1;
            if (x >= x0 && x < x1) {
                ix = Math.floor((x - x0) * binsX / wx);
                if (ix >= binsX) ix = binsX - 1;
                marginX[ix] += weight;
            }
            if (y >= y0 && y < y1) {
                let iy = Math.floor((y - y0) * binsY / wy);
                if (iy >= binsY) iy = binsY - 1;
                marginY[iy] += weight;
                if (ix >= 0) {
                    counts[iy * binsX + ix] += weight;
                    inside += weight;
                }
            }
        }
    }
    return {
        counts, max: maxOf(counts), inside, eligible: m,
        marginX, marginXMax: maxOf(marginX), marginY, marginYMax: maxOf(marginY)
    };
}

/**
 * Round 2 (one site): mean latent of each gate's members, classes[i] = gate number (1-based) or
 * 0. Float64 sums of the float32 latents in row order, divided by the member count; null for a
 * gate without members. Matches the round-2 export job bit for bit. For symmetry sites and both
 * pose modes use pca3d-gates.js gateMeans.
 * @returns {(number[] | null)[]}
 */
export function gateMeans(columns, classes, gateCount) {
    const latents = columns.latents ?? columns;
    const K = latents.length;
    const n = classes.length;
    const members = new Float64Array(gateCount);
    let total = 0;
    for (let i = 0; i < n; i++) {
        const c = classes[i];
        if (c > 0 && c <= gateCount) { members[c - 1]++; total++; }
    }
    // Member rows in row order, then one gather per component: each (gate, component) sum still
    // adds its rows in row order.
    const rows = new Int32Array(total), offsets = new Int32Array(total);
    for (let i = 0, m = 0; i < n; i++) {
        const c = classes[i];
        if (c > 0 && c <= gateCount) { rows[m] = i; offsets[m++] = (c - 1) * K; }
    }
    const sums = new Float64Array(gateCount * K);
    for (let k = 0; k < K; k++) {
        const column = latents[k] instanceof Float32Array ? latents[k] : Float32Array.from(latents[k]);
        for (let m = 0; m < total; m++) sums[offsets[m] + k] += column[rows[m]];
    }
    return Array.from({ length: gateCount }, (_, g) =>
        members[g] > 0 ? Array.from({ length: K }, (_, k) => sums[g * K + k] / members[g]) : null);
}
