/**
 * Pure helpers for IsosurfaceViewer's basis (morph) mode: a mean map plus K component
 * maps on one grid, shown as the isosurface of mean + Σ z[k]·component[k], or under
 * symmetry (G operators, latents site-major) of m + Σ_g h_g·(Σ_k z[gK + k]·component[k])
 * (composed in isosurface-basis-worker.js with symmetry-rotate.js).
 *
 * Thresholds are in σ units of the mean map inside the mask (mask > 0.5): the absolute
 * threshold is maskedMean + σ·maskedStd of the mean, fixed for the whole basis. It is
 * never renormalized per latent state, so the same σ means the same density level
 * everywhere in latent space.
 *
 * Used by the main thread (scheduling, keys) and by isosurface-basis-worker.js (composing).
 * No DOM or worker globals.
 */

import { maskedStats, MASK_THRESHOLD } from './map-slices.js';

export { maskedStats, MASK_THRESHOLD };

/** Relative tolerance when comparing voxel sizes of the maps in one basis. */
export const PIXEL_SIZE_TOLERANCE = 1e-4;

/** Whole-box min/max/mean/std (float64 accumulation), as IsosurfaceViewer reports them. */
export function volumeStats(data) {
    let min = Infinity, max = -Infinity, sum = 0, sumSq = 0;
    const n = data.length;
    for (let i = 0; i < n; i++) {
        const v = data[i];
        if (v < min) min = v;
        if (v > max) max = v;
        sum += v;
        sumSq += v * v;
    }
    if (n === 0) return { min: 0, max: 0, mean: 0, std: 0 };
    const mean = sum / n;
    return { min, max, mean, std: Math.sqrt(Math.max(0, sumSq / n - mean * mean)) };
}

/**
 * Throws unless `other` has the same dimensions and voxel size as `reference`.
 * Both are { dims: {x,y,z}, pixelSize: {x,y,z} }.
 */
export function checkSameGrid(reference, other, name = 'map', referenceName = 'mean map') {
    const d = reference.dims, e = other.dims;
    if (d.x !== e.x || d.y !== e.y || d.z !== e.z)
        throw new Error(`${name} is ${e.x}×${e.y}×${e.z} voxels but the ${referenceName} is ${d.x}×${d.y}×${d.z}`);
    for (const axis of ['x', 'y', 'z']) {
        const a = reference.pixelSize[axis], b = other.pixelSize[axis];
        if (!(Math.abs(a - b) <= PIXEL_SIZE_TOLERANCE * Math.max(Math.abs(a), Math.abs(b))))
            throw new Error(`${name} has ${+b.toPrecision(6)} Å voxels along ${axis} but the ${referenceName} has ${+a.toPrecision(6)} Å`);
    }
}

/** Absolute threshold for `sigma` given masked statistics { mean, std } of the mean map. */
export function sigmaToThreshold(sigma, stats) {
    return stats.mean + sigma * stats.std;
}

/** Inverse of sigmaToThreshold (0 for a degenerate std). */
export function thresholdToSigma(threshold, stats) {
    return stats.std > 0 ? (threshold - stats.mean) / stats.std : 0;
}

/**
 * Latent coordinates as a Float64Array of exactly `count` values: missing trailing
 * coordinates are 0. Longer vectors and non-finite values are errors (an explorer passing
 * the wrong vector should fail loudly, not show a wrong map). `what` names the basis'
 * coordinates in the message ('components' for one site, 'latent coordinates (G sites ×
 * K components)' under symmetry).
 */
export function normalizeLatent(z, count, what = 'components') {
    const length = z?.length ?? 0;
    if (length > count) throw new RangeError(`Latent vector has ${length} coordinates but the basis has ${count} ${what}`);
    const out = new Float64Array(count);
    for (let k = 0; k < length; k++) {
        const v = Number(z[k]);
        if (!Number.isFinite(v)) throw new RangeError(`Latent coordinate ${k + 1} is not a finite number`);
        out[k] = v;
    }
    return out;
}

/** Identity of a latent state (exact values), for skipping redundant compositions. */
export function latentKey(z) {
    return Array.prototype.join.call(z, ',');
}

/**
 * out = mean + Σ_k z[k] · components[k], in float32, skipping zero coefficients.
 * Components are applied four at a time so the output is swept ⌈K'/4⌉ times instead of K'.
 *
 * @param {Float32Array} out - may not alias mean or a component
 * @param {Float32Array} mean
 * @param {Float32Array[]} components
 * @param {ArrayLike<number>} z - one coefficient per component (missing = 0)
 * @returns {Float32Array} out
 */
export function composeInto(out, mean, components, z) {
    const n = out.length;
    if (mean.length !== n) throw new RangeError('Output and mean map have different sizes');
    const maps = [], weights = [];
    for (let k = 0; k < components.length; k++) {
        const w = k < z.length ? Number(z[k]) : 0;
        if (w === 0) continue;
        if (components[k].length !== n) throw new RangeError(`Component ${k + 1} has a different size`);
        maps.push(components[k]);
        weights.push(w);
    }
    if (maps.length === 0) {
        out.set(mean);
        return out;
    }
    let src = mean;
    for (let g = 0; g < maps.length; g += 4) {
        const left = maps.length - g;
        const c0 = maps[g], w0 = weights[g];
        if (left >= 4) {
            const c1 = maps[g + 1], c2 = maps[g + 2], c3 = maps[g + 3];
            const w1 = weights[g + 1], w2 = weights[g + 2], w3 = weights[g + 3];
            for (let i = 0; i < n; i++) out[i] = src[i] + w0 * c0[i] + w1 * c1[i] + w2 * c2[i] + w3 * c3[i];
        } else if (left === 3) {
            const c1 = maps[g + 1], c2 = maps[g + 2], w1 = weights[g + 1], w2 = weights[g + 2];
            for (let i = 0; i < n; i++) out[i] = src[i] + w0 * c0[i] + w1 * c1[i] + w2 * c2[i];
        } else if (left === 2) {
            const c1 = maps[g + 1], w1 = weights[g + 1];
            for (let i = 0; i < n; i++) out[i] = src[i] + w0 * c0[i] + w1 * c1[i];
        } else {
            for (let i = 0; i < n; i++) out[i] = src[i] + w0 * c0[i];
        }
        src = out;
    }
    return out;
}

/**
 * Conservative per-block value bounds of mean + Σ z[k]·component[k] from the per-block
 * ranges of each map (buildBlockMinMax of the mean and of every component, computed once
 * per basis). Every composite voxel of a block lies inside its bounds, so marching cubes
 * can skip blocks with them exactly as with the composite's own block min/max; the bounds
 * are only looser. O(blocks × K) instead of a pass over the composite.
 *
 * The bounds are widened by 1e-6 of the block's magnitude to cover float32 rounding of the
 * composite (composeInto rounds once per four components).
 *
 * @param {{minMax: ArrayLike<number>, blocksX, blocksY, blocksZ}} meanBlocks
 * @param {{minMax: ArrayLike<number>}[]} componentBlocks
 * @param {ArrayLike<number>} z
 * @param {Float64Array} [out] - reused when it has the right length
 * @returns {{ minMax: Float64Array, blocksX, blocksY, blocksZ }}
 */
export function composeBlockBounds(meanBlocks, componentBlocks, z, out = null) {
    const m = meanBlocks.minMax;
    const n = m.length;
    const minMax = out && out.length === n ? out : new Float64Array(n);
    const magnitude = new Float64Array(n / 2);
    for (let b = 0, j = 0; b < n; b += 2, j++) {
        minMax[b] = m[b];
        minMax[b + 1] = m[b + 1];
        magnitude[j] = Math.max(Math.abs(m[b]), Math.abs(m[b + 1]));
    }
    for (let k = 0; k < componentBlocks.length; k++) {
        const w = k < z.length ? Number(z[k]) : 0;
        if (w === 0) continue;
        const c = componentBlocks[k].minMax;
        if (c.length !== n) throw new RangeError(`Component ${k + 1} has a different block layout`);
        for (let b = 0, j = 0; b < n; b += 2, j++) {
            const lo = w * c[b], hi = w * c[b + 1];
            if (lo <= hi) { minMax[b] += lo; minMax[b + 1] += hi; }
            else { minMax[b] += hi; minMax[b + 1] += lo; }
            magnitude[j] += Math.max(Math.abs(lo), Math.abs(hi));
        }
    }
    for (let b = 0, j = 0; b < n; b += 2, j++) {
        const margin = 1e-6 * magnitude[j];
        minMax[b] -= margin;
        minMax[b + 1] += margin;
    }
    return { minMax, blocksX: meanBlocks.blocksX, blocksY: meanBlocks.blocksY, blocksZ: meanBlocks.blocksZ };
}

/**
 * Latest-wins request gate: at most one request in flight; while one is, a newer request
 * replaces any queued one, so the last request is always sent eventually and intermediate
 * ones are skipped.
 *
 *   const gate = createLatestWins((seq, payload) => worker.postMessage({ seq, ...payload }));
 *   gate.submit(payload);              // sent now, or queued (replacing the queued one)
 *   const p = gate.settle(msg.seq);    // on every reply: the payload to apply, or null if stale
 *
 * A reply is stale when its seq is not the one in flight (an old or repeated reply), or
 * when the in-flight request was invalidated (for example the basis changed). settle()
 * dispatches the queued request before returning, so the worker computes the next frame
 * while the caller uploads this one. Results of a request that is superseded but not
 * invalidated are still applied: they are newer than anything shown.
 */
export function createLatestWins(send) {
    let nextSeq = 0;
    let inFlight = 0;
    let inFlightPayload = null;
    let inFlightStale = false;
    let queued = null;
    let hasQueued = false;

    function dispatch(payload) {
        inFlight = ++nextSeq;
        inFlightPayload = payload;
        inFlightStale = false;
        send(inFlight, payload);
        return inFlight;
    }

    return {
        /** Send now (returns its seq) or queue, replacing a queued request (returns 0). */
        submit(payload) {
            if (inFlight) {
                queued = payload;
                hasQueued = true;
                return 0;
            }
            return dispatch(payload);
        },
        /** Call for every reply (success or failure). Returns the payload to apply, or null. */
        settle(seq) {
            if (!inFlight || seq !== inFlight) return null;
            const payload = inFlightStale ? null : inFlightPayload;
            inFlight = 0;
            inFlightPayload = null;
            inFlightStale = false;
            if (hasQueued) {
                const next = queued;
                queued = null;
                hasQueued = false;
                dispatch(next);
            }
            return payload;
        },
        /** Drop the queued request and mark the in-flight one stale (its reply is ignored). */
        invalidate() {
            queued = null;
            hasQueued = false;
            if (inFlight) inFlightStale = true;
        },
        /**
         * Forget the in-flight request without a reply (the worker failed), and the queued one: it
         * would be sent by the next reply's settle(), after and over anything submitted since.
         */
        abandon() {
            inFlight = 0;
            inFlightPayload = null;
            inFlightStale = false;
            queued = null;
            hasQueued = false;
        },
        get busy() { return inFlight !== 0; },
        get inFlightSeq() { return inFlight; },
        get hasQueued() { return hasQueued; },
        get queuedPayload() { return queued; }
    };
}
