/**
 * Main-thread client of pca3d-latent-worker.js.
 *
 *   const engine = createLatentEngine();
 *   const loaded = await engine.load(columns);       // transfers the columns' buffers to the worker
 *   const binned = await engine.bin({ axisX, axisY, extent, binsX, binsY, filters, pointBudget });
 *   const { countsByPoses, invariantGates, gateMeansByPoses } = await engine.evaluate(selection, { withMeans });
 *   const { gateMeansByPoses } = await engine.means(selection);
 *   engine.dispose();
 *
 * bin and evaluate are latest-wins per type: one request in flight and at most one queued.
 * A queued request replaced by a newer one rejects with an AbortError; the one in flight
 * always resolves. means is posted at once: the worker stops the one it is computing when a
 * newer means or evaluate arrives, and a replaced means rejects with an AbortError (also when
 * its reply was already on the way). dispose() terminates the worker and rejects everything
 * pending with an AbortError. Error replies reject with an Error carrying the worker's message.
 */

function abortError(message) {
    try { return new DOMException(message, 'AbortError'); }
    catch {
        const error = new Error(message);
        error.name = 'AbortError';
        return error;
    }
}

function defaultCreateWorker() {
    return new Worker(new URL('./pca3d-latent-worker.js', import.meta.url), { type: 'module' });
}

function transferList(arrays) {
    const buffers = new Set();
    for (const a of arrays) {
        if (!a || !ArrayBuffer.isView(a)) continue;
        const buffer = a.buffer;
        if (typeof SharedArrayBuffer !== 'undefined' && buffer instanceof SharedArrayBuffer) continue;
        buffers.add(buffer);
    }
    return [...buffers];
}

// A compiled selection (pca3d-gates compileSelection) holds compiled gates; the worker needs
// the plain selection it was compiled from.
function plainSelection(selection) {
    if (selection && typeof selection === 'object' && 'componentsUsed' in selection && selection.source) return selection.source;
    return selection;
}

/**
 * How a layout crosses to the worker (contract §4.1): {format, sites, generators, operators,
 * closure: [{rank, gram}] | null}, rebuilt there with makeLayout. layout is a pca3d-layout.js
 * layout or already this shape; closure ({rank, gram} per generator, as given to makeLayout)
 * defaults to one rebuilt from the layout's characters: rank 1 and the character as gram for a
 * trivial or signed generator, nothing otherwise (the same arithmetic; an 'invalid' status reads
 * 'none' in the worker, which shows no status).
 */
export function layoutMessage(layout, closure = null) {
    if (layout == null) return null;
    if (!(layout.table instanceof Int32Array)) return layout;
    const G = layout.sites, K = layout.generators;
    const derived = Array.from({ length: K }, (_, k) => {
        const status = layout.characterStatus?.[k];
        if (status !== 'trivial' && status !== 'signed') return null;
        return { rank: 1, gram: Array.from(layout.characters.subarray(k * G, (k + 1) * G)) };
    });
    const given = closure?.map(c => (c == null ? null : { rank: c.rank, gram: c.gram == null ? null : Array.from(c.gram) }));
    return {
        format: layout.format, symmetry: layout.symmetry ?? null, sites: G, generators: K,
        operators: layout.operators.map(h => h.map(r => [...r])),
        closure: G > 1 ? given ?? derived : null
    };
}

/**
 * @param {{createWorker?: () => {postMessage, onmessage, terminate}}} [options]
 */
export function createLatentEngine({ createWorker } = {}) {
    const worker = (createWorker ?? defaultCreateWorker)();
    const pending = new Map();
    const lanes = { bin: { inFlight: null, queued: null }, evaluate: { inFlight: null, queued: null } };
    let latestMeans = null;
    let nextId = 1;
    let disposed = false;

    function send(request) {
        pending.set(request.message.id, request);
        try {
            worker.postMessage(request.message, request.transfer);
        } catch (error) {
            pending.delete(request.message.id);
            settleLane(request);
            request.reject(error);
        }
    }

    function settleLane(request) {
        const lane = lanes[request.message.type];
        if (!lane || lane.inFlight !== request) return;
        lane.inFlight = null;
        const next = lane.queued;
        lane.queued = null;
        if (next && !disposed) {
            lane.inFlight = next;
            send(next);
        }
    }

    function request(message, transfer = []) {
        if (disposed) return Promise.reject(abortError('the latent engine was disposed'));
        return new Promise((resolve, reject) => {
            const entry = { message: { ...message, id: nextId++ }, transfer, resolve, reject, superseded: false };
            if (message.type === 'means') {
                if (latestMeans) latestMeans.superseded = true;
                latestMeans = entry;
                return send(entry);
            }
            const lane = lanes[message.type];
            if (!lane) return send(entry);
            if (lane.inFlight === null) {
                lane.inFlight = entry;
                send(entry);
                return;
            }
            if (lane.queued) lane.queued.reject(abortError(`a newer '${message.type}' request replaced this one`));
            lane.queued = entry;
        });
    }

    worker.onmessage = event => {
        const reply = event?.data;
        const entry = reply ? pending.get(reply.id) : undefined;
        if (!entry) return;
        pending.delete(reply.id);
        if (entry === latestMeans) latestMeans = null;
        if (reply.type === 'error' && reply.aborted) {
            entry.reject(abortError(reply.message ?? 'a newer request replaced this one'));
        } else if (entry.superseded) {
            entry.reject(abortError(`a newer '${entry.message.type}' request replaced this one`));
        } else if (reply.type === 'error') {
            const error = new Error(reply.message ?? 'pca3d latent worker error');
            error.requestType = reply.requestType;
            entry.reject(error);
        } else {
            entry.resolve(reply);
        }
        settleLane(entry);
    };

    worker.onerror = event => {
        const error = new Error(`pca3d latent worker failed: ${event?.message ?? 'unknown error'}`);
        event?.preventDefault?.();
        rejectAll(error);
    };

    function rejectAll(error) {
        const entries = [...pending.values()];
        pending.clear();
        latestMeans = null;
        for (const lane of Object.values(lanes)) {
            if (lane.queued) entries.push(lane.queued);
            lane.inFlight = lane.queued = null;
        }
        for (const entry of entries) entry.reject(error);
    }

    return {
        /**
         * columns: { particles, layout (pca3d-layout.js) | componentCount (one site), latents:
         * Float32Array[D], valid, half, amplitude } (detached afterwards). options.closure: the
         * generators' {rank, gram} the layout was made from (see layoutMessage).
         */
        load(columns, { closure = columns.closure ?? null } = {}) {
            const latents = columns.latents;
            const layout = layoutMessage(columns.layout ?? null, closure);
            const message = {
                type: 'load',
                particles: columns.particles ?? columns.valid?.length,
                layout,
                componentCount: layout ? layout.generators * layout.sites : columns.componentCount ?? latents?.length,
                latents, valid: columns.valid, half: columns.half ?? null, amplitude: columns.amplitude ?? null
            };
            return request(message, transferList([...(latents ?? []), columns.valid, columns.half, columns.amplitude]));
        },
        /** { axisX, axisY (null in 1D), extent: {x0, x1, y0, y1}, binsX, binsY, filters, pointBudget } */
        bin({ axisX, axisY = null, extent, binsX, binsY, filters = {}, pointBudget }) {
            const message = { type: 'bin', axisX, axisY, extent, binsX, binsY, filters };
            if (pointBudget != null) message.pointBudget = pointBudget;
            return request(message);
        },
        /**
         * A selection (raw or compiled): the counts of both pose modes, the invariant gates and,
         * with withMeans, the gate means of both modes.
         */
        evaluate(selection, { withMeans = false } = {}) {
            return request({ type: 'evaluate', selection: plainSelection(selection), withMeans: withMeans === true });
        },
        /** The gate means of both pose modes of a selection (for selections too big for withMeans). */
        means(selection) {
            return request({ type: 'means', selection: plainSelection(selection) });
        },
        dispose() {
            if (disposed) return;
            disposed = true;
            try { worker.terminate(); } catch { /* already gone */ }
            rejectAll(abortError('the latent engine was disposed'));
        },
        get disposed() { return disposed; }
    };
}
