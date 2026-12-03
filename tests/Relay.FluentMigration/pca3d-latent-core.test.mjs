// pca3d explorer latent columns: statistics, eligibility, histograms and gate means.
// node --test pca3d-latent-core.test.mjs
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
const load = async name => import(await moduleUrl(`Refund/wwwroot/js/${name}`));
const core = await load('pca3d-latent-core.js');
const gates = await load('pca3d-gates.js');
const { openNpz } = await load('npz-reader.js');

function rng(seed) {
    let s = seed >>> 0;
    return () => (s = (Math.imul(s, 1664525) + 1013904223) >>> 0) / 4294967296;
}

function synthetic(n, K, seed = 1) {
    const r = rng(seed);
    const latents = Array.from({ length: K }, () => Float32Array.from({ length: n }, () => (r() + r() + r() - 1.5) * 1.2));
    const valid = Uint8Array.from({ length: n }, () => (r() < 0.95 ? 1 : 0));
    const half = Int8Array.from({ length: n }, () => (r() < 0.5 ? 0 : 1));
    const amplitude = Float32Array.from({ length: n }, () => 0.6 + 0.8 * r());
    return { latents, valid, half, amplitude };
}

/** An in-memory fetch with HTTP range semantics. */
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

test('bin2D: half-open bins, x0 included, x1 excluded, non-finite skipped', () => {
    const extent = { x0: -1, x1: 1, y0: 0, y1: 2 };
    const xs = Float32Array.from([-1, 1, 0, 0.999, NaN, Infinity, -Infinity, 0.5, -1.0001, 0]);
    const ys = Float32Array.from([0, 1, 2, 1.999, 1, 1, 1, NaN, 1, 0]);
    const { counts, max, inside } = core.bin2D(xs, ys, null, extent, 4, 2);
    // Kept rows: (−1, 0) → (0, 0); (0.999, 1.999) → (3, 1); (0, 0) → (2, 0).
    assert.equal(inside, 3);
    assert.equal(max, 1);
    const expected = new Float32Array(8);
    expected[0 * 4 + 0] = 1;
    expected[1 * 4 + 3] = 1;
    expected[0 * 4 + 2] = 1;
    assert.deepEqual(Array.from(counts), Array.from(expected));
});

test('bin2D and bin1D follow floor((x − x0)·bins/(x1 − x0)) and skip ineligible rows', () => {
    const { latents, valid } = synthetic(5000, 2, 3);
    const extent = { x0: -1.3, x1: 1.7, y0: -0.9, y1: 1.1 };
    const eligible = Uint8Array.from(valid);
    const got = core.bin2D(latents[0], latents[1], eligible, extent, 37, 23);
    const want = new Float32Array(37 * 23);
    let inside = 0;
    for (let i = 0; i < 5000; i++) {
        if (!eligible[i]) continue;
        const x = latents[0][i], y = latents[1][i];
        if (!(x >= extent.x0 && x < extent.x1 && y >= extent.y0 && y < extent.y1)) continue;
        const ix = Math.min(36, Math.floor((x - extent.x0) * 37 / (extent.x1 - extent.x0)));
        const iy = Math.min(22, Math.floor((y - extent.y0) * 23 / (extent.y1 - extent.y0)));
        want[iy * 37 + ix]++;
        inside++;
    }
    assert.deepEqual(got.counts, want);
    assert.equal(got.inside, inside);
    assert.equal(got.max, Math.max(...want));
    const oneD = core.bin1D(latents[0], eligible, extent.x0, extent.x1, 37);
    let total = 0;
    for (let i = 0; i < 5000; i++) if (eligible[i] && latents[0][i] >= extent.x0 && latents[0][i] < extent.x1) total++;
    assert.equal(oneD.counts.reduce((a, b) => a + b, 0), total);
});

test('binWithMarginals: marginals count rows outside the other axis range; plot counts agree with bin2D', () => {
    const xs = Float32Array.from([0.1, 0.1, 0.1, 5, -5, 0.9]);
    const ys = Float32Array.from([0.1, 9, -9, 0.5, 0.5, 0.95]);
    const extent = { x0: 0, x1: 1, y0: 0, y1: 1 };
    const r = core.binWithMarginals(xs, ys, null, extent, 2, 2);
    assert.equal(r.eligible, 6);
    assert.deepEqual(Array.from(r.marginX), [3, 1]); // the rows at y = ±9 still count for x
    assert.deepEqual(Array.from(r.marginY), [1, 3]); // the rows at x = ±5 still count for y
    assert.deepEqual(Array.from(r.counts), [1, 0, 0, 1]);
    assert.equal(r.inside, 2);
    assert.equal(r.marginXMax, 3);
    assert.equal(r.marginYMax, 3);
    const one = core.binWithMarginals(xs, null, Uint8Array.from([1, 1, 0, 1, 1, 1]), { x0: 0, x1: 1 }, 4, 0);
    assert.equal(one.counts, null);
    assert.equal(one.marginY, null);
    assert.equal(one.eligible, 5);
    assert.equal(one.inside, 3);
    assert.deepEqual(Array.from(one.marginX), [2, 0, 0, 1]);
    assert.equal(one.max, 2);
});

test('eligibleMask equals evaluateSelection eligibility for amplitude and half filters', () => {
    const columns = synthetic(20000, 3, 7);
    columns.amplitude[5] = NaN;
    for (const filters of [{}, { amplitudeMin: 0.8 }, { amplitudeMax: 1.1 }, { amplitudeMin: 0.75, amplitudeMax: 1.2, halves: [1] },
        { halves: [0] }, { halves: [0, 1] }, { validOnly: true, amplitudeMin: 1.399 }]) {
        const mask = core.eligibleMask(columns, filters);
        const { eligible } = gates.evaluateSelection({ gates: [], combine: 'union', filters: { ...filters, validOnly: true } }, columns);
        assert.deepEqual(mask, eligible, JSON.stringify(filters));
    }
    assert.equal(core.filtersKey({ halves: [1, 0], amplitudeMin: 0.8 }), core.filtersKey({ amplitudeMin: 0.8, halves: [0, 1], validOnly: true }));
    assert.notEqual(core.filtersKey({ amplitudeMin: 0.8 }), core.filtersKey({ amplitudeMax: 0.8 }));
});

test('columnStats matches direct computation over valid finite rows', () => {
    const { latents, valid } = synthetic(30000, 1, 11);
    const column = Float32Array.from(latents[0]);
    column[3] = NaN;
    column[4] = Infinity;
    const stats = core.columnStats(column, valid);
    const values = [];
    for (let i = 0; i < column.length; i++) if (valid[i] && Number.isFinite(column[i])) values.push(column[i]);
    const n = values.length;
    const mean = values.reduce((a, b) => a + b, 0) / n;
    const sd = Math.sqrt(values.reduce((a, v) => a + (v - mean) ** 2, 0) / n);
    values.sort((a, b) => a - b);
    assert.equal(stats.count, n);
    assert.ok(Math.abs(stats.mean - mean) < 1e-9);
    assert.ok(Math.abs(stats.sd - sd) < 1e-9);
    assert.equal(stats.min, values[0]);
    assert.equal(stats.max, values[n - 1]);
    const binWidth = (values[n - 1] - values[0]) / 4096;
    assert.ok(Math.abs(stats.p005 - values[Math.floor(0.005 * n)]) <= 2 * binWidth, `p005 ${stats.p005}`);
    assert.ok(Math.abs(stats.p995 - values[Math.floor(0.995 * n)]) <= 2 * binWidth, `p995 ${stats.p995}`);
    const empty = core.columnStats(Float32Array.from([NaN, 1]), Uint8Array.from([1, 0]));
    assert.equal(empty.count, 0);
    assert.ok(Number.isNaN(empty.mean));
    const constant = core.columnStats(Float32Array.from([2, 2, 2]));
    assert.deepEqual([constant.min, constant.max, constant.p005, constant.p995, constant.sd], [2, 2, 2, 2, 0]);
});

test('defaultExtent: symmetric, 1.1 × max(|p0.5|, |p99.5|), at least 1e-6', () => {
    assert.deepEqual(core.defaultExtent({ p005: -0.5, p995: 2 }, { p005: -3, p995: 1 }), { x0: -2.2, x1: 2.2, y0: -3.3000000000000003, y1: 3.3000000000000003 });
    assert.deepEqual(core.defaultExtent({ p005: 0, p995: 0 }), { x0: -1e-6, x1: 1e-6 });
    assert.deepEqual(core.defaultExtent({ p005: NaN, p995: NaN }), { x0: -1, x1: 1 });
});

test('gateMeans equals direct float64 sums of the float32 latents in row order', () => {
    const columns = synthetic(10000, 4, 5);
    const selection = {
        gates: [
            { shape: 'rect', axisX: 0, axisY: 1, rect: { x0: -0.2, x1: 0.9, y0: -0.4, y1: 0.7 } },
            { shape: 'slab', axisX: 2, slab: { lo: 0.1, hi: 1.5 } },
            { shape: 'slab', axisX: 3, slab: { lo: 50, hi: 60 } }
        ],
        filters: { validOnly: true, amplitudeMin: 0.7 }
    };
    const { classes, counts } = gates.evaluateSelection(selection, columns);
    const means = core.gateMeans(columns, classes, 3);
    for (let g = 0; g < 2; g++) {
        const sums = new Float64Array(4);
        let n = 0;
        for (let i = 0; i < 10000; i++) {
            if (classes[i] !== g + 1) continue;
            n++;
            for (let k = 0; k < 4; k++) sums[k] += columns.latents[k][i];
        }
        assert.equal(n, counts.perGate[g]);
        assert.deepEqual(means[g], Array.from(sums, s => s / n));
    }
    assert.equal(means[2], null);
    // Float64 columns are rounded to float32 first.
    const wide = core.gateMeans({ latents: columns.latents.map(c => Float64Array.from(c, v => v * (1 + 1e-12))) }, classes, 3);
    assert.deepEqual(wide[0], means[0]);
});

test('end to end on beam_embedding.npz: copy-0 rows, stats, bins and gate means', async () => {
    const bytes = new Uint8Array(await readFile(new URL('Refund.Tests/TestData/pca3d/beam_embedding.npz', root)));
    const archive = await openNpz('/api/file/embedding', { fetchImpl: rangeFetch(bytes) });
    const K = (await archive.header('embedding')).shape[1];
    const { data: copy } = await archive.readArray('copy', { as: 'uint8' });
    const keep = gates.firstCopyRows(copy);
    const { data: embedding } = await archive.readArray('embedding', { as: 'float32', keep });
    const { data: valid } = await archive.readArray('valid', { as: 'uint8', keep });
    const { data: half } = await archive.readArray('half', { as: 'int8', keep });
    const { data: amplitude } = await archive.readArray('amplitude', { as: 'float32', keep });
    const P = valid.length;
    assert.equal(P, 120);
    assert.equal(K, 3);
    const latents = gates.latentColumns(embedding, P, K);
    // make_fixtures.py: row r = 2p (copy 0), embedding = 0.01 r − 0.5 k, valid = r % 7 != 3.
    for (let p = 0; p < P; p++) {
        const r = 2 * p;
        for (let k = 0; k < K; k++) assert.equal(latents[k][p], Math.fround(0.01 * r - 0.5 * k));
        assert.equal(valid[p], r % 7 !== 3 ? 1 : 0);
        assert.equal(half[p], p % 2);
    }
    const columns = { latents, valid, half, amplitude };
    const stats = core.columnStats(latents[0], valid);
    const direct = [];
    for (let p = 0; p < P; p++) if (valid[p]) direct.push(latents[0][p]);
    assert.equal(stats.count, direct.length);
    assert.ok(Math.abs(stats.mean - direct.reduce((a, b) => a + b, 0) / direct.length) < 1e-12);
    const mask = core.eligibleMask(columns, { halves: [0] });
    const binned = core.binWithMarginals(latents[0], latents[1], mask, { x0: 0, x1: 2.4, y0: -0.5, y1: 1.9 }, 24, 24);
    assert.equal(binned.eligible, Array.from(mask).reduce((a, b) => a + b, 0));
    assert.equal(binned.inside, binned.eligible);
    const selection = { gates: [{ shape: 'slab', axisX: 0, slab: { lo: 0.5, hi: 1.5 } }], filters: { validOnly: true } };
    const { classes, counts } = gates.evaluateSelection(selection, columns);
    const [mean] = core.gateMeans(columns, classes, 1);
    let n = 0;
    const sums = [0, 0, 0];
    for (let p = 0; p < P; p++) {
        if (!valid[p] || !(latents[0][p] >= 0.5 && latents[0][p] < 1.5)) continue;
        n++;
        for (let k = 0; k < K; k++) sums[k] += latents[k][p];
    }
    assert.equal(counts.union, n);
    assert.deepEqual(mean, sums.map(s => s / n));
});

// ---------------------------------------------------------------------------------------------------------------------
// Symmetry sites (round 3): histograms over site relabellings, sampling, pooled statistics.
// ---------------------------------------------------------------------------------------------------------------------

const L = await load('pca3d-layout.js');

async function loadRun(folder) {
    const bytes = new Uint8Array(await readFile(new URL(`Refund.Tests/TestData/pca3d/${folder}/pca3d_embedding.npz`, root)));
    const archive = await openNpz('/api/file/embedding', { fetchImpl: rangeFetch(bytes) });
    const { data: embedding, shape: [n, D] } = await archive.readArray('embedding', { as: 'float32' });
    const latents = Array.from({ length: D }, (_, j) => Float32Array.from({ length: n }, (_, i) => embedding[i * D + j]));
    const valid = (await archive.readArray('valid', { as: 'uint8' })).data;
    const half = (await archive.readArray('half', { as: 'int8' })).data;
    const amplitude = (await archive.readArray('amplitude', { as: 'float32' })).data;
    const operators = (await archive.readArray('operators', { as: 'float64' })).data;
    const summary = JSON.parse(await readFile(new URL(`Refund.Tests/TestData/pca3d/${folder}/summary.json`, root), 'utf8'));
    const layout = L.makeLayout({
        operators, generators: summary.latent_layout.generators,
        closure: summary.components.map(c => ({ rank: c.closure_rank, gram: c.closure_gram }))
    });
    const siteSums = gates.siteSumArrays(latents, layout);
    return { n, latents, siteSums, valid, half, amplitude, layout };
}
const d4 = await loadRun('closure/d4');
const c2 = await loadRun('closure/c2');

// Brute force: every eligible particle i and relabelling w adds one point at (value(axisX, w), value(axisY, w)).
function bruteBins(run, axisX, axisY, mask, extent, binsX, binsY) {
    const { layout } = run, G = layout.sites, D = layout.dimension, K = layout.generators;
    const value = (a, i, w) => a < D ? run.latents[layout.table[Math.floor(a / K) * G + w] * K + a % K][i]
        : layout.characters[(a - D) * G + w] * run.siteSums[a - D][i];
    const bin = (v, lo, hi, n) => (v >= lo && v < hi ? Math.min(n - 1, Math.floor((v - lo) * n / (hi - lo))) : -1);
    const counts = new Float32Array(binsX * (binsY || 1)), marginX = new Float32Array(binsX), marginY = new Float32Array(binsY || 0);
    let inside = 0;
    for (let i = 0; i < run.n; i++) {
        if (!mask[i]) continue;
        for (let w = 0; w < G; w++) {
            const ix = bin(value(axisX, i, w), extent.x0, extent.x1, binsX);
            if (axisY == null) {
                if (ix >= 0) { marginX[ix]++; inside++; }
                continue;
            }
            const iy = bin(value(axisY, i, w), extent.y0, extent.y1, binsY);
            if (ix >= 0) marginX[ix]++;
            if (iy >= 0) marginY[iy]++;
            if (ix >= 0 && iy >= 0) { counts[iy * binsX + ix]++; inside++; }
        }
    }
    return { counts, marginX, marginY, inside };
}

test('relabelled binning equals a brute-force loop over every (particle, relabelling) on d4 and c2', () => {
    const cases = [
        [d4, 0, 2], [d4, 0, 17], [d4, 16, 17], [d4, 17, 16], [d4, 1, 16], [d4, 3, 12], [d4, 17, null], [d4, 5, null],
        [c2, 4, 5], [c2, 0, 3], [c2, 0, 4], [c2, 4, null]
    ];
    for (const [run, axisX, axisY] of cases) {
        const mask = core.eligibleMask(run, { amplitudeMin: 0.7 });
        const indices = core.maskIndices(mask);
        const extent = { x0: -1.7, x1: 1.9, y0: -1.3, y1: 1.6 };
        const pairs = core.relabelledPairs(run, run.layout, axisX, axisY);
        assert.equal(pairs.reduce((a, p) => a + p.weight, 0), run.layout.sites);
        const got = core.binWithMarginals({ pairs, indices }, extent, 13, 11);
        const want = bruteBins(run, axisX, axisY, mask, extent, 13, 11);
        const label = `${run.layout.sites} sites, axes ${axisX}, ${axisY}`;
        assert.deepEqual(got.marginX, want.marginX, label);
        assert.equal(got.inside, want.inside, label);
        assert.equal(got.eligible, indices.length);
        if (axisY == null) {
            assert.equal(got.counts, null);
            assert.equal(got.marginY, null);
            assert.equal(got.max, got.marginXMax);
        } else {
            assert.deepEqual(got.counts, want.counts, label);
            assert.deepEqual(got.marginY, want.marginY, label);
            assert.equal(got.max, Math.max(...want.counts));
        }
    }
});

test('two trivial-χ sums count G coincident points per particle; a signed sum splits them by sign', () => {
    // c2: ΣPC1 × ΣPC2 are both trivial (PC2 has no character: the plain sum): one pair of weight 2.
    const pairs = core.relabelledPairs(c2, c2.layout, 4, 5);
    assert.equal(pairs.length, 1);
    assert.equal(pairs[0].weight, 2);
    assert.equal(pairs[0].xs, c2.siteSums[0]);
    // d4: ΣPC1 × Σ±PC2: two pairs of weight 4, (u1, u2) and (u1, −u2).
    const signed = core.relabelledPairs(d4, d4.layout, 16, 17);
    assert.deepEqual(signed.map(p => p.weight), [4, 4]);
    assert.equal(signed[0].ys, d4.siteSums[1]);
    assert.deepEqual(signed[1].ys, Float32Array.from(d4.siteSums[1], v => -v));
    // Site axes read a different column under each relabelling: G pairs of weight 1.
    assert.deepEqual(core.relabelledPairs(d4, d4.layout, 0, 2).map(p => p.weight), new Array(8).fill(1));
    // A signed sum's marginal is symmetric about 0.
    const mask = core.eligibleMask(d4, {});
    const extent = { x0: -2, x1: 2 };
    const m = core.binWithMarginals({ pairs: core.relabelledPairs(d4, d4.layout, 17, null), indices: core.maskIndices(mask) }, extent, 16, 0);
    assert.deepEqual(Array.from(m.marginX), Array.from(m.marginX).reverse());
});

test('sampleMask is deterministic and keeps the expected fraction of eligible particles', () => {
    const n = 400000;
    const eligible = Uint8Array.from({ length: n }, (_, i) => (i % 10 === 3 ? 0 : 1));
    for (const f of [0.5, 0.0873, 0.01]) {
        const a = core.sampleMask(n, eligible, f), b = core.sampleMask(n, eligible, f);
        assert.deepEqual(a, b);
        let kept = 0, wrong = 0;
        for (let i = 0; i < n; i++) {
            kept += a[i];
            if (a[i] && !eligible[i]) wrong++;
            if (a[i] !== (eligible[i] && core.sampled(i, f) ? 1 : 0)) wrong++;
        }
        assert.equal(wrong, 0);
        const fraction = kept / (0.9 * n);
        assert.ok(Math.abs(fraction - f) <= 0.01 * f + 3 * Math.sqrt(f / (0.9 * n)), `f ${f}: kept ${fraction}`);
    }
    assert.deepEqual(core.sampleMask(5, Uint8Array.from([1, 0, 1, 1, 0]), 1), Uint8Array.from([1, 0, 1, 1, 0]));
    // The budget: 2M particles × 24 relabellings bin a 1-in-11.4 sample; under the budget, everything.
    assert.equal(core.POINT_BUDGET, 4194304);
    assert.equal(core.sampleFraction(2_000_000, 24), 4194304 / 48_000_000);
    assert.equal(core.sampleFraction(2_000_000, 2), 1);
    assert.equal(core.sampleFraction(2_097_153, 2), 4194304 / 4194306);
});

test('adaptiveBins: clamp(round(2·cbrt(points)), 24, plotBins)', () => {
    assert.equal(core.adaptiveBins(8000, 320), 40, 'c2coop: 4,000 particles × 2');
    assert.equal(core.adaptiveBins(2_000_000, 320), 252);
    assert.equal(core.adaptiveBins(2_000_000, 200), 200, 'capped by the pixel rule');
    assert.equal(core.adaptiveBins(10, 320), 24);
    assert.equal(core.adaptiveBins(0, 320), 24);
    assert.equal(core.adaptiveBins(1e12, 512), 512);
    assert.equal(core.adaptiveBins(100, 16), 16, 'never above plotBins');
});

test('pooled statistics and per-axis statistics of the relabelled points', () => {
    const { latents, valid, layout } = d4;
    // pooledStats of one column is columnStats; of several, the statistics of their values together.
    assert.deepEqual(core.pooledStats([latents[3]], valid), core.columnStats(latents[3], valid));
    const values = [];
    for (const g of [0, 1, 2]) for (let i = 0; i < d4.n; i++) if (valid[i] && Number.isFinite(latents[g * 2][i])) values.push(latents[g * 2][i]);
    const pooled = core.pooledStats([latents[0], latents[2], latents[4]], valid);
    assert.equal(pooled.count, values.length);
    assert.ok(Math.abs(pooled.mean - values.reduce((a, b) => a + b, 0) / values.length) < 1e-12);
    assert.equal(pooled.min, Math.min(...values));
    assert.equal(pooled.max, Math.max(...values));
    const stats = core.axisStats(d4, layout, valid);
    assert.equal(stats.length, 18);
    const pc1 = core.pooledStats(Array.from({ length: 8 }, (_, g) => latents[2 * g]), valid);
    for (let g = 0; g < 8; g++) {
        assert.deepEqual(stats[2 * g], pc1, `s${g + 1}PC1 pools PC1's sites`);
        assert.deepEqual(stats[2 * g + 1], core.pooledStats(Array.from({ length: 8 }, (_, h) => latents[2 * h + 1]), valid));
    }
    assert.deepEqual(stats[16], core.columnStats(d4.siteSums[0], valid), 'ΣPC1 (trivial)');
    const signed = stats[17];
    assert.ok(Math.abs(signed.mean) < 1e-12, `Σ±PC2 mean ${signed.mean}`);
    assert.equal(signed.min, -signed.max);
    assert.equal(signed.count, 2 * core.columnStats(d4.siteSums[1], valid).count);
    assert.ok(Math.abs(signed.p005 + signed.p995) < 1e-9 * signed.max, 'symmetric percentiles');
    // One site: the columns' own statistics.
    const one = L.singleSiteLayout(3);
    const cols = synthetic(2000, 3, 4);
    assert.deepEqual(core.axisStats(cols, one, cols.valid), cols.latents.map(c => core.columnStats(c, cols.valid)));
});
