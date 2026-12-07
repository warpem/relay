/**
 * What the pca3d explorer reads of a Beam pca3d run, and the only module that knows how Beam lays its outputs out.
 *
 * Formats (pca3d_embedding.npz):
 *   closure  Beam's generator closure: one row per particle, D = G·K latent columns, site-major (column g·K + k is
 *            generator k at site g), the G symmetry operators in `operators` (identity first). The structure at z is
 *            S(z) = m + Σ_g h_g·(Σ_k z[g·K + k] V_k) over the K published component (generator) maps.
 *   copies   an older Beam: one row per symmetry copy (the `copy` array tells them apart); a particle is its copy-0 row
 *            and the explorer sees G = 1 with D = K latents, as in round 2.
 *   plain    neither (synthetic files): one row per particle, G = 1.
 * Mismatches between the embedding, the summary-derived data and the maps are errors, never silent fallbacks: a wrong
 * layout would show wrong structures.
 *
 * The latents are read in row blocks into one Float32Array per column, so the peak memory is the columns plus a block.
 * Files come from Relay's file API (`/api/file/<hash>`), which serves byte ranges; nothing here writes anything.
 */

import { openNpz } from './npz-reader.js';
import { firstCopyRows } from './pca3d-gates.js';
import {
    makeLayout, singleSiteLayout, axisKind, axisLabel, axisTooltip, symmetricShare,
    informativeAxis
} from './pca3d-layout.js';

/** Above this many bytes to download, the explorer asks before loading the embedding. */
export const CONFIRM_DOWNLOAD_BYTES = 512 * 1024 * 1024;

/** Above this many bytes of float32 latents (4·D·R), the explorer refuses to load them. */
export const MAX_LATENT_BYTES = 1.5 * 1024 * 1024 * 1024;

/** Rows of the embedding read per request block, at most (see latentBlockRows). */
export const LATENT_BLOCK_ROWS = 65536;

/**
 * Bytes of float32 latents one block holds at most: a block is de-interleaved while the next one is read, so the load
 * holds two of them beside the columns (contract §6: peak ≤ latents + 1 block + 64 MiB, the reader's chunks included).
 */
export const LATENT_BLOCK_BYTES = 16 * 1024 * 1024;

/** Rows per embedding block for D latent columns: LATENT_BLOCK_ROWS, fewer when they would exceed LATENT_BLOCK_BYTES. */
export function latentBlockRows(D) {
    return Math.max(1, Math.min(LATENT_BLOCK_ROWS, Math.floor(LATENT_BLOCK_BYTES / (4 * Math.max(1, D)))));
}

/** Request size for valid, half and amplitude (they stream next to the embedding blocks). */
const ROW_ARRAY_CHUNK_BYTES = 4 << 20;

/** Operators of the data object and of the npz must agree to this (both are Beam's float32 values as f8). */
const OPERATOR_AGREEMENT = 1e-6;

const DEFAULT_NULL_ARTEFACT_SHELL = 6;

function nullArtefactShell(data) {
    const shell = data?.nullArtefactShell;
    return Number.isInteger(shell) ? shell : DEFAULT_NULL_ARTEFACT_SHELL;
}

function rowsOf(header) {
    return header.shape.length ? header.shape[0] : 0;
}

function positiveInteger(value) {
    return Number.isInteger(value) && value > 0 ? value : null;
}

function plural(n, one, many = `${one}s`) {
    return `${n} ${n === 1 ? one : many}`;
}

/** "1.8 GiB" / "740 MiB": sizes in messages. */
export function formatBytes(bytes) {
    const gib = bytes / 1024 ** 3;
    if (gib >= 1) return `${gib.toFixed(1)} GiB`;
    return `${Math.round(bytes / 1024 ** 2)} MiB`;
}

/** The error bar text for latents above MAX_LATENT_BYTES. */
export function latentLimitText(latentBytes) {
    return `These latents need ${formatBytes(latentBytes)}, more than a browser tab can hold. Run the job with fewer ` +
        'particles (Maximum particles) to explore it.';
}

/**
 * The closure statistics the layout derives sign characters from: K entries {rank, gram} (null entries allowed), or
 * null when the data carries none (copies, results collected before round 3, or a malformed list).
 */
function closureStatistics(data, generators) {
    const closure = data?.closure;
    if (!Array.isArray(closure) || closure.length !== generators) return null;
    return closure.map(c => (c && typeof c === 'object' ? { rank: c.rank, gram: c.gram } : null));
}

/** G×3×3 operators from nested arrays or a flat G·9 list, or null. */
function nestedOperators(operators) {
    if (operators == null) return null;
    if (typeof operators.length !== 'number' || operators.length === 0) return null;
    if (typeof operators[0] === 'number') {
        if (operators.length % 9 !== 0) return null;
        return Array.from({ length: operators.length / 9 }, (_, g) =>
            [0, 1, 2].map(i => [0, 1, 2].map(j => Number(operators[g * 9 + i * 3 + j]))));
    }
    return Array.from(operators, h => [0, 1, 2].map(i => [0, 1, 2].map(j => Number(h?.[i]?.[j]))));
}

/**
 * The layout the explorer data (summary-derived, Pca3DExplorerData) describes, without reading the embedding: for
 * previews and tests. A closure layout needs `operators`; otherwise a one-site layout of `componentCount` columns.
 * Returns null when the data has no components.
 */
export function layoutFromData(data) {
    const K = positiveInteger(data?.componentCount);
    if (!K) return null;
    const operators = nestedOperators(data.operators);
    if (data.format === 'closure' && operators) {
        return makeLayout({
            format: 'closure', symmetry: data.symmetry ?? null, operators, generators: K,
            closure: closureStatistics(data, K)
        });
    }
    if (data.format === 'closure' && positiveInteger(data.sites) > 1)
        throw new Error(`The run has ${data.sites} symmetry sites but no symmetry operators.`);
    return singleSiteLayout(K, data.format === 'copies' ? 'copies' : data.format === 'closure' ? 'closure' : 'plain');
}

const FORMAT_TEXT = {
    closure: 'one row per particle with site-major latents (the generator closure)',
    copies: 'one row per symmetry copy (an older Beam)',
    plain: 'one row per particle without symmetry information'
};

/**
 * Reads the archive directory, the headers of the arrays the explorer needs and the small layout arrays (`operators`,
 * `latent_site`, `latent_generator`); nothing large is downloaded yet. Checks the layout (format, G·K = D, site-major
 * columns, a group with the identity first, the data's sites and operators) and resolves with
 *   { format, layout, latentCount: D, componentCount: D (round 2's name), rowsInFile: R, downloadBytes, latentBytes,
 *     hasCopy, hasHalf, hasAmplitude, load({ signal, onProgress }) → Promise<Pca3DColumns> }.
 * downloadBytes covers embedding, valid, copy, half and amplitude (R·(4D + 17) bytes for Beam's closure files);
 * latentBytes = 4·D·R is what the float32 columns take (at most that for copy rows).
 *
 * Pca3DColumns = { particles: P, layout, latentCount: D, componentCount: D, rowsRead: R, copiesDropped: R − P,
 *   latents: Float32Array[D] (P each), valid: Uint8Array(P), half: Int8Array(P) | null,
 *   amplitude: Float32Array(P) | null, bytes }.
 * load reads `copy` first (copies only) for the copy-0 keep mask, then the embedding in row blocks of `blockRows`
 * (default latentBlockRows(D): 65,536 rows, fewer above 16 MiB) de-interleaved into the columns, while valid, half
 * and amplitude stream in parallel.
 * onProgress(loadedBytes, totalBytes) covers every array read. load refuses latents above MAX_LATENT_BYTES.
 */
export async function openPca3DEmbedding(data, { signal, fetchImpl, blockRows = null } = {}) {
    if (!data?.embeddingUrl) throw new Error('The run has no embedding to explore.');
    if (blockRows != null && !positiveInteger(blockRows)) throw new RangeError('blockRows must be a positive integer');
    const archive = await openNpz(data.embeddingUrl, { fetchImpl, signal });
    if (!archive.has('embedding')) throw new Error('pca3d_embedding.npz has no embedding array.');
    if (!archive.has('valid')) throw new Error('pca3d_embedding.npz has no valid array.');
    const names = ['embedding', 'valid', 'copy', 'half', 'amplitude'].filter(name => archive.has(name));
    const layoutNames = ['operators', 'latent_site', 'latent_generator'].filter(name => archive.has(name));
    const headers = new Map();
    await Promise.all([...names, ...layoutNames].map(async name =>
        headers.set(name, await archive.header(name, { signal }))));

    const embedding = headers.get('embedding');
    if (embedding.shape.length < 1 || embedding.shape.length > 2)
        throw new Error(`pca3d_embedding.npz embedding has shape [${embedding.shape}], not [rows, latents].`);
    const rowsInFile = rowsOf(embedding);
    const latentCount = embedding.shape.length === 2 ? embedding.shape[1] : 1;
    if (!(latentCount >= 1)) throw new Error('pca3d_embedding.npz embedding has no latent columns.');
    for (const [name, header] of headers) {
        if (header.unsupported) throw new Error(`pca3d_embedding.npz ${name}: ${header.unsupported}`);
        if (names.includes(name) && name !== 'embedding' && (header.shape.length !== 1 || header.shape[0] !== rowsInFile))
            throw new Error(`pca3d_embedding.npz ${name} has shape [${header.shape}], not [${rowsInFile}].`);
    }
    const downloadBytes = names.reduce((sum, name) => sum + headers.get(name).dataBytes, 0);

    const hasCopy = headers.has('copy');
    const npzFormat = hasCopy ? 'copies' : (headers.has('operators') || headers.has('latent_site')) ? 'closure' : 'plain';
    const layout = await readLayout(archive, headers, npzFormat, latentCount, data, signal);
    const format = layout.format;
    const latentBytes = 4 * latentCount * rowsInFile;

    async function load({ signal: loadSignal = signal, onProgress } = {}) {
        if (latentBytes > MAX_LATENT_BYTES) throw new Error(latentLimitText(latentBytes));
        const loaded = new Map(names.map(name => [name, 0]));
        const report = () => onProgress?.([...loaded.values()].reduce((a, b) => a + b, 0), downloadBytes);
        const read = (name, options) => archive.readArray(name, {
            ...options,
            signal: loadSignal,
            onProgress: bytes => { loaded.set(name, bytes); report(); }
        }).then(result => { loaded.set(name, headers.get(name).dataBytes); report(); return result; });

        report();
        let keep = null;
        if (hasCopy) {
            const { data: copy } = await read('copy', { as: 'uint8' });
            keep = firstCopyRows(copy, rowsInFile);
        }
        let particles = rowsInFile;
        if (keep) {
            particles = 0;
            for (let i = 0; i < keep.length; i++) if (keep[i]) particles++;
        }
        // Two streams: the embedding blocks, and next to them the per-row arrays one after another in small chunks
        // (each in flight costs its raw chunks besides its result).
        const perRow = (async () => {
            const options = { keep, chunkBytes: ROW_ARRAY_CHUNK_BYTES };
            const valid = await read('valid', { as: 'uint8', ...options });
            const half = headers.has('half') ? await read('half', { as: 'int8', ...options }) : null;
            const amplitude = headers.has('amplitude') ? await read('amplitude', { as: 'float32', ...options }) : null;
            return [valid, half, amplitude];
        })();
        perRow.catch(() => {}); // awaited below; a block failure must not leave this rejection unhandled
        const [latents, [valid, half, amplitude]] = await Promise.all([readLatentBlocks(), perRow]);
        return {
            particles,
            layout,
            latentCount,
            componentCount: latentCount,
            rowsRead: rowsInFile,
            copiesDropped: rowsInFile - particles,
            latents,
            valid: valid.data,
            half: half?.data ?? null,
            amplitude: amplitude?.data ?? null,
            bytes: downloadBytes
        };

        // The embedding in row blocks, de-interleaved into preallocated columns: never one R·D array. The next block
        // is requested before the current one is de-interleaved (one block ahead). A deflated embedding (an npz
        // re-saved with np.savez_compressed; Beam writes np.savez) cannot be read by row range: it is one block.
        async function readLatentBlocks() {
            const D = latentCount;
            const deflated = archive.entry('embedding').method !== 0;
            const rowsPerBlock = deflated ? Math.max(1, rowsInFile) : blockRows ?? latentBlockRows(D);
            const columns = Array.from({ length: D }, () => new Float32Array(particles));
            const rowBytes = embedding.dataBytes / Math.max(1, rowsInFile);
            const inFlight = new Map(); // block start → bytes read so far
            let done = 0, out = 0;
            const progress = () => {
                let bytes = done;
                for (const b of inFlight.values()) bytes += b;
                loaded.set('embedding', bytes);
                report();
            };
            const startBlock = start => {
                const end = Math.min(rowsInFile, start + rowsPerBlock);
                const blockKeep = keep ? keep.subarray(start, end) : null;
                let kept = end - start;
                if (blockKeep) {
                    kept = 0;
                    for (let i = 0; i < blockKeep.length; i++) if (blockKeep[i]) kept++;
                }
                let read = null;
                if (kept > 0) { // a block of copy rows only is never downloaded
                    inFlight.set(start, 0);
                    read = archive.readArray('embedding', {
                        as: 'float32', rows: [start, end], keep: blockKeep, signal: loadSignal,
                        onProgress: bytes => { inFlight.set(start, bytes); progress(); }
                    });
                    read.catch(() => {}); // awaited in order below
                }
                return { start, end, kept, read };
            };
            let next = rowsInFile > 0 ? startBlock(0) : null;
            while (next) {
                const block = next;
                next = block.end < rowsInFile ? startBlock(block.end) : null;
                if (block.read) {
                    const { data } = await block.read;
                    if (data.length !== block.kept * D)
                        throw new Error(`pca3d_embedding.npz embedding rows ${block.start}–${block.end} read ${data.length} ` +
                            `values, not ${block.kept * D}.`);
                    for (let r = 0, at = 0; r < block.kept; r++, out++)
                        for (let j = 0; j < D; j++, at++) columns[j][out] = data[at];
                }
                inFlight.delete(block.start);
                done += (block.end - block.start) * rowBytes;
                progress();
            }
            loadSignal?.throwIfAborted?.();
            return columns;
        }
    }

    return {
        format,
        layout,
        latentCount,
        componentCount: latentCount,
        rowsInFile,
        downloadBytes,
        latentBytes,
        hasCopy,
        hasHalf: headers.has('half'),
        hasAmplitude: headers.has('amplitude'),
        load
    };
}

/** The layout of an opened embedding, with every check of the contract's §2.1 (hard errors, both numbers named). */
async function readLayout(archive, headers, npzFormat, D, data, signal) {
    const dataFormat = typeof data?.format === 'string' ? data.format : null; // null: results from before round 3
    const dataSites = positiveInteger(data?.sites); // 0 / null: unknown
    const dataK = positiveInteger(data?.componentCount);
    const symmetry = data?.symmetry ?? null;
    if (dataFormat && dataFormat !== npzFormat && !(dataFormat === 'copies' && npzFormat === 'plain')) {
        if (dataFormat === 'closure' && npzFormat === 'plain')
            throw new Error('pca3d_embedding.npz has no operators or latent_site arrays, but the run\'s summary ' +
                `describes ${FORMAT_TEXT.closure}.`);
        throw new Error(`pca3d_embedding.npz has ${FORMAT_TEXT[npzFormat]}, but the run's summary describes ` +
            `${FORMAT_TEXT[dataFormat] ?? JSON.stringify(dataFormat)}.`);
    }

    if (npzFormat !== 'closure') {
        if (dataK && dataK !== D)
            throw new Error(`pca3d_embedding.npz has ${plural(D, 'latent column')}, but the run has ` +
                `${plural(dataK, 'component')}.`);
        if (dataSites > 1 && dataFormat !== 'copies')
            throw new Error(`pca3d_embedding.npz has no operators array, but the run has ${dataSites} symmetry sites.`);
        // An older Beam's copy rows are one site here; a copies summary with a copy-less file keeps every row (R2).
        const format = npzFormat === 'plain' && dataFormat === 'copies' ? 'copies' : npzFormat;
        return makeLayout({ format, symmetry, generators: D, closure: null });
    }

    if (!headers.has('operators'))
        throw new Error('pca3d_embedding.npz has latent_site but no operators array: the symmetry operators are ' +
            'needed to compose structures.');
    const opHeader = headers.get('operators');
    if (opHeader.shape.length !== 3 || opHeader.shape[1] !== 3 || opHeader.shape[2] !== 3 || opHeader.shape[0] < 1)
        throw new Error(`pca3d_embedding.npz operators has shape [${opHeader.shape}], not [sites, 3, 3].`);
    const G = opHeader.shape[0];
    const flat = (await archive.readArray('operators', { as: 'float64', signal })).data;
    const operators = nestedOperators(flat);
    if (operators.some(h => h.some(r => r.some(v => !Number.isFinite(v)))))
        throw new Error('pca3d_embedding.npz operators holds values that are not finite numbers.');
    if (dataSites && dataSites !== G)
        throw new Error(`pca3d_embedding.npz has ${plural(G, 'symmetry operator')}, but the run has ` +
            `${plural(dataSites, 'symmetry site')}.`);
    const dataOperators = nestedOperators(data?.operators);
    if (dataOperators) {
        if (dataOperators.length !== G)
            throw new Error(`pca3d_embedding.npz has ${plural(G, 'symmetry operator')}, but the run's summary lists ` +
                `${dataOperators.length}.`);
        for (let g = 0; g < G; g++)
            for (let i = 0; i < 3; i++) for (let j = 0; j < 3; j++)
                if (!(Math.abs(dataOperators[g][i][j] - operators[g][i][j]) <= OPERATOR_AGREEMENT))
                    throw new Error(`Symmetry operator ${g + 1} of the run's summary differs from pca3d_embedding.npz's.`);
    }

    const sites = headers.has('latent_site') ? await readIndex(archive, headers, 'latent_site', D, signal) : null;
    const generators = headers.has('latent_generator')
        ? await readIndex(archive, headers, 'latent_generator', D, signal) : null;
    let K = dataK;
    if (!K && generators) K = Math.max(...generators) + 1;
    if (!K) K = D % G === 0 ? D / G : null;
    if (!K || G * K !== D)
        throw new Error(`pca3d_embedding.npz has ${plural(D, 'latent column')}, but ${plural(G, 'site')} × ` +
            `${plural(K ?? 0, 'generator')} make ${G * (K ?? 0)}.`);
    for (let j = 0; j < D; j++) {
        const g = Math.floor(j / K), k = j % K;
        if ((sites && sites[j] !== g) || (generators && generators[j] !== k))
            throw new Error(`pca3d_embedding.npz latent column ${j + 1} is site ${(sites?.[j] ?? g) + 1}, generator ` +
                `${(generators?.[j] ?? k) + 1}; site-major columns would make it site ${g + 1}, generator ${k + 1}.`);
    }
    try {
        return makeLayout({ format: 'closure', symmetry, operators, generators: K, closure: closureStatistics(data, K) });
    } catch (error) {
        throw new Error(`pca3d_embedding.npz operators: ${error.message.replace(/^pca3d layout: /, '')}`);
    }
}

async function readIndex(archive, headers, name, D, signal) {
    const header = headers.get(name);
    if (header.shape.length !== 1 || header.shape[0] !== D)
        throw new Error(`pca3d_embedding.npz ${name} has shape [${header.shape}], not [${D}].`);
    return Array.from((await archive.readArray(name, { as: 'float64', signal })).data, Number);
}

function describeChannel(data, channel) {
    const resolutions = data?.halfSetResolutions ?? [];
    const shells = data?.halfSetControlShells ?? [];
    const raw = resolutions[channel];
    const resolution = typeof raw === 'number' && Number.isFinite(raw) ? raw : null;
    const controlShell = Number.isInteger(shells[channel]) ? shells[channel] : -1;
    const flag = data?.halfSetResolved?.[channel];
    // Beam's own flag first; round 2's rule for results without it. Beam calls the mean resolved by definition, even
    // when its FSC has no significant shell (resolution null): the formatters below read that as "no resolution".
    const resolved = typeof flag === 'boolean' ? flag : resolution !== null && controlShell >= nullArtefactShell(data);
    const band = data?.halfSetBandLimited?.[channel];
    const mask = data?.halfSetMasks?.[channel];
    const fraction = data?.halfSetMaskFractions?.[channel];
    return {
        resolution, controlShell, resolved, bandLimited: typeof band === 'boolean' ? band : null,
        fscMask: mask === 'channel' || mask === 'solvent' ? mask : null,
        fscMaskFraction: typeof fraction === 'number' && fraction > 0 && fraction <= 1 ? fraction : null
    };
}

function closureSummary(entry) {
    if (!entry || typeof entry !== 'object') return null;
    const number = v => (typeof v === 'number' && Number.isFinite(v) ? v : null);
    return {
        rank: Number.isInteger(entry.rank) && entry.rank >= 0 ? entry.rank : null,
        gram: Array.isArray(entry.gram) ? entry.gram : null,
        spectrum: Array.isArray(entry.spectrum) ? entry.spectrum : null,
        symmetricShare: symmetricShare(entry),
        crossClosureOverlap: number(entry.crossClosureOverlap),
        crossSiteCorrelation: number(entry.crossSiteCorrelation),
        maskedEnergy: number(entry.maskedEnergy)
    };
}

/**
 * The axes as the explorer shows them, one per axis a < layout.axisCount (site axes a < D, then the K sum axes when
 * G > 1): { index, kind: 'site'|'sum', site: g|null, generator: k, signed, label ('PC1', 's2PC1', 'ΣPC1', 'Σ±PC2'),
 * tooltip (signed sums) | null, channel: k + 1, resolution (Å) | null, controlShell (−1 unknown), resolved,
 * bandLimited: bool | null, characterStatus, closure: { rank, gram, spectrum, symmetricShare, crossClosureOverlap,
 * crossSiteCorrelation, maskedEnergy } | null, informative (index === informativeAxis(layout, k)) }. Every axis of generator k takes FSC channel k + 1 (channel 0
 * is the mean); resolved is Beam's flag when the data has one, else resolution ≠ null and the control shell reaching
 * the null-artefact shell. Without a layout: a one-site layout of data.componentCount axes (round 2).
 */
export function describeAxes(data, layout = null) {
    const L = layout ?? layoutFromData(data);
    if (!L) return [];
    const closure = Array.isArray(data?.closure) && data.closure.length === L.generators ? data.closure : null;
    return Array.from({ length: L.axisCount }, (_, index) => {
        const { kind, site, generator, signed } = axisKind(L, index);
        return {
            index,
            kind,
            site: kind === 'site' ? site : null,
            generator,
            signed,
            label: axisLabel(L, index),
            tooltip: axisTooltip(L, index),
            channel: generator + 1,
            ...describeChannel(data, generator + 1),
            characterStatus: L.characterStatus[generator],
            closure: closureSummary(closure?.[generator]),
            informative: index === informativeAxis(L, generator)
        };
    });
}

/** The mean map's channel: { label: 'Mean', resolution, controlShell, resolved, bandLimited }. */
export function describeMean(data) {
    return { label: 'Mean', ...describeChannel(data, 0) };
}

/**
 * The axis pair shown first: the first two distinct entries of informativeAxis(k) for resolved generators k
 * ascending; then, when G > 1, s2PCk (axis K + k) for resolved generators whose informative axis is a site axis; then
 * informativeAxis(k) for unresolved generators ascending; then every axis in index order. The pair is canonical (its
 * first site axis reads site 1). [0, null] when there is a single axis. Without a layout the axes are one site's
 * (round 2: the first two resolved; one resolved and the lowest other; else (0, 1)).
 */
export function defaultAxes(axes, layout = null) {
    if (!axes?.length || axes.length === 1) return [0, null];
    const G = layout?.sites ?? 1;
    const K = layout?.generators ?? axes.length;
    const D = G * K;
    const A = layout?.axisCount ?? axes.length;
    const informative = k => (layout ? informativeAxis(layout, k) : k);
    const resolved = k => !!(axes.find(a => a.index === k) ?? axes[k])?.resolved; // axis k: site 1 of generator k
    const order = [];
    for (let k = 0; k < K; k++) if (resolved(k)) order.push(informative(k));
    if (G > 1) for (let k = 0; k < K; k++) if (resolved(k) && informative(k) < D) order.push(K + k);
    for (let k = 0; k < K; k++) if (!resolved(k)) order.push(informative(k));
    for (let a = 0; a < A; a++) order.push(a);
    const first = order[0];
    const second = order.find(a => a !== first);
    return [first, second ?? null];
}

/** "12.2 Å", or "≤12.2 Å" for a band-limited channel (its resolution is a bound); "no resolution" without one. */
export function formatResolution(resolution, bandLimited = false) {
    if (!(typeof resolution === 'number' && Number.isFinite(resolution))) return 'no resolution';
    return `${bandLimited ? '≤' : ''}${resolution.toFixed(1)} Å`;
}

/** "PC1 · 12.2 Å", "ΣPC1 · 12.2 Å" or "s2PC3 · unresolved": axis titles and axis menus. */
export function axisTitle(axis) {
    return axis.resolved ? `${axis.label} · ${formatResolution(axis.resolution)}` : `${axis.label} · unresolved`;
}

/**
 * Badge text of a channel: "12.2 Å" ("≤12.2 Å" when band-limited), "unresolved", or "unresolved · 51.2 Å" when it has
 * a resolution but stops short of the null-artefact shell (it is unresolved all the same, as its axis title says).
 */
/**
 * Which mask measured a channel's half-set FSC: "Half-set FSC in its own mask (9 % of the box)", "… in the solvent
 * mask", or null where the data does not say.
 */
export function fscMaskText(channel) {
    if (!channel?.fscMask) return null;
    const share = channel.fscMaskFraction === null ? '' : ` (${Math.max(1, Math.round(100 * channel.fscMaskFraction))} % of the box)`;
    return `Half-set FSC in ${channel.fscMask === 'channel' ? 'its own mask' : 'the solvent mask'}${share}`;
}

export function badgeText(channel) {
    if (channel.resolved) return formatResolution(channel.resolution, channel.bandLimited === true);
    if (channel.resolution !== null) return `unresolved · ${formatResolution(channel.resolution, channel.bandLimited === true)}`;
    return 'unresolved';
}

/**
 * The basis behind the viewer: mean, the K component (generator) maps and the mask, plus the symmetry operators when
 * the layout has G > 1 sites. Resolves with
 *   { info, setLatent(z), setPlane(cx, cy), setCoordinates(x, y), slice(source, axis) }:
 * info as the viewer's loadBasis returns it (sites, latentCount = G·K, componentCount = K, exact per site); setLatent
 * takes up to D = G·K coordinates (missing = 0);
 * setPlane/setCoordinates show the hover plane m + x·P_x + y·P_y (planeCoefficients of the displayed pair);
 * slice('mean' | k, axis) is a central orthoslice of the mean or of generator k (0-based, unrotated). Throws when the
 * maps do not match the layout (K maps, G sites, G·K latents).
 */
export async function openBasis(viewer, data, layout = null) {
    const componentUrls = data.componentUrls ?? [];
    const spec = { meanUrl: data.meanUrl, componentUrls, maskUrl: data.maskUrl ?? null };
    const G = layout?.sites ?? 1;
    if (layout && componentUrls.length !== layout.generators)
        throw new Error(`The run has ${plural(componentUrls.length, 'component map')}, but its latents have ` +
            `${plural(layout.generators, 'generator')}.`);
    if (G > 1) spec.operators = layout.operators.map(h => h.map(row => [...row]));
    const info = await viewer.loadBasis(spec);
    if (layout && G > 1) {
        if (info?.sites !== G)
            throw new Error(`The viewer composed ${info?.sites ?? 1} symmetry sites, but the run has ${G}.`);
        if (info.latentCount !== layout.dimension)
            throw new Error(`The viewer takes ${info.latentCount} latent coordinates, but the run has ${layout.dimension}.`);
    }
    return {
        info,
        setLatent: z => viewer.setLatent(z),
        setPlane: (cx, cy) => viewer.setPlane(cx, cy),
        setCoordinates: (x, y) => viewer.setCoordinates(x, y),
        slice: (source, axis) => viewer.getSlice(source, axis)
    };
}

async function fetchText(url, { signal, fetchImpl } = {}) {
    const fetcher = fetchImpl ?? globalThis.fetch.bind(globalThis);
    const response = await fetcher(url, { signal });
    if (!response.ok) throw new Error(`${url} answered ${response.status}`);
    return response.text();
}

/** summary.json of the run (parsed), or a rejection. */
export async function loadSummary(data, options = {}) {
    return JSON.parse(await fetchText(data.summaryUrl, options));
}

/** How Beam computed the latents it wrote (data.starLatents, else summary.json star_latents), as a phrase, or null. */
export function starLatentsText(summaryOrData) {
    switch (summaryOrData?.starLatents ?? summaryOrData?.star_latents) {
        case 'population': return 'posterior means under the population prior';
        case 'model': return 'model posterior means';
        default: return null;
    }
}
