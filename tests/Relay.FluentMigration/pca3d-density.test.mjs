// Beam's population density in the pca3d explorer: loading, marginals, HPD levels, contours,
// marginal sd.
// node --test pca3d-density.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const root = new URL('../../', import.meta.url);
const moduleUrls = new Map();
// Load a wwwroot module with its relative imports inlined (data: modules cannot resolve them).
async function moduleUrl(path) {
    if (moduleUrls.has(path)) return moduleUrls.get(path);
    let source = await readFile(new URL(path, root), 'utf8');
    const dir = path.slice(0, path.lastIndexOf('/') + 1);
    for (const [, spec] of source.matchAll(/from\s+'(\.\/[^']+)'/g))
        source = source.replaceAll(`'${spec}'`, JSON.stringify(await moduleUrl(dir + spec.slice(2))));
    const url = `data:text/javascript;base64,${Buffer.from(source).toString('base64')}`;
    moduleUrls.set(path, url);
    return url;
}
const density = await import(await moduleUrl('Refund/wwwroot/js/pca3d-density.js'));
const { densityFromArrays, loadDensity, marginal, marginalPdf, hpdLevels, contours, marchingSquares, marginalSd } = density;

function rangeFetch(bytes) {
    return async (url, { headers = {} } = {}) => {
        const header = headers.Range ?? headers.range;
        if (!header) return new Response(bytes, { status: 200 });
        const m = /^bytes=(\d*)-(\d*)$/.exec(header);
        let s, e;
        if (m[1] === '') { s = Math.max(0, bytes.length - Number(m[2])); e = bytes.length; }
        else { s = Number(m[1]); e = m[2] === '' ? bytes.length : Math.min(bytes.length, Number(m[2]) + 1); }
        return new Response(bytes.subarray(s, e), { status: 206, headers: { 'Content-Range': `bytes ${s}-${e - 1}/${bytes.length}` } });
    };
}

function rng(seed) {
    let s = seed >>> 0;
    return () => ((s = (Math.imul(s, 1664525) + 1013904223) >>> 0) + 0.5) / 4294967296;
}
function gaussian(r) {
    return Math.sqrt(-2 * Math.log(r())) * Math.cos(2 * Math.PI * r());
}
const close = (a, b, rel, what) => assert.ok(Math.abs(a - b) <= rel * Math.abs(b), `${what}: ${a} vs ${b}`);

// Full-dimensional mixture pdf (for brute-force checks), K ≤ 3.
function det3(m, K) {
    if (K === 1) return m[0];
    if (K === 2) return m[0] * m[3] - m[1] * m[2];
    return m[0] * (m[4] * m[8] - m[5] * m[7]) - m[1] * (m[3] * m[8] - m[5] * m[6]) + m[2] * (m[3] * m[7] - m[4] * m[6]);
}
function inverse(m, K) {
    if (K === 1) return [1 / m[0]];
    if (K === 2) { const d = det3(m, 2); return [m[3] / d, -m[1] / d, -m[2] / d, m[0] / d]; }
    const d = det3(m, 3);
    const c = (r, s) => {
        const rows = [0, 1, 2].filter(i => i !== r), cols = [0, 1, 2].filter(i => i !== s);
        const minor = m[rows[0] * 3 + cols[0]] * m[rows[1] * 3 + cols[1]] - m[rows[0] * 3 + cols[1]] * m[rows[1] * 3 + cols[0]];
        return ((r + s) % 2 ? -1 : 1) * minor;
    };
    const out = new Array(9);
    for (let r = 0; r < 3; r++) for (let s = 0; s < 3; s++) out[s * 3 + r] = c(r, s) / d;
    return out;
}

test('loadDensity reads beam_density.npz', async () => {
    const bytes = new Uint8Array(await readFile(new URL('Refund.Tests/TestData/pca3d/beam_density.npz', root)));
    const d = await loadDensity('/api/file/density', { fetchImpl: rangeFetch(bytes) });
    // make_fixtures.py beam_density_arrays(components=3).
    assert.equal(d.componentCount, 3);
    assert.equal(d.count, 3);
    assert.deepEqual(Array.from(d.weights), [0.5, 0.3, 0.2]);
    assert.deepEqual(Array.from(d.means), Array.from({ length: 9 }, (_, i) => i * 0.1));
    for (let j = 0; j < 3; j++)
        for (let a = 0; a < 3; a++) for (let b = 0; b < 3; b++)
            assert.equal(d.covariances[j * 9 + a * 3 + b], a === b ? (j + 1) * 0.01 : 0);
    assert.equal(d.points, 240);
    assert.equal(d.noiseInflationPower, 0.5);
    assert.deepEqual(Array.from(d.populationMean), [0.05, 0.05, 0.05]);
    assert.deepEqual(Array.from(d.populationCovariance), [0.02, 0, 0, 0, 0.02, 0, 0, 0, 0.02]);
});

test('densityFromArrays renormalizes weights and validates shapes', () => {
    const d = densityFromArrays({ weights: [2, 1, 1], means: [[0], [1], [2]], covariances: [[[1]], [[1]], [[1]]] });
    assert.equal(d.componentCount, 1);
    assert.deepEqual(Array.from(d.weights), [0.5, 0.25, 0.25]);
    assert.equal(d.populationMean, null);
    assert.throws(() => densityFromArrays({ weights: [1], means: [0, 0], covariances: [1], componentCount: 2 }), /covariances/);
    assert.throws(() => densityFromArrays({ weights: [0, 0], means: [0, 0], covariances: [1, 1], componentCount: 1 }), /weights/);
    assert.throws(() => densityFromArrays({ weights: [1], means: [NaN], covariances: [1], componentCount: 1 }), /non-finite/);
});

const single = densityFromArrays({
    weights: [1], componentCount: 3,
    means: [0.3, 5, -0.2],
    covariances: [[0.5, 0.1, 0.2], [0.1, 2, 0.05], [0.2, 0.05, 0.3]]
});

test('single Gaussian: HPD levels equal (1 − p)/(2π sqrt det Σ) within 1 %', () => {
    const m = marginal(single, [0, 2]);
    assert.equal(m.count, 1);
    const det = 0.5 * 0.3 - 0.2 * 0.2;
    for (const { mass, level } of hpdLevels(m)) close(level, (1 - mass) / (2 * Math.PI * Math.sqrt(det)), 0.01, `p = ${mass}`);
    // Transposed axes give the same levels.
    const t = hpdLevels(marginal(single, [2, 0]));
    hpdLevels(m).forEach((l, i) => close(t[i].level, l.level, 1e-9, 'transposed'));
});

test('single Gaussian 1D: HPD levels at ±z_p σ within 1 %; the marginal integrates to 1', () => {
    const m = marginal(single, [1]);
    const sd = Math.sqrt(2);
    const z = { 0.5: 0.6744897501960817, 0.9: 1.6448536269514722, 0.99: 2.5758293035489004 };
    for (const { mass, level } of hpdLevels(m)) close(level, Math.exp(-0.5 * z[mass] ** 2) / (sd * Math.sqrt(2 * Math.PI)), 0.01, `p = ${mass}`);
    const mix = marginal(densityFromArrays({ weights: [0.3, 0.7], means: [[-1], [2]], covariances: [[[0.2]], [[0.5]]] }), [0]);
    let integral = 0;
    const h = 1e-3;
    for (let x = -10; x <= 10; x += h) integral += marginalPdf(mix, x) * h;
    close(integral, 1, 1e-6, 'integral');
});

test('single Gaussian: contour points lie at Mahalanobis radius sqrt(−2 ln(1 − p)) within 1 %', () => {
    const m = marginal(single, [0, 2]);
    const levels = hpdLevels(m);
    const sx = Math.sqrt(0.5), sy = Math.sqrt(0.3);
    const extent = { x0: 0.3 - 4 * sx, x1: 0.3 + 4 * sx, y0: -0.2 - 4 * sy, y1: -0.2 + 4 * sy };
    const inv = inverse([0.5, 0.2, 0.2, 0.3], 2);
    for (const set of contours(m, extent, levels)) {
        assert.ok(set.segments.length >= 4 * 40, `p = ${set.mass}: ${set.segments.length / 4} segments`);
        const radius = Math.sqrt(-2 * Math.log(1 - set.mass));
        for (let i = 0; i < set.segments.length; i += 2) {
            const dx = set.segments[i] - 0.3, dy = set.segments[i + 1] + 0.2;
            const r = Math.sqrt(dx * dx * inv[0] + 2 * dx * dy * inv[1] + dy * dy * inv[3]);
            close(r, radius, 0.01, `p = ${set.mass} point ${i / 2}`);
        }
    }
});

test('HPD levels of a two-Gaussian mixture hold their mass (Monte Carlo)', () => {
    const d = densityFromArrays({
        weights: [0.6, 0.4], componentCount: 2,
        means: [[-0.8, 0.1], [0.9, -0.3]],
        covariances: [[[0.3, 0.12], [0.12, 0.2]], [[0.15, -0.05], [-0.05, 0.4]]]
    });
    const m = marginal(d, [0, 1]);
    const levels = hpdLevels(m);
    const r = rng(17), n = 200000;
    const chol = cov => { const a = Math.sqrt(cov[0]); const b = cov[1] / a; return [a, b, Math.sqrt(cov[3] - b * b)]; };
    const factors = [chol([0.3, 0.12, 0.12, 0.2]), chol([0.15, -0.05, -0.05, 0.4])];
    const above = levels.map(() => 0);
    for (let i = 0; i < n; i++) {
        const j = r() < 0.6 ? 0 : 1;
        const [a, b, c] = factors[j];
        const u = gaussian(r), v = gaussian(r);
        const x = d.means[2 * j] + a * u, y = d.means[2 * j + 1] + b * u + c * v;
        const f = marginalPdf(m, x, y);
        levels.forEach((l, k) => { if (f >= l.level) above[k]++; });
    }
    levels.forEach((l, k) => assert.ok(Math.abs(above[k] / n - l.mass) < 0.005, `p = ${l.mass}: ${above[k] / n}`));
});

test('marching squares resolves saddles by the cell centre', () => {
    const xs = Float64Array.from([0, 1]), ys = Float64Array.from([0, 1]);
    // v00 = v11 = 1 (high), v10 = v01 = 0; centre 0.5.
    const f = Float64Array.from([1, 0, 0, 1]);
    const near = (seg, x, y) => Math.hypot(seg[0] - x, seg[1] - y) < 1e-12 || Math.hypot(seg[2] - x, seg[3] - y) < 1e-12;
    // Level 0.4: the centre is high, so the low corners v10 (1, 0) and v01 (0, 1) are cut off.
    let s = marchingSquares(f, 2, 2, xs, ys, 0.4);
    assert.equal(s.length, 8);
    const first = s.subarray(0, 4), second = s.subarray(4, 8);
    assert.ok(near(first, 0.6, 0) && near(first, 1, 0.4), 'around v10');
    assert.ok(near(second, 0.4, 1) && near(second, 0, 0.6), 'around v01');
    // Level 0.6: the centre is low, so the high corners v00 and v11 are cut off.
    s = marchingSquares(f, 2, 2, xs, ys, 0.6);
    assert.ok(near(s.subarray(0, 4), 0, 0.4) && near(s.subarray(0, 4), 0.4, 0), 'around v00');
    assert.ok(near(s.subarray(4, 8), 1, 0.6) && near(s.subarray(4, 8), 0.6, 1), 'around v11');
    // Case 10 mirrored.
    s = marchingSquares(Float64Array.from([0, 1, 1, 0]), 2, 2, xs, ys, 0.4);
    assert.ok(near(s.subarray(0, 4), 0, 0.4) && near(s.subarray(0, 4), 0.4, 0), 'around v00 (low)');
    assert.equal(marchingSquares(Float64Array.from([1, 1, 1, 1]), 2, 2, xs, ys, 0.5).length, 0);
});

test('a Gaussian whose block is not positive definite is dropped and the rest renormalized', () => {
    const d = densityFromArrays({
        weights: [0.5, 0.5], componentCount: 2,
        means: [[0, 0], [1, 1]],
        covariances: [[[1, 0], [0, 1]], [[1, 1], [1, 1]]]
    });
    const warn = console.warn;
    const warnings = [];
    console.warn = (...args) => warnings.push(args.join(' '));
    try {
        const m = marginal(d, [0, 1]);
        assert.equal(m.count, 1);
        assert.equal(m.dropped, 1);
        assert.deepEqual(Array.from(m.weights), [1]);
        assert.equal(warnings.length, 1);
        assert.equal(marginal(d, [1]).count, 2, 'the 1D marginal of the singular Gaussian is fine');
    } finally {
        console.warn = warn;
    }
    assert.throws(() => marginal(d, [0, 0]), /differ/);
    assert.throws(() => marginal(d, [2]), /range/);
});

test('marginalSd equals the sd of the 1D marginal by quadrature', () => {
    const d = densityFromArrays({
        weights: [0.2, 0.5, 0.3], componentCount: 2,
        means: [[-1, 0.5], [0.4, -0.2], [1.5, 2]],
        covariances: [[[0.2, 0], [0, 0.1]], [[0.6, 0.1], [0.1, 0.3]], [[0.1, 0], [0, 0.5]]]
    });
    const sd = marginalSd(d);
    for (const k of [0, 1]) {
        const m = marginal(d, [k]);
        let m0 = 0, m1 = 0, m2 = 0;
        for (let x = -12; x <= 12; x += 1e-3) {
            const f = marginalPdf(m, x) * 1e-3;
            m0 += f; m1 += f * x; m2 += f * x * x;
        }
        close(sd[k], Math.sqrt(m2 / m0 - (m1 / m0) ** 2), 1e-6, `axis ${k}`);
    }
});

// ---------------------------------------------------------------------------------------------------------------------
// Round 3: the orbit closure (representative covariances only), marginals over axis functionals, orbit groups.
// ---------------------------------------------------------------------------------------------------------------------

const L = await import(await moduleUrl('Refund/wwwroot/js/pca3d-layout.js'));
const { openNpz } = await import(await moduleUrl('Refund/wwwroot/js/npz-reader.js'));
const { axisSd, orbitGroups, expandOrbitCovariances, isOrbitClosure } = density;

async function closureRun(name) {
    const folder = `Refund.Tests/TestData/pca3d/closure/${name}`;
    const bytes = new Uint8Array(await readFile(new URL(`${folder}/pca3d_density.npz`, root)));
    const embedding = new Uint8Array(await readFile(new URL(`${folder}/pca3d_embedding.npz`, root)));
    const operators = (await (await openNpz('/e', { fetchImpl: rangeFetch(embedding) })).readArray('operators', { as: 'float64' })).data;
    const summary = JSON.parse(await readFile(new URL(`${folder}/summary.json`, root), 'utf8'));
    const layout = L.makeLayout({
        operators, generators: summary.latent_layout.generators,
        closure: summary.components.map(c => ({ rank: c.closure_rank, gram: c.closure_gram }))
    });
    const file = await openNpz('/d', { fetchImpl: rangeFetch(bytes) });
    const all = await file.readArray('covariances', { as: 'float64' });
    return { bytes, layout, file, covariances: all.data };
}
const d4 = await closureRun('d4');
const c2 = await closureRun('c2');

/** rangeFetch that records each request's [start, end). */
function recordingFetch(bytes) {
    const inner = rangeFetch(bytes), ranges = [];
    const fetchImpl = async (url, options = {}) => {
        const header = options.headers?.Range ?? options.headers?.range;
        const m = header && /^bytes=(\d*)-(\d*)$/.exec(header);
        if (m && m[1] !== '') ranges.push([Number(m[1]), m[2] === '' ? bytes.length : Number(m[2]) + 1]);
        return inner(url, options);
    };
    return { fetchImpl, ranges };
}

test('d4 density: the 2 representatives rebuild all 16 covariances bitwise, and only those 2 rows are fetched', async () => {
    const { fetchImpl, ranges } = recordingFetch(d4.bytes);
    const d = await loadDensity('/api/file/density', { fetchImpl, layout: d4.layout });
    assert.equal(d.count, 16);
    assert.equal(d.dimension, 16);
    assert.equal(d.componentCount, 16, 'round 2 name kept');
    assert.equal(d.fittedCount, 2);
    assert.deepEqual(Array.from(d.orbitSource), Array.from({ length: 16 }, (_, i) => Math.floor(i / 8)));
    assert.deepEqual(Array.from(d.orbitPermutation), Array.from({ length: 16 }, (_, i) => i % 8));
    assert.equal(d.particles, 61);
    assert.equal(d.points, 8 * 61);
    assert.deepEqual(d.covariances, d4.covariances, 'bitwise equal to the file');
    assert.equal(d.skipped, null);
    // Which bytes of the covariance array were fetched: exactly rows 0 and 8.
    const header = await d4.file.header('covariances');
    const rowBytes = 16 * 16 * 8, start = header.dataOffset, end = start + 16 * rowBytes;
    const inside = ranges.filter(([s]) => s >= start && s < end).map(([s, e]) => [(s - start) / rowBytes, (e - s) / rowBytes]);
    assert.deepEqual(inside.sort((a, b) => a[0] - b[0]), [[0, 1], [8, 1]]);
    // Read without the layout (round 2), every covariance is fetched: the same values.
    const full = recordingFetch(d4.bytes);
    const r2 = await loadDensity('/api/file/density', { fetchImpl: full.fetchImpl });
    assert.deepEqual(r2.covariances, d4.covariances);
    assert.ok(full.ranges.some(([s, e]) => s <= start && e >= end), 'one read covers the whole array');
});

test('a transposed relabelling (z_{w g}) does not rebuild the d4 covariances', () => {
    const G = 8, D = 16, layout = d4.layout;
    const representatives = new Float64Array(2 * D * D);
    representatives.set(d4.covariances.subarray(0, D * D), 0);
    representatives.set(d4.covariances.subarray(8 * D * D, 9 * D * D), D * D);
    assert.deepEqual(expandOrbitCovariances(representatives, layout), d4.covariances);
    const transposed = new Int32Array(G * G);
    for (let a = 0; a < G; a++) for (let b = 0; b < G; b++) transposed[a * G + b] = layout.table[b * G + a];
    assert.notDeepEqual(expandOrbitCovariances(representatives, { ...layout, table: transposed }), d4.covariances);
    assert.equal(isOrbitClosure(Int32Array.from({ length: 16 }, (_, i) => i >> 3), Int32Array.from({ length: 16 }, (_, i) => i & 7), 16, 8), true);
    assert.equal(isOrbitClosure(Int32Array.from({ length: 16 }, (_, i) => i >> 3), Int32Array.from({ length: 16 }, (_, i) => 7 - (i & 7)), 16, 8), false);
    assert.equal(isOrbitClosure(null, null, 16, 8), false);
});

test('orbit groups: d4 2 fitted × 8, c2 2 × 2; without orbit information each Gaussian its own group', async () => {
    const dd = await loadDensity('/d4', { fetchImpl: rangeFetch(d4.bytes), layout: d4.layout });
    const groups = orbitGroups(dd);
    assert.deepEqual(groups.map(g => [g.source, g.members]), [[0, [0, 1, 2, 3, 4, 5, 6, 7]], [1, [8, 9, 10, 11, 12, 13, 14, 15]]]);
    assert.ok(Math.abs(groups[0].weight + groups[1].weight - 1) < 1e-12);
    const dc = await loadDensity('/c2', { fetchImpl: rangeFetch(c2.bytes), layout: c2.layout });
    assert.deepEqual(orbitGroups(dc).map(g => g.members), [[0, 1], [2, 3]]);
    assert.equal(dc.fittedCount, 2);
    assert.deepEqual(dc.covariances, c2.covariances);
    const plain = densityFromArrays({ weights: [1, 1], means: [[0], [1]], covariances: [[[1]], [[1]]] });
    assert.deepEqual(orbitGroups(plain).map(g => [g.source, g.members, g.weight]), [[0, [0], 0.5], [1, [1], 0.5]]);
    assert.equal(plain.fittedCount, 2);
    assert.equal(plain.orbitSource, null);
});

// Direct F·μ and F·Σ·Fᵀ of one Gaussian (all D×D entries, no shortcuts).
function direct(densityObject, j, functionals) {
    const D = densityObject.dimension;
    const vec = f => Float64Array.from({ length: D }, (_, c) => {
        let w = 0;
        f.columns.forEach((col, t) => { if (col === c) w += f.weights[t]; });
        return w;
    });
    const F = functionals.map(vec);
    const mean = F.map(f => f.reduce((s, w, c) => s + w * densityObject.means[j * D + c], 0));
    const cov = F.map(f => F.map(g => {
        let s = 0;
        for (let a = 0; a < D; a++) for (let b = 0; b < D; b++) s += f[a] * g[b] * densityObject.covariances[j * D * D + a * D + b];
        return s;
    }));
    return { mean, cov };
}

test('marginals over axis functionals: ΣPC1 (plain) and Σ±PC2 (signed weights χ(g)/√8) equal Fμ and FΣFᵀ', async () => {
    const d = await loadDensity('/d4', { fetchImpl: rangeFetch(d4.bytes), layout: d4.layout });
    const layout = d4.layout;
    const near = (a, b, what) => assert.ok(Math.abs(a - b) <= 1e-12 * Math.max(1, Math.abs(b)), `${what}: ${a} vs ${b}`);
    for (const j of [0, 5, 8, 13]) {
        const one = densityFromArrays({
            weights: [1], dimension: 16, means: d.means.subarray(j * 16, (j + 1) * 16),
            covariances: d.covariances.subarray(j * 256, (j + 1) * 256)
        });
        for (const axes of [[16], [17], [16, 17], [0, 17], [17, 3]]) {
            const m = marginal(one, axes, layout);
            const want = direct(d, j, axes.map(a => L.axisFunctional(layout, a)));
            assert.equal(m.count, 1);
            if (axes.length === 1) {
                near(m.means[0], want.mean[0], `Gaussian ${j} axes ${axes} mean`);
                near(m.sd[0] ** 2, want.cov[0][0], `Gaussian ${j} axes ${axes} variance`);
            } else {
                near(m.means[0], want.mean[0], 'mean x');
                near(m.means[1], want.mean[1], 'mean y');
                const [a, b, c] = m.inverse, det = a * c - b * b;
                near(c / det, want.cov[0][0], 'Σxx');
                near(-b / det, want.cov[0][1], 'Σxy');
                near(a / det, want.cov[1][1], 'Σyy');
            }
        }
    }
    // The mixture is relabelling-invariant: the signed sum's marginal is symmetric about 0, the plain sum's is not.
    const signed = marginal(d, [17], layout);
    for (const x of [0.3, 0.9, 1.4]) near(marginalPdf(signed, x), marginalPdf(signed, -x), `Σ±PC2 pdf at ±${x}`);
    // A site axis with a layout is the round-2 column marginal, bit for bit.
    const site = marginal(d, [3, 10], layout), column = marginal(d, [3, 10]);
    assert.deepEqual([site.means, site.inverse, site.logNorm], [column.means, column.inverse, column.logNorm]);
    assert.throws(() => marginal(d, [18], layout), /out of range/);
    assert.throws(() => marginal(d, [16], L.singleSiteLayout(3)), /16 dimensions but the layout 3/);
});

test('axisSd: the mixture sd along an axis (sum axes included); a site axis gives marginalSd', async () => {
    const d = await loadDensity('/d4', { fetchImpl: rangeFetch(d4.bytes), layout: d4.layout });
    const layout = d4.layout;
    const sd = marginalSd(d);
    for (let a = 0; a < 16; a++) assert.equal(axisSd(d, layout, a), sd[a]);
    assert.equal(axisSd(d, null, 5), sd[5]);
    for (const a of [16, 17]) {
        const f = L.axisFunctional(layout, a);
        let first = 0, second = 0;
        for (let j = 0; j < d.count; j++) {
            const { mean, cov } = direct(d, j, [f]);
            first += d.weights[j] * mean[0];
            second += d.weights[j] * (cov[0][0] + mean[0] ** 2);
        }
        close(axisSd(d, layout, a), Math.sqrt(second - first * first), 1e-12, `axis ${a}`);
    }
    // Quadrature over the 1D marginal agrees.
    const m = marginal(d, [17], layout);
    let m0 = 0, m2 = 0;
    for (let x = -8; x <= 8; x += 1e-3) {
        const f = marginalPdf(m, x) * 1e-3;
        m0 += f; m2 += f * x * x;
    }
    close(axisSd(d, layout, 17), Math.sqrt(m2 / m0), 1e-6, 'Σ±PC2 by quadrature (mean 0)');
});

test('held lazily above the covariance limit: the representatives give the same marginals; without them, no contours', async () => {
    const eager = await loadDensity('/d4', { fetchImpl: rangeFetch(d4.bytes), layout: d4.layout });
    const lazy = await loadDensity('/d4', { fetchImpl: rangeFetch(d4.bytes), layout: d4.layout, covarianceLimit: 1000 });
    assert.equal(lazy.covariances, null);
    assert.ok(lazy.representatives);
    assert.equal(lazy.skipped, null);
    for (const axes of [[0, 17], [16, 17], [5]]) {
        const a = marginal(eager, axes, d4.layout), b = marginal(lazy, axes, d4.layout);
        assert.deepEqual([b.means, b.inverse, b.logNorm, b.weights], [a.means, a.inverse, a.logNorm, a.weights], `axes ${axes}`);
    }
    assert.equal(axisSd(lazy, d4.layout, 17), axisSd(eager, d4.layout, 17));
    // Without a layout the full covariances would be needed: over the limit they are not downloaded at all.
    const { fetchImpl, ranges } = recordingFetch(d4.bytes);
    const skipped = await loadDensity('/d4', { fetchImpl, covarianceLimit: 1000 });
    assert.equal(skipped.covariances, null);
    assert.equal(skipped.skipped.bytes, 16 * 16 * 16 * 8);
    assert.match(skipped.skipped.reason, /MiB/);
    const header = await d4.file.header('covariances');
    assert.ok(!ranges.some(([s]) => s >= header.dataOffset && s < header.dataOffset + header.dataBytes), 'no covariance bytes read');
    assert.throws(() => marginal(skipped, [0, 1]), /no covariances/);
    assert.equal(orbitGroups(skipped).length, 2, 'the legend still knows the orbits');
});

test('densities whose orbit arrays or means do not follow the relabelling are read in full', async () => {
    // A layout of another dimension (the d4 density with c2's layout) takes the round-2 path.
    const other = await loadDensity('/d4', { fetchImpl: rangeFetch(d4.bytes), layout: c2.layout });
    assert.deepEqual(other.covariances, d4.covariances);
    // Means that disagree with the relabelling rule: all covariances are fetched (and kept as they are).
    const weights = new Array(4).fill(0.25);
    const means = [[0, 1, 0, 0], [0, 0, 0, 1], [1, 0, 0, 0], [0, 0, 0.5, 0]];
    const covariances = Array.from({ length: 4 }, (_, j) => [[1 + j, 0, 0, 0], [0, 2, 0, 0], [0, 0, 3, 0], [0, 0, 0, 4]]);
    const bytes = npzOf({
        weights: Float64Array.from(weights), means: Float64Array.from(means.flat()), covariances: Float64Array.from(covariances.flat(2)),
        orbit_source: BigInt64Array.from([0n, 0n, 1n, 1n]), orbit_permutation: BigInt64Array.from([0n, 1n, 0n, 1n])
    }, { means: [4, 4], covariances: [4, 4, 4] });
    const d = await loadDensity('/x', { fetchImpl: rangeFetch(bytes), layout: c2.layout });
    assert.deepEqual(Array.from(d.covariances), covariances.flat(2));
    assert.equal(d.representatives, null);
    assert.equal(d.fittedCount, 2);
});

/** A minimal np.savez archive (stored entries) of 1-D/N-D little-endian arrays. */
function npzOf(arrays, shapes = {}) {
    const files = [];
    for (const [name, data] of Object.entries(arrays)) {
        const descr = data instanceof Float64Array ? '<f8' : data instanceof BigInt64Array ? '<i8' : '<f4';
        const shape = shapes[name] ?? [data.length];
        let header = `{'descr': '${descr}', 'fortran_order': False, 'shape': (${shape.join(', ')}${shape.length === 1 ? ',' : ''}), }`;
        const pad = 64 - ((10 + header.length + 1) % 64);
        header += ' '.repeat(pad === 64 ? 0 : pad) + '\n';
        const head = new Uint8Array(10 + header.length);
        head.set([0x93, 0x4e, 0x55, 0x4d, 0x50, 0x59, 1, 0, header.length & 255, header.length >> 8]);
        head.set(new TextEncoder().encode(header), 10);
        const body = new Uint8Array(data.buffer, data.byteOffset, data.byteLength);
        const content = new Uint8Array(head.length + body.length);
        content.set(head);
        content.set(body, head.length);
        files.push({ name: `${name}.npy`, content });
    }
    const crcTable = Array.from({ length: 256 }, (_, n) => { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; return c >>> 0; });
    const crc32 = bytes => { let c = 0xffffffff; for (const b of bytes) c = crcTable[(c ^ b) & 255] ^ (c >>> 8); return (c ^ 0xffffffff) >>> 0; };
    const parts = [], central = [];
    let offset = 0;
    for (const f of files) {
        const name = new TextEncoder().encode(f.name), crc = crc32(f.content);
        const local = new DataView(new ArrayBuffer(30));
        local.setUint32(0, 0x04034b50, true); local.setUint16(4, 20, true); local.setUint32(14, crc, true);
        local.setUint32(18, f.content.length, true); local.setUint32(22, f.content.length, true); local.setUint16(26, name.length, true);
        const cd = new DataView(new ArrayBuffer(46));
        cd.setUint32(0, 0x02014b50, true); cd.setUint16(4, 20, true); cd.setUint16(6, 20, true); cd.setUint32(16, crc, true);
        cd.setUint32(20, f.content.length, true); cd.setUint32(24, f.content.length, true); cd.setUint16(28, name.length, true);
        cd.setUint32(42, offset, true);
        parts.push(new Uint8Array(local.buffer), name, f.content);
        central.push(new Uint8Array(cd.buffer), name);
        offset += 30 + name.length + f.content.length;
    }
    const cdSize = central.reduce((a, p) => a + p.length, 0);
    const end = new DataView(new ArrayBuffer(22));
    end.setUint32(0, 0x06054b50, true); end.setUint16(8, files.length, true); end.setUint16(10, files.length, true);
    end.setUint32(12, cdSize, true); end.setUint32(16, offset, true);
    const all = [...parts, ...central, new Uint8Array(end.buffer)];
    const out = new Uint8Array(all.reduce((a, p) => a + p.length, 0));
    let at = 0;
    for (const p of all) { out.set(p, at); at += p.length; }
    return out;
}
