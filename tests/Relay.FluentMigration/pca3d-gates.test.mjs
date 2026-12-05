import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { performance } from 'node:perf_hooks';

const source = await readFile(new URL('../../Refund/wwwroot/js/pca3d-gates.js', import.meta.url), 'utf8');
const gates = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const { compileGate, compileSelection, contains, classifyRow, evaluateSelection, latentColumns } = gates;

// The fixture shared with Refund.Tests/Utils/Pca3DGatesTests.cs; see make_gates_golden.py next to it.
const fixture = JSON.parse(await readFile(new URL('../../Refund.Tests/TestData/pca3d/gates-golden.json', import.meta.url), 'utf8'));
const decode = v => v === 'NaN' ? NaN : v === 'Infinity' ? Infinity : v === '-Infinity' ? -Infinity : v;
const K = fixture.componentCount;
const rows = fixture.rows;
const rowCount = rows.latents.length;
const latents64 = Array.from({ length: K }, (_, k) => Float64Array.from(rows.latents, row => decode(row[k])));
const amplitude64 = Float64Array.from(rows.amplitude, decode);
const columns64 = {
    latents: latents64,
    amplitude: amplitude64,
    half: Int32Array.from(rows.half),
    valid: Uint8Array.from(rows.valid, v => v ? 1 : 0),
    copy: Int32Array.from(rows.copy)
};

function rng(seed) {
    let s = seed >>> 0;
    return () => (s = (Math.imul(s, 1664525) + 1013904223) >>> 0) / 4294967296;
}

test('fixture covers every rule it is meant to pin', () => {
    assert.ok(rowCount > 1000);
    assert.ok(fixture.cases.length >= 10);
    assert.ok(rows.copy.some(c => c > 0) && rows.valid.some(v => !v));
    assert.ok(rows.latents.flat().includes('NaN'));
});

for (const kase of fixture.cases) {
    test(`golden case ${kase.name}: classes and counts`, () => {
        const compiled = compileSelection(kase.selection, K);
        for (const [label, columns] of [
            ['float64 columns', columns64],
            ['float32 columns', { ...columns64, latents: latents64.map(c => Float32Array.from(c)), amplitude: Float32Array.from(amplitude64) }]
        ]) {
            const { classes, counts, countsByPoses } = evaluateSelection(compiled, columns, { rawCounts: true });
            const mismatch = kase.classes.findIndex((c, i) => classes[i] !== c);
            assert.equal(mismatch, -1, `${label}: row ${mismatch} has class ${classes[mismatch]}, expected ${kase.classes[mismatch]}`);
            // Round 2's counts unchanged, plus the round-3 fields, which equal their row counts with one site.
            const { unionParticles, perGateParticles, unionParticlesByHalf, ...r2 } = counts;
            assert.deepEqual(r2, kase.counts, label);
            assert.equal(unionParticles, kase.counts.union);
            assert.deepEqual(perGateParticles, kase.counts.perGate);
            assert.deepEqual(unionParticlesByHalf, kase.counts.unionByHalf);
            assert.deepEqual(countsByPoses.original, countsByPoses.repose, 'one site: both pose modes agree');
        }
    });

    test(`golden case ${kase.name}: row-by-row classification`, () => {
        const compiled = compileSelection(kase.selection, K);
        for (let i = 0; i < rowCount; i++) {
            const row = rows.latents[i].map(decode);
            const c = classifyRow(compiled, row, decode(rows.amplitude[i]), rows.half[i], rows.valid[i], rows.copy[i]);
            assert.equal(c, kase.classes[i], `row ${i}`);
        }
    });
}

for (const bad of fixture.invalid) {
    test(`invalid selection ${bad.name} is refused`, () => {
        assert.throws(() => compileSelection(bad.selection, K), /pca3d selection/);
    });
}

test('latents are rounded to float32 before comparing', () => {
    const rect = compileGate({ shape: 'rect', axisX: 0, axisY: 1, rect: { x0: 0.1, x1: 0.30000001, y0: 0, y1: 1 } });
    assert.equal(contains(rect, 0.1, 0.5), true, 'fround(0.1) > 0.1');
    assert.equal(contains(rect, 0.0999999999, 0.5), true, 'rounds up to fround(0.1)');
    assert.equal(contains(rect, 0.30000000999, 0.5), false, 'rounds up past x1');
    assert.equal(contains(rect, 0.3, 1), false, 'y1 excluded');
    const slab = { shape: 'slab', axisX: 2, slab: { lo: -0.25, hi: 0.75 } };
    assert.equal(contains(slab, -0.25000001), true);
    assert.equal(contains(slab, 0.75), false);
});

test('non-finite latents are never members, inverted or not', () => {
    for (const gate of [
        { shape: 'rect', axisX: 0, axisY: 1, rect: { x0: -1, x1: 1, y0: -1, y1: 1 }, invert: true },
        { shape: 'slab', axisX: 0, slab: { lo: -1, hi: 1 }, invert: true },
        { shape: 'polygon', axisX: 0, axisY: 1, points: [[0, 0], [1, 0], [0, 1]], invert: true }
    ]) {
        for (const v of [NaN, Infinity, -Infinity, 3.5e38]) {
            assert.equal(contains(gate, v, 0), false, `${gate.shape} x=${v}`);
            if (gate.shape !== 'slab') assert.equal(contains(gate, 0, v), false, `${gate.shape} y=${v}`);
        }
        assert.equal(contains(gate, 5, 5), true, `${gate.shape} inverted contains a far point`);
    }
});

test('half-open polygon edges: bottom and left edges inside, top and right outside', () => {
    const square = { shape: 'polygon', axisX: 0, axisY: 1, points: [[0, 0], [2, 0], [2, 2], [0, 2]] };
    assert.equal(contains(square, 1, 0), true);
    assert.equal(contains(square, 0, 1), true);
    assert.equal(contains(square, 1, 2), false);
    assert.equal(contains(square, 2, 1), false);
    assert.equal(contains(square, 0, 0), true);
    assert.equal(contains(square, 2, 2), false);
});

// Straightforward reference: every edge, no bucket, no prefilter.
function brute(points, x, y) {
    let inside = false;
    for (let k = 0; k < points.length; k++) {
        const [xi, yi] = points[k], [xj, yj] = points[(k + 1) % points.length];
        if ((yi > y) !== (yj > y) && x < xi + (y - yi) * (xj - xi) / (yj - yi)) inside = !inside;
    }
    return inside;
}

test('edge table and bounding-box prefilter never change a polygon result', () => {
    const r = rng(12345);
    let checked = 0, members = 0;
    for (let trial = 0; trial < 120; trial++) {
        const n = 3 + Math.floor(r() * 254);
        const scale = [1e-30, 1e-6, 1, 1e3, 1e28][trial % 5];
        const cx = (r() - 0.5) * scale, cy = (r() - 0.5) * scale;
        const points = [];
        for (let k = 0; k < n; k++) {
            if (trial % 3 === 0) {
                points.push([cx + (r() - 0.5) * scale, cy + (r() - 0.5) * scale]); // self-intersecting
            } else {
                const a = 2 * Math.PI * k / n, rad = scale * (0.2 + 0.3 * r());
                points.push([cx + rad * Math.cos(a), cy + rad * Math.sin(a)]);
            }
        }
        if (trial % 7 === 0) points[1][1] = points[0][1]; // a horizontal edge
        if (trial % 11 === 0) points[2] = [...points[1]]; // a repeated vertex
        if (trial % 13 === 0) points[1][1] = points[0][1] + 1e-120 * scale; // disables the x prefilter
        const gate = compileGate({ shape: 'polygon', axisX: 0, axisY: 1, points });
        const xs = points.map(p => p[0]), ys = points.map(p => p[1]);
        const xMin = Math.min(...xs), xMax = Math.max(...xs), yMin = Math.min(...ys), yMax = Math.max(...ys);
        const probe = (x, y) => {
            const fx = Math.fround(x), fy = Math.fround(y);
            const expected = Number.isFinite(fx) && Number.isFinite(fy) && brute(points, fx, fy);
            assert.equal(contains(gate, fx, fy), expected, `trial ${trial} point (${fx}, ${fy})`);
            checked++;
            members += expected ? 1 : 0;
        };
        for (let s = 0; s < 400; s++) {
            const k = Math.floor(r() * n), [xi, yi] = points[k], [xj, yj] = points[(k + 1) % n], t = r();
            probe(xi + t * (xj - xi), yi + t * (yj - yi)); // on an edge, then rounded
            probe(xi, yi); // on a vertex
            probe(xMin + r() * (xMax - xMin), yMin + r() * (yMax - yMin));
            probe(xMin - (xMax - xMin) * 1e-12 * r(), yMin + r() * (yMax - yMin)); // just left of the box
            probe(xMax + (xMax - xMin) * 1e-12 * r(), yMin + r() * (yMax - yMin)); // just right of it
            probe(xMin + r() * (xMax - xMin), s % 2 ? yMin : yMax);
        }
    }
    assert.ok(checked > 250000 && members > 1000, `${checked} points checked, ${members} inside`);
});

test('BigInt copy and half columns are accepted', () => {
    const latents = [Float32Array.from([0.5, 0.5, 0.5]), Float32Array.from([0.5, 0.5, 0.5])];
    const selection = { gates: [{ shape: 'rect', axisX: 0, axisY: 1, rect: { x0: 0, x1: 1, y0: 0, y1: 1 } }], filters: { halves: [1] } };
    const { classes, counts } = evaluateSelection(selection, {
        latents, valid: Uint8Array.from([1, 1, 1]), copy: BigInt64Array.from([0n, 1n, 0n]), half: BigInt64Array.from([1n, 1n, 0n])
    });
    assert.deepEqual(Array.from(classes), [1, 0, 0]);
    assert.equal(counts.eligible, 1);
    assert.deepEqual(counts.unionByHalf, [0, 1]);
});

test('BigInt copy and half values agree between the per-row and the column paths, and never wrap', () => {
    const selection = compileSelection({ gates: [{ shape: 'rect', axisX: 0, axisY: 1, rect: { x0: 0, x1: 1, y0: 0, y1: 1 } }], filters: { halves: [1] } }, 2);
    assert.equal(gates.isEligible(selection, 1, 1n, true, 0n), true);
    assert.equal(gates.isEligible(selection, 1, 1, true, 0), true);
    assert.equal(gates.isEligible(selection, 1, 1n, true, 1n), false);
    assert.equal(gates.isEligible(selection, 1, 0n, true, 0n), false);
    assert.equal(classifyRow(selection, [0.5, 0.5], 1, 1n, true, 0n), 1);
    // 2^32 is not copy 0, and 2^32 + 1 is not half 1, however a column is converted.
    const big = 2n ** 32n;
    const { eligible } = evaluateSelection(selection, {
        latents: [Float32Array.from([0.5, 0.5, 0.5]), Float32Array.from([0.5, 0.5, 0.5])], valid: Uint8Array.from([1, 1, 1]),
        copy: BigInt64Array.from([0n, big, 0n]), half: BigInt64Array.from([1n, 1n, big + 1n])
    });
    assert.deepEqual(Array.from(eligible), [1, 0, 0]);
    for (let i = 0; i < 3; i++)
        assert.equal(gates.isEligible(selection, 1, [1n, 1n, big + 1n][i], true, [0n, big, 0n][i]), eligible[i] === 1, `row ${i}`);
});

test('compiled gates and selections keep a frozen copy of their source', () => {
    const rect = { shape: 'rect', axisX: 0, axisY: 1, rect: { x0: 1, x1: 2, y0: 0, y1: 1 }, name: 'A' };
    const polygon = { shape: 'polygon', axisX: 0, axisY: 1, points: [[0, 0], [4, 0], [0, 4]] };
    const gate = compileGate(rect, 2);
    const selection = compileSelection({ gates: [rect, compileGate(polygon, 2)], filters: { halves: [0] } }, 2);
    rect.rect.x1 = 5;
    rect.name = 'B';
    polygon.points[1][0] = 40;
    assert.equal(gate.x1, 2);
    assert.deepEqual(gate.source, { shape: 'rect', axisX: 0, axisY: 1, rect: { x0: 1, x1: 2, y0: 0, y1: 1 }, name: 'A' });
    assert.ok(Object.isFrozen(gate.source) && Object.isFrozen(gate.source.rect));
    // What an export would send selects what the counts showed.
    assert.deepEqual(JSON.parse(JSON.stringify(selection.source)), {
        gates: [
            { shape: 'rect', axisX: 0, axisY: 1, rect: { x0: 1, x1: 2, y0: 0, y1: 1 }, name: 'A' },
            { shape: 'polygon', axisX: 0, axisY: 1, points: [[0, 0], [4, 0], [0, 4]] }
        ],
        filters: { halves: [0] }
    });
    assert.ok(Object.isFrozen(selection.source.gates[1].points[1]));
    assert.equal(contains(selection.gates[1], 5, 0.5), false);
    assert.equal(classifyRow(compileSelection(selection.source, 2), [1.5, 0.5], 1, 0, true, 0), 1);
});

test('a zigzag polygon keeps a small edge table and exact results', () => {
    // 256 vertices alternating between the bottom and the top: each edge spans the whole y range,
    // which would list all 256 edges in each of 256 buckets.
    const points = Array.from({ length: 256 }, (_, k) => [k * 0.5 + (k % 2 ? 0.25 : 0), k % 2 ? 7 : -3]);
    const gate = compileGate({ shape: 'polygon', axisX: 0, axisY: 1, points }, 2);
    const entries = gate.start[gate.buckets];
    assert.ok(entries >= 256 && entries <= 4096, `${entries} edge table entries in ${gate.buckets} buckets`);
    const r = rng(7);
    let members = 0;
    for (let s = 0; s < 20000; s++) {
        const x = Math.fround(-1 + r() * 130), y = Math.fround(-4 + r() * 12);
        const expected = brute(points, x, y);
        assert.equal(contains(gate, x, y), expected, `point (${x}, ${y})`);
        members += expected ? 1 : 0;
    }
    assert.ok(members > 1000 && members < 19000, `${members} inside`);
    // An ordinary polygon keeps its full bucket count.
    const circle = Array.from({ length: 256 }, (_, k) => [Math.cos(2 * Math.PI * k / 256), Math.sin(2 * Math.PI * k / 256)]);
    assert.equal(compileGate({ shape: 'polygon', axisX: 0, axisY: 1, points: circle }).buckets, 256);
});

test('latentColumns splits a row-major embedding with float32 rounding', () => {
    const columns = latentColumns(Float64Array.from([0.1, 1, 0.2, 2, 0.3, 3]), 3, 2);
    assert.deepEqual(Array.from(columns[0]), [0.1, 0.2, 0.3].map(Math.fround));
    assert.deepEqual(Array.from(columns[1]), [1, 2, 3]);
});

test('latentColumns and firstCopyRows keep one row per particle under interleaved symmetry copies', () => {
    // Rows as beam writes them: row = particle * 3 + copy.
    const copy = BigInt64Array.from({ length: 12 }, (_, r) => BigInt(r % 3));
    const keep = gates.firstCopyRows(copy);
    assert.deepEqual(Array.from(keep), Array.from({ length: 12 }, (_, r) => (r % 3 === 0 ? 1 : 0)));
    const embedding = Float64Array.from({ length: 24 }, (_, i) => 10 * Math.floor(i / 2) + (i % 2));
    const columns = latentColumns(embedding, 12, 2, keep);
    assert.deepEqual(Array.from(columns[0]), [0, 30, 60, 90]);
    assert.deepEqual(Array.from(columns[1]), [1, 31, 61, 91]);
    assert.deepEqual(Array.from(gates.firstCopyRows(null, 3)), [1, 1, 1]);
    assert.deepEqual(Array.from(gates.firstCopyRows(Int32Array.from([0, 1, 0]))), [1, 0, 1]);
    assert.throws(() => latentColumns(embedding, 12, 2, keep.subarray(0, 5)), /keep needs an entry per row/);
});

test('a 128-vertex polygon on 2M rows evaluates quickly', t => {
    const n = 2_000_000, r = rng(7);
    const gauss = () => Math.sqrt(-2 * Math.log(r() + 1e-12)) * Math.cos(2 * Math.PI * r());
    const x = new Float32Array(n), y = new Float32Array(n), valid = new Uint8Array(n).fill(1);
    const half = new Int8Array(n), copy = new Uint8Array(n);
    for (let i = 0; i < n; i++) {
        x[i] = gauss();
        y[i] = gauss();
        half[i] = i & 1;
    }
    const points = Array.from({ length: 128 }, (_, k) => {
        const a = 2 * Math.PI * k / 128, rad = 1.2 + 0.4 * Math.sin(5 * a);
        return [rad * Math.cos(a), rad * Math.sin(a)];
    });
    const selection = compileSelection({ gates: [{ shape: 'polygon', axisX: 0, axisY: 1, points }] }, 2);
    const columns = { latents: [x, y], valid, half, copy };
    const opts = { classes: new Uint8Array(n), eligible: new Uint8Array(n) };
    let best = Infinity, union = 0;
    for (let run = 0; run < 6; run++) {
        const t0 = performance.now();
        union = evaluateSelection(selection, columns, opts).counts.union;
        best = Math.min(best, performance.now() - t0);
    }
    let check = 0;
    for (let i = 0; i < n; i += 97) check += brute(points, x[i], y[i]) === (opts.classes[i] === 1) ? 0 : 1;
    assert.equal(check, 0);
    t.diagnostic(`2M rows, 128-vertex polygon: best of 6 runs ${best.toFixed(1)} ms, ${union} members`);
    assert.ok(best < 500, `evaluation took ${best.toFixed(1)} ms`);
});

// ---------------------------------------------------------------------------------------------------------------------
// Symmetry sites (round 3): Refund.Tests/TestData/pca3d/closure-gates-golden.json, shared with Pca3DGatesTests.cs and
// written by make_closure_fixtures.py next to it. Layouts come from pca3d-layout.js with each fixture's summary.
// ---------------------------------------------------------------------------------------------------------------------

const layoutSource = await readFile(new URL('../../Refund/wwwroot/js/pca3d-layout.js', import.meta.url), 'utf8');
const L = await import(`data:text/javascript;base64,${Buffer.from(layoutSource).toString('base64')}`);
const npzSource = await readFile(new URL('../../Refund/wwwroot/js/npz-reader.js', import.meta.url), 'utf8');
const { openNpz } = await import(`data:text/javascript;base64,${Buffer.from(npzSource).toString('base64')}`);
const testData = name => new URL(`../../Refund.Tests/TestData/pca3d/${name}`, import.meta.url);
const closureGolden = JSON.parse(await readFile(testData('closure-gates-golden.json'), 'utf8'));

function rangeFetch(bytes) {
    return async (url, { headers = {} } = {}) => {
        const header = headers.Range ?? headers.range;
        if (!header) return new Response(bytes, { status: 200 });
        const m = /^bytes=(\d*)-(\d*)$/.exec(header);
        let s, e;
        if (m[1] === '') { s = Math.max(0, bytes.length - Number(m[2])); e = bytes.length; }
        else { s = Number(m[1]); e = m[2] === '' ? bytes.length : Math.min(bytes.length, Number(m[2]) + 1); }
        return new Response(bytes.subarray(s, e), { status: 206, headers: { 'Content-Range': `bytes ${s}-${e - 1}/${bytes.length}` } });
    };
}

/** A Beam pca3d folder as the explorer loads it: float32 columns, valid, half, amplitude, and its layout. */
async function loadRun(folderUrl) {
    const bytes = new Uint8Array(await readFile(new URL('pca3d_embedding.npz', folderUrl)));
    const archive = await openNpz('/api/file/embedding', { fetchImpl: rangeFetch(bytes) });
    const { data: embedding, shape: [n, D] } = await archive.readArray('embedding', { as: 'float32' });
    const latents = Array.from({ length: D }, (_, j) => Float32Array.from({ length: n }, (_, i) => embedding[i * D + j]));
    const valid = (await archive.readArray('valid', { as: 'uint8' })).data;
    const half = (await archive.readArray('half', { as: 'int8' })).data;
    const amplitude = (await archive.readArray('amplitude', { as: 'float32' })).data;
    const operators = (await archive.readArray('operators', { as: 'float64' })).data;
    const summary = JSON.parse(await readFile(new URL('summary.json', folderUrl), 'utf8'));
    const layout = L.makeLayout({
        operators, generators: summary.latent_layout.generators,
        closure: summary.components.map(c => ({ rank: c.closure_rank, gram: c.closure_gram }))
    });
    const row = i => embedding.subarray(i * D, (i + 1) * D);
    return { n, latents, valid, half, amplitude, layout, row };
}

const runs = {};
for (const f of closureGolden.fixtures) runs[f.name] = await loadRun(new URL(`${f.folder}/`, testData('')));

const plain = means => means.map(m => (m === null ? null : Array.from(m)));

/** Every golden field of one case: classes, eligibility, invariant gates, rows and counts of both modes, means. */
function checkCase(label, run, kase) {
    const { layout, n } = run;
    const G = layout.sites;
    const result = evaluateSelection(kase.selection, run, { layout });
    assert.deepEqual(result.invariant, kase.invariantGates, `${label} invariant gates`);
    assert.deepEqual(Array.from(result.eligible), kase.eligible.map(Number), `${label} eligible`);
    for (let i = 0; i < n; i++)
        assert.deepEqual(Array.from(result.classes.subarray(i * G, (i + 1) * G)), kase.classes[i], `${label} particle ${i}`);
    const complement = [];
    for (let i = 0; i < n; i++) if (result.eligible[i] && kase.classes[i].every(c => c === 0)) complement.push(i);
    assert.deepEqual(complement, kase.complementParticles, `${label} complement`);
    for (const poses of ['repose', 'original']) {
        const want = kase.modes[poses];
        assert.deepEqual(result.countsByPoses[poses], want.counts, `${label} ${poses} counts`);
        const rows = [];
        for (let i = 0; i < n; i++)
            if (result.eligible[i]) for (const [w, g] of gates.planRows(result.classes, i * G, G, result.invariant, poses)) rows.push([i, w, g]);
        assert.deepEqual(rows, want.rows, `${label} ${poses} rows`);
        assert.equal(rows.filter(r => r[1] > 0).length, want.reposedRows, `${label} ${poses} re-posed rows`);
        if (poses === 'repose') assert.equal(result.countsByPoses.reposedRows, want.reposedRows, `${label} reposedRows beside the counts`);
        // Bit for bit (JSON keeps every double exactly).
        const means = gates.gateMeans(run, result.classes, n, layout, result.invariant, kase.selection.gates.length, poses);
        assert.deepEqual(plain(means), want.gateMeans, `${label} ${poses} gate means`);
        const references = means.map(m => gates.referenceLatent(m, layout, poses));
        assert.deepEqual(plain(references), want.referenceLatents, `${label} ${poses} reference latents`);
    }
    assert.deepEqual(result.counts, kase.modes.repose.counts, 'counts are the repose mode by default');
    assert.deepEqual(evaluateSelection(kase.selection, run, { layout, poses: 'original' }).counts, kase.modes.original.counts);
    return result;
}

for (const f of closureGolden.fixtures) {
    for (const [name, kase] of Object.entries(f.cases)) {
        test(`closure golden ${f.name}/${name}: classes, rows of both pose modes, counts, gate means`, () => {
            checkCase(`${f.name}/${name}`, runs[f.name], kase);
        });
    }

    test(`closure golden ${f.name}: classifyParticle per particle, from float64 and float32 rows`, () => {
        const run = runs[f.name];
        for (const [name, kase] of Object.entries(f.cases)) {
            for (let i = 0; i < run.n; i++) {
                const row = run.row(i);
                const args = [run.layout, run.amplitude[i], run.half[i], run.valid[i]];
                assert.deepEqual(Array.from(gates.classifyParticle(kase.selection, row, ...args)), kase.classes[i], `${name} particle ${i}`);
                const wide = Float64Array.from(row, v => v * (1 + 2 ** -40));
                assert.deepEqual(Array.from(gates.classifyParticle(kase.selection, wide, ...args)), kase.classes[i], `${name} particle ${i} (float64)`);
            }
        }
    });

    test(`closure golden ${f.name}: float64 columns are rounded to float32 first`, () => {
        const run = runs[f.name];
        const wide = { ...run, latents: run.latents.map(c => Float64Array.from(c, v => v * (1 + 2 ** -40))), amplitude: Float64Array.from(run.amplitude) };
        const kase = f.cases.mix;
        const result = evaluateSelection(kase.selection, wide, { layout: run.layout });
        assert.deepEqual(result.countsByPoses.repose, kase.modes.repose.counts);
        assert.deepEqual(plain(gates.gateMeans(wide, result.classes, run.n, run.layout, result.invariant, 5, 'repose')), kase.modes.repose.gateMeans);
    });

    test(`closure golden ${f.name}: the edge gates separate the float rule from float32 accumulation`, () => {
        const { layout } = runs[f.name];
        const G = layout.sites, K = layout.generators;
        for (const side of ['lo', 'hi']) {
            const info = f.edgeGates[side];
            const row = runs[f.name].row(info.particle), k = info.generator;
            assert.equal(L.siteSum(row, layout, k), info.rule);
            let acc = Math.fround(0);
            for (let g = 0; g < G; g++) acc = Math.fround(acc + Math.fround(layout.characters[k * G + g] * row[g * K + k]));
            assert.equal(Math.fround(acc / Math.sqrt(G)), info.float32Accumulation);
            assert.equal(gates.siteSumArrays(runs[f.name].latents, layout)[k][info.particle], info.rule);
            assert.equal(layout.characterStatus[k], info.character);
            const gate = compileGate(f.cases.edges.selection.gates[side === 'lo' ? 0 : 1], layout.axisCount);
            assert.ok(contains(gate, info.rule, 0) && !contains(gate, info.float32Accumulation, 0), `${side} separates`);
        }
        if (f.name === 'd4') assert.equal(f.edgeGates.hi.character, 'signed', "d4's upper edge is on Σ±PC2");
    });

    test(`closure golden ${f.name}: non-canonical gates and axes beyond the layout are refused`, () => {
        const { layout } = runs[f.name];
        for (const entry of f.canonicalization) {
            const site = Math.floor(([entry.gate.axisX, entry.gate.axisY].find(a => a != null && a < layout.dimension)) / layout.generators) + 1;
            assert.throws(() => compileSelection({ gates: [f.cases.mix.selection.gates[0], entry.gate] }, layout),
                { message: `pca3d selection: Selection 2 reads site ${site} first; a selection must read site 1 first (or only sum axes).` });
            const { gate } = L.canonicalizeGate(layout, entry.gate);
            assert.doesNotThrow(() => compileSelection({ gates: [gate] }, layout));
            // With a component count (round 2) canonical forms are not checked.
            assert.doesNotThrow(() => compileSelection({ gates: [entry.gate] }, layout.axisCount));
        }
        const A = layout.axisCount;
        assert.throws(() => compileSelection({ gates: [{ shape: 'slab', axisX: A, slab: { lo: 0, hi: 1 } }] }, layout),
            { message: `pca3d selection: axisX ${A} is out of range for ${A} axes` });
        assert.throws(() => compileSelection({ gates: [{ shape: 'rect', axisX: 0, axisY: A, rect: { x0: 0, x1: 1, y0: 0, y1: 1 } }] }, layout), /out of range/);
    });
}

test('closure goldens cover what they are meant to pin', () => {
    const d4 = closureGolden.fixtures.find(f => f.name === 'd4'), c2 = closureGolden.fixtures.find(f => f.name === 'c2');
    // signed-sum: d4 site gates on Σ±PC2 (4 relabellings per particle with χ(w) = sign(u)), an invariant ΣPC1 gate after
    // them, and a gate with no rows in original mode.
    const signed = d4.cases['signed-sum'];
    assert.deepEqual(signed.invariantGates, [false, false, true, false]);
    assert.equal(signed.modes.repose.counts.perGate[0], 80);
    assert.equal(signed.modes.repose.counts.perGateParticles[0], 20);
    assert.equal(signed.modes.original.counts.perGate[2], 0);
    assert.equal(signed.modes.original.gateMeans[2], null);
    // sum-after-site: invariant rows at w* > 0 (d4 6, c2 2).
    for (const [f, rows] of [[d4, 6], [c2, 2]]) {
        const kase = f.cases['sum-after-site'];
        const g = kase.invariantGates.indexOf(true) + 1;
        assert.equal(kase.modes.repose.rows.filter(([, w, gate]) => gate === g && w > 0).length, rows, f.name);
    }
    // The d4 export: repose rows [36, 4, 64] from particles [35, 4, 16], 83 re-posed; original [35, 4, 15]; complement 7.
    const ex = d4.cases.export.modes;
    assert.deepEqual(ex.repose.counts.perGate, [36, 4, 64]);
    assert.deepEqual(ex.repose.counts.perGateParticles, [35, 4, 16]);
    assert.equal(ex.repose.reposedRows, 83);
    assert.deepEqual(ex.original.counts.perGate, [35, 4, 15]);
    assert.equal(ex.repose.counts.complement, 7);
    assert.equal(d4.wrongSideDiffers, true);
    assert.equal(c2.wrongSideDiffers, false);
});

test('a transposed table (the wrong relabelling side) gives other classes on d4, the same on c2', () => {
    for (const f of closureGolden.fixtures) {
        const run = runs[f.name], { layout } = run, G = layout.sites;
        const transposed = new Int32Array(G * G);
        for (let a = 0; a < G; a++) for (let b = 0; b < G; b++) transposed[a * G + b] = layout.table[b * G + a];
        const wrong = { ...layout, table: transposed };
        const kase = f.cases.mix;
        const { classes } = evaluateSelection(kase.selection, run, { layout: wrong });
        const same = kase.classes.every((c, i) => c.every((v, w) => v === classes[i * G + w]));
        assert.equal(!same, f.wrongSideDiffers, f.name);
    }
});

test('planRows: invariant gates once at the first relabelling they own; original mode takes the smallest gate', () => {
    const classes = Uint8Array.from([0, 2, 1, 2, 0, 0, 0, 0, 3, 0, 3, 0]);
    const invariant = [false, true, false];
    assert.deepEqual(gates.planRows(classes, 0, 4, invariant, 'repose'), [[1, 2], [2, 1]]);
    assert.deepEqual(gates.planRows(classes, 0, 4, invariant, 'original'), [[0, 1]]);
    assert.deepEqual(gates.planRows(classes, 4, 4, invariant, 'repose'), []);
    assert.deepEqual(gates.planRows(classes, 4, 4, invariant, 'original'), []);
    assert.deepEqual(gates.planRows(classes, 8, 4, invariant, 'repose'), [[0, 3], [2, 3]]);
    assert.deepEqual(gates.planRows(classes, 8, 4, invariant, 'original'), [[0, 3]]);
    assert.throws(() => gates.planRows(classes, 0, 4, invariant, 'expand'), /poses/);
    assert.deepEqual(gates.referenceLatent(null, runs.c2.layout, 'repose'), null);
    assert.deepEqual(Array.from(gates.referenceLatent([1, 2, 3, 6], runs.c2.layout, 'original')), [2, 4, 2, 4]);
    assert.deepEqual(Array.from(gates.referenceLatent([1, 2, 3, 6], runs.c2.layout, 'repose')), [1, 2, 3, 6]);
});

// A random D4 population (more particles than the fixture) and random canonical gates of every kind.
function randomRun(layout, n, seed) {
    const r = rng(seed);
    const gauss = () => Math.sqrt(-2 * Math.log(r() + 1e-12)) * Math.cos(2 * Math.PI * r());
    const D = layout.dimension;
    const latents = Array.from({ length: D }, () => Float32Array.from({ length: n }, () => Math.round(gauss() * 400) / 400));
    latents[3][17] = NaN;
    latents[0][29] = Infinity;
    return {
        n, layout, latents,
        valid: Uint8Array.from({ length: n }, (_, i) => (i % 31 === 5 ? 0 : 1)),
        half: Int8Array.from({ length: n }, (_, i) => i % 2),
        amplitude: Float32Array.from({ length: n }, () => 0.5 + r()),
        row: i => Float32Array.from({ length: D }, (_, j) => latents[j][i])
    };
}

function randomGates(layout, count, seed) {
    const r = rng(seed);
    const { generators: K, dimension: D, axisCount: A } = layout;
    const site1 = () => Math.floor(r() * K);                       // a site-1 axis
    const anyAxis = () => Math.floor(r() * A);
    const out = [];
    for (let g = 0; g < count; g++) {
        const kind = g % 5;
        let axisX, axisY;
        if (kind === 0) { axisX = site1(); axisY = Math.floor(r() * D); }
        else if (kind === 1) { axisX = D + Math.floor(r() * K); axisY = D + Math.floor(r() * K); if (axisY === axisX) axisY = site1(); }
        else if (kind === 2) { axisX = D + Math.floor(r() * K); axisY = site1(); }
        else { axisX = r() < 0.5 ? site1() : D + Math.floor(r() * K); axisY = anyAxis(); if (axisY === axisX) axisY = (axisX + 1) % A; }
        const invert = r() < 0.25;
        const c = () => (r() - 0.5) * 2.5;
        if (g % 3 === 0) out.push({ shape: 'slab', axisX, slab: { lo: c(), hi: c() }, invert });
        else if (g % 3 === 1) out.push({ shape: 'rect', axisX, axisY, rect: { x0: c(), x1: c(), y0: c(), y1: c() }, invert });
        else out.push({ shape: 'polygon', axisX, axisY, points: Array.from({ length: 5 + (g % 4) }, () => [c(), c()]), invert });
    }
    return out.map(gate => L.canonicalizeGate(layout, gate).gate);
}

// The straightforward reference (one particle, one relabelling, one gate at a time; contract §2.3–§2.5).
function reference(selection, run) {
    const { layout, n } = run;
    const G = layout.sites, D = layout.dimension;
    const invariant = selection.gates.map(g => L.isInvariantGate(layout, g));
    const counts = {}, means = {};
    for (const poses of ['repose', 'original']) {
        const rows = [];
        const P = selection.gates.map(() => Array.from({ length: G }, () => new Float64Array(D)));
        for (let i = 0; i < n; i++) {
            const cls = gates.classifyParticle(selection, run.row(i), layout, run.amplitude[i], run.half[i], run.valid[i]);
            for (const [w, c] of gates.planRows(cls, 0, G, invariant, poses)) {
                rows.push([i, w, c]);
                const z = run.row(i);
                for (let j = 0; j < D; j++) P[c - 1][w][j] += z[j];
            }
        }
        const ps = Array.from({ length: G }, (_, w) => L.relabelIndex(layout, w));
        means[poses] = selection.gates.map((_, c) => {
            const m = rows.filter(r => r[2] === c + 1).length;
            if (!m) return null;
            const total = new Float64Array(D);
            for (let w = 0; w < G; w++) for (let j = 0; j < D; j++) total[j] += P[c][w][ps[w][j]];
            return Array.from(total, t => t / m);
        });
        const particles = new Set(rows.map(r => r[0]));
        counts[poses] = { union: rows.length, unionParticles: particles.size, perGate: selection.gates.map((_, c) => rows.filter(r => r[2] === c + 1).length) };
    }
    return { counts, means };
}

test('random D4 populations and gates: columns, bitsets and the per-particle reference agree', () => {
    const layout = runs.d4.layout;
    for (const seed of [1, 2, 3]) {
        const run = randomRun(layout, 1500, seed);
        const selection = { gates: randomGates(layout, 7, seed * 11), filters: { validOnly: true, amplitudeMin: 0.6, ...(seed === 2 ? { halves: [1] } : {}) } };
        const result = evaluateSelection(selection, run, { layout });
        for (let i = 0; i < run.n; i++) {
            const cls = gates.classifyParticle(selection, run.row(i), layout, run.amplitude[i], run.half[i], run.valid[i]);
            assert.deepEqual(Array.from(result.classes.subarray(i * 8, i * 8 + 8)), Array.from(cls), `seed ${seed} particle ${i}`);
        }
        const want = reference(selection, run);
        for (const poses of ['repose', 'original']) {
            const c = result.countsByPoses[poses];
            assert.equal(c.union, want.counts[poses].union);
            assert.equal(c.unionParticles, want.counts[poses].unionParticles);
            assert.deepEqual(c.perGate, want.counts[poses].perGate);
            // The §2.4 invariants.
            assert.equal(c.eligible, c.unionParticles + c.complement);
            assert.equal(c.union, c.perGate.reduce((a, b) => a + b, 0));
            assert.ok(c.perGateParticles.every((p, g) => p <= c.perGate[g]));
            assert.equal(c.unionByHalf[0] + c.unionByHalf[1], c.union);
            assert.equal(c.unionParticlesByHalf[0] + c.unionParticlesByHalf[1], c.unionParticles);
            assert.deepEqual(c.perGateByHalf.map(([a, b]) => a + b), c.perGate);
            const means = gates.gateMeans(run, result.classes, run.n, layout, result.invariant, selection.gates.length, poses);
            assert.deepEqual(plain(means), want.means[poses], `seed ${seed} ${poses} means`);
        }
        const o = result.countsByPoses.original;
        assert.equal(o.union, o.unionParticles);
        assert.deepEqual(o.perGate, o.perGateParticles);
        assert.ok(result.invariant.some(Boolean) && result.invariant.some(v => !v), 'both kinds of gates');
    }
});

test('the hit cache: a second evaluation scans nothing, editing one gate scans that gate, a filter change none', () => {
    const run = runs.d4, layout = run.layout;
    const selection = closureGolden.fixtures.find(f => f.name === 'd4').cases.mix.selection;
    const hits = gates.createHitCache();
    const scanned = [];
    const opts = { layout, hits, onGateScan: g => scanned.push(g) };
    const cold = evaluateSelection(selection, run, opts);
    assert.deepEqual(scanned, [0, 1, 2, 3, 4]);
    scanned.length = 0;
    const warm = evaluateSelection({ ...selection, gates: selection.gates.map(g => ({ ...g, name: 'renamed', color: '#000000' })) }, run, opts);
    assert.deepEqual(scanned, []);
    assert.deepEqual(warm.countsByPoses, cold.countsByPoses);
    const edited = { ...selection, gates: selection.gates.map((g, i) => (i === 1 ? { ...g, slab: { lo: -2, hi: -0.3 } } : g)) };
    const after = evaluateSelection(edited, run, opts);
    assert.deepEqual(scanned, [1]);
    assert.deepEqual(after.countsByPoses, evaluateSelection(edited, run, { layout }).countsByPoses, 'cached = cold');
    scanned.length = 0;
    const filtered = evaluateSelection({ ...edited, filters: { validOnly: true, halves: [0] } }, run, opts);
    assert.deepEqual(scanned, []);
    assert.deepEqual(filtered.countsByPoses, evaluateSelection({ ...edited, filters: { validOnly: true, halves: [0] } }, run, { layout }).countsByPoses);
    // Keys ignore id, name and colour, and normalize bound order.
    const slab = { shape: 'slab', axisX: 16, slab: { lo: 1, hi: -1 } };
    assert.equal(gates.gateKey(slab), gates.gateKey({ ...slab, slab: { lo: -1, hi: 1 }, id: 'x', name: 'y', color: '#123456' }));
    assert.notEqual(gates.gateKey(slab), gates.gateKey({ ...slab, invert: true }));
    // The LRU holds at most its byte budget (the newest entry always stays).
    const small = gates.createHitCache(60);
    small.set('a', new Uint32Array(10));
    small.set('b', new Uint32Array(10));
    assert.equal(small.has('a'), false);
    assert.equal(small.has('b'), true);
    assert.equal(small.bytes, 40);
    small.set('c', new Uint32Array(40));
    assert.deepEqual([small.size, small.bytes], [1, 160]);
});

test('gateHits replicates an invariant gate over every relabelling; combineHits takes either eligibility form', () => {
    const run = runs.d4, layout = run.layout, n = run.n, G = 8;
    const columns = { latents: run.latents, siteSums: gates.siteSumArrays(run.latents, layout) };
    const invariantGate = compileGate({ shape: 'slab', axisX: 16, slab: { lo: -0.5, hi: 0.5 } }, layout.axisCount);
    const bits = gates.gateHits(invariantGate, columns, layout, n);
    assert.equal(bits.length, gates.bitsetWords(n, G));
    for (let i = 0; i < n; i++) {
        const u = columns.siteSums[0][i];
        const inside = u >= -0.5 && u < 0.5;
        for (let w = 0; w < G; w++) assert.equal((bits[(i * G + w) >>> 5] >>> ((i * G + w) & 31)) & 1, inside ? 1 : 0);
    }
    const signedGate = compileGate({ shape: 'slab', axisX: 17, slab: { lo: 0.2, hi: 3 } }, layout.axisCount);
    const signedBits = gates.gateHits(signedGate, columns, layout, n);
    for (let i = 0; i < n; i++) {
        const u = columns.siteSums[1][i];
        for (let w = 0; w < G; w++) {
            const v = layout.characters[8 + w] * u;
            assert.equal((signedBits[(i * G + w) >>> 5] >>> ((i * G + w) & 31)) & 1, v >= 0.2 && v < 3 ? 1 : 0, `particle ${i} w ${w}`);
        }
    }
    const byMask = gates.combineHits([signedBits, bits], run.valid, n, G);
    const byPairs = gates.combineHits([signedBits, bits], gates.eligiblePairs(run.valid, n, G), n, G);
    assert.deepEqual(byMask, byPairs);
    assert.ok(byMask.some(c => c === 1) && byMask.some(c => c === 2));
    // G = 33 (beyond one word per particle) sets the right runs.
    const wide = gates.eligiblePairs(Uint8Array.from([1, 0, 1]), 3, 33);
    const set = [];
    for (let b = 0; b < 99; b++) if ((wide[b >>> 5] >>> (b & 31)) & 1) set.push(b);
    assert.deepEqual(set, [...Array.from({ length: 33 }, (_, b) => b), ...Array.from({ length: 33 }, (_, b) => 66 + b)]);
});

test('createMeansAccumulator: chunked particle ranges give the one-pass means bit for bit', () => {
    const run = runs.c2, layout = run.layout;
    const kase = closureGolden.fixtures.find(f => f.name === 'c2').cases['sum-after-site'];
    const { classes, invariant } = evaluateSelection(kase.selection, run, { layout });
    const acc = gates.createMeansAccumulator(layout, invariant);
    for (let start = 0; start < run.n; start += 7) acc.add(run.latents, classes, start, Math.min(run.n, start + 7));
    for (const poses of ['repose', 'original']) assert.deepEqual(plain(acc.means(poses)), kase.modes[poses].gateMeans);
    assert.throws(() => acc.add(run.latents, classes, 0, 7), /in order/);
});

// The c2coop goldens of a real Beam C2 run (scratch, never committed; contract §7.4): set PCA3D_R3_FIXTURE to the run's
// pca3d folder and PCA3D_R3_GOLDEN to golden-c2coop.json (golden-c2coop-one.json beside it is checked too);
// PCA3D_R3_SELECTION (canned-c2coop.json) must then be the golden's selection.
const coopFolder = process.env.PCA3D_R3_FIXTURE, coopGolden = process.env.PCA3D_R3_GOLDEN;
test('c2coop goldens (env-guarded: PCA3D_R3_FIXTURE, PCA3D_R3_GOLDEN)', { skip: !(coopFolder && coopGolden) && 'set PCA3D_R3_FIXTURE and PCA3D_R3_GOLDEN' }, async () => {
    const run = await loadRun(new URL(`file://${coopFolder.replace(/\/?$/, '/')}`));
    const files = [coopGolden, coopGolden.replace(/golden-c2coop\.json$/, 'golden-c2coop-one.json')];
    let checked = 0;
    for (const file of [...new Set(files)]) {
        let golden;
        try { golden = JSON.parse(await readFile(file, 'utf8')); } catch { continue; }
        checkCase(file.split('/').pop(), run, golden);
        checked++;
    }
    assert.ok(checked >= 1);
    if (process.env.PCA3D_R3_SELECTION) {
        const canned = JSON.parse(await readFile(process.env.PCA3D_R3_SELECTION, 'utf8'));
        assert.deepEqual(JSON.parse(await readFile(coopGolden, 'utf8')).selection, canned.selection);
    }
});

test('4M (particle, relabelling) pairs with 4 site gates evaluate quickly', t => {
    const layout = L.makeLayout({ operators: runs.d4.layout.operators, generators: 2 });
    const n = 500_000;
    const run = randomRun(layout, n, 9);
    const selection = { gates: [
        { shape: 'rect', axisX: 0, axisY: 3, rect: { x0: -0.5, x1: 1, y0: -1, y1: 1 } },
        { shape: 'polygon', axisX: 1, axisY: 6, points: [[-1, -1], [0, 1], [1, -0.5], [0.2, -1.4]] },
        { shape: 'slab', axisX: 1, slab: { lo: 1, hi: 3 } },
        { shape: 'rect', axisX: 0, axisY: 17, rect: { x0: -2, x1: -1, y0: -1, y1: 1 } }
    ], filters: { validOnly: true } };
    let best = Infinity;
    for (let r = 0; r < 3; r++) {
        const t0 = performance.now();
        evaluateSelection(selection, run, { layout });
        best = Math.min(best, performance.now() - t0);
    }
    t.diagnostic(`500k particles × 8 relabellings, 4 site gates, cold: best of 3 ${best.toFixed(1)} ms`);
    assert.ok(best < 1000, `evaluation took ${best.toFixed(1)} ms`);
});

// O and its inversions: 48 operators (the group Oh), more than 32 relabellings per particle.
const octahedral = JSON.parse(await readFile(testData('closure-vectors.json'), 'utf8')).groups.O.operators;
function* vectors48() {
    for (const h of octahedral) yield h;
    for (const h of octahedral) yield h.map(r => r.map(v => -v));
}


test('countHits (counts straight from the bitsets) equals countRows of the combined classes', () => {
    const check = (run, layout, selection, label) => {
        const s = compileSelection(selection, layout);
        const columns = { latents: run.latents, siteSums: gates.siteSumArrays(run.latents, layout) };
        const hits = s.gates.map(g => gates.gateHits(g, columns, layout, run.n));
        const { eligible, countsByPoses } = evaluateSelection(selection, run, { layout });
        assert.deepEqual(gates.countHits(hits, eligible, run.half, run.n, layout.sites, s.invariant), countsByPoses, label);
        const classes = gates.combineHits(hits, eligible, run.n, layout.sites);
        assert.deepEqual(gates.countRows(classes, eligible, run.half, run.n, layout.sites, s.invariant, { general: true }), countsByPoses, `${label} (general loop)`);
    };
    for (const f of closureGolden.fixtures)
        for (const [name, kase] of Object.entries(f.cases)) check(runs[f.name], runs[f.name].layout, kase.selection, `${f.name}/${name}`);
    const layout = runs.d4.layout;
    for (const seed of [4, 5]) {
        const run = randomRun(layout, 900, seed);
        check(run, layout, { gates: randomGates(layout, 9, seed), filters: { validOnly: true, amplitudeMax: 1.2 } }, `random ${seed}`);
        // More than 32 gates go through the classes.
        check(run, layout, { gates: randomGates(layout, 40, seed + 100), filters: { validOnly: true } }, `random ${seed}, 40 gates`);
    }
    // A layout of 48 sites (more than 32 relabellings per particle) goes through the classes too.
    const wide = L.makeLayout({ operators: [...vectors48()], generators: 1 });
    const run = randomRun(wide, 300, 8);
    check(run, wide, { gates: randomGates(wide, 5, 8), filters: { validOnly: true } }, '48 sites');
    // Through the classes, a caller's scratch classes and pair bitset are used: no second n·G array.
    const selection = { gates: randomGates(wide, 5, 8), filters: { validOnly: true } };
    const s = compileSelection(selection, wide);
    const columns = { latents: run.latents, siteSums: gates.siteSumArrays(run.latents, wide) };
    const hits = s.gates.map(g => gates.gateHits(g, columns, wide, run.n));
    const { eligible, classes, countsByPoses } = evaluateSelection(selection, run, { layout: wide });
    const scratch = new Uint8Array(run.n * wide.sites).fill(77);
    const pairs = gates.eligiblePairs(eligible, run.n, wide.sites);
    assert.deepEqual(gates.countHits(hits, eligible, run.half, run.n, wide.sites, s.invariant, { classes: scratch, pairs }), countsByPoses);
    assert.deepEqual(Array.from(scratch), Array.from(classes), 'the scratch classes hold the combined classes');
});


test('the bitset kernels (polygon grid, branch-free rects and slabs) give the rule of contains at every point', () => {
    const r = rng(54321);
    const one = L.singleSiteLayout(2);
    let checked = 0, members = 0;
    for (let trial = 0; trial < 90; trial++) {
        const n = 3 + Math.floor(r() * 254);
        const scale = [1e-30, 1e-6, 1, 1e3, 1e28][trial % 5];
        const cx = (r() - 0.5) * scale, cy = (r() - 0.5) * scale;
        const points = [];
        for (let k = 0; k < n; k++) {
            if (trial % 3 === 0) points.push([cx + (r() - 0.5) * scale, cy + (r() - 0.5) * scale]);
            else {
                const a = 2 * Math.PI * k / n, rad = scale * (0.2 + 0.3 * r());
                points.push([cx + rad * Math.cos(a), cy + rad * Math.sin(a)]);
            }
        }
        if (trial % 7 === 0) points[1][1] = points[0][1];
        if (trial % 11 === 0) points[2] = [...points[1]];
        if (trial % 13 === 0) points[1][1] = points[0][1] + 1e-120 * scale; // no x prefilter, no grid
        const xs = points.map(p => p[0]), ys = points.map(p => p[1]);
        const xMin = Math.min(...xs), xMax = Math.max(...xs), yMin = Math.min(...ys), yMax = Math.max(...ys);
        const px = [], py = [];
        const probe = (x, y) => { px.push(x); py.push(y); };
        for (let s = 0; s < 300; s++) {
            const k = Math.floor(r() * n), [xi, yi] = points[k], [xj, yj] = points[(k + 1) % n], t = r();
            probe(xi + t * (xj - xi), yi + t * (yj - yi));
            probe(xi, yi);
            for (let q = 0; q < 6; q++) probe(xMin + r() * (xMax - xMin), yMin + r() * (yMax - yMin));
            probe(xMin - (xMax - xMin) * 1e-12 * r(), yMin + r() * (yMax - yMin));
            probe(xMax + (xMax - xMin) * 1e-12 * r(), yMin + r() * (yMax - yMin));
            probe(xMin + r() * (xMax - xMin), s % 2 ? yMin : yMax);
        }
        probe(NaN, cy);
        probe(cx, Infinity);
        probe(-Infinity, cy);
        const columns = { latents: [Float32Array.from(px), Float32Array.from(py)] };
        const m = px.length;
        for (const invert of [false, true]) {
            const shapes = [
                { shape: 'polygon', axisX: 0, axisY: 1, points, invert },
                { shape: 'rect', axisX: 0, axisY: 1, rect: { x0: cx - 0.2 * scale, x1: cx + 0.15 * scale, y0: cy - 0.1 * scale, y1: cy + 0.3 * scale }, invert },
                { shape: 'slab', axisX: 1, slab: { lo: cy - 0.2 * scale, hi: cy + 0.05 * scale }, invert }
            ];
            for (const raw of shapes) {
                const gate = compileGate(raw);
                const bits = gates.gateHits(gate, columns, one, m);
                for (let i = 0; i < m; i++) {
                    const want = raw.shape === 'slab' ? contains(gate, columns.latents[1][i]) : contains(gate, columns.latents[0][i], columns.latents[1][i]);
                    const got = ((bits[i >>> 5] >>> (i & 31)) & 1) === 1;
                    if (got !== want) assert.fail(`trial ${trial} ${raw.shape} invert ${invert} point (${columns.latents[0][i]}, ${columns.latents[1][i]})`);
                    checked++;
                    members += want ? 1 : 0;
                }
            }
        }
    }
    assert.ok(checked > 500000 && members > 100000, `${checked} points checked, ${members} inside`);
});
