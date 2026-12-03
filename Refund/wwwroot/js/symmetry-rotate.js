/**
 * Symmetry rotation of maps for Beam pca3d's generator closure. Plain ES module, no DOM: usable from a page, a worker
 * or node.
 *
 * Convention (checked bit for bit against Beam's Closure.rotate for signed permutations):
 *   maps are flat [z][y][x] arrays, index (iz * N + iy) * N + ix; c = floor(N / 2);
 *   (h·V)(x) = V(h x) about voxel c: for output voxel (iz, iy, ix) take the (x, y, z) vector
 *   p = (ix - c, iy - c, iz - c), q = h p + c, and read V[q_z, q_y, q_x].
 *   h is a 3x3 nested array [[h00, h01, h02], [h10, ...], ...] acting on (x, y, z) column vectors: exactly the
 *   `operators` of pca3d_embedding.npz / summary.json `symmetry.operators`.
 *   Composition is reversed: rotate(rotate(V, hg), hw) = rotate(V, hg · hw).
 *
 * Structure at latent z (site-major, column g*K + k = generator k at site g), amplitude aside:
 *   m + Σ_g Σ_k z[gK + k] · (h_g·V_k)  =  m + Σ_g h_g·(Σ_k z[gK + k] V_k)
 * composeStructure uses the right-hand form: one rotation per site that has a nonzero coefficient, none for the
 * identity site, no rotated copies kept in memory.
 *
 * Exactness: operators whose entries are 0/±1 (C1, C2, C4, D1, D2, D4, O in Beam's convention, and the signed
 * permutations inside other groups) are exact voxel permutations with indices modulo N, identical to Beam. All other
 * operators (C3, C5+, D3, D5+, T, I) fall back to real-space trilinear interpolation reading zero outside the box,
 * which is NOT what Beam uses (Beam interpolates in Fourier space); trilinear attenuates high frequencies slightly and
 * is meant for display and reference maps only.
 */

import { isSignedPermutation, PERMUTATION_TOLERANCE } from './pca3d-layout.js';

export { isSignedPermutation, PERMUTATION_TOLERANCE };

function entry(h, i, j) {
    return Number(h[i][j]);
}

/** True when the operator is the identity to tol. */
export function isIdentity(h, tol = PERMUTATION_TOLERANCE) {
    for (let i = 0; i < 3; i++) {
        for (let j = 0; j < 3; j++) {
            if (Math.abs(entry(h, i, j) - (i === j ? 1 : 0)) > tol) return false;
        }
    }
    return true;
}

/**
 * Precompute how operator h resamples an N^3 grid.
 *
 * @param {number[][]} h - 3x3, acts on (x, y, z)
 * @param {number} n - box size N
 * @param {{interpolation?: 'auto'|'trilinear', periodic?: boolean}} [options]
 *   interpolation 'trilinear' forces the fallback even for signed permutations (testing);
 *   periodic (default false) makes trilinear reads wrap around the box instead of reading zero outside it (the
 *   wrap makes the box corners read the opposite faces). Signed permutations always wrap, as Beam does.
 * @returns {object} plan for gatherAdd / rotateVolume: { kind: 'identity' | 'permutation' | 'trilinear', n, ... }
 */
export function prepareOperator(h, n, options = {}) {
    const { interpolation = 'auto', periodic = false } = options;
    if (!Number.isInteger(n) || n < 1) throw new RangeError('box size must be a positive integer');
    const c = Math.floor(n / 2);
    const m = [0, 1, 2].map((i) => [0, 1, 2].map((j) => entry(h, i, j)));
    for (const row of m) for (const v of row) if (!Number.isFinite(v)) throw new RangeError('operator entries must be finite');
    if (interpolation !== 'trilinear' && isIdentity(m)) return { kind: 'identity', n };
    if (interpolation !== 'trilinear' && isSignedPermutation(m)) {
        // Row i of h has one nonzero, at column j = from[i], with sign s[i]: q_i = s p_j + c.
        // The flat source index is sum over output axes j of a table indexed by that axis.
        const strides = [1, n, n * n]; // source x, y, z
        const tables = [new Int32Array(n), new Int32Array(n), new Int32Array(n)]; // by output axis x, y, z
        for (let i = 0; i < 3; i++) {
            let j = 0;
            while (Math.abs(m[i][j]) <= PERMUTATION_TOLERANCE) j++;
            const s = m[i][j] > 0 ? 1 : -1;
            const table = tables[j];
            for (let t = 0; t < n; t++) {
                let q = (s * (t - c) + c) % n;
                if (q < 0) q += n;
                table[t] = q * strides[i];
            }
        }
        return { kind: 'permutation', n, tx: tables[0], ty: tables[1], tz: tables[2] };
    }
    return { kind: 'trilinear', n, c, m, periodic };
}

/** prepareOperator for every operator of a group ([G][3][3]). */
export function prepareOperators(operators, n, options = {}) {
    return Array.from(operators, (h) => prepareOperator(h, n, options));
}

function planOf(h, n, options) {
    return h && typeof h === 'object' && typeof h.kind === 'string' ? h : prepareOperator(h, n, options);
}

/**
 * out += scale · (h·src), in place. out and src may not alias.
 *
 * @param {Float32Array|Float64Array} out
 * @param {Float32Array|Float64Array} src
 * @param {object} plan - from prepareOperator
 * @param {number} [scale]
 */
export function gatherAdd(out, src, plan, scale = 1) {
    return gather(out, src, plan, scale, false);
}

// out (+)= scale · (h·src). assign writes instead of adding, so an exact gather copies every value bit for bit (an add
// to zero would turn −0 into +0).
function gather(out, src, plan, scale, assign) {
    const n = plan.n;
    const nn = n * n;
    if (src.length !== nn * n || out.length !== nn * n) throw new RangeError('maps must hold N^3 voxels');
    if (out === src) throw new RangeError('out may not alias src');
    if (plan.kind === 'identity') {
        if (assign) out.set(src);
        else if (scale === 1) for (let i = 0; i < src.length; i++) out[i] += src[i];
        else for (let i = 0; i < src.length; i++) out[i] += scale * src[i];
        return out;
    }
    if (plan.kind === 'permutation') {
        const { tx, ty, tz } = plan;
        let o = 0;
        for (let iz = 0; iz < n; iz++) {
            const bz = tz[iz];
            for (let iy = 0; iy < n; iy++) {
                const b = bz + ty[iy];
                if (assign) for (let ix = 0; ix < n; ix++, o++) out[o] = src[b + tx[ix]];
                else if (scale === 1) for (let ix = 0; ix < n; ix++, o++) out[o] += src[b + tx[ix]];
                else for (let ix = 0; ix < n; ix++, o++) out[o] += scale * src[b + tx[ix]];
            }
        }
        return out;
    }
    // Trilinear: q = h p + c, p = (ix - c, iy - c, iz - c); along a row only ix changes.
    const { c, m, periodic } = plan;
    const h00 = m[0][0], h01 = m[0][1], h02 = m[0][2];
    const h10 = m[1][0], h11 = m[1][1], h12 = m[1][2];
    const h20 = m[2][0], h21 = m[2][1], h22 = m[2][2];
    const at = (z, y, x) =>
        x < 0 || y < 0 || z < 0 || x >= n || y >= n || z >= n ? 0 : src[(z * n + y) * n + x];
    let o = 0;
    for (let iz = 0; iz < n; iz++) {
        const pz = iz - c;
        for (let iy = 0; iy < n; iy++) {
            const py = iy - c;
            const bx = h01 * py + h02 * pz + c;
            const by = h11 * py + h12 * pz + c;
            const bz = h21 * py + h22 * pz + c;
            for (let ix = 0; ix < n; ix++, o++) {
                const px = ix - c;
                const qx = h00 * px + bx, qy = h10 * px + by, qz = h20 * px + bz;
                const fx = Math.floor(qx), fy = Math.floor(qy), fz = Math.floor(qz);
                const tx = qx - fx, ty = qy - fy, tz = qz - fz;
                let x0 = fx, y0 = fy, z0 = fz, x1 = fx + 1, y1 = fy + 1, z1 = fz + 1;
                let value;
                if (periodic) {
                    x0 = ((x0 % n) + n) % n; y0 = ((y0 % n) + n) % n; z0 = ((z0 % n) + n) % n;
                    x1 = x0 + 1 === n ? 0 : x0 + 1; y1 = y0 + 1 === n ? 0 : y0 + 1; z1 = z0 + 1 === n ? 0 : z0 + 1;
                    const r00 = (z0 * n + y0) * n, r01 = (z0 * n + y1) * n, r10 = (z1 * n + y0) * n, r11 = (z1 * n + y1) * n;
                    const c00 = src[r00 + x0] + tx * (src[r00 + x1] - src[r00 + x0]);
                    const c01 = src[r01 + x0] + tx * (src[r01 + x1] - src[r01 + x0]);
                    const c10 = src[r10 + x0] + tx * (src[r10 + x1] - src[r10 + x0]);
                    const c11 = src[r11 + x0] + tx * (src[r11 + x1] - src[r11 + x0]);
                    const c0 = c00 + ty * (c01 - c00), c1 = c10 + ty * (c11 - c10);
                    value = c0 + tz * (c1 - c0);
                } else if (x0 >= 0 && y0 >= 0 && z0 >= 0 && x1 < n && y1 < n && z1 < n) {
                    // Every neighbour inside the box: the same arithmetic as the bounds-checked path below.
                    const r00 = (z0 * n + y0) * n, r01 = (z0 * n + y1) * n, r10 = (z1 * n + y0) * n, r11 = (z1 * n + y1) * n;
                    const c00 = src[r00 + x0] + tx * (src[r00 + x1] - src[r00 + x0]);
                    const c01 = src[r01 + x0] + tx * (src[r01 + x1] - src[r01 + x0]);
                    const c10 = src[r10 + x0] + tx * (src[r10 + x1] - src[r10 + x0]);
                    const c11 = src[r11 + x0] + tx * (src[r11 + x1] - src[r11 + x0]);
                    const c0 = c00 + ty * (c01 - c00), c1 = c10 + ty * (c11 - c10);
                    value = c0 + tz * (c1 - c0);
                } else {
                    const c00 = at(z0, y0, x0) + tx * (at(z0, y0, x1) - at(z0, y0, x0));
                    const c01 = at(z0, y1, x0) + tx * (at(z0, y1, x1) - at(z0, y1, x0));
                    const c10 = at(z1, y0, x0) + tx * (at(z1, y0, x1) - at(z1, y0, x0));
                    const c11 = at(z1, y1, x0) + tx * (at(z1, y1, x1) - at(z1, y1, x0));
                    const c0 = c00 + ty * (c01 - c00), c1 = c10 + ty * (c11 - c10);
                    value = c0 + tz * (c1 - c0);
                }
                if (assign) out[o] = value;
                else out[o] += scale * value;
            }
        }
    }
    return out;
}

/**
 * h·V as a new array (same type as V unless out is given, which is overwritten). Exact operators copy every value bit for
 * bit, signed zeros included.
 *
 * @param {Float32Array|Float64Array} volume - N^3, [z][y][x]
 * @param {number} n
 * @param {number[][]|object} h - operator or a prepared plan
 * @param {{out?: Float32Array|Float64Array, interpolation?: string, periodic?: boolean}} [options]
 */
export function rotateVolume(volume, n, h, options = {}) {
    const plan = planOf(h, n, options);
    const out = options.out ?? new volume.constructor(volume.length);
    return gather(out, volume, plan, 1, true);
}

/**
 * out += Σ_g h_g·(Σ_k z[gK + k] V_k): one rotation per site with a nonzero coefficient.
 * Linear in z, so a latent change dz can be applied incrementally: addSites(out, ..., dz).
 *
 * @param {Float32Array|Float64Array} out
 * @param {(Float32Array|Float64Array)[]} generators - K maps
 * @param {object[]} plans - prepareOperators(operators, N), G entries
 * @param {ArrayLike<number>} z - G*K coefficients, site-major
 * @param {Float32Array|Float64Array|(Float32Array|Float64Array)[]} [scratch] - N^3 work buffer (allocated when
 *   missing), or two: then consecutive non-identity sites with the same nonzero generators share each sweep over the
 *   generator maps (half the map reads; every work map and the result are bitwise the same as with one buffer).
 */
export function addSites(out, generators, plans, z, scratch = null) {
    const k = generators.length;
    const g = plans.length;
    if (z.length !== g * k) throw new RangeError(`latent has ${z.length} values, expected G*K = ${g * k}`);
    const size = out.length;
    for (const v of generators) if (v.length !== size) throw new RangeError('generator maps differ in size');
    const works = (Array.isArray(scratch) ? scratch : [scratch]).map((w) => (w && w.length === size ? w : null));
    const workAt = (i) => (works[i] ??= new out.constructor(size));
    const terms = (site) => {
        const maps = [], weights = [], index = [];
        for (let j = 0; j < k; j++) {
            const w = Number(z[site * k + j]);
            if (w !== 0) { maps.push(generators[j]); weights.push(w); index.push(j); }
        }
        return { maps, weights, index };
    };
    let next = g > 0 ? terms(0) : null;
    for (let site = 0; site < g; site++) {
        const { maps, weights, index } = next;
        next = site + 1 < g ? terms(site + 1) : null;
        if (maps.length === 0) continue;
        if (plans[site].kind === 'identity') {
            sumInto(out, maps, weights, true);
            continue;
        }
        if (works.length > 1 && next && plans[site + 1].kind !== 'identity' && sameIndex(index, next.index)) {
            const a = workAt(0), b = workAt(1);
            sumPair(a, b, maps, weights, next.weights);
            gatherAdd(out, a, plans[site], 1);
            gatherAdd(out, b, plans[site + 1], 1);
            site++;
            next = site + 1 < g ? terms(site + 1) : null;
            continue;
        }
        const work = workAt(0);
        sumInto(work, maps, weights, false);
        gatherAdd(out, work, plans[site], 1);
    }
    return out;
}

function sameIndex(a, b) {
    if (a.length !== b.length) return false;
    for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
    return true;
}

/**
 * da = Σ wa_j maps_j and db = Σ wb_j maps_j in the same sweeps (each map read once for both), with exactly sumInto's
 * grouping and arithmetic, so da and db equal two sumInto calls bit for bit.
 */
function sumPair(da, db, maps, wa, wb) {
    const n = da.length;
    let first = true;
    for (let a = 0; a < maps.length; a += 4) {
        const left = maps.length - a;
        const m0 = maps[a], a0 = wa[a], b0 = wb[a];
        if (left >= 4) {
            const m1 = maps[a + 1], m2 = maps[a + 2], m3 = maps[a + 3];
            const a1 = wa[a + 1], a2 = wa[a + 2], a3 = wa[a + 3], b1 = wb[a + 1], b2 = wb[a + 2], b3 = wb[a + 3];
            if (first) {
                for (let i = 0; i < n; i++) {
                    const v0 = m0[i], v1 = m1[i], v2 = m2[i], v3 = m3[i];
                    da[i] = a0 * v0 + a1 * v1 + a2 * v2 + a3 * v3;
                    db[i] = b0 * v0 + b1 * v1 + b2 * v2 + b3 * v3;
                }
            } else {
                for (let i = 0; i < n; i++) {
                    const v0 = m0[i], v1 = m1[i], v2 = m2[i], v3 = m3[i];
                    da[i] += a0 * v0 + a1 * v1 + a2 * v2 + a3 * v3;
                    db[i] += b0 * v0 + b1 * v1 + b2 * v2 + b3 * v3;
                }
            }
        } else if (left === 3) {
            const m1 = maps[a + 1], m2 = maps[a + 2], a1 = wa[a + 1], a2 = wa[a + 2], b1 = wb[a + 1], b2 = wb[a + 2];
            if (first) {
                for (let i = 0; i < n; i++) {
                    const v0 = m0[i], v1 = m1[i], v2 = m2[i];
                    da[i] = a0 * v0 + a1 * v1 + a2 * v2;
                    db[i] = b0 * v0 + b1 * v1 + b2 * v2;
                }
            } else {
                for (let i = 0; i < n; i++) {
                    const v0 = m0[i], v1 = m1[i], v2 = m2[i];
                    da[i] += a0 * v0 + a1 * v1 + a2 * v2;
                    db[i] += b0 * v0 + b1 * v1 + b2 * v2;
                }
            }
        } else if (left === 2) {
            const m1 = maps[a + 1], a1 = wa[a + 1], b1 = wb[a + 1];
            if (first) for (let i = 0; i < n; i++) { const v0 = m0[i], v1 = m1[i]; da[i] = a0 * v0 + a1 * v1; db[i] = b0 * v0 + b1 * v1; }
            else for (let i = 0; i < n; i++) { const v0 = m0[i], v1 = m1[i]; da[i] += a0 * v0 + a1 * v1; db[i] += b0 * v0 + b1 * v1; }
        } else {
            if (first) for (let i = 0; i < n; i++) { const v0 = m0[i]; da[i] = a0 * v0; db[i] = b0 * v0; }
            else for (let i = 0; i < n; i++) { const v0 = m0[i]; da[i] += a0 * v0; db[i] += b0 * v0; }
        }
        first = false;
    }
}

/** dst (+)= Σ w_j maps_j, four maps per sweep. */
function sumInto(dst, maps, weights, accumulate) {
    const n = dst.length;
    let first = !accumulate;
    for (let a = 0; a < maps.length; a += 4) {
        const left = maps.length - a;
        const m0 = maps[a], w0 = weights[a];
        if (left >= 4) {
            const m1 = maps[a + 1], m2 = maps[a + 2], m3 = maps[a + 3];
            const w1 = weights[a + 1], w2 = weights[a + 2], w3 = weights[a + 3];
            if (first) for (let i = 0; i < n; i++) dst[i] = w0 * m0[i] + w1 * m1[i] + w2 * m2[i] + w3 * m3[i];
            else for (let i = 0; i < n; i++) dst[i] += w0 * m0[i] + w1 * m1[i] + w2 * m2[i] + w3 * m3[i];
        } else if (left === 3) {
            const m1 = maps[a + 1], m2 = maps[a + 2], w1 = weights[a + 1], w2 = weights[a + 2];
            if (first) for (let i = 0; i < n; i++) dst[i] = w0 * m0[i] + w1 * m1[i] + w2 * m2[i];
            else for (let i = 0; i < n; i++) dst[i] += w0 * m0[i] + w1 * m1[i] + w2 * m2[i];
        } else if (left === 2) {
            const m1 = maps[a + 1], w1 = weights[a + 1];
            if (first) for (let i = 0; i < n; i++) dst[i] = w0 * m0[i] + w1 * m1[i];
            else for (let i = 0; i < n; i++) dst[i] += w0 * m0[i] + w1 * m1[i];
        } else {
            if (first) for (let i = 0; i < n; i++) dst[i] = w0 * m0[i];
            else for (let i = 0; i < n; i++) dst[i] += w0 * m0[i];
        }
        first = false;
    }
}

/**
 * m + Σ_g Σ_k z[gK + k] (h_g·V_k), computed as m + Σ_g h_g·(Σ_k z[gK + k] V_k).
 *
 * @param {Float32Array|Float64Array} mean - symmetric mean map, N^3
 * @param {(Float32Array|Float64Array)[]} generators - K generator maps
 * @param {number} n - box size
 * @param {number[][][]|object[]} operators - G operators (identity first) or their plans
 * @param {ArrayLike<number>} z - G*K latent, site-major
 * @param {{out?: Float32Array|Float64Array, scratch?: Float32Array|Float64Array|(Float32Array|Float64Array)[],
 *          interpolation?: string, periodic?: boolean}} [options]
 *   out: result buffer (default: new array of mean's type; pass a Float64Array for float64);
 *   scratch: one or two N³ work maps (see addSites); prepared plans (prepareOperators) avoid rebuilding the tables on
 *   every call.
 */
export function composeStructure(mean, generators, n, operators, z, options = {}) {
    const plans = Array.from(operators, (h) => planOf(h, n, options));
    const out = options.out ?? new mean.constructor(mean.length);
    if (out.length !== mean.length || mean.length !== n * n * n) throw new RangeError('maps must hold N^3 voxels');
    out.set(mean);
    return addSites(out, generators, plans, z, options.scratch ?? null);
}
