// The main-thread latent engine with a fake worker: transfers, latest-wins lanes, errors, dispose.
// node --test pca3d-latent.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const source = await readFile(new URL('../../Refund/wwwroot/js/pca3d-latent.js', import.meta.url), 'utf8');
const { createLatentEngine } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const gatesSource = await readFile(new URL('../../Refund/wwwroot/js/pca3d-gates.js', import.meta.url), 'utf8');
const gates = await import(`data:text/javascript;base64,${Buffer.from(gatesSource).toString('base64')}`);

/** A worker that records posts and replies only when told to. */
function fakeWorker() {
    const w = {
        posted: [], terminated: false, onmessage: null,
        postMessage(message, transfer = []) { this.posted.push({ message, transfer }); },
        terminate() { this.terminated = true; },
        reply(id, extra = {}) {
            const posted = this.posted.find(p => p.message.id === id);
            this.onmessage({ data: { type: replyType(posted.message.type), id, ...extra } });
        },
        last(type) { return this.posted.filter(p => p.message.type === type).at(-1); }
    };
    return w;
}
const replyType = t => ({ load: 'loaded', bin: 'binned', evaluate: 'evaluated' })[t];
const settle = () => new Promise(r => setImmediate(r));
function state(promise) {
    const s = { value: 'pending' };
    promise.then(v => { s.value = 'resolved'; s.result = v; }, e => { s.value = 'rejected'; s.error = e; });
    return s;
}

test('load posts the columns and transfers each buffer once', async () => {
    const w = fakeWorker();
    const engine = createLatentEngine({ createWorker: () => w });
    const shared = new ArrayBuffer(64);
    const columns = {
        particles: 4, componentCount: 2,
        latents: [new Float32Array(4), new Float32Array(4)],
        valid: new Uint8Array(shared, 0, 4), half: new Int8Array(shared, 8, 4), amplitude: null
    };
    const p = engine.load(columns);
    const { message, transfer } = w.posted[0];
    assert.equal(message.type, 'load');
    assert.equal(message.particles, 4);
    assert.equal(message.componentCount, 2);
    assert.equal(message.amplitude, null);
    assert.equal(transfer.length, 3);
    assert.ok(transfer.includes(columns.latents[0].buffer) && transfer.includes(columns.latents[1].buffer) && transfer.includes(shared));
    w.reply(message.id, { particles: 4 });
    assert.equal((await p).type, 'loaded');
});

test('bin is latest-wins: the in-flight request resolves, a replaced queued one rejects with AbortError', async () => {
    const w = fakeWorker();
    const engine = createLatentEngine({ createWorker: () => w });
    const params = x0 => ({ axisX: 0, axisY: 1, extent: { x0, x1: 1, y0: -1, y1: 1 }, binsX: 8, binsY: 8, filters: {} });
    const a = state(engine.bin(params(-1)));
    const b = state(engine.bin(params(-2)));
    const c = state(engine.bin(params(-3)));
    assert.equal(w.posted.length, 1, 'one bin in flight, one queued');
    await settle();
    assert.equal(b.value, 'rejected');
    assert.equal(b.error.name, 'AbortError');
    // Evaluate has its own lane.
    const e = state(engine.evaluate({ gates: [] }));
    assert.equal(w.posted.length, 2);
    w.reply(w.posted[0].message.id, { extent: { x0: -1 } });
    await settle();
    assert.equal(a.value, 'resolved');
    assert.equal(a.result.extent.x0, -1);
    assert.equal(w.posted.length, 3, 'the queued request is sent when the in-flight one settles');
    assert.equal(w.posted[2].message.extent.x0, -3);
    w.reply(w.posted[2].message.id, { extent: { x0: -3 } });
    w.reply(w.posted[1].message.id, { counts: { rows: 0 } });
    await settle();
    assert.equal(c.value, 'resolved');
    assert.equal(e.value, 'resolved');
    assert.equal(e.result.type, 'evaluated');
});

test('error replies reject with the worker message and release the lane', async () => {
    const w = fakeWorker();
    const engine = createLatentEngine({ createWorker: () => w });
    const a = state(engine.evaluate({ gates: [] }));
    const b = state(engine.evaluate({ gates: [] }));
    w.onmessage({ data: { type: 'error', id: w.posted[0].message.id, requestType: 'evaluate', message: 'boom' } });
    await settle();
    assert.equal(a.value, 'rejected');
    assert.equal(a.error.message, 'boom');
    assert.equal(a.error.requestType, 'evaluate');
    assert.equal(w.posted.length, 2);
    w.reply(w.posted[1].message.id);
    await settle();
    assert.equal(b.value, 'resolved');
    // Replies for unknown ids are ignored.
    w.onmessage({ data: { type: 'binned', id: 999 } });
});

test('a compiled selection is sent as the plain selection it was compiled from', () => {
    const w = fakeWorker();
    const engine = createLatentEngine({ createWorker: () => w });
    const raw = { gates: [{ shape: 'slab', axisX: 0, slab: { lo: 0, hi: 1 } }], combine: 'union', filters: { validOnly: true } };
    engine.evaluate(gates.compileSelection(raw, 2)).catch(() => {});
    const sent = w.posted[0].message.selection;
    assert.deepEqual(JSON.parse(JSON.stringify(sent)), raw);
    assert.equal(structuredClone(sent).gates[0].shape, 'slab');
    engine.dispose();
});

test('dispose terminates the worker and rejects in-flight and queued requests', async () => {
    const w = fakeWorker();
    const engine = createLatentEngine({ createWorker: () => w });
    const params = { axisX: 0, axisY: 1, extent: { x0: 0, x1: 1, y0: 0, y1: 1 }, binsX: 4, binsY: 4 };
    const a = state(engine.bin(params));
    const b = state(engine.bin(params));
    const l = state(engine.load({ particles: 0, componentCount: 1, latents: [new Float32Array(0)], valid: new Uint8Array(0) }));
    engine.dispose();
    await settle();
    assert.ok(w.terminated);
    for (const s of [a, b, l]) {
        assert.equal(s.value, 'rejected');
        assert.equal(s.error.name, 'AbortError');
    }
    await assert.rejects(engine.bin(params), { name: 'AbortError' });
    assert.equal(engine.disposed, true);
    engine.dispose();
});

test('a worker error rejects everything pending', async () => {
    const w = fakeWorker();
    const engine = createLatentEngine({ createWorker: () => w });
    const a = state(engine.evaluate({ gates: [] }));
    const b = state(engine.evaluate({ gates: [] }));
    w.onerror({ message: 'script failed', preventDefault() {} });
    await settle();
    assert.equal(a.value, 'rejected');
    assert.match(a.error.message, /script failed/);
    assert.equal(b.value, 'rejected');
    // The lane is free again.
    const c = state(engine.evaluate({ gates: [] }));
    assert.equal(w.posted.length, 2);
    w.reply(w.posted[1].message.id);
    await settle();
    assert.equal(c.value, 'resolved');
});

// ---------------------------------------------------------------------------------------------------------------------
// Round 3: layouts on the wire, evaluate withMeans, means (superseded at once), point budget.
// ---------------------------------------------------------------------------------------------------------------------

const { layoutMessage } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const layoutSource = await readFile(new URL('../../Refund/wwwroot/js/pca3d-layout.js', import.meta.url), 'utf8');
const L = await import(`data:text/javascript;base64,${Buffer.from(layoutSource).toString('base64')}`);
const vectors = JSON.parse(await readFile(new URL('../../Refund.Tests/TestData/pca3d/closure-vectors.json', import.meta.url), 'utf8'));
const replyOf = { ...{ load: 'loaded', bin: 'binned', evaluate: 'evaluated', means: 'means' } };

test('load sends the layout as {format, sites, generators, operators, closure}; the characters survive makeLayout', async () => {
    const closure = [{ rank: 8, gram: new Array(8).fill(0.1) }, { rank: 1, gram: [1, 1, -1, 1, -1, -1, 1, -1] }];
    const layout = L.makeLayout({ symmetry: 'D4', operators: vectors.groups.D4.operators, generators: 2, closure });
    const w = fakeWorker();
    const engine = createLatentEngine({ createWorker: () => w });
    const latents = Array.from({ length: 16 }, () => new Float32Array(3));
    const p = engine.load({ particles: 3, layout, latents, valid: new Uint8Array(3), half: null, amplitude: null });
    const { message, transfer } = w.posted[0];
    assert.deepEqual(Object.keys(message.layout).sort(), ['closure', 'format', 'generators', 'operators', 'sites', 'symmetry']);
    assert.deepEqual([message.layout.format, message.layout.sites, message.layout.generators, message.layout.symmetry], ['closure', 8, 2, 'D4']);
    assert.deepEqual(message.layout.operators, vectors.groups.D4.operators);
    assert.equal(message.componentCount, 16);
    assert.equal(transfer.length, 17);
    // Structured clone carries it, and the worker side rebuilds the same characters.
    const sent = structuredClone(message.layout);
    const rebuilt = L.makeLayout({ format: sent.format, operators: sent.operators, generators: sent.generators, closure: sent.closure });
    assert.deepEqual(Array.from(rebuilt.characters), Array.from(layout.characters));
    assert.deepEqual([...rebuilt.characterStatus], [...layout.characterStatus]);
    w.reply(message.id, { particles: 3 });
    await p;
    // The closure the layout was made from goes as given.
    engine.load({ particles: 3, layout, closure, latents, valid: new Uint8Array(3) }).catch(() => {});
    assert.deepEqual(w.posted[1].message.layout.closure, closure);
    // Without a layout: round 2's componentCount and no layout.
    engine.load({ particles: 3, componentCount: 2, latents: latents.slice(0, 2), valid: new Uint8Array(3) }).catch(() => {});
    assert.equal(w.posted[2].message.layout, null);
    assert.equal(w.posted[2].message.componentCount, 2);
    // One site: no closure statistics on the wire; a wire layout passes through.
    assert.equal(layoutMessage(L.singleSiteLayout(3, 'copies')).closure, null);
    const wire = { format: 'closure', sites: 2, generators: 1, operators: vectors.groups.C2.operators, closure: null };
    assert.equal(layoutMessage(wire), wire);
    assert.equal(layoutMessage(null), null);
    engine.dispose();
});

test('evaluate carries withMeans; bin carries a point budget when given', () => {
    const w = fakeWorker();
    const engine = createLatentEngine({ createWorker: () => w });
    engine.evaluate({ gates: [] }, { withMeans: true }).catch(() => {});
    assert.equal(w.posted[0].message.withMeans, true);
    w.reply(w.posted[0].message.id);
    engine.evaluate({ gates: [] }).catch(() => {});
    engine.bin({ axisX: 0, axisY: null, extent: { x0: 0, x1: 1 }, binsX: 4, pointBudget: 1000 }).catch(() => {});
    engine.bin({ axisX: 0, axisY: null, extent: { x0: 0, x1: 1 }, binsX: 4 }).catch(() => {});
    assert.equal(w.posted.at(-1).message.pointBudget, 1000);
    engine.dispose();
});

test('means is posted at once; a replaced means rejects with AbortError, also when its reply comes anyway', async () => {
    const w = fakeWorker();
    w.reply = function (id, extra = {}) {
        const posted = this.posted.find(p => p.message.id === id);
        this.onmessage({ data: { type: replyOf[posted.message.type], id, ...extra } });
    };
    const engine = createLatentEngine({ createWorker: () => w });
    const a = state(engine.means({ gates: [] }));
    const b = state(engine.means({ gates: [] }));
    assert.equal(w.posted.length, 2, 'both posted: the worker stops the older one');
    // The worker stopped a: an aborted error reply.
    w.onmessage({ data: { type: 'error', id: w.posted[0].message.id, requestType: 'means', aborted: true, message: 'replaced' } });
    w.reply(w.posted[1].message.id, { gateMeansByPoses: { repose: [], original: [] } });
    await settle();
    assert.equal(a.value, 'rejected');
    assert.equal(a.error.name, 'AbortError');
    assert.equal(b.value, 'resolved');
    assert.equal(b.result.type, 'means');
    // A means whose reply arrives after a newer one was asked for is stale: AbortError.
    const c = state(engine.means({ gates: [] }));
    const d = state(engine.means({ gates: [] }));
    w.reply(w.posted[2].message.id, { gateMeansByPoses: { repose: [], original: [] } });
    await settle();
    assert.equal(c.value, 'rejected');
    assert.equal(c.error.name, 'AbortError');
    assert.equal(d.value, 'pending');
    // An evaluate posted meanwhile has its own lane; the worker's aborted reply for the means rejects it.
    const e = state(engine.evaluate({ gates: [] }));
    assert.equal(w.posted.at(-1).message.type, 'evaluate');
    w.onmessage({ data: { type: 'error', id: w.posted[3].message.id, requestType: 'means', aborted: true, message: 'replaced' } });
    w.reply(w.posted[4].message.id, { countsByPoses: {} });
    await settle();
    assert.equal(d.value, 'rejected');
    assert.equal(d.error.name, 'AbortError');
    assert.equal(e.value, 'resolved');
    // An ordinary error of a means rejects with the worker's message.
    const f = state(engine.means({ gates: [] }));
    w.onmessage({ data: { type: 'error', id: w.posted[5].message.id, requestType: 'means', message: 'boom' } });
    await settle();
    assert.equal(f.value, 'rejected');
    assert.equal(f.error.message, 'boom');
    // dispose rejects a pending means.
    const g = state(engine.means({ gates: [] }));
    engine.dispose();
    await settle();
    assert.equal(g.error.name, 'AbortError');
});
