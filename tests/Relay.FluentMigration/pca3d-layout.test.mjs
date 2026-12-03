// The latent layout of a Beam pca3d run (pca3d-layout.js): group tables, relabelling, sign characters, sum axes,
// canonical gates, the hover plane and the informative axes, against the committed round-3 test data
// (Refund.Tests/TestData/pca3d/closure-vectors.json, closure-gates-golden.json, closure/{d4,c2}).
// node --test pca3d-layout.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const root = new URL('../../', import.meta.url);
const source = await readFile(new URL('Refund/wwwroot/js/pca3d-layout.js', root), 'utf8');
const L = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const gatesSource = await readFile(new URL('Refund/wwwroot/js/pca3d-gates.js', root), 'utf8');
const gates = await import(`data:text/javascript;base64,${Buffer.from(gatesSource).toString('base64')}`);

const data = name => readFile(new URL(`Refund.Tests/TestData/pca3d/${name}`, root), 'utf8').then(JSON.parse);
const vectors = await data('closure-vectors.json');
const golden = await data('closure-gates-golden.json');
const summaries = Object.fromEntries(await Promise.all(golden.fixtures.map(async f => [f.name, await data(`${f.folder}/summary.json`)])));
const closureOf = summary => summary.components.map(c => ({ rank: c.closure_rank, gram: c.closure_gram }));
const fixtureLayout = f => L.makeLayout({
    operators: vectors.groups[f.group].operators, generators: f.generators, closure: closureOf(summaries[f.name])
});
const d4 = golden.fixtures.find(f => f.name === 'd4'), c2 = golden.fixtures.find(f => f.name === 'c2');

// The committed embedding (np.savez, stored) as float32 rows: [particle][latent].
async function embeddingRows(folder) {
    const bytes = new Uint8Array(await readFile(new URL(`Refund.Tests/TestData/pca3d/${folder}/pca3d_embedding.npz`, root)));
    const dv = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    let eocd = bytes.length - 22;
    while (dv.getUint32(eocd, true) !== 0x06054b50) eocd--;
    let cd = dv.getUint32(eocd + 16, true);
    for (let e = 0, n = dv.getUint16(eocd + 10, true); e < n; e++) {
        const nl = dv.getUint16(cd + 28, true), xl = dv.getUint16(cd + 30, true), cl = dv.getUint16(cd + 32, true);
        const name = new TextDecoder().decode(bytes.subarray(cd + 46, cd + 46 + nl));
        const local = dv.getUint32(cd + 42, true);
        if (name === 'embedding.npy') {
            const start = local + 30 + dv.getUint16(local + 26, true) + dv.getUint16(local + 28, true);
            const hl = dv.getUint16(start + 8, true);
            const header = new TextDecoder().decode(bytes.subarray(start + 10, start + 10 + hl));
            const [, r, d] = header.match(/\((\d+), (\d+)\)/).map(Number);
            const flat = new Float32Array(bytes.slice(start + 10 + hl, start + 10 + hl + 4 * r * d).buffer);
            return Array.from({ length: r }, (_, i) => flat.subarray(i * d, (i + 1) * d));
        }
        cd += 46 + nl + xl + cl;
    }
    throw new Error('no embedding');
}

test('tables, inverses and exactness of all eleven groups; no closure statistics: plain sums', () => {
    assert.equal(Object.keys(vectors.groups).length, 11);
    for (const [name, g] of Object.entries(vectors.groups)) {
        const layout = L.makeLayout({ operators: g.operators, generators: 2 });
        const G = layout.sites;
        assert.equal(G, g.sites, name);
        assert.deepEqual(Array.from(layout.table), g.table.flat(), `${name} table`);
        assert.deepEqual(Array.from(layout.inverse), g.inverse, `${name} inverse`);
        assert.deepEqual(Array.from(layout.exact, Boolean), g.exact, `${name} exact`);
        assert.equal(layout.dimension, 2 * G);
        assert.equal(layout.axisCount, 2 * G + (G > 1 ? 2 : 0));
        assert.ok(layout.characters.every(c => c === 1) && layout.characterStatus.every(s => s === 'none'), name);
        assert.ok(Object.isFrozen(layout) && Object.isFrozen(layout.operators[0][0]));
        // The flat row-major form of the operators gives the same layout.
        const flat = L.makeLayout({ operators: g.operators.flat(2), generators: 2 });
        assert.deepEqual(Array.from(flat.table), Array.from(layout.table), `${name} flat operators`);
    }
});

test('relabelling tables p_w (D4, O) and every composition triple z[p_v][p_w] = z[p_(table[w][v])]', () => {
    for (const [name, r] of Object.entries(vectors.relabel)) {
        const layout = L.makeLayout({ operators: vectors.groups[name].operators, generators: r.generators });
        r.p.forEach((p, w) => assert.deepEqual(Array.from(L.relabelIndex(layout, w)), p, `${name} p_${w}`));
        for (const [v, w, vw] of r.composition) {
            assert.equal(layout.table[w * layout.sites + v], vw, `${name} table[${w}][${v}]`);
            const zv = Array.from(L.relabelIndex(layout, v), j => r.z[j]);
            const left = Array.from(L.relabelIndex(layout, w), j => zv[j]);
            assert.deepEqual(left, Array.from(L.relabelIndex(layout, vw), j => r.z[j]), `${name} ${v} then ${w}`);
        }
        // The left-sided table (h_w·h_g) relabels differently on these non-abelian groups.
        assert.notDeepEqual(Array.from(L.relabelIndex(layout, r.wrongSide.w)), r.wrongSide.p, `${name} wrong side`);
    }
    assert.equal(vectors.relabel.O.composition.length, 576);
    assert.equal(vectors.relabel.D4.composition.length, 64);
});

test('plain site sums follow the float rule and differ from float32 accumulation', () => {
    let cases = 0;
    for (const g of vectors.siteSums.groups) {
        const layout = L.makeLayout({ operators: vectors.groups[g.group].operators, generators: g.generators });
        for (const c of g.cases) {
            assert.equal(L.siteSum(c.row, layout, 0), c.u0, `${g.group} siteSum`);
            assert.notEqual(c.u0, c.float32Accumulation);
            const columns = Array.from({ length: layout.dimension }, (_, j) => Float32Array.of(c.row[j]));
            assert.equal(L.siteSumColumns(columns, layout)[0][0], c.u0);
            assert.equal(gates.siteSumArrays(columns, layout)[0][0], c.u0, 'the gates module computes the same column');
            cases++;
        }
    }
    assert.ok(cases >= 6);
});

test('signed site sums: the layout built from each closure has the expected character, label and sums', () => {
    for (const g of vectors.signedSiteSums.groups) {
        const layout = L.makeLayout({ operators: vectors.groups[g.group].operators, generators: g.generators, closure: g.closure });
        assert.deepEqual(Array.from(layout.characters), g.characters, `${g.group} characters`);
        assert.equal(layout.characterStatus[0], 'signed');
        assert.equal(layout.signed[0], 1);
        assert.equal(L.axisLabel(layout, layout.dimension), 'Σ±PC1');
        assert.deepEqual(L.axisKind(layout, layout.dimension), { kind: 'sum', site: null, generator: 0, signed: true });
        for (const c of g.cases) {
            assert.equal(L.siteSum(c.row, layout, 0), c.u0, `${g.group} siteSum`);
            assert.notEqual(c.u0, c.float32Accumulation);
            const columns = Array.from({ length: layout.dimension }, (_, j) => Float32Array.of(c.row[j]));
            assert.equal(L.siteSumColumns(columns, layout)[0][0], c.u0);
            assert.equal(gates.siteSumArrays(columns, layout)[0][0], c.u0);
            for (let w = 0; w < layout.sites; w++)
                assert.equal(L.axisSign(layout, layout.dimension, w), g.characters[w]);
        }
    }
});

test('the sign rule: closureCharacter and makeLayout({closure}) on every characters case', () => {
    const seen = new Set();
    for (const c of vectors.characters.cases) {
        const g = vectors.groups[c.group];
        const layout = L.makeLayout({ operators: g.operators, generators: 1 });
        const { character, status } = L.closureCharacter(layout, c.closure);
        assert.deepEqual(Array.from(character), c.characters, `${c.group} ${c.note}`);
        assert.equal(status, c.status, `${c.group} ${c.note}`);
        const built = L.makeLayout({ operators: g.operators, generators: 1, closure: [c.closure] });
        assert.equal(built.characterStatus[0], c.status);
        assert.deepEqual(Array.from(built.characters), c.characters);
        assert.equal(L.isCharacter(layout, character), true, 'the result is always a character (or all +)');
        seen.add(c.status);
    }
    assert.deepEqual([...seen].sort(), ['invalid', 'none', 'signed', 'trivial']);
    assert.deepEqual([...L.CHARACTER_STATUSES], ['none', 'trivial', 'signed', 'invalid']);
    // A null entry and missing statistics give 'none'.
    const c2layout = L.makeLayout({ operators: vectors.groups.C2.operators, generators: 2, closure: [null, { rank: 1, gram: [1, -0.5] }] });
    assert.deepEqual(c2layout.characterStatus, ['none', 'signed']);
});

test('the fixtures: characters and statuses from their summaries (d4 PC2 signed, c2 PC1 trivial)', () => {
    const expected = {
        d4: { status: ['none', 'signed'], characters: [1, 1, 1, 1, 1, 1, 1, 1, 1, 1, -1, 1, -1, -1, 1, -1] },
        c2: { status: ['trivial', 'none'], characters: [1, 1, 1, 1] }
    };
    for (const f of golden.fixtures) {
        const layout = fixtureLayout(f);
        assert.deepEqual(Array.from(layout.characters), f.characters, f.name);
        assert.deepEqual([...layout.characterStatus], f.characterStatus, f.name);
        assert.deepEqual(Array.from(layout.characters), expected[f.name].characters, f.name);
        assert.deepEqual([...layout.characterStatus], expected[f.name].status, f.name);
        assert.equal(layout.axisCount, f.axes);
        assert.equal(layout.dimension, f.dimension);
    }
});

test('invariant gates are those of the golden cases, and every golden gate is canonical', async () => {
    for (const f of golden.fixtures) {
        const layout = fixtureLayout(f);
        for (const [name, c] of Object.entries(f.cases)) {
            c.selection.gates.forEach((g, i) => {
                assert.equal(L.isInvariantGate(layout, g), c.invariantGates[i], `${f.name} ${name} gate ${i}`);
                assert.equal(L.isCanonicalGate(layout, g), true, `${f.name} ${name} gate ${i}`);
            });
        }
    }
    // With one site nothing is invariant and everything canonical.
    const one = L.singleSiteLayout(3);
    assert.equal(L.isInvariantGate(one, { shape: 'slab', axisX: 2 }), false);
    assert.equal(L.isCanonicalGate(one, { shape: 'rect', axisX: 2, axisY: 1 }), true);
});

test('canonical forms: the whole gate (negated geometry included), the relabelling map and mirrored', async () => {
    let mirroredEntries = 0;
    for (const f of golden.fixtures) {
        const layout = fixtureLayout(f);
        for (const c of f.canonicalization) {
            assert.equal(L.isCanonicalGate(layout, c.gate), false, `${f.name} ${c.gate.id}`);
            const { gate, relabellingMap, mirrored } = L.canonicalizeGate(layout, c.gate);
            assert.deepEqual(gate, c.canonical, `${f.name} ${c.gate.id}`);
            assert.equal(L.isCanonicalGate(layout, gate), true);
            assert.deepEqual(Array.from(relabellingMap), c.relabelling);
            assert.deepEqual(mirrored, c.mirrored);
            if (mirrored.length) mirroredEntries++;
            // Every (particle, relabelling) point of the original is the canonical form's under the map.
            const rows = await embeddingRows(f.folder);
            const before = gates.compileGate(c.gate, layout.axisCount), after = gates.compileGate(gate, layout.axisCount);
            const held = [];
            rows.forEach((row, i) => {
                const u = Array.from({ length: layout.generators }, (_, k) => L.siteSum(row, layout, k));
                const value = (a, w) => a < 0 ? 0 : a < layout.dimension ? row[L.axisColumn(layout, a, w)] : L.axisSign(layout, a, w) * u[a - layout.dimension];
                const hit = (g, w) => gates.contains(g, value(g.axisX, w), value(g.axisY, w));
                const b = [], a = [];
                for (let w = 0; w < layout.sites; w++) {
                    if (hit(before, w)) b.push(relabellingMap[w]);
                    if (hit(after, w)) a.push(w);
                }
                assert.deepEqual(b.sort((x, y) => x - y), a, `${f.name} ${c.gate.id} particle ${i}`);
                if (a.length && !(i % 23 === 7)) held.push(i);
            });
            assert.deepEqual(held, c.particles, `${f.name} ${c.gate.id} particles`);
        }
    }
    assert.equal(mirroredEntries, 2, 'two d4 entries negate a signed axis');
    assert.equal(d4.canonicalization.length, 5);
    assert.equal(c2.canonicalization.length, 3);
});

test('minNormLatent and planeCoefficients on every axis pair; axisFunctional and relabelled axisValue', () => {
    for (const f of [d4, c2]) {
        const layout = fixtureLayout(f);
        const { dimension: D, sites: G, axisCount: A } = layout;
        const z0 = Float64Array.from({ length: D }, (_, j) => Math.sin(1.7 * j + 0.3));
        for (let a = 0; a < A; a++) {
            const { columns, weights } = L.axisFunctional(layout, a);
            let v = 0;
            for (let t = 0; t < columns.length; t++) v += weights[t] * z0[columns[t]];
            assert.ok(Math.abs(v - L.axisValue(layout, z0, a, 0)) <= 1e-12, `${f.name} functional ${a}`);
            for (let w = 0; w < G; w++) {
                const zw = Array.from(L.relabelIndex(layout, w), j => z0[j]);
                assert.ok(Math.abs(L.axisValue(layout, zw, a, 0) - L.axisValue(layout, z0, a, w)) <= 1e-12, `${f.name} axis ${a} w ${w}`);
            }
            for (let b = 0; b < A; b++) {
                if (a === b) continue;
                const { cx, cy } = L.planeCoefficients(layout, a, b);
                for (const [x, y] of [[0.37, -1.21], [-2.5, 0.4]]) {
                    const z = L.minNormLatent(layout, [{ axis: a, value: x }, { axis: b, value: y }]);
                    assert.ok(z.every((v, j) => Math.abs(v - (x * cx[j] + y * cy[j])) <= 1e-15), `${f.name} plane ${a},${b}`);
                    assert.ok(Math.abs(L.axisValue(layout, z, a, 0) - x) <= 1e-12, `${f.name} shown X ${a},${b}`);
                    assert.ok(Math.abs(L.axisValue(layout, z, b, 0) - y) <= 1e-12, `${f.name} shown Y ${a},${b}`);
                }
            }
            const { cx, cy } = L.planeCoefficients(layout, a, null);
            assert.ok(cy.every(v => v === 0));
            assert.ok(Math.abs(L.axisValue(layout, cx, a, 0) - 1) <= 1e-12);
        }
        // Decision D: on d4 (s1PC1, Σ±PC2) the hover latent is z[0] = x, z[g·2 + 1] = χ(g)·y/√8.
        if (f.name === 'd4') {
            const z = L.minNormLatent(layout, [{ axis: 0, value: 0.6 }, { axis: 17, value: -1.2 }]);
            for (let g = 0; g < 8; g++) {
                assert.equal(z[2 * g], g === 0 ? 0.6 : 0);
                assert.ok(Math.abs(z[2 * g + 1] - layout.characters[8 + g] * -1.2 / Math.sqrt(8)) < 1e-15);
            }
        }
    }
});

test('symmetric shares, informative axes and the generators whose sites move as one', () => {
    const share = (f, k) => L.symmetricShare(closureOf(summaries[f.name])[k]);
    assert.ok(Math.abs(share(d4, 0) - 0.106) < 5e-4, `d4 PC1 ${share(d4, 0)}`);
    assert.ok(Math.abs(share(d4, 1)) < 5e-4, `d4 PC2 ${share(d4, 1)}`);
    assert.ok(Math.abs(share(c2, 0) - 1) < 5e-4, `c2 PC1 ${share(c2, 0)}`);
    assert.ok(Math.abs(share(c2, 1) - 0.491) < 5e-4, `c2 PC2 ${share(c2, 1)}`);
    assert.equal(L.symmetricShare(null), null);
    assert.equal(L.symmetricShare({ rank: 1, gram: [1, NaN] }), null);
    const ld4 = fixtureLayout(d4), lc2 = fixtureLayout(c2);
    assert.deepEqual([0, 1].map(k => L.informativeAxis(ld4, k)), [0, 17]);
    assert.deepEqual([0, 1].map(k => L.sitesMoveAsOne(ld4, k)), [false, true]);
    assert.deepEqual([0, 1].map(k => L.informativeAxis(lc2, k)), [4, 1]);
    assert.deepEqual([0, 1].map(k => L.sitesMoveAsOne(lc2, k)), [true, false]);
    // One site: never a sum axis.
    const one = L.singleSiteLayout(2, 'copies');
    assert.deepEqual([L.informativeAxis(one, 1), L.sitesMoveAsOne(one, 1), one.axisCount], [1, false, 2]);
});

test('labels, character sites, site lists and the signed sum tooltip', () => {
    const layout = fixtureLayout(d4);
    assert.deepEqual([0, 1, 2, 15, 16, 17].map(a => L.axisLabel(layout, a)), ['s1PC1', 's1PC2', 's2PC1', 's8PC2', 'ΣPC1', 'Σ±PC2']);
    assert.deepEqual(L.characterSites(layout, 1), { plus: [1, 2, 4, 7], minus: [3, 5, 6, 8] });
    assert.equal(L.axisTooltip(layout, 17),
        'Site sum signed by PC2\'s symmetry character: + at sites 1, 2, 4, 7, − at sites 3, 5, 6, 8; for a generator whose sites move oppositely this is the informative coordinate');
    assert.equal(L.axisTooltip(layout, 16), null);
    assert.equal(L.axisTooltip(layout, 3), null);
    assert.equal(L.siteList([1, 2, 3, 4, 7, 9, 10]), '1–4, 7, 9, 10');
    assert.equal(L.siteList([2, 3, 4]), '2–4');
    assert.equal(L.siteList([]), '');
    assert.deepEqual([0, 1, 2].map(a => L.axisLabel(L.singleSiteLayout(3), a)), ['PC1', 'PC2', 'PC3']);
    const lc2 = fixtureLayout(c2);
    assert.deepEqual([4, 5].map(a => L.axisLabel(lc2, a)), ['ΣPC1', 'ΣPC2']);
    assert.equal(L.axisColumn(lc2, 4, 1), -1);
    assert.equal(L.axisColumn(lc2, 2, 1), 0, 's2PC1 under relabelling 1 reads site 1');
});

test('symmetrize is the group average of each generator', () => {
    const layout = fixtureLayout(c2);
    assert.deepEqual(Array.from(L.symmetrize([1, 2, 3, 6], layout)), [2, 4, 2, 4]);
});

test('makeLayout and the axis helpers refuse what is not a layout', () => {
    const ops = vectors.groups.D4.operators;
    assert.throws(() => L.makeLayout({ operators: ops, generators: 0 }), /generators must be a positive integer/);
    assert.throws(() => L.makeLayout({ operators: ops, generators: 1.5 }), /generators/);
    assert.throws(() => L.makeLayout({ format: 'tiles', generators: 1 }), /unknown format/);
    assert.throws(() => L.makeLayout({ operators: [ops[1], ops[0]], generators: 1 }), /first operator must be the identity/);
    assert.throws(() => L.makeLayout({ operators: ops.slice(0, 3), generators: 1 }), /not a group/);
    assert.throws(() => L.makeLayout({ operators: [ops[0], ops[0]], generators: 1 }), /coincide/);
    assert.throws(() => L.makeLayout({ operators: [[1, 0, 0], [0, 1, 0]], generators: 1 }), /3×3/);
    assert.throws(() => L.makeLayout({ operators: [1, 0, 0, 0, 1, 0, 0, 0], generators: 1 }), /9 values/);
    assert.throws(() => L.makeLayout({ operators: ops, generators: 2, closure: [{ rank: 1, gram: [1] }] }), /must list 2 generators/);
    const layout = L.makeLayout({ operators: ops, generators: 2 });
    assert.throws(() => L.relabelIndex(layout, 8), /out of range/);
    assert.throws(() => L.axisKind(layout, 18), /out of range/);
    assert.throws(() => L.axisKind(layout, -1), /out of range/);
    // Copy-format and plain layouts have one site whatever operators are given.
    assert.equal(L.makeLayout({ format: 'copies', operators: ops, generators: 3 }).sites, 1);
    assert.equal(L.isSignedPermutation([[0, 1, 0], [-1, 0, 0], [0, 0, 1]]), true);
    assert.equal(L.isSignedPermutation([[0.5, 0.866, 0], [-0.866, 0.5, 0], [0, 0, 1]]), false);
});
