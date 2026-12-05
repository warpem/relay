// Pure state of the pca3d explorer (pca3d-explorer-state.js): drafts, view preferences, hover latents, the axis
// picker, symmetry texts and the export request with its size budget. node --test pca3d-explorer-state.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile, access } from 'node:fs/promises';

const root = new URL('../../', import.meta.url);
const js = 'Refund/wwwroot/js/';
const toUrl = source => `data:text/javascript;base64,${Buffer.from(source).toString('base64')}`;
const moduleUrls = new Map();
const overrides = new Map();
// Load a wwwroot module with its relative imports inlined (data: modules cannot resolve them); `overrides` replaces
// a sibling by another module URL.
async function moduleUrl(path) {
    if (overrides.has(path)) return overrides.get(path);
    if (moduleUrls.has(path)) return moduleUrls.get(path);
    let source = await readFile(new URL(path, root), 'utf8');
    const dir = path.slice(0, path.lastIndexOf('/') + 1);
    for (const [, spec] of source.matchAll(/from\s+'(\.\/[^']+)'/g))
        source = source.replaceAll(`'${spec}'`, JSON.stringify(await moduleUrl(dir + spec.slice(2))));
    const url = toUrl(source);
    moduleUrls.set(path, url);
    return url;
}

// pca3d-gates.js belongs to another builder. compileSelection(selection, layout) is the contract's (axes < A, gates
// canonical when G > 1); while the module still takes only a component count, a small adapter supplies it.
const realGatesUrl = await moduleUrl(`${js}pca3d-gates.js`);
const layoutUrl = await moduleUrl(`${js}pca3d-layout.js`);
overrides.set(`${js}pca3d-gates.js`, toUrl(`
import * as real from ${JSON.stringify(realGatesUrl)};
import { axisKind, isCanonicalGate } from ${JSON.stringify(layoutUrl)};
export * from ${JSON.stringify(realGatesUrl)};
export function compileSelection(selection, layoutOrCount) {
    if (typeof real.planRows === 'function' || layoutOrCount == null || typeof layoutOrCount !== 'object')
        return real.compileSelection(selection, layoutOrCount);
    const layout = layoutOrCount;
    (selection?.gates ?? []).forEach((gate, n) => {
        if (layout.sites > 1 && gate && !isCanonicalGate(layout, gate)) {
            const first = [gate.axisX, gate.axisY].filter(a => a != null).map(a => axisKind(layout, a)).find(k => k.kind === 'site');
            throw new Error('Selection ' + (n + 1) + ' reads site ' + (first.site + 1) + ' first; a selection must read site 1 first (or only sum axes).');
        }
    });
    return real.compileSelection(selection, layout.axisCount);
}`));
const load = async name => import(await moduleUrl(`${js}${name}`));
const s = await load('pca3d-explorer-state.js');
const gates = await load('pca3d-gates.js');
const L = await load('pca3d-layout.js');
const readJson = async path => JSON.parse(await readFile(new URL(path, root), 'utf8'));
const testData = 'Refund.Tests/TestData/pca3d/';
const golden = await readJson(`${testData}closure-gates-golden.json`);
const vectors = await readJson(`${testData}closure-vectors.json`);

/** A layout as the explorer builds it from a summary (pca3d-data.js: makeLayout with each generator's {rank, gram}). */
function layoutFromSummary(summary) {
    return L.makeLayout({
        format: 'closure',
        symmetry: summary.symmetry.group,
        operators: summary.symmetry.operators,
        generators: summary.components.length,
        closure: summary.components.map(c => ({ rank: c.closure_rank, gram: c.closure_gram }))
    });
}
const d4Summary = await readJson(`${testData}closure/d4/summary.json`);
const c2Summary = await readJson(`${testData}closure/c2/summary.json`);
const d4 = layoutFromSummary(d4Summary);
const c2 = layoutFromSummary(c2Summary);
const fixture = name => golden.fixtures.find(f => f.name === name);
// The golden's export selection with gate ids as an explorer makes them (its ids are names).
const exportSelection = name => {
    const selection = fixture(name).cases.export.selection;
    return { ...selection, gates: selection.gates.map((g, i) => ({ ...g, id: `g${i + 1}` })) };
};

const data = { projectId: 3, spaceId: 5, jobId: 7, resultStamp: '639003456789012345', componentCount: 3 };

// Deterministic "random" bytes: 0x00, 0x01, … continuing across calls.
function counter(start = 0) {
    let next = start;
    return bytes => { for (let i = 0; i < bytes.length; i++) bytes[i] = next++ & 0xff; return bytes; };
}

const rect = (id, name, extra = {}) => ({
    id, name, color: '#eb6834', shape: 'rect', axisX: 0, axisY: 1, rect: { x0: 0.5, x1: 1.8, y0: -0.6, y1: 0.6 }, invert: false, ...extra
});
const polygon = (id, name, n, extra = {}) => ({
    id, name, color: '#1baf7a', shape: 'polygon', axisX: 0, axisY: 1,
    points: Array.from({ length: n }, (_, k) => [Math.cos(2 * Math.PI * k / n), Math.sin(2 * Math.PI * k / n)]), invert: false, ...extra
});
const slab = (id, name, extra = {}) => ({ id, name, color: '#eda100', shape: 'slab', axisX: 2, slab: { lo: -0.5, hi: 0.25 }, invert: true, ...extra });
const draftText = (selection, extra = {}) => JSON.stringify({ version: 2, savedAt: '', nextGateNumber: 2, poses: 'repose', selection, ...extra });
const v1Text = (selection, extra = {}) => JSON.stringify({ version: 1, savedAt: '', nextGateNumber: 2, selection, ...extra });

// ── Keys ────────────────────────────────────────────────────────────────────

test('draft and view keys carry project, space, job and the result stamp (drafts); stale drafts of both versions are swept', () => {
    assert.equal(s.draftKey(data), 'relay:pca3d:draft:v2:P3:S5:J7:639003456789012345');
    assert.equal(s.legacyDraftKey(data), 'relay:pca3d:draft:v1:P3:S5:J7:639003456789012345');
    assert.equal(s.viewKey(data), 'relay:pca3d:view:v2:P3:S5:J7');
    assert.equal(s.viewerKey(data), 'relay:pca3d:viewer:P3:S5:J7');
    const keys = [
        'relay:pca3d:draft:v2:P3:S5:J7:639003456789012345', // current
        'relay:pca3d:draft:v1:P3:S5:J7:639003456789012345', // current, round 2: read for one site, kept
        'relay:pca3d:draft:v2:P3:S5:J7:638000000000000000', // stale
        'relay:pca3d:draft:v1:P3:S5:J7:638000000000000000', // stale, round 2
        'relay:pca3d:draft:v1:P3:S5:J7:1',                  // stale, round 2
        'relay:pca3d:draft:v2:P3:S5:J70:1',                 // another job
        'relay:pca3d:draft:v1:P3:S55:J7:1',                 // another space
        'relay:pca3d:draft:v3:P3:S5:J7:1',                  // an unknown version: not ours to remove
        'relay:pca3d:view:v2:P3:S5:J7',
        'unrelated'
    ];
    assert.deepEqual(s.staleDraftKeys(keys, data), [keys[2], keys[3], keys[4]]);
});

// ── Drafts ──────────────────────────────────────────────────────────────────

test('a draft round-trips through storage text with its pose mode and keeps plain, exportable gates', () => {
    const selection = {
        gates: [rect('g00000001', 'Right lobe'), polygon('g00000002', 'Top', 5), slab('g00000003', 'Band')],
        combine: 'union',
        filters: { validOnly: true, amplitudeMin: 0.8, halves: [1] }
    };
    const text = s.serializeDraft(selection, 4, 'original', new Date('2026-11-30T12:00:00Z'));
    const stored = JSON.parse(text);
    assert.deepEqual(Object.keys(stored), ['version', 'savedAt', 'nextGateNumber', 'poses', 'selection']);
    assert.equal(stored.version, 2);
    assert.equal(stored.savedAt, '2026-11-30T12:00:00.000Z');
    assert.equal(stored.nextGateNumber, 4);
    assert.equal(stored.poses, 'original');
    const restored = s.restoreDraft(text, 3);
    assert.equal(restored.nextGateNumber, 4);
    assert.equal(restored.poses, 'original');
    assert.equal(restored.canonicalized, 0);
    assert.deepEqual(restored.selection, selection);
    assert.ok(!Object.isFrozen(restored.selection.gates[0]));
    gates.compileSelection(restored.selection, 3);
    // A frozen compiled source serializes the same way; an unknown mode is the default.
    const frozen = gates.compileSelection(selection, 3).source;
    assert.deepEqual(JSON.parse(s.serializeDraft(frozen, 4, 'sideways', new Date(0))).selection, selection);
    assert.equal(JSON.parse(s.serializeDraft(frozen, 4, 'sideways', new Date(0))).poses, 'repose');
    // A round-2 call (a date in third place) still writes a valid draft.
    assert.equal(JSON.parse(s.serializeDraft(frozen, 4, new Date(0))).savedAt, '1970-01-01T00:00:00.000Z');
});

test('a draft on the d4 layout round-trips: site, sum and signed sum gates, the layout axes and poses', () => {
    const selection = exportSelection('d4');
    const text = s.serializeDraft(selection, 9, 'original');
    const restored = s.restoreDraft(text, d4);
    assert.deepEqual(restored.selection, s.plainSelection(selection));
    assert.equal(restored.poses, 'original');
    assert.equal(restored.nextGateNumber, 9);
    assert.equal(restored.canonicalized, 0);
    // Axes beyond A = 18 do not fit.
    const beyond = { ...selection, gates: [{ ...selection.gates[1], id: 'g1', axisX: 18 }] };
    assert.equal(s.restoreDraft(draftText(beyond), d4), null);
});

test('round-2 drafts are read for one-site layouts only, as re-posed (the default)', () => {
    const good = { gates: [rect('g1', 'A')], combine: 'union', filters: { validOnly: true } };
    const restored = s.restoreDraft(v1Text(good), 3);
    assert.deepEqual(restored.selection, s.plainSelection(good));
    assert.equal(restored.poses, 'repose');
    assert.notEqual(s.restoreDraft(v1Text(good), L.singleSiteLayout(3, 'copies')), null, 'legacy copy-format results');
    assert.equal(s.restoreDraft(v1Text(good), c2), null, 'never under symmetry');
    assert.equal(s.restoreDraft(v1Text(good), d4), null);
    assert.notEqual(s.restoreDraft(draftText(good), c2), null, 'a version 2 draft is read under symmetry');
});

test('restoring refuses bad JSON, another version, axes beyond the layout and malformed gates', () => {
    const good = { gates: [rect('g1', 'A')], combine: 'union', filters: { validOnly: true } };
    const text = draftText;
    assert.notEqual(s.restoreDraft(text(good), 3), null);
    assert.equal(s.restoreDraft('{', 3), null);
    assert.equal(s.restoreDraft('', 3), null);
    assert.equal(s.restoreDraft(null, 3), null);
    assert.equal(s.restoreDraft(text(good, { version: 3 }), 3), null);
    assert.equal(s.restoreDraft(JSON.stringify({ selection: good }), 3), null);
    assert.equal(s.restoreDraft(text(good), 1), null, 'axisY 1 needs two axes');
    assert.equal(s.restoreDraft(text({ ...good, gates: [rect('g1', 'A', { axisX: 3 })] }), 3), null);
    assert.equal(s.restoreDraft(text({ ...good, gates: [rect('g1', 'A'), rect('g1', 'B')] }), 3), null, 'duplicate ids');
    assert.equal(s.restoreDraft(text({ ...good, gates: [rect('', 'A')] }), 3), null, 'empty id');
    // Ids as Relay accepts them in an export: 1 to 32 letters, digits, - or _.
    assert.equal(s.restoreDraft(text({ ...good, gates: [rect('g'.repeat(33), 'A')] }), 3), null, 'long id');
    assert.equal(s.restoreDraft(text({ ...good, gates: [rect('g 1', 'A')] }), 3), null, 'id with a space');
    assert.notEqual(s.restoreDraft(text({ ...good, gates: [rect('g'.repeat(32), 'A')] }), 3), null);
    assert.equal(s.restoreDraft(text({ ...good, gates: [rect('g1', 'A', { color: 'red' })] }), 3), null);
    assert.equal(s.restoreDraft(text({ ...good, gates: [rect('g1', 'x'.repeat(65))] }), 3), null);
    assert.equal(s.restoreDraft(text({ ...good, gates: [rect('g1', 'A', { shape: 'circle' })] }), 3), null);
    assert.equal(s.restoreDraft(text({ ...good, combine: 'intersection' }), 3), null);
    assert.equal(s.restoreDraft(text({ ...good, filters: { validOnly: false } }), 3), null);
    assert.equal(s.restoreDraft(text({ ...good, gates: Array.from({ length: 33 }, (_, i) => rect(`g${i}`, `G${i}`)) }), 3), null);
    assert.equal(s.restoreDraft(text({ ...good, gates: [null] }), d4), null);
    assert.equal(s.restoreDraft(text({ ...good, gates: [rect('g1', 'A', { axisX: 'x' })] }), d4), null);
    // A missing or invalid nextGateNumber continues after the gates; an unknown pose mode is the default.
    assert.equal(s.restoreDraft(text(good, { nextGateNumber: 'x' }), 3).nextGateNumber, 2);
    assert.equal(s.restoreDraft(text(good, { nextGateNumber: 0 }), 3).nextGateNumber, 2);
    assert.equal(s.restoreDraft(text(good, { poses: 'both' }), 3).poses, 'repose');
    assert.equal(s.restoreDraft(text(good, { poses: undefined }), 3).poses, 'repose');
    // An empty draft is a draft.
    assert.deepEqual(s.restoreDraft(text({ gates: [] }), 3).selection, { gates: [], combine: 'union', filters: { validOnly: true } });
});

test('non-canonical restored gates come back canonical, signed axes negated where the golden says so', () => {
    for (const name of ['d4', 'c2']) {
        const layout = name === 'd4' ? d4 : c2;
        const entries = fixture(name).canonicalization;
        assert.ok(entries.length >= 3);
        for (const entry of entries) {
            const selection = { gates: [entry.gate], combine: 'union', filters: { validOnly: true } };
            const restored = s.restoreDraft(draftText(selection), layout);
            assert.ok(restored, `${name} ${entry.gate.id} restores`);
            assert.equal(restored.canonicalized, 1);
            assert.deepEqual(restored.selection.gates[0], s.plainGate(entry.canonical), `${name} ${entry.gate.id}`);
            assert.ok(L.isCanonicalGate(layout, restored.selection.gates[0]));
            // The same gate, compiled as it is, is refused: gates must read site 1 first.
            assert.throws(() => gates.compileSelection(selection, layout), /reads site \d+ first/);
        }
    }
    // The two d4 entries with negated geometry.
    const mirrored = fixture('d4').canonicalization.filter(e => e.mirrored.length);
    assert.deepEqual(mirrored.map(e => e.mirrored), [['axisY'], ['axisX']]);
    const restored = s.restoreDraft(draftText({ gates: mirrored.map(e => e.gate) }), d4);
    assert.equal(restored.canonicalized, 2);
    assert.deepEqual(restored.selection.gates[0].rect, { x0: 0.4137, x1: 2.6011, y0: -2.9013, y1: -0.3171 });
    assert.deepEqual(restored.selection.gates[1].points[0], [-0.3127, -0.6119]);
    // A canonical gate is untouched.
    assert.equal(s.restoreDraft(draftText(exportSelection('d4')), d4).canonicalized, 0);
});

// ── View preferences ────────────────────────────────────────────────────────

test('view preferences keep the axes of the same results only, as canonical axes of the layout', () => {
    const defaults = { axes: [0, 1], scale: 'log', contours: true, exports: true };
    const stamp = data.resultStamp;
    const text = s.serializeView({ axes: [2, 0], scale: 'sqrt', contours: false, exports: false }, stamp);
    assert.deepEqual(JSON.parse(text), { version: 2, resultStamp: stamp, axisX: 2, axisY: 0, scale: 'sqrt', contours: false, exports: false });
    assert.deepEqual(s.restoreView(text, 3, stamp, defaults), { axes: [2, 0], scale: 'sqrt', contours: false, exports: false });
    // Another run: the axes are dropped (another gauge), the other preferences stay.
    assert.deepEqual(s.restoreView(text, 3, '1', defaults), { axes: [0, 1], scale: 'sqrt', contours: false, exports: false });
    assert.deepEqual(s.restoreView(text, 2, stamp, defaults).axes, [0, 1], 'axis 2 does not exist with K = 2');
    assert.equal(s.restoreView(text, 2, stamp, defaults).scale, 'sqrt');
    const same = JSON.stringify({ version: 2, resultStamp: stamp, axisX: 1, axisY: 1, scale: 'cubic', contours: 1 });
    assert.deepEqual(s.restoreView(same, 3, stamp, defaults), defaults);
    assert.deepEqual(s.restoreView('{', 3, stamp, defaults), defaults);
    assert.deepEqual(s.restoreView(JSON.stringify({ version: 1, axes: [2, 0], scale: 'sqrt' }), 3, stamp, defaults), defaults, 'round-2 views');
    const one = JSON.stringify({ version: 2, resultStamp: stamp, axisX: 0, axisY: 1 });
    assert.deepEqual(s.restoreView(one, 1, stamp, { ...defaults, axes: [0, null] }).axes, [0, null]);
    // Under symmetry: axes up to A, put in canonical form.
    const d4View = s.serializeView({ axes: [17, 4], scale: 'log', contours: true, exports: true }, stamp);
    assert.deepEqual(s.restoreView(d4View, d4, stamp, defaults).axes, [17, 0], 'Σ±PC2 × s3PC1 → Σ±PC2 × s1PC1');
    assert.deepEqual(s.restoreView(s.serializeView({ axes: [0, 17] }, stamp), d4, stamp, defaults).axes, [0, 17]);
    assert.deepEqual(s.restoreView(s.serializeView({ axes: [0, 18] }, stamp), d4, stamp, defaults).axes, [0, 1]);
    // The returned axes are a copy.
    const view = s.restoreView(null, 3, stamp, defaults);
    view.axes[0] = 9;
    assert.equal(defaults.axes[0], 0);
});

// ── Gate ids, colours, aliases ───────────────────────────────────────────────

test('gate ids are g + 8 hex characters; colours take the first free palette slot', () => {
    const random = counter(0xfe);
    assert.equal(s.newGateId(random), 'gfeff0001');
    assert.equal(s.newGateId(random), 'g02030405');
    assert.match(s.newGateId(), /^g[0-9a-f]{8}$/);
    assert.equal(s.nextGateColor([], 1), '#eb6834');
    assert.equal(s.nextGateColor([{ color: '#EB6834' }, { color: '#eda100' }], 3), '#1baf7a');
    const all = s.GATE_COLORS.map(color => ({ color }));
    assert.equal(s.nextGateColor(all, 8), s.GATE_COLORS[0]);
    assert.equal(s.nextGateColor(all, 10), s.GATE_COLORS[2]);
    assert.deepEqual(s.GATE_COLORS, ['#eb6834', '#1baf7a', '#eda100', '#e87ba4', '#008300', '#6250d6', '#e34948']);
});

test('the gate palette matches the plot module, when it is there', async t => {
    try { await access(new URL(`${js}pca3d-plot.js`, root)); }
    catch { t.skip('pca3d-plot.js is not there yet'); return; }
    const plot = await load('pca3d-plot.js');
    assert.deepEqual(plot.GATE_PALETTE.map(p => p.light.toLowerCase()), s.GATE_COLORS);
});

test('the default alias joins gate names and cuts at 80 characters with an ellipsis', () => {
    assert.equal(s.defaultAlias(['Right lobe', 'Top lobe']), 'Right lobe + Top lobe');
    assert.equal(s.defaultAlias([' A ', '', 'B']), 'A + B');
    assert.equal(s.defaultAlias([]), '');
    const long = s.defaultAlias(Array.from({ length: 10 }, (_, i) => `Gate number ${i + 1}`));
    assert.equal(long.length, 80);
    assert.ok(long.endsWith('…'));
    assert.equal(s.defaultAlias(['abcdef'], 4), 'abc…');
});

// ── Hover ───────────────────────────────────────────────────────────────────

test('hover shows the exact pointer coordinates on the shown axes and 0 elsewhere (one site)', () => {
    const z = s.composeHoverLatent({ componentCount: 4, shown: [{ axis: 2, value: 0.7123456789 }, { axis: 0, value: -0.3333333333 }] });
    assert.ok(z instanceof Float64Array);
    assert.deepEqual(Array.from(z), [-0.3333333333, 0, 0.7123456789, 0]);
    // Two points less than a bin apart give two different latents (no snapping).
    const a = s.composeHoverLatent({ componentCount: 2, shown: [{ axis: 0, value: 0.71 }, { axis: 1, value: -0.34 }] });
    const b = s.composeHoverLatent({ componentCount: 2, shown: [{ axis: 0, value: 0.7101 }, { axis: 1, value: -0.34 }] });
    assert.notDeepEqual(Array.from(a), Array.from(b));
    // One shown axis (a marginal); a non-finite value counts as 0.
    assert.deepEqual(Array.from(s.composeHoverLatent({ componentCount: 3, shown: [{ axis: 1, value: 2 }] })), [0, 2, 0]);
    assert.deepEqual(Array.from(s.composeHoverLatent({ componentCount: 2, shown: [{ axis: 1, value: NaN }] })), [0, 0]);
});

test('hover under symmetry is the minimum-norm latent of the shown values (decision D)', () => {
    const x = 0.6125, y = -1.375;
    for (const layout of [d4, c2]) {
        for (let ax = 0; ax < layout.axisCount; ax++) for (let ay = 0; ay < layout.axisCount; ay++) {
            if (ax === ay || !L.isCanonicalGate(layout, { axisX: ax, axisY: ay })) continue;
            const shown = [{ axis: ax, value: x }, { axis: ay, value: y }];
            const z = s.composeHoverLatent({ layout, shown });
            assert.deepEqual(Array.from(z), Array.from(L.minNormLatent(layout, shown)));
            // It reproduces both shown values at relabelling 0 (to rounding).
            assert.ok(Math.abs(L.axisValue(layout, z, ax) - x) < 1e-12 && Math.abs(L.axisValue(layout, z, ay) - y) < 1e-12);
        }
    }
    // d4 (s1PC1, Σ±PC2): z[0] = x and z[g·2 + 1] = χ(g)·y/√8 (contract §8.3).
    const z = s.composeHoverLatent({ layout: d4, shown: [{ axis: 0, value: x }, { axis: 17, value: y }] });
    const chi = [1, 1, -1, 1, -1, -1, 1, -1];
    assert.equal(z[0], x);
    for (let g = 0; g < 8; g++) {
        assert.ok(Math.abs(z[g * 2 + 1] - chi[g] * y / Math.sqrt(8)) < 1e-15);
        if (g) assert.equal(z[g * 2], 0);
    }
    // c2 (ΣPC1, s1PC2): (x/√2, y, x/√2, 0).
    const w = s.composeHoverLatent({ layout: c2, shown: [{ axis: 4, value: x }, { axis: 1, value: y }] });
    assert.deepEqual(Array.from(w).map(v => +v.toFixed(12)), [x / Math.SQRT2, y, x / Math.SQRT2, 0].map(v => +v.toFixed(12)));
});

// ── Export request ──────────────────────────────────────────────────────────

// The one-site request: round 2's (contract R2 §2.9) with round 3's poses, sites and characters.
const contractRequest = JSON.parse(`{"resultStamp": "639003456789012345", "alias": "Right lobe + Top lobe",
    "poses": "original", "sites": 1, "characters": null,
    "selection": {"gates": [{"id": "g1a2b3c4d", "name": "Right lobe", "color": "#eb6834", "shape": "rect", "axisX": 0,
                  "axisY": 1, "rect": {"x0": 0.5, "x1": 1.8, "y0": -0.6, "y1": 0.6}, "invert": false}],
                  "combine": "union", "filters": {"validOnly": true, "amplitudeMin": 0.8}},
    "counts": {"rows": 4000, "eligible": 3865, "union": 734, "unionParticles": 734, "complement": 3131, "perGate": [734],
               "perGateParticles": [734], "unionByHalf": [363, 371], "unionParticlesByHalf": [363, 371],
               "complementByHalf": [1573, 1558], "perGateByHalf": [[363, 371]]}}`);

test('the one-site export request has exactly the contract shape (poses original, sites 1, no characters)', () => {
    // As the explorer has them: a frozen compiled source, and round-2 counts (no particle fields).
    const selection = gates.compileSelection({
        gates: [{ id: 'g1a2b3c4d', name: 'Right lobe', color: '#eb6834', shape: 'rect', axisX: 0, axisY: 1, rect: { x0: 0.5, x1: 1.8, y0: -0.6, y1: 0.6 } }],
        combine: 'union', filters: { validOnly: true, amplitudeMin: 0.8, amplitudeMax: null, halves: null }
    }, 3).source;
    const counts = {
        rows: 4000, eligible: 3865, union: 734, complement: 3131, perGate: [734], unionByHalf: [363, 371],
        complementByHalf: [1573, 1558], perGateByHalf: [[363, 371]], rawPerGate: [800]
    };
    const request = s.buildExportRequest({ resultStamp: 639003456789012345n, alias: 'Right lobe + Top lobe', poses: 'repose', selection, counts });
    assert.deepEqual(request, contractRequest);
    assert.equal(JSON.stringify(request), JSON.stringify(contractRequest), 'same field order');
    // From a one-site layout, and with legacy copies: the same.
    assert.deepEqual(s.buildExportRequest({ resultStamp: '639003456789012345', alias: 'Right lobe + Top lobe', layout: L.singleSiteLayout(3, 'copies'), selection, counts }), contractRequest);
    // Slabs carry no axisY; polygons their points; -0 becomes 0.
    const other = s.buildExportRequest({
        resultStamp: '1', alias: '',
        selection: { gates: [slab('g2', 'S'), polygon('g3', 'P', 3, { points: [[-0, 0], [1, 0], [0, 1]] })], filters: { halves: [0] } },
        counts: { ...counts, perGate: [1, 2], perGateByHalf: [[1, 0], [1, 1]] }
    });
    assert.deepEqual(Object.keys(other.selection.gates[0]), ['id', 'name', 'color', 'shape', 'axisX', 'slab', 'invert']);
    assert.ok(Object.is(other.selection.gates[1].points[0][0], 0));
    assert.deepEqual(other.selection.filters, { validOnly: true, halves: [0] });
});

// The contract's request under symmetry (§3.6) with the §2.4 counts.
const c2coopCounts = {
    rows: 4000, eligible: 3842, union: 5385, unionParticles: 3697, complement: 145,
    perGate: [1844, 828, 2158, 555], perGateParticles: [1763, 828, 1831, 542],
    unionByHalf: [2689, 2696], unionParticlesByHalf: [1857, 1840], complementByHalf: [62, 83],
    perGateByHalf: [[912, 932], [425, 403], [1085, 1073], [267, 288]]
};
const c2coopOriginal = {
    rows: 4000, eligible: 3842, union: 3697, unionParticles: 3697, complement: 145,
    perGate: [1763, 795, 967, 172], perGateParticles: [1763, 795, 967, 172],
    unionByHalf: [1857, 1840], unionParticlesByHalf: [1857, 1840], complementByHalf: [62, 83],
    perGateByHalf: [[880, 883], [400, 395], [490, 477], [87, 85]]
};
const symmetricRequest = JSON.parse(`{"resultStamp": "639003456789012345", "alias": "Site 1 PC1 up", "poses": "repose", "sites": 2,
 "characters": [1, 1, 1, 1, 1, 1],
 "selection": {"gates": [{"id": "g1a2b3c4d", "name": "Site 1 PC1 up", "color": "#eb6834", "shape": "rect",
               "axisX": 0, "axisY": 3, "rect": {"x0": 0.5, "x1": 2.5, "y0": -2.5, "y1": 2.5}, "invert": false}],
               "combine": "union", "filters": {"validOnly": true, "amplitudeMin": 0.8}},
 "counts": ${JSON.stringify(c2coopCounts)}}`);

test('the export request under symmetry has exactly the contract shape, with the layout characters', () => {
    // c2coop's layout: C2, K 3; PC1 rank 1 (trivial character), PC2 and PC3 rank 2.
    const c2coop = L.makeLayout({
        format: 'closure', symmetry: 'C2', operators: c2Summary.symmetry.operators, generators: 3,
        closure: [{ rank: 1, gram: [1, 0.8881906074046719] }, { rank: 2, gram: [1, -0.0978] }, { rank: 2, gram: [1, 0.0019] }]
    });
    const selection = { gates: [symmetricRequest.selection.gates[0]], filters: { amplitudeMin: 0.8 } };
    const args = { resultStamp: '639003456789012345', alias: 'Site 1 PC1 up', poses: 'repose', selection, counts: c2coopCounts };
    const fromLayout = s.buildExportRequest({ ...args, layout: c2coop });
    assert.equal(JSON.stringify(fromLayout), JSON.stringify(symmetricRequest));
    const given = s.buildExportRequest({ ...args, sites: 2, characters: Int8Array.from(c2coop.characters) });
    assert.equal(JSON.stringify(given), JSON.stringify(symmetricRequest));
    assert.ok(Array.isArray(given.characters));
    // d4: the signed character of PC2 travels, generator-major (characters[k·G + g]).
    const d4Request = s.buildExportRequest({ ...args, layout: d4, poses: 'original', selection: exportSelection('d4') });
    assert.deepEqual(d4Request.characters, fixture('d4').characters);
    assert.equal(d4Request.poses, 'original');
    assert.equal(d4Request.sites, 8);
    // The size budget: characters add about 3 bytes each.
    assert.equal(s.checkRequestSize(d4Request), null);
});

test('request bytes count the doubly serialized argument array; more than 48 KiB is refused', () => {
    const request = s.buildExportRequest({
        resultStamp: '1', alias: 'Quote " and é',
        selection: { gates: [rect('g1', 'A')] },
        counts: { rows: 1, eligible: 1, union: 1, complement: 0, perGate: [1], unionByHalf: [1, 0], complementByHalf: [0, 0], perGateByHalf: [[1, 0]] }
    });
    const twice = JSON.stringify(JSON.stringify([request]));
    assert.equal(s.requestBytes(request), Buffer.byteLength(twice, 'utf8'));
    assert.ok(s.requestBytes(request) > Buffer.byteLength(JSON.stringify([request])), 'escaping is counted');
    assert.equal(s.checkRequestSize(request), null);

    // 8 lassos of 128 vertices with unrounded coordinates: within the vertex limits, too large to send.
    const big = Array.from({ length: 8 }, (_, g) => ({
        ...polygon(`g${g}`, `Lasso ${g}`, 128),
        points: Array.from({ length: 128 }, (_, k) => [-(k + 1) * 1.2345678901234567e-9 - g * 1e-11, -(k + 2) * 2.3456789012345678e-9 - g * 1e-11])
    }));
    const selection = { gates: big };
    assert.equal(s.checkLimits(selection), null);
    const bigRequest = s.buildExportRequest({
        resultStamp: '1', alias: 'big', selection,
        counts: { rows: 1, eligible: 1, union: 1, complement: 0, perGate: Array(8).fill(1), unionByHalf: [1, 0], complementByHalf: [0, 0], perGateByHalf: Array(8).fill([1, 0]) }
    });
    const bytes = s.requestBytes(bigRequest);
    assert.ok(bytes > 49152, `${bytes} bytes`);
    assert.equal(s.checkRequestSize(bigRequest),
        `This selection is too large to send (${Math.ceil(bytes / 1024)} KB of at most 48 KB). Remove selections or redraw lassos with fewer vertices.`);
    assert.equal(s.checkRequestSize(bigRequest, { maxRequestBytes: bytes }), null);
});

test('limits: gates, vertices per lasso, vertices in all, names', () => {
    assert.equal(s.checkLimits({ gates: [rect('g1', 'A')] }), null);
    assert.match(s.checkLimits({ gates: Array.from({ length: 33 }, (_, i) => rect(`g${i}`, `G${i}`)) }), /at most 32 selections; there are 33/);
    assert.match(s.checkLimits({ gates: [polygon('g1', 'L', 129)] }), /'L' has 129 vertices; a lasso may have at most 128/);
    const nine = Array.from({ length: 9 }, (_, i) => polygon(`g${i}`, `L${i}`, 114)); // 1026 vertices
    assert.match(s.checkLimits({ gates: nine }), /1026 vertices in all; an export may have at most 1024/);
    assert.match(s.checkLimits({ gates: [rect('g1', '  ')] }), /Selection 1 needs a name/);
    assert.match(s.checkLimits({ gates: [rect('g1', 'x'.repeat(65))] }), /longer than 64 characters/);
    assert.equal(s.checkLimits({ gates: [rect('g1', 'x'.repeat(65))] }, { maxNameLength: 80 }), null);
    assert.equal(s.lassoFits([polygon('g1', 'L', 1000)], 24), true);
    assert.equal(s.lassoFits([polygon('g1', 'L', 1000)], 25), false);
    assert.equal(s.lassoFits([], 129), false);
    assert.deepEqual(s.normalizeLimits({ maxGates: 4, maxRequestBytes: -1, extra: 1 }), { ...s.DEFAULT_LIMITS, maxGates: 4 });
});

test('export is blocked without results, gates, settled counts, or with a gate holding nothing of its own', () => {
    const two = [rect('g1', 'A'), rect('g2', 'B')];
    const counts = { perGate: [5, 3] };
    assert.equal(s.exportBlocker({ canExport: true, gates: two, counts, pending: false }), null);
    assert.match(s.exportBlocker({ canExport: false, gates: two, counts }), /finished results/);
    assert.match(s.exportBlocker({ canExport: true, gates: [], counts }), /Draw a selection/);
    assert.match(s.exportBlocker({ canExport: true, gates: two, counts, pending: true }), /Counting/);
    assert.match(s.exportBlocker({ canExport: true, gates: two, counts: { perGate: [5] } }), /Counting/);
    assert.equal(s.exportBlocker({ canExport: true, gates: two, counts: { perGate: [5, 0] } }),
        "Selection 'B' holds no particles of its own: it is empty or covered by earlier selections.");
    assert.equal(s.exportBlocker({ canExport: true, gates: two, counts: { perGate: [5, 0] }, sites: 8 }),
        "Selection 'B' holds no rows of its own: it is empty or covered by earlier selections.");
});

test('a draft matches an export by what its gates select, in order, by its filters and (under symmetry) its pose mode', () => {
    const selection = { gates: [rect('g1', 'Right lobe'), slab('g2', 'Band')], combine: 'union', filters: { validOnly: true, amplitudeMin: 0.8 } };
    const summary = (jobId, sel, poses) => ({ jobId, selection: sel, poses });
    // Ids, names and colours do not count.
    const renamed = { ...selection, gates: [rect('gx', 'Other', { color: '#1baf7a' }), slab('gy', 'B')] };
    assert.equal(s.gateGeometryKey(selection.gates[0]), s.gateGeometryKey(renamed.gates[0]));
    assert.equal(s.matchingExport(selection, [summary(4, { ...selection, gates: [] }), summary(5, renamed)])?.jobId, 5);
    // Geometry, invert, order and filters do.
    assert.notEqual(s.gateGeometryKey(selection.gates[0]), s.gateGeometryKey(rect('g1', 'Right lobe', { invert: true })));
    assert.notEqual(s.gateGeometryKey(selection.gates[0]), s.gateGeometryKey(rect('g1', 'Right lobe', { rect: { x0: 0.5, x1: 1.8, y0: -0.6, y1: 0.7 } })));
    assert.equal(s.matchingExport(selection, [summary(5, { ...renamed, gates: [...renamed.gates].reverse() })]), null, 'order');
    assert.equal(s.matchingExport(selection, [summary(5, { ...renamed, filters: { validOnly: true } })]), null, 'filters');
    assert.equal(s.matchingExport({ gates: [], filters: {} }, [summary(4, { gates: [], filters: {} })]), null, 'an empty draft matches nothing');
    assert.equal(s.matchingExport(selection, [{ jobId: 9, selection: null }]), null);
    // Pose modes: round-2 exports (no poses) are 'original'.
    const exports = [summary(6, renamed, 'original'), summary(7, renamed, 'repose'), summary(8, renamed)];
    assert.equal(s.matchingExport(selection, exports, 'repose')?.jobId, 7);
    assert.equal(s.matchingExport(selection, exports, 'original')?.jobId, 6);
    assert.equal(s.matchingExport(selection, [summary(8, renamed)], 'original')?.jobId, 8);
    assert.equal(s.matchingExport(selection, [summary(8, renamed)], 'repose'), null);
});

test('filters are described for the export dialog', () => {
    assert.deepEqual(s.describeFilters({ validOnly: true }), []);
    assert.deepEqual(s.describeFilters({ validOnly: true, amplitudeMin: 0.8 }), ['signal scale ≥ 0.8']);
    assert.deepEqual(s.describeFilters({ validOnly: true, amplitudeMax: 1.25 }), ['signal scale < 1.25']);
    assert.deepEqual(s.describeFilters({ amplitudeMin: 0.8, amplitudeMax: 1.25, halves: [0] }), ['0.8 ≤ signal scale < 1.25', 'half 1 only']);
    assert.deepEqual(s.describeFilters({ halves: [1] }), ['half 2 only']);
    assert.deepEqual(s.describeFilters({ halves: [0, 1] }), []);
});

test('copying an export to the draft gives new gate ids, keeps names, colours, shapes, filters and the pose mode', () => {
    const summary = {
        jobId: 12, name: 'J12', status: 'Finished', sourceResultStamp: '1', poses: 'original', sites: 2,
        selection: { gates: [rect('gaaaaaaaa', 'Right lobe'), slab('gbbbbbbbb', 'Band')], combine: 'union', filters: { validOnly: true, amplitudeMax: 1.2 } }
    };
    const { selection: draft, poses } = s.copyExportToDraft(summary, counter(0x10));
    assert.equal(poses, 'original');
    assert.deepEqual(draft.gates.map(g => g.id), ['g10111213', 'g14151617']);
    assert.deepEqual(draft.gates.map(g => g.name), ['Right lobe', 'Band']);
    assert.deepEqual(draft.gates.map(({ id, ...rest }) => rest), summary.selection.gates.map(g => s.plainGate({ ...g, id: undefined })).map(({ id, ...rest }) => rest));
    assert.deepEqual(draft.filters, { validOnly: true, amplitudeMax: 1.2 });
    draft.gates[0].rect.x0 = 99;
    assert.equal(summary.selection.gates[0].rect.x0, 0.5, 'a deep copy');
    assert.equal(s.copyExportToDraft({ ...summary, poses: 'repose' }, counter()).poses, 'repose');
    assert.equal(s.copyExportToDraft({ ...summary, poses: null }, counter()).poses, 'original', 'round-2 exports');
    // Repeated random draws never give duplicate ids.
    const stuck = bytes => bytes.fill(7);
    let calls = 0;
    const once = bytes => (calls++ === 1 ? bytes.fill(8) : stuck(bytes));
    assert.deepEqual(s.copyExportToDraft({ selection: { gates: [rect('a', 'A'), rect('b', 'B')] } }, once).selection.gates.map(g => g.id), ['g07070707', 'g08080808']);
});

test('counts are formatted with grouping and percentages with one decimal', () => {
    assert.equal(s.formatCount(1707), '1,707');
    assert.equal(s.formatCount(2000000), '2,000,000');
    assert.equal(s.formatPercent(1707, 3865), '44.2\u00a0%');
    assert.equal(s.formatPercent(1, 0), '–');
    assert.equal(s.formatSigned(0.8881906), '+0.89');
    assert.equal(s.formatSigned(-0.12), '−0.12');
    assert.equal(s.formatSigned(-0.001), '0.00');
});

// ── Axis picker ─────────────────────────────────────────────────────────────

/** Every pair (X, Y) the picker can offer: X from X's options, Y from Y's options beside it. */
function offeredPairs(layout) {
    const pairs = new Set();
    for (let kx = 0; kx < layout.generators; kx++) for (const sx of s.pickerSites(layout, 'x')) {
        const x = s.axisFromPicker(layout, kx, sx, 'x');
        assert.notEqual(x, null);
        for (let ky = 0; ky < layout.generators; ky++) for (const sy of s.pickerSites(layout, 'y', x)) {
            const y = s.axisFromPicker(layout, ky, sy, 'y', x);
            assert.notEqual(y, null);
            if (y !== x) pairs.add(`${x},${y}`);
        }
    }
    return pairs;
}

test('the picker offers exactly the canonical pairs of the d4 layout and round-trips every one', () => {
    for (const layout of [d4, c2]) {
        const canonical = new Set();
        for (let x = 0; x < layout.axisCount; x++) for (let y = 0; y < layout.axisCount; y++)
            if (x !== y && L.isCanonicalGate(layout, { axisX: x, axisY: y })) canonical.add(`${x},${y}`);
        assert.deepEqual([...offeredPairs(layout)].sort(), [...canonical].sort());
        for (const pair of canonical) {
            const [x, y] = pair.split(',').map(Number);
            const px = s.pickerFromAxis(layout, x), py = s.pickerFromAxis(layout, y);
            assert.equal(s.axisFromPicker(layout, px.generator, px.site, 'x'), x, pair);
            assert.equal(s.axisFromPicker(layout, py.generator, py.site, 'y', x), y, pair);
        }
    }
    // d4: 18 axes; canonical pairs are 2 site-1 X axes × 17 Y axes + 2 sum X axes × 3 others.
    assert.equal(offeredPairs(d4).size, 2 * 17 + 2 * 3);
    // What is not offered.
    assert.equal(s.axisFromPicker(d4, 0, 3, 'x'), null, 'X reads site 1 or the sum');
    assert.equal(s.axisFromPicker(d4, 0, 3, 'y', 16), null, 'beside a sum axis, Y reads site 1 or the sum');
    assert.equal(s.axisFromPicker(d4, 0, 3, 'y', 0), 6);
    assert.equal(s.axisFromPicker(d4, 2, null, 'x'), null, 'no generator 3');
    assert.equal(s.axisFromPicker(d4, 1, null, 'x'), 17);
    assert.deepEqual(s.pickerFromAxis(d4, 17), { generator: 1, site: null });
    assert.deepEqual(s.pickerFromAxis(d4, 15), { generator: 1, site: 7 });
    // One site: R2's single list.
    const one = L.singleSiteLayout(3);
    assert.deepEqual(s.pickerSites(one, 'x'), [0]);
    assert.equal(s.axisFromPicker(one, 2, 0, 'y', 0), 2);
    assert.deepEqual(s.pickerFromAxis(one, 2), { generator: 2, site: 0 });
});

test('picker options: the sum as Σ or Σ± (signed, with its tooltip), per-site noise of rank-1 generators, and the components', () => {
    const xPC2 = s.siteOptions(d4, 1, 'x');
    assert.deepEqual(xPC2.map(o => o.text), ['Σ± all sites (signed)', 'Site 1 · noise']);
    assert.equal(xPC2[0].tooltip, 'Site sum signed by PC2\'s symmetry character: + at sites 1, 2, 4, 7, − at sites 3, 5, 6, 8; ' +
        'for a generator whose sites move oppositely this is the informative coordinate. The sum is divided by √8, so ' +
        'every site at ±v reads v·√8 (2.83·v)');
    assert.equal(xPC2[1].tooltip, null);
    // A plain sum says what it sums and its scale (the readout and the axis show the sum over √G).
    assert.equal(s.siteOptions(c2, 0, 'x')[0].tooltip, 'Sum of PC1 over the 2 sites, divided by √2, so every site at v reads v·√2 (1.41·v)');
    assert.equal(s.sumAxisTooltip(L.singleSiteLayout(2), 0), null);
    assert.deepEqual(s.siteOptions(d4, 0, 'x').map(o => o.text), ['Σ all sites', 'Site 1'], 'PC1: rank 8, informative sites');
    const y = s.siteOptions(d4, 0, 'y', 0);
    assert.deepEqual(y.map(o => o.value), ['sum', '0', '1', '2', '3', '4', '5', '6', '7']);
    assert.deepEqual(y.slice(1).map(o => o.tooltip), Array(8).fill("Sites are numbered from the X axis' site"));
    assert.equal(y[8].text, 'Site 8');
    assert.deepEqual(s.siteOptions(c2, 0, 'y', 4).map(o => o.text), ['Σ all sites', 'Site 1 · noise']);
    // Beside a sum on X, Y offers site 1 only, which stands for every site; X's Site dropdown has no tooltip.
    assert.equal(s.siteOptions(c2, 0, 'y', 4)[1].tooltip, s.SITE_ONE_TOOLTIP);
    assert.match(s.SITE_ONE_TOOLTIP, /^With a site sum on X, Site 1 stands for every site/);
    assert.equal(s.siteDropdownTooltip(c2, 'y', 4), s.SITE_ONE_TOOLTIP);
    assert.equal(s.siteDropdownTooltip(c2, 'y', 0), s.SITE_NUMBERING_TOOLTIP);
    assert.equal(s.siteDropdownTooltip(c2, 'x', null), null);
    assert.equal(s.siteDropdownTooltip(L.singleSiteLayout(2), 'y', 0), null);

    const axes = [
        { index: 0, resolved: true, resolution: 12.2, bandLimited: false, closure: { rank: 8 } },
        { index: 1, resolved: true, resolution: 16, bandLimited: true, closure: { rank: 1 } }
    ];
    assert.deepEqual(s.componentOptions(d4, axes).map(o => o.text), ['PC1 · 12.2 Å', 'PC2 · ≤16.0 Å · rank 1']);
    assert.deepEqual(s.componentOptions(c2, [{ resolved: true, resolution: 8, closure: { rank: 1 } }, { resolved: false, resolution: 24, closure: { rank: 2 } }]).map(o => o.text),
        ['PC1 · 8.0 Å · rank 1', 'PC2 · unresolved']);
    assert.deepEqual(s.componentOptions(L.singleSiteLayout(2), [{ resolved: true, resolution: 8, closure: { rank: 1 } }]).map(o => o.text),
        ['PC1 · 8.0 Å', 'PC2 · unresolved'], 'one site: no rank');
});

test('swapping axes gives the canonical transposed plot of the same points', () => {
    // A pseudo-random latent table of a few particles.
    let seed = 7;
    const random = () => ((seed = (seed * 1103515245 + 12345) % 2147483648) / 2147483648) * 4 - 2;
    const particles = Array.from({ length: 5 }, () => Float64Array.from({ length: d4.dimension }, random));
    const points = (layout, x, y) => particles.flatMap(z => Array.from({ length: layout.sites }, (_, w) =>
        `${L.axisValue(layout, z, x, w).toFixed(9)},${L.axisValue(layout, z, y, w).toFixed(9)}`)).sort();
    for (const layout of [d4, c2]) {
        for (const pair of offeredPairs(layout)) {
            const [x, y] = pair.split(',').map(Number);
            const [sx, sy] = s.swapAxes(layout, x, y);
            assert.ok(L.isCanonicalGate(layout, { axisX: sx, axisY: sy }), `${pair} → ${sx},${sy}`);
            const transposed = particles.flatMap(z => Array.from({ length: layout.sites }, (_, w) =>
                `${L.axisValue(layout, z, y, w).toFixed(9)},${L.axisValue(layout, z, x, w).toFixed(9)}`)).sort();
            assert.deepEqual(points(layout, sx, sy), transposed, `${pair}`);
            // Swapping twice returns the pair.
            assert.deepEqual(s.swapAxes(layout, sx, sy), [x, y]);
        }
    }
    // (s1PC1, s3PC2) → (s1PC2, s_{inverse[2]}PC1) = (1, 4) on D4; a pair with a sum is plainly transposed.
    assert.deepEqual(s.swapAxes(d4, 0, 5), [1, 2 * d4.inverse[2]]);
    assert.deepEqual(s.swapAxes(d4, 16, 1), [1, 16]);
    assert.deepEqual(s.swapAxes(L.singleSiteLayout(3), 2, 0), [0, 2]);
});

test('choosing an axis in the picker keeps the pair canonical, and choosing the other axis swaps', () => {
    // X becomes a sum beside s3PC2: Y moves to s1PC2 (the same points relabelled).
    assert.deepEqual(s.choosePickerAxis(d4, 'x', 16, 0, 5), [16, 1]);
    assert.deepEqual(s.choosePickerAxis(d4, 'x', 1, 0, 5), [1, 5]);
    assert.deepEqual(s.choosePickerAxis(d4, 'y', 17, 0, 5), [0, 17]);
    // Choosing Y = X swaps (canonically).
    assert.deepEqual(s.choosePickerAxis(d4, 'y', 0, 0, 5), s.swapAxes(d4, 0, 5));
    assert.deepEqual(s.choosePickerAxis(d4, 'x', 17, 0, 17), [17, 0]);
    // One site: round 2's rule.
    const one = L.singleSiteLayout(3);
    assert.deepEqual(s.choosePickerAxis(one, 'x', 1, 0, 1), [1, 0]);
    assert.deepEqual(s.choosePickerAxis(one, 'y', 2, 0, 1), [0, 2]);
    assert.deepEqual(s.choosePickerAxis(L.singleSiteLayout(1), 'x', 0, 0, null), [0, null]);
});

test('gates show on their pair, its plain or canonical transpose, and site slabs on any site axis of their generator', () => {
    const lasso = { id: 'g1', shape: 'polygon', axisX: 0, axisY: 5, points: [[0, 0], [1, 0], [0, 1]] };
    assert.equal(s.gateDisplay(d4, lasso, 0, 5), lasso);
    const [sx, sy] = s.swapAxes(d4, 0, 5);
    assert.deepEqual(s.gateDisplay(d4, lasso, sx, sy), { ...lasso, axisX: sy, axisY: sx }, 'drawn transposed');
    assert.equal(s.gateDisplay(d4, lasso, 0, 7), null);
    const sumRect = { id: 'g2', shape: 'rect', axisX: 16, axisY: 1, rect: { x0: 0, x1: 1, y0: 0, y1: 1 } };
    assert.equal(s.gateDisplay(d4, sumRect, 1, 16), sumRect, 'the plain transpose');
    // Slabs: on their own axis, on another site axis of generator 1 (its marginal pools the same points), not on a sum.
    const siteSlab = { id: 'g3', shape: 'slab', axisX: 1, slab: { lo: 0, hi: 1 } };
    assert.equal(s.gateDisplay(d4, siteSlab, 0, 1), siteSlab);
    assert.deepEqual(s.gateDisplay(d4, siteSlab, 0, 5), { ...siteSlab, axisX: 5 });
    assert.equal(s.gateDisplay(d4, siteSlab, 0, 17), null);
    assert.equal(s.gateDisplay(d4, siteSlab, 0, 4), null);
    const signedSlab = { id: 'g4', shape: 'slab', axisX: 17, slab: { lo: 0.7, hi: 3 } };
    assert.equal(s.gateDisplay(d4, signedSlab, 0, 17), signedSlab);
    assert.equal(s.gateDisplay(d4, signedSlab, 0, 3), null);
    // One site: R2's rules.
    const one = L.singleSiteLayout(3);
    assert.equal(s.gateDisplay(one, { shape: 'slab', axisX: 2 }, 2, null)?.axisX, 2);
    assert.equal(s.gateDisplay(one, { shape: 'slab', axisX: 2 }, 0, null), null);
    assert.ok(s.gateDisplay(one, { shape: 'rect', axisX: 1, axisY: 0 }, 0, 1));
    assert.equal(s.gateDisplay(one, { shape: 'rect', axisX: 1, axisY: 0 }, 0, 2), null);
    // Show axes: the gate's pair, a slab's axis beside a displayed one, canonical.
    assert.deepEqual(s.showAxesFor(d4, lasso, 1, 16), [0, 5]);
    assert.deepEqual(s.showAxesFor(d4, signedSlab, 0, 5), [17, 1]);
    assert.deepEqual(s.showAxesFor(d4, signedSlab, 17, 0), [17, 0]);
    assert.deepEqual(s.showAxesFor(one, { shape: 'slab', axisX: 0 }, 0, null), [0, 1]);
});

// ── Pins, readouts, references ──────────────────────────────────────────────

test('a pin shows at every site relabelling: G markers, signed sums at ±', () => {
    const z = Float64Array.from({ length: 16 }, (_, j) => (j % 2 ? [0.5, 0.5, -0.5, 0.5, -0.5, -0.5, 0.5, -0.5][j >> 1] : 0.1 * j));
    const markers = s.pinMarkers(d4, z, 0, 17);
    assert.equal(markers.length, 8);
    assert.deepEqual(markers.map(m => m.w), [0, 1, 2, 3, 4, 5, 6, 7]);
    const u = 4 / Math.sqrt(8); // Σ_g χ(g)·0.5·χ(g) / √8
    const chi = [1, 1, -1, 1, -1, -1, 1, -1];
    for (const m of markers) {
        assert.ok(Math.abs(m.y - chi[m.w] * u) < 1e-12, `w ${m.w}`);
        assert.equal(m.x, z[d4.table[0 * 8 + m.w] * 2]);
    }
    // Two trivial-χ sums: the G markers coincide.
    const c2z = Float64Array.of(0.4, 1, 0.6, -1);
    const same = s.pinMarkers(c2, c2z, 4, 5);
    assert.equal(same.length, 2);
    assert.deepEqual(same[0].x, same[1].x);
    assert.deepEqual(same[0].y, same[1].y);
    // One site: one marker; 1D: y null.
    assert.deepEqual(s.pinMarkers(L.singleSiteLayout(2), [3, 4], 1, 0), [{ w: 0, x: 4, y: 3 }]);
    assert.deepEqual(s.pinMarkers(L.singleSiteLayout(1), [3], 0), [{ w: 0, x: 3, y: null }]);
});

test('the readout lists each generator with a nonzero coordinate: its sum and its sites', () => {
    const z = [0.712, 0, 0, 0]; // c2: s1PC1 = 0.712
    assert.deepEqual(s.readoutLines(c2, z), [{
        generator: 0, label: 'PC1', sumLabel: 'Σ', sumScale: '/√2', sum: 0.712 / Math.SQRT2,
        sites: [{ site: 0, value: 0.712 }, { site: 1, value: 0 }], truncated: false
    }]);
    // D4 (G > 4): nonzero sites only, at most 8; the signed generator reads Σ±.
    const w = new Float64Array(16);
    for (let g = 0; g < 8; g++) w[g * 2 + 1] = [1, 1, -1, 1, -1, -1, 1, -1][g] * 0.25;
    w[4] = 0.3;
    const lines = s.readoutLines(d4, w);
    assert.deepEqual(lines.map(l => [l.label, l.sumLabel + l.sumScale, l.sites.length, l.truncated]), [['PC1', 'Σ/√8', 1, false], ['PC2', 'Σ±/√8', 8, false]]);
    assert.ok(Math.abs(lines[1].sum - 2 / Math.sqrt(8)) < 1e-12);
    assert.equal(s.readoutLines(d4, w, { maxSites: 3 })[1].truncated, true);
    assert.deepEqual(s.readoutLines(d4, new Float64Array(16)), []);
    assert.deepEqual(s.readoutLines(L.singleSiteLayout(2), [1, 2]), []);
});

test('gate references: the mean latent when re-posed, its group average at original poses, with their labels', () => {
    const mean = Float64Array.of(1, 2, 3, 6);
    assert.deepEqual(Array.from(s.gateReferenceLatent(mean, c2, 'repose')), [1, 2, 3, 6]);
    assert.deepEqual(Array.from(s.gateReferenceLatent(mean, c2, 'original')), [2, 4, 2, 4]);
    assert.deepEqual(Array.from(s.gateReferenceLatent([5, 6], L.singleSiteLayout(2), 'original')), [5, 6]);
    assert.equal(s.gateReferenceLatent(null, c2, 'repose'), null);
    assert.equal(s.referenceLabel(1, 828, 'repose', 2), 'Selection 2 reference · mean of 828 rows');
    assert.equal(s.referenceLabel(1, 795, 'original', 2), 'Selection 2 reference · group average of 795 particles');
    // A site (or Σ±) gate at original poses: the group average blurs its state, and the label says so.
    assert.equal(s.referenceLabel(0, 1763, 'original', 2, { invariant: false }),
        'Selection 1 reference · group average of 1,763 particles · site state blurred');
    assert.equal(s.referenceLabel(0, 1844, 'repose', 2, { invariant: false }), 'Selection 1 reference · mean of 1,844 rows');
    assert.equal(s.referenceLabel(0, 1707, 'repose', 1), 'Selection 1 reference · mean of 1,707 particles');
    assert.equal(s.walkLabel(c2, 4), 'PC1 walk (site sum, ±2 sd, population)');
    assert.equal(s.walkLabel(d4, 17), 'PC2 walk (signed site sum, ±2 sd, population)');
    assert.equal(s.walkLabel(d4, 0, { population: false }), 'PC1 walk (site 1, ±2 sd, posterior means)');
    assert.equal(s.walkLabel(L.singleSiteLayout(2), 1), 'PC2 walk (±2 sd, population)');
});

// ── Counts and texts ────────────────────────────────────────────────────────

test('the signal scale histogram spans the 0.1–99.9 percentiles, counts the tails at its edges; open ends', () => {
    // 1,000 valid values 1.000 … 1.999, one invalid, one NaN, two far outliers.
    const values = Float32Array.from([...Array.from({ length: 1000 }, (_, i) => 1 + i / 1000), 50, NaN, -40, 7]);
    const valid = Uint8Array.from([...Array(1000).fill(1), 1, 1, 1, 0]);
    const h = s.signalScaleHistogram(values, valid, 10);
    assert.equal(h.binSizes.reduce((a, b) => a + b, 0), 1002, 'valid finite values, outliers in the edge bins');
    assert.ok(Math.abs(h.lo - 1.0) < 0.01 && Math.abs(h.hi - 1.999) < 0.01);
    assert.ok(h.binSizes[0] >= 100 && h.binSizes[9] >= 100);
    assert.deepEqual(s.signalScaleBounds(h, h.lo, h.hi), { min: null, max: null });
    assert.deepEqual(s.signalScaleBounds(h, 1.2, 1.8), { min: 1.2, max: 1.8 });
    assert.deepEqual(s.signalScaleBounds(h, h.lo + h.step / 4, 1.5), { min: null, max: 1.5 });
    assert.equal(s.signalScaleHistogram(Float32Array.of(NaN), null), null);
    assert.deepEqual(s.signalScaleHistogram(Float32Array.of(2, 2), null, 2).binSizes, [0, 2], 'one value: a unit range around it');
});


test('the counts table: rows and particles of re-posed copies, particles otherwise; a selection\'s own count', () => {
    const repose = s.countsTable(c2coopCounts, 2, { sites: 2, poses: 'repose' });
    assert.deepEqual(repose.columns, ['Rows', 'Particles', '%']);
    assert.deepEqual(repose.selected, ['5,385', '3,697', '96.2\u00a0%']);
    assert.deepEqual(repose.gates[0], ['1,844', '1,763', '45.9\u00a0%']);
    assert.deepEqual(repose.complement, ['145', '145', '3.8\u00a0%']);
    const original = s.countsTable(c2coopOriginal, 1, { sites: 2, poses: 'original' });
    assert.deepEqual(original.columns, ['Particles', '%']);
    assert.deepEqual(original.selected, ['3,697', '96.2\u00a0%']);
    assert.deepEqual(s.gateLine(c2coopCounts, 0, { sites: 2, poses: 'repose' }), { value: '1,844 rows · 1,763 particles' });
    assert.deepEqual(s.gateLine(c2coopCounts, 1, { sites: 2, poses: 'repose', invariant: true }), { value: '828 particles (whole)' });
    assert.deepEqual(s.gateLine(c2coopOriginal, 0, { sites: 2, poses: 'original' }), { value: '1,763 particles' });
    const r2 = { rows: 3865, eligible: 3865, union: 734, complement: 3131, perGate: [700, 34], unionByHalf: [363, 371], complementByHalf: [1500, 1631], perGateByHalf: [[350, 350], [13, 21]] };
    assert.deepEqual(s.countsTable(r2, 2), { columns: ['Particles', '%'], selected: ['734', '19.0\u00a0%'],
        gates: [['700', '18.1\u00a0%'], ['34', '0.9\u00a0%']], complement: ['3,131', '81.0\u00a0%'] });
    assert.deepEqual(s.gateLine(r2, 1), { value: '34' });
    assert.deepEqual(s.plainCounts(r2).perGateParticles, [700, 34]);
});

test('existing exports read rows and particles, and their pose mode, under symmetry', () => {
    assert.equal(s.exportCountsText({ sites: 2, poses: 'repose', shownCounts: c2coopCounts }), '5,385 rows (3,697 particles) · 145 complement · re-posed');
    assert.equal(s.exportCountsText({ sites: 2, poses: 'original', shownCounts: c2coopOriginal }), '3,697 particles · 145 complement · original poses');
    assert.equal(s.exportCountsText({ shownCounts: { union: 734, complement: 3131 } }), '734 selected · 3,131 complement');
    assert.equal(s.exportCountsText({ sites: 0, poses: null, shownCounts: { union: 734, complement: 3131 } }), '734 selected · 3,131 complement', 'round-2 jobs');
    assert.equal(s.exportCountsText({ sites: 2 }), '');
});

test('the card closure line: rank, cos, symmetric share and cross-site correlation; status and overlap', () => {
    const card = s.closureCard(c2, 0, { rank: 1, gram: [1, 0.888], crossSiteCorrelation: 0.33465, crossClosureOverlap: 0.0587 });
    assert.deepEqual(card, {
        line: 'closure rank 1 of 2 · cos +0.89 · symmetric 94\u00a0% · cross-site |corr| ≤ 0.33',
        status: 'sites move as one: use ΣPC1',
        overlap: null
    });
    const d4PC2 = d4Summary.components[1];
    const signed = s.closureCard(d4, 1, { rank: d4PC2.closure_rank, gram: d4PC2.closure_gram, crossSiteCorrelation: d4PC2.cross_site_correlation, crossClosureOverlap: 0.62 });
    assert.equal(signed.line, 'closure rank 1 of 8 · cos −1.00…+1.00 · symmetric 0\u00a0% · cross-site |corr| ≤ 0.51');
    assert.equal(signed.status, 'sites move oppositely (+ 1, 2, 4, 7, − 3, 5, 6, 8): use Σ±PC2');
    assert.equal(signed.overlap, "overlaps another generator's copies (0.62)");
    // Full rank; unknown statistics: nothing.
    assert.equal(s.closureCard(c2, 1, { rank: 2, gram: [1, -0.018], crossSiteCorrelation: 0.24 }).line,
        'closure rank 2 of 2 · cos −0.02 · symmetric 49\u00a0% · cross-site |corr| ≤ 0.24');
    assert.deepEqual(s.closureCard(c2, 1, null), { line: null, status: null, overlap: null });
    assert.equal(s.closureCard(L.singleSiteLayout(2), 0, {}), null);
});

test('the legend and binned points', () => {
    assert.equal(s.pointsLegend({ what: 'Model posterior means', sites: 2 }), 'Model posterior means · ×2 site relabellings');
    assert.equal(s.pointsLegend({ sites: 2, fraction: 0.5 }), 'Posterior means · ×2 site relabellings · 1-in-2 sample');
    assert.equal(s.pointsLegend({ sites: 1 }), 'Posterior means');
    assert.deepEqual(s.binnedPoints({ eligible: 3842, points: 7684, sampledParticles: 3842, sampleFraction: 1 }, 2), { particles: 3842, points: 7684, drawn: 7684, fraction: 1 });
    assert.deepEqual(s.binnedPoints({ points: 8e6, sampledParticles: 1048576, sampleFraction: 0.5243 }, 4), { particles: 2e6, points: 8e6, drawn: 4194304, fraction: 0.5243 });
    assert.deepEqual(s.binnedPoints({ eligible: 3865 }, 1), { particles: 3865, points: 3865, drawn: 3865, fraction: 1 }, 'a round-2 reply');
});

test('what an export writes: both pose modes, tilt-series and trilinear variants (contract §3.6)', () => {
    const c2coop = L.makeLayout({ format: 'closure', symmetry: 'C2', operators: c2Summary.symmetry.operators, generators: 3 });
    const byPoses = { repose: { ...c2coopCounts, reposedRows: 2278 }, original: c2coopOriginal };
    const repose = s.describeWritten(byPoses, 'repose', c2coop);
    assert.equal(repose.summary, 'Selected: 5,385 rows from 3,697 particles (2,278 re-posed) · Complement: 145 particles · References: 4 maps (mean states)');
    assert.deepEqual(repose.notes, ['Images repeat up to 2×: refine without symmetry and do not deduplicate.',
    // The re-posed gates' particles that earlier gates hold too, at other relabellings: their re-posed particles less
    // their original-mode (first-gate) particles.
    'Selections 2, 3 and 4 share 33, 864 and 370 particles with earlier selections at other site relabellings; they are in both classes.']);
    assert.deepEqual(repose.warnings, []);
    const original = s.describeWritten(byPoses, 'original', c2coop, { isTilt: true });
    assert.equal(original.summary, 'Selected: 3,697 particles at their original poses · Complement: 145 particles · References: 4 symmetrized maps (group averages)');
    assert.deepEqual(original.notes, []);
    assert.deepEqual(original.warnings, [], 'original poses keep the names');
    // Tilt series, re-posed: the L2 warning.
    assert.deepEqual(s.describeWritten(byPoses, 'repose', c2coop, { isTilt: true }).warnings, [
        'Re-posed copies are renamed <name>/symN: per-particle data keyed by the old names (RELION 5 per-particle motion, ' +
        'Warp/M trajectories) must be re-refined.']);
    // Unknown modality (no data flag, no summary): the L2 warning, conditionally; tilt series say "particle".
    assert.deepEqual(s.describeWritten(byPoses, 'repose', c2coop, { isTilt: null }).warnings, [s.TILT_UNKNOWN_WARNING]);
    assert.match(s.TILT_UNKNOWN_WARNING, /^If these are tilt-series particles: re-posed copies are renamed <name>\/symN/);
    assert.match(s.describeWritten(byPoses, 'repose', c2coop, { isTilt: true }).notes[0], /^Particles repeat up to 2×/);
    assert.deepEqual(s.describeWritten(byPoses, 'original', c2coop, { isTilt: null }).warnings, []);
    // Original poses: per-site gates' symmetrized references blur (Σ±: cancel) the selected state.
    assert.deepEqual(s.describeWritten(byPoses, 'original', c2coop, { siteGates: [0, 2, 3] }).warnings, [
        'Selections 1, 3 and 4 select one site\'s state: the group-averaged reference blurs it (cancels it on a Σ± axis). ' +
        'Re-posed copies keep it.']);
    assert.deepEqual(s.describeWritten(byPoses, 'repose', c2coop, { siteGates: [0] }).warnings, [], 're-posed copies keep it');
    // Gates on per-site coordinates of a rank-1 component, in both modes.
    const noise = [{ gate: 0, axes: [{ label: 's1PC1', sum: 'ΣPC1' }, { label: 's2PC1', sum: 'ΣPC1' }] }];
    for (const poses of ['repose', 'original'])
        assert.deepEqual(s.describeWritten(byPoses, poses, c2coop, { noiseGates: noise }).warnings, [
            'Selection 1 uses s1PC1 and s2PC1: per-site noise (closure rank 1). Use ΣPC1 instead.']);
    // A mirrored gate: every one of its particles is in an earlier gate (re-posed: a warning; original: no rows at all).
    const mirror = {
        repose: { ...c2coopCounts, perGate: [80, 80], perGateParticles: [20, 20], perGateByHalf: [[40, 40], [40, 40]], union: 160 },
        original: { ...c2coopOriginal, perGate: [20, 0], perGateParticles: [20, 0], perGateByHalf: [[10, 10], [0, 0]], union: 20 }
    };
    assert.deepEqual(s.describeWritten(mirror, 'repose', c2coop).warnings, [
        'Selection 2 holds only particles of earlier selections at other site relabellings: the same state seen from another site.']);
    // Counts without reposedRows: no parenthesis.
    assert.equal(s.describeWritten({ repose: c2coopCounts, original: c2coopOriginal }, 'repose', c2coop).selected, 'Selected: 5,385 rows from 3,697 particles');
    // d4 golden export: 3 gates.
    const e = fixture('d4').cases.export.modes;
    const d4Written = s.describeWritten({ repose: { ...e.repose.counts, reposedRows: e.repose.reposedRows }, original: e.original.counts }, 'repose', d4);
    assert.equal(d4Written.summary, 'Selected: 104 rows from 54 particles (83 re-posed) · Complement: 7 particles · References: 3 maps (mean states)');
    assert.match(d4Written.notes[0], /^Images repeat up to 8×/);
    // A non-exact group: C3's two rotations are trilinear (both modes); one gate, singular.
    const c3 = L.makeLayout({ format: 'closure', symmetry: 'C3', operators: vectors.groups.C3.operators, generators: 1 });
    const one = { rows: 9, eligible: 9, union: 3, unionParticles: 1, complement: 8, perGate: [3], perGateParticles: [1], unionByHalf: [3, 0], unionParticlesByHalf: [1, 0], complementByHalf: [4, 4], perGateByHalf: [[3, 0]] };
    const c3Written = s.describeWritten({ repose: one, original: { ...one, union: 1, perGate: [1], perGateByHalf: [[1, 0]] } }, 'original', c3);
    assert.equal(c3Written.summary, 'Selected: 1 particle at their original poses · Complement: 8 particles · References: 1 symmetrized map (group average)');
    assert.deepEqual(c3Written.notes, ['References use trilinear rotation for 2 of 3 sites (slightly smoothed).']);
    assert.equal(s.describeWritten({ repose: one, original: one }, 'repose', c3, { trilinearSites: 1 }).notes[1],
        'References use trilinear rotation for 1 of 3 sites (slightly smoothed).');
    assert.equal(s.describeWritten({ repose: one, original: one }, 'repose', c3).selected, 'Selected: 3 rows from 1 particle');
});

test('pose modes: the chosen one under symmetry, original with one site', () => {
    assert.equal(s.effectivePoses(c2, 'repose'), 'repose');
    assert.equal(s.effectivePoses(c2, 'original'), 'original');
    assert.equal(s.effectivePoses(c2, null), 'repose');
    assert.equal(s.effectivePoses(L.singleSiteLayout(3), 'repose'), 'original');
    assert.equal(s.gateIsInvariant(c2, { shape: 'slab', axisX: 4 }), true);
    assert.equal(s.gateIsInvariant(d4, { shape: 'slab', axisX: 17 }), false, 'a signed sum gate is a site gate');
    assert.equal(s.gateIsInvariant(d4, { shape: 'slab', axisX: 99 }), false);
    assert.equal(s.gateIsCanonical(d4, { axisX: 2, axisY: 0 }), false);
    assert.equal(s.labelOf(d4, 17), 'Σ±PC2');
    assert.equal(s.labelOf(c2, 4), 'ΣPC1');
});

test('gate warnings: per-site axes of rank-1 components, particles shared with earlier gates, sum axis tooltips', () => {
    // c2: PC1 trivial (rank 1), PC2 local. d4: PC1 local (rank 8), PC2 signed (rank 1).
    const rect = (axisX, axisY) => ({ shape: 'rect', axisX, axisY, rect: { x0: 0, x1: 1, y0: 0, y1: 1 } });
    assert.deepEqual(s.noiseSiteAxes(c2, rect(0, 2)), [
        { label: 's1PC1', generator: 0, sum: 'ΣPC1' }, { label: 's2PC1', generator: 0, sum: 'ΣPC1' }]);
    assert.deepEqual(s.noiseSiteAxes(c2, rect(1, 3)), [], 'PC2 has full rank');
    assert.deepEqual(s.noiseSiteAxes(c2, { shape: 'slab', axisX: 4, slab: { lo: 0, hi: 1 } }), [], 'sum axes are informative');
    assert.deepEqual(s.noiseSiteAxes(d4, rect(0, 17)), [], 'd4 PC1 is local, Σ±PC2 a sum');
    assert.deepEqual(s.noiseSiteAxes(d4, rect(1, 3)).map(a => [a.label, a.sum]), [['s1PC2', 'Σ±PC2'], ['s2PC2', 'Σ±PC2']]);
    assert.deepEqual(s.noiseSiteAxes(L.singleSiteLayout(2), rect(0, 1)), []);
    // Shared particles: the re-posed gates' particles less their first-gate (original-mode) particles.
    assert.deepEqual(s.sharedParticles({ repose: c2coopCounts, original: c2coopOriginal }), [
        { shared: 0, particles: 1763, all: false }, { shared: 33, particles: 828, all: false },
        { shared: 864, particles: 1831, all: false }, { shared: 370, particles: 542, all: false }]);
    assert.deepEqual(s.sharedParticles({ repose: { perGateParticles: [20, 20] }, original: { perGateParticles: [20, 0] } }),
        [{ shared: 0, particles: 20, all: false }, { shared: 20, particles: 20, all: true }]);
    assert.deepEqual(s.sharedParticles(null), []);
    assert.equal(s.gatesPhrase([1]), 'Selection 2');
    assert.equal(s.gatesPhrase([0, 3]), 'Selections 1 and 4');
    // The tooltip of a gate's sum axes; none for site axes only.
    assert.match(s.gateAxesTooltip(d4, rect(0, 17)), /^Σ±PC2: Site sum signed by PC2's symmetry character: \+ at sites 1, 2, 4, 7/);
    assert.equal(s.gateAxesTooltip(d4, rect(0, 2)), null);
    assert.equal(s.gateAxesTooltip(c2, { shape: 'slab', axisX: 4, slab: { lo: 0, hi: 1 } }),
        'ΣPC1: Sum of PC1 over the 2 sites, divided by √2, so every site at v reads v·√2 (1.41·v).');
    assert.equal(s.gateAxesTooltip(L.singleSiteLayout(2), rect(0, 1)), null);
    assert.match(s.CLOSURE_LINE_HELP, /^cos: .* rank: .* symmetric: .* cross-site \|corr\|: /);
});
