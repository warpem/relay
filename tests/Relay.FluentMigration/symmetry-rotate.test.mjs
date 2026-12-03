// Symmetry rotation of maps (symmetry-rotate.js) against closure-vectors.json: exact gathers bit for bit (their sources
// were checked against Beam's Closure.rotate), composition, trilinear with zero outside the box, and S(z).
// node --test tests/Relay.FluentMigration/symmetry-rotate.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const root = new URL('../../', import.meta.url);
const moduleUrls = new Map();
// Load a wwwroot module with its relative imports inlined (data: modules cannot resolve them).
async function moduleUrl(path) {
    if (moduleUrls.has(path)) return moduleUrls.get(path);
    let source = await readFile(new URL(path, root), 'utf8');
    const dir = path.slice(0, path.lastIndexOf('/') + 1);
    for (const [, spec] of source.matchAll(/from\s+'(\.\/[^']+)'/g))
        source = source.replaceAll(`'${spec}'`, JSON.stringify(await moduleUrl(dir + spec.slice(2))));
    const url = `data:text/javascript;base64,${Buffer.from(source).toString('base64')}`;
    moduleUrls.set(path, url);
    return url;
}
const load = async (name) => import(await moduleUrl(`Refund/wwwroot/js/${name}`));
const rot = await load('symmetry-rotate.js');
const layoutModule = await load('pca3d-layout.js');

const vectors = JSON.parse(await readFile(new URL('Refund.Tests/TestData/pca3d/closure-vectors.json', root), 'utf8'));
const { groups, rotation } = vectors;
const box6 = rotation.box6;
const N6 = 6;

function bitwiseEqual(actual, expected, label) {
    assert.equal(actual.length, expected.length, `${label}: length`);
    for (let i = 0; i < expected.length; i++)
        if (!Object.is(actual[i], expected[i])) assert.fail(`${label}: voxel ${i} is ${actual[i]}, expected ${expected[i]}`);
}
function maxAbsDiff(a, b) {
    let d = 0;
    for (let i = 0; i < a.length; i++) d = Math.max(d, Math.abs(a[i] - b[i]));
    return d;
}
const gathered = (source, Type = Float64Array) => Type.from(source, (s) => box6[s]);

test('box6 holds 216 distinct float32 values, so a gather source identifies every voxel', () => {
    assert.equal(box6.length, 216);
    assert.equal(new Set(box6).size, 216);
    assert.ok(box6.every((v) => Math.fround(v) === v));
});

test('exact operators are voxel permutations equal to Beam bit for bit (D4 w 1, 5; O w 7, 13)', () => {
    assert.equal(rotation.exact.length, 4);
    for (const { group, w, source } of rotation.exact) {
        const h = groups[group].operators[w];
        const plan = rot.prepareOperator(h, N6);
        assert.equal(plan.kind, 'permutation', `${group} w ${w}`);
        for (const Type of [Float32Array, Float64Array]) {
            const out = rot.rotateVolume(Type.from(box6), N6, h);
            assert.ok(out instanceof Type);
            bitwiseEqual(out, gathered(source, Type), `${group} w ${w} ${Type.name}`);
            // A prepared plan gives the same result, and out is cleared first
            const reused = rot.rotateVolume(Type.from(box6), N6, plan, { out: new Type(216).fill(7) });
            bitwiseEqual(reused, gathered(source, Type), `${group} w ${w} plan`);
        }
    }
});

test('an exact rotation copies values, signed zeros included (as Beam\'s gather does)', () => {
    const v = Float32Array.from(box6);
    v[0] = -0;
    v[7] = 0;
    for (const { group, w, source } of rotation.exact) {
        const out = rot.rotateVolume(v, N6, groups[group].operators[w]);
        source.forEach((s, i) => assert.ok(Object.is(out[i], v[s]), `${group} w ${w} voxel ${i}`));
    }
    assert.ok(Object.is(rot.rotateVolume(v, N6, groups.C1.operators[0])[0], -0), 'identity');
});

test('composition: h_w·(h_g·V) = (h_g h_w)·V exactly (O 7∘13, every D4 pair, 20 O pairs)', () => {
    const { group, g, w, gw, source } = rotation.composition;
    const O = groups[group];
    assert.equal(O.table[g][w], gw);
    const V = Float64Array.from(box6);
    const twice = rot.rotateVolume(rot.rotateVolume(V, N6, O.operators[g]), N6, O.operators[w]);
    bitwiseEqual(twice, gathered(source), 'O 7 then 13');
    bitwiseEqual(rot.rotateVolume(V, N6, O.operators[gw]), gathered(source), 'O 23');

    const check = (name, a, b) => {
        const grp = groups[name];
        const left = rot.rotateVolume(rot.rotateVolume(V, N6, grp.operators[a]), N6, grp.operators[b]);
        const right = rot.rotateVolume(V, N6, grp.operators[grp.table[a][b]]);
        bitwiseEqual(left, right, `${name} ${a}∘${b}`);
        return left;
    };
    const D4 = groups.D4;
    let wrongOrder = 0;
    for (let a = 0; a < D4.sites; a++) for (let b = 0; b < D4.sites; b++) {
        const left = check('D4', a, b);
        // The forward order (h_w h_g) is wrong on this non-abelian group
        if (D4.table[a][b] !== D4.table[b][a] && maxAbsDiff(left, rot.rotateVolume(V, N6, D4.operators[D4.table[b][a]])) > 0.1)
            wrongOrder++;
    }
    assert.ok(wrongOrder > 0, 'D4 tells the composition orders apart');
    let state = 12345;
    const next = () => (state = (state * 1103515245 + 12345) % 2147483648) % 24;
    for (let i = 0; i < 20; i++) check('O', next(), next());
});

test('every operator of the exact groups is exact, and mixed groups keep their signed permutations exact', () => {
    for (const name of ['C1', 'C2', 'C4', 'D2', 'D4', 'O']) {
        const plans = rot.prepareOperators(groups[name].operators, 8);
        assert.ok(plans.every((p) => p.kind !== 'trilinear'), name);
        assert.equal(plans[0].kind, 'identity', name);
    }
    for (const { group, exactOperators } of rotation.trilinear) {
        const plans = rot.prepareOperators(groups[group].operators, 8);
        const exact = plans.flatMap((p, i) => (p.kind === 'trilinear' ? [] : [i]));
        assert.deepEqual(exact, exactOperators, group);
        assert.deepEqual(exact, groups[group].exact.flatMap((e, i) => (e ? [i] : [])), group);
    }
    for (const name of Object.keys(groups)) {
        const layout = layoutModule.makeLayout({ format: 'closure', operators: groups[name].operators, generators: 1 });
        const plans = rot.prepareOperators(groups[name].operators, 4);
        assert.deepEqual(Array.from(layout.exact), plans.map((p) => (p.kind === 'trilinear' ? 0 : 1)), name);
    }
});

test('trilinear rotations read zero outside the box (C3, D3 mixed, T) to 1e-12', () => {
    assert.equal(rotation.trilinear.length, 3);
    for (const { group, w, rotated } of rotation.trilinear) {
        const h = groups[group].operators[w];
        assert.equal(rot.prepareOperator(h, N6).kind, 'trilinear');
        assert.equal(rot.prepareOperator(h, N6).periodic, false, 'zero fill is the default');
        const out = rot.rotateVolume(Float64Array.from(box6), N6, h);
        assert.ok(maxAbsDiff(out, rotated) <= 1e-12, `${group} w ${w}: ${maxAbsDiff(out, rotated)}`);
        // float32 input and output stay within float32 rounding of the float64 result
        const out32 = rot.rotateVolume(Float32Array.from(box6), N6, h);
        assert.ok(maxAbsDiff(out32, rotated) <= 1e-6, `${group} w ${w} float32`);
        // The periodic variant (the spec's indices modulo N) differs at the box faces
        const periodic = rot.rotateVolume(Float64Array.from(box6), N6, h, { periodic: true });
        assert.ok(maxAbsDiff(periodic, rotated) > 1e-3, `${group} w ${w} periodic differs`);
    }
});

test('trilinear rotation of a constant box: corner 0, centre 1, 56 zeros and 344 ones (C3, 8³)', () => {
    const { group, w, box, corner, centre, zeroVoxels, oneVoxels } = rotation.trilinearConstant;
    const out = rot.rotateVolume(new Float64Array(box ** 3).fill(1), box, groups[group].operators[w]);
    assert.equal(out[0], corner);
    assert.equal(out[(4 * box + 4) * box + 4], centre);
    assert.equal(out.filter((v) => v === 0).length, zeroVoxels);
    assert.equal(out.filter((v) => Math.abs(v - 1) < 1e-12).length, oneVoxels);
    // Forced trilinear on an exact operator equals the exact gather where no read leaves the box
    const C4 = groups.C4.operators[1];
    const exact = rot.rotateVolume(Float64Array.from(box6), N6, C4);
    const forced = rot.rotateVolume(Float64Array.from(box6), N6, C4, { interpolation: 'trilinear', periodic: true });
    bitwiseEqual(forced, exact, 'C4 forced trilinear, periodic');
});

test('structure S(z) = m + Σ_g h_g·(Σ_k z[gK+k] V_k) (D4, K 2) to 1e-12, and h_w·S(z[p_w]) = S(z)', () => {
    const s = rotation.structure;
    const D4 = groups[s.group];
    const mean = Float64Array.from(s.mean);
    const components = s.components.map((c) => Float64Array.from(c));
    const out = rot.composeStructure(mean, components, N6, D4.operators, s.z, { out: new Float64Array(216) });
    assert.ok(maxAbsDiff(out, s.S) <= 1e-12, `S: ${maxAbsDiff(out, s.S)}`);
    // Prepared plans and a scratch buffer give the same map
    const plans = rot.prepareOperators(D4.operators, N6);
    const again = rot.composeStructure(mean, components, N6, plans, s.z, { out: new Float64Array(216), scratch: new Float64Array(216) });
    bitwiseEqual(again, out, 'plans');
    // The relabel identity, for every w
    const layout = layoutModule.makeLayout({ format: 'closure', operators: D4.operators, generators: s.generators });
    for (let w = 0; w < D4.sites; w++) {
        const p = layoutModule.relabelIndex(layout, w);
        const zw = Array.from(p, (j) => s.z[j]);
        const relabelled = rot.rotateVolume(rot.composeStructure(mean, components, N6, plans, zw, { out: new Float64Array(216) }), N6, D4.operators[w]);
        assert.ok(maxAbsDiff(relabelled, s.S) <= 1e-12, `w ${w}`);
    }
    // Linear in z: addSites(dz) moves S(z) to S(z + dz)
    const dz = s.z.map((v, j) => (j % 3 === 0 ? 0.25 * v : 0));
    const moved = rot.addSites(Float64Array.from(out), components, plans, dz);
    const direct = rot.composeStructure(mean, components, N6, plans, s.z.map((v, j) => v + dz[j]), { out: new Float64Array(216) });
    assert.ok(maxAbsDiff(moved, direct) <= 1e-12);
    // float32 maps compose within float32 rounding
    const out32 = rot.composeStructure(Float32Array.from(s.mean), s.components.map((c) => Float32Array.from(c)), N6, plans, s.z);
    assert.ok(out32 instanceof Float32Array);
    assert.ok(maxAbsDiff(out32, s.S) <= 1e-5 * Math.max(...s.S.map(Math.abs)));
});

test('two work maps (pairs of sites per sweep) give the same structure bit for bit as one', () => {
    let state = 99;
    const r = () => ((state = (state * 1664525 + 1013904223) >>> 0) / 4294967296) * 2 - 1;
    const n = 7, size = n ** 3;
    for (const name of ['D4', 'O', 'D3']) {
        const ops = groups[name].operators, G = ops.length;
        const plans = rot.prepareOperators(ops, n);
        for (const K of [1, 2, 3, 4, 5, 6, 8, 9]) {
            const mean = Float32Array.from({ length: size }, r);
            const maps = Array.from({ length: K }, () => Float32Array.from({ length: size }, r));
            // Full latents, latents with zero sites, and sites whose nonzero generators differ (not paired)
            const patterns = [
                Array.from({ length: G * K }, r),
                Array.from({ length: G * K }, (_, j) => (Math.floor(j / K) % 3 === 1 ? 0 : r())),
                Array.from({ length: G * K }, (_, j) => ((j * 7) % 5 === 0 ? 0 : r()))
            ];
            for (const z of patterns) {
                const one = rot.composeStructure(mean, maps, n, plans, z, { scratch: new Float32Array(size) });
                const two = rot.composeStructure(mean, maps, n, plans, z, { scratch: [new Float32Array(size), new Float32Array(size)] });
                bitwiseEqual(two, one, `${name} K ${K}`);
                const one64 = rot.composeStructure(mean, maps, n, plans, z, { out: new Float64Array(size) });
                const two64 = rot.composeStructure(mean, maps, n, plans, z, { out: new Float64Array(size), scratch: [null, null] });
                bitwiseEqual(two64, one64, `${name} K ${K} float64`);
            }
        }
    }
});

test('inputs are checked: box size, map sizes, latent length, aliasing, finite operators', () => {
    const I = [[1, 0, 0], [0, 1, 0], [0, 0, 1]];
    assert.throws(() => rot.prepareOperator(I, 0), /positive integer/);
    assert.throws(() => rot.prepareOperator([[NaN, 0, 0], [0, 1, 0], [0, 0, 1]], 4), /finite/);
    const plan = rot.prepareOperator([[0, 1, 0], [-1, 0, 0], [0, 0, 1]], 4);
    const v = new Float32Array(64);
    assert.throws(() => rot.gatherAdd(v, v, plan), /alias/);
    assert.throws(() => rot.gatherAdd(new Float32Array(63), v, plan), /N\^3/);
    assert.throws(() => rot.addSites(new Float32Array(64), [v], [plan, plan], [1]), /expected G\*K = 2/);
    assert.throws(() => rot.composeStructure(new Float32Array(27), [new Float32Array(27)], 4, [I], [1]), /N\^3/);
    assert.equal(rot.isSignedPermutation([[0, -1, 0], [1, 0, 0], [0, 0, 1]]), true);
    assert.equal(rot.isSignedPermutation([[0.5, -0.8660254, 0], [0.8660254, 0.5, 0], [0, 0, 1]]), false);
    assert.equal(rot.PERMUTATION_TOLERANCE, layoutModule.PERMUTATION_TOLERANCE);
});
