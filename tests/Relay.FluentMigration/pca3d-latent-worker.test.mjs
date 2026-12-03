// The pca3d latent worker's message handling (load, bin, evaluate, means, errors) and its worker glue.
// node --test pca3d-latent-worker.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const root = new URL('../../', import.meta.url);
const sources = new Map();
// Load a wwwroot module with its relative imports inlined (data: modules cannot resolve them).
async function moduleUrl(path, salt = '') {
    const key = path + salt;
    if (sources.has(key)) return sources.get(key);
    let source = await readFile(new URL(path, root), 'utf8');
    const dir = path.slice(0, path.lastIndexOf('/') + 1);
    for (const [, spec] of source.matchAll(/from\s+'(\.\/[^']+)'/g))
        source = source.replaceAll(`'${spec}'`, JSON.stringify(await moduleUrl(dir + spec.slice(2))));
    const url = `data:text/javascript;base64,${Buffer.from(source + salt).toString('base64')}`;
    sources.set(key, url);
    return url;
}
const load = async (name, salt) => import(await moduleUrl(`Refund/wwwroot/js/${name}`, salt));
const worker = await load('pca3d-latent-worker.js');
const core = await load('pca3d-latent-core.js');
const gates = await load('pca3d-gates.js');
const L = await load('pca3d-layout.js');
const { openNpz } = await load('npz-reader.js');
const client = await load('pca3d-latent.js');

function rng(seed) {
    let s = seed >>> 0;
    return () => (s = (Math.imul(s, 1664525) + 1013904223) >>> 0) / 4294967296;
}

function columns(n, K, seed = 2) {
    const r = rng(seed);
    return {
        particles: n, componentCount: K,
        latents: Array.from({ length: K }, () => Float32Array.from({ length: n }, () => (r() - 0.5) * 3)),
        valid: Uint8Array.from({ length: n }, () => (r() < 0.9 ? 1 : 0)),
        half: Int8Array.from({ length: n }, () => (r() < 0.5 ? 0 : 1)),
        amplitude: Float32Array.from({ length: n }, () => 0.5 + r())
    };
}

const clone = c => ({ ...c, latents: c.latents.map(a => a.slice()), valid: c.valid.slice(), half: c.half?.slice() ?? null, amplitude: c.amplitude?.slice() ?? null });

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

const closureGolden = JSON.parse(await readFile(new URL('Refund.Tests/TestData/pca3d/closure-gates-golden.json', root), 'utf8'));

/** A committed fixture as pca3d-data.js hands it over: columns plus the layout and the closure it was made from. */
async function fixture(name) {
    const folder = `Refund.Tests/TestData/pca3d/closure/${name}`;
    const bytes = new Uint8Array(await readFile(new URL(`${folder}/pca3d_embedding.npz`, root)));
    const archive = await openNpz('/api/file/embedding', { fetchImpl: rangeFetch(bytes) });
    const { data: embedding, shape: [n, D] } = await archive.readArray('embedding', { as: 'float32' });
    const summary = JSON.parse(await readFile(new URL(`${folder}/summary.json`, root), 'utf8'));
    const closure = summary.components.map(c => ({ rank: c.closure_rank, gram: c.closure_gram }));
    const layout = L.makeLayout({
        operators: (await archive.readArray('operators', { as: 'float64' })).data, generators: summary.latent_layout.generators, closure
    });
    assert.equal(embedding.length, n * D);
    return { name, layout, closure, golden: closureGolden.fixtures.find(f => f.name === name), archive, n, D };
}

async function fixtureColumns(f) {
    const { archive, n, D } = f;
    const { data: embedding } = await archive.readArray('embedding', { as: 'float32' });
    return {
        particles: n,
        latents: Array.from({ length: D }, (_, j) => Float32Array.from({ length: n }, (_, i) => embedding[i * D + j])),
        valid: (await archive.readArray('valid', { as: 'uint8' })).data,
        half: (await archive.readArray('half', { as: 'int8' })).data,
        amplitude: (await archive.readArray('amplitude', { as: 'float32' })).data
    };
}

const d4 = await fixture('d4'), c2 = await fixture('c2');
const d4Columns = await fixtureColumns(d4), c2Columns = await fixtureColumns(c2);

/** A handler loaded with a fixture through the wire layout the client sends. */
function loaded(f, cols, options) {
    const h = worker.createLatentWorkerHandler(options);
    const { reply } = h.handle({ type: 'load', id: 1, ...clone(cols), layout: client.layoutMessage(f.layout, f.closure) });
    assert.equal(reply.type, 'loaded', reply.message);
    return { h, reply };
}

const plain = means => means.map(m => (m === null ? null : Array.from(m)));

test('round 2: load replies with counts and per-column statistics of valid rows', () => {
    const h = worker.createLatentWorkerHandler();
    const c = columns(3000, 3);
    const { reply, transfer } = h.handle({ type: 'load', id: 1, ...clone(c) });
    assert.equal(reply.type, 'loaded');
    assert.equal(reply.id, 1);
    assert.equal(reply.particles, 3000);
    const validCount = c.valid.reduce((a, b) => a + b, 0);
    assert.equal(reply.validCount, validCount);
    let h0 = 0, h1 = 0;
    for (let i = 0; i < 3000; i++) if (c.valid[i]) (c.half[i] === 0 ? h0++ : h1++);
    assert.deepEqual(reply.halves, [h0, h1]);
    assert.equal(reply.axisStats.length, 3);
    assert.deepEqual(reply.axisStats[1], core.columnStats(c.latents[1], c.valid));
    assert.deepEqual(reply.amplitude, core.columnStats(c.amplitude, c.valid));
    assert.deepEqual(transfer, []);
    assert.equal(h.columns.layout.sites, 1);
});

test('load with a layout: the worker rebuilds it, characters included, and pools the axis statistics', () => {
    for (const f of [d4, c2]) {
        const cols = f === d4 ? d4Columns : c2Columns;
        const { h, reply } = loaded(f, cols);
        const layout = h.columns.layout;
        assert.deepEqual(Array.from(layout.characters), f.golden.characters, f.name);
        assert.deepEqual([...layout.characterStatus], f.golden.characterStatus);
        assert.equal(reply.particles, f.n);
        assert.equal(reply.axisStats.length, layout.axisCount);
        const siteSums = gates.siteSumArrays(cols.latents, layout);
        assert.deepEqual(h.columns.siteSums, siteSums);
        assert.deepEqual(reply.axisStats, core.axisStats({ latents: cols.latents, siteSums }, layout, cols.valid));
        // The characters survive the trip without the closure statistics too (derived from the layout).
        const { h: again } = (() => {
            const h2 = worker.createLatentWorkerHandler();
            h2.handle({ type: 'load', id: 1, ...clone(cols), layout: client.layoutMessage(f.layout) });
            return { h: h2 };
        })();
        assert.deepEqual(Array.from(again.columns.layout.characters), f.golden.characters);
    }
    const bad = worker.createLatentWorkerHandler().handle({
        type: 'load', id: 2, ...clone(c2Columns), layout: { ...client.layoutMessage(c2.layout), sites: 3 }
    }).reply;
    assert.equal(bad.type, 'error');
    assert.match(bad.message, /3 sites but its operators make 2/);
    const short = worker.createLatentWorkerHandler().handle({
        type: 'load', id: 3, ...clone(c2Columns), latents: c2Columns.latents.slice(0, 3), layout: client.layoutMessage(c2.layout)
    }).reply;
    assert.match(short.message, /latents must hold 4 columns/);
});

test('round 2: bin replies with the plot histogram and both marginals under the filters', () => {
    const h = worker.createLatentWorkerHandler();
    const c = columns(4000, 3, 9);
    h.handle({ type: 'load', id: 1, ...clone(c) });
    const extent = { x0: -1, x1: 1.2, y0: -0.8, y1: 1.4 };
    const filters = { validOnly: true, amplitudeMin: 0.8, halves: [1] };
    const { reply, transfer } = h.handle({ type: 'bin', id: 2, axisX: 2, axisY: 0, extent, binsX: 64, binsY: 32, filters });
    assert.equal(reply.type, 'binned');
    assert.equal(reply.id, 2);
    assert.deepEqual([reply.axisX, reply.axisY, reply.binsX, reply.binsY], [2, 0, 64, 32]);
    assert.deepEqual(reply.extent, extent);
    const mask = core.eligibleMask(c, filters);
    const want = core.binWithMarginals(c.latents[2], c.latents[0], mask, extent, 64, 32);
    assert.deepEqual(reply.counts, want.counts);
    assert.deepEqual(reply.marginX, want.marginX);
    assert.deepEqual(reply.marginY, want.marginY);
    assert.equal(reply.eligible, mask.reduce((a, b) => a + b, 0));
    assert.equal(reply.inside, want.inside);
    assert.deepEqual([reply.relabellings, reply.points, reply.sampledParticles, reply.sampleFraction], [1, reply.eligible, reply.eligible, 1]);
    assert.equal(transfer.length, 3);
    assert.ok(transfer.includes(reply.counts.buffer) && transfer.includes(reply.marginX.buffer) && transfer.includes(reply.marginY.buffer));

    const oneD = h.handle({ type: 'bin', id: 3, axisX: 1, axisY: null, extent: { x0: -2, x1: 2 }, binsX: 100, filters: {} }).reply;
    assert.equal(oneD.counts, null);
    assert.equal(oneD.marginY, null);
    assert.equal(oneD.axisY, null);
    assert.deepEqual(oneD.extent, { x0: -2, x1: 2 });
    assert.equal(oneD.max, oneD.marginXMax);
    assert.deepEqual(oneD.marginX, core.bin1D(c.latents[1], c.valid, -2, 2, 100).counts);
});

test('bin over relabellings: every eligible particle adds G points; above the point budget a sample of particles', () => {
    const { h } = loaded(d4, d4Columns);
    const layout = h.columns.layout;
    const filters = { validOnly: true, amplitudeMax: 1.3 };
    const mask = core.eligibleMask(d4Columns, filters);
    const E = mask.reduce((a, b) => a + b, 0);
    const extent = { x0: -2, x1: 2, y0: -2, y1: 2 };
    for (const [axisX, axisY] of [[0, 17], [16, 17], [1, 10], [17, null]]) {
        const reply = h.handle({ type: 'bin', id: 5, axisX, axisY, extent, binsX: 24, binsY: 24, filters }).reply;
        const want = core.binWithMarginals({ pairs: core.relabelledPairs(h.columns, layout, axisX, axisY), indices: core.maskIndices(mask) },
            extent, 24, 24);
        assert.deepEqual(reply.marginX, want.marginX);
        assert.deepEqual(reply.counts, want.counts);
        assert.deepEqual([reply.eligible, reply.relabellings, reply.points, reply.sampledParticles, reply.sampleFraction], [E, 8, 8 * E, E, 1]);
        const total = Array.from(reply.marginX).reduce((a, b) => a + b, 0);
        assert.ok(total <= 8 * E);
    }
    // A budget below E·G: the particles of the deterministic sample, all G points each.
    const budget = 200;
    const reply = h.handle({ type: 'bin', id: 6, axisX: 0, axisY: 17, extent: { x0: -9, x1: 9, y0: -9, y1: 9 }, binsX: 8, binsY: 8, filters, pointBudget: budget }).reply;
    const f = budget / (8 * E);
    assert.equal(reply.sampleFraction, f);
    const sample = core.sampleMask(d4.n, mask, f);
    assert.equal(reply.sampledParticles, sample.reduce((a, b) => a + b, 0));
    assert.equal(reply.inside, 8 * reply.sampledParticles, 'every point of a sampled particle lies in this extent');
    assert.equal(reply.points, 8 * E, 'points still counts every eligible particle');
    assert.equal(h.handle({ type: 'bin', id: 7, axisX: 0, axisY: 1, extent, binsX: 8, binsY: 8, pointBudget: 0 }).reply.type, 'error');
    assert.match(h.handle({ type: 'bin', id: 8, axisX: 18, axisY: 1, extent, binsX: 8, binsY: 8 }).reply.message, /out of range for 18 axes/);
});

test('eligibility masks are cached per filters (at most four)', () => {
    const h = worker.createLatentWorkerHandler();
    const c = columns(1000, 2, 4);
    h.handle({ type: 'load', id: 1, ...clone(c) });
    const extent = { x0: -2, x1: 2, y0: -2, y1: 2 };
    const results = [];
    for (const [id, filters] of [{}, { amplitudeMin: 0.7 }, { amplitudeMax: 1.2 }, { halves: [0] }, { halves: [1] }, {}, { amplitudeMin: 0.7 }].entries()) {
        const { reply } = h.handle({ type: 'bin', id, axisX: 0, axisY: 1, extent, binsX: 8, binsY: 8, filters });
        results.push(reply.eligible);
        assert.equal(reply.eligible, core.eligibleMask(c, filters).reduce((a, b) => a + b, 0));
    }
    assert.equal(results[0], results[5]);
    assert.equal(results[1], results[6]);
});

test('round 2: evaluate replies with the counts and gate means of evaluateSelection', () => {
    const h = worker.createLatentWorkerHandler();
    const c = columns(5000, 4, 6);
    h.handle({ type: 'load', id: 1, ...clone(c) });
    const selection = {
        gates: [
            { id: 'g1', shape: 'rect', axisX: 0, axisY: 1, rect: { x0: -0.5, x1: 0.8, y0: -1, y1: 0.2 } },
            { id: 'g2', shape: 'polygon', axisX: 2, axisY: 3, points: [[-1, -1], [1, -1], [0, 1.2]], invert: true },
            { id: 'g3', shape: 'slab', axisX: 3, slab: { lo: -0.3, hi: 0.4 } }
        ],
        combine: 'union', filters: { validOnly: true, amplitudeMin: 0.6, halves: [0] }
    };
    const { reply } = h.handle({ type: 'evaluate', id: 7, selection, withMeans: true });
    assert.equal(reply.type, 'evaluated');
    assert.equal(reply.id, 7);
    const direct = gates.evaluateSelection(selection, c);
    assert.deepEqual(reply.countsByPoses, direct.countsByPoses);
    assert.deepEqual(reply.invariantGates, [false, false, false]);
    // One site: both modes' means are round 2's.
    const r2 = core.gateMeans(c, direct.classes, 3);
    assert.deepEqual(plain(reply.gateMeansByPoses.repose), r2);
    assert.deepEqual(plain(reply.gateMeansByPoses.original), r2);
    assert.equal(reply.countsByPoses.repose.rows, 5000);
    assert.equal(h.handle({ type: 'evaluate', id: 8, selection }).reply.gateMeansByPoses, null, 'no means unless asked');
});

test('evaluate on the closure fixtures equals the golden in both pose modes, means included', () => {
    for (const f of [d4, c2]) {
        const { h } = loaded(f, f === d4 ? d4Columns : c2Columns);
        for (const [name, kase] of Object.entries(f.golden.cases)) {
            const { reply } = h.handle({ type: 'evaluate', id: 9, selection: kase.selection, withMeans: true });
            assert.equal(reply.type, 'evaluated', reply.message);
            assert.deepEqual(reply.invariantGates, kase.invariantGates, `${f.name}/${name}`);
            assert.equal(reply.countsByPoses.reposedRows, kase.modes.repose.reposedRows, `${f.name}/${name} re-posed rows`);
            for (const poses of ['repose', 'original']) {
                assert.deepEqual(reply.countsByPoses[poses], kase.modes[poses].counts, `${f.name}/${name} ${poses}`);
                assert.deepEqual(plain(reply.gateMeansByPoses[poses]), kase.modes[poses].gateMeans, `${f.name}/${name} ${poses} means`);
            }
        }
        // A non-canonical gate is refused.
        const bad = h.handle({ type: 'evaluate', id: 10, selection: { gates: [f.golden.canonicalization[0].gate] } }).reply;
        assert.equal(bad.type, 'error');
        assert.match(bad.message, /reads site \d first/);
    }
});

test('the hit cache: editing one gate rescans it only and gives the cold result; a filter change rescans nothing', () => {
    const { h } = loaded(d4, d4Columns);
    const kase = d4.golden.cases.mix;
    h.handle({ type: 'evaluate', id: 1, selection: kase.selection });
    assert.equal(h.counters.gateScans, 5);
    const edited = { ...kase.selection, gates: kase.selection.gates.map((g, i) => (i === 2 ? { ...g, points: g.points.map(([x, y]) => [x * 1.1, y]) } : g)) };
    const warm = h.handle({ type: 'evaluate', id: 2, selection: edited, withMeans: true }).reply;
    assert.equal(h.counters.gateScans, 6, 'one more scan');
    const cold = loaded(d4, d4Columns).h.handle({ type: 'evaluate', id: 3, selection: edited, withMeans: true }).reply;
    assert.deepEqual(warm.countsByPoses, cold.countsByPoses);
    assert.deepEqual(plain(warm.gateMeansByPoses.repose), plain(cold.gateMeansByPoses.repose));
    const filtered = { ...edited, filters: { validOnly: true, halves: [1], amplitudeMin: 0.75 } };
    const reply = h.handle({ type: 'evaluate', id: 4, selection: filtered }).reply;
    assert.equal(h.counters.gateScans, 6, 'no rescans for a filter change');
    assert.deepEqual(reply.countsByPoses, gates.evaluateSelection(filtered, { ...d4Columns }, { layout: d4.layout }).countsByPoses);
    // Back to the first selection: all from the cache.
    h.handle({ type: 'evaluate', id: 5, selection: kase.selection });
    assert.equal(h.counters.gateScans, 6);
    assert.equal(h.cachedGates, 6);
});

test('means: chunked over particles, equal to evaluate withMeans, and cancelled by a newer means or evaluate', async () => {
    const gatesUp = [];
    const yieldControl = () => new Promise(resolve => gatesUp.push(resolve));
    const { h } = loaded(c2, c2Columns, { yieldControl, meansChunk: 10 });
    const kase = c2.golden.cases.mix;
    const flush = async () => { while (gatesUp.length) { gatesUp.shift()(); await new Promise(r => setImmediate(r)); } };
    // Undisturbed: the same means as evaluate.
    const first = h.handle({ type: 'means', id: 1, selection: kase.selection });
    assert.equal(typeof first.then, 'function');
    await flush();
    const { reply } = await first;
    assert.equal(reply.type, 'means');
    for (const poses of ['repose', 'original'])
        assert.deepEqual(plain(reply.gateMeansByPoses[poses]), kase.modes[poses].gateMeans);
    // A newer means cancels the running one between chunks.
    const older = h.handle({ type: 'means', id: 2, selection: kase.selection });
    const newer = h.handle({ type: 'means', id: 3, selection: c2.golden.cases['sum-after-site'].selection });
    await flush();
    const [a, b] = await Promise.all([older, newer]);
    assert.deepEqual([a.reply.type, a.reply.aborted, a.reply.requestType], ['error', true, 'means']);
    assert.equal(b.reply.type, 'means');
    assert.deepEqual(plain(b.reply.gateMeansByPoses.repose), c2.golden.cases['sum-after-site'].modes.repose.gateMeans);
    // An evaluate cancels it too, and is answered at once.
    const running = h.handle({ type: 'means', id: 4, selection: kase.selection });
    const evaluated = h.handle({ type: 'evaluate', id: 5, selection: kase.selection }).reply;
    assert.equal(evaluated.type, 'evaluated');
    await flush();
    assert.equal((await running).reply.aborted, true);
});

test('errors reply with the request id and type; requests before load fail', () => {
    const h = worker.createLatentWorkerHandler();
    let { reply } = h.handle({ type: 'bin', id: 1, axisX: 0, axisY: 1, extent: { x0: 0, x1: 1, y0: 0, y1: 1 }, binsX: 4, binsY: 4 });
    assert.deepEqual({ ...reply, message: undefined }, { type: 'error', id: 1, requestType: 'bin', message: undefined });
    assert.match(reply.message, /before 'load'/);
    h.handle({ type: 'load', id: 2, ...clone(columns(10, 2)) });
    for (const bad of [
        { type: 'bin', id: 3, axisX: 2, axisY: 0, extent: { x0: 0, x1: 1, y0: 0, y1: 1 }, binsX: 4, binsY: 4 },
        { type: 'bin', id: 4, axisX: 0, axisY: 1, extent: { x0: 1, x1: 0, y0: 0, y1: 1 }, binsX: 4, binsY: 4 },
        { type: 'bin', id: 5, axisX: 0, axisY: 1, extent: { x0: 0, x1: 1, y0: 0, y1: 1 }, binsX: 0, binsY: 4 },
        { type: 'evaluate', id: 6, selection: { gates: [{ shape: 'blob', axisX: 0 }] } },
        { type: 'nonsense', id: 8 }
    ]) {
        ({ reply } = h.handle(bad));
        assert.equal(reply.type, 'error', JSON.stringify(bad));
        assert.equal(reply.id, bad.id);
        assert.equal(reply.requestType, bad.type);
        assert.ok(reply.message.length > 0);
    }
    ({ reply } = h.handle({ type: 'load', id: 9, particles: 3, componentCount: 2, latents: [new Float32Array(3)], valid: new Uint8Array(3) }));
    assert.equal(reply.type, 'error');
    ({ reply } = h.handle({ type: 'load', id: 10, particles: 3, componentCount: 1, latents: [[1, 2, 3]], valid: [1, 0, 1], half: null, amplitude: null }));
    assert.equal(reply.type, 'loaded', 'plain arrays are converted');
    assert.equal(reply.validCount, 2);
});

test('the worker glue answers messages with postMessage and transfers, means asynchronously', async () => {
    const posted = [];
    class FakeScope { postMessage(message, transfer) { posted.push({ message, transfer }); } }
    globalThis.WorkerGlobalScope = FakeScope;
    globalThis.self = new FakeScope();
    try {
        await load('pca3d-latent-worker.js', '\n// glue test');
        assert.equal(typeof self.onmessage, 'function');
        const c = columns(200, 2, 3);
        self.onmessage({ data: { type: 'load', id: 1, ...c } });
        self.onmessage({ data: { type: 'bin', id: 2, axisX: 0, axisY: 1, extent: { x0: -2, x1: 2, y0: -2, y1: 2 }, binsX: 16, binsY: 16, filters: {} } });
        assert.equal(posted[0].message.type, 'loaded');
        assert.equal(posted[1].message.type, 'binned');
        assert.equal(posted[1].transfer.length, 3);
        self.onmessage({ data: { type: 'means', id: 3, selection: { gates: [{ shape: 'slab', axisX: 0, slab: { lo: 0, hi: 1 } }] } } });
        await new Promise(r => setTimeout(r, 20));
        assert.equal(posted[2].message.type, 'means');
        assert.equal(posted[2].message.gateMeansByPoses.repose.length, 1);
    } finally {
        delete globalThis.WorkerGlobalScope;
        delete globalThis.self;
    }
});
