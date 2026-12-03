/**
 * Beam's deconvolved population density (pca3d_density.npz) for the pca3d explorer.
 *
 * The density is a Gaussian mixture in latent units: weights [M], means [M, D] and
 * covariances [M, D, D]. Its marginal over one or two axes is the mixture of the Gaussians'
 * marginals, so contours and 1D marginal curves are exact and cheap. An axis is a linear
 * functional of the latent (pca3d-layout.js axisFunctional: one latent column, or a site sum
 * Σ_g χ_k(g)·z[g·K + k] / √G), so a marginal's means are F·μ_j and its covariances F·Σ_j·Fᵀ.
 *
 * Under symmetry (G sites) Beam publishes the orbit closure of its J fitted Gaussians: Gaussian
 * i = j·G + w is fitted Gaussian j relabelled by w (orbit_source[i] = j, orbit_permutation[i] =
 * w; weights[i] = fitted_j / G, means[i] = means[j·G][p_w], covariances[i] =
 * covariances[j·G][p_w][:, p_w], bitwise). So only the J representative covariances need to be
 * downloaded; the others are rebuilt by relabelling (bitwise equal to Beam's). The mixture is
 * relabelling-invariant: it describes the population of every site relabelling.
 *
 * Pure apart from loadDensity, which reads the archive through npz-reader (HTTP ranges).
 */

import { openNpz } from './npz-reader.js';
import { axisFunctional, axisKind, relabelIndex } from './pca3d-layout.js';

const LOG_2PI = Math.log(2 * Math.PI);
const BOX_SIGMAS = 6;
/** Covariances above this many bytes are never held in full (contract §4.6). */
export const COVARIANCE_LIMIT_BYTES = 256 * 1024 * 1024;

function fail(message) {
    throw new Error(`pca3d density: ${message}`);
}

function flatten(value, length, what) {
    if (value == null) fail(`${what} is required`);
    let out;
    if (ArrayBuffer.isView(value) && !(value instanceof DataView)) out = Float64Array.from(value, Number);
    else if (Array.isArray(value)) out = Float64Array.from(value.flat(Infinity), Number);
    else fail(`${what} must be an array`);
    if (length != null && out.length !== length) fail(`${what} has ${out.length} values, expected ${length}`);
    for (let i = 0; i < out.length; i++)
        if (!Number.isFinite(out[i])) fail(`${what} holds a non-finite value`);
    return out;
}

function optionalScalar(value) {
    if (value == null) return null;
    const v = ArrayBuffer.isView(value) || Array.isArray(value) ? Number(value[0]) : Number(value);
    return Number.isFinite(v) ? v : null;
}

function optionalVector(value, length) {
    if (value == null) return null;
    const flat = ArrayBuffer.isView(value) ? Float64Array.from(value, Number)
        : Array.isArray(value) ? Float64Array.from(value.flat(Infinity), Number) : null;
    return flat && flat.length === length && flat.every(Number.isFinite) ? flat : null;
}

function optionalIndices(value, length, what) {
    if (value == null) return null;
    const flat = ArrayBuffer.isView(value) ? Array.from(value, Number) : Array.isArray(value) ? value.flat(Infinity).map(Number) : null;
    if (!flat || flat.length !== length || !flat.every(v => Number.isInteger(v) && v >= 0))
        fail(`${what} must hold ${length} non-negative integers`);
    return Int32Array.from(flat);
}

/**
 * Whether orbit_source / orbit_permutation describe Beam's orbit closure of M / G fitted
 * Gaussians: orbitSource[i] = ⌊i/G⌋ and orbitPermutation[i] = i mod G for every i.
 */
export function isOrbitClosure(orbitSource, orbitPermutation, count, G) {
    if (orbitSource == null || orbitPermutation == null || !(G > 1) || count % G !== 0) return false;
    if (orbitSource.length !== count || orbitPermutation.length !== count) return false;
    for (let i = 0; i < count; i++)
        if (Number(orbitSource[i]) !== Math.floor(i / G) || Number(orbitPermutation[i]) !== i % G) return false;
    return true;
}

function relabelTables(layout) {
    const D = layout.dimension, G = layout.sites;
    const tables = new Int32Array(G * D);
    for (let w = 0; w < G; w++) tables.set(relabelIndex(layout, w), w * D);
    return tables;
}

/**
 * The orbit closure's covariances from the J representatives (Gaussian j·G of each orbit):
 * Σ[j·G + w][a][b] = Σ[j·G][p_w[a]][p_w[b]]. → Float64Array(J·G·D·D)
 */
export function expandOrbitCovariances(representatives, layout) {
    const D = layout.dimension, G = layout.sites, DD = D * D;
    const J = representatives.length / DD;
    const tables = relabelTables(layout);
    const out = new Float64Array(J * G * DD);
    for (let j = 0; j < J; j++) {
        for (let w = 0; w < G; w++) {
            const at = (j * G + w) * DD, p = tables.subarray(w * D, (w + 1) * D);
            for (let a = 0; a < D; a++) {
                const row = j * DD + p[a] * D;
                for (let b = 0; b < D; b++) out[at + a * D + b] = representatives[row + p[b]];
            }
        }
    }
    return out;
}

/**
 * A density from plain arrays (tests and the harness): weights [M], means [M][D] or M·D flat,
 * covariances [M][D][D] or M·D·D flat. Weights are renormalized to sum to 1. componentCount (or
 * dimension) is D. Optional: orbitSource / orbitPermutation (M each), particles; instead of
 * covariances, representativeCovariances (J·D·D, Gaussians j·G) and the layout whose relabellings
 * rebuild the others (held, not expanded, when the full set would exceed 256 MiB); skipped
 * ({reason, bytes}) for a density whose covariances were not loaded (no marginals). covarianceLimit
 * (bytes, default 256 MiB) bounds what is held in full.
 * @returns {Pca3DDensity}
 */
export function densityFromArrays({ weights, means, covariances = null, componentCount, dimension, points = null,
    noiseInflationPower = null, populationMean = null, populationCovariance = null, orbitSource = null,
    orbitPermutation = null, particles = null, representativeCovariances = null, layout = null, skipped = null,
    covarianceLimit = COVARIANCE_LIMIT_BYTES }) {
    const w = flatten(weights, null, 'weights');
    const M = w.length;
    if (M < 1) fail('the mixture has no Gaussians');
    let D = componentCount ?? dimension;
    if (D == null) {
        if (Array.isArray(means) && Array.isArray(means[0])) D = means[0].length;
        else if (means != null && means.length != null) D = means.length / M;
    }
    if (!Number.isInteger(D) || D < 1) fail('componentCount must be a positive integer');
    const mu = flatten(means, M * D, 'means');
    let sum = 0;
    for (let j = 0; j < M; j++) {
        if (w[j] < 0) fail('weights must not be negative');
        sum += w[j];
    }
    if (!(sum > 0)) fail('weights must not all be 0');
    for (let j = 0; j < M; j++) w[j] /= sum;
    const source = optionalIndices(orbitSource, M, 'orbitSource');
    const permutation = optionalIndices(orbitPermutation, M, 'orbitPermutation');
    let cov = null, representatives = null;
    if (covariances != null) {
        cov = flatten(covariances, M * D * D, 'covariances');
    } else if (representativeCovariances != null) {
        if (layout == null || layout.dimension !== D || !isOrbitClosure(source, permutation, M, layout.sites))
            fail('representative covariances need the orbit closure layout');
        const reps = flatten(representativeCovariances, (M / layout.sites) * D * D, 'representativeCovariances');
        if (M * D * D * 8 <= covarianceLimit) cov = expandOrbitCovariances(reps, layout);
        else representatives = { covariances: reps, tables: relabelTables(layout), sites: layout.sites };
    } else if (skipped == null) {
        fail('covariances are required');
    }
    let fitted = M;
    if (source !== null) {
        fitted = 0;
        for (let i = 0; i < M; i++) fitted = Math.max(fitted, source[i] + 1);
    }
    return {
        dimension: D,
        componentCount: D,
        count: M,
        weights: w,
        means: mu,
        covariances: cov,
        representatives,
        orbitSource: source,
        orbitPermutation: permutation,
        fittedCount: fitted,
        particles: optionalScalar(particles),
        points: optionalScalar(points),
        noiseInflationPower: optionalScalar(noiseInflationPower),
        populationMean: optionalVector(populationMean, D),
        populationCovariance: optionalVector(populationCovariance, D * D),
        skipped: cov === null && representatives === null ? (skipped ?? { reason: 'covariances were not loaded', bytes: M * D * D * 8 }) : null
    };
}

function meansFollowRelabelling(means, M, D, layout) {
    const G = layout.sites;
    for (let w = 1; w < G; w++) {
        const p = relabelIndex(layout, w);
        for (let j = 0; j < M / G; j++) {
            const rep = j * G * D, at = (j * G + w) * D;
            for (let a = 0; a < D; a++) if (means[at + a] !== means[rep + p[a]]) return false;
        }
    }
    return true;
}

/**
 * Reads pca3d_density.npz: weights, means, orbit_source, orbit_permutation, particles and the
 * scalars in full; covariances as follows. With a layout of G > 1 sites whose dimension is the
 * density's, an orbit closure (isOrbitClosure, means that follow the relabelling rule) and a
 * stored entry, only the J representative covariances (rows j·G) are fetched and the others are
 * rebuilt by relabelling; otherwise all covariances, unless they exceed 256 MiB: then none, and
 * density.skipped says why (no contours).
 * @param {string} url  e.g. data.densityUrl (/api/file/<hash>?v=<stamp>)
 * @param {{signal?, fetchImpl?, layout?, covarianceLimit?}} [options]
 * @returns {Promise<Pca3DDensity>}
 */
export async function loadDensity(url, { signal, fetchImpl, layout = null, covarianceLimit = COVARIANCE_LIMIT_BYTES } = {}) {
    const archive = await openNpz(url, { fetchImpl, signal });
    const read = name => archive.has(name) ? archive.readArray(name, { as: 'float64', signal }) : Promise.resolve(null);
    const [weights, means, orbitSource, orbitPermutation, particles, points, power, populationMean, populationCovariance] =
        await Promise.all([read('weights'), read('means'), read('orbit_source'), read('orbit_permutation'),
            read('particles'), read('points'), read('noise_inflation_power'), read('population_mean'),
            read('population_covariance')]);
    if (!weights || !means || !archive.has('covariances')) fail(`${url} lacks weights, means or covariances`);
    const M = weights.shape[0];
    if (weights.shape.length !== 1 || means.shape.length !== 2 || means.shape[0] !== M)
        fail(`${url}: weights ${JSON.stringify(weights.shape)} and means ${JSON.stringify(means.shape)} disagree`);
    const D = means.shape[1];
    const cs = (await archive.header('covariances', { signal })).shape;
    if (cs.length !== 3 || cs[0] !== M || cs[1] !== D || cs[2] !== D)
        fail(`${url}: covariances ${JSON.stringify(cs)} do not match means ${JSON.stringify(means.shape)}`);
    const orbit = orbitSource?.shape?.length === 1 && orbitPermutation?.shape?.length === 1;
    const common = {
        weights: weights.data, means: means.data, componentCount: D,
        orbitSource: orbit ? orbitSource.data : null, orbitPermutation: orbit ? orbitPermutation.data : null,
        particles: particles?.data ?? null, points: points?.data ?? null, noiseInflationPower: power?.data ?? null,
        populationMean: populationMean?.data?.length === D ? populationMean.data : null,
        populationCovariance: populationCovariance?.data?.length === D * D ? populationCovariance.data : null
    };
    const G = layout?.sites ?? 1;
    if (G > 1 && layout.dimension === D && orbit && isOrbitClosure(orbitSource.data, orbitPermutation.data, M, G)
        && archive.entry('covariances').method === 0 && meansFollowRelabelling(means.data, M, D, layout)) {
        const J = M / G, DD = D * D;
        const parts = await Promise.all(Array.from({ length: J }, (_, j) =>
            archive.readArray('covariances', { as: 'float64', rows: [j * G, j * G + 1], signal })));
        const representativeCovariances = new Float64Array(J * DD);
        parts.forEach((part, j) => representativeCovariances.set(part.data, j * DD));
        return densityFromArrays({ ...common, representativeCovariances, layout, covarianceLimit });
    }
    const bytes = M * D * D * 8;
    if (bytes > covarianceLimit)
        return densityFromArrays({ ...common, skipped: { reason: `its covariances need ${Math.ceil(bytes / 2 ** 20)} MiB`, bytes } });
    const covariances = await archive.readArray('covariances', { as: 'float64', signal });
    return densityFromArrays({ ...common, covariances: covariances.data });
}

// Σ_i[a][b], also for a density holding only its orbit representatives.
function covarianceAt(density, i, a, b) {
    const D = density.dimension;
    if (density.covariances !== null) return density.covariances[i * D * D + a * D + b];
    const r = density.representatives;
    if (r === null) fail(density.skipped?.reason ? `no covariances: ${density.skipped.reason}` : 'no covariances');
    const p = r.tables, at = density.orbitPermutation[i] * D;
    return r.covariances[density.orbitSource[i] * D * D + p[at + a] * D + p[at + b]];
}

// Σ_s Σ_t f.weights[s]·g.weights[t]·Σ_i[f.columns[s]][g.columns[t]] (s outer, t inner).
function quadratic(density, i, f, g) {
    let sum = 0;
    for (let s = 0; s < f.columns.length; s++) {
        const ws = f.weights[s], cs = f.columns[s];
        for (let t = 0; t < g.columns.length; t++) sum += ws * g.weights[t] * covarianceAt(density, i, cs, g.columns[t]);
    }
    return sum;
}

function linear(density, i, f) {
    const D = density.dimension;
    let sum = 0;
    for (let s = 0; s < f.columns.length; s++) sum += f.weights[s] * density.means[i * D + f.columns[s]];
    return sum;
}

function oneHot(column) {
    return { columns: Int32Array.of(column), weights: Float64Array.of(1) };
}

// The functionals of marginal axes: latent columns (no layout, round 2) or a layout's axes.
function functionals(density, axes, layout) {
    if (!Array.isArray(axes) || axes.length < 1 || axes.length > 2) fail('axes must be [i] or [i, j]');
    if (axes.length === 2 && axes[0] === axes[1]) fail('the two axes must differ');
    if (layout == null) {
        for (const a of axes)
            if (!Number.isInteger(a) || a < 0 || a >= density.dimension) fail(`axis ${a} is out of range`);
        return axes.map(oneHot);
    }
    if (layout.dimension !== density.dimension)
        fail(`the density has ${density.dimension} dimensions but the layout ${layout.dimension}`);
    for (const a of axes)
        if (!Number.isInteger(a) || a < 0 || a >= layout.axisCount) fail(`axis ${a} is out of range`);
    return axes.map(a => (axisKind(layout, a).kind === 'site' ? oneHot(a) : axisFunctional(layout, a)));
}

/**
 * The mixture's marginal over axes [i] or [i, j]: latent columns without a layout (round 2), a
 * layout's axes with one (each axis its axisFunctional F: means F·μ_j, covariances F·Σ_j·Fᵀ; the
 * off-diagonal entry is the mean of both orders). Gaussians whose block is not positive definite
 * are dropped (console warning) and the remaining weights renormalized.
 * @returns {Marginal} { dims, axes, count, weights, means, inverse, logNorm, sd, dropped }
 *   inverse: 1D 1/σ²; 2D [a, b, c] of [[a, b], [b, c]] = Σ⁻¹. logNorm = log w − ½ log det(2πΣ).
 */
export function marginal(density, axes, layout = null) {
    const F = functionals(density, axes, layout);
    const d = axes.length, J = density.count;
    const keep = [];
    for (let j = 0; j < J; j++) {
        if (!(density.weights[j] > 0)) continue;
        if (d === 1) {
            const v = quadratic(density, j, F[0], F[0]);
            if (v > 0 && Number.isFinite(v)) keep.push({ j, v });
        } else {
            const a = quadratic(density, j, F[0], F[0]), c = quadratic(density, j, F[1], F[1]);
            const b = 0.5 * (quadratic(density, j, F[0], F[1]) + quadratic(density, j, F[1], F[0]));
            const det = a * c - b * b;
            if (a > 0 && c > 0 && det > 1e-12 * a * c && Number.isFinite(det)) keep.push({ j, a, b, c, det });
        }
    }
    const dropped = J - keep.length;
    if (dropped > 0 && typeof console !== 'undefined')
        console.warn(`pca3d density: dropped ${dropped} Gaussian(s) without a positive-definite marginal over axes ${axes.join(', ')}`);
    const n = keep.length;
    const weights = new Float64Array(n), means = new Float64Array(n * d), inverse = new Float64Array(n * (d === 1 ? 1 : 3));
    const logNorm = new Float64Array(n), sd = new Float64Array(n * d);
    let sum = 0;
    for (const g of keep) sum += density.weights[g.j];
    keep.forEach((g, m) => {
        const w = density.weights[g.j] / sum;
        weights[m] = w;
        for (let r = 0; r < d; r++) means[m * d + r] = linear(density, g.j, F[r]);
        if (d === 1) {
            inverse[m] = 1 / g.v;
            sd[m] = Math.sqrt(g.v);
            logNorm[m] = Math.log(w) - 0.5 * (LOG_2PI + Math.log(g.v));
        } else {
            inverse[3 * m] = g.c / g.det;
            inverse[3 * m + 1] = -g.b / g.det;
            inverse[3 * m + 2] = g.a / g.det;
            sd[2 * m] = Math.sqrt(g.a);
            sd[2 * m + 1] = Math.sqrt(g.c);
            logNorm[m] = Math.log(w) - 0.5 * (2 * LOG_2PI + Math.log(g.det));
        }
    });
    return Object.freeze({ dims: d, axes: Object.freeze([...axes]), count: n, weights, means, inverse, logNorm, sd, dropped });
}

/** f(x[, y]) of a marginal (y is ignored for a 1D marginal). */
export function marginalPdf(m, x, y) {
    let f = 0;
    if (m.dims === 1) {
        for (let j = 0; j < m.count; j++) {
            const dx = x - m.means[j];
            f += Math.exp(m.logNorm[j] - 0.5 * m.inverse[j] * dx * dx);
        }
    } else {
        for (let j = 0; j < m.count; j++) {
            const dx = x - m.means[2 * j], dy = y - m.means[2 * j + 1];
            const q = m.inverse[3 * j] * dx * dx + 2 * m.inverse[3 * j + 1] * dx * dy + m.inverse[3 * j + 2] * dy * dy;
            f += Math.exp(m.logNorm[j] - 0.5 * q);
        }
    }
    return f;
}

/**
 * f on a regular grid: values at xs[i] (nx) × ys[k] (ny), row-major with y outer (out[k·nx + i]).
 * For a 1D marginal ys is ignored and out has nx values.
 */
export function evaluateGrid(m, xs, ys, out) {
    const nx = xs.length, ny = m.dims === 1 ? 1 : ys.length;
    out ??= new Float64Array(nx * ny);
    out.fill(0, 0, nx * ny);
    if (m.dims === 1) {
        for (let j = 0; j < m.count; j++) {
            const mu = m.means[j], ia = m.inverse[j], ln = m.logNorm[j];
            for (let i = 0; i < nx; i++) {
                const dx = xs[i] - mu;
                out[i] += Math.exp(ln - 0.5 * ia * dx * dx);
            }
        }
        return out;
    }
    const dxs = new Float64Array(nx), ax = new Float64Array(nx);
    for (let j = 0; j < m.count; j++) {
        const mx = m.means[2 * j], my = m.means[2 * j + 1];
        const ia = m.inverse[3 * j], ib = m.inverse[3 * j + 1], ic = m.inverse[3 * j + 2], ln = m.logNorm[j];
        for (let i = 0; i < nx; i++) {
            dxs[i] = xs[i] - mx;
            ax[i] = ln - 0.5 * ia * dxs[i] * dxs[i];
        }
        for (let k = 0; k < ny; k++) {
            const dy = ys[k] - my, cy = -0.5 * ic * dy * dy, by = -ib * dy;
            const row = k * nx;
            for (let i = 0; i < nx; i++) {
                const e = ax[i] + cy + by * dxs[i];
                if (e > -745) out[row + i] += Math.exp(e);
            }
        }
    }
    return out;
}

function gridBox(m) {
    const lo = new Float64Array(m.dims).fill(Infinity), hi = new Float64Array(m.dims).fill(-Infinity);
    for (let j = 0; j < m.count; j++)
        for (let r = 0; r < m.dims; r++) {
            const mu = m.means[j * m.dims + r], s = m.sd[j * m.dims + r];
            lo[r] = Math.min(lo[r], mu - BOX_SIGMAS * s);
            hi[r] = Math.max(hi[r], mu + BOX_SIGMAS * s);
        }
    return { lo, hi };
}

function cellCentres(lo, hi, n) {
    const step = (hi - lo) / n;
    return { step, values: Float64Array.from({ length: n }, (_, i) => lo + (i + 0.5) * step) };
}

/**
 * Highest-density levels: for each mass p, the value L such that {f ≥ L} holds mass p.
 * f is evaluated at the centres of a grid × grid box spanning every Gaussian ± 6σ per axis
 * (grid² cells along the axis for a 1D marginal); the level is f at the first cell, in descending order, where
 * the cumulative mass reaches p.
 * @returns {{mass: number, level: number}[]} in the order of masses (level NaN when empty)
 */
export function hpdLevels(m, masses = [0.5, 0.9, 0.99], { grid = 512 } = {}) {
    if (m.count === 0) return masses.map(mass => ({ mass, level: NaN }));
    const { lo, hi } = gridBox(m);
    let values, cell;
    if (m.dims === 1) {
        // As many cells as the 2D grid has, along one axis.
        const gx = cellCentres(lo[0], hi[0], grid * grid);
        values = evaluateGrid(m, gx.values, null);
        cell = gx.step;
    } else {
        const gx = cellCentres(lo[0], hi[0], grid);
        const gy = cellCentres(lo[1], hi[1], grid);
        values = evaluateGrid(m, gx.values, gy.values);
        cell = gx.step * gy.step;
    }
    let total = 0;
    for (let i = 0; i < values.length; i++) total += values[i] * cell;
    const sorted = values.slice().sort();
    const order = masses.map((mass, index) => ({ mass, index })).sort((a, b) => a.mass - b.mass);
    const levels = new Array(masses.length);
    // sorted[at..] has been added to cumulative.
    let cumulative = 0, at = sorted.length;
    for (const { mass, index } of order) {
        if (!(mass > 0 && mass <= 1) || !(total > 0)) { levels[index] = { mass, level: NaN }; continue; }
        while (at > 0 && cumulative / total < mass) cumulative += sorted[--at] * cell;
        levels[index] = { mass, level: sorted[at] };
    }
    return levels;
}

// Marching-squares edges: 0 bottom (v00–v10), 1 right (v10–v11), 2 top (v01–v11), 3 left (v00–v01).
// Cases by bit0 v00, bit1 v10, bit2 v11, bit3 v01 (≥ level); saddles 5 and 10 by the centre value.
const CASE_EDGES = [
    [], [3, 0], [0, 1], [3, 1], [1, 2], null, [0, 2], [3, 2],
    [2, 3], [0, 2], null, [1, 2], [3, 1], [0, 1], [3, 0], []
];

/**
 * Contours of a 2D marginal over the extent, one per level: f at the nodes of a nodes × nodes
 * grid (node x_i = x0 + i·(x1 − x0)/(nodes − 1)), marching squares, linear interpolation on
 * cell edges. Segments are in latent units: [x0, y0, x1, y1, …].
 * @param levels [{mass, level}] (hpdLevels)
 * @returns {{mass, level, segments: Float64Array}[]}
 */
export function contours(m, extent, levels, { nodes = 129 } = {}) {
    if (m.dims !== 2) fail('contours need a 2D marginal');
    const { x0, x1, y0, y1 } = extent;
    const n = Math.max(2, Math.floor(nodes));
    const xs = Float64Array.from({ length: n }, (_, i) => x0 + i * (x1 - x0) / (n - 1));
    const ys = Float64Array.from({ length: n }, (_, i) => y0 + i * (y1 - y0) / (n - 1));
    const f = m.count > 0 && x1 > x0 && y1 > y0 ? evaluateGrid(m, xs, ys) : null;
    return levels.map(({ mass, level }) => {
        if (f === null || !Number.isFinite(level)) return { mass, level, segments: new Float64Array(0) };
        return { mass, level, segments: marchingSquares(f, n, n, xs, ys, level) };
    });
}

/** Line segments of {f = level} on a grid of node values f[k·nx + i] at (xs[i], ys[k]). */
export function marchingSquares(f, nx, ny, xs, ys, level) {
    let out = new Float64Array(1024), used = 0;
    const push = (ax, ay, bx, by) => {
        if (used + 4 > out.length) {
            const grown = new Float64Array(out.length * 2);
            grown.set(out);
            out = grown;
        }
        out[used++] = ax; out[used++] = ay; out[used++] = bx; out[used++] = by;
    };
    const point = new Float64Array(8); // per edge: x, y
    for (let k = 0; k + 1 < ny; k++) {
        for (let i = 0; i + 1 < nx; i++) {
            const v00 = f[k * nx + i], v10 = f[k * nx + i + 1], v11 = f[(k + 1) * nx + i + 1], v01 = f[(k + 1) * nx + i];
            const index = (v00 >= level ? 1 : 0) | (v10 >= level ? 2 : 0) | (v11 >= level ? 4 : 0) | (v01 >= level ? 8 : 0);
            if (index === 0 || index === 15) continue;
            const xa = xs[i], xb = xs[i + 1], ya = ys[k], yb = ys[k + 1];
            const lerp = (a, b, va, vb) => a + (b - a) * ((level - va) / (vb - va));
            // Only the crossed edges are read.
            const edge = e => {
                switch (e) {
                    case 0: point[0] = lerp(xa, xb, v00, v10); point[1] = ya; return 0;
                    case 1: point[2] = xb; point[3] = lerp(ya, yb, v10, v11); return 2;
                    case 2: point[4] = lerp(xa, xb, v01, v11); point[5] = yb; return 4;
                    default: point[6] = xa; point[7] = lerp(ya, yb, v00, v01); return 6;
                }
            };
            const segment = (ea, eb) => {
                const a = edge(ea), b = edge(eb);
                push(point[a], point[a + 1], point[b], point[b + 1]);
            };
            const pair = CASE_EDGES[index];
            if (pair !== null) {
                segment(pair[0], pair[1]);
                continue;
            }
            const centreHigh = 0.25 * (v00 + v10 + v11 + v01) >= level;
            if (index === 5) {
                // v00 and v11 high.
                if (centreHigh) { segment(0, 1); segment(2, 3); } else { segment(3, 0); segment(1, 2); }
            } else {
                // 10: v10 and v01 high.
                if (centreHigh) { segment(3, 0); segment(1, 2); } else { segment(0, 1); segment(2, 3); }
            }
        }
    }
    return out.slice(0, used);
}

/** Per-column sd of the mixture: sqrt(Σ w_j(Σ_j,kk + μ_jk²) − (Σ w_j μ_jk)²). */
export function marginalSd(density) {
    const D = density.dimension, out = new Float64Array(D);
    for (let k = 0; k < D; k++) out[k] = sdOf(density, oneHot(k));
    return out;
}

function sdOf(density, f) {
    let second = 0, first = 0;
    for (let j = 0; j < density.count; j++) {
        const w = density.weights[j], mu = linear(density, j, f);
        second += w * (quadratic(density, j, f, f) + mu * mu);
        first += w * mu;
    }
    return Math.sqrt(Math.max(0, second - first * first));
}

/**
 * The sd of the mixture along axis a of a layout (its axisFunctional F): sqrt(Σ w_j(F·Σ_j·Fᵀ +
 * (F·μ_j)²) − (Σ w_j F·μ_j)²). Without a layout, a latent column (marginalSd[a]).
 */
export function axisSd(density, layout, a) {
    return sdOf(density, functionals(density, [a], layout)[0]);
}

/**
 * The mixture's Gaussians grouped by the fitted Gaussian they come from (orbit_source), in order:
 * [{ source, members: number[] (Gaussian indices), weight (their summed weight) }]. Without
 * orbit information every Gaussian is its own group. For the legend "Contours: population,
 * deconvolved ({J} fitted × {G} relabellings)".
 */
export function orbitGroups(density) {
    const groups = new Map();
    for (let i = 0; i < density.count; i++) {
        const source = density.orbitSource ? density.orbitSource[i] : i;
        let group = groups.get(source);
        if (!group) groups.set(source, group = { source, members: [], weight: 0 });
        group.members.push(i);
        group.weight += density.weights[i];
    }
    return [...groups.values()];
}
