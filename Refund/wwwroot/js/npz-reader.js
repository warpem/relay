// Reads arrays out of numpy .npz archives (np.savez and np.savez_compressed) with HTTP range requests, so a page or a
// worker can load one array, or a range of its rows, from a multi-gigabyte archive without downloading the rest. It
// reads the archive tail first (end of central directory record, and the ZIP64 locator and record for archives past
// 4 GB), then the central directory, then per array its local file header and .npy header, then only the bytes the
// caller asked for. Stored entries (np.savez) can be read by row range; deflated entries (np.savez_compressed) are
// inflated whole as they stream in. Arrays must be little-endian and in C order. No dependencies; works on the main
// thread and in workers (needs fetch, and DecompressionStream for deflated entries).

const END_RECORD = 0x06054b50, ZIP64_LOCATOR = 0x07064b50, ZIP64_END_RECORD = 0x06064b50;
const CENTRAL_HEADER = 0x02014b50, LOCAL_HEADER = 0x04034b50;
const SATURATED = 0xffffffff;
// Python writes no archive comment, so the first tail holds the end records and an npz central directory. Only if
// it does not do we read the longest possible tail: an end record with a 64 KiB comment, plus the ZIP64 locator
// and record.
const FIRST_TAIL = 8192;
const FULL_TAIL = 22 + 0xffff + 20 + 56;
// A local header (30 bytes, its name and an extra field; Python's ZIP64 extra is 20 bytes) plus a .npy header,
// which numpy pads to 64 bytes and rarely makes longer than 128.
const HEADER_READ = 30 + 1024 + 1024;
const DEFAULT_CHUNK = 8 << 20;
const STAGE_BYTES = 1 << 20;
const LITTLE_ENDIAN_HOST = new Uint8Array(new Uint16Array([1]).buffer)[0] === 1;

const DTYPES = {
    f8: { size: 8, kind: 'float', View: Float64Array, Native: Float64Array },
    f4: { size: 4, kind: 'float', View: Float32Array, Native: Float32Array },
    f2: { size: 2, kind: 'half', View: Uint16Array, Native: Float32Array },
    i8: { size: 8, kind: 'wide', signed: true, Big: BigInt64Array, Native: Float64Array },
    u8: { size: 8, kind: 'wide', signed: false, Big: BigUint64Array, Native: Float64Array },
    i4: { size: 4, kind: 'int', View: Int32Array, Native: Int32Array, min: -2147483648, max: 2147483647 },
    i2: { size: 2, kind: 'int', View: Int16Array, Native: Int16Array, min: -32768, max: 32767 },
    i1: { size: 1, kind: 'int', View: Int8Array, Native: Int8Array, min: -128, max: 127 },
    u4: { size: 4, kind: 'int', View: Uint32Array, Native: Uint32Array, min: 0, max: 4294967295 },
    u2: { size: 2, kind: 'int', View: Uint16Array, Native: Uint16Array, min: 0, max: 65535 },
    u1: { size: 1, kind: 'int', View: Uint8Array, Native: Uint8Array, min: 0, max: 255 },
    b1: { size: 1, kind: 'int', View: Uint8Array, Native: Uint8Array, min: 0, max: 1 },
};
const SUPPORTED_DTYPES = '<f8, <f4, <f2, <i8, <i4, <i2, <u8, <u4, <u2, |u1, |i1, |b1';

/** Array types `readArray` can return, by the names its `as` option takes. */
const TARGETS = {
    float64: Float64Array, float32: Float32Array, int32: Int32Array, int16: Int16Array, int8: Int8Array,
    uint32: Uint32Array, uint16: Uint16Array, uint8: Uint8Array, bigint64: BigInt64Array, biguint64: BigUint64Array,
};
const INTEGER_RANGES = new Map([
    [Int32Array, [-2147483648, 2147483647]], [Int16Array, [-32768, 32767]], [Int8Array, [-128, 127]],
    [Uint32Array, [0, 4294967295]], [Uint16Array, [0, 65535]], [Uint8Array, [0, 255]],
]);
const FLOAT_TARGETS = new Set([Float64Array, Float32Array]);

/**
 * Opens an .npz archive at `url` (for Relay, a /api/file/{token} URL, which serves byte ranges) and reads its
 * directory. Nothing else is downloaded until arrays are read.
 * @param {string} url
 * @param {{fetchImpl?: typeof fetch, signal?: AbortSignal}} [options]
 * @returns {Promise<NpzArchive>}
 */
export function openNpz(url, options = {}) {
    return NpzArchive.open(url, options);
}

/** An opened .npz archive: its entries, their .npy headers and their data, read by range. */
export class NpzArchive {
    #fetch;
    #tail = null;
    #byName = new Map();
    #headers = new Map();
    #dataStart = new Map();

    /** Use `openNpz`. */
    constructor(url, fetchImpl) {
        this.url = url;
        this.#fetch = fetchImpl;
        /** Archive length in bytes. */
        this.size = 0;
        /**
         * Entries in archive order: `name` (the key, without .npy), `fileName`, `method` (0 stored, 8 deflated),
         * `compressed`, `encrypted`, `compressedSize`, `uncompressedSize`, `localHeaderOffset` and `crc32`.
         */
        this.entries = [];
        /** Response bytes and requests so far, for diagnostics. */
        this.bytesFetched = 0;
        this.requests = 0;
    }

    static async open(url, { fetchImpl, signal } = {}) {
        const fetcher = fetchImpl ?? (typeof globalThis.fetch === 'function' ? globalThis.fetch.bind(globalThis) : null);
        if (!fetcher) throw new Error('npz-reader needs fetch');
        const archive = new NpzArchive(url, fetcher);
        await archive.#readDirectory(signal);
        return archive;
    }

    /** True when the archive has an array with this key (with or without .npy). */
    has(name) {
        return this.#byName.has(name) || this.#byName.has(stripNpy(name));
    }

    /** The directory entry of an array; throws if there is none. */
    entry(name) {
        const entry = this.#byName.get(name) ?? this.#byName.get(stripNpy(name));
        if (!entry) throw new Error(`${this.url} has no array '${name}' (it has ${this.entries.map(e => e.name).join(', ') || 'none'})`);
        return entry;
    }

    /**
     * The .npy header of an array, read once and cached: `dtype` (descr, e.g. '<f8'), `shape`, `fortranOrder`,
     * `itemSize`, `count` (elements), `rowCount` (first axis; 1 for a 0-d array), `rowElements` (elements per row),
     * `headerBytes`, `dataOffset` (archive offset of the first element for stored entries, null for deflated ones),
     * `dataBytes`, and `unsupported` (why `readArray` would refuse it, or null). Callers waiting for the same header
     * share one read; `signal` stops only this caller's wait, and the read itself once no caller waits for it.
     * @returns {Promise<object>}
     */
    header(name, { signal } = {}) {
        const entry = this.entry(name);
        if (signal?.aborted) return Promise.reject(signal.reason);
        let shared = this.#headers.get(entry);
        if (!shared) {
            const controller = new AbortController();
            shared = { controller, promise: null, waiters: 0, settled: false };
            const read = shared;
            read.promise = this.#readHeader(entry, controller.signal);
            read.promise.then(() => { read.settled = true; }, () => {
                read.settled = true;
                if (this.#headers.get(entry) === read) this.#headers.delete(entry);
            });
            this.#headers.set(entry, read);
        }
        return waitShared(shared, signal, () => this.#headers.get(entry) === shared && this.#headers.delete(entry));
    }

    /** Every entry's header, in archive order. */
    headers({ signal } = {}) {
        return Promise.all(this.entries.map(entry => this.header(entry.fileName, { signal })));
    }

    /**
     * Reads an array, or rows `[start, end)` of its first axis, fetching only those bytes (in `chunkBytes` requests,
     * one ahead of the conversion). By default the result keeps the dtype: Float64Array for <f8, Float32Array for
     * <f4 and <f2, the matching integer array for 32-bit and narrower integers, Uint8Array for bools, and
     * Float64Array for 64-bit integers (an error if a value is past 2^53). `as` converts in the same pass, to save
     * memory: 'float64', 'float32', 'int32', 'int16', 'int8', 'uint32', 'uint16', 'uint8', 'bigint64' (from <i8)
     * or 'biguint64' (from <u8), or the array constructor itself. Integer results are range-checked; floating-point
     * data cannot be read as integers. `onProgress(loadedBytes, totalBytes)` follows the data bytes.
     *
     * `keep` drops rows as they stream in, whatever their layout: one truthy (keep) or falsy entry per row read (all
     * rows, or those of `rows`), for stored and deflated entries alike. The result holds only the kept rows, in order,
     * so only they cost memory, although every row read is still downloaded. For pca3d's embedding, a mask of the
     * `copy` == 0 rows keeps one row per particle however the symmetry copies are interleaved.
     * @returns {Promise<{data: ArrayLike<number|bigint>, shape: number[], dtype: string}>}
     */
    async readArray(name, { as, rows, keep, onProgress, signal, chunkBytes = DEFAULT_CHUNK } = {}) {
        const entry = this.entry(name);
        const header = await this.header(name, { signal });
        const label = `${this.url} ${entry.fileName}`;
        if (header.unsupported) throw new Error(`${label} ${header.unsupported}`);
        if (!(chunkBytes >= 1)) throw new RangeError(`chunkBytes must be at least 1, not ${chunkBytes}`);
        chunkBytes = Math.floor(chunkBytes);
        let start = 0, end = header.rowCount;
        if ((rows != null || keep != null) && !header.shape.length)
            throw new RangeError(`${label} is a 0-d array and has no rows to select`);
        if (rows != null) {
            start = rows[0] ?? 0;
            end = rows[1] ?? header.rowCount;
            if (!Number.isSafeInteger(start) || !Number.isSafeInteger(end) || start < 0 || end < start || end > header.rowCount)
                throw new RangeError(`${label}: rows [${start}, ${end}) are outside its ${header.rowCount} rows`);
        }
        if ((start !== 0 || end !== header.rowCount) && entry.method !== 0)
            throw new Error(`${label} is deflated (np.savez_compressed); only stored entries (np.savez) can be read by row range`);
        let kept = end - start;
        if (keep != null) {
            if (typeof keep.length !== 'number' || keep.length !== end - start)
                throw new RangeError(`${label}: keep has ${keep.length} entries for the ${end - start} rows read`);
            kept = 0;
            for (let i = 0; i < keep.length; i++) if (keep[i]) kept++;
        }
        const info = dtypeInfo(header.dtype).info;
        const perRow = header.rowElements;
        const elementIndex = keep == null ? i => start * perRow + i : i => {
            // Only for error messages: the archive index of kept element i.
            for (let r = 0, seen = -1; r < keep.length; r++)
                if (keep[r] && ++seen === Math.floor(i / perRow)) return (start + r) * perRow + i % perRow;
            return NaN;
        };
        const sink = createSink(info, header.dtype, as, kept * perRow, label, elementIndex);
        const target = keep == null ? sink : filterRows(sink, keep, perRow * info.size);
        const total = (end - start) * perRow * info.size;
        const options = { onProgress, signal, chunkBytes };
        if (total > 0) {
            if (entry.method === 0) await this.#streamStored(header.dataOffset + start * perRow * info.size, total, target, options);
            else await this.#streamDeflated(entry, header, total, target, label, options);
        }
        sink.finish();
        return { data: sink.out, shape: header.shape.length ? [kept, ...header.shape.slice(1)] : [], dtype: header.dtype };
    }

    async #readDirectory(signal) {
        let tail = await this.#fetchTail(FIRST_TAIL, signal);
        let at = findEndRecord(tail.bytes);
        if (at < 0 && tail.start > 0) {
            tail = await this.#fetchTail(FULL_TAIL, signal);
            at = findEndRecord(tail.bytes);
        }
        if (at < 0) throw new Error(`${this.url} is not a zip archive (no end of central directory record)`);
        this.#tail = tail;
        this.size = tail.total;
        const view = dataView(tail.bytes);
        const end = tail.start + at;
        let disk = view.getUint16(at + 4, true), centralDisk = view.getUint16(at + 6, true);
        let count = view.getUint16(at + 10, true), centralSize = view.getUint32(at + 12, true), centralOffset = view.getUint32(at + 16, true);
        let locator = null;
        if (end >= 20) {
            const bytes = await this.#read(end - 20, end, signal);
            if (dataView(bytes).getUint32(0, true) === ZIP64_LOCATOR) locator = dataView(bytes);
        }
        if (locator) {
            const recordOffset = uint64(locator, 8);
            const record = dataView(await this.#read(recordOffset, recordOffset + 56, signal));
            if (record.getUint32(0, true) !== ZIP64_END_RECORD) throw new Error(`${this.url}: the ZIP64 locator does not point at a ZIP64 end record`);
            disk = record.getUint32(16, true);
            centralDisk = record.getUint32(20, true);
            count = uint64(record, 32);
            centralSize = uint64(record, 40);
            centralOffset = uint64(record, 48);
        } else if (centralSize === SATURATED || centralOffset === SATURATED) {
            throw new Error(`${this.url}: the end record defers to a ZIP64 record, but there is no ZIP64 locator`);
        }
        if (disk !== 0 || centralDisk !== 0) throw new Error(`${this.url} spans several disks, which is not supported`);
        if (centralOffset + centralSize > end) throw new Error(`${this.url}: the central directory runs past the end record`);
        const central = await this.#read(centralOffset, centralOffset + centralSize, signal);
        const directory = dataView(central);
        const decoder = new TextDecoder();
        for (let i = 0, p = 0; i < count; i++) {
            if (p + 46 > central.length || directory.getUint32(p, true) !== CENTRAL_HEADER)
                throw new Error(`${this.url}: central directory entry ${i} is malformed`);
            const flags = directory.getUint16(p + 8, true), method = directory.getUint16(p + 10, true);
            let compressedSize = directory.getUint32(p + 20, true), uncompressedSize = directory.getUint32(p + 24, true);
            const nameLength = directory.getUint16(p + 28, true), extraLength = directory.getUint16(p + 30, true);
            const commentLength = directory.getUint16(p + 32, true);
            let localHeaderOffset = directory.getUint32(p + 42, true);
            const extraEnd = p + 46 + nameLength + extraLength;
            if (extraEnd + commentLength > central.length) throw new Error(`${this.url}: central directory entry ${i} is truncated`);
            // A ZIP64 extra field holds, in this order, each of these that the fixed fields saturate.
            for (let q = p + 46 + nameLength; q + 4 <= extraEnd;) {
                const id = directory.getUint16(q, true), fieldEnd = q + 4 + directory.getUint16(q + 2, true);
                if (id === 1) {
                    let f = q + 4;
                    const next = () => {
                        if (f + 8 > fieldEnd) throw new Error(`${this.url}: central directory entry ${i} has a short ZIP64 field`);
                        f += 8;
                        return uint64(directory, f - 8);
                    };
                    if (uncompressedSize === SATURATED) uncompressedSize = next();
                    if (compressedSize === SATURATED) compressedSize = next();
                    if (localHeaderOffset === SATURATED) localHeaderOffset = next();
                }
                q = fieldEnd;
            }
            const fileName = decoder.decode(central.subarray(p + 46, p + 46 + nameLength));
            const entry = Object.freeze({
                name: stripNpy(fileName), fileName, method, compressed: method === 8, encrypted: (flags & 1) !== 0,
                compressedSize, uncompressedSize, localHeaderOffset, crc32: directory.getUint32(p + 16, true),
            });
            this.entries.push(entry);
            if (!this.#byName.has(entry.name)) this.#byName.set(entry.name, entry);
            if (!this.#byName.has(fileName)) this.#byName.set(fileName, entry);
            p = extraEnd + commentLength;
        }
        Object.freeze(this.entries);
    }

    async #readHeader(entry, signal) {
        const label = `${this.url} ${entry.fileName}`;
        try {
            if (entry.encrypted) throw new Error('is encrypted');
            if (entry.method !== 0 && entry.method !== 8) throw new Error(`uses zip compression method ${entry.method}; only stored and deflated entries can be read`);
            const start = entry.localHeaderOffset;
            const block = await this.#read(start, Math.min(this.size, start + HEADER_READ), signal);
            const slice = (from, to) => to <= start + block.length ? block.subarray(from - start, to - start) : this.#read(from, to, signal);
            if (block.length < 30) throw new Error('has a truncated local header');
            const local = dataView(block);
            if (local.getUint32(0, true) !== LOCAL_HEADER) throw new Error(`has no local file header at offset ${start}`);
            const dataStart = start + 30 + local.getUint16(26, true) + local.getUint16(28, true);
            if (dataStart + entry.compressedSize > this.size) throw new Error('runs past the end of the archive');
            this.#dataStart.set(entry, dataStart);
            let npy;
            if (entry.method === 0) {
                if (entry.compressedSize < 12) throw new Error('is too short for a .npy array');
                const length = npyHeaderLength(await slice(dataStart, dataStart + 12));
                if (length > entry.compressedSize) throw new Error('ends inside its .npy header');
                npy = parseNpyHeader(await slice(dataStart, dataStart + length));
            } else {
                npy = parseNpyHeader(await this.#inflatedHeader(entry, dataStart, signal));
            }
            return describe(entry, npy, dataStart);
        } catch (error) {
            if (signal?.aborted || error?.name === 'AbortError') throw error;
            throw new Error(`${label} ${error.message}`, { cause: error });
        }
    }

    /** The decompressed bytes of a deflated entry up to the end of its .npy header, from as little input as works. */
    async #inflatedHeader(entry, dataStart, signal) {
        if (typeof DecompressionStream === 'undefined') throw new Error('is deflated, and this environment has no DecompressionStream');
        for (let block = 16384; ; block *= 16) {
            const size = Math.min(entry.compressedSize, block);
            const compressed = await this.#read(dataStart, dataStart + size, signal);
            const reader = new Blob([compressed]).stream().pipeThrough(new DecompressionStream('deflate-raw')).getReader();
            const complete = bytes => bytes.length >= 12 && bytes.length >= npyHeaderLength(bytes);
            let bytes = new Uint8Array(0), failure = null;
            try {
                while (!complete(bytes)) {
                    const { value, done } = await reader.read();
                    if (done) break;
                    bytes = concat([bytes, value], bytes.length + value.length);
                }
            } catch (error) {
                failure = error;
            }
            reader.cancel().catch(() => {});
            if (complete(bytes)) return bytes;
            if (size === entry.compressedSize)
                throw failure ? new Error(`could not be inflated: ${failure.message}`, { cause: failure }) : new Error('ends inside its .npy header');
        }
    }

    async #streamStored(offset, total, sink, { onProgress, signal, chunkBytes }) {
        const link = linkSignal(signal);
        try {
            let loaded = 0;
            for await (const bytes of this.#chunks(offset, offset + total, chunkBytes, link.signal)) {
                sink.write(bytes);
                loaded += bytes.length;
                onProgress?.(loaded, total);
                link.signal.throwIfAborted();
            }
        } finally {
            link.release();
        }
    }

    async #streamDeflated(entry, header, total, sink, label, { onProgress, signal, chunkBytes }) {
        if (typeof DecompressionStream === 'undefined') throw new Error(`${label} is deflated, and this environment has no DecompressionStream`);
        const link = linkSignal(signal);
        const start = this.#dataStart.get(entry);
        const chunks = this.#chunks(start, start + entry.compressedSize, chunkBytes, link.signal);
        let sourceError = null;
        const source = new ReadableStream({
            async pull(controller) {
                try {
                    const { value, done } = await chunks.next();
                    if (done) controller.close();
                    else controller.enqueue(value);
                } catch (error) {
                    sourceError = error;
                    throw error;
                }
            },
            async cancel() {
                await chunks.return();
            },
        }, { highWaterMark: 0 });
        const reader = source.pipeThrough(new DecompressionStream('deflate-raw')).getReader();
        let skip = header.headerBytes, loaded = 0;
        try {
            for (;;) {
                let result;
                try {
                    result = await reader.read();
                } catch (error) {
                    if (signal?.aborted) throw signal.reason;
                    throw sourceError ?? new Error(`${label} could not be inflated: ${error.message}`, { cause: error });
                }
                if (result.done) break;
                let piece = result.value;
                if (skip) {
                    const n = Math.min(skip, piece.length);
                    skip -= n;
                    piece = piece.subarray(n);
                }
                if (!piece.length) continue;
                if (loaded + piece.length > total) throw new Error(`${label} inflates to more bytes than its header declares`);
                sink.write(piece);
                loaded += piece.length;
                onProgress?.(loaded, total);
                link.signal.throwIfAborted();
            }
        } catch (error) {
            reader.cancel(error).catch(() => {});
            throw error;
        } finally {
            link.release();
        }
        if (loaded !== total) throw new Error(`${label} ends after ${loaded} of its ${total} data bytes`);
    }

    /** Bytes [start, end) in requests of up to chunkBytes, with the next request already running. */
    async *#chunks(start, end, chunkBytes, signal) {
        const request = from => {
            const pending = this.#read(from, Math.min(end, from + chunkBytes), signal);
            pending.catch(() => {});
            return pending;
        };
        if (start >= end) return;
        let pending = request(start);
        for (let from = start; from < end; from += chunkBytes) {
            const current = pending;
            pending = from + chunkBytes < end ? request(from + chunkBytes) : null;
            yield await current;
        }
    }

    /** Bytes [start, end), from the cached tail when it holds them. */
    async #read(start, end, signal) {
        signal?.throwIfAborted();
        const tail = this.#tail;
        if (tail && start >= tail.start && end <= tail.start + tail.bytes.length)
            return tail.bytes.subarray(start - tail.start, end - tail.start);
        if (start < 0 || end > this.size || end < start) throw new RangeError(`${this.url}: bytes ${start}-${end - 1} are outside its ${this.size} bytes`);
        if (end === start) return new Uint8Array(0);
        const response = await this.#fetch(this.url, { headers: { Range: `bytes=${start}-${end - 1}` }, signal });
        this.requests++;
        if (response.status === 206) {
            const range = parseContentRange(response.headers.get('Content-Range'));
            if (range && (range.start !== start || range.end !== end)) {
                cancelBody(response);
                throw new Error(`${this.url}: asked for bytes ${start}-${end - 1}, the server sent ${range.start}-${range.end - 1}`);
            }
            const bytes = new Uint8Array(await response.arrayBuffer());
            this.bytesFetched += bytes.length;
            if (bytes.length !== end - start) throw new Error(`${this.url}: asked for ${end - start} bytes at ${start}, got ${bytes.length}`);
            return bytes;
        }
        if (response.status === 200 && start === 0 && end === this.size) {
            const bytes = await this.#readLimited(response, end);
            if (bytes?.length === end) return bytes;
        }
        cancelBody(response);
        throw new Error(response.status === 200
            ? `${this.url}: the server ignored the byte range request; npz arrays are read by range`
            : `${this.url}: HTTP ${response.status} for bytes ${start}-${end - 1}`);
    }

    /** The last `length` bytes (or the whole archive, if shorter), with the archive length. */
    async #fetchTail(length, signal) {
        signal?.throwIfAborted();
        const response = await this.#fetch(this.url, { headers: { Range: `bytes=-${length}` }, signal });
        this.requests++;
        if (response.status === 206) {
            const range = parseContentRange(response.headers.get('Content-Range'));
            if (!range || !Number.isFinite(range.total)) {
                cancelBody(response);
                throw new Error(`${this.url}: the server sent no usable Content-Range header`);
            }
            const bytes = new Uint8Array(await response.arrayBuffer());
            this.bytesFetched += bytes.length;
            if (bytes.length !== range.end - range.start || range.end !== range.total)
                throw new Error(`${this.url}: unexpected tail bytes ${range.start}-${range.end - 1}/${range.total}`);
            return { start: range.start, bytes, total: range.total };
        }
        if (response.status === 200) {
            // The server ignored the range: fine for an archive no longer than the tail, so read at most that much.
            const bytes = await this.#readLimited(response, length);
            if (bytes) return { start: 0, bytes, total: bytes.length };
            throw new Error(`${this.url}: the server ignored the byte range request; npz arrays are read by range`);
        }
        cancelBody(response);
        throw new Error(response.status === 416 ? `${this.url} is empty` : `${this.url}: HTTP ${response.status}`);
    }

    /** The whole body if it is at most `limit` bytes; otherwise null, cancelling the rest of the download. */
    async #readLimited(response, limit) {
        if (!response.body) {
            const bytes = new Uint8Array(await response.arrayBuffer());
            this.bytesFetched += bytes.length;
            return bytes.length <= limit ? bytes : null;
        }
        const reader = response.body.getReader(), parts = [];
        let length = 0;
        for (;;) {
            const { value, done } = await reader.read();
            if (done) return concat(parts, length);
            length += value.length;
            this.bytesFetched += value.length;
            if (length > limit) {
                reader.cancel().catch(() => {});
                return null;
            }
            parts.push(value);
        }
    }
}

/**
 * Parses a .npy header (format version 1, 2 or 3) from bytes that start with its magic string and hold all of it.
 * @returns {{version: number, headerBytes: number, descr: string, fortranOrder: boolean, shape: number[]}}
 */
export function parseNpyHeader(bytes) {
    const length = npyHeaderLength(bytes);
    if (bytes.length < length) throw new Error(`needs ${length} bytes for its .npy header, got ${bytes.length}`);
    const version = bytes[6], body = bytes.subarray(version === 1 ? 10 : 12, length);
    const text = version === 3 ? new TextDecoder().decode(body) : String.fromCharCode(...body);
    const descr = /['"]descr['"]\s*:\s*(['"])(.*?)\1/.exec(text);
    const fortran = /['"]fortran_order['"]\s*:\s*(True|False)/.exec(text);
    const shape = /['"]shape['"]\s*:\s*\(([^)]*)\)/.exec(text);
    if (!descr && /['"]descr['"]\s*:\s*\[/.test(text)) throw new Error('has a structured dtype, which is not supported');
    if (!descr || !fortran || !shape) throw new Error(`has a malformed .npy header: ${text.trim()}`);
    const dims = shape[1].split(',').map(s => s.trim()).filter(Boolean).map(s => {
        const extent = /^\d+L?$/.test(s) ? Number(s.replace('L', '')) : NaN;
        if (!Number.isSafeInteger(extent)) throw new Error(`has a malformed .npy shape: (${shape[1]})`);
        return extent;
    });
    return { version, headerBytes: length, descr: descr[2], fortranOrder: fortran[1] === 'True', shape: dims };
}

/** Length of a .npy header (magic, version, length and dict) from its first 12 bytes. */
function npyHeaderLength(bytes) {
    if (bytes.length < 12) throw new Error('is too short for a .npy header');
    if (bytes[0] !== 0x93 || String.fromCharCode(...bytes.subarray(1, 6)) !== 'NUMPY') throw new Error('is not a .npy array');
    const version = bytes[6], view = dataView(bytes);
    if (version === 1) return 10 + view.getUint16(8, true);
    if (version === 2 || version === 3) return 12 + view.getUint32(8, true);
    throw new Error(`uses .npy format version ${version}.${bytes[7]}; versions 1 to 3 can be read`);
}

function dtypeInfo(descr) {
    const order = descr[0], info = DTYPES[descr.slice(1)];
    if (!info || !'<>|='.includes(order) || descr.length !== 3)
        return { error: `has dtype '${descr}', which cannot be read (supported: ${SUPPORTED_DTYPES})` };
    if (info.size > 1 && (order === '>' || (order === '=' && !LITTLE_ENDIAN_HOST)))
        return { error: `is big-endian ('${descr}'); only little-endian arrays can be read` };
    return { info };
}

function describe(entry, npy, dataStart) {
    const { info, error } = dtypeInfo(npy.descr);
    const shape = Object.freeze([...npy.shape]);
    const product = dims => dims.reduce((a, b) => a * b, 1);
    const count = product(shape), itemSize = info?.size ?? null;
    const cOrder = !npy.fortranOrder || shape.filter(extent => extent > 1).length <= 1;
    if (info && npy.headerBytes + count * itemSize !== entry.uncompressedSize)
        throw new Error(`holds ${entry.uncompressedSize} bytes, but its .npy header declares ${npy.headerBytes + count * itemSize}`);
    return Object.freeze({
        name: entry.name, dtype: npy.descr, shape, fortranOrder: npy.fortranOrder, itemSize, count,
        rowCount: shape.length ? shape[0] : 1, rowElements: shape.length ? product(shape.slice(1)) : 1,
        headerBytes: npy.headerBytes, dataOffset: entry.method === 0 ? dataStart + npy.headerBytes : null,
        dataBytes: itemSize === null ? null : count * itemSize,
        unsupported: error ?? (cOrder ? null : 'is stored in Fortran order; only C-order arrays can be read'),
    });
}

/**
 * Passes on only the bytes of kept rows (keep[r] truthy for row r of those streamed), in runs of consecutive rows
 * that are all kept or all dropped.
 */
function filterRows(sink, keep, rowBytes) {
    let position = 0;
    return {
        write(piece) {
            for (let offset = 0; offset < piece.length;) {
                let row = Math.floor(position / rowBytes);
                const take = !!keep[row];
                const limit = position + piece.length - offset;
                let end = (row + 1) * rowBytes;
                while (end < limit && !!keep[++row] === take) end += rowBytes;
                const n = Math.min(end, limit) - position;
                if (take) sink.write(piece.subarray(offset, offset + n));
                offset += n;
                position += n;
            }
        },
    };
}

/**
 * Converts .npy data bytes, arriving in pieces of any length, into the result array. elementIndex(i) is the archive
 * index of result element i, for error messages.
 */
function createSink(info, descr, as, count, label, elementIndex) {
    const Target = targetType(info, descr, as, label);
    const out = new Target(count), size = info.size;
    if (size > 1 && !LITTLE_ENDIAN_HOST) throw new Error('npz-reader needs a little-endian host');
    if (Target === info.View || (info.kind === 'wide' && Target === info.Big)) {
        const bytes = new Uint8Array(out.buffer, out.byteOffset, out.byteLength);
        let position = 0;
        return {
            out,
            write(piece) {
                if (position + piece.length > bytes.length) throw new Error(`${label} holds more data than its header declares`);
                bytes.set(piece, position);
                position += piece.length;
            },
            finish() {
                if (position !== bytes.length) throw new Error(`${label}: got ${position} of ${bytes.length} data bytes`);
            },
        };
    }
    const range = INTEGER_RANGES.get(Target);
    const mode = info.kind === 'half' || info.kind === 'wide' ? info.kind
        : !range || (info.min >= range[0] && info.max <= range[1]) ? 'set' : 'checked';
    const stage = new Uint8Array(Math.ceil(Math.max(size, Math.min(STAGE_BYTES, count * size)) / 8) * 8);
    let written = 0, fill = 0;
    const overflow = (index, value) => new RangeError(`${label}[${elementIndex(index)}] = ${value} does not fit in ${Target.name}`);
    const convert = n => {
        if (written + n > count) throw new Error(`${label} holds more data than its header declares`);
        if (mode === 'set') {
            out.set(new info.View(stage.buffer, 0, n), written);
        } else if (mode === 'half') {
            const halves = new Uint16Array(stage.buffer, 0, n), table = halfTable();
            for (let i = 0; i < n; i++) out[written + i] = table[halves[i]];
        } else if (mode === 'checked') {
            const source = new info.View(stage.buffer, 0, n), [min, max] = range;
            for (let i = 0; i < n; i++) {
                const value = source[i];
                if (value < min || value > max) throw overflow(written + i, value);
                out[written + i] = value;
            }
        } else {
            // 64-bit integers as two 32-bit words: exact as numbers below 2^53 in magnitude.
            const words = new Uint32Array(stage.buffer, 0, 2 * n), signed = info.signed;
            for (let i = 0; i < n; i++) {
                const lo = words[2 * i], hi = signed ? words[2 * i + 1] | 0 : words[2 * i + 1];
                const value = hi * 4294967296 + lo;
                const exact = hi < 0x200000 && (!signed || (hi >= -0x200000 && value >= -Number.MAX_SAFE_INTEGER));
                if (!exact) throw overflow(written + i, wideText(lo, words[2 * i + 1], signed));
                if (range && (value < range[0] || value > range[1])) throw overflow(written + i, value);
                out[written + i] = value;
            }
        }
        written += n;
    };
    return {
        out,
        write(piece) {
            for (let offset = 0; offset < piece.length;) {
                const n = Math.min(stage.length - fill, piece.length - offset);
                stage.set(piece.subarray(offset, offset + n), fill);
                fill += n;
                offset += n;
                const whole = fill - fill % size;
                if (whole) {
                    convert(whole / size);
                    stage.copyWithin(0, whole, fill);
                    fill -= whole;
                }
            }
        },
        finish() {
            if (fill || written !== count) throw new Error(`${label}: got ${written} of ${count} elements`);
        },
    };
}

function targetType(info, descr, as, label) {
    const Target = as == null || as === 'native' ? info.Native : typeof as === 'string' ? (Object.hasOwn(TARGETS, as) ? TARGETS[as] : null) : as;
    if (!Object.values(TARGETS).includes(Target)) throw new TypeError(`${label}: cannot read into '${as?.name ?? as}'; use one of ${Object.keys(TARGETS).join(', ')}`);
    const bigTarget = Target === BigInt64Array || Target === BigUint64Array;
    if (bigTarget ? Target !== info.Big : (info.kind === 'float' || info.kind === 'half') && !FLOAT_TARGETS.has(Target))
        throw new TypeError(`${label}: cannot read ${descr} data as ${Target.name}`);
    return Target;
}

let HALF_TABLE = null;
function halfTable() {
    if (!HALF_TABLE) {
        HALF_TABLE = new Float32Array(65536);
        for (let h = 0; h < 65536; h++) {
            const sign = h & 0x8000 ? -1 : 1, exponent = (h >> 10) & 0x1f, fraction = h & 0x3ff;
            HALF_TABLE[h] = exponent === 0 ? sign * fraction * 2 ** -24
                : exponent === 31 ? (fraction ? NaN : sign * Infinity)
                : sign * (1 + fraction / 1024) * 2 ** (exponent - 15);
        }
    }
    return HALF_TABLE;
}

function wideText(lo, hi, signed) {
    const value = (BigInt(hi) << 32n) | BigInt(lo);
    return String(signed ? BigInt.asIntN(64, value) : value);
}

function findEndRecord(bytes) {
    const view = dataView(bytes);
    for (let at = bytes.length - 22, stop = Math.max(0, bytes.length - 22 - 0xffff); at >= stop; at--)
        if (bytes[at] === 0x50 && view.getUint32(at, true) === END_RECORD && at + 22 + view.getUint16(at + 20, true) === bytes.length)
            return at;
    return -1;
}

function uint64(view, at) {
    const lo = view.getUint32(at, true), hi = view.getUint32(at + 4, true);
    if (hi >= 0x200000) throw new RangeError('a zip size or offset is past 2^53');
    return hi * 4294967296 + lo;
}

function parseContentRange(value) {
    const match = /^\s*bytes\s+(\d+)-(\d+)\/(\d+|\*)\s*$/i.exec(value ?? '');
    return match ? { start: Number(match[1]), end: Number(match[2]) + 1, total: match[3] === '*' ? NaN : Number(match[3]) } : null;
}

/**
 * Waits for a read that several callers share. Aborting a caller's signal rejects only that caller's wait; the read
 * itself is aborted (and `forget` drops it from the cache, so the next caller starts afresh) once every caller that
 * could abort has, and no caller without a signal waits for it.
 */
function waitShared(shared, signal, forget) {
    if (!signal) shared.pinned = true;
    if (!signal || shared.settled) return shared.promise;
    shared.waiters++;
    return new Promise((resolve, reject) => {
        let done = false;
        const stop = () => {
            done = true;
            shared.waiters--;
            signal.removeEventListener('abort', onAbort);
        };
        const onAbort = () => {
            if (done) return;
            stop();
            reject(signal.reason);
            if (shared.waiters === 0 && !shared.pinned && !shared.settled) {
                forget();
                shared.controller.abort(signal.reason);
            }
        };
        signal.addEventListener('abort', onAbort, { once: true });
        shared.promise.then(
            value => { if (!done) { stop(); resolve(value); } },
            error => { if (!done) { stop(); reject(error); } });
    });
}

/** An abort signal that follows `signal` and can be aborted on its own, to stop requests still running. */
function linkSignal(signal) {
    const controller = new AbortController();
    const forward = () => controller.abort(signal.reason);
    if (signal?.aborted) forward();
    else signal?.addEventListener('abort', forward, { once: true });
    return {
        signal: controller.signal,
        release() {
            signal?.removeEventListener('abort', forward);
            controller.abort();
        },
    };
}

function cancelBody(response) {
    response.body?.cancel().catch(() => {});
}

function concat(parts, length) {
    const out = new Uint8Array(length);
    let at = 0;
    for (const part of parts) {
        out.set(part, at);
        at += part.length;
    }
    return out;
}

function dataView(bytes) {
    return new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
}

function stripNpy(name) {
    return name.endsWith('.npy') ? name.slice(0, -4) : name;
}
