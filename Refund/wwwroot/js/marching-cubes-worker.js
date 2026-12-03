/**
 * Marching Cubes Web Worker (classic worker; the algorithm lives in marching-cubes.js)
 *
 * Receives volume data and threshold, generates isosurface mesh
 * with positions and normals in physical Angstrom coordinates.
 *
 * Messages received:
 *   { type: 'setVolume', volume: Float32Array, dims: {x,y,z}, pixelSize: {x,y,z} }
 *   { type: 'generate', threshold: number, lods?: boolean }   // lods: false returns LOD 0 only
 *
 * Messages sent:
 *   { type: 'result', lods: [{ positions: Float32Array, normals: Float32Array }, ...] }
 *   { type: 'progress', percent: number }
 */

// Classic so existing `new Worker(path)` callers keep working; dynamic import() is
// allowed in classic workers and resolves against this script's URL.
const marchingCubesModule = import('./marching-cubes.js');

let volumeData = null;
let dims = null;
let pixelSize = null;
let blocks = null;

// Messages are handled strictly in arrival order once the module has loaded.
let queue = Promise.resolve();

self.onmessage = function (e) {
    const msg = e.data;
    queue = queue
        .then(() => marchingCubesModule)
        .then((mc) => handleMessage(mc, msg))
        // Rethrow outside the promise chain so the worker's error event fires as before.
        .catch((err) => setTimeout(() => { throw err; }));
};

function handleMessage(mc, msg) {
    if (msg.type === 'setVolume') {
        volumeData = msg.volume;
        dims = msg.dims;
        pixelSize = msg.pixelSize;
        blocks = mc.buildBlockMinMax(volumeData, dims);
        return;
    }

    if (msg.type === 'generate') {
        if (!volumeData || !dims) {
            self.postMessage({ type: 'result', lods: [{ positions: new Float32Array(0), normals: new Float32Array(0) }] });
            return;
        }
        const result = mc.marchingCubes(volumeData, dims, pixelSize, msg.threshold, {
            blocks,
            onProgress: (percent) => self.postMessage({ type: 'progress', percent })
        });

        // Generate LOD levels; fall back to LOD 0 only if decimation fails (e.g. OOM)
        let lods;
        if (msg.lods === false) {
            lods = [{ positions: result.positions, normals: result.normals }];
        } else {
            try {
                lods = mc.generateLODs(result.positions, result.normals, pixelSize);
            } catch (e) {
                console.warn('LOD generation failed, using full-res only:', e.message);
                lods = [{ positions: result.positions, normals: result.normals }];
            }
        }

        // Transfer all LOD buffers
        const transferList = [];
        for (const lod of lods) {
            transferList.push(lod.positions.buffer, lod.normals.buffer);
        }
        self.postMessage({ type: 'result', lods }, transferList);
    }
}
