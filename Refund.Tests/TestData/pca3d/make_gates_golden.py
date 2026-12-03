"""Write gates-golden.json, the shared fixture for pca3d latent-space gate membership.

The expected classes come from the straightforward reference below: no bucketing, no
bounding-box prefilter, one row and one gate at a time. Both Refund/wwwroot/js/pca3d-gates.js
(tests/Relay.FluentMigration/pca3d-gates.test.mjs) and Refund/Utils/Pca3DGates.cs
(Refund.Tests/Utils/Pca3DGatesTests.cs) must reproduce every class and count.

Run from anywhere:  python3 make_gates_golden.py
Needs numpy only for the float32 rounding.
"""

import json
import math
import random
from fractions import Fraction
from pathlib import Path

import numpy as np

COMPONENTS = 4
LIMIT = 1e30


def f32(value):
    """Round a float64 to float32 and back (round to nearest even, overflow to infinity)."""
    with np.errstate(over="ignore"):
        return float(np.float32(value))


def finite(value):
    return math.isfinite(value)


# ----------------------------------------------------------------------------------------
# Reference membership rules
# ----------------------------------------------------------------------------------------

def polygon_contains(points, x, y):
    """Even-odd crossing test. Edge k runs from vertex k (i) to vertex k+1 (j), closing implicitly."""
    inside = False
    n = len(points)
    for k in range(n):
        xi, yi = points[k]
        xj, yj = points[(k + 1) % n]
        if (yi > y) != (yj > y):
            if x < xi + (y - yi) * (xj - xi) / (yj - yi):
                inside = not inside
    return inside


def gate_member(gate, latent, *, rounding=True, formula=None):
    r = f32 if rounding else (lambda v: v)
    shape = gate["shape"]
    x = r(latent[gate["axisX"]])
    if shape == "slab":
        if not finite(x):
            return False
        lo, hi = sorted((gate["slab"]["lo"], gate["slab"]["hi"]))
        inside = lo <= x < hi
    else:
        y = r(latent[gate["axisY"]])
        if not (finite(x) and finite(y)):
            return False
        if shape == "rect":
            rect = gate["rect"]
            x0, x1 = sorted((rect["x0"], rect["x1"]))
            y0, y1 = sorted((rect["y0"], rect["y1"]))
            inside = x0 <= x < x1 and y0 <= y < y1
        else:
            inside = (formula or polygon_contains)(gate["points"], x, y)
    return inside != bool(gate.get("invert", False))


def eligible(filters, row):
    if not row["valid"] or row["copy"] != 0:
        return False
    amplitude = f32(row["amplitude"])
    if filters.get("amplitudeMin") is not None and not amplitude >= filters["amplitudeMin"]:
        return False
    if filters.get("amplitudeMax") is not None and not amplitude < filters["amplitudeMax"]:
        return False
    if filters.get("halves") is not None and row["half"] not in filters["halves"]:
        return False
    return True


def classify(selection, rows, **kwargs):
    filters = selection.get("filters") or {}
    classes = []
    for row in rows:
        c = 0
        if eligible(filters, row):
            for g, gate in enumerate(selection["gates"]):
                if gate_member(gate, row["latent"], **kwargs):
                    c = g + 1
                    break
        classes.append(c)
    return classes


def counts(selection, rows, classes):
    filters = selection.get("filters") or {}
    gates = len(selection["gates"])
    result = {
        "rows": len(rows),
        "eligible": 0,
        "union": 0,
        "complement": 0,
        "perGate": [0] * gates,
        "unionByHalf": [0, 0],
        "complementByHalf": [0, 0],
        "perGateByHalf": [[0, 0] for _ in range(gates)],
        "rawPerGate": [0] * gates,
    }
    for row, c in zip(rows, classes):
        if not eligible(filters, row):
            continue
        result["eligible"] += 1
        half = row["half"] if row["half"] in (0, 1) else None
        for g, gate in enumerate(selection["gates"]):
            if gate_member(gate, row["latent"]):
                result["rawPerGate"][g] += 1
        if c:
            result["union"] += 1
            result["perGate"][c - 1] += 1
            if half is not None:
                result["unionByHalf"][half] += 1
                result["perGateByHalf"][c - 1][half] += 1
        else:
            result["complement"] += 1
            if half is not None:
                result["complementByHalf"][half] += 1
    return result


# ----------------------------------------------------------------------------------------
# Gates
# ----------------------------------------------------------------------------------------

rng = random.Random(20261130)


def gate(gid, shape, axis_x, axis_y=None, invert=False, **geometry):
    g = {"id": gid, "name": gid.replace("-", " ").title(), "color": "#4c78a8", "shape": shape, "axisX": axis_x}
    if axis_y is not None:
        g["axisY"] = axis_y
    g.update(geometry)
    g["invert"] = invert
    return g


def regular(n, cx, cy, radius, phase=0.0):
    return [[cx + radius * math.cos(phase + 2 * math.pi * k / n), cy + radius * math.sin(phase + 2 * math.pi * k / n)] for k in range(n)]


square = gate("square", "polygon", 0, 1, points=[[0, 0], [2, 0], [2, 2], [0, 2]])
rect = gate("rect", "rect", 0, 1, rect={"x0": -1, "x1": 1, "y0": -0.5, "y1": 0.5})
# Bounds that sit between float32 values: rounding the latents first decides these rows.
rounding_rect = gate("rounding-rect", "rect", 2, 3, rect={"x0": 0.1, "x1": 0.30000001, "y0": -0.7, "y1": 0.2})
# Corners given in the wrong order are normalized.
swapped_rect = gate("swapped-rect", "rect", 1, 2, rect={"x0": 0.5, "x1": -0.5, "y0": 1.5, "y1": -1.5})
concave = gate("concave", "polygon", 1, 2, points=[[-1, -1], [1, -1], [1, 1], [0.5, 1], [0.5, -0.25], [-0.5, -0.25], [-0.5, 1], [-1, 1]])
bowtie = gate("bowtie", "polygon", 0, 1, points=[[0, 0], [2, 2], [2, 0], [0, 2]])
pentagon = regular(5, 0.25, -0.1, 1.3, phase=0.3)
pentagram = gate("pentagram", "polygon", 0, 3, points=[pentagon[k] for k in (0, 2, 4, 1, 3)])
blob = []
for k in range(128):
    a = 2 * math.pi * k / 128
    radius = 1.0 + 0.35 * math.sin(5 * a) + 0.15 * math.cos(11 * a) + 0.05 * (rng.random() - 0.5)
    blob.append([0.2 + 1.7 * radius * math.cos(a), -0.1 + 1.1 * radius * math.sin(a)])
big = gate("big", "polygon", 2, 0, points=blob)
slab = gate("slab", "slab", 3, slab={"lo": -0.25, "hi": 0.75})
inverted_bowtie = dict(bowtie, id="inverted-bowtie", name="Inverted Bowtie", invert=True)
inverted_slab = dict(slab, id="inverted-slab", name="Inverted Slab", invert=True, slab={"lo": 0.75, "hi": -0.25})
tiny = gate("tiny", "polygon", 1, 3, points=[[0, 0], [3e-30, 0], [0, 3e-30]])
huge = gate("huge", "polygon", 0, 2, points=[[-1e29, -1e29], [1e29, -1e29], [1e29, 1e29], [-2e28, 3e28], [-1e29, 1e29]])
# A nearly horizontal edge (height 1e-120) switches the x prefilter off; results must not change.
flat_edge = gate("flat-edge", "polygon", 2, 3, points=[[0, 0], [1, 1e-120], [1, 1], [0, 1]])
# Closing vertex repeated, plus a repeated and a collinear vertex.
closed = gate("closed", "polygon", 3, 1, points=[[-0.5, -0.5], [0.5, -0.5], [0.5, -0.5], [0.5, 0.0], [0.5, 0.5], [-0.5, 0.5], [-0.5, -0.5]])
closed["visible"] = True  # unknown properties are ignored by both readers



def knife(count):
    """A zigzag whose edge k passes within float64 rounding of a float32 point t_k.

    Whether t_k is left of edge k is decided by the rounding of the specified formula, so
    the fixture tells it apart from algebraically equal variants (another operation order,
    the other edge orientation).
    """
    points = [[0.1234567891234567, -0.9876543212345678]]
    targets = []
    for _ in range(count):
        xi, yi = points[-1]
        sign = 1 if yi < 0 else -1
        ty = f32(yi + sign * rng.uniform(0.05, 0.6))
        tx = f32(xi + rng.uniform(-0.5, 0.5))
        yj = ty + sign * rng.uniform(0.05, 0.6)
        xj = Fraction(xi) + (Fraction(tx) - Fraction(xi)) * (Fraction(yj) - Fraction(yi)) / (Fraction(ty) - Fraction(yi))
        points.append([float(xj), yj])
        targets.append((tx, ty))
    return points, targets


knife_points, knife_targets = knife(200)
knife_gate = gate("knife", "polygon", 3, 0, points=knife_points)

polygons = [square, concave, bowtie, pentagram, big, tiny, huge, flat_edge, closed, knife_gate]


# ----------------------------------------------------------------------------------------
# Rows
# ----------------------------------------------------------------------------------------

rows = []


def add(latent, *, amplitude=None, half=None, valid=True, copy=0):
    latent = list(latent)
    assert len(latent) == COMPONENTS
    rows.append({
        "latent": [float(v) for v in latent],
        "amplitude": float(amplitude if amplitude is not None else round(rng.uniform(0.2, 1.8), 4)),
        "half": int(half if half is not None else len(rows) % 2),
        "valid": bool(valid),
        "copy": int(copy),
    })


def background():
    # Six decimals keep the file small; such values are still rarely float32 values.
    return [round(rng.gauss(0, 1), 6) for _ in range(COMPONENTS)]


def at(axes, values, base=None):
    latent = background() if base is None else list(base)
    for axis, value in zip(axes, values):
        latent[axis] = value
    return latent


def jitter(value, scale):
    return value + rng.choice((-1, 1)) * rng.random() * scale


# Exact vertices, edge points, and corners of every polygon.
for p in polygons:
    axes = (p["axisX"], p["axisY"])
    pts = p["points"]
    n = len(pts)
    step = max(1, n // 16)
    for k in range(0, n, step):
        xi, yi = pts[k]
        xj, yj = pts[(k + 1) % n]
        add(at(axes, (xi, yi)))
        add(at(axes, ((xi + xj) / 2, (yi + yj) / 2)))
        scale = max(abs(xi), abs(yi), abs(xj), abs(yj), 1e-35)
        for _ in range(4):
            t = rng.random()
            x = xi + t * (xj - xi)
            y = yi + t * (yj - yi)
            # Values next to the edge, most of them not float32 values: the rounding and the
            # exact formula decide which side they fall on.
            add(at(axes, (x, y)))
            add(at(axes, (jitter(x, 1e-7 * scale), jitter(y, 1e-7 * scale))))
            add(at(axes, (f32(x), f32(y))))

# Square: horizontal and vertical edges with the half-open rule.
for x, y in [(1, 0), (1, 2), (0, 1), (2, 1), (0, 0), (2, 0), (2, 2), (0, 2), (1, 1), (-0.0, 1), (1, -0.0),
             (1e-45, 1), (1, 1e-45), (2 - 1e-7, 1), (1, 2 - 1e-7), (2, 2 - 1e-7)]:
    add(at((0, 1), (x, y)))

# Rect boundaries.
for x, y in [(-1, 0), (1, 0), (0, -0.5), (0, 0.5), (-1, -0.5), (1, 0.5), (-1.0000000001, 0), (0.9999999999, 0),
             (0.99999997, 0.49999997), (0, 0.50000001), (-0.50000001, -0.50000001)]:
    add(at((0, 1), (x, y)))

# Rounding-sensitive rect and slab values.
for x in (0.1, 0.0999999999, 0.0999999, 0.30000001, 0.30000000999, 0.3, 0.2):
    for y in (-0.7, -0.70000001, 0.2, 0.19999999, 0.0):
        add(at((2, 3), (x, y)))
for v in (-0.25, -0.25000001, -0.2500001, 0.75, 0.74999999, 0.7499999, 0.0, -0.0):
    add(at((3,), (v,)))

# Swapped rect.
for x, y in [(-0.5, -1.5), (0.5, 1.5), (0, 0), (0.4999999, 1.4999999)]:
    add(at((1, 2), (x, y)))

# Non-finite and extreme latents on every gate axis.
specials = [math.nan, math.inf, -math.inf, 1e38, -1e38, 3.5e38, -3.5e38, 3.4028235e38, 1e-45, 1e-46, -1e-45, 1e-40, 1e-30, 2e-30, 5e29, -5e29]
for axis in range(COMPONENTS):
    for value in specials:
        add(at((axis,), (value,), base=[0.5, 0.5, 0.25, 0.25]))
        add(at((axis,), (value,)))
for value in [1e-30, 2e-30, 1e-31, 2.9e-30, 1.5e-30, 1.4999999e-30]:
    for other in [0.0, 1e-30, 1.5e-30, 2.9e-30, 3e-30]:
        add(at((1, 3), (value, other)))
for x, y in [(0, 0), (9.9e28, 0), (-9.9e28, 9.9e28), (1e29, 1e29), (-1e29, -1e29), (0, 3e28), (-2e28, 2.9e28), (5e28, 9.99e28)]:
    add(at((0, 2), (x, y)))
for x, y in [(-0.5, 0), (0.5, 0), (-1e-300, 0), (0, 0), (0.5, 1e-45), (2, 0.5), (-1, 0.5)]:
    add(at((2, 3), (x, y)))

# Random rows inside each polygon's bounding box and a little outside it.
for p in polygons:
    xs = [v[0] for v in p["points"]]
    ys = [v[1] for v in p["points"]]
    width = max(xs) - min(xs)
    height = max(ys) - min(ys)
    for _ in range(40):
        x = rng.uniform(min(xs) - 0.1 * width, max(xs) + 0.1 * width)
        y = rng.uniform(min(ys) - 0.1 * height, max(ys) + 0.1 * height)
        add(at((p["axisX"], p["axisY"]), (x, y)))

# Knife targets and their float32 neighbours.
for tx, ty in knife_targets:
    for x in (tx, float(np.nextafter(np.float32(tx), np.float32(-np.inf))), float(np.nextafter(np.float32(tx), np.float32(np.inf)))):
        add(at((3, 0), (x, ty)))

# Rows that would be members but are symmetry copies, invalid, in an unusual half, or have
# rounding-sensitive amplitudes.
member_like = [row["latent"] for row in rows[:: max(1, len(rows) // 60)]]
for latent in member_like:
    add(latent, copy=1)
    add(latent, copy=2)
    add(latent, valid=False)
add(at((0, 1), (1, 1)), half=-1)
add(at((0, 1), (1, 1)), half=1, copy=1)
for amplitude in (0.1, 0.0999999999, 0.09999999, 1.3, 1.30000001, 1.2999999, 0.0, math.nan, math.inf, -1.0):
    add(at((0, 1), (1, 1)), amplitude=amplitude)
    add(at((0, 1), (0.5, 0.25)), amplitude=amplitude)


# ----------------------------------------------------------------------------------------
# Cases
# ----------------------------------------------------------------------------------------

def selection(gates, **filters):
    return {"gates": gates, "combine": "union", "filters": {"validOnly": True, **filters}}


cases = [
    ("rect", selection([rect])),
    ("square", selection([square])),
    ("overlapping-first-gate", selection([square, rect, concave, slab, rounding_rect])),
    ("inverted", selection([inverted_bowtie, inverted_slab])),
    ("filters", selection([rect, square, rounding_rect], amplitudeMin=0.1, amplitudeMax=1.3, halves=[1])),
    ("filters-both-halves", selection([square], amplitudeMin=0.1, halves=[0, 1])),
    ("self-intersecting-and-large", selection([pentagram, big, bowtie])),
    ("extreme-scales", selection([tiny, huge, flat_edge, closed])),
    ("knife", selection([knife_gate])),
    ("swapped-and-slab", selection([swapped_rect, slab, inverted_bowtie])),
    ("no-gates", selection([])),
    ("all", selection([square, rect, rounding_rect, swapped_rect, concave, bowtie, pentagram, big, slab,
                       inverted_bowtie, inverted_slab, tiny, huge, flat_edge, closed, knife_gate])),
]

# Selections both implementations must refuse.
invalid = [
    ("two-vertices", selection([gate("p", "polygon", 0, 1, points=[[0, 0], [1, 1]])])),
    ("too-many-vertices", selection([gate("p", "polygon", 0, 1, points=[[round(x, 3), round(y, 3)] for x, y in regular(257, 0, 0, 1)])])),
    ("vertex-too-large", selection([gate("p", "polygon", 0, 1, points=[[0, 0], [1e31, 0], [0, 1]])])),
    ("vertex-not-a-pair", selection([gate("p", "polygon", 0, 1, points=[[0, 0], [1, 0, 2], [0, 1]])])),
    ("axis-out-of-range", selection([gate("r", "rect", 0, COMPONENTS, rect={"x0": 0, "x1": 1, "y0": 0, "y1": 1})])),
    ("negative-axis", selection([gate("s", "slab", -1, slab={"lo": 0, "hi": 1})])),
    ("missing-axis-y", selection([gate("r", "rect", 0, rect={"x0": 0, "x1": 1, "y0": 0, "y1": 1})])),
    ("missing-rect", selection([gate("r", "rect", 0, 1)])),
    ("missing-slab", selection([gate("s", "slab", 0)])),
    ("unknown-shape", selection([gate("e", "ellipse", 0, 1)])),
    ("intersection", dict(selection([rect]), combine="intersection")),
    ("valid-only-off", selection([rect], validOnly=False)),
    ("amplitude-too-large", selection([rect], amplitudeMin=1e31)),
    ("too-many-gates", selection([dict(rect, id=f"r{g}") for g in range(256)])),
    ("invert-not-boolean", selection([dict(rect, invert="yes")])),
    ("invert-null", selection([dict(rect, invert=None)])),
    ("halves-not-integers", selection([rect], halves=[0.5])),
    ("filters-not-an-object", dict(selection([rect]), filters=[])),
    ("polygon-without-points", selection([gate("p", "polygon", 0, 1)])),
]


def encode(value):
    if isinstance(value, float) and not math.isfinite(value):
        return "NaN" if math.isnan(value) else ("Infinity" if value > 0 else "-Infinity")
    return value


def main():
    fixture_cases = []
    differs = {"precomputed-slope": 0, "reversed-edges": 0, "no-rounding": 0}

    def precomputed_slope(points, x, y):
        inside = False
        n = len(points)
        for k in range(n):
            xi, yi = points[k]
            xj, yj = points[(k + 1) % n]
            if (yi > y) != (yj > y) and x < xi + (y - yi) * ((xj - xi) / (yj - yi)):
                inside = not inside
        return inside

    def reversed_edges(points, x, y):
        return polygon_contains(list(reversed(points)), x, y)

    for name, sel in cases:
        classes = classify(sel, rows)
        fixture_cases.append({"name": name, "selection": sel, "classes": classes, "counts": counts(sel, rows, classes)})
        for key, kwargs in (("precomputed-slope", {"formula": precomputed_slope}), ("reversed-edges", {"formula": reversed_edges}),
                            ("no-rounding", {"rounding": False})):
            differs[key] += sum(a != b for a, b in zip(classes, classify(sel, rows, **kwargs)))

    # The fixture must be able to tell the specified rules from plausible variants.
    for key, value in differs.items():
        assert value > 0, f"fixture does not distinguish the {key} variant"

    fixture = {
        "about": "Golden rows for pca3d latent-space gates. Generated by make_gates_golden.py from a "
                 "straightforward reference; JS (pca3d-gates.js) and C# (Pca3DGates.cs) must reproduce "
                 "every class and count. Non-finite numbers are written as the strings NaN, Infinity, -Infinity.",
        "componentCount": COMPONENTS,
        "rows": {
            "latents": [[encode(v) for v in row["latent"]] for row in rows],
            "amplitude": [encode(row["amplitude"]) for row in rows],
            "half": [row["half"] for row in rows],
            "valid": [row["valid"] for row in rows],
            "copy": [row["copy"] for row in rows],
        },
        "cases": fixture_cases,
        "invalid": [{"name": name, "selection": sel} for name, sel in invalid],
    }
    path = Path(__file__).with_name("gates-golden.json")
    path.write_text(json.dumps(fixture, separators=(",", ":"), allow_nan=False) + "\n")
    members = sum(sum(c > 0 for c in case["classes"]) for case in fixture_cases)
    print(f"{len(rows)} rows, {len(fixture_cases)} cases, {members} member rows; "
          f"rows decided differently by variants: {differs}; wrote {path}")


if __name__ == "__main__":
    main()
