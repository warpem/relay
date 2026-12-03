// The razor module that hosts the pca3d explorer (BeamPca3DExpandedView.razor.js) and the URLs it and the explorer
// load from. No browser: the explorer is replaced by a recording stub. node --test pca3d-explorer-host.test.mjs
import assert from 'node:assert/strict';
import { access, readFile } from 'node:fs/promises';
import test from 'node:test';

const root = new URL('../../', import.meta.url);
const razorPath = 'Refund/Jobs/Refinement/Heterogeneity/BeamPca3D/BeamPca3DExpandedView.razor.js';
const source = await readFile(new URL(razorPath, root), 'utf8');

// Blazor serves Refund's collocated and wwwroot files under _content/Refund.
const RUNTIME = 'https://relay.test/_content/Refund/';
const runtimeUrl = path => new URL(path.replace(/^Refund\/(wwwroot\/)?/, ''), RUNTIME);
function diskPath(url) {
    const path = new URL(url).pathname;
    assert.ok(path.startsWith('/_content/Refund/'), `${path} is not served from _content/Refund`);
    const rest = path.slice('/_content/Refund/'.length);
    return /^(js|css)\//.test(rest) ? `Refund/wwwroot/${rest}` : `Refund/${rest}`;
}
const exists = path => access(new URL(path, root)).then(() => true, () => false);
const staticImports = text => [...text.matchAll(/^\s*import\s[^'"]*['"]([^'"]+)['"]/gm)].map(m => m[1]);

test('the razor module imports only the explorer, which is served from _content/Refund/js', async () => {
    assert.deepEqual(staticImports(source), ['../../../../js/pca3d-explorer.js']);
    assert.doesNotMatch(source, /import\(/, 'no dynamic imports');
    const resolved = new URL('../../../../js/pca3d-explorer.js', runtimeUrl(razorPath));
    assert.equal(resolved.pathname, '/_content/Refund/js/pca3d-explorer.js');
    assert.equal(diskPath(resolved), 'Refund/wwwroot/js/pca3d-explorer.js');
    assert.ok(await exists('Refund/wwwroot/js/pca3d-explorer.js'));
});

test('every module and the stylesheet the explorer loads exist where the browser will ask for them', async () => {
    const explorerPath = 'Refund/wwwroot/js/pca3d-explorer.js';
    const explorer = await readFile(new URL(explorerPath, root), 'utf8');
    const base = runtimeUrl(explorerPath);
    const specifiers = staticImports(explorer);
    assert.ok(specifiers.includes('../Components/IsosurfaceViewer/IsosurfaceViewer.razor.js'));
    for (const spec of specifiers) {
        assert.match(spec, /^\.\.?\//, `${spec} is relative`);
        const path = diskPath(new URL(spec, base));
        assert.ok(await exists(path), `${spec} → ${path} exists`);
    }
    // The stylesheet is injected as new URL('../css/pca3d-explorer.css', import.meta.url).
    assert.match(explorer, /new URL\('\.\.\/css\/pca3d-explorer\.css', import\.meta\.url\)/);
    assert.equal(diskPath(new URL('../css/pca3d-explorer.css', base)), 'Refund/wwwroot/css/pca3d-explorer.css');
    assert.ok(await exists('Refund/wwwroot/css/pca3d-explorer.css'));
    // Workers the explorer's modules start, resolved against their own module.
    const latent = await readFile(new URL('Refund/wwwroot/js/pca3d-latent.js', root), 'utf8');
    for (const [, worker] of latent.matchAll(/new URL\('(\.\/[^']+)', import\.meta\.url\)/g))
        assert.ok(await exists(diskPath(new URL(worker, runtimeUrl('Refund/wwwroot/js/pca3d-latent.js')))), worker);
});

// The razor module with its explorer replaced by a stub that records what it is asked.
const calls = [];
const stub = `
export function createExplorer(host, data, dotnet) {
    const id = globalThis.__explorers.length + 1;
    const explorer = {
        id, host, data, dotnet, exports: [], disposed: false,
        setExports(exports) { this.exports.push(exports); globalThis.__calls.push(['setExports', id, exports]); },
        dispose() { this.disposed = true; globalThis.__calls.push(['dispose', id]); }
    };
    globalThis.__explorers.push(explorer);
    globalThis.__calls.push(['create', id, data, dotnet]);
    host.children = ['explorer ' + id];
    return explorer;
}`;
globalThis.__calls = calls;
globalThis.__explorers = [];
const stubbed = source.replace("'../../../../js/pca3d-explorer.js'", JSON.stringify(`data:text/javascript;base64,${Buffer.from(stub).toString('base64')}`));
const razor = await import(`data:text/javascript;base64,${Buffer.from(stubbed).toString('base64')}`);

class FakeHost {
    constructor() { this.children = []; }
    replaceChildren(...nodes) { this.children = [...nodes]; }
}

const data = { jobId: 7, projectId: 1, spaceId: 2, resultStamp: '5', componentCount: 2 };

test('the module exports show, setExports and dispose', () => {
    assert.deepEqual(Object.keys(razor).sort(), ['dispose', 'setExports', 'show']);
});

test('show replaces the explorer of a host, and show(null) clears it', () => {
    calls.length = 0;
    const host = new FakeHost();
    const dotnet = { invokeMethodAsync: async () => ({ ok: true }) };
    razor.show(host, data, dotnet);
    razor.show(host, { ...data, resultStamp: '6' }, dotnet);
    assert.deepEqual(calls.map(c => c.slice(0, 2)), [['create', 1], ['dispose', 1], ['create', 2]]);
    assert.equal(calls[0][3], dotnet);
    assert.equal(calls[2][2].resultStamp, '6');
    razor.show(host, null);
    assert.deepEqual(calls.at(-1), ['dispose', 2]);
    assert.deepEqual(host.children, []);
    // Without a dotnet reference the explorer gets null (it then offers no export).
    razor.show(host, data);
    assert.equal(calls.at(-1)[3], null);
    razor.dispose(host);
});

test('exports reach the explorer whether they come before or after show, and survive a new show', () => {
    globalThis.__explorers.length = 0;
    calls.length = 0;
    const host = new FakeHost();
    const early = [{ jobId: 9 }];
    razor.setExports(host, early);
    assert.deepEqual(calls, []);
    razor.show(host, data, null);
    assert.deepEqual(calls.map(c => c.slice(0, 2)), [['create', 1], ['setExports', 1]]);
    assert.equal(calls[1][2], early);
    const later = [{ jobId: 9 }, { jobId: 10 }];
    razor.setExports(host, later);
    assert.equal(calls.at(-1)[2], later);
    // A new show (new results) starts from the last list: the view pushes only changes.
    razor.show(host, { ...data, resultStamp: '7' }, null);
    assert.deepEqual(calls.slice(-3).map(c => c.slice(0, 2)), [['dispose', 1], ['create', 2], ['setExports', 2]]);
    assert.equal(calls.at(-1)[2], later);
    razor.dispose(host);
});

test('dispose tears the explorer down, empties the host and tolerates a missing host', () => {
    calls.length = 0;
    const host = new FakeHost();
    razor.show(host, data, null);
    razor.dispose(host);
    assert.deepEqual(calls.at(-1).slice(0, 1), ['dispose']);
    assert.deepEqual(host.children, []);
    razor.dispose(host);
    razor.dispose(null);
    razor.show(null, data);
    razor.setExports(null, []);
    const bare = new FakeHost();
    bare.children = ['stale'];
    razor.dispose(bare);
    assert.deepEqual(bare.children, []);
});
