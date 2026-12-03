/**
 * Module worker holding the pca3d explorer's particle columns (one row per particle), so binning
 * and gate counting never block the page:
 *   new Worker(new URL('./pca3d-latent-worker.js', import.meta.url), { type: 'module' })
 * pca3d-latent.js is the main-thread client.
 *
 * Messages received (every request carries a numeric id):
 *   { type: 'load', id, particles, layout: {format, sites, generators, operators, closure} | null,
 *     latents: Float32Array[D], valid: Uint8Array, half: Int8Array | null,
 *     amplitude: Float32Array | null }                                           (transferred)
 *     Without layout, componentCount (round 2) gives a one-site layout of that many columns.
 *   { type: 'bin', id, axisX, axisY | null, extent: {x0, x1, y0, y1}, binsX, binsY, filters,
 *     pointBudget = 4194304 }
 *   { type: 'evaluate', id, selection, withMeans }
 *   { type: 'means', id, selection }
 * Replies:
 *   { type: 'loaded', id, particles, validCount, halves: [n0, n1] (valid particles per half),
 *     axisStats: columnStats[A] (valid particles, every relabelling: site axes pool their
 *     generator's G columns, trivial sums use u_k, signed sums pool ±u_k), amplitude }
 *   { type: 'binned', id, axisX, axisY, extent, binsX, binsY, counts: Float32Array | null, max,
 *     inside, eligible (eligible particles), marginX: Float32Array, marginXMax,
 *     marginY: Float32Array | null, marginYMax, relabellings: G, points: eligible × G,
 *     sampledParticles, sampleFraction }                                          (transferred)
 *   { type: 'evaluated', id, countsByPoses: {repose, original, reposedRows}, invariantGates: boolean[],
 *     gateMeansByPoses: {repose, original} | null }   (means: (Float64Array(D) | null)[gates])
 *   { type: 'means', id, gateMeansByPoses }
 *   { type: 'error', id, requestType, message, aborted? }
 * Histograms count every relabelling of each eligible particle under `filters` (the
 * selection.filters shape); above pointBudget points they bin the particles of a deterministic
 * sample (contract §3.3). Up to four eligibility masks are cached by filters, and each gate's hit
 * bitset (LRU, at most 256 MiB) by its shape, axes, geometry and invert, so a filter change only
 * combines and counts again and editing one gate scans that gate only. 'means' works through the
 * particles 65,536 at a time and stops (an 'error' reply with aborted: true) when a newer
 * 'means', 'evaluate' or 'load' arrives.
 */

import {
    combineHits, compileSelection, countHits, countRows, createHitCache, createMeansAccumulator,
    eligiblePairs, evaluateSelection, gateHits, gateKey, negatedColumn, siteSumArrays
} from './pca3d-gates.js';
import { makeLayout, singleSiteLayout } from './pca3d-layout.js';
import {
    POINT_BUDGET, axisStats, binWithMarginals, columnStats, eligibleMask, filtersKey, maskIndices,
    relabelledPairs, sampleFraction, sampleMask
} from './pca3d-latent-core.js';

const MASK_CACHE = 4;
const HIT_CACHE_BYTES = 256 * 1024 * 1024;
const MEANS_CHUNK = 65536;
// From this many sites on, counting straight from the hit bitsets (countHits) beats writing the classes first.
const COUNT_FROM_BITS_SITES = 8;

// A column of the expected type (other array types are converted, BigInts included).
function checkColumn(column, n, what, Type) {
    if (column == null) return null;
    if (typeof column.length !== 'number') throw new Error(`${what} must be an array`);
    if (column.length !== n) throw new Error(`${what} has ${column.length} rows, expected ${n}`);
    return column instanceof Type ? column : Type.from(column, Number);
}

/** The layout a load message describes (contract §4.1: rebuilt with makeLayout on this side). */
export function layoutFromMessage(message) {
    const wire = message.layout;
    if (wire == null) {
        const K = message.componentCount;
        if (!Number.isInteger(K) || K < 1) throw new Error('componentCount must be a positive integer');
        return singleSiteLayout(K);
    }
    const layout = makeLayout({
        format: wire.format ?? 'closure', symmetry: wire.symmetry ?? null, operators: wire.operators ?? null,
        generators: wire.generators, closure: wire.closure ?? null
    });
    if (wire.sites != null && wire.sites !== layout.sites)
        throw new Error(`the layout says ${wire.sites} sites but its operators make ${layout.sites}`);
    return layout;
}

function defaultYield() {
    if (typeof setImmediate === 'function') return new Promise(resolve => setImmediate(resolve));
    if (typeof MessageChannel === 'function') {
        return new Promise(resolve => {
            const channel = new MessageChannel();
            channel.port1.onmessage = () => {
                channel.port1.close();
                resolve();
            };
            channel.port2.postMessage(0);
        });
    }
    return new Promise(resolve => setTimeout(resolve, 0));
}

/**
 * The worker's state and message handling, without worker globals (node:test drives it).
 * handle(message) → { reply, transfer }, or a Promise of it for 'means'.
 * options.yieldControl: () => Promise, awaited between 'means' chunks (default: a macrotask).
 * counters.gateScans counts gate bitsets computed (not read from the cache).
 */
export function createLatentWorkerHandler({ yieldControl = defaultYield, meansChunk = MEANS_CHUNK } = {}) {
    let columns = null;
    let masks = new Map();
    let hits = createHitCache(HIT_CACHE_BYTES);
    let scratch = null;
    let meansJob = null;
    const counters = { gateScans: 0 };

    function cancelMeans() {
        if (meansJob !== null) meansJob.cancelled = true;
        meansJob = null;
    }

    function load(message) {
        const n = message.particles;
        if (!Number.isInteger(n) || n < 0) throw new Error('particles must be a non-negative integer');
        const layout = layoutFromMessage(message);
        const D = layout.dimension, G = layout.sites;
        if (!Array.isArray(message.latents) || message.latents.length !== D)
            throw new Error(`latents must hold ${D} columns`);
        const latents = message.latents.map((c, j) => checkColumn(c, n, `latent column ${j}`, Float32Array));
        const valid = checkColumn(message.valid, n, 'valid', Uint8Array);
        if (valid === null) throw new Error('valid is required');
        const half = checkColumn(message.half ?? null, n, 'half', Int8Array);
        const amplitude = checkColumn(message.amplitude ?? null, n, 'amplitude', Float32Array);
        const siteSums = G > 1 ? siteSumArrays(latents, layout, n) : [];
        const negatedSums = siteSums.map((u, k) => (layout.signed[k] === 1 ? negatedColumn(u) : null));
        columns = { particles: n, layout, latents, siteSums, negatedSums, valid, half, amplitude };
        masks = new Map();
        hits = createHitCache(HIT_CACHE_BYTES);
        scratch = { classes: new Uint8Array(n * G), eligible: new Uint8Array(n) };
        let validCount = 0;
        const halves = [0, 0];
        for (let i = 0; i < n; i++) {
            if (!valid[i]) continue;
            validCount++;
            if (half !== null && (half[i] === 0 || half[i] === 1)) halves[half[i]]++;
        }
        return {
            reply: {
                type: 'loaded', id: message.id, particles: n, validCount, halves,
                axisStats: axisStats(columns, layout, valid),
                amplitude: amplitude === null ? null : columnStats(amplitude, valid)
            },
            transfer: []
        };
    }

    // Eligibility under filters: the particle mask, its index list and (lazily) the pair bitset.
    function mask(filters) {
        const key = filtersKey(filters);
        let m = masks.get(key);
        if (m) {
            masks.delete(key);
            masks.set(key, m);
            return m;
        }
        const eligible = eligibleMask(columns, filters);
        let count = 0;
        for (let i = 0; i < eligible.length; i++) count += eligible[i];
        m = { eligible, count, pairs: null, samples: new Map() };
        masks.set(key, m);
        while (masks.size > MASK_CACHE) masks.delete(masks.keys().next().value);
        return m;
    }

    function pairBits(m) {
        if (m.pairs === null) m.pairs = eligiblePairs(m.eligible, columns.particles, columns.layout.sites);
        return m.pairs;
    }

    function sample(m, fraction) {
        let indices = m.samples.get(fraction);
        if (!indices) {
            indices = maskIndices(fraction >= 1 ? m.eligible : sampleMask(columns.particles, m.eligible, fraction));
            m.samples.set(fraction, indices);
            while (m.samples.size > 2) m.samples.delete(m.samples.keys().next().value);
        }
        return indices;
    }

    function axis(value, what, allowNull) {
        if (value == null && allowNull) return null;
        const A = columns.layout.axisCount;
        if (!Number.isInteger(value) || value < 0 || value >= A)
            throw new Error(`${what} ${value} is out of range for ${A} axes`);
        return value;
    }

    function bins(value, what) {
        if (!Number.isInteger(value) || value < 1 || value > 4096) throw new Error(`${what} must be an integer in [1, 4096]`);
        return value;
    }

    function bin(message) {
        const axisX = axis(message.axisX, 'axisX', false);
        const axisY = axis(message.axisY, 'axisY', true);
        const e = message.extent ?? {};
        const finite = (a, b) => Number.isFinite(a) && Number.isFinite(b) && b > a;
        if (!finite(e.x0, e.x1) || (axisY !== null && !finite(e.y0, e.y1)))
            throw new Error('extent needs finite x0 < x1 (and y0 < y1)');
        const binsX = bins(message.binsX, 'binsX');
        const binsY = axisY === null ? (Number.isInteger(message.binsY) ? message.binsY : 0) : bins(message.binsY, 'binsY');
        const budget = message.pointBudget ?? POINT_BUDGET;
        if (!Number.isInteger(budget) || budget < 1) throw new Error('pointBudget must be a positive integer');
        const extent = axisY === null ? { x0: e.x0, x1: e.x1 } : { x0: e.x0, x1: e.x1, y0: e.y0, y1: e.y1 };
        const { layout } = columns;
        const G = layout.sites;
        const m = mask(message.filters);
        const fraction = sampleFraction(m.count, G, budget);
        const indices = sample(m, fraction);
        const result = binWithMarginals({ pairs: relabelledPairs(columns, layout, axisX, axisY), indices }, extent, binsX, binsY);
        const transfer = [result.marginX.buffer];
        if (result.counts) transfer.push(result.counts.buffer);
        if (result.marginY) transfer.push(result.marginY.buffer);
        return {
            reply: {
                type: 'binned', id: message.id, axisX, axisY, extent, binsX, binsY, ...result,
                eligible: m.count, relabellings: G, points: m.count * G, sampledParticles: indices.length,
                sampleFraction: fraction
            },
            transfer
        };
    }

    // The hit bitsets of a selection's gates, from the cache or scanned once.
    function gateBits(selection) {
        const { layout, particles: n } = columns;
        const s = compileSelection(selection, layout);
        const m = mask(s.source.filters);
        const list = s.gates.map(gate => {
            const key = gateKey(gate);
            let bits = hits.get(key);
            if (!bits) {
                bits = gateHits(gate, columns, layout, n);
                counters.gateScans++;
                hits.set(key, bits);
            }
            return bits;
        });
        return { s, m, list };
    }

    // Classes of a selection into the scratch buffer.
    function classify(selection) {
        const { s, m, list } = gateBits(selection);
        combineHits(list, pairBits(m), columns.particles, columns.layout.sites, scratch.classes);
        return { s, m };
    }

    function evaluate(message) {
        const { layout, particles: n } = columns;
        const withMeans = message.withMeans === true;
        let countsByPoses, s;
        if (withMeans || layout.sites < COUNT_FROM_BITS_SITES) {
            const classified = classify(message.selection);
            s = classified.s;
            countsByPoses = countRows(scratch.classes, classified.m.eligible, columns.half, n, layout.sites, s.invariant);
        } else {
            const bits = gateBits(message.selection);
            s = bits.s;
            // Beyond 32 sites or gates countHits goes through classes: the scratch ones, never a second n·G array.
            countsByPoses = countHits(bits.list, bits.m.eligible, columns.half, n, layout.sites, s.invariant,
                { classes: scratch.classes, pairs: layout.sites > 32 || bits.list.length > 32 ? pairBits(bits.m) : null });
        }
        let gateMeansByPoses = null;
        if (withMeans) {
            const acc = createMeansAccumulator(layout, s.invariant);
            acc.add(columns.latents, scratch.classes, 0, n);
            gateMeansByPoses = { repose: acc.means('repose'), original: acc.means('original') };
        }
        return {
            reply: { type: 'evaluated', id: message.id, countsByPoses, invariantGates: [...s.invariant], gateMeansByPoses },
            transfer: []
        };
    }

    async function means(message) {
        const { layout, particles: n } = columns;
        const { s } = classify(message.selection);
        const job = { cancelled: false };
        meansJob = job;
        const acc = createMeansAccumulator(layout, s.invariant);
        const latents = columns.latents, classes = scratch.classes;
        for (let start = 0; start < n; start += meansChunk) {
            acc.add(latents, classes, start, Math.min(n, start + meansChunk));
            if (start + meansChunk < n) {
                await yieldControl();
                if (job.cancelled) {
                    return {
                        reply: { type: 'error', id: message.id, requestType: 'means', aborted: true, message: 'a newer request replaced this one' },
                        transfer: []
                    };
                }
            }
        }
        if (meansJob === job) meansJob = null;
        return { reply: { type: 'means', id: message.id, gateMeansByPoses: { repose: acc.means('repose'), original: acc.means('original') } }, transfer: [] };
    }

    function failure(message, error) {
        return {
            reply: { type: 'error', id: message?.id, requestType: message?.type, message: error?.message ?? String(error) },
            transfer: []
        };
    }

    function handle(message) {
        const type = message?.type;
        try {
            if (type === 'load' || type === 'evaluate' || type === 'means') cancelMeans();
            if (type === 'load') return load(message);
            if (columns === null) throw new Error(`'${type}' before 'load'`);
            if (type === 'bin') return bin(message);
            if (type === 'evaluate') return evaluate(message);
            if (type === 'means') return means(message).catch(error => failure(message, error));
            throw new Error(`unknown request type ${JSON.stringify(type)}`);
        } catch (error) {
            return failure(message, error);
        }
    }

    return {
        handle,
        counters,
        get columns() { return columns; },
        get cachedGates() { return hits.size; },
        /** evaluateSelection over the loaded columns (tests). */
        evaluateLoaded(selection, poses = 'repose') {
            return evaluateSelection(selection, columns, { layout: columns.layout, poses });
        }
    };
}

if (typeof WorkerGlobalScope !== 'undefined' && typeof self !== 'undefined' && self instanceof WorkerGlobalScope) {
    const handler = createLatentWorkerHandler();
    const post = ({ reply, transfer }) => self.postMessage(reply, transfer);
    self.onmessage = ({ data }) => {
        const out = handler.handle(data);
        if (out && typeof out.then === 'function') out.then(post);
        else post(out);
    };
}
