// Basis (morph) mode of IsosurfaceViewer and the greyscale slice helper:
// node --test tests/Relay.FluentMigration/isosurface-basis.test.mjs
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
const load = async (name) => import(await moduleUrl(`Refund/wwwroot/js/${name}`));
const basis = await load('isosurface-basis.js');
const slices = await load('map-slices.js');
const mc = await load('marching-cubes.js');
const worker = await load('isosurface-basis-worker.js');

// ── Fixtures ────────────────────────────────────────────────────────────────

function random(seed) {
    let s = seed >>> 0;
    return () => ((s = (s * 1664525 + 1013904223) >>> 0) / 4294967296) * 2 - 1;
}
function randomVolume(n, seed, scale = 1) {
    const r = random(seed), v = new Float32Array(n);
    for (let i = 0; i < n; i++) v[i] = scale * r();
    return v;
}
// A ball of density 1 (radius r voxels) in an n³ box, smooth enough to contour.
function ball(n, r, cx = (n - 1) / 2, cy = cx, cz = cx) {
    const v = new Float32Array(n * n * n);
    for (let z = 0; z < n; z++) for (let y = 0; y < n; y++) for (let x = 0; x < n; x++)
        v[(z * n + y) * n + x] = Math.max(0, 1 - Math.hypot(x - cx, y - cy, z - cz) / r);
    return v;
}
function sphereMask(n, r) {
    const m = new Float32Array(n * n * n), c = (n - 1) / 2;
    for (let z = 0; z < n; z++) for (let y = 0; y < n; y++) for (let x = 0; x < n; x++)
        m[(z * n + y) * n + x] = Math.hypot(x - c, y - c, z - c) < r ? 1 : 0;
    return m;
}
// Minimal MRC writer: mode 2 (float32) or mode 1 (int16), cubic voxels.
function mrc(data, dims, pixelSize, mode = 2) {
    const bytes = mode === 2 ? 4 : 2;
    const buffer = new ArrayBuffer(1024 + data.length * bytes);
    const view = new DataView(buffer);
    view.setInt32(0, dims.x, true); view.setInt32(4, dims.y, true); view.setInt32(8, dims.z, true);
    view.setInt32(12, mode, true);
    view.setInt32(28, dims.x, true); view.setInt32(32, dims.y, true); view.setInt32(36, dims.z, true);
    view.setFloat32(40, dims.x * pixelSize, true); view.setFloat32(44, dims.y * pixelSize, true); view.setFloat32(48, dims.z * pixelSize, true);
    view.setInt32(64, 1, true); view.setInt32(68, 2, true); view.setInt32(72, 3, true);
    for (let i = 0; i < data.length; i++) {
        if (mode === 2) view.setFloat32(1024 + 4 * i, data[i], true);
        else view.setInt16(1024 + 2 * i, data[i], true);
    }
    return buffer;
}
function fileServer(files) {
    const requests = [];
    const fetch = async (url, init) => {
        requests.push(url);
        const buffer = files[url];
        if (!buffer) return new Response('missing', { status: 404, statusText: 'Not Found' });
        assert.ok(init?.signal, 'every basis fetch is abortable');
        return new Response(buffer.slice(0), { headers: { 'Content-Length': String(buffer.byteLength) } });
    };
    return { fetch, requests };
}
function reference(mean, components, z) {
    const out = new Float64Array(mean.length);
    for (let i = 0; i < mean.length; i++) {
        let v = mean[i];
        for (let k = 0; k < components.length; k++) v += (z[k] ?? 0) * components[k][i];
        out[i] = v;
    }
    return out;
}
function maxAbsDiff(a, b) {
    let d = 0;
    for (let i = 0; i < a.length; i++) d = Math.max(d, Math.abs(a[i] - b[i]));
    return d;
}

// ── Composition ─────────────────────────────────────────────────────────────

test('composeInto matches mean + Σ z·component for every group size, skipping zeros', () => {
    const n = 1000;
    const mean = randomVolume(n, 1, 5);
    for (const K of [0, 1, 2, 3, 4, 5, 8, 9]) {
        const components = Array.from({ length: K }, (_, k) => randomVolume(n, 10 + k));
        const z = Array.from({ length: K }, (_, k) => (k % 3 === 1 ? 0 : 0.7 * (k + 1) - 2));
        const out = basis.composeInto(new Float32Array(n), mean, components, z);
        assert.ok(maxAbsDiff(out, reference(mean, components, z)) < 1e-5, `K=${K}`);
    }
    // All-zero (or missing) coefficients reproduce the mean exactly
    const components = [randomVolume(n, 3), randomVolume(n, 4)];
    assert.deepEqual(basis.composeInto(new Float32Array(n), mean, components, [0, 0]), mean);
    assert.deepEqual(basis.composeInto(new Float32Array(n), mean, components, []), mean);
    // A short z leaves the remaining components out
    const one = basis.composeInto(new Float32Array(n), mean, components, [2]);
    assert.ok(maxAbsDiff(one, reference(mean, components, [2, 0])) < 1e-5);
    assert.throws(() => basis.composeInto(new Float32Array(n), mean, [new Float32Array(5)], [1]), /different size/);
});

test('latent vectors are padded with zeros, never truncated, and must be finite', () => {
    assert.deepEqual([...basis.normalizeLatent([1, -2], 4)], [1, -2, 0, 0]);
    assert.deepEqual([...basis.normalizeLatent(new Float32Array([0.5]), 1)], [0.5]);
    assert.deepEqual([...basis.normalizeLatent(null, 2)], [0, 0]);
    assert.throws(() => basis.normalizeLatent([1, 2, 3], 2), /3 coordinates but the basis has 2/);
    assert.throws(() => basis.normalizeLatent([1, NaN], 2), /coordinate 2 is not a finite number/);
    assert.equal(basis.latentKey(new Float64Array([1, 0.25, -3])), '1,0.25,-3');
    assert.notEqual(basis.latentKey([0.1, 0.2]), basis.latentKey([0.1, 0.20000001]));
});

// ── σ thresholds ────────────────────────────────────────────────────────────

test('σ thresholds use the mean map inside the mask (mask > 0.5) and are fixed per basis', () => {
    const mean = new Float32Array([1, 2, 3, 4, 100, -50]);
    const mask = new Float32Array([1, 1, 0.6, 0.51, 0.5, 0]); // 0.5 itself is outside
    const stats = basis.maskedStats(mean, mask);
    assert.equal(stats.count, 4);
    assert.equal(stats.mean, 2.5);
    assert.ok(Math.abs(stats.std - Math.sqrt(1.25)) < 1e-12);
    assert.equal(stats.min, 1);
    assert.equal(stats.max, 4);
    assert.ok(Math.abs(stats.rms - Math.sqrt(30 / 4)) < 1e-12);
    assert.equal(basis.sigmaToThreshold(0, stats), 2.5);
    assert.ok(Math.abs(basis.sigmaToThreshold(2, stats) - (2.5 + 2 * Math.sqrt(1.25))) < 1e-12);
    assert.ok(Math.abs(basis.thresholdToSigma(basis.sigmaToThreshold(-1.3, stats), stats) + 1.3) < 1e-12);
    assert.equal(basis.thresholdToSigma(5, { mean: 1, std: 0 }), 0);
    // Without a mask: all voxels
    assert.equal(basis.maskedStats(new Float32Array([1, 3])).mean, 2);
    assert.equal(basis.maskedStats(mean, new Float32Array(6)).count, 0);
    assert.throws(() => basis.maskedStats(mean, new Float32Array(2)), /different sizes/);
});

test('grids must match in dimensions and voxel size', () => {
    const a = { dims: { x: 4, y: 4, z: 4 }, pixelSize: { x: 1.1, y: 1.1, z: 1.1 } };
    basis.checkSameGrid(a, { dims: { x: 4, y: 4, z: 4 }, pixelSize: { x: 1.1 * (1 + 1e-6), y: 1.1, z: 1.1 } }, 'c');
    assert.throws(() => basis.checkSameGrid(a, { dims: { x: 4, y: 4, z: 5 }, pixelSize: a.pixelSize }, 'component 2'),
        /component 2 is 4×4×5 voxels but the mean map is 4×4×4/);
    assert.throws(() => basis.checkSameGrid(a, { dims: a.dims, pixelSize: { x: 1.1, y: 1.2, z: 1.1 } }, 'mask'),
        /mask has 1.2 Å voxels along y/);
});

// ── Block bounds for contouring ─────────────────────────────────────────────

test('composed block bounds contain every composite voxel and contour like exact block ranges', () => {
    const n = 20, dims = { x: n, y: n, z: n }, ps = { x: 1.5, y: 1.5, z: 1.5 };
    const mean = ball(n, 7);
    const components = [ball(n, 4, 6, 9, 10), ball(n, 3, 13, 9, 9), randomVolume(n ** 3, 9, 0.05)];
    const meanBlocks = mc.buildBlockMinMax(mean, dims);
    const componentBlocks = components.map((c) => mc.buildBlockMinMax(c, dims));
    for (const z of [[0, 0, 0], [0.8, -0.6, 1], [-1.5, 2, -3]]) {
        const composite = basis.composeInto(new Float32Array(n ** 3), mean, components, z);
        const bounds = basis.composeBlockBounds(meanBlocks, componentBlocks, z);
        const exact = mc.buildBlockMinMax(composite, dims);
        for (let b = 0; b < exact.minMax.length; b += 2) {
            assert.ok(bounds.minMax[b] <= exact.minMax[b], `block ${b / 2} lower bound`);
            assert.ok(bounds.minMax[b + 1] >= exact.minMax[b + 1], `block ${b / 2} upper bound`);
        }
        for (const threshold of [0.2, 0.45]) {
            const a = mc.marchingCubes(composite, dims, ps, threshold, { blocks: exact });
            const c = mc.marchingCubes(composite, dims, ps, threshold, { blocks: bounds, trim: false });
            assert.ok(a.vertexCount > 0);
            assert.equal(c.vertexCount, a.vertexCount);
            assert.deepEqual(c.positions.subarray(0, c.vertexCount * 3), a.positions);
        }
    }
});

test('marching cubes puts a ball surface at the threshold radius in Angstroms', () => {
    const n = 24, dims = { x: n, y: n, z: n }, ps = { x: 2, y: 2, z: 2 };
    const volume = ball(n, 10, n / 2, n / 2, n / 2); // centred so Å positions are radius-centred
    const { positions, normals, vertexCount } = mc.marchingCubes(volume, dims, ps, 0.5, { blocks: mc.buildBlockMinMax(volume, dims) });
    assert.ok(vertexCount > 300 && vertexCount % 3 === 0);
    for (let v = 0; v < vertexCount; v++) {
        const [x, y, z] = positions.subarray(v * 3, v * 3 + 3);
        const r = Math.hypot(x, y, z);
        assert.ok(Math.abs(r - 10) < 0.5, `vertex ${v} at ${r} Å`); // density 0.5 at 5 voxels = 10 Å
        const outward = (x * normals[v * 3] + y * normals[v * 3 + 1] + z * normals[v * 3 + 2]) / r;
        assert.ok(outward > 0.9, 'normals point out of the density');
    }
    const grown = mc.marchingCubes(volume, dims, ps, 0.5, { trim: false, capacityHint: 3 });
    assert.equal(grown.vertexCount, vertexCount);
    assert.ok(grown.positions.length >= vertexCount * 3);
});

// ── Latest-wins coalescing ──────────────────────────────────────────────────

test('latest wins: one request in flight, newer requests replace the queued one', () => {
    const sent = [];
    const gate = basis.createLatestWins((seq, payload) => sent.push({ seq, payload }));
    assert.equal(gate.submit('a'), 1);
    assert.equal(gate.submit('b'), 0);
    assert.equal(gate.submit('c'), 0);
    assert.deepEqual(sent.map((s) => s.payload), ['a']);
    assert.ok(gate.busy && gate.hasQueued);
    assert.equal(gate.queuedPayload, 'c');

    // The in-flight result is applied (it is newer than anything shown) and 'c' goes out
    assert.equal(gate.settle(1), 'a');
    assert.deepEqual(sent.map((s) => s.payload), ['a', 'c']);
    assert.equal(gate.settle(1), null, 'a repeated reply is stale');
    assert.equal(gate.settle(7), null, 'an unknown reply is stale');
    assert.equal(gate.settle(2), 'c');
    assert.ok(!gate.busy && !gate.hasQueued);
    assert.deepEqual(sent.map((s) => s.payload), ['a', 'c'], "'b' was never computed");
});

test('invalidated requests are dropped, and nothing new is sent until they settle', () => {
    const sent = [];
    const gate = basis.createLatestWins((seq, payload) => sent.push({ seq, payload }));
    gate.submit('old');
    gate.submit('old-queued');
    gate.invalidate(); // e.g. a new basis
    assert.ok(!gate.hasQueued);
    assert.equal(gate.submit('new'), 0, 'still one in flight: the worker is busy with the old one');
    assert.equal(gate.settle(1), null, 'the old result is stale');
    assert.deepEqual(sent.map((s) => s.payload), ['old', 'new']);
    assert.equal(gate.settle(2), 'new');

    // A dead worker never replies: abandon frees the gate
    gate.submit('lost');
    gate.abandon();
    assert.equal(gate.submit('retry'), 4);
    assert.equal(gate.settle(3), null);
    assert.equal(gate.settle(4), 'retry');
});

test('abandon drops the queued request too, so it never lands after a newer one', () => {
    const sent = [];
    const gate = basis.createLatestWins((seq, payload) => sent.push({ seq, payload }));
    gate.submit('A');
    gate.submit('B'); // queued behind A
    gate.abandon(); // the worker failed: A gets no reply
    assert.ok(!gate.busy && !gate.hasQueued);
    const c = gate.submit('C');
    assert.equal(gate.settle(c), 'C');
    assert.ok(!gate.busy);
    assert.deepEqual(sent.map((s) => s.payload), ['A', 'C'], "'B' is never sent after 'C'");
});

// ── Worker engine ───────────────────────────────────────────────────────────

const N = 16, DIMS = { x: N, y: N, z: N }, PS = 1.25;
function basisFixture({ K = 3, componentDims = DIMS, componentPixelSize = PS } = {}) {
    const mean = ball(N, 6);
    const components = Array.from({ length: K }, (_, k) => ball(N, 3, 5 + 2 * k, 8, 7));
    const mask = sphereMask(N, 7);
    const files = {
        'https://relay.test/api/file/mean': mrc(mean, DIMS, PS),
        'https://relay.test/api/file/mask': mrc(mask, DIMS, PS)
    };
    components.forEach((c, k) => {
        const data = componentDims === DIMS || k < K - 1 ? c : new Float32Array(componentDims.x * componentDims.y * componentDims.z);
        files[`https://relay.test/api/file/c${k}`] = mrc(data, k < K - 1 ? DIMS : componentDims, k < K - 1 ? PS : componentPixelSize);
    });
    const message = {
        type: 'loadBasis', basisId: 1, meanUrl: 'https://relay.test/api/file/mean',
        componentUrls: components.map((_, k) => `https://relay.test/api/file/c${k}`),
        maskUrl: 'https://relay.test/api/file/mask'
    };
    return { mean, components, mask, files, message };
}
async function loadedEngine(fixture = basisFixture()) {
    const posted = [];
    const server = fileServer(fixture.files);
    const engine = worker.createBasisEngine((msg, transfer) => posted.push({ msg, transfer }), { fetch: server.fetch });
    await engine.handle(fixture.message);
    return { engine, posted, server, ...fixture };
}

test('the worker loads the basis itself, checks grids and reports σ statistics', async () => {
    const { engine, posted, server, mean, mask } = await loadedEngine();
    assert.equal(server.requests.length, 5);
    const loaded = posted.map((p) => p.msg).find((m) => m.type === 'basisLoaded');
    assert.ok(loaded, JSON.stringify(posted.map((p) => p.msg)));
    assert.deepEqual(loaded.dims, DIMS);
    assert.ok(Math.abs(loaded.pixelSize.x - PS) < 1e-6);
    assert.equal(loaded.componentCount, 3);
    assert.equal(loaded.hasMask, true);
    const expected = basis.maskedStats(mean, mask);
    assert.equal(loaded.maskedStats.count, expected.count);
    assert.ok(Math.abs(loaded.maskedStats.mean - expected.mean) < 1e-12);
    assert.ok(Math.abs(loaded.maskedStats.std - expected.std) < 1e-12);
    assert.equal(loaded.componentStats.length, 3);
    assert.deepEqual(loaded.meanStats, basis.volumeStats(mean));
    // Float32 maps are views into the fetched file (no decode copy)
    assert.equal(engine.basis.mean.byteOffset, 1024);
});

test('a basis whose maps disagree on the grid is refused', async () => {
    for (const [options, pattern] of [
        [{ componentDims: { x: N, y: N, z: N + 2 } }, /component 3 is 16×16×18 voxels/],
        [{ componentPixelSize: 1.3 }, /component 3 has 1\.3 Å voxels along x but the mean map has 1\.25 Å/]
    ]) {
        const { engine, posted } = await loadedEngine(basisFixture(options));
        const error = posted.map((p) => p.msg).find((m) => m.type === 'basisError');
        assert.match(error?.message ?? '', pattern);
        assert.equal(engine.basis, null);
    }
    const fixture = basisFixture();
    fixture.files['https://relay.test/api/file/mask'] = mrc(new Float32Array(N ** 3).fill(0.5), DIMS, PS);
    const { posted } = await loadedEngine(fixture);
    assert.match(posted.map((p) => p.msg).find((m) => m.type === 'basisError').message, /mask selects no voxels/);
});

test('compose replies with the contour at the fixed σ threshold and transfers its buffers', async () => {
    const { engine, posted, mean, components, mask } = await loadedEngine();
    const stats = basis.maskedStats(mean, mask);
    posted.length = 0;
    const z = [0.5, -0.25, 0.75];
    engine.handle({ type: 'compose', seq: 1, basisId: 1, z, sigma: 1, wantMesh: true });
    const { msg, transfer } = posted.pop();
    assert.equal(msg.type, 'composed');
    assert.equal(msg.seq, 1);
    assert.ok(Math.abs(msg.threshold - (stats.mean + stats.std)) < 1e-12);
    assert.ok(maxAbsDiff(engine.basis.composite, reference(mean, components, z)) < 1e-6);
    // Same mesh as contouring the reference composite directly
    const expected = mc.marchingCubes(new Float32Array(reference(mean, components, z)), DIMS, { x: PS, y: PS, z: PS }, msg.threshold);
    assert.equal(msg.vertexCount, expected.vertexCount);
    assert.ok(msg.vertexCount > 0 && msg.positions.length >= msg.vertexCount * 3);
    assert.ok(maxAbsDiff(msg.positions.subarray(0, msg.vertexCount * 3), expected.positions) < 1e-4);
    assert.deepEqual(transfer, [msg.positions.buffer, msg.normals.buffer]);
    assert.equal(msg.volume, null);
    for (const key of ['compose', 'blocks', 'contour', 'total']) assert.ok(msg.timings[key] >= 0);

    // A threshold change re-contours the same composite: no new composition
    const composite = engine.basis.composite, key = engine.basis.compositeKey, blocks = engine.basis.blocks;
    engine.handle({ type: 'compose', seq: 2, basisId: 1, z, sigma: 0.2 });
    const reply = posted.pop().msg;
    assert.ok(Math.abs(reply.threshold - (stats.mean + 0.2 * stats.std)) < 1e-12);
    assert.ok(reply.vertexCount > msg.vertexCount, 'a lower threshold gives a larger surface');
    assert.equal(engine.basis.compositeKey, key);
    assert.equal(engine.basis.composite, composite);
    assert.equal(engine.basis.blocks, blocks, 'block bounds are reused too');

    // 2D view: the composite volume only, as a copy the worker keeps its own version of
    engine.handle({ type: 'compose', seq: 3, basisId: 1, z: [1], sigma: 1, wantMesh: false, wantVolume: true });
    const volume = posted.pop();
    assert.equal(volume.msg.positions, null);
    assert.ok(maxAbsDiff(volume.msg.volume, reference(mean, components, [1])) < 1e-6);
    assert.notEqual(volume.msg.volume, engine.basis.composite);
    assert.deepEqual(volume.transfer, [volume.msg.volume.buffer]);

    // What the viewer's 2D mode asks for: only the displayed slice of the composite
    for (const [axis, index] of [['xy', 3], ['xz', 9], ['yz', null]]) {
        engine.handle({ type: 'compose', seq: 4, basisId: 1, z: [0.5, 1], sigma: 1, wantMesh: false, wantSlice: { axis, index } });
        const { msg: reply, transfer: moved } = posted.pop();
        assert.equal(reply.positions, null);
        assert.equal(reply.volume, null);
        const expected = slices.extractSlice(new Float32Array(reference(mean, components, [0.5, 1])), DIMS, axis, index);
        assert.deepEqual([reply.slice.axis, reply.slice.index, reply.slice.width, reply.slice.height],
            [axis, expected.index, expected.width, expected.height]);
        assert.ok(maxAbsDiff(reply.slice.data, expected.data) < 1e-6);
        assert.equal(reply.slice.data.length, N * N, 'a slice, not the volume');
        assert.deepEqual(moved, [reply.slice.data.buffer]);
        assert.notEqual(reply.slice.data.buffer, engine.basis.composite.buffer);
    }
    engine.handle({ type: 'compose', seq: 5, basisId: 1, z: [0.5, 1], sigma: 1, wantMesh: false, wantSlice: { axis: 'xy', index: N } });
    assert.equal(posted.pop().msg.type, 'composeError');
});

test('compose failures always reply so the gate is released', async () => {
    const { engine, posted } = await loadedEngine();
    posted.length = 0;
    engine.handle({ type: 'compose', seq: 5, basisId: 99, z: [], sigma: 1 });
    engine.handle({ type: 'compose', seq: 6, basisId: 1, z: [1, 2, 3, 4], sigma: 1 });
    engine.handle({ type: 'compose', seq: 7, basisId: 1, z: [], sigma: NaN });
    assert.deepEqual(posted.map((p) => [p.msg.type, p.msg.seq]), [['composeError', 5], ['composeError', 6], ['composeError', 7]]);
    assert.match(posted[0].msg.message, /Basis not loaded/);
    assert.match(posted[1].msg.message, /4 coordinates but the basis has 3/);
});

test('slices of basis maps are cut in the worker', async () => {
    const { engine, posted, mean, components } = await loadedEngine();
    posted.length = 0;
    engine.handle({ type: 'slice', requestId: 1, basisId: 1, source: 'mean', axis: 'xz', index: 3 });
    engine.handle({ type: 'slice', requestId: 2, basisId: 1, source: 2, axis: 'yz' });
    engine.handle({ type: 'compose', seq: 1, basisId: 1, z: [0, 1], sigma: 1, wantMesh: false });
    engine.handle({ type: 'slice', requestId: 3, basisId: 1, source: 'composite', axis: 'xy' });
    engine.handle({ type: 'slice', requestId: 4, basisId: 1, source: 3, axis: 'xy' });
    const [a, b, , c, d] = posted.map((p) => p.msg);
    assert.deepEqual(a.data, slices.extractSlice(mean, DIMS, 'xz', 3).data);
    assert.equal(b.index, N / 2);
    assert.deepEqual(b.data, slices.extractSlice(components[2], DIMS, 'yz').data);
    assert.ok(maxAbsDiff(c.data, slices.extractSlice(new Float32Array(reference(mean, components, [0, 1])), DIMS, 'xy').data) < 1e-6);
    assert.equal(d.type, 'sliceError');
    assert.match(d.message, /Unknown slice source 3/);
});

test('a superseded load reports nothing and the latest basis wins', async () => {
    const fixture = basisFixture();
    const server = fileServer(fixture.files);
    let release, firstSignal = null;
    const gate = new Promise((resolve) => { release = resolve; });
    const posted = [];
    const engine = worker.createBasisEngine((msg) => posted.push(msg), {
        fetch: async (url, init) => {
            firstSignal ??= init.signal;
            if (init.signal === firstSignal) await gate; // the first load stalls mid-download
            if (init.signal.aborted) throw Object.assign(new Error('aborted'), { name: 'AbortError' });
            return server.fetch(url, init);
        }
    });
    const first = engine.handle(fixture.message);
    const second = engine.handle({ ...fixture.message, basisId: 2 });
    assert.ok(firstSignal.aborted, 'the second load aborts the first');
    release();
    await Promise.all([first, second]);
    assert.deepEqual(posted.filter((m) => m.type !== 'basisProgress').map((m) => [m.type, m.basisId]), [['basisLoaded', 2]]);
    assert.equal(engine.basis.id, 2);
});

test('end to end: rapid latent changes compute the first and the last state only', async () => {
    const fixture = basisFixture();
    const server = fileServer(fixture.files);
    const replies = [];
    const engine = worker.createBasisEngine((msg) => replies.push(msg), { fetch: server.fetch });
    await engine.handle(fixture.message);

    // Requests reach the engine asynchronously, as postMessage would deliver them
    const inbox = [];
    const gate = basis.createLatestWins((seq, payload) => inbox.push({ type: 'compose', seq, ...payload }));
    const applied = [];
    const pump = async () => {
        while (inbox.length) {
            await new Promise((resolve) => setImmediate(resolve));
            engine.handle(inbox.shift());
            const reply = replies.at(-1);
            const payload = gate.settle(reply.seq);
            if (payload) applied.push(payload.z);
        }
    };

    const states = Array.from({ length: 10 }, (_, i) => [i / 10, -i / 20, 0.3]);
    for (const z of states) gate.submit({ basisId: 1, z, sigma: 1 });
    await pump();
    assert.deepEqual(applied, [states[0], states[9]]);
    assert.equal(replies.filter((m) => m.type === 'composed').length, 2, 'states 1..8 were never composed');
    const last = replies.at(-1);
    const expected = mc.marchingCubes(new Float32Array(reference(fixture.mean, fixture.components, states[9])),
        DIMS, { x: PS, y: PS, z: PS }, last.threshold);
    assert.equal(last.vertexCount, expected.vertexCount);

    // Interleaved: a request arrives while one is being computed
    applied.length = 0;
    gate.submit({ basisId: 1, z: [0.1], sigma: 1 });
    await new Promise((resolve) => setImmediate(resolve));
    gate.submit({ basisId: 1, z: [0.2], sigma: 1 });
    gate.submit({ basisId: 1, z: [0.3], sigma: 1 });
    await pump();
    assert.deepEqual(applied, [[0.1], [0.3]]);

    // A new basis invalidates whatever was in flight: its result is dropped
    applied.length = 0;
    gate.submit({ basisId: 1, z: [1], sigma: 1 });
    gate.invalidate();
    gate.submit({ basisId: 1, z: [2], sigma: 1 });
    await pump();
    assert.deepEqual(applied, [[2]]);
});

test('MRC decoding keeps float32 data in place and converts other modes', () => {
    const data = new Float32Array([1.5, -2, 3, 4, 5, 6, 7, 8]);
    const buffer = mrc(data, { x: 2, y: 2, z: 2 }, 1);
    const decoded = worker.decodeVolume(buffer, 'm');
    assert.equal(decoded.data.buffer, buffer);
    assert.deepEqual(decoded.data, data);
    const shorts = worker.decodeVolume(mrc([1, -2, 3, 4, 5, 6, 7, 8], { x: 2, y: 2, z: 2 }, 1, 1), 'm');
    assert.deepEqual([...shorts.data], [1, -2, 3, 4, 5, 6, 7, 8]);
    assert.throws(() => worker.decodeVolume(buffer.slice(0, 1030), 'short map'), /short map is truncated/);
    assert.throws(() => worker.decodeVolume(new ArrayBuffer(100), 'tiny'), /too short/);
});

// ── Symmetry: S(z) = m + Σ_g h_g·(Σ_k z[gK+k] V_k) and the hover plane ─────

const rotate = await load('symmetry-rotate.js');
const layouts = await load('pca3d-layout.js');
const testData = (path) => new URL(`Refund.Tests/TestData/pca3d/${path}`, root);
const fileBuffer = async (path) => { const b = await readFile(testData(path)); return b.buffer.slice(b.byteOffset, b.byteOffset + b.byteLength); };
const d4Summary = JSON.parse(await readFile(testData('closure/d4/summary.json'), 'utf8'));
const D4_OPS = d4Summary.symmetry.operators;
const d4Layout = layouts.makeLayout({
    format: 'closure', symmetry: 'D4', operators: D4_OPS, generators: 2,
    closure: d4Summary.components.map((c) => ({ rank: c.closure_rank, gram: c.closure_gram }))
});
const d4Files = {
    'https://relay.test/api/file/d4mean': await fileBuffer('closure/d4/pca3d_mean.mrc'),
    'https://relay.test/api/file/d4c1': await fileBuffer('closure/d4/pca3d_component001.mrc'),
    'https://relay.test/api/file/d4c2': await fileBuffer('closure/d4/pca3d_component002.mrc'),
    'https://relay.test/api/file/d4mask': await fileBuffer('closure/d4/pca3d_mask.mrc')
};
const d4Message = (operators = D4_OPS) => ({
    type: 'loadBasis', basisId: 1, meanUrl: 'https://relay.test/api/file/d4mean',
    componentUrls: ['https://relay.test/api/file/d4c1', 'https://relay.test/api/file/d4c2'],
    maskUrl: 'https://relay.test/api/file/d4mask', operators
});
async function d4Engine(operators = D4_OPS) {
    const posted = [];
    const engine = worker.createBasisEngine((msg, transfer) => posted.push({ msg, transfer }), { fetch: fileServer(d4Files).fetch });
    await engine.handle(d4Message(operators));
    return { engine, posted, mean: engine.basis?.mean, components: engine.basis?.components, D4: { x: 16, y: 16, z: 16 } };
}
function bitwiseEqual(actual, expected, label) {
    assert.equal(actual.length, expected.length, label);
    for (let i = 0; i < expected.length; i++)
        if (!Object.is(actual[i], expected[i])) assert.fail(`${label}: voxel ${i} is ${actual[i]}, expected ${expected[i]}`);
}
function boundsContain(blocks, volume, dims, label) {
    const exact = mc.buildBlockMinMax(volume, dims);
    assert.equal(blocks.minMax.length, exact.minMax.length, label);
    for (let b = 0; b < exact.minMax.length; b += 2) {
        assert.ok(blocks.minMax[b] <= exact.minMax[b], `${label}: block ${b / 2} lower bound`);
        assert.ok(blocks.minMax[b + 1] >= exact.minMax[b + 1], `${label}: block ${b / 2} upper bound`);
    }
}
const absMax = (v) => v.reduce((m, x) => Math.max(m, Math.abs(x)), 0);
const d4z = Array.from({ length: 16 }, (_, j) => ((j * 37) % 11) / 5 - 1);

test('one site stays round 2 bit for bit: no operators, or the identity alone', async () => {
    for (const operators of [undefined, null, [[[1, 0, 0], [0, 1, 0], [0, 0, 1]]]]) {
        const fixture = basisFixture();
        fixture.message.operators = operators;
        const { engine, posted, mean, components } = await loadedEngine(fixture);
        const loaded = posted.map((p) => p.msg).find((m) => m.type === 'basisLoaded');
        assert.deepEqual([loaded.sites, loaded.latentCount, loaded.componentCount, loaded.exact], [1, 3, 3, [true]]);
        const z = [0.5, -0.25, 0.75];
        engine.handle({ type: 'compose', seq: 1, basisId: 1, z, sigma: 1 });
        bitwiseEqual(engine.basis.composite, basis.composeInto(new Float32Array(N ** 3), mean, components, z), 'composite');
        const bounds = basis.composeBlockBounds(mc.buildBlockMinMax(mean, DIMS), components.map((c) => mc.buildBlockMinMax(c, DIMS)), z);
        bitwiseEqual(engine.basis.blocks.minMax, bounds.minMax, 'block bounds');
    }
});

test('under symmetry the basis reports G sites, G·K latents and exact sites, and needs cubic maps', async () => {
    const { engine, posted } = await d4Engine();
    const loaded = posted.map((p) => p.msg).find((m) => m.type === 'basisLoaded');
    assert.ok(loaded, JSON.stringify(posted.map((p) => p.msg.message ?? p.msg.type)));
    assert.deepEqual([loaded.sites, loaded.latentCount, loaded.componentCount], [8, 16, 2]);
    assert.deepEqual(loaded.exact, Array(8).fill(true));
    assert.equal(engine.basis.plans.length, 8);
    assert.equal(engine.basis.componentBlocks, null, 'no per-component bounds: they do not bound h_g·V_k');
    // D3: operators 0 and 2 are signed permutations, the others trilinear
    const vectors = JSON.parse(await readFile(testData('closure-vectors.json'), 'utf8'));
    const d3 = await d4Engine(vectors.groups.D3.operators);
    assert.deepEqual(d3.posted.map((p) => p.msg).find((m) => m.type === 'basisLoaded').exact, [true, false, true, false, false, false]);

    const fixture = basisFixture({ componentDims: { x: N, y: N, z: N } });
    const flat = { ...fixture, files: { ...fixture.files } };
    for (const name of Object.keys(flat.files)) {
        const data = new Float32Array(N * N * 8).map((_, i) => Math.sin(i));
        flat.files[name] = mrc(name.endsWith('mask') ? data.map(() => 1) : data, { x: N, y: N, z: 8 }, PS);
    }
    flat.message = { ...fixture.message, operators: D4_OPS.slice(0, 2) };
    const nonCubic = await loadedEngine(flat);
    assert.match(nonCubic.posted.map((p) => p.msg).find((m) => m.type === 'basisError').message,
        /Symmetry needs cubic maps, but the mean map is 16×16×8 voxels/);
    for (const [operators, pattern] of [
        [[[[0, 1, 0], [1, 0, 0], [0, 0, -1]]], /first symmetry operator must be the identity/],
        [[D4_OPS[0], [[1, 0], [0, 1]]], /Symmetry operator 2 is not 3×3/],
        [[D4_OPS[0], [[NaN, 0, 0], [0, 1, 0], [0, 0, 1]]], /not a finite number/],
        [[], /non-empty list/]
    ]) {
        const { engine: refused, posted: replies } = await d4Engine(operators);
        assert.match(replies.map((p) => p.msg).find((m) => m.type === 'basisError')?.message ?? '', pattern);
        assert.equal(refused.basis, null);
    }
});

test('under symmetry a latent composes exactly as composeStructure, with block bounds of the composite itself', async () => {
    const { engine, posted, mean, components } = await d4Engine();
    const plans = rotate.prepareOperators(D4_OPS, 16);
    const stats = posted.map((p) => p.msg).find((m) => m.type === 'basisLoaded').maskedStats;
    posted.length = 0;
    for (const z of [d4z, d4z.slice(0, 5), [0, 0, 0, 1.5], Array(16).fill(0)]) {
        engine.handle({ type: 'compose', seq: 1, basisId: 1, z, sigma: 0.5 });
        const { msg } = posted.pop();
        assert.equal(msg.type, 'composed', msg.message);
        const padded = Array.from({ length: 16 }, (_, j) => z[j] ?? 0);
        const expected = rotate.composeStructure(mean, components, 16, plans, padded);
        bitwiseEqual(engine.basis.composite, expected, `z of ${z.length}`);
        boundsContain(engine.basis.blocks, engine.basis.composite, { x: 16, y: 16, z: 16 }, `z of ${z.length}`);
        // The mesh is exactly the contour of the composite
        const mesh = mc.marchingCubes(expected, { x: 16, y: 16, z: 16 }, { x: 6, y: 6, z: 6 }, stats.mean + 0.5 * stats.std);
        assert.equal(msg.vertexCount, mesh.vertexCount);
        assert.deepEqual(msg.positions.subarray(0, msg.vertexCount * 3), mesh.positions);
    }
    // Under relabelling w the same structure, rotated: h_w·S(z[p_w]) = S(z) (exact operators)
    const s = rotate.composeStructure(mean, components, 16, plans, d4z, { out: new Float64Array(4096) });
    for (let w = 1; w < 8; w++) {
        const zw = Array.from(layouts.relabelIndex(d4Layout, w), (j) => d4z[j]);
        engine.handle({ type: 'compose', seq: 2, basisId: 1, z: zw, sigma: 0.5, wantMesh: false, wantVolume: true });
        const { msg } = posted.pop();
        assert.ok(maxAbsDiff(rotate.rotateVolume(msg.volume, 16, D4_OPS[w]), s) <= 1e-5 * absMax(s), `w ${w}`);
    }
    engine.handle({ type: 'compose', seq: 3, basisId: 1, z: Array(17).fill(0), sigma: 1 });
    assert.match(posted.pop().msg.message, /17 coordinates but the basis has 16 latent coordinates \(8 sites × 2 components\)/);
    assert.throws(() => basis.normalizeLatent(Array(17).fill(0), 16, 'latent coordinates'), /17 coordinates but the basis has 16 latent coordinates/);
    // Only the mean, K maps, the mask, one composite and one work map: never G·K rotated maps
    const held = Object.values(engine.basis).flatMap((v) => (Array.isArray(v) ? v : [v]))
        .filter((v) => v instanceof Float32Array && v.length === 4096);
    assert.equal(held.length, 2 + 5, 'mean, mask, composite, two work maps and the K = 2 generators');
});

test('the hover plane composes m + x·P_x + y·P_y = S(minNormLatent(x, y)) for site/site, site/sum and sum/sum pairs', async () => {
    const { engine, posted, mean, components } = await d4Engine();
    const plans = rotate.prepareOperators(D4_OPS, 16);
    posted.length = 0;
    let planeId = 0;
    // (s1PC1, s2PC1), (s1PC1, Σ±PC2), (ΣPC1, Σ±PC2), (s1PC2, s5PC2), (Σ±PC2, s1PC1)
    for (const [axisX, axisY] of [[0, 2], [0, 17], [16, 17], [1, 9], [17, 0]]) {
        const { cx, cy } = layouts.planeCoefficients(d4Layout, axisX, axisY);
        engine.handle({ type: 'setPlane', basisId: 1, planeId: ++planeId, cx: Array.from(cx), cy: Array.from(cy) });
        const ready = posted.pop().msg;
        assert.equal(ready.type, 'planeReady', ready.message);
        assert.equal(ready.planeId, planeId);
        assert.ok(ready.timings.total >= 0);
        for (const [x, y] of [[0.7, -1.3], [-2.1, 0.4], [0, 0]]) {
            engine.handle({ type: 'compose', seq: 1, basisId: 1, plane: { id: planeId, x, y }, sigma: 0.5 });
            const { msg } = posted.pop();
            assert.equal(msg.type, 'composed', msg.message);
            const z = layouts.minNormLatent(d4Layout, [{ axis: axisX, value: x }, { axis: axisY, value: y }]);
            // The latent reads back the shown values
            assert.ok(Math.abs(layouts.axisValue(d4Layout, z, axisX) - x) < 1e-12);
            assert.ok(Math.abs(layouts.axisValue(d4Layout, z, axisY) - y) < 1e-12);
            const expected = rotate.composeStructure(mean, components, 16, plans, z);
            const tolerance = 1e-6 * absMax(expected);
            assert.ok(maxAbsDiff(engine.basis.composite, expected) <= tolerance,
                `(${axisX}, ${axisY}) at (${x}, ${y}): ${maxAbsDiff(engine.basis.composite, expected)} > ${tolerance}`);
            boundsContain(engine.basis.blocks, engine.basis.composite, { x: 16, y: 16, z: 16 }, `plane (${axisX}, ${axisY})`);
        }
    }
    // A plane compose after a latent compose and back: keys tell them apart
    engine.handle({ type: 'compose', seq: 2, basisId: 1, z: d4z, sigma: 0.5 });
    bitwiseEqual(engine.basis.composite, rotate.composeStructure(mean, components, 16, plans, d4z), 'latent after plane');
    engine.handle({ type: 'compose', seq: 3, basisId: 1, plane: { id: planeId, x: 0.7, y: -1.3 }, sigma: 0.5 });
    assert.ok(engine.basis.compositeKey.startsWith(`plane:${planeId}:`));
    // Plane maps: two N³ maps, reused by the next plane
    const maps = engine.basis.plane.maps;
    const shown = engine.basis.composite.slice();
    engine.handle({ type: 'setPlane', basisId: 1, planeId: ++planeId, cx: [1], cy: [] });
    assert.equal(engine.basis.plane.maps[0], maps[0]);
    assert.ok(engine.basis.compositeKey.startsWith('superseded:'), 'a composite of overwritten plane maps is not reused');
    // ... but it is still what is shown: a composite slice cuts it, not the mean.
    posted.length = 0;
    engine.handle({ type: 'slice', requestId: 9, basisId: 1, source: 'composite', axis: 'xy' });
    const cut = posted.pop().msg;
    assert.equal(cut.type, 'slice', cut.message);
    assert.deepEqual(cut.data, slices.extractSlice(shown, { x: 16, y: 16, z: 16 }, 'xy').data);
    // The same point of the new plane is composed again (same id as the key's would be a forged reply).
    engine.handle({ type: 'compose', seq: 4, basisId: 1, plane: { id: planeId, x: 0.7, y: -1.3 }, sigma: 0.5 });
    assert.ok(engine.basis.compositeKey.startsWith(`plane:${planeId}:`));
});

test('hover plane failures reply: unknown plane, wrong basis, too many coefficients, non-finite points', async () => {
    const { engine, posted } = await d4Engine();
    posted.length = 0;
    engine.handle({ type: 'compose', seq: 1, basisId: 1, plane: { id: 5, x: 0, y: 0 }, sigma: 1 });
    engine.handle({ type: 'setPlane', basisId: 9, planeId: 1, cx: [], cy: [] });
    engine.handle({ type: 'setPlane', basisId: 1, planeId: 2, cx: Array(17).fill(0), cy: [] });
    engine.handle({ type: 'setPlane', basisId: 1, planeId: 3, cx: [1], cy: [0, 1] });
    engine.handle({ type: 'compose', seq: 2, basisId: 1, plane: { id: 3, x: NaN, y: 0 }, sigma: 1 });
    const replies = posted.map((p) => p.msg);
    assert.deepEqual(replies.map((m) => m.type), ['composeError', 'planeError', 'planeError', 'planeReady', 'composeError']);
    assert.match(replies[0].message, /Hover plane 5 is not set/);
    assert.match(replies[1].message, /Basis not loaded/);
    assert.match(replies[2].message, /17 coordinates but the basis has 16/);
    assert.match(replies[4].message, /finite/);
});

test('plane maps cost at most G gathers each and skip sites without coefficients', () => {
    const n = 8, size = n ** 3;
    const components = [randomVolume(size, 21), randomVolume(size, 22)];
    const plans = rotate.prepareOperators(D4_OPS, n);
    const out = new Float32Array(size);
    const sum = layouts.planeCoefficients(d4Layout, 17, null).cx; // Σ±PC2: generator 2 at all 8 sites
    assert.equal(worker.buildPlaneMap(components, plans, sum, out).gathers, 7, 'the identity site needs no gather');
    const expected = rotate.composeStructure(new Float32Array(size), components, n, plans, sum, { out: new Float64Array(size) });
    assert.ok(maxAbsDiff(out, expected) <= 1e-6 * absMax(expected));
    assert.equal(worker.buildPlaneMap(components, plans, layouts.planeCoefficients(d4Layout, 0, null).cx, out).gathers, 0);
    // Two generators at one site: one gather of their weighted sum
    const twoAtSite3 = new Float64Array(16);
    twoAtSite3[4] = 0.5; twoAtSite3[5] = -2;
    assert.equal(worker.buildPlaneMap(components, plans, twoAtSite3, out).gathers, 1);
    const site3 = rotate.composeStructure(new Float32Array(size), components, n, plans, twoAtSite3, { out: new Float64Array(size) });
    assert.ok(maxAbsDiff(out, site3) <= 1e-6 * absMax(site3));
    // One site (no plans): Σ_k c_k V_k
    const one = worker.buildPlaneMap(components, null, [2, -1], out);
    assert.equal(one.gathers, 0);
    assert.ok(maxAbsDiff(out, reference(new Float32Array(size), components, [2, -1])) <= 1e-6 * 4);
    assert.throws(() => worker.buildPlaneMap(components, plans, [1, 2], out), /2 values, not 16/);
});

test('one site: the hover plane equals setLatent of its latent too', async () => {
    const { engine, posted, mean, components } = await loadedEngine();
    posted.length = 0;
    const layout = layouts.singleSiteLayout(3);
    const { cx, cy } = layouts.planeCoefficients(layout, 2, 0);
    engine.handle({ type: 'setPlane', basisId: 1, planeId: 1, cx: Array.from(cx), cy: Array.from(cy) });
    assert.equal(posted.pop().msg.type, 'planeReady');
    engine.handle({ type: 'compose', seq: 1, basisId: 1, plane: { id: 1, x: 0.8, y: -0.4 }, sigma: 1 });
    const expected = basis.composeInto(new Float32Array(N ** 3), mean, components, [-0.4, 0, 0.8]);
    assert.ok(maxAbsDiff(engine.basis.composite, expected) <= 1e-6 * absMax(expected));
});

// ── Greyscale slices ────────────────────────────────────────────────────────

test('signed slices map 0 to mid-grey with a symmetric window; never colour', () => {
    assert.equal(slices.greyLevel(0, -3, 3), 128);
    assert.equal(slices.greyLevel(3, -3, 3), 255);
    assert.equal(slices.greyLevel(-3, -3, 3), 0);
    assert.equal(slices.greyLevel(10, -3, 3), 255);
    assert.equal(slices.greyLevel(-10, -3, 3), 0);
    assert.equal(slices.greyLevel(NaN, -3, 3), 0);
    assert.equal(slices.greyLevel(1.5, -3, 3), 191);

    const slice = { data: new Float32Array([0, 2, -2, 1, 0.123, -100]), width: 3, height: 2 };
    const rgba = slices.sliceToRGBA(slice, { mode: 'signed', window: [-2, 2] });
    const grey = (i) => { assert.equal(rgba[i * 4], rgba[i * 4 + 1]); assert.equal(rgba[i * 4], rgba[i * 4 + 2]); assert.equal(rgba[i * 4 + 3], 255); return rgba[i * 4]; };
    // Row 0 of the slice is drawn at the bottom: canvas row 0 holds slice row 1
    assert.deepEqual([0, 1, 2, 3, 4, 5].map(grey), [191, slices.greyLevel(0.123, -2, 2), 0, 128, 255, 0]);
    // An asymmetric window in signed mode is widened about 0, so 0 stays mid-grey
    assert.deepEqual(slices.effectiveWindow('signed', [-1, 4]), [-4, 4]);
    const widened = slices.sliceToRGBA({ data: new Float32Array([0]), width: 1, height: 1 }, { mode: 'signed', window: [-1, 4] });
    assert.equal(widened[0], 128);
    // Unsigned: black to white across the window
    const unsigned = slices.sliceToRGBA({ data: new Float32Array([10, 15, 20]), width: 3, height: 1 }, { mode: 'unsigned', window: [10, 20] });
    assert.deepEqual([unsigned[0], unsigned[4], unsigned[8]], [0, 128, 255]);
    assert.throws(() => slices.effectiveWindow('diverging', [0, 1]), /Unknown slice mode/);
});

test('default windows: ±3 rms inside the mask for components, mean ± 3 sd for densities', () => {
    const values = new Float32Array([1, -1, 1, -1, 50]);
    const mask = new Float32Array([1, 1, 1, 1, 0]);
    const stats = slices.maskedStats(values, mask);
    assert.deepEqual(slices.signedWindow(stats), [-3, 3]);
    assert.deepEqual(slices.signedWindow(stats, 2), [-2, 2]);
    assert.deepEqual(slices.defaultWindow('signed', stats), [-3, 3]);
    const density = slices.maskedStats(new Float32Array([0, 1, 2, 3, 4]));
    const [lo, hi] = slices.unsignedWindow(density, 1);
    assert.ok(Math.abs(lo - (2 - Math.sqrt(2))) < 1e-12 && Math.abs(hi - (2 + Math.sqrt(2))) < 1e-12);
    assert.deepEqual(slices.unsignedWindow(density), [0, 4], 'clipped to the map range');
    assert.deepEqual(slices.signedWindow(slices.maskedStats(new Float32Array(4))), [-1, 1], 'an empty map still gets a window');
});

test('slices follow the viewer orientation (xy: x across, y up; xz: x, z; yz: y, z)', () => {
    const dims = { x: 3, y: 4, z: 5 };
    const volume = new Float32Array(60);
    for (let z = 0; z < 5; z++) for (let y = 0; y < 4; y++) for (let x = 0; x < 3; x++) volume[(z * 4 + y) * 3 + x] = 100 * z + 10 * y + x;
    const xy = slices.extractSlice(volume, dims, 'xy', 2);
    assert.deepEqual([xy.width, xy.height, xy.data[1 * 3 + 2]], [3, 4, 212]);
    const xz = slices.extractSlice(volume, dims, 'xz', 1);
    assert.deepEqual([xz.width, xz.height, xz.data[4 * 3 + 2]], [3, 5, 412]);
    const yz = slices.extractSlice(volume, dims, 'yz');
    assert.deepEqual([yz.width, yz.height, yz.index, yz.data[3 * 4 + 2]], [4, 5, 1, 321]);
    assert.equal(slices.centralIndex(dims, 'xy'), 2);
    assert.throws(() => slices.extractSlice(volume, dims, 'xy', 5), /outside 0..4/);
    assert.throws(() => slices.extractSlice(volume, dims, 'zx', 0), /Unknown slice axis/);
});

test('renderOrthoSlices draws all three planes with one shared window', () => {
    const drawn = [];
    const canvas = (name) => ({
        width: 0, height: 0,
        getContext(kind) {
            assert.equal(kind, '2d');
            return {
                createImageData: (w, h) => ({ width: w, height: h, data: new Uint8ClampedArray(w * h * 4) }),
                putImageData: (image) => drawn.push({ name, image })
            };
        }
    });
    const n = 6, dims = { x: n, y: n, z: n };
    const component = randomVolume(n ** 3, 5);
    const mask = sphereMask(n, 2.5);
    const canvases = { xy: canvas('xy'), xz: canvas('xz'), yz: canvas('yz') };
    const { window, stats } = slices.renderOrthoSlices(canvases, component, dims, { mode: 'signed', mask });
    assert.deepEqual(window, [-3 * stats.rms, 3 * stats.rms]);
    assert.equal(stats.count, slices.maskedStats(component, mask).count);
    assert.deepEqual(drawn.map((d) => d.name), ['xy', 'xz', 'yz']);
    assert.ok(Object.values(canvases).every((c) => c.width === n && c.height === n));
    // The drawn pixels are exactly sliceToRGBA of the central slices with that window
    const expected = slices.sliceToRGBA(slices.extractSlice(component, dims, 'xz'), { mode: 'signed', window });
    assert.deepEqual(drawn[1].image.data, expected);
    for (const { image } of drawn)
        for (let i = 0; i < image.data.length; i += 4)
            assert.ok(image.data[i] === image.data[i + 1] && image.data[i] === image.data[i + 2]);
});
