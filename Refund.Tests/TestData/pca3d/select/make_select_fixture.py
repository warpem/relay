"""Write the pca3d export fixture that Refund.Tests/Jobs/Pca3DSelectTests.cs reads.

Two small beam pca3d results, laid out as beam writes them (pca3d_particles.star, pca3d_embedding.npz, the mean and
component maps), and expected.json with what exporting two selections of each must produce, from the straightforward
reference below (one row and one gate at a time, the rules of Refund/Utils/Pca3DGates.cs):

- sym/: 40 particles under a 2-fold symmetry, a row per copy (80 rows, copy 0, 1, 0, 1, ...), K = 3. Some copy-0 rows
  are invalid, one has a NaN latent, halves alternate, amplitudes span 0.7 to 1.3. The STAR has a scalar data_general
  block, data_optics, and data_particles with quoted image names, the input's rlnClassNumber and rlnRandomSubset, and
  beam's bmPca3dSymmetryCopy, bmPca3dAmplitude, bmPca3dLatent001..003 and bmPca3dValid.
- c1/: 30 particles without symmetry: no 'copy' array, no bmPca3dSymmetryCopy and no rlnClassNumber column.

Every value follows a closed formula. Run with: python3 make_select_fixture.py [output directory, default: here]
Needs numpy only.
"""

import json
import math
import struct
import sys
from pathlib import Path

import numpy as np

COMPONENTS = 3
BOX = 8
PIXEL = 4.0


def f32(value):
    with np.errstate(over="ignore"):
        return float(np.float32(value))


# ---------------------------------------------------------------------------------------------------------------------
# Reference membership rules (as Refund/Utils/Pca3DGates.cs and Refund/wwwroot/js/pca3d-gates.js)
# ---------------------------------------------------------------------------------------------------------------------

def polygon_contains(points, x, y):
    inside = False
    n = len(points)
    for k in range(n):
        xi, yi = points[k]
        xj, yj = points[(k + 1) % n]
        if (yi > y) != (yj > y) and x < xi + (y - yi) * (xj - xi) / (yj - yi):
            inside = not inside
    return inside


def gate_contains(gate, latent):
    x = f32(latent[gate["axisX"]])
    if not math.isfinite(x):
        return False
    if gate["shape"] == "slab":
        lo, hi = sorted((gate["slab"]["lo"], gate["slab"]["hi"]))
        inside = lo <= x < hi
    else:
        y = f32(latent[gate["axisY"]])
        if not math.isfinite(y):
            return False
        if gate["shape"] == "rect":
            x0, x1 = sorted((gate["rect"]["x0"], gate["rect"]["x1"]))
            y0, y1 = sorted((gate["rect"]["y0"], gate["rect"]["y1"]))
            inside = x0 <= x < x1 and y0 <= y < y1
        else:
            inside = polygon_contains(gate["points"], x, y)
    return inside != gate["invert"]


def eligible(filters, valid, copy, amplitude, half):
    if not valid or copy != 0:
        return False
    a = f32(amplitude)
    if "amplitudeMin" in filters and not (a >= filters["amplitudeMin"]):
        return False
    if "amplitudeMax" in filters and not (a < filters["amplitudeMax"]):
        return False
    return "halves" not in filters or half in filters["halves"]


def evaluate(selection, rows):
    """Per row: -1 when not eligible, else the class (0 for no gate). Counts as the explorer shows them."""
    gates = selection["gates"]
    g = len(gates)
    counts = {"rows": 0, "eligible": 0, "union": 0, "complement": 0, "perGate": [0] * g,
              "unionByHalf": [0, 0], "complementByHalf": [0, 0], "perGateByHalf": [[0, 0] for _ in range(g)]}
    sums = [[0.0] * COMPONENTS for _ in range(g)]
    classes = []
    for row in rows:
        if not eligible(selection["filters"], row["valid"], row["copy"], row["amplitude"], row["half"]):
            classes.append(-1)
            if row["copy"] == 0:
                counts["rows"] += 1
            continue
        cls = 0
        for index, gate in enumerate(gates):
            if gate_contains(gate, row["latent"]):
                cls = index + 1
                break
        classes.append(cls)
        counts["rows"] += 1
        counts["eligible"] += 1
        h = row["half"]
        if cls:
            counts["union"] += 1
            counts["perGate"][cls - 1] += 1
            if h in (0, 1):
                counts["unionByHalf"][h] += 1
                counts["perGateByHalf"][cls - 1][h] += 1
            for k in range(COMPONENTS):
                sums[cls - 1][k] += f32(row["latent"][k])
        else:
            counts["complement"] += 1
            if h in (0, 1):
                counts["complementByHalf"][h] += 1
    means = [[s / counts["perGate"][i] if counts["perGate"][i] else 0.0 for s in sums[i]] for i in range(g)]
    return classes, counts, means


# ---------------------------------------------------------------------------------------------------------------------
# Data
# ---------------------------------------------------------------------------------------------------------------------

def latent(p, copy):
    z = [1.6 * math.sin(0.9 * p + 0.3), 1.4 * math.cos(1.3 * p + 0.7), 0.9 * math.sin(2.1 * p + 1.1)]
    if copy:
        z = [-z[1], z[0], -z[2]]
    return z


def make_rows(particles, copies, invalid, nan_latent):
    rows = []
    for p in range(particles):
        for c in range(copies):
            z = latent(p, c)
            if c == 0 and p == nan_latent:
                z[1] = float("nan")
            rows.append({
                "particle": p, "copy": c, "half": p % 2,
                "amplitude": 0.7 + 0.6 * ((p * 7) % particles) / (particles - 1),
                "valid": not (p in invalid and c == 0) and not (p == 5 and c == 1),
                "latent": z,
            })
    return rows


def write_npz(path, rows, with_copy):
    arrays = {
        "rows": np.arange(len(rows), dtype=np.int64),
        "copy": np.array([r["copy"] for r in rows], dtype=np.int64),
        "half": np.array([r["half"] for r in rows], dtype=np.int64),
        "amplitude": np.array([r["amplitude"] for r in rows], dtype=np.float64),
        "embedding": np.array([r["latent"] for r in rows], dtype=np.float64).reshape(len(rows), COMPONENTS),
        "valid": np.array([r["valid"] for r in rows], dtype=bool),
    }
    if not with_copy:
        del arrays["copy"]
    with open(path, "wb") as handle:
        np.savez(handle, **arrays)


def star_number(value):
    return "nan" if math.isnan(value) else repr(float(value))


def write_star(path, rows, symmetric):
    lines = []
    if symmetric:
        lines += ["# version 30001", "", "data_general", "", "_rlnTomoSubTomosAre2DStacks                       1",
                  "_rlnFixtureComment          'scalar block, copied as it is'", ""]
    lines += ["# version 30001", "", "data_optics", "", "loop_", "_rlnOpticsGroup #1", "_rlnOpticsGroupName #2",
              "_rlnImagePixelSize #3", "_rlnImageSize #4", "_rlnImageDimensionality #5",
              "1 opticsGroup1 4.000000 64 2", "2 opticsGroup2 4.000000 64 2", "", "# version 30001", "",
              "data_particles", "", "loop_"]
    columns = ["rlnImageName", "rlnMicrographName", "rlnOpticsGroup", "rlnAngleRot", "rlnAngleTilt"]
    if symmetric:
        columns.append("rlnClassNumber")
    columns.append("rlnRandomSubset")
    if symmetric:
        columns.append("bmPca3dSymmetryCopy")
    columns += ["bmPca3dAmplitude"] + [f"bmPca3dLatent{k + 1:03d}" for k in range(COMPONENTS)] + ["bmPca3dValid"]
    lines += [f"_{name} #{i + 1}" for i, name in enumerate(columns)]
    for r in rows:
        p, c = r["particle"], r["copy"]
        image = f"{p + 1:06d}@stacks/particles_001.mrcs" if p % 2 == 0 else f"'{p + 1:06d}@stacks/stack two.mrcs'"
        values = [image, f"micrographs/mic_{p // 10 + 1:03d}.mrc", str(p % 2 + 1),
                  repr(round(12.5 * p - 180.0 + 90.0 * c, 6)), repr(round(3.5 * p + 7.25, 6))]
        if symmetric:
            values.append(str(p % 3 + 1))
        values.append(str(r["half"] + 1))
        if symmetric:
            values.append(str(c + 1))
        values += [star_number(r["amplitude"])] + [star_number(v) for v in r["latent"]] + ["1" if r["valid"] else "0"]
        lines.append(" ".join(values))
    Path(path).write_text("\n".join(lines) + "\n", encoding="utf-8")


def map_values(channel):
    """A channel's 8^3 map (0 is the mean), float32, index (z, y, x) as MRC stores it."""
    z, y, x = np.meshgrid(np.arange(BOX), np.arange(BOX), np.arange(BOX), indexing="ij")
    if channel == 0:
        values = 1.0 + 0.05 * x - 0.03 * y + 0.02 * z
    else:
        values = 0.1 * np.sin(0.7 * channel * x + 0.4 * y - 0.3 * z + channel) + 0.01 * channel
    return values.astype(np.float32)


def write_mrc(path, data):
    nz, ny, nx = data.shape
    header = bytearray(1024)
    struct.pack_into("<3i", header, 0, nx, ny, nz)
    struct.pack_into("<i", header, 12, 2)
    struct.pack_into("<3i", header, 28, nx, ny, nz)
    struct.pack_into("<3f", header, 40, nx * PIXEL, ny * PIXEL, nz * PIXEL)
    struct.pack_into("<3f", header, 52, 90.0, 90.0, 90.0)
    struct.pack_into("<3i", header, 64, 1, 2, 3)
    struct.pack_into("<3f", header, 76, float(data.min()), float(data.max()), float(data.mean()))
    struct.pack_into("<i", header, 88, 1)
    struct.pack_into("<i", header, 108, 20140)
    header[208:212] = b"MAP "
    header[212:216] = bytes([0x44, 0x44, 0, 0])
    struct.pack_into("<f", header, 216, float(data.std()))
    with open(path, "wb") as handle:
        handle.write(bytes(header))
        handle.write(data.astype("<f4").tobytes())


SELECTIONS = {
    "one": {
        "gates": [{"id": "g1", "name": "Lobe", "color": "#eb6834", "shape": "rect", "axisX": 0, "axisY": 1,
                   "rect": {"x0": -0.5, "x1": 1.7, "y0": -1.0, "y1": 0.9}, "invert": False}],
        "combine": "union", "filters": {"validOnly": True},
    },
    "three": {
        "gates": [
            {"id": "g1", "name": "Lasso", "color": "#eb6834", "shape": "polygon", "axisX": 0, "axisY": 2,
             "points": [[-1.2, -0.9], [0.4, -1.0], [1.1, 0.2], [0.2, 0.95], [-0.9, 0.6]], "invert": False},
            {"id": "g2", "name": "Swapped rectangle", "color": "#1baf7a", "shape": "rect", "axisX": 1, "axisY": 0,
             "rect": {"x0": 0.3, "x1": -1.5, "y0": 1.8, "y1": -0.2}, "invert": False},
            {"id": "g3", "name": "Not a slab", "color": "#eda100", "shape": "slab", "axisX": 2,
             "slab": {"lo": 0.5, "hi": -0.4}, "invert": True},
        ],
        "combine": "union", "filters": {"validOnly": True, "amplitudeMin": 0.8, "amplitudeMax": 1.25, "halves": [0]},
    },
}

VOXELS = [0, 7, 73, 219, 365, 511]


def main():
    root = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).resolve().parent
    maps = [map_values(channel) for channel in range(COMPONENTS + 1)]
    sets = {
        "sym": make_rows(40, 2, invalid={3, 17, 29}, nan_latent=11),
        "c1": make_rows(30, 1, invalid={4, 21}, nan_latent=9),
    }
    expected = {"about": "Written by make_select_fixture.py; see its docstring.", "componentCount": COMPONENTS,
                "box": BOX, "pixelSize": PIXEL, "voxels": VOXELS, "sets": {}}
    for name, rows in sets.items():
        folder = root / name
        folder.mkdir(parents=True, exist_ok=True)
        write_star(folder / "pca3d_particles.star", rows, symmetric=name == "sym")
        write_npz(folder / "pca3d_embedding.npz", rows, with_copy=name == "sym")
        for channel, values in enumerate(maps):
            write_mrc(folder / ("pca3d_mean.mrc" if channel == 0 else f"pca3d_component{channel:03d}.mrc"), values)
        cases = {}
        for key, selection in SELECTIONS.items():
            classes, counts, means = evaluate(selection, rows)
            assert all(n > 0 for n in counts["perGate"]), (name, key, counts)
            references = []
            for mean in means:
                flat = maps[0].astype(np.float64).ravel().copy()
                for k in range(COMPONENTS):
                    flat += mean[k] * maps[k + 1].astype(np.float64).ravel()
                references.append([float(flat[v]) for v in VOXELS])
            cases[key] = {"selection": selection, "classes": classes, "counts": counts, "gateMeans": means,
                          "referenceVoxels": references}
        expected["sets"][name] = {"rows": len(rows), "cases": cases}
    (root / "expected.json").write_text(json.dumps(expected, indent=1) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
