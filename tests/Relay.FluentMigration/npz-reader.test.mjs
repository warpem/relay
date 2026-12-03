import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const source = await readFile(new URL('../../Refund/wwwroot/js/npz-reader.js', import.meta.url), 'utf8');
const { openNpz, parseNpyHeader } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const fixtures = new URL('../../Refund.Tests/TestData/pca3d/', import.meta.url);

// The fixtures come from Refund.Tests/TestData/pca3d/make_fixtures.py; these mirror its formulas.
const arange = (n, f = i => i) => Array.from({ length: n }, (_, i) => f(i));
const DTYPE_KEYS = ['f8_2d', 'f8_3d', 'f4_1d', 'f2_1d', 'i8_1d', 'i8_small', 'i8_unsafe', 'u8_1d', 'i4_1d', 'i2_1d', 'u4_1d',
    'u2_1d', 'u1_1d', 'i1_1d', 'b1_1d', 'empty_f8', 'empty_f4_2d', 'scalar_f8', 'scalar_i8', 'rows_f8', 'f8_big_endian', 'f8_fortran'];
const EXPECTED = {
    f8_2d: { type: Float64Array, shape: [5, 3], values: arange(15, i => i * 0.25 - 1.5) },
    f8_3d: { type: Float64Array, shape: [2, 3, 4], values: arange(24, i => i * 0.125) },
    f4_1d: { type: Float32Array, shape: [7], values: arange(7, i => i * 1.5 - 2) },
    f2_1d: { type: Float32Array, shape: [10], values: [0, 1, -2, 0.5, 65504, 2 ** -24, -(2 ** -14), Infinity, -Infinity, NaN] },
    i8_1d: { type: Float64Array, shape: [7], values: [-3, 0, 5, 2 ** 40, -(2 ** 40), 2 ** 53 - 1, -(2 ** 53 - 1)] },
    i8_small: { type: Float64Array, shape: [3, 2], values: [0, 1, 2, -3, 4, 5] },
    u8_1d: { type: Float64Array, shape: [3], values: [0, 7, 2 ** 53 - 1] },
    i4_1d: { type: Int32Array, shape: [5], values: [-(2 ** 31), -1, 0, 1, 2 ** 31 - 1] },
    i2_1d: { type: Int16Array, shape: [4], values: [-32768, -1, 0, 32767] },
    u4_1d: { type: Uint32Array, shape: [3], values: [0, 1, 2 ** 32 - 1] },
    u2_1d: { type: Uint16Array, shape: [3], values: [0, 1, 65535] },
    u1_1d: { type: Uint8Array, shape: [3], values: [0, 1, 255] },
    i1_1d: { type: Int8Array, shape: [4], values: [-128, -1, 0, 127] },
    b1_1d: { type: Uint8Array, shape: [5], values: [1, 0, 1, 1, 0] },
    empty_f8: { type: Float64Array, shape: [0], values: [] },
    empty_f4_2d: { type: Float32Array, shape: [0, 3], values: [] },
    scalar_f8: { type: Float64Array, shape: [], values: [2.5] },
    scalar_i8: { type: Float64Array, shape: [], values: [7] },
    rows_f8: { type: Float64Array, shape: [1000, 4], values: arange(4000, i => i * 0.5) },
};

/** A fetch that serves files with HTTP range semantics (as ASP.NET's range processing does) and counts traffic. */
function server(files, { ignoreRanges = false } = {}) {
    const stats = { requests: 0, bytes: 0, ranges: [] };
    async function fetchImpl(url, { headers = {}, signal } = {}) {
        signal?.throwIfAborted();
        stats.requests++;
        const file = files.get(url);
        if (!file) return new Response('missing', { status: 404 });
        const header = headers.Range ?? headers.range;
        if (!header || ignoreRanges) {
            let at = 0;
            const body = new ReadableStream({
                pull(controller) {
                    if (at >= file.size) return controller.close();
                    const piece = file.read(at, Math.min(file.size, at + 4096));
                    at += piece.length;
                    stats.bytes += piece.length;
                    controller.enqueue(piece);
                },
            }, { highWaterMark: 0 });
            return new Response(body, { status: 200, headers: { 'Content-Length': String(file.size) } });
        }
        const match = /^bytes=(\d*)-(\d*)$/.exec(header);
        assert.ok(match, `unexpected Range header ${header}`);
        let start, end;
        if (match[1] === '') [start, end] = [Math.max(0, file.size - Number(match[2])), file.size];
        else [start, end] = [Number(match[1]), match[2] === '' ? file.size : Math.min(file.size, Number(match[2]) + 1)];
        if (start >= file.size || end <= start) return new Response(null, { status: 416, headers: { 'Content-Range': `bytes */${file.size}` } });
        const body = file.read(start, end);
        stats.bytes += body.length;
        stats.ranges.push([start, end]);
        return new Response(body, { status: 206, headers: { 'Content-Range': `bytes ${start}-${end - 1}/${file.size}`, 'Content-Length': String(body.length) } });
    }
    return { fetchImpl, stats };
}

const bufferFile = bytes => ({ size: bytes.length, read: (start, end) => new Uint8Array(bytes.subarray(start, end)) });

async function fixture(name, options = {}) {
    const bytes = new Uint8Array(await readFile(new URL(name, fixtures)));
    const url = `/api/file/${name}`;
    const { fetchImpl, stats } = server(new Map([[url, bufferFile(bytes)]]), options);
    return { url, fetchImpl, stats, size: bytes.length, open: (extra = {}) => openNpz(url, { fetchImpl, ...extra }) };
}

function assertValues(actual, expected, message) {
    assert.equal(actual.length, expected.length, message);
    for (let i = 0; i < expected.length; i++) {
        if (Number.isNaN(expected[i])) assert.ok(Number.isNaN(actual[i]), `${message}[${i}]`);
        else assert.ok(Object.is(Number(actual[i]), expected[i]) || Number(actual[i]) === expected[i], `${message}[${i}]: ${actual[i]} != ${expected[i]}`);
    }
}

for (const name of ['dtypes_stored.npz', 'dtypes_compressed.npz']) {
    test(`${name}: lists entries and reads every dtype with its default array type`, async () => {
        const f = await fixture(name);
        const npz = await f.open();
        assert.equal(npz.size, f.size);
        assert.deepEqual(npz.entries.map(e => e.name), DTYPE_KEYS);
        for (const entry of npz.entries) {
            assert.equal(entry.fileName, `${entry.name}.npy`);
            assert.equal(entry.method, name.includes('compressed') ? 8 : 0);
            assert.equal(entry.compressed, name.includes('compressed'));
            if (!entry.compressed) assert.equal(entry.compressedSize, entry.uncompressedSize);
        }
        for (const [key, expected] of Object.entries(EXPECTED)) {
            const result = await npz.readArray(key);
            assert.ok(result.data instanceof expected.type, `${key} is ${result.data.constructor.name}`);
            assert.deepEqual(result.shape, expected.shape, key);
            assertValues(result.data, expected.values, key);
        }
        assert.equal(Object.is((await npz.readArray('f2_1d')).data[0], 0), true);
        const header = await npz.header('f8_2d');
        assert.equal(header.dtype, '<f8');
        assert.deepEqual([header.rowCount, header.rowElements, header.count, header.itemSize], [5, 3, 15, 8]);
        assert.equal(header.dataOffset === null, name.includes('compressed'));
        assert.deepEqual([(await npz.header('scalar_f8')).rowCount, (await npz.header('scalar_f8')).rowElements], [1, 1]);
    });

    test(`${name}: refuses big-endian and Fortran-order arrays with clear errors`, async () => {
        const npz = await (await fixture(name)).open();
        assert.match((await npz.header('f8_big_endian')).unsupported, /big-endian \('>f8'\)/);
        await assert.rejects(npz.readArray('f8_big_endian'), /f8_big_endian\.npy is big-endian/);
        const fortran = await npz.header('f8_fortran');
        assert.equal(fortran.fortranOrder, true);
        await assert.rejects(npz.readArray('f8_fortran'), /Fortran order/);
        await assert.rejects(npz.readArray('missing'), /has no array 'missing'/);
        assert.equal(npz.has('f8_2d'), true);
        assert.equal(npz.has('f8_2d.npy'), true);
        assert.equal(npz.has('missing'), false);
    });

    test(`${name}: converts while reading and range-checks integer results`, async () => {
        const npz = await (await fixture(name)).open();
        const f32 = await npz.readArray('f8_2d', { as: 'float32' });
        assert.ok(f32.data instanceof Float32Array);
        assertValues(f32.data, EXPECTED.f8_2d.values, 'f8_2d as float32');
        const ints = await npz.readArray('i8_small', { as: Int32Array });
        assert.ok(ints.data instanceof Int32Array);
        assert.deepEqual([...ints.data], [0, 1, 2, -3, 4, 5]);
        await assert.rejects(npz.readArray('i8_1d', { as: 'int32' }), err => err instanceof RangeError && /i8_1d\.npy\[3\] = 1099511627776 does not fit in Int32Array/.test(err.message));
        await assert.rejects(npz.readArray('i8_unsafe'), err => err instanceof RangeError && /\[1\] = 9007199254740993 does not fit in Float64Array/.test(err.message));
        await assert.rejects(npz.readArray('f8_2d', { as: 'int32' }), err => err instanceof TypeError && /cannot read <f8 data as Int32Array/.test(err.message));
        await assert.rejects(npz.readArray('u2_1d', { as: 'int16' }), /\[2\] = 65535 does not fit in Int16Array/);
        await assert.rejects(npz.readArray('u1_1d', { as: 'int8' }), /\[2\] = 255 does not fit in Int8Array/);
        await assert.rejects(npz.readArray('f8_2d', { as: 'complex' }), TypeError);
        const big = await npz.readArray('i8_unsafe', { as: 'bigint64' });
        assert.deepEqual([...big.data], [1n, 2n ** 53n + 1n]);
        assert.deepEqual([...(await npz.readArray('u8_1d', { as: 'biguint64' })).data], [0n, 7n, 2n ** 53n - 1n]);
        await assert.rejects(npz.readArray('i4_1d', { as: 'bigint64' }), TypeError);
        assertValues((await npz.readArray('b1_1d', { as: 'float32' })).data, [1, 0, 1, 1, 0], 'b1 as float32');
        assertValues((await npz.readArray('i4_1d', { as: 'float64' })).data, EXPECTED.i4_1d.values, 'i4 as float64');
        assertValues((await npz.readArray('f2_1d', { as: 'float64' })).data, EXPECTED.f2_1d.values, 'f2 as float64');
        assertValues((await npz.readArray('u4_1d', { as: 'float32' })).data, [0, 1, 2 ** 32], 'u4 as float32');
        assert.deepEqual([...(await npz.readArray('i8_small', { as: 'int16' })).data], [0, 1, 2, -3, 4, 5]);
        await assert.rejects(npz.readArray('i8_1d', { as: 'uint32' }), /\[0\] = -3 does not fit in Uint32Array/);
    });
}

test('stored arrays are read by row range in chunks, fetching only those rows', async () => {
    const f = await fixture('dtypes_stored.npz');
    const npz = await f.open();
    const header = await npz.header('rows_f8');
    const before = f.stats.bytes;
    const progress = [];
    const part = await npz.readArray('rows_f8', { rows: [100, 250], chunkBytes: 333, onProgress: (loaded, total) => progress.push([loaded, total]) });
    assert.deepEqual(part.shape, [150, 4]);
    assertValues(part.data, arange(600, i => (400 + i) * 0.5), 'rows 100-250');
    assert.equal(f.stats.bytes - before, 150 * 32, 'only the selected rows were fetched');
    assert.deepEqual(progress.at(-1), [4800, 4800]);
    assert.ok(progress.every(([loaded], i) => i === 0 || loaded > progress[i - 1][0]));
    assert.ok(f.stats.ranges.at(-1)[0] >= header.dataOffset + 100 * 32);
    const tail = await npz.readArray('rows_f8', { rows: [990] });
    assertValues(tail.data, arange(40, i => (3960 + i) * 0.5), 'rows 990-1000');
    assert.deepEqual((await npz.readArray('rows_f8', { rows: [5, 5] })).shape, [0, 4]);
    await assert.rejects(npz.readArray('rows_f8', { rows: [10, 1001] }), RangeError);
    await assert.rejects(npz.readArray('rows_f8', { rows: [-1, 3] }), RangeError);
    await assert.rejects(npz.readArray('scalar_f8', { rows: [0, 1] }), /0-d array/);
    // Odd chunk sizes split elements across requests; conversion must stitch them.
    const odd = await npz.readArray('rows_f8', { rows: [3, 60], chunkBytes: 13, as: 'float32' });
    assertValues(odd.data, arange(228, i => (12 + i) * 0.5), 'odd chunks');
});

test('deflated arrays stream through DecompressionStream whole, and refuse row ranges', async () => {
    const f = await fixture('dtypes_compressed.npz');
    const npz = await f.open();
    const all = await npz.readArray('rows_f8', { chunkBytes: 97, as: 'float32' });
    assertValues(all.data, EXPECTED.rows_f8.values, 'rows_f8 inflated in 97-byte requests');
    await assert.rejects(npz.readArray('rows_f8', { rows: [0, 10] }), /deflated \(np\.savez_compressed\); only stored entries/);
    assert.deepEqual([...(await npz.readArray('rows_f8', { rows: [0, 1000] })).shape], [1000, 4]);
    const progress = [];
    await npz.readArray('f8_3d', { onProgress: (loaded, total) => progress.push([loaded, total]) });
    assert.deepEqual(progress.at(-1), [192, 192]);
});

test('one key of a beam embedding archive costs a small fraction of the file', async () => {
    const f = await fixture('beam_embedding.npz');
    const npz = await f.open();
    assert.deepEqual(npz.entries.map(e => e.name), ['rows', 'copy', 'half', 'amplitude', 'amplitude_sd', 'embedding',
        'embedding_covariance', 'model_embedding', 'model_embedding_covariance', 'data_embedding', 'data_embedding_covariance',
        'noise_inflation', 'log_evidence', 'held_out_log_evidence', 'valid', 'copy_weight']);
    const half = await npz.readArray('half', { as: 'uint8' });
    assertValues(half.data, arange(240, r => Math.floor(r / 2) % 2), 'half');
    assert.equal(f.stats.requests, 3, 'tail, header and data');
    assert.ok(f.stats.bytes < f.size / 5, `fetched ${f.stats.bytes} of ${f.size} bytes`);
    // valid sits in the 8 KiB tail read with the directory, so it needs no request of its own.
    const valid = await npz.readArray('valid');
    assert.ok(valid.data instanceof Uint8Array);
    assertValues(valid.data, arange(240, r => (r % 7 !== 3 ? 1 : 0)), 'valid');
    assert.equal(f.stats.requests, 3);
    const copy = await npz.readArray('copy', { as: 'int32' });
    assertValues(copy.data, arange(240, r => r % 2), 'copy');
    assertValues((await npz.readArray('rows')).data, arange(240, r => Math.floor(r / 2)), 'rows');
    const embedding = await npz.readArray('embedding', { rows: [10, 20], as: 'float32' });
    assert.deepEqual(embedding.shape, [10, 3]);
    assertValues(embedding.data, arange(30, i => Math.fround(0.01 * (10 + Math.floor(i / 3)) - 0.5 * (i % 3))), 'embedding rows 10-20');
    const covariance = await npz.readArray('embedding_covariance', { rows: [239, 240] });
    assert.deepEqual(covariance.shape, [1, 3, 3]);
    assertValues(covariance.data, arange(9, i => {
        const [a, b] = [Math.floor(i / 3), i % 3];
        return 0.001 * 239 + (a === b ? 1 : 0.1 * (a + b));
    }), 'last covariance');
    const inflation = await npz.readArray('noise_inflation');
    assert.equal(inflation.dtype, '<f4');
    assert.ok([...inflation.data].every(Number.isNaN));
    assert.ok(f.stats.bytes < f.size / 2, `fetched ${f.stats.bytes} of ${f.size} bytes`);
});

test('a beam density archive smaller than the tail needs one request even from a server without ranges', async () => {
    const f = await fixture('beam_density.npz', { ignoreRanges: true });
    const npz = await f.open();
    assert.equal(f.stats.requests, 1);
    const read = async key => (await npz.readArray(key)).data;
    assertValues(await read('weights'), [0.5, 0.3, 0.2], 'weights');
    assertValues(await read('candidates'), [1, 2, 4, 8], 'candidates');
    const points = await npz.readArray('points');
    assert.equal(points.dtype, '<i8');
    assert.deepEqual(points.shape, []);
    assertValues(points.data, [240], 'points');
    assertValues(await read('noise_inflation_power'), [0.5], 'power');
    assert.deepEqual((await npz.readArray('covariances')).shape, [3, 3, 3]);
    assertValues(await read('population_mean'), [0.05, 0.05, 0.05], 'population mean');
    for (const header of await npz.headers()) assert.equal(header.unsupported, null, header.name);
    assert.equal(f.stats.requests, 1);
});

test('servers that ignore byte ranges are refused without downloading the archive', async () => {
    const f = await fixture('beam_embedding.npz', { ignoreRanges: true });
    await assert.rejects(f.open(), /ignored the byte range request/);
    assert.ok(f.stats.bytes <= 8192 + 4096, `pulled ${f.stats.bytes} bytes`);
});

test('npy format versions 1, 2 and 3 and full-ZIP64 archives', async () => {
    const versions = await (await fixture('npy_versions.npz')).open();
    for (const major of [1, 2, 3]) {
        const result = await versions.readArray(`v${major}`);
        assert.deepEqual(result.shape, [2, 3]);
        assertValues(result.data, arange(6, i => i + major), `v${major}`);
    }
    const zip64 = await (await fixture('zip64_small.npz')).open();
    assert.deepEqual(zip64.entries.map(e => [e.name, e.method]), [['a', 0], ['b', 8], ['c', 0]]);
    assertValues((await zip64.readArray('a')).data, arange(8, i => i * 1.25), 'a');
    assertValues((await zip64.readArray('a', { rows: [2, 4] })).data, arange(4, i => (4 + i) * 1.25), 'a rows');
    assertValues((await zip64.readArray('b')).data, arange(10, i => i - 5), 'b');
    assertValues((await zip64.readArray('c')).data, [1, 1, 0], 'c');
});

test('aborting stops reads and requests', async () => {
    const f = await fixture('dtypes_stored.npz');
    const npz = await f.open();
    const controller = new AbortController();
    let calls = 0;
    await assert.rejects(npz.readArray('rows_f8', { chunkBytes: 1000, signal: controller.signal, onProgress: () => { calls++; controller.abort(); } }),
        err => err.name === 'AbortError');
    assert.equal(calls, 1);
    const requests = f.stats.requests;
    await new Promise(resolve => setTimeout(resolve, 10));
    assert.ok(f.stats.requests <= requests + 1);
    const deflated = await (await fixture('dtypes_compressed.npz')).open();
    const second = new AbortController();
    await assert.rejects(deflated.readArray('rows_f8', { chunkBytes: 100, signal: second.signal, onProgress: () => second.abort() }),
        err => err.name === 'AbortError');
    await assert.rejects((await fixture('dtypes_stored.npz')).open({ signal: AbortSignal.abort() }), err => err.name === 'AbortError');
    // The archive stays usable after an aborted read.
    assertValues((await npz.readArray('rows_f8', { rows: [0, 1] })).data, [0, 0.5, 1, 1.5], 'after abort');
});

test('parseNpyHeader reads Python dict headers and rejects what it cannot read', () => {
    const header = (dict, version = 1) => {
        const prelude = version === 1 ? 10 : 12;
        const text = dict.padEnd(Math.ceil((prelude + dict.length + 1) / 64) * 64 - prelude - 1, ' ') + '\n';
        const bytes = new Uint8Array(prelude + text.length);
        bytes.set([0x93, ...Buffer.from('NUMPY'), version, 0]);
        const view = new DataView(bytes.buffer);
        if (version === 1) view.setUint16(8, text.length, true);
        else view.setUint32(8, text.length, true);
        bytes.set(Buffer.from(text, 'latin1'), prelude);
        return bytes;
    };
    const python2 = header(`{'descr': '<i4', 'fortran_order': False, 'shape': (3L, 4L), }`);
    const parsed = parseNpyHeader(python2);
    assert.deepEqual([parsed.descr, parsed.fortranOrder, parsed.shape, parsed.version, parsed.headerBytes], ['<i4', false, [3, 4], 1, python2.length]);
    assert.throws(() => parseNpyHeader(python2.subarray(0, 40)), /needs 128 bytes/);
    assert.deepEqual(parseNpyHeader(header(`{"descr": "|b1", "fortran_order": True, "shape": ()}`, 2)).shape, []);
    assert.throws(() => parseNpyHeader(header(`{'descr': [('x', '<f4')], 'fortran_order': False, 'shape': (2,), }`)), /structured dtype/);
    assert.throws(() => parseNpyHeader(header(`{'descr': '<f8', 'shape': (2,), }`)), /malformed/);
    assert.throws(() => parseNpyHeader(header(`{'descr': '<f8', 'fortran_order': False, 'shape': (-2,), }`)), /malformed .npy shape/);
    const future = header(`{'descr': '<f8', 'fortran_order': False, 'shape': (2,), }`, 2);
    future[6] = 4;
    assert.throws(() => parseNpyHeader(future), /version 4\.0/);
    assert.throws(() => parseNpyHeader(new Uint8Array(64)), /not a \.npy array/);
});

/** A .npy header (version 1) for a C-order array. */
function npyHeader(descr, shape) {
    const dict = `{'descr': '${descr}', 'fortran_order': False, 'shape': (${shape.join(', ')}${shape.length === 1 ? ',' : ''}), }`;
    const total = Math.ceil((10 + dict.length + 1) / 64) * 64;
    const bytes = new Uint8Array(total);
    bytes.set([0x93, ...Buffer.from('NUMPY'), 1, 0]);
    new DataView(bytes.buffer).setUint16(8, total - 10, true);
    bytes.set(Buffer.from(dict.padEnd(total - 11, ' ') + '\n', 'latin1'), 10);
    return bytes;
}

test('archives past 4 GiB: ZIP64 sizes, offsets and end records, read without touching the bulk', async () => {
    // As Python writes them: a 5.2 GB stored float32 array (sizes in the ZIP64 extra), then an entry whose local
    // header sits past 4 GiB (its offset in the ZIP64 extra), then the central directory, ZIP64 end record,
    // locator and an end record with the central directory offset saturated.
    const count = 1_300_000_000, value = i => (i % 1000) * 0.25;
    const segments = [];
    let size = 0;
    const append = bytes => { segments.push({ start: size, bytes }); size += bytes.length; };
    const local = (name, method, dataLength) => {
        const nameBytes = Buffer.from(name), bytes = new Uint8Array(30 + nameBytes.length + 20), view = new DataView(bytes.buffer);
        view.setUint32(0, 0x04034b50, true); view.setUint16(4, 45, true); view.setUint16(8, method, true);
        view.setUint32(18, 0xffffffff, true); view.setUint32(22, 0xffffffff, true);
        view.setUint16(26, nameBytes.length, true); view.setUint16(28, 20, true);
        bytes.set(nameBytes, 30);
        view.setUint16(30 + nameBytes.length, 1, true); view.setUint16(32 + nameBytes.length, 16, true);
        view.setBigUint64(34 + nameBytes.length, BigInt(dataLength), true); view.setBigUint64(42 + nameBytes.length, BigInt(dataLength), true);
        return bytes;
    };
    const hugeHeader = npyHeader('<f4', [count]), hugeLength = hugeHeader.length + count * 4;
    append(local('huge.npy', 0, hugeLength));
    append(hugeHeader);
    const bulkStart = size;
    size += count * 4;
    const tailOffset = size;
    const tailNpy = new Uint8Array([...npyHeader('<i8', [3]), ...new Uint8Array(new BigInt64Array([-1n, 2n ** 40n, 5n]).buffer)]);
    append(local('tail.npy', 0, tailNpy.length));
    append(tailNpy);
    const central = (name, uncompressed, offset) => {
        const nameBytes = Buffer.from(name), fields = [];
        let fixedSize = uncompressed, fixedOffset = offset;
        if (uncompressed > 0xfffffffe) { fields.push(uncompressed, uncompressed); fixedSize = 0xffffffff; }
        if (offset > 0xfffffffe) { fields.push(offset); fixedOffset = 0xffffffff; }
        const extra = fields.length ? 4 + 8 * fields.length : 0;
        const bytes = new Uint8Array(46 + nameBytes.length + extra), view = new DataView(bytes.buffer);
        view.setUint32(0, 0x02014b50, true); view.setUint16(4, 45, true); view.setUint16(6, 45, true);
        view.setUint32(20, fixedSize, true); view.setUint32(24, fixedSize, true);
        view.setUint16(28, nameBytes.length, true); view.setUint16(30, extra, true); view.setUint32(42, fixedOffset, true);
        bytes.set(nameBytes, 46);
        if (extra) {
            view.setUint16(46 + nameBytes.length, 1, true); view.setUint16(48 + nameBytes.length, 8 * fields.length, true);
            fields.forEach((field, i) => view.setBigUint64(50 + nameBytes.length + 8 * i, BigInt(field), true));
        }
        return bytes;
    };
    const centralOffset = size;
    append(central('huge.npy', hugeLength, 0));
    append(central('tail.npy', tailNpy.length, tailOffset));
    const centralSize = size - centralOffset, recordOffset = size;
    const record = new Uint8Array(56 + 20 + 22), view = new DataView(record.buffer);
    view.setUint32(0, 0x06064b50, true); view.setBigUint64(4, 44n, true); view.setUint16(12, 45, true); view.setUint16(14, 45, true);
    view.setBigUint64(24, 2n, true); view.setBigUint64(32, 2n, true); view.setBigUint64(40, BigInt(centralSize), true); view.setBigUint64(48, BigInt(centralOffset), true);
    view.setUint32(56, 0x07064b50, true); view.setBigUint64(64, BigInt(recordOffset), true); view.setUint32(72, 1, true);
    view.setUint32(76, 0x06054b50, true); view.setUint16(84, 2, true); view.setUint16(86, 2, true);
    view.setUint32(88, centralSize, true); view.setUint32(92, 0xffffffff, true);
    append(record);
    assert.ok(tailOffset > 2 ** 32 && centralOffset > 2 ** 32);
    const file = {
        size,
        read(start, end) {
            const out = new Uint8Array(end - start);
            for (const { start: at, bytes } of segments) {
                const a = Math.max(start, at), b = Math.min(end, at + bytes.length);
                if (a < b) out.set(bytes.subarray(a - at, b - at), a - start);
            }
            const a = Math.max(start, bulkStart), b = Math.min(end, bulkStart + count * 4);
            if (a < b) {
                const first = Math.floor((a - bulkStart) / 4), last = Math.ceil((b - bulkStart) / 4);
                const values = Float32Array.from({ length: last - first }, (_, i) => value(first + i));
                out.set(new Uint8Array(values.buffer).subarray(a - bulkStart - first * 4, b - bulkStart - first * 4), a - start);
            }
            return out;
        },
    };
    const { fetchImpl, stats } = server(new Map([['/huge.npz', file]]));
    const npz = await openNpz('/huge.npz', { fetchImpl });
    assert.equal(npz.size, size);
    assert.deepEqual(npz.entries.map(e => [e.name, e.uncompressedSize, e.localHeaderOffset]), [['huge', hugeLength, 0], ['tail', tailNpy.length, tailOffset]]);
    const header = await npz.header('huge');
    assert.deepEqual(header.shape, [count]);
    assert.equal(header.dataOffset, bulkStart);
    const rows = await npz.readArray('huge', { rows: [1_200_000_000, 1_200_000_010], chunkBytes: 7 });
    assertValues(rows.data, arange(10, i => value(1_200_000_000 + i)), 'rows past 4 GiB');
    assertValues((await npz.readArray('tail')).data, [-1, 2 ** 40, 5], 'tail');
    assert.ok(stats.bytes < 20_000, `fetched ${stats.bytes} bytes`);
});

test('a missing archive or a non-zip file fails clearly', async () => {
    const { fetchImpl } = server(new Map([['/text', bufferFile(new Uint8Array(Buffer.from('not a zip archive at all')))]]));
    await assert.rejects(openNpz('/missing', { fetchImpl }), /HTTP 404/);
    await assert.rejects(openNpz('/text', { fetchImpl }), /not a zip archive/);
});

const covarianceValue = (r, i) => {
    const [a, b] = [Math.floor(i / 3), i % 3];
    return 0.001 * r + (a === b ? 1 : 0.1 * (a + b));
};

test('keep drops interleaved symmetry copies as rows stream in, so only particles cost memory', async () => {
    const f = await fixture('beam_embedding.npz');
    const npz = await f.open();
    // 120 particles under a 2-fold symmetry, as beam writes them: row = particle * 2 + copy.
    const copy = await npz.readArray('copy');
    const keep = Uint8Array.from(copy.data, c => (c === 0 ? 1 : 0));
    // Odd chunks split rows across requests; runs of kept and dropped rows must be stitched.
    const embedding = await npz.readArray('embedding', { keep, as: 'float32', chunkBytes: 13 });
    assert.deepEqual(embedding.shape, [120, 3]);
    assert.equal(embedding.data.length, 360);
    assertValues(embedding.data, arange(360, i => Math.fround(0.01 * (2 * Math.floor(i / 3)) - 0.5 * (i % 3))), 'copy-0 embedding');
    const covariance = await npz.readArray('embedding_covariance', { keep, chunkBytes: 100 });
    assert.deepEqual(covariance.shape, [120, 3, 3]);
    assertValues(covariance.data.subarray(9 * 7, 9 * 8), arange(9, i => covarianceValue(14, i)), 'particle 7 covariance');
    assertValues((await npz.readArray('valid', { keep })).data, arange(120, p => ((2 * p) % 7 !== 3 ? 1 : 0)), 'valid');
    assertValues((await npz.readArray('rows', { keep })).data, arange(120, p => p), 'rows');
    // With a row range, keep has an entry per row of the range.
    const part = await npz.readArray('embedding', { rows: [10, 20], keep: keep.subarray(10, 20) });
    assert.deepEqual(part.shape, [5, 3]);
    assertValues(part.data, arange(15, i => 0.01 * (10 + 2 * Math.floor(i / 3)) - 0.5 * (i % 3)), 'rows 10-20, copy 0');
    assert.deepEqual((await npz.readArray('amplitude', { keep: new Uint8Array(240) })).shape, [0]);
    await assert.rejects(npz.readArray('embedding', { keep: keep.subarray(0, 5) }), /keep has 5 entries for the 240 rows read/);
});

test('keep filters deflated entries too, and errors name the archive index', async () => {
    const npz = await (await fixture('dtypes_compressed.npz')).open();
    const keep = Uint8Array.from(arange(1000, r => (r % 3 === 1 ? 1 : 0)));
    const rows = await npz.readArray('rows_f8', { keep, chunkBytes: 97 });
    assert.deepEqual(rows.shape, [333, 4]);
    assertValues(rows.data, arange(333 * 4, i => (4 * (3 * Math.floor(i / 4) + 1) + i % 4) * 0.5), 'every third row');
    const stored = await (await fixture('dtypes_stored.npz')).open();
    await assert.rejects(stored.readArray('i8_1d', { as: 'uint32', keep: Uint8Array.from([0, 1, 0, 0, 1, 0, 0]) }),
        /i8_1d\.npy\[4\] = -1099511627776 does not fit in Uint32Array/);
    await assert.rejects(stored.readArray('scalar_f8', { keep: [1] }), /0-d array/);
});

test('one caller aborting does not fail others waiting for the same header', async () => {
    const f = await fixture('dtypes_stored.npz');
    // Requests take 20 ms, so a header read is still in flight when a caller aborts.
    const slow = (url, init) => new Promise((resolve, reject) => {
        const timer = setTimeout(() => f.fetchImpl(url, init).then(resolve, reject), 20);
        init?.signal?.addEventListener('abort', () => { clearTimeout(timer); reject(init.signal.reason); }, { once: true });
    });
    const npz = await openNpz(f.url, { fetchImpl: slow });
    const first = new AbortController();
    // f8_2d is the first entry, so its local header lies outside the tail read with the directory.
    const a = npz.readArray('f8_2d', { signal: first.signal });
    const b = npz.readArray('f8_2d', { rows: [0, 2] });
    setTimeout(() => first.abort(), 5);
    const [ra, rb] = await Promise.allSettled([a, b]);
    assert.equal(ra.status, 'rejected');
    assert.equal(ra.reason.name, 'AbortError');
    assert.equal(rb.status, 'fulfilled', rb.reason?.message);
    assertValues(rb.value.data, arange(6, i => i * 0.25 - 1.5), 'f8_2d rows 0-2');

    // Once every waiter has aborted, the shared read stops, and the next caller starts afresh.
    const c1 = new AbortController(), c2 = new AbortController();
    const c = npz.header('f8_3d', { signal: c1.signal }), d = npz.header('f8_3d', { signal: c2.signal });
    setTimeout(() => { c1.abort(); c2.abort(); }, 5);
    await assert.rejects(c, err => err.name === 'AbortError');
    await assert.rejects(d, err => err.name === 'AbortError');
    assert.deepEqual((await npz.header('f8_3d')).shape, [2, 3, 4]);
    await assert.rejects(npz.header('f8_3d', { signal: AbortSignal.abort() }), err => err.name === 'AbortError');
    assertValues((await npz.readArray('f8_3d')).data, arange(24, i => i * 0.125), 'f8_3d');
});

test('archives Python writes in ZIP64 form: central ZIP64 extras, a locator and an end record that is not saturated', async () => {
    for (const name of ['python_zip64.npz', 'python_zip64_compressed.npz']) {
        const npz = await (await fixture(name)).open();
        const method = name.includes('compressed') ? 8 : 0;
        assert.deepEqual(npz.entries.map(e => [e.name, e.method]), [['copy', method], ['embedding', method], ['valid', method], ['small', method]]);
        const copy = await npz.readArray('copy', { as: 'uint8' });
        assertValues(copy.data, arange(300, r => r % 2), `${name} copy`);
        const embedding = await npz.readArray('embedding');
        assert.deepEqual(embedding.shape, [300, 3]);
        assertValues(embedding.data, arange(900, i => i * 0.5), `${name} embedding`);
        assertValues((await npz.readArray('valid')).data, arange(300, r => (r % 5 !== 1 ? 1 : 0)), `${name} valid`);
        assertValues((await npz.readArray('small')).data, [0, 1, 2], `${name} small`);
        const particles = await npz.readArray('embedding', { keep: Uint8Array.from(copy.data, c => (c === 0 ? 1 : 0)) });
        assert.deepEqual(particles.shape, [150, 3]);
        assertValues(particles.data, arange(450, i => (6 * Math.floor(i / 3) + i % 3) * 0.5), `${name} copy 0`);
        if (!method) assertValues((await npz.readArray('embedding', { rows: [290, 300] })).data, arange(30, i => (870 + i) * 0.5), 'rows 290-300');
    }
});

test('a deflated entry past the first 16 KiB: its .npy header inflates from a truncated prefix', async () => {
    const f = await fixture('deflated_large.npz');
    const npz = await f.open();
    assert.ok(npz.entry('noise').compressedSize > 16384);
    const header = await npz.header('noise');
    assert.deepEqual([header.dtype, ...header.shape], ['<u4', 8192]);
    assert.ok(f.stats.ranges.some(([start, end]) => end - start === 16384), 'the header came from a 16 KiB prefix');
    const noise = await npz.readArray('noise', { chunkBytes: 5000 });
    assert.ok(noise.data instanceof Uint32Array);
    for (let i = 0; i < 8192; i++)
        if (noise.data[i] !== ((Math.imul(i, 2654435761 | 0) + 12345) >>> 0)) assert.fail(`noise[${i}] = ${noise.data[i]}`);
    assertValues((await npz.readArray('after')).data, [-2, -1, 0, 1, 2], 'after');
});
