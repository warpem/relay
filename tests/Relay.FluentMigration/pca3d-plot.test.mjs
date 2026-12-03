// The pca3d latent plot's pure helpers: ticks, rounding, simplification, the colour ramp, gate
// construction in latent units, hit testing, view arithmetic and contour chaining.
// node --test pca3d-plot.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';

const source = await readFile(new URL('../../Refund/wwwroot/js/pca3d-plot.js', import.meta.url), 'utf8');
const plot = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);
const gatesSource = await readFile(new URL('../../Refund/wwwroot/js/pca3d-gates.js', import.meta.url), 'utf8');
const gates = await import(`data:text/javascript;base64,${Buffer.from(gatesSource).toString('base64')}`);

const rect = { left: 44, top: 6, width: 400, height: 300 };
const extent = { x0: -2, x1: 2, y0: -1.5, y1: 1.5 };

test('niceTicks: 1/2/5 × 10ⁿ steps, inside the range, at most maxCount and usually 4 or more', () => {
    for (const [lo, hi] of [[-2.2, 2.2], [-1.37, 1.37], [0, 1], [-0.0021, 0.0021], [3, 250], [-1e-6, 1e-6], [-17.3, 4.1]]) {
        for (const maxCount of [4, 5, 6, 8]) {
            const { step, values } = plot.niceTicks(lo, hi, maxCount);
            const mantissa = step / 10 ** Math.floor(Math.log10(step) + 1e-12);
            assert.ok([1, 2, 5].some(m => Math.abs(mantissa - m) < 1e-9), `step ${step}`);
            assert.ok(values.length <= maxCount, `${lo}..${hi}/${maxCount}: ${values.length}`);
            assert.ok(values.length >= Math.min(4, maxCount) - 2, `${lo}..${hi}/${maxCount}: ${values}`);
            for (const v of values) {
                assert.ok(v >= lo - 1e-12 && v <= hi + 1e-12);
                assert.ok(Math.abs(v / step - Math.round(v / step)) < 1e-9);
            }
        }
    }
    assert.deepEqual(plot.niceTicks(-1.37, 1.37, 8), { step: 0.5, values: [-1, -0.5, 0, 0.5, 1] });
    assert.deepEqual(plot.niceTicks(1, 1).values, []);
});

test('formatTick: decimals from the step, Unicode minus, no −0', () => {
    assert.equal(plot.formatTick(-0.5, 0.5), '−0.5');
    assert.equal(plot.formatTick(1, 0.5), '1.0');
    assert.equal(plot.formatTick(-0, 0.5), '0.0');
    assert.equal(plot.formatTick(2, 1), '2');
    assert.equal(plot.formatTick(-0.002, 0.001), '−0.002');
    assert.equal(plot.formatTick(250, 50), '250');
});

test('roundCoordinate keeps 7 significant digits and maps −0 to 0', () => {
    assert.equal(plot.roundCoordinate(0.123456789), 0.1234568);
    assert.equal(plot.roundCoordinate(-1234.56789), -1234.568);
    assert.equal(plot.roundCoordinate(1.23456789e-8), 1.234568e-8);
    assert.ok(Object.is(plot.roundCoordinate(-0), 0));
    assert.ok(Object.is(plot.roundCoordinate(-1e-400), 0));
    assert.equal(plot.roundCoordinate(0.5), 0.5);
});

test('rdpSimplify removes collinear points and keeps endpoints and corners', () => {
    const line = Array.from({ length: 11 }, (_, i) => [i, 2 * i]);
    assert.deepEqual(plot.rdpSimplify(line, 0.1), [[0, 0], [10, 20]]);
    const corner = [[0, 0], [1, 0], [2, 0], [3, 0], [3, 1], [3, 2], [3, 3]];
    assert.deepEqual(plot.rdpSimplify(corner, 0.5), [[0, 0], [3, 0], [3, 3]]);
    const jitter = [[0, 0], [1, 0.2], [2, -0.2], [3, 0]];
    assert.deepEqual(plot.rdpSimplify(jitter, 0.5), [[0, 0], [3, 0]]);
    assert.equal(plot.rdpSimplify(jitter, 0.1).length, 4);
    assert.deepEqual(plot.rdpSimplify([[1, 1]], 1), [[1, 1]]);
});

test('simplifyPolygon: closed ring, at most maxVertices, at least 3, vertices from the input', () => {
    const circle = Array.from({ length: 2000 }, (_, i) => [200 + 150 * Math.cos(i * 2 * Math.PI / 2000), 150 + 100 * Math.sin(i * 2 * Math.PI / 2000)]);
    const keys = new Set(circle.map(p => p.join(',')));
    for (const max of [128, 32, 8, 3]) {
        const ring = plot.simplifyPolygon([...circle, circle[0]], max);
        assert.ok(ring.length <= max && ring.length >= 3, `max ${max}: ${ring.length}`);
        assert.ok(ring.every(p => keys.has(p.join(','))));
        assert.notDeepEqual(ring[0], ring.at(-1));
        assert.ok(Math.abs(plot.polygonArea(ring)) > 0.5 * Math.PI * 150 * 100 * (max >= 8 ? 1 : 0.5));
    }
    // A square drawn with many points simplifies to its corners at the default ε.
    const square = [];
    for (let i = 0; i < 100; i++) square.push([i, 0]);
    for (let i = 0; i < 100; i++) square.push([100, i]);
    for (let i = 0; i < 100; i++) square.push([100 - i, 100]);
    for (let i = 0; i < 100; i++) square.push([0, 100 - i]);
    const s = plot.simplifyPolygon(square, 128);
    assert.equal(s.length, 4);
    assert.equal(Math.abs(plot.polygonArea(s)), 10000);
});

test('sequentialRamp: OKLab lightness strictly monotone (falling in light, rising in dark), stops as specified', () => {
    for (const isDark of [false, true]) {
        const lut = plot.sequentialRamp(isDark);
        assert.equal(lut.length, 1024);
        let previous = isDark ? -Infinity : Infinity;
        for (let i = 0; i < 256; i++) {
            assert.equal(lut[4 * i + 3], 255);
            const [L] = plot.rgbToOklab([lut[4 * i], lut[4 * i + 1], lut[4 * i + 2]]);
            assert.ok(isDark ? L > previous : L < previous, `${isDark ? 'dark' : 'light'} entry ${i}`);
            previous = L;
        }
        const hex = i => '#' + [0, 1, 2].map(c => lut[4 * i + c].toString(16).padStart(2, '0')).join('');
        assert.equal(hex(0), isDark ? '#104281' : '#cde2fb');
        assert.equal(hex(255), isDark ? '#cde2fb' : '#0d366b');
        // Single hue: every entry is blue-dominant.
        for (let i = 0; i < 256; i++) assert.ok(lut[4 * i + 2] > lut[4 * i] && lut[4 * i + 2] >= lut[4 * i + 1]);
    }
    // The caller may modify its copy.
    plot.sequentialRamp(false)[0] = 1;
    assert.equal(plot.sequentialRamp(false)[0], 0xcd);
});

test('scaleCount: log, sqrt and linear, 0 for empty bins', () => {
    assert.equal(plot.scaleCount(0, 10, 'log'), 0);
    assert.equal(plot.scaleCount(10, 10, 'log'), 1);
    assert.ok(Math.abs(plot.scaleCount(3, 15, 'log') - Math.log1p(3) / Math.log1p(15)) < 1e-15);
    assert.equal(plot.scaleCount(4, 16, 'sqrt'), 0.5);
    assert.equal(plot.scaleCount(4, 16, 'linear'), 0.25);
    assert.equal(plot.scaleCount(4, 0, 'linear'), 0);
    assert.equal(plot.scaleCount(20, 16, 'linear'), 1);
});

test('gate palette and display colours', () => {
    assert.deepEqual(plot.GATE_PALETTE.map(s => s.name), ['Orange', 'Aqua', 'Yellow', 'Magenta', 'Green', 'Violet', 'Red']);
    assert.equal(plot.gateDisplayColor('#eb6834', true), '#d95926');
    assert.equal(plot.gateDisplayColor('#EB6834', false), '#eb6834');
    assert.equal(plot.gateDisplayColor('#9085e9', false), '#6250d6');
    assert.equal(plot.gateDisplayColor('#E3008C', true), '#E3008C', 'colours outside the palette pass through');
    assert.ok(!plot.GATE_PALETTE.some(s => /^#(0f6cbd|3987e5)$/.test(s.light)), 'no blue slot');
});

test('isDarkSurface reads hex and rgb colours', () => {
    assert.equal(plot.isDarkSurface('#ffffff'), false);
    assert.equal(plot.isDarkSurface('#292929'), true);
    assert.equal(plot.isDarkSurface('rgb(41, 41, 41)'), true);
    assert.equal(plot.isDarkSurface('rgba(250, 250, 250, 1)'), false);
    assert.equal(plot.isDarkSurface(' #1f1f1f '), true);
    assert.equal(plot.isDarkSurface('#000'), true);
    assert.equal(plot.isDarkSurface(''), false);
    assert.equal(plot.isDarkSurface('canvas'), false);
});

test('latentToPixel and pixelToLatent are inverse; y grows upward', () => {
    const p = plot.latentToPixel(extent, rect, -2, -1.5);
    assert.deepEqual(p, { x: 44, y: 306 });
    assert.deepEqual(plot.latentToPixel(extent, rect, 2, 1.5), { x: 444, y: 6 });
    for (const [x, y] of [[0.71, -0.34], [-1.999, 1.2], [1e-7, -1e-7]]) {
        const q = plot.latentToPixel(extent, rect, x, y);
        const l = plot.pixelToLatent(extent, rect, q.x, q.y);
        assert.ok(Math.abs(l.x - x) < 1e-12 && Math.abs(l.y - y) < 1e-12);
    }
    assert.ok(Number.isNaN(plot.latentToPixel({ x0: 0, x1: 1 }, rect, 0.5, null).y));
});

test('rect gates: latent units, sorted and rounded, cancelled under 4 px', () => {
    const a = plot.latentToPixel(extent, rect, 0.5, 0.6), b = plot.latentToPixel(extent, rect, 1.8, -0.6);
    const gate = plot.rectGateFromPixels(extent, rect, a, b, 0, 1);
    assert.deepEqual(gate, { shape: 'rect', axisX: 0, axisY: 1, rect: { x0: 0.5, x1: 1.8, y0: -0.6, y1: 0.6 } });
    assert.equal(plot.rectGateFromPixels(extent, rect, { x: 100, y: 100 }, { x: 103.9, y: 200 }, 0, 1), null);
    assert.equal(plot.rectGateFromPixels(extent, rect, { x: 100, y: 100 }, { x: 200, y: 96.5 }, 0, 1), null);
    const odd = plot.rectGateFromPixels(extent, rect, { x: 101.3, y: 77.7 }, { x: 207.1, y: 199.9 }, 2, 0);
    for (const v of Object.values(odd.rect)) assert.equal(v, plot.roundCoordinate(v));
    assert.ok(gates.compileGate(odd, 3));
});

test('lasso gates: simplified, latent units, rounded, no duplicates; cancelled when tiny', () => {
    const path = Array.from({ length: 400 }, (_, i) => ({ x: 240 + 80 * Math.cos(i * Math.PI / 200), y: 150 + 60 * Math.sin(i * Math.PI / 200) }));
    const gate = plot.polygonGateFromPixels(extent, rect, path, 1, 0, 24);
    assert.equal(gate.shape, 'polygon');
    assert.deepEqual([gate.axisX, gate.axisY], [1, 0]);
    assert.ok(gate.points.length >= 3 && gate.points.length <= 24);
    for (const [x, y] of gate.points) {
        assert.equal(x, plot.roundCoordinate(x));
        assert.equal(y, plot.roundCoordinate(y));
        // On the drawn ellipse: centre (240, 150) px ↔ latent (−0.04, 0.06), radii 0.8 and 0.6 latent.
        assert.ok(Math.abs(((x + 0.04) / 0.8) ** 2 + ((y - 0.06) / 0.6) ** 2 - 1) < 0.02);
    }
    for (let i = 0; i < gate.points.length; i++) assert.notDeepEqual(gate.points[i], gate.points[(i + 1) % gate.points.length]);
    // The compiled gate contains the centre and not a far point.
    const compiled = gates.compileGate(gate, 2);
    assert.ok(gates.contains(compiled, -0.04, 0.06));
    assert.ok(!gates.contains(compiled, 1.5, 1.2));
    assert.equal(plot.polygonGateFromPixels(extent, rect, [{ x: 10, y: 10 }, { x: 13, y: 10 }, { x: 13, y: 13 }], 0, 1), null, 'area < 16 px²');
    assert.equal(plot.polygonGateFromPixels(extent, rect, [{ x: 10, y: 10 }, { x: 100, y: 10 }], 0, 1), null, '< 3 vertices');
    assert.equal(plot.polygonGateFromPixels(extent, rect, [[10, 10], [100, 10], [200, 10.1], [300, 10]], 0, 1), null, 'collinear');
});

test('slab gates along x or y, sorted and rounded, cancelled under 4 px', () => {
    const a = plot.latentToPixel(extent, rect, 1.0, 0), b = plot.latentToPixel(extent, rect, 0.3, 0);
    assert.deepEqual(plot.slabGateFromPixels(extent, rect, a, b, 'x', 2), { shape: 'slab', axisX: 2, slab: { lo: 0.3, hi: 1 } });
    const c = plot.latentToPixel(extent, rect, 0, -0.75), d = plot.latentToPixel(extent, rect, 0, 0.25);
    assert.deepEqual(plot.slabGateFromPixels(extent, rect, c, d, 'y', 1), { shape: 'slab', axisX: 1, slab: { lo: -0.75, hi: 0.25 } });
    assert.equal(plot.slabGateFromPixels(extent, rect, { x: 100, y: 0 }, { x: 103, y: 50 }, 'x', 0), null);
});

test('gatePlacement shows gates on their axes in either order, slabs on a displayed axis', () => {
    const r = { shape: 'rect', axisX: 2, axisY: 0, rect: { x0: 0, x1: 1, y0: 0, y1: 1 } };
    assert.deepEqual(plot.gatePlacement(r, 2, 0), { gate: r, transposed: false });
    assert.deepEqual(plot.gatePlacement(r, 0, 2), { gate: r, transposed: true });
    assert.equal(plot.gatePlacement(r, 0, 1), null);
    assert.equal(plot.gatePlacement(r, 2, null), null);
    const s = { shape: 'slab', axisX: 1, slab: { lo: 0, hi: 1 } };
    assert.deepEqual(plot.gatePlacement(s, 1, 0), { gate: s, role: 'x' });
    assert.deepEqual(plot.gatePlacement(s, 0, 1), { gate: s, role: 'y' });
    assert.deepEqual(plot.gatePlacement(s, 1, null), { gate: s, role: 'x' });
    assert.equal(plot.gatePlacement(s, 0, 2), null);
});

test('hitSlabHandle finds the nearest draft slab line within 5 px', () => {
    const draft = [
        { id: 'a', shape: 'slab', axisX: 0, slab: { lo: -1, hi: 0.5 }, kind: 'draft' },
        { id: 'b', shape: 'slab', axisX: 1, slab: { lo: -0.5, hi: 1 }, kind: 'draft' },
        { id: 'c', shape: 'slab', axisX: 0, slab: { lo: 1.5, hi: 1.9 }, kind: 'export' }
    ];
    const view = { axisX: 0, axisY: 1, extent, rect, source: 'plot' };
    const xLo = plot.latentToPixel(extent, rect, -1, 0).x;
    assert.deepEqual(plot.hitSlabHandle(draft, view, xLo + 4, 100), { gateId: 'a', edge: 'lo', role: 'x' });
    assert.equal(plot.hitSlabHandle(draft, view, xLo + 6, 100), null);
    const yHi = plot.latentToPixel(extent, rect, 0, 1).y;
    assert.deepEqual(plot.hitSlabHandle(draft, view, 300, yHi - 3), { gateId: 'b', edge: 'hi', role: 'y' });
    const xC = plot.latentToPixel(extent, rect, 1.5, 0).x;
    assert.equal(plot.hitSlabHandle(draft, view, xC, 100), null, 'export outlines have no handles');
    // The X marginal only offers X slabs; the Y marginal only Y slabs.
    const mx = { left: 44, top: 4, width: 400, height: 58 };
    assert.equal(plot.hitSlabHandle(draft, { ...view, rect: mx, source: 'marginX' }, 300, yHi), null);
    assert.deepEqual(plot.hitSlabHandle(draft, { ...view, rect: mx, source: 'marginX' }, xLo, 30), { gateId: 'a', edge: 'lo', role: 'x' });
    // Swapped axes: gate a (axis 0) is now a Y slab.
    const swapped = { axisX: 1, axisY: 0, extent, rect, source: 'plot' };
    const yLo = plot.latentToPixel(extent, rect, 0, -1).y;
    assert.deepEqual(plot.hitSlabHandle(draft, swapped, 200, yLo + 2), { gateId: 'a', edge: 'lo', role: 'y' });
});

test('preferredBinsFor clamps round(px / 2) to [64, 512]; binOf matches the worker bins', () => {
    assert.deepEqual(plot.preferredBinsFor(0), { binsX: 64, binsY: 64 });
    assert.deepEqual(plot.preferredBinsFor(450), { binsX: 225, binsY: 225 });
    assert.deepEqual(plot.preferredBinsFor(5000), { binsX: 512, binsY: 512 });
    assert.equal(plot.binOf(-2, -2, 2, 10), 0);
    assert.equal(plot.binOf(2, -2, 2, 10), -1);
    assert.equal(plot.binOf(Math.fround(1.9999999), -2, 2, 10), 9);
    assert.equal(plot.binOf(NaN, -2, 2, 10), -1);
});

test('chainSegments joins contour segments into closed polylines', () => {
    // The 4 segments of a diamond, out of order and in mixed directions, plus a separate open piece.
    const s = Float64Array.from([1, 0, 0, 1, -1, 0, 0, -1, 0, 1, -1, 0, 1, 0, 0, -1, 5, 5, 6, 6]);
    const lines = plot.chainSegments(s);
    assert.equal(lines.length, 2);
    const ring = lines.find(l => l.length === 10);
    assert.ok(ring, 'a closed ring of 4 segments has 5 points');
    assert.deepEqual([ring[0], ring[1]], [ring[8], ring[9]]);
    assert.ok(lines.some(l => l.length === 4));
    assert.deepEqual(plot.chainSegments(new Float64Array(0)), []);
});

test('the marginals line up with the plot, which leaves room for tick labels and axis titles', () => {
    const { PLOT_INSETS: p, MARGIN_X_INSETS: mx, MARGIN_Y_INSETS: my } = plot;
    assert.deepEqual([mx.left, mx.right], [p.left, p.right], 'X marginal bins under the plot bins');
    assert.deepEqual([my.top, my.bottom], [p.top, p.bottom], 'Y marginal bins beside the plot bins');
    // The x title goes under the tick labels (12 px at bottom + 5), the y title left of labels such as "−0.022".
    assert.ok(p.bottom >= 5 + 14 + 4 + 14, `bottom inset ${p.bottom}`);
    assert.ok(p.left >= 6 + 38 + 4 + 12, `left inset ${p.left}`);
});

test('pinMates keeps the finite relabelled pin markers off the pin, once each', () => {
    assert.deepEqual(plot.pinMates([0.5, 1], [[0.5, 1], [-0.5, 1], [-0.5, 1 + 1e-12], [NaN, 2], null, [2, -1]]), [[-0.5, 1], [2, -1]]);
    assert.deepEqual(plot.pinMates([0.5, 1], null), []);
    assert.deepEqual(plot.pinMates(null, [[1, 2]]), []);
    assert.equal(plot.pinMates([0, 0], Array.from({ length: 100 }, (_, i) => [i + 1, 0])).length, 64);
});
