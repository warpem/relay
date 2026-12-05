// What the pca3d explorer reads of a Beam run (pca3d-data.js): the embedding columns of the generator-closure format
// (one row per particle, G·K site-major latents) and of the older copy format (copy-0 rows), the layout checks, axis
// descriptions, the viewer basis adapter and the FSC table. node --test tests/Relay.FluentMigration/pca3d-data.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { deflateRawSync } from 'node:zlib';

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
const pca3d = await load('pca3d-data.js');
const { openNpz } = await load('npz-reader.js');
const layouts = await load('pca3d-layout.js');

// A fetch that serves byte ranges (206, suffix ranges, 416) as Relay's file API does, and records the ranges asked.
function rangeServer(files) {
    const stats = { requests: 0, ranges: [] };
    async function fetchImpl(url, { headers = {}, signal } = {}) {
        signal?.throwIfAborted();
        stats.requests++;
        const bytes = files.get(String(url).split('?')[0]);
        if (!bytes) return new Response('missing', { status: 404 });
        const header = headers.Range ?? headers.range;
        if (!header) return new Response(bytes, { status: 200, headers: { 'Content-Length': String(bytes.length) } });
        const match = /^bytes=(\d*)-(\d*)$/.exec(header);
        let start, end;
        if (match[1] === '') [start, end] = [Math.max(0, bytes.length - Number(match[2])), bytes.length];
        else [start, end] = [Number(match[1]), match[2] === '' ? bytes.length : Math.min(bytes.length, Number(match[2]) + 1)];
        if (start >= bytes.length || end <= start)
            return new Response(null, { status: 416, headers: { 'Content-Range': `bytes */${bytes.length}` } });
        stats.ranges.push([start, end]);
        return new Response(bytes.slice(start, end), {
            status: 206,
            headers: { 'Content-Range': `bytes ${start}-${end - 1}/${bytes.length}`, 'Content-Length': String(end - start) }
        });
    }
    return { fetchImpl, stats };
}

// ── A minimal np.savez writer (stored entries), for archives the committed fixtures do not cover ──

const CRC_TABLE = Array.from({ length: 256 }, (_, n) => {
    let c = n;
    for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
    return c >>> 0;
});
function crc32(bytes) {
    let c = 0xffffffff;
    for (const b of bytes) c = CRC_TABLE[(c ^ b) & 0xff] ^ (c >>> 8);
    return (c ^ 0xffffffff) >>> 0;
}
function npy(descr, shape, values) {
    const Type = { '<f8': Float64Array, '<f4': Float32Array, '<i8': BigInt64Array, '|b1': Uint8Array, '|i1': Int8Array }[descr];
    const data = new Uint8Array(Type === BigInt64Array ? BigInt64Array.from(values, BigInt).buffer : Type.from(values).buffer);
    const shapeText = shape.length === 1 ? `(${shape[0]},)` : `(${shape.join(', ')})`;
    let dict = `{'descr': '${descr}', 'fortran_order': False, 'shape': ${shapeText}, }`;
    const pad = 64 - ((10 + dict.length + 1) % 64);
    dict += ' '.repeat(pad % 64) + '\n';
    const header = new Uint8Array(10 + dict.length);
    header.set([0x93, ...Buffer.from('NUMPY'), 1, 0], 0);
    new DataView(header.buffer).setUint16(8, dict.length, true);
    header.set(Buffer.from(dict, 'latin1'), 10);
    const out = new Uint8Array(header.length + data.length);
    out.set(header, 0);
    out.set(data, header.length);
    return out;
}
// np.savez (stored entries); the names in `deflated` are deflated as np.savez_compressed writes them.
function savez(arrays, { deflated = [] } = {}) {
    const parts = [], central = [];
    let offset = 0;
    for (const [name, bytes] of Object.entries(arrays)) {
        const fileName = Buffer.from(`${name}.npy`);
        const crc = crc32(bytes);
        const method = deflated.includes(name) ? 8 : 0;
        const data = method === 8 ? new Uint8Array(deflateRawSync(bytes)) : bytes;
        const local = new Uint8Array(30 + fileName.length);
        const lv = new DataView(local.buffer);
        lv.setUint32(0, 0x04034b50, true); lv.setUint16(4, 20, true); lv.setUint16(8, method, true); lv.setUint32(14, crc, true);
        lv.setUint32(18, data.length, true); lv.setUint32(22, bytes.length, true); lv.setUint16(26, fileName.length, true);
        local.set(fileName, 30);
        const entry = new Uint8Array(46 + fileName.length);
        const cv = new DataView(entry.buffer);
        cv.setUint32(0, 0x02014b50, true); cv.setUint16(4, 20, true); cv.setUint16(6, 20, true); cv.setUint16(10, method, true);
        cv.setUint32(16, crc, true);
        cv.setUint32(20, data.length, true); cv.setUint32(24, bytes.length, true); cv.setUint16(28, fileName.length, true);
        cv.setUint32(42, offset, true);
        entry.set(fileName, 46);
        parts.push(local, data);
        central.push(entry);
        offset += local.length + data.length;
    }
    const centralSize = central.reduce((s, e) => s + e.length, 0);
    const end = new Uint8Array(22);
    const ev = new DataView(end.buffer);
    ev.setUint32(0, 0x06054b50, true); ev.setUint16(8, central.length, true); ev.setUint16(10, central.length, true);
    ev.setUint32(12, centralSize, true); ev.setUint32(16, offset, true);
    return Buffer.concat([...parts, ...central, end]);
}

const testData = path => new URL(`Refund.Tests/TestData/pca3d/${path}`, root);
const bytesOf = async path => new Uint8Array(await readFile(testData(path)));
const embeddingBytes = await bytesOf('beam_embedding.npz');
const closureBytes = { c2: await bytesOf('closure/c2/pca3d_embedding.npz'), d4: await bytesOf('closure/d4/pca3d_embedding.npz') };
const summaries = {
    c2: JSON.parse(await readFile(testData('closure/c2/summary.json'), 'utf8')),
    d4: JSON.parse(await readFile(testData('closure/d4/summary.json'), 'utf8'))
};

/**
 * The explorer data (Pca3DExplorerData, camelCase) built from a summary.json as BeamPca3D reads it (contract §5.1/§5.2):
 * format, sites, K, D, operators, FSC flags, closure statistics.
 */
function dataFromSummary(summary, extra = {}) {
    const closure = !!(summary.latent_layout || summary.plan?.symmetry_sites);
    const fsc = summary.half_set_fsc ?? [];
    const K = summary.latent_layout?.generators ?? summary.plan?.components;
    return {
        format: closure ? 'closure' : 'copies',
        sites: closure ? (summary.symmetry?.sites ?? summary.plan?.symmetry_sites ?? 1) : 1,
        componentCount: K,
        latentDimension: summary.latent_layout?.dimension ?? K,
        symmetry: summary.symmetry?.group ?? summary.plan?.symmetry ?? 'C1',
        symmetryOperators: summary.symmetry?.sites ?? summary.plan?.symmetry_sites ?? summary.plan?.symmetry_copies ?? 1,
        operators: summary.symmetry?.operators ?? null,
        nullArtefactShell: 6,
        halfSetResolutions: fsc.map(c => c.resolution ?? null),
        halfSetControlShells: fsc.map(c => c.control_shell ?? -1),
        halfSetResolved: fsc.map(c => (typeof c.resolved === 'boolean' ? c.resolved : null)),
        halfSetBandLimited: fsc.map(c => (typeof c.band_limited === 'boolean' ? c.band_limited : null)),
        closure: closure ? (summary.components ?? []).map(c => ({
            maskedEnergy: c.masked_energy ?? null, gram: c.closure_gram ?? null, spectrum: c.closure_spectrum ?? null,
            rank: c.closure_rank ?? null, crossClosureOverlap: c.cross_closure_overlap ?? null,
            crossSiteCorrelation: c.cross_site_correlation ?? null
        })) : null,
        starLatents: summary.star_latents ?? null,
        validEmbeddings: summary.valid_embeddings ?? null,
        embeddingUrl: '/api/file/embedding',
        ...extra
    };
}

async function npzColumns(bytes, { keepCopy0 = false } = {}) {
    const { fetchImpl } = rangeServer(new Map([['/x', bytes]]));
    const archive = await openNpz('/x', { fetchImpl });
    const embedding = await archive.readArray('embedding', { as: 'float32' });
    const [R, D] = [embedding.shape[0], embedding.shape[1] ?? 1];
    let rows = [...Array(R).keys()];
    if (keepCopy0) {
        const copy = (await archive.readArray('copy')).data;
        rows = rows.filter(r => copy[r] === 0);
    }
    return { R, D, rows, value: (r, j) => embedding.data[r * D + j], archive };
}

function sameColumns(actual, expected, label) {
    assert.equal(actual.length, expected.length, label);
    for (let j = 0; j < expected.length; j++) {
        assert.ok(actual[j] instanceof Float32Array, `${label}: column ${j} is float32`);
        assert.equal(actual[j].length, expected[j].length, `${label}: column ${j} length`);
        for (let i = 0; i < expected[j].length; i++)
            if (!Object.is(actual[j][i], expected[j][i])) assert.fail(`${label}: column ${j} row ${i}: ${actual[j][i]} ≠ ${expected[j][i]}`);
    }
}

// ── Closure format (one row per particle) ───────────────────────────────────────────────────────────────────────

for (const [name, G, K] of [['c2', 2, 2], ['d4', 8, 2]]) {
    test(`closure/${name}: format, layout (G ${G}, K ${K}, D ${G * K}) and the f4 latents of every particle`, async () => {
        const { fetchImpl } = rangeServer(new Map([['/api/file/embedding', closureBytes[name]]]));
        const data = dataFromSummary(summaries[name]);
        const opened = await pca3d.openPca3DEmbedding(data, { fetchImpl });
        const expected = await npzColumns(closureBytes[name]);
        const D = G * K;
        assert.equal(opened.format, 'closure');
        assert.equal(opened.latentCount, D);
        assert.equal(opened.componentCount, D);
        assert.equal(opened.rowsInFile, expected.R);
        assert.equal(opened.hasCopy, false);
        // embedding f4, valid, half (i8) and amplitude (f8): R·(4D + 17) bytes
        assert.equal(opened.downloadBytes, expected.R * (4 * D + 17));
        assert.equal(opened.latentBytes, 4 * D * expected.R);
        const { layout } = opened;
        assert.deepEqual([layout.format, layout.sites, layout.generators, layout.dimension, layout.axisCount],
            ['closure', G, K, D, D + K]);
        assert.equal(layout.symmetry, name.toUpperCase());
        assert.deepEqual(layout.operators, summaries[name].symmetry.operators);

        const progress = [];
        const columns = await opened.load({ onProgress: (loaded, total) => progress.push([loaded, total]) });
        assert.equal(columns.particles, expected.R);
        assert.equal(columns.rowsRead, expected.R);
        assert.equal(columns.copiesDropped, 0);
        assert.equal(columns.latentCount, D);
        assert.equal(columns.layout, layout);
        assert.deepEqual(progress.at(-1), [opened.downloadBytes, opened.downloadBytes]);
        for (let i = 1; i < progress.length; i++) assert.ok(progress[i][0] >= progress[i - 1][0], 'progress only grows');
        sameColumns(columns.latents, Array.from({ length: D }, (_, j) =>
            Float32Array.from(expected.rows, r => expected.value(r, j))), name);
        const valid = (await expected.archive.readArray('valid')).data;
        const half = (await expected.archive.readArray('half')).data;
        const amplitude = (await expected.archive.readArray('amplitude')).data;
        assert.deepEqual(Array.from(columns.valid), Array.from(valid));
        assert.deepEqual(Array.from(columns.half), Array.from(half, Number));
        assert.deepEqual(Array.from(columns.amplitude), Array.from(amplitude, Math.fround));
    });
}

test('closure: the sign characters come from the data\'s closure statistics (d4 PC2 signed, c2 PC1 trivial)', async () => {
    const d4 = (await pca3d.openPca3DEmbedding(dataFromSummary(summaries.d4),
        { fetchImpl: rangeServer(new Map([['/api/file/embedding', closureBytes.d4]])).fetchImpl })).layout;
    assert.deepEqual([...d4.characterStatus], ['none', 'signed']);
    assert.deepEqual(Array.from(d4.characters.subarray(8, 16)), [1, 1, -1, 1, -1, -1, 1, -1]);
    const c2 = (await pca3d.openPca3DEmbedding(dataFromSummary(summaries.c2),
        { fetchImpl: rangeServer(new Map([['/api/file/embedding', closureBytes.c2]])).fetchImpl })).layout;
    assert.deepEqual([...c2.characterStatus], ['trivial', 'none']);
    // Without closure statistics (results collected before round 3) every character is trivial: never an error
    const bare = (await pca3d.openPca3DEmbedding({ ...dataFromSummary(summaries.d4), closure: null },
        { fetchImpl: rangeServer(new Map([['/api/file/embedding', closureBytes.d4]])).fetchImpl })).layout;
    assert.deepEqual([...bare.characterStatus], ['none', 'none']);
    assert.ok(bare.characters.every(c => c === 1));
    // The layout the summary-derived data describe on its own is the same
    const fromData = pca3d.layoutFromData(dataFromSummary(summaries.d4));
    assert.deepEqual(Array.from(fromData.characters), Array.from(d4.characters));
    assert.deepEqual(Array.from(fromData.table), Array.from(d4.table));
});

test('closure: row blocks give the same columns, and each block is its own request', async () => {
    const whole = await (await pca3d.openPca3DEmbedding(dataFromSummary(summaries.d4),
        { fetchImpl: rangeServer(new Map([['/api/file/embedding', closureBytes.d4]])).fetchImpl })).load();
    for (const blockRows of [1, 7, 64, 1000]) {
        const server = rangeServer(new Map([['/api/file/embedding', closureBytes.d4]]));
        const opened = await pca3d.openPca3DEmbedding(dataFromSummary(summaries.d4), { fetchImpl: server.fetchImpl, blockRows });
        const columns = await opened.load();
        sameColumns(columns.latents, whole.latents, `blockRows ${blockRows}`);
        assert.deepEqual(Array.from(columns.valid), Array.from(whole.valid));
    }
    // An embedding larger than the reader's cached archive tail: blocks of 1000 rows × 8 f4 latents are 32,000-byte ranges
    const R = 3000;
    const bytes = closureNpz({ R, G: 2, K: 4, operators: C2_OPERATORS });
    const server = rangeServer(new Map([['/api/file/e', bytes]]));
    const opened = await pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/e' }, { fetchImpl: server.fetchImpl, blockRows: 1000 });
    const before = server.stats.ranges.length;
    const columns = await opened.load();
    const blocks = server.stats.ranges.slice(before).filter(([s, e]) => e - s === 32000);
    assert.ok(blocks.length >= 2, `${blocks.length} block ranges`);
    for (let j = 0; j < 8; j++) for (const i of [0, 999, 1000, 2999]) assert.equal(columns.latents[j][i], Math.fround((i * 8 + j) / 8));
    await assert.rejects(pca3d.openPca3DEmbedding(dataFromSummary(summaries.d4),
        { fetchImpl: rangeServer(new Map([['/api/file/embedding', closureBytes.d4]])).fetchImpl, blockRows: 0 }), /blockRows/);
});

test('a deflated embedding (np.savez_compressed) cannot be read by row range, so it loads as one block', async () => {
    const R = 3000;
    const bytes = closureNpz({ R, G: 2, K: 4, operators: C2_OPERATORS, deflated: ['embedding'] });
    const { fetchImpl } = rangeServer(new Map([['/api/file/e', bytes]]));
    const opened = await pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/e' }, { fetchImpl, blockRows: 1000 });
    const columns = await opened.load();
    for (let j = 0; j < 8; j++) for (const i of [0, 999, 1000, 2999]) assert.equal(columns.latents[j][i], Math.fround((i * 8 + j) / 8));
});

test('default row blocks hold at most 16 MiB of latents: 65,536 rows up to D = 64, fewer beyond', async () => {
    assert.equal(pca3d.LATENT_BLOCK_BYTES, 16 * 1024 * 1024);
    assert.equal(pca3d.latentBlockRows(1), 65536);
    assert.equal(pca3d.latentBlockRows(16), 65536);
    assert.equal(pca3d.latentBlockRows(64), 65536);
    assert.equal(pca3d.latentBlockRows(65), 64527);
    // I × K 8: 480 latents, 8,738 rows of 1,920 bytes (two blocks in flight: 32 MiB, not 252 MB)
    assert.equal(pca3d.latentBlockRows(480), 8738);
    for (const D of [1, 16, 96, 480, 4096, 1 << 22]) {
        const rows = pca3d.latentBlockRows(D);
        assert.ok(rows >= 1 && rows * 4 * D <= Math.max(pca3d.LATENT_BLOCK_BYTES, 4 * D), `D ${D}: ${rows} rows`);
    }
    // The default load reads blocks of latentBlockRows(D) rows (one request for d4's 64 rows)
    const server = rangeServer(new Map([['/api/file/embedding', closureBytes.d4]]));
    const opened = await pca3d.openPca3DEmbedding(dataFromSummary(summaries.d4), { fetchImpl: server.fetchImpl });
    const whole = await opened.load();
    assert.equal(whole.latents.length, 16);
    assert.equal(whole.particles, 64);
});

test('closure/c2: the f4 [R, D, D] posterior covariance header reads, and its rows are symmetric', async () => {
    const { fetchImpl } = rangeServer(new Map([['/x', closureBytes.c2]]));
    const archive = await openNpz('/x', { fetchImpl });
    const header = await archive.header('embedding_covariance');
    assert.equal(header.dtype, '<f4');
    assert.deepEqual(header.shape, [96, 4, 4]);
    assert.equal(header.unsupported, null);
    const { data } = await archive.readArray('embedding_covariance', { rows: [3, 5] });
    assert.ok(data instanceof Float32Array && data.length === 32);
    for (let r = 0; r < 2; r++) for (let a = 0; a < 4; a++) for (let b = 0; b < 4; b++)
        assert.equal(data[r * 16 + a * 4 + b], data[r * 16 + b * 4 + a]);
    assert.ok(Math.abs(data[1 * 4 + 2] - 0.0025) < 1e-7, 'particle 3, entry (1, 2)');
});

test('the data\'s unknown format, sites and K take the npz values (results collected before round 3)', async () => {
    for (const unknown of [{ format: null, sites: 0, componentCount: 0, operators: null, closure: null },
        { format: undefined, sites: null, componentCount: undefined }]) {
        const { fetchImpl } = rangeServer(new Map([['/api/file/embedding', closureBytes.d4]]));
        const opened = await pca3d.openPca3DEmbedding({ ...dataFromSummary(summaries.d4), ...unknown }, { fetchImpl });
        assert.deepEqual([opened.format, opened.layout.sites, opened.layout.generators], ['closure', 8, 2]);
    }
});

// ── Hard errors (contract §2.1): never a silent fallback ────────────────────────────────────────────────────────

const C2_OPERATORS = [[[1, 0, 0], [0, 1, 0], [0, 0, 1]], [[-1, 0, 0], [0, -1, 0], [0, 0, 1]]];
const flatOps = ops => ops.flat(2);
const index = values => npy('<i8', [values.length], values);
function closureNpz({ R = 3, G = 2, K = 2, operators = C2_OPERATORS, site, generator, omit = [], deflated = [] } = {}) {
    const D = G * K;
    const arrays = {
        embedding: npy('<f4', [R, D], Array.from({ length: R * D }, (_, i) => i / 8)),
        valid: npy('|b1', [R], Array(R).fill(1)),
        half: npy('<i8', [R], Array.from({ length: R }, (_, i) => i % 2)),
        operators: operators && npy('<f8', [operators.length, 3, 3], flatOps(operators)),
        latent_site: index(site ?? Array.from({ length: D }, (_, j) => Math.floor(j / K))),
        latent_generator: index(generator ?? Array.from({ length: D }, (_, j) => j % K))
    };
    for (const name of omit) delete arrays[name];
    if (!operators) delete arrays.operators;
    return savez(arrays, { deflated });
}
async function openWith(bytes, data = {}) {
    const { fetchImpl } = rangeServer(new Map([['/api/file/e', bytes]]));
    return pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/e', ...data }, { fetchImpl });
}

test('a synthetic closure npz opens with K from latent_generator when the data does not say', async () => {
    const opened = await openWith(closureNpz());
    assert.deepEqual([opened.format, opened.layout.sites, opened.layout.generators], ['closure', 2, 2]);
    const columns = await opened.load();
    assert.deepEqual(Array.from(columns.latents[3]), [3 / 8, 7 / 8, 11 / 8]);
    // Without latent_generator, K = D / G
    const noGenerator = await openWith(closureNpz({ omit: ['latent_generator'] }));
    assert.equal(noGenerator.layout.generators, 2);
});

test('D ≠ G·K, missing operators and non-site-major columns are errors that name both numbers', async () => {
    const c2 = { fetchImpl: rangeServer(new Map([['/api/file/embedding', closureBytes.c2]])).fetchImpl };
    await assert.rejects(pca3d.openPca3DEmbedding(dataFromSummary(summaries.c2, { componentCount: 3 }), c2),
        /has 4 latent columns, but 2 sites × 3 generators make 6/);
    await assert.rejects(openWith(closureNpz({ operators: null })), /latent_site but no operators array/);
    await assert.rejects(openWith(closureNpz({ operators: null, omit: ['latent_site'] }), { format: 'closure', sites: 2 }),
        /no operators or latent_site arrays, but the run's summary describes/);
    // Generator-major columns (site = j % G) are not Beam's layout
    await assert.rejects(openWith(closureNpz({ site: [0, 1, 0, 1], generator: [0, 0, 1, 1] })),
        /latent column 2 is site 2, generator 1; site-major columns would make it site 1, generator 2/);
    await assert.rejects(openWith(closureNpz({ site: [0, 0, 1] })), /latent_site has shape \[3\], not \[4\]/);
    await assert.rejects(openWith(closureNpz({ G: 3, K: 2, operators: C2_OPERATORS })),
        /has 6 latent columns, but 2 sites × 2 generators make 4/);
});

test('operators that are not a group with the identity first are refused', async () => {
    const c4 = [[1, 0, 0], [0, 1, 0], [0, 0, 1]];
    const quarter = [[0, -1, 0], [1, 0, 0], [0, 0, 1]];
    await assert.rejects(openWith(closureNpz({ operators: [c4, quarter] })), /operators: h_1·h_1 is not one of the operators/);
    await assert.rejects(openWith(closureNpz({ operators: [C2_OPERATORS[1], C2_OPERATORS[0]] })), /first operator must be the identity/);
    await assert.rejects(openWith(closureNpz({ operators: [c4, [[NaN, 0, 0], [0, 1, 0], [0, 0, 1]]] })), /not finite/);
});

test('the data\'s sites and operators must match the npz; null or 0 sites are unknown, not a mismatch', async () => {
    const open = data => pca3d.openPca3DEmbedding(dataFromSummary(summaries.c2, data),
        { fetchImpl: rangeServer(new Map([['/api/file/embedding', closureBytes.c2]])).fetchImpl });
    await assert.rejects(open({ sites: 4 }), /has 2 symmetry operators, but the run has 4 symmetry sites/);
    for (const sites of [0, null, undefined, 2]) assert.equal((await open({ sites })).layout.sites, 2);
    const ops = summaries.c2.symmetry.operators;
    const off = structuredClone(ops);
    off[1][0][0] += 1e-3;
    await assert.rejects(open({ operators: off }), /Symmetry operator 2 of the run's summary differs/);
    const close = structuredClone(ops);
    close[1][0][0] += 5e-7;
    assert.equal((await open({ operators: close })).layout.sites, 2);
    await assert.rejects(open({ operators: [ops[0]] }), /lists 1/);
    // Flat G·9 operators (as C#'s SymmetryMatrices) are read too
    assert.equal((await open({ operators: ops.flat(2) })).layout.sites, 2);
});

test('the npz format must match the data\'s: closure vs older copy rows', async () => {
    const c2 = { fetchImpl: rangeServer(new Map([['/api/file/embedding', closureBytes.c2]])).fetchImpl };
    await assert.rejects(pca3d.openPca3DEmbedding(dataFromSummary(summaries.c2, { format: 'copies' }), c2),
        /has one row per particle with site-major latents \(the generator closure\), but the run's summary describes one row per symmetry copy/);
    const legacy = { fetchImpl: rangeServer(new Map([['/api/file/embedding', embeddingBytes]])).fetchImpl };
    await assert.rejects(pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/embedding', format: 'closure', sites: 2 }, legacy),
        /has one row per symmetry copy \(an older Beam\), but the run's summary describes one row per particle/);
});

test('latents above 1.5 GiB are refused by load with the explorer\'s message', async () => {
    assert.equal(pca3d.MAX_LATENT_BYTES, 1.5 * 1024 ** 3);
    assert.match(pca3d.latentLimitText(1.8 * 1024 ** 3),
        /^These latents need 1\.8 GiB, more than a browser tab can hold\. Run the job with fewer particles \(Maximum particles\) to explore it\.$/);
    assert.equal(pca3d.formatBytes(740 * 1024 ** 2), '740 MiB');
    // A header that announces more rows than the limit allows: refused before anything is downloaded
    const R = Math.ceil(pca3d.MAX_LATENT_BYTES / 16) + 1;
    const fake = savez({ embedding: npy('<f4', [R, 4], []).subarray(0, 128), valid: npy('|b1', [R], []).subarray(0, 128) });
    const { fetchImpl, stats } = rangeServer(new Map([['/api/file/e', fake]]));
    const opened = await pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/e' }, { fetchImpl }).catch(e => e);
    if (opened instanceof Error) return; // the reader refuses the truncated entries itself: equally safe
    assert.ok(opened.latentBytes > pca3d.MAX_LATENT_BYTES);
    const requests = stats.requests;
    await assert.rejects(opened.load(), /These latents need/);
    assert.equal(stats.requests, requests, 'nothing downloaded');
});

// ── Legacy copy format (an older Beam: one row per symmetry copy) ───────────────────────────────────────────────

test('the embedding keeps one row per particle: the copy-0 rows, identified by the copy array', async () => {
    const { fetchImpl } = rangeServer(new Map([['/api/file/embedding', embeddingBytes]]));
    const data = { embeddingUrl: '/api/file/embedding?v=1', componentCount: 3 };
    const opened = await pca3d.openPca3DEmbedding(data, { fetchImpl });
    assert.equal(opened.componentCount, 3);
    assert.equal(opened.rowsInFile, 240);
    assert.equal(opened.hasCopy, true);
    assert.equal(opened.format, 'copies');
    assert.deepEqual([opened.layout.format, opened.layout.sites, opened.layout.dimension, opened.layout.axisCount],
        ['copies', 1, 3, 3]);
    // copy, valid, half, amplitude and embedding: R·(8K + 25) bytes.
    assert.equal(opened.downloadBytes, 240 * (8 * 3 + 25));

    const progress = [];
    const columns = await opened.load({ onProgress: (loaded, total) => progress.push([loaded, total]) });
    assert.equal(columns.particles, 120);
    assert.equal(columns.rowsRead, 240);
    assert.equal(columns.copiesDropped, 120);
    assert.equal(columns.componentCount, 3);
    assert.equal(columns.bytes, opened.downloadBytes);
    assert.deepEqual(progress.at(-1), [opened.downloadBytes, opened.downloadBytes]);
    for (let i = 1; i < progress.length; i++) assert.ok(progress[i][0] >= progress[i - 1][0], 'progress only grows');
    assert.ok(progress.every(([loaded, total]) => loaded <= total && total === opened.downloadBytes));

    // Compare with the archive read directly: copy-0 rows, latents rounded to float32.
    const archive = await openNpz('/api/file/embedding', { fetchImpl });
    const copy = (await archive.readArray('copy')).data;
    const embedding = (await archive.readArray('embedding')).data;
    const valid = (await archive.readArray('valid')).data;
    const half = (await archive.readArray('half')).data;
    const amplitude = (await archive.readArray('amplitude')).data;
    const rows = [...copy.keys()].filter(r => copy[r] === 0);
    assert.equal(rows.length, 120);
    assert.ok(columns.latents.every(c => c instanceof Float32Array && c.length === 120));
    assert.ok(columns.valid instanceof Uint8Array && columns.half instanceof Int8Array && columns.amplitude instanceof Float32Array);
    rows.forEach((r, p) => {
        for (let k = 0; k < 3; k++) assert.equal(columns.latents[k][p], Math.fround(embedding[r * 3 + k]));
        assert.equal(columns.valid[p], valid[r]);
        assert.equal(columns.half[p], half[r]);
        assert.equal(columns.amplitude[p], Math.fround(amplitude[r]));
    });

    // Copy rows in row blocks (the keep mask split per block) give the same columns
    for (const blockRows of [1, 5, 17, 239]) {
        const blocks = await (await pca3d.openPca3DEmbedding(data, { fetchImpl, blockRows })).load();
        sameColumns(blocks.latents, columns.latents, `copies blockRows ${blockRows}`);
    }
    // A run whose summary says copies (format 'copies') opens the same way; K must match
    assert.equal((await pca3d.openPca3DEmbedding({ ...data, format: 'copies', sites: 1 }, { fetchImpl })).format, 'copies');
    await assert.rejects(pca3d.openPca3DEmbedding({ ...data, componentCount: 2 }, { fetchImpl }),
        /has 3 latent columns, but the run has 2 components/);
});

test('without a copy array every row is a particle, and missing optional arrays are null', async () => {
    const R = 5, K = 2;
    const embedding = Array.from({ length: R * K }, (_, i) => i * 0.5 - 2);
    const bytes = savez({ embedding: npy('<f8', [R, K], embedding), valid: npy('|b1', [R], [1, 1, 0, 1, 1]) });
    const { fetchImpl } = rangeServer(new Map([['/api/file/e', bytes]]));
    const opened = await pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/e' }, { fetchImpl });
    assert.equal(opened.hasCopy, false);
    assert.equal(opened.format, 'plain');
    assert.equal(opened.downloadBytes, R * K * 8 + R);
    const columns = await opened.load();
    assert.equal(columns.particles, R);
    assert.equal(columns.copiesDropped, 0);
    assert.equal(columns.half, null);
    assert.equal(columns.amplitude, null);
    assert.deepEqual(Array.from(columns.valid), [1, 1, 0, 1, 1]);
    assert.deepEqual(Array.from(columns.latents[1]), [-1.5, -0.5, 0.5, 1.5, 2.5]);
    // A copies summary with a file that has no copy array (round 2: every row a particle)
    const copies = await pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/e', format: 'copies' }, { fetchImpl });
    assert.equal(copies.format, 'copies');
    assert.equal((await copies.load()).particles, R);
    // A plain file cannot stand for a multi-site run
    await assert.rejects(pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/e', sites: 2 }, { fetchImpl }),
        /no operators array, but the run has 2 symmetry sites/);
});

test('interleaved copies are dropped by the copy array, not by striding', async () => {
    // Copies in an irregular order: 0, 0, 1, 2, 0, 1 → rows 0, 1 and 4 are particles.
    const copy = [0, 0, 1, 2, 0, 1];
    const bytes = savez({
        copy: npy('<i8', [6], copy),
        embedding: npy('<f8', [6], [10, 11, 12, 13, 14, 15]),
        valid: npy('|b1', [6], [1, 1, 1, 1, 1, 1]),
        half: npy('<i8', [6], [0, 1, 0, 1, 0, 1])
    });
    const { fetchImpl } = rangeServer(new Map([['/api/file/e', bytes]]));
    const columns = await (await pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/e' }, { fetchImpl })).load();
    assert.equal(columns.componentCount, 1); // a 1-d embedding is one component
    assert.deepEqual(Array.from(columns.latents[0]), [10, 11, 14]);
    assert.deepEqual(Array.from(columns.half), [0, 1, 0]);
    // Blocks of two rows: [0, 0], [1, 2] (none kept: not downloaded), [0, 1]
    const server = rangeServer(new Map([['/api/file/e', bytes]]));
    const blocked = await (await pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/e' }, { fetchImpl: server.fetchImpl, blockRows: 2 })).load();
    assert.deepEqual(Array.from(blocked.latents[0]), [10, 11, 14]);
});

test('an embedding without valid, or with arrays of other lengths, is refused', async () => {
    const noValid = savez({ embedding: npy('<f8', [2, 1], [1, 2]) });
    const short = savez({ embedding: npy('<f8', [3, 1], [1, 2, 3]), valid: npy('|b1', [2], [1, 1]) });
    const { fetchImpl } = rangeServer(new Map([['/api/file/a', noValid], ['/api/file/b', short]]));
    await assert.rejects(pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/a' }, { fetchImpl }), /no valid array/);
    await assert.rejects(pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/b' }, { fetchImpl }), /valid has shape \[2\], not \[3\]/);
});

test('an aborted load rejects', async () => {
    for (const bytes of [embeddingBytes, closureBytes.d4]) {
        const { fetchImpl } = rangeServer(new Map([['/api/file/embedding', bytes]]));
        const opened = await pca3d.openPca3DEmbedding({ embeddingUrl: '/api/file/embedding' }, { fetchImpl });
        const controller = new AbortController();
        controller.abort();
        await assert.rejects(opened.load({ signal: controller.signal }));
    }
});

// ── Axes ────────────────────────────────────────────────────────────────────────────────────────────────────────

// halfSetResolutions / halfSetControlShells: channel 0 is the mean, channel k is component k.
const fixtureData = (resolutions, shells, extra = {}) => ({
    componentCount: resolutions.length - 1, halfSetResolutions: resolutions, halfSetControlShells: shells, nullArtefactShell: 6, ...extra
});

test('an axis is resolved with a resolution and a control shell at or beyond the null-artefact shell', () => {
    // c2: PC3 has a resolution but its control shell 5 is below 6.
    const axes = pca3d.describeAxes(fixtureData([12.19, 12.19, 12.19, 51.2], [21, 21, 21, 5]));
    assert.deepEqual(axes.map(a => [a.index, a.label, a.resolved]), [[0, 'PC1', true], [1, 'PC2', true], [2, 'PC3', false]]);
    assert.equal(axes[2].resolution, 51.2);
    assert.equal(axes[2].controlShell, 5);
    assert.deepEqual(axes.map(a => [a.kind, a.site, a.generator, a.channel, a.signed, a.tooltip, a.informative]),
        [['site', 0, 0, 1, false, null, true], ['site', 0, 1, 2, false, null, true], ['site', 0, 2, 3, false, null, true]]);
    // Unresolved all the same: the badge says so first, as the axis title does.
    assert.equal(pca3d.badgeText(axes[2]), 'unresolved · 51.2 Å');
    assert.equal(pca3d.badgeText(axes[0]), '12.2 Å');
    assert.equal(pca3d.axisTitle(axes[0]), 'PC1 · 12.2 Å');
    assert.equal(pca3d.axisTitle(axes[2]), 'PC3 · unresolved');
    // c1: PC3 null with shell 0.
    const c1 = pca3d.describeAxes(fixtureData([12.2, 12.2, 15.1, null], [21, 21, 17, 0]));
    assert.deepEqual(c1.map(a => a.resolved), [true, true, false]);
    assert.equal(pca3d.badgeText(c1[2]), 'unresolved');
    // Exactly the null-artefact shell counts; missing shells are -1.
    const edge = pca3d.describeAxes(fixtureData([10, 10, 10], [6, 6]));
    assert.deepEqual(edge.map(a => [a.resolved, a.controlShell]), [[true, 6], [false, -1]]);
    // nullArtefactShell defaults to Beam's 6.
    const noShell = pca3d.describeAxes({ componentCount: 1, halfSetResolutions: [8, 9], halfSetControlShells: [30, 6] });
    assert.equal(noShell[0].resolved, true);
    const mean = pca3d.describeMean(fixtureData([12.19, 12.19], [21, 21]));
    assert.deepEqual(mean, { label: 'Mean', resolution: 12.19, controlShell: 21, resolved: true, bandLimited: null, fscMask: null, fscMaskFraction: null });
    assert.deepEqual(pca3d.describeAxes({ componentCount: 0 }), []);
});

test('Beam\'s resolved flag is preferred over the shell rule, and band-limited badges read ≤', () => {
    const data = fixtureData([12.19, 12.19, 25.6, null], [21, 21, 10, 0], {
        halfSetResolved: [true, false, true, null], halfSetBandLimited: [true, true, false, null]
    });
    const axes = pca3d.describeAxes(data);
    // PC1 meets the shell rule but Beam says unresolved; PC3 falls back to the rule
    assert.deepEqual(axes.map(a => [a.resolved, a.bandLimited]), [[false, true], [true, false], [false, null]]);
    assert.equal(pca3d.badgeText(axes[0]), 'unresolved · ≤12.2 Å');
    assert.equal(pca3d.badgeText({ ...axes[0], resolved: true }), '≤12.2 Å');
    assert.equal(pca3d.badgeText(axes[1]), '25.6 Å');
    assert.equal(pca3d.axisTitle({ ...axes[0], resolved: true }), 'PC1 · 12.2 Å');
    const mean = pca3d.describeMean(data);
    assert.deepEqual([mean.resolved, mean.bandLimited], [true, true]);
    assert.equal(pca3d.badgeText(mean), '≤12.2 Å');
    assert.equal(pca3d.formatResolution(8, true), '≤8.0 Å');
});

test('the badge\'s title names the mask that measured the FSC', () => {
    const data = fixtureData([8.1, 9.3, 20], [30, 25, 4], {
        halfSetMasks: ['channel', 'solvent', 'other'], halfSetMaskFractions: [0.0912, 1, 0]
    });
    const axes = pca3d.describeAxes(data);
    assert.deepEqual(axes.map(a => [a.fscMask, a.fscMaskFraction]), [['solvent', 1], [null, null]]);
    assert.equal(pca3d.fscMaskText(pca3d.describeMean(data)), 'Half-set FSC in its own mask (9 % of the box)');
    assert.equal(pca3d.fscMaskText(axes[0]), 'Half-set FSC in the solvent mask (100 % of the box)');
    assert.equal(pca3d.fscMaskText(axes[1]), null);
    assert.equal(pca3d.fscMaskText({ fscMask: 'channel', fscMaskFraction: null }), 'Half-set FSC in its own mask');
});

test('a channel Beam flags resolved without a resolution (its mean at control shell 0) reads "no resolution", never throws', () => {
    // Beam writes "resolved": true for the mean whatever its FSC, and resolution null when no shell is significant.
    const data = fixtureData([null, 12.19, null], [0, 21, 0], { halfSetResolved: [true, true, true], halfSetBandLimited: [false, false, null] });
    const mean = pca3d.describeMean(data);
    assert.deepEqual([mean.resolution, mean.resolved], [null, true]);
    assert.equal(pca3d.badgeText(mean), 'no resolution');
    const axes = pca3d.describeAxes(data);
    assert.deepEqual(axes.map(a => a.resolved), [true, true]);
    assert.equal(pca3d.axisTitle(axes[0]), 'PC1 · 12.2 Å');
    assert.equal(pca3d.axisTitle(axes[1]), 'PC2 · no resolution');
    // The formatters themselves never throw on a missing resolution.
    assert.equal(pca3d.formatResolution(null), 'no resolution');
    assert.equal(pca3d.formatResolution(undefined, true), 'no resolution');
    assert.equal(pca3d.axisTitle({ label: 'PC1', resolved: true, resolution: null }), 'PC1 · no resolution');
    assert.equal(pca3d.badgeText({ resolved: true, resolution: null, bandLimited: null }), 'no resolution');
});

test('default axes (one site): the first two resolved, else one resolved and the lowest other, else (0, 1)', () => {
    const axes = resolved => resolved.map((r, index) => ({ index, resolved: r }));
    assert.deepEqual(pca3d.defaultAxes(axes([true, true, false])), [0, 1]);
    assert.deepEqual(pca3d.defaultAxes(axes([false, true, false, true])), [1, 3]);
    assert.deepEqual(pca3d.defaultAxes(axes([false, false, true])), [2, 0]);
    assert.deepEqual(pca3d.defaultAxes(axes([true, false, false])), [0, 1]);
    assert.deepEqual(pca3d.defaultAxes(axes([false, false, false])), [0, 1]);
    assert.deepEqual(pca3d.defaultAxes(axes([true, true])), [0, 1]);
    assert.deepEqual(pca3d.defaultAxes(axes([false, true])), [1, 0]);
    assert.deepEqual(pca3d.defaultAxes(axes([true])), [0, null]);
    assert.deepEqual(pca3d.defaultAxes(axes([false])), [0, null]);
    // The same with a one-site layout
    const layout = layouts.singleSiteLayout(4);
    assert.deepEqual(pca3d.defaultAxes(axes([false, true, false, true]), layout), [1, 3]);
    assert.deepEqual(pca3d.defaultAxes(axes([false, false, false, false]), layout), [0, 1]);
});

test('closure/d4 axes: 16 site axes, ΣPC1 and the signed Σ±PC2 (informative, with its tooltip); default (0, 17)', () => {
    const data = dataFromSummary(summaries.d4);
    const layout = pca3d.layoutFromData(data);
    const axes = pca3d.describeAxes(data, layout);
    assert.equal(axes.length, 18);
    assert.deepEqual(axes.slice(0, 4).map(a => a.label), ['s1PC1', 's1PC2', 's2PC1', 's2PC2']);
    assert.deepEqual([axes[16].label, axes[17].label], ['ΣPC1', 'Σ±PC2']);
    const signed = axes[17];
    assert.deepEqual([signed.kind, signed.site, signed.generator, signed.signed, signed.channel, signed.characterStatus,
        signed.informative], ['sum', null, 1, true, 2, 'signed', true]);
    assert.equal(signed.tooltip, "Site sum signed by PC2's symmetry character: + at sites 1, 2, 4, 7, − at sites 3, 5, 6, 8; " +
        'for a generator whose sites move oppositely this is the informative coordinate');
    assert.deepEqual([axes[16].signed, axes[16].informative, axes[16].tooltip, axes[16].characterStatus],
        [false, false, null, 'none']);
    assert.equal(axes[0].informative, true);
    assert.equal(axes[1].informative, false, 'PC2 is carried by its signed sum');
    // Resolution: every axis of generator k reads channel k + 1 (d4 PC2: 16 Å, resolved by Beam's flag)
    assert.deepEqual(axes.filter(a => a.generator === 1).map(a => a.resolution), Array(9).fill(16));
    assert.ok(axes.every(a => a.resolved));
    assert.deepEqual([axes[0].bandLimited, axes[17].bandLimited], [true, false]);
    assert.equal(pca3d.badgeText(axes[0]), '≤12.0 Å');
    assert.equal(pca3d.axisTitle(signed), 'Σ±PC2 · 16.0 Å');
    // Closure statistics on the card: rank, gram, symmetric share (0 for D4's A2 character), cross-site correlation
    assert.equal(signed.closure.rank, 1);
    assert.ok(Math.abs(signed.closure.symmetricShare) < 1e-12);
    assert.deepEqual(signed.closure.gram, summaries.d4.components[1].closure_gram);
    assert.equal(signed.closure.crossSiteCorrelation, summaries.d4.components[1].cross_site_correlation);
    assert.equal(axes[0].closure.rank, 8);
    assert.ok(Math.abs(axes[0].closure.symmetricShare - 0.106) < 0.001);
    assert.deepEqual(pca3d.defaultAxes(axes, layout), [0, 17]);
    assert.ok(layouts.isCanonicalGate(layout, { axisX: 0, axisY: 17 }));
});

test('closure/c2 axes: ΣPC1 informative (trivial), PC2 unresolved; default (4, 1)', () => {
    const data = dataFromSummary(summaries.c2);
    const layout = pca3d.layoutFromData(data);
    const axes = pca3d.describeAxes(data, layout);
    assert.deepEqual(axes.map(a => a.label), ['s1PC1', 's1PC2', 's2PC1', 's2PC2', 'ΣPC1', 'ΣPC2']);
    assert.deepEqual(axes.map(a => a.resolved), [true, false, true, false, true, false]);
    assert.deepEqual([axes[4].informative, axes[4].signed, axes[4].characterStatus], [true, false, 'trivial']);
    assert.equal(axes[5].informative, false);
    assert.ok(Math.abs(axes[4].closure.symmetricShare - 1) < 1e-12);
    assert.deepEqual(pca3d.defaultAxes(axes, layout), [4, 1]);
});

test('default axes under symmetry: informative axes of resolved generators, then s2PCk, then the rest; always canonical', () => {
    const ops = summaries.c2.symmetry.operators;
    const make = (ranks, grams) => layouts.makeLayout({
        format: 'closure', operators: ops, generators: ranks.length,
        closure: ranks.map((rank, k) => ({ rank, gram: grams[k] }))
    });
    const axesFor = (layout, resolved) => pca3d.describeAxes(
        { componentCount: layout.generators, halfSetResolved: [true, ...resolved] }, layout);
    // c2coop-like: PC1 symmetric rank 1, PC2 resolved, PC3 not → (ΣPC1, s1PC2) = (6, 1)
    const coop = make([1, 2, 2], [[1, 0.888], [1, -0.1], [1, 0]]);
    assert.deepEqual(pca3d.defaultAxes(axesFor(coop, [true, true, false]), coop), [6, 1]);
    // c2-like: only PC1 resolved, rank 2 → (s1PC1, s2PC1) = (0, 3)
    const local = make([2, 2, 2], [[1, -0.006], [1, 0], [1, 0.01]]);
    assert.deepEqual(pca3d.defaultAxes(axesFor(local, [true, false, false]), local), [0, 3]);
    // Nothing resolved: informative axes in generator order
    assert.deepEqual(pca3d.defaultAxes(axesFor(coop, [false, false, false]), coop), [6, 1]);
    assert.deepEqual(pca3d.defaultAxes(axesFor(local, [false, false, false]), local), [0, 1]);
    // K = 1: the sum axis, then site 1
    const one = make([1], [[1, 0.9]]);
    assert.deepEqual(pca3d.defaultAxes(axesFor(one, [true]), one), [2, 0]);
    const oneLocal = make([2], [[1, 0.1]]);
    assert.deepEqual(pca3d.defaultAxes(axesFor(oneLocal, [true]), oneLocal), [0, 1]);
    for (const layout of [coop, local, one, oneLocal]) {
        for (const pattern of [[true, true, true], [false, true, false], [false, false, true], [true, false, false]]) {
            const [x, y] = pca3d.defaultAxes(axesFor(layout, pattern.slice(0, layout.generators)), layout);
            assert.notEqual(x, y);
            assert.ok(layouts.isCanonicalGate(layout, { axisX: x, axisY: y }), `${x}, ${y}`);
        }
    }
});

// Harness summaries (scratch fixtures, never committed paths): PCA3D_R3_FIXTURES=<folder holding c2coop/, c2/, c1/>
test('harness closure summaries: c2coop (6, 1), c2 (0, 3), c1 one site', { skip: !process.env.PCA3D_R3_FIXTURES }, async () => {
    const folder = process.env.PCA3D_R3_FIXTURES.replace(/\/?$/, '/');
    const read = async name => JSON.parse(await readFile(`${folder}${name}/pca3d/summary.json`, 'utf8'));
    for (const [name, expected] of [['c2coop', [6, 1]], ['c2', [0, 3]], ['c1', [0, 1]]]) {
        const data = dataFromSummary(await read(name));
        const bytes = new Uint8Array(await readFile(`${folder}${name}/pca3d/pca3d_embedding.npz`));
        const opened = await pca3d.openPca3DEmbedding(data, { fetchImpl: rangeServer(new Map([['/api/file/embedding', bytes]])).fetchImpl });
        const axes = pca3d.describeAxes(data, opened.layout);
        assert.deepEqual(pca3d.defaultAxes(axes, opened.layout), expected, name);
        const columns = await opened.load();
        assert.equal(columns.particles, 4000);
        assert.equal(columns.latents.length, opened.layout.dimension);
    }
});

// ── Viewer basis adapter ────────────────────────────────────────────────────────────────────────────────────────

test('openBasis loads mean, components and mask through the viewer and adapts its calls', async () => {
    const calls = [];
    const viewer = {
        loadBasis: async spec => { calls.push(['loadBasis', spec]); return { componentCount: 2 }; },
        setLatent: z => calls.push(['setLatent', z]),
        setPlane: (cx, cy) => calls.push(['setPlane', cx, cy]),
        setCoordinates: (x, y) => calls.push(['setCoordinates', x, y]),
        getSlice: async (source, axis) => { calls.push(['getSlice', source, axis]); return { source, axis }; }
    };
    const data = { meanUrl: '/m', componentUrls: ['/c1', '/c2'], maskUrl: '/k' };
    const basis = await pca3d.openBasis(viewer, data);
    assert.deepEqual(basis.info, { componentCount: 2 });
    basis.setLatent([1, 2]);
    basis.setPlane([1, 0], [0, 1]);
    basis.setCoordinates(0.5, -1);
    assert.deepEqual(await basis.slice(1, 'xz'), { source: 1, axis: 'xz' });
    assert.deepEqual(calls, [
        ['loadBasis', { meanUrl: '/m', componentUrls: ['/c1', '/c2'], maskUrl: '/k' }],
        ['setLatent', [1, 2]],
        ['setPlane', [1, 0], [0, 1]],
        ['setCoordinates', 0.5, -1],
        ['getSlice', 1, 'xz']
    ]);
    // A one-site layout passes no operators either
    calls.length = 0;
    await pca3d.openBasis(viewer, data, layouts.singleSiteLayout(2));
    assert.equal('operators' in calls[0][1], false);
});

test('openBasis passes the operators under symmetry and refuses a basis that does not match the layout', async () => {
    const layout = pca3d.layoutFromData(dataFromSummary(summaries.d4));
    const specs = [];
    const viewer = info => ({ loadBasis: async spec => { specs.push(spec); return info; }, setLatent() {}, getSlice() {} });
    const data = { meanUrl: '/m', componentUrls: ['/c1', '/c2'], maskUrl: null };
    const basis = await pca3d.openBasis(viewer({ componentCount: 2, sites: 8, latentCount: 16 }), data, layout);
    assert.equal(basis.info.latentCount, 16);
    assert.deepEqual(specs[0].operators, summaries.d4.symmetry.operators);
    assert.ok(!Object.isFrozen(specs[0].operators[1]), 'plain arrays for postMessage');
    await assert.rejects(pca3d.openBasis(viewer({ componentCount: 2 }), data, layout), /composed 1 symmetry sites, but the run has 8/);
    await assert.rejects(pca3d.openBasis(viewer({ componentCount: 2, sites: 8, latentCount: 8 }), data, layout),
        /takes 8 latent coordinates, but the run has 16/);
    await assert.rejects(pca3d.openBasis(viewer({}), { ...data, componentUrls: ['/c1'] }, layout),
        /has 1 component map, but its latents have 2 generators/);
});

// ── Summary ─────────────────────────────────────────────────────────────────────────────────────────────────

// Real Beam outputs of the older copy format, only when PCA3D_PARITY_FIXTURE names a pca3d output folder.
test('real Beam outputs: summary and copy-0 embedding', { skip: !process.env.PCA3D_PARITY_FIXTURE }, async () => {
    const folder = process.env.PCA3D_PARITY_FIXTURE.replace(/\/?$/, '/');
    const summary = JSON.parse(await readFile(folder + 'summary.json', 'utf8'));
    const K = summary.plan.components;
    const data = {
        componentCount: K, nullArtefactShell: 6,
        halfSetResolutions: summary.half_set_fsc.map(c => c.resolution),
        halfSetControlShells: summary.half_set_fsc.map(c => c.control_shell),
        embeddingUrl: '/api/file/embedding'
    };
    assert.deepEqual(pca3d.defaultAxes(pca3d.describeAxes(data)), [0, 1]);
    const bytes = new Uint8Array(await readFile(folder + 'pca3d_embedding.npz'));
    const { fetchImpl } = rangeServer(new Map([['/api/file/embedding', bytes]]));
    const opened = await pca3d.openPca3DEmbedding(data, { fetchImpl });
    const columns = await opened.load();
    assert.equal(columns.particles, summary.plan.particles);
    assert.equal(columns.rowsRead, summary.plan.particles * (summary.plan.symmetry_copies ?? 1));
    assert.equal(opened.layout.sites, 1);
    // Blocks against one whole read of the copy-0 rows
    const expected = await npzColumns(bytes, { keepCopy0: opened.hasCopy });
    sameColumns(columns.latents, Array.from({ length: K }, (_, j) => Float32Array.from(expected.rows, r => expected.value(r, j))), 'real');
});

test('the summary loads through fetch; star_latents becomes a phrase', async () => {
    const files = new Map([
        ['/api/file/s', new TextEncoder().encode(JSON.stringify({ star_latents: 'model' }))]
    ]);
    const { fetchImpl } = rangeServer(files);
    const data = { summaryUrl: '/api/file/s?v=2' };
    const summary = await pca3d.loadSummary(data, { fetchImpl });
    assert.equal(pca3d.starLatentsText(summary), 'model posterior means');
    assert.equal(pca3d.starLatentsText({ star_latents: 'population' }), 'posterior means under the population prior');
    assert.equal(pca3d.starLatentsText({ starLatents: 'population' }), 'posterior means under the population prior');
    assert.equal(pca3d.starLatentsText({}), null);
    await assert.rejects(pca3d.loadSummary({ summaryUrl: '/api/file/none' }, { fetchImpl }), /404/);
});
