// Browser-side explorer of a finished pca3d run. BeamPca3DExpandedView calls show(host, data, dotnet) once per set of
// results, with data as Pca3DExplorerData (camelCase) and dotnet as the view's DotNetObjectReference (ExportSelection),
// then setExports(host, exports) whenever the run's export jobs change. Everything the explorer needs is fetched from
// the data's file-API URLs; nothing goes back to the server while exploring, only an export does.
// show(host, null) clears the host; dispose(host) tears the explorer down.

import { createExplorer } from '../../../../js/pca3d-explorer.js';

// host → { explorer, exports, job }: exports pushed before or after show are kept and forwarded.
const shown = new WeakMap();

function jobOf(data) {
    return data ? `P${data.projectId}:S${data.spaceId}:J${data.jobId}` : null;
}

export function show(host, data, dotnet) {
    if (!host) return;
    const entry = shown.get(host);
    entry?.explorer?.dispose();
    if (!data) {
        shown.delete(host);
        host.replaceChildren();
        return;
    }
    const explorer = createExplorer(host, data, dotnet ?? null);
    // The view pushes exports only when they change, so a new explorer of the same job starts from the last list.
    // Another job's list is dropped: the view sends this job's own right after show.
    const job = jobOf(data);
    const exports = entry && (entry.job == null || entry.job === job) ? entry.exports ?? null : null;
    if (exports) explorer.setExports(exports);
    shown.set(host, { explorer, exports, job });
}

export function setExports(host, exports) {
    if (!host) return;
    const entry = shown.get(host);
    if (!entry) {
        shown.set(host, { explorer: null, exports, job: null });
        return;
    }
    entry.exports = exports;
    entry.explorer?.setExports(exports);
}

export function dispose(host) {
    if (!host) return;
    const entry = shown.get(host);
    shown.delete(host);
    entry?.explorer?.dispose();
    host.replaceChildren();
}
