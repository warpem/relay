/**
 * Greyscale orthoslices of Float32 volumes (mean and component maps, composites).
 *
 * Two value mappings, both grey only (R = G = B):
 *   - 'unsigned' (densities such as a mean map): black at window[0], white at window[1].
 *   - 'signed' (component maps): 0 is mid-grey (128) and the window is symmetric
 *     about 0, so equal positive and negative values are equally far from grey.
 *
 * Slice orientation matches IsosurfaceViewer's 2D modes: 'xy' shows x across and y up,
 * 'xz' shows x across and z up, 'yz' shows y across and z up. Row 0 of a slice holds the
 * lowest v coordinate and is drawn at the bottom of the canvas.
 *
 * Nothing here needs the DOM except renderSlice/renderOrthoSlices, which draw into a
 * canvas (or OffscreenCanvas) through its 2D context.
 */

/** n = axis normal to the slice, h/v = in-plane axes shown horizontally/vertically. */
export const SLICE_AXES = Object.freeze({
    xy: Object.freeze({ n: 'z', h: 'x', v: 'y' }),
    xz: Object.freeze({ n: 'y', h: 'x', v: 'z' }),
    yz: Object.freeze({ n: 'x', h: 'y', v: 'z' })
});

export const MASK_THRESHOLD = 0.5;
export const DEFAULT_SD = 3;
export const MID_GREY = 128;

function axesOf(axis) {
    const axes = SLICE_AXES[axis];
    if (!axes) throw new RangeError(`Unknown slice axis '${axis}' (expected xy, xz or yz)`);
    return axes;
}

/** The central slice index along the axis normal to `axis` (n / 2, rounded down). */
export function centralIndex(dims, axis) {
    return Math.floor(dims[axesOf(axis).n] / 2);
}

/**
 * Copy one orthogonal slice out of a volume stored x fastest, then y, then z.
 *
 * @param {Float32Array} volume
 * @param {{x:number,y:number,z:number}} dims
 * @param {'xy'|'xz'|'yz'} axis
 * @param {number|null} [index] - slice index along the normal axis; null/undefined = central
 * @returns {{ data: Float32Array, width: number, height: number, axis: string, index: number }}
 */
export function extractSlice(volume, dims, axis, index = null) {
    const axes = axesOf(axis);
    const n = dims[axes.n];
    const k = index == null ? Math.floor(n / 2) : index;
    if (!Number.isInteger(k) || k < 0 || k >= n)
        throw new RangeError(`Slice index ${index} is outside 0..${n - 1}`);
    if (volume.length < dims.x * dims.y * dims.z)
        throw new RangeError('Volume is smaller than its dimensions');

    const nx = dims.x, ny = dims.y, sliceStride = nx * ny;
    const width = dims[axes.h], height = dims[axes.v];
    const data = new Float32Array(width * height);
    if (axis === 'xy') {
        data.set(volume.subarray(k * sliceStride, (k + 1) * sliceStride));
    } else if (axis === 'xz') {
        for (let z = 0; z < height; z++) {
            const src = z * sliceStride + k * nx;
            data.set(volume.subarray(src, src + nx), z * nx);
        }
    } else {
        let o = 0;
        for (let z = 0; z < height; z++)
            for (let y = 0; y < width; y++)
                data[o++] = volume[z * sliceStride + y * nx + k];
    }
    return { data, width, height, axis, index: k };
}

/**
 * Value statistics over the voxels where mask > maskThreshold (all voxels without a mask).
 * Accumulates in float64. rms is about zero; std is about the mean.
 *
 * @returns {{ mean: number, std: number, rms: number, min: number, max: number, count: number }}
 */
export function maskedStats(values, mask = null, maskThreshold = MASK_THRESHOLD) {
    if (mask && mask.length !== values.length)
        throw new RangeError('Mask and map have different sizes');
    let count = 0, sum = 0, sumSq = 0, min = Infinity, max = -Infinity;
    const n = values.length;
    for (let i = 0; i < n; i++) {
        if (mask && !(mask[i] > maskThreshold)) continue;
        const v = values[i];
        count++;
        sum += v;
        sumSq += v * v;
        if (v < min) min = v;
        if (v > max) max = v;
    }
    if (count === 0) return { mean: 0, std: 0, rms: 0, min: 0, max: 0, count: 0 };
    const mean = sum / count;
    const variance = Math.max(0, sumSq / count - mean * mean);
    return { mean, std: Math.sqrt(variance), rms: Math.sqrt(sumSq / count), min, max, count };
}

/** Symmetric window [-c, c] with c = sd × rms (about zero) of the map, for signed maps. */
export function signedWindow(stats, sd = DEFAULT_SD) {
    let c = sd * stats.rms;
    if (!(c > 0)) c = Math.max(Math.abs(stats.min), Math.abs(stats.max));
    if (!(c > 0)) c = 1;
    return [-c, c];
}

/** [mean - sd × std, mean + sd × std], clipped to the map's range, for unsigned maps. */
export function unsignedWindow(stats, sd = DEFAULT_SD) {
    let lo = Math.max(stats.min, stats.mean - sd * stats.std);
    let hi = Math.min(stats.max, stats.mean + sd * stats.std);
    if (!(hi > lo)) { lo = stats.min; hi = stats.max; }
    if (!(hi > lo)) { lo = stats.mean - 1; hi = stats.mean + 1; }
    return [lo, hi];
}

/**
 * The window a mode actually uses. Signed mode always centres on 0: an asymmetric
 * window is widened to [-c, c] with c = max(|lo|, |hi|).
 */
export function effectiveWindow(mode, window) {
    const [lo, hi] = window;
    if (mode === 'signed') {
        const c = Math.max(Math.abs(lo), Math.abs(hi)) || 1;
        return [-c, c];
    }
    if (mode !== 'unsigned') throw new RangeError(`Unknown slice mode '${mode}' (expected signed or unsigned)`);
    return hi > lo ? [lo, hi] : [lo - 0.5, lo + 0.5];
}

/** Grey level 0..255 of `value` in [lo, hi] (clamped). 0 maps to 128 in a symmetric window. */
export function greyLevel(value, lo, hi) {
    const t = (value - lo) / (hi - lo);
    if (!(t > 0)) return 0; // also NaN
    if (t >= 1) return 255;
    return Math.round(t * 255);
}

/**
 * RGBA pixels (R = G = B, A = 255) of a slice, row 0 of the slice at the bottom.
 *
 * @param {{ data: Float32Array, width: number, height: number }} slice
 * @param {{ mode?: 'signed'|'unsigned', window: [number, number] }} options
 * @param {Uint8ClampedArray} [out] - width × height × 4 bytes to reuse
 */
export function sliceToRGBA(slice, { mode = 'unsigned', window }, out = null) {
    const { data, width, height } = slice;
    const [lo, hi] = effectiveWindow(mode, window);
    const rgba = out ?? new Uint8ClampedArray(width * height * 4);
    if (rgba.length < width * height * 4) throw new RangeError('Output buffer is too small');
    const span = hi - lo;
    for (let row = 0; row < height; row++) {
        const src = row * width;
        let dst = (height - 1 - row) * width * 4;
        for (let col = 0; col < width; col++, dst += 4) {
            // Same arithmetic as greyLevel (divide first, so 0 in [-c, c] is exactly 0.5 → 128)
            const t = (data[src + col] - lo) / span;
            const g = t > 0 ? (t >= 1 ? 255 : Math.round(t * 255)) : 0;
            rgba[dst] = g; rgba[dst + 1] = g; rgba[dst + 2] = g; rgba[dst + 3] = 255;
        }
    }
    return rgba;
}

/**
 * Default window for a slice: from `stats` (preferably masked statistics of the whole
 * volume, so all slices of one map share contrast), else from the slice itself.
 */
export function defaultWindow(mode, stats, sd = DEFAULT_SD) {
    return mode === 'signed' ? signedWindow(stats, sd) : unsignedWindow(stats, sd);
}

/**
 * Draw a slice into a canvas at one canvas pixel per voxel (scale it with CSS, ideally
 * with `image-rendering: pixelated`). Returns the window used.
 *
 * @param {HTMLCanvasElement|OffscreenCanvas} canvas
 * @param {{ data: Float32Array, width: number, height: number }} slice
 * @param {{ mode?: 'signed'|'unsigned', window?: [number, number], stats?: object, sd?: number }} [options]
 */
export function renderSlice(canvas, slice, options = {}) {
    const mode = options.mode ?? 'unsigned';
    const window = effectiveWindow(mode,
        options.window ?? defaultWindow(mode, options.stats ?? maskedStats(slice.data), options.sd ?? DEFAULT_SD));
    if (canvas.width !== slice.width) canvas.width = slice.width;
    if (canvas.height !== slice.height) canvas.height = slice.height;
    const ctx = canvas.getContext('2d');
    const image = ctx.createImageData(slice.width, slice.height);
    sliceToRGBA(slice, { mode, window }, image.data);
    ctx.putImageData(image, 0, 0);
    return window;
}

/**
 * Draw central (or chosen) XY/XZ/YZ slices of one volume with one shared window.
 *
 * @param {{ xy?: HTMLCanvasElement, xz?: HTMLCanvasElement, yz?: HTMLCanvasElement }} canvases
 * @param {Float32Array} volume
 * @param {{x:number,y:number,z:number}} dims
 * @param {object} [options]
 * @param {'signed'|'unsigned'} [options.mode='unsigned']
 * @param {[number, number]} [options.window] - explicit window (signed mode keeps it symmetric)
 * @param {Float32Array} [options.mask] - statistics come from voxels with mask > 0.5
 * @param {object} [options.stats] - precomputed maskedStats of the volume
 * @param {number} [options.sd=3] - default window half-width in standard deviations
 * @param {{ xy?: number, xz?: number, yz?: number }} [options.indices] - slice indices (default central)
 * @returns {{ window: [number, number], stats: object }}
 */
export function renderOrthoSlices(canvases, volume, dims, options = {}) {
    const mode = options.mode ?? 'unsigned';
    const stats = options.stats ?? maskedStats(volume, options.mask ?? null);
    const window = effectiveWindow(mode, options.window ?? defaultWindow(mode, stats, options.sd ?? DEFAULT_SD));
    for (const axis of Object.keys(SLICE_AXES)) {
        const canvas = canvases[axis];
        if (!canvas) continue;
        renderSlice(canvas, extractSlice(volume, dims, axis, options.indices?.[axis] ?? null), { mode, window });
    }
    return { window, stats };
}
