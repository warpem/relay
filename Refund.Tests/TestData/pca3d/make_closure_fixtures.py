"""Synthetic Beam pca3d results in the generator-closure format, and the round-3 goldens Relay's tests compare with.

    python3 make_closure_fixtures.py                     writes everything below next to this script (numpy only)
    python3 make_closure_fixtures.py --beam-run <pca3d folder> <selection.json> <out.json>
                                                         the same goldens for a real Beam run (not committed)

Model (Beam's format): G symmetry operators h_0 = I, ..., h_{G-1} (closure-vectors.json, Beam's order), K generator maps
V_k, a symmetric mean m, one row per particle with D = G*K site-major latents (column g*K + k = generator k at site g);
the structure at latent z is S(z) = m + sum_g h_g.(sum_k z[g*K + k] V_k), with (h.V)(x) = V(h x) about voxel N // 2.

Written:
  closure-vectors.json   adds derived sections to Beam's groups and re-pose vectors (which it keeps and checks): exact
                         and trilinear (zero outside the box) rotations of small maps, a structure S(z), relabelling
                         index tables and their composition, site-sum float vectors (plain and signed), the sign rule's
                         cases (characters), the Euler port's re-pose results.
  closure/d4/            D4 (G = 8, non-abelian), K = 2, N = 16, 64 particles: pca3d_embedding.npz (no data_embedding
                         and no covariance arrays, to stay small), pca3d_density.npz (orbit closure of 2 fitted Gaussians:
                         M = 16), summary.json (round-3 keys: no canonical_site_operator, no final_gauge.cross_site,
                         cross_site_correlation present), pca3d_particles.star (single particles with full angle priors),
                         the mean, 2 component maps, the mask, pca3d_fsc.tsv. No tilt STAR (closure/c2 has one) and no
                         half maps (Relay reads none). PC1 is local (closure rank 8); PC2 carries D4's A2 character
                         (rank 1, symmetric share 0: its sites move with the signs of the character, so its signed site
                         sum is the informative coordinate and its plain site sum carries nothing).
  closure/c2/            C2 (G = 2), K = 2, N = 12, 96 particles, with an f4 [R, D, D] embedding_covariance; single-particle
                         STAR with partial priors and no rlnClassNumber; tilt STAR with rlnTomoParticleId only (no names)
                         and non-zero rlnTomoSubtomogram angles. PC1 is cooperative (rank 1, share 1); PC2 is local.
  closure-gates-golden.json
                         membership over site relabellings (classes per particle and relabelling), Selected rows of both
                         pose modes in output order, counts, gate means, reference latents, canonicalised gates, and the
                         expected export (re-posed angles and priors, class numbers, tomo names, dropped and appended
                         columns, reference-map samples) for a fixed selection per fixture.

The reference below is deliberately literal (one particle, one relabelling, one gate at a time) and follows the round-3
contract: float32 coordinates; site axis a = g*K + k reads column table[g][w]*K + k under relabelling w; sum axis D + k
reads chi_k(w) * u_k with u_k = float32((sum over g ascending of chi_k(g) * the float32 latent, in float64) / sqrt(G)),
where chi_k(g) = sign(closure_gram_k[g]) (+1 for 0) when closure_rank_k == 1 and those signs are a character of the
group (chi(0) = +1, chi(table[a][b]) = chi(a) chi(b)), else +1 everywhere (the plain site sum); half-open rects and slabs,
even-odd polygons, invert; first gate wins per (particle, relabelling); gates whose axes are all sum axes with chi = +1 are
invariant (one row per particle); repose rows (w, gate) for every owned relabelling (invariant gates at their first owned
w), original rows one per particle at w = 0; re-posing A' = A.h_w^T with RELION's Euler conventions.
"""

import argparse
import json
import math
import struct
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
OPERATOR_TOLERANCE = 1e-4
PERMUTATION_TOLERANCE = 1e-5
FLT_EPSILON = 1.192092896e-07


def f32(value):
    with np.errstate(over="ignore", invalid="ignore"):
        return float(np.float32(value))


# ---------------------------------------------------------------------------------------------------------------------
# Groups (closure-vectors.json holds Beam's operators, tables and exactness; recomputed here and compared)
# ---------------------------------------------------------------------------------------------------------------------

def group_table(ops):
    ops = np.asarray(ops, dtype=np.float64)
    G = len(ops)
    assert np.abs(ops[0] - np.eye(3)).max() < 1e-6, "identity first"
    table = np.zeros((G, G), dtype=int)
    for a in range(G):
        for b in range(G):
            p = ops[a] @ ops[b]
            hits = [c for c in range(G) if np.abs(ops[c] - p).max() < OPERATOR_TOLERANCE]
            assert len(hits) == 1, (a, b, hits)
            table[a, b] = hits[0]
    inverse = np.array([int(np.where(table[a] == 0)[0][0]) for a in range(G)])
    return table, inverse


def signed_permutation(h):
    h = np.asarray(h, dtype=np.float64)
    a = np.abs(h)
    big = a > PERMUTATION_TOLERANCE
    if np.any(big & (np.abs(a - 1) > PERMUTATION_TOLERANCE)):
        return False
    return bool((big.sum(axis=0) == 1).all() and (big.sum(axis=1) == 1).all())


class Group:
    def __init__(self, name, ops):
        self.name = name
        self.ops = np.asarray(ops, dtype=np.float64)
        self.G = len(self.ops)
        self.table, self.inverse = group_table(self.ops)
        self.exact = [signed_permutation(h) for h in self.ops]


# ---------------------------------------------------------------------------------------------------------------------
# Rotation h.V (round-3 brief 1.3): out[iz, iy, ix] = V[q_z, q_y, q_x], q = h p + c, p = (ix - c, iy - c, iz - c)
# ---------------------------------------------------------------------------------------------------------------------

def rotate(volume, h, exact=None):
    """h.V in float64. Signed permutations: exact gather, indices modulo N. Others: trilinear, zero outside the box."""
    v = np.asarray(volume, dtype=np.float64)
    n = v.shape[0]
    c = n // 2
    h = np.asarray(h, dtype=np.float64)
    if exact is None:
        exact = signed_permutation(h)
    iz, iy, ix = np.meshgrid(np.arange(n), np.arange(n), np.arange(n), indexing="ij")
    p = np.stack([ix - c, iy - c, iz - c]).reshape(3, -1).astype(np.float64)
    if exact:
        q = (np.rint(h) @ p).astype(np.int64) + c
        q %= n
        return v[q[2], q[1], q[0]].reshape(n, n, n)
    q = h @ p + c
    f = np.floor(q)
    t = q - f
    f = f.astype(np.int64)

    def at(z, y, x):
        inside = (x >= 0) & (y >= 0) & (z >= 0) & (x < n) & (y < n) & (z < n)
        out = np.zeros(x.shape)
        out[inside] = v[z[inside], y[inside], x[inside]]
        return out

    x0, y0, z0 = f[0], f[1], f[2]
    x1, y1, z1 = x0 + 1, y0 + 1, z0 + 1
    tx, ty, tz = t[0], t[1], t[2]
    c00 = at(z0, y0, x0) + tx * (at(z0, y0, x1) - at(z0, y0, x0))
    c01 = at(z0, y1, x0) + tx * (at(z0, y1, x1) - at(z0, y1, x0))
    c10 = at(z1, y0, x0) + tx * (at(z1, y0, x1) - at(z1, y0, x0))
    c11 = at(z1, y1, x0) + tx * (at(z1, y1, x1) - at(z1, y1, x0))
    c0 = c00 + ty * (c01 - c00)
    c1 = c10 + ty * (c11 - c10)
    return (c0 + tz * (c1 - c0)).reshape(n, n, n)


def structure(mean, components, group, z):
    """S(z) = m + sum_g h_g.(sum_k z[g K + k] V_k), float64."""
    K = len(components)
    out = np.asarray(mean, dtype=np.float64).copy()
    for g in range(group.G):
        coefficients = [float(z[g * K + k]) for k in range(K)]
        if not any(coefficients):
            continue
        w = sum(cf * np.asarray(v, dtype=np.float64) for cf, v in zip(coefficients, components))
        out += rotate(w, group.ops[g], group.exact[g])
    return out


def symmetrize_map(volume, group):
    return sum(rotate(volume, h, e) for h, e in zip(group.ops, group.exact)) / group.G


# ---------------------------------------------------------------------------------------------------------------------
# RELION Euler conventions (euler.cpp, double precision) and re-posing (brief 1.7)
# ---------------------------------------------------------------------------------------------------------------------

def sgn(x):
    return 1.0 if x >= 0 else -1.0


def euler_to_matrix(rot, tilt, psi):
    a, b, g = (math.radians(v) for v in (rot, tilt, psi))
    ca, sa, cb, sb, cg, sg = math.cos(a), math.sin(a), math.cos(b), math.sin(b), math.cos(g), math.sin(g)
    cc, cs, sc, ss = cb * ca, cb * sa, sb * ca, sb * sa
    return [[cg * cc - sg * sa, cg * cs + sg * ca, -cg * sb],
            [-sg * cc - cg * sa, -sg * cs + cg * ca, sg * sb],
            [sc, ss, cb]]


def matrix_to_euler(A):
    abs_sb = math.sqrt(A[0][2] ** 2 + A[1][2] ** 2)
    if abs_sb > 16 * FLT_EPSILON:
        gamma = math.atan2(A[1][2], -A[0][2])
        alpha = math.atan2(A[2][1], A[2][0])
        if abs(math.sin(gamma)) < FLT_EPSILON:
            sign_sb = sgn(-A[0][2] / math.cos(gamma))
        else:
            sign_sb = sgn(A[1][2]) if math.sin(gamma) > 0 else -sgn(A[1][2])
        beta = math.atan2(sign_sb * abs_sb, A[2][2])
    elif sgn(A[2][2]) > 0:
        alpha, beta, gamma = 0.0, 0.0, math.atan2(-A[1][0], A[0][0])
    else:
        alpha, beta, gamma = 0.0, math.pi, math.atan2(A[1][0], -A[0][0])
    return [math.degrees(alpha), math.degrees(beta), math.degrees(gamma)]


def repose(rot, tilt, psi, h):
    A = euler_to_matrix(rot, tilt, psi)
    B = [[sum(A[i][k] * h[j][k] for k in range(3)) for j in range(3)] for i in range(3)]
    return matrix_to_euler(B)


def angle_distance(a, b):
    d = (a - b) % 360.0
    return min(d, 360.0 - d)


# ---------------------------------------------------------------------------------------------------------------------
# Layout, axes, canonical gates (contract 2.2) and membership (2.3, 2.4, 2.5)
# ---------------------------------------------------------------------------------------------------------------------

def closure_character(group, closure):
    """The sign character of one generator (lead decision L1) from Beam's closure statistics {rank, gram}: chi(g) =
    sign(gram[g]) (+1 for 0) when rank == 1 and these signs are a character of the group (chi(0) = +1 and
    chi(table[a][b]) = chi(a) chi(b) for all a, b); otherwise +1 everywhere. Returns (chi, status), status 'none'
    (G = 1, rank != 1, or the statistics unknown or of another length), 'trivial' (rank 1, every sign +), 'signed'
    (rank 1, a non-trivial character) or 'invalid' (rank 1, the signs are not a character: chi = +1)."""
    G = group.G
    ones = [1] * G
    if G == 1 or not closure:
        return ones, "none"
    rank, gram = closure.get("rank"), closure.get("gram")
    if isinstance(rank, bool) or rank != 1 or gram is None or len(gram) != G:
        return ones, "none"
    if any(isinstance(v, bool) or not isinstance(v, (int, float)) or not math.isfinite(v) for v in gram):
        return ones, "none"
    chi = [1 if v >= 0 else -1 for v in gram]
    table = group.table
    if chi[0] != 1 or any(chi[int(table[a][b])] != chi[a] * chi[b] for a in range(G) for b in range(G)):
        return ones, "invalid"
    return chi, ("trivial" if all(c == 1 for c in chi) else "signed")


def closure_characters(group, components):
    """Per generator (chi, status) from summary.json's components[k].{closure_rank, closure_gram}."""
    out = [closure_character(group, {"rank": c.get("closure_rank"), "gram": c.get("closure_gram")}) for c in components]
    return [c for c, _ in out], [s for _, s in out]


class Layout:
    def __init__(self, group, K, characters=None):
        self.group, self.G, self.K, self.D = group, group.G, K, group.G * K
        self.A = self.D + (K if self.G > 1 else 0)
        if characters is None:
            characters = ([[1] * self.G for _ in range(K)], ["none"] * K)
        self.chi, self.status = [list(c) for c in characters[0]], list(characters[1])
        assert len(self.chi) == K and all(len(c) == self.G for c in self.chi)

    def column(self, a, w):
        g, k = divmod(a, self.K)
        return int(self.group.table[g][w]) * self.K + k

    def p(self, w):
        return [self.column(j, w) for j in range(self.D)]

    def site(self, a):
        return None if a is None or a >= self.D else a // self.K

    def signed(self, k):
        return self.status[k] == "signed"

    def flat_characters(self):
        """characters[k * G + g] = chi_k(g) (generator-major, like ClosureGram)."""
        return [c for row in self.chi for c in row]


def site_sum(row, layout, k):
    total = 0.0
    for g in range(layout.G):
        total += layout.chi[k][g] * float(row[g * layout.K + k])
    return f32(total / math.sqrt(layout.G))


def site_sum_float32_accumulation(row, layout, k):
    total = np.float32(0)
    for g in range(layout.G):
        total = np.float32(total + np.float32(layout.chi[k][g]) * np.float32(row[g * layout.K + k]))
    return f32(float(total) / math.sqrt(layout.G))


def gate_axes(gate):
    return [gate["axisX"]] + ([gate["axisY"]] if gate.get("axisY") is not None else [])


def is_invariant(gate, layout):
    return layout.G > 1 and all(a >= layout.D and not layout.signed(a - layout.D) for a in gate_axes(gate))


def is_canonical(gate, layout):
    if layout.G == 1:
        return True
    sites = [layout.site(a) for a in gate_axes(gate) if a < layout.D]
    return not sites or sites[0] == 0


def mirror_geometry(gate, keys):
    """The gate with its geometry negated along the axes in keys ('axisX', 'axisY')."""
    out = json.loads(json.dumps(gate))
    mx, my = "axisX" in keys, "axisY" in keys
    if out["shape"] == "slab":
        if mx:
            out["slab"] = {"lo": -gate["slab"]["hi"], "hi": -gate["slab"]["lo"]}
    elif out["shape"] == "rect":
        r = gate["rect"]
        if mx:
            out["rect"]["x0"], out["rect"]["x1"] = -r["x1"], -r["x0"]
        if my:
            out["rect"]["y0"], out["rect"]["y1"] = -r["y1"], -r["y0"]
    else:
        out["points"] = [[-x if mx else x, -y if my else y] for x, y in gate["points"]]
    return out


def canonicalize(gate, layout):
    """Site s of every site axis becomes table[s][inverse[g*]] (g* = the first site axis' site); a signed sum axis of
    generator k with chi_k(g*) = -1 has its geometry negated (it reads chi_k(g*) times the original's value). Returns the
    gate, the relabelling map w -> w' = table[g*][w] under which the canonical gate contains what the original contained
    at w (exactly, except points on a negated bound or edge), and the negated axis keys."""
    sites = [layout.site(a) for a in gate_axes(gate) if a < layout.D]
    if layout.G == 1 or not sites or sites[0] == 0:
        return json.loads(json.dumps(gate)), list(range(layout.G)), []
    star = sites[0]
    inv = int(layout.group.inverse[star])
    out = json.loads(json.dumps(gate))
    mirrored = []
    for key in ("axisX", "axisY"):
        a = gate.get(key)
        if a is None:
            continue
        if a < layout.D:
            g, k = divmod(a, layout.K)
            out[key] = int(layout.group.table[g][inv]) * layout.K + k
        elif layout.chi[a - layout.D][star] == -1:
            mirrored.append(key)
    if mirrored:
        out = mirror_geometry(out, mirrored)
    return out, [int(layout.group.table[star][w]) for w in range(layout.G)], mirrored


def polygon_contains(points, x, y):
    inside = False
    n = len(points)
    for k in range(n):
        xi, yi = points[k]
        xj, yj = points[(k + 1) % n]
        if (yi > y) != (yj > y) and x < xi + (y - yi) * (xj - xi) / (yj - yi):
            inside = not inside
    return inside


def contains(gate, x, y):
    if not math.isfinite(x):
        return False
    shape = gate["shape"]
    if shape == "slab":
        lo, hi = sorted((gate["slab"]["lo"], gate["slab"]["hi"]))
        inside = lo <= x < hi
    else:
        if not math.isfinite(y):
            return False
        if shape == "rect":
            r = gate["rect"]
            x0, x1 = sorted((r["x0"], r["x1"]))
            y0, y1 = sorted((r["y0"], r["y1"]))
            inside = x0 <= x < x1 and y0 <= y < y1
        else:
            inside = polygon_contains(gate["points"], x, y)
    return inside != bool(gate.get("invert", False))


def eligible(filters, valid, amplitude, half):
    if not valid:
        return False
    a = f32(amplitude)
    if filters.get("amplitudeMin") is not None and not a >= filters["amplitudeMin"]:
        return False
    if filters.get("amplitudeMax") is not None and not a < filters["amplitudeMax"]:
        return False
    return filters.get("halves") is None or half in filters["halves"]


def axis_value(layout, row, sums, a, w):
    if a is None:
        return 0.0
    if a >= layout.D:
        k = a - layout.D
        return layout.chi[k][w] * sums[k]                     # exact negation of a float32 when chi_k(w) = -1
    return f32(row[layout.column(a, w)])


def classify(selection, layout, row):
    sums = [site_sum(row, layout, k) for k in range(layout.K)] if layout.G > 1 else []
    out = []
    for w in range(layout.G):
        cls = 0
        for index, gate in enumerate(selection["gates"]):
            x = axis_value(layout, row, sums, gate["axisX"], w)
            y = axis_value(layout, row, sums, gate.get("axisY"), w)
            if contains(gate, x, y):
                cls = index + 1
                break
        out.append(cls)
    return out


def plan_rows(classes, invariant, poses):
    if not any(classes):
        return []
    if poses == "original":
        return [(0, min(c for c in classes if c))]
    rows, seen = [], set()
    for w, c in enumerate(classes):
        if c == 0 or (invariant[c - 1] and c in seen):
            continue
        seen.add(c)
        rows.append((w, c))
    return rows


def evaluate(selection, layout, data):
    """Everything both languages must reproduce, for both pose modes."""
    gates = selection["gates"]
    for gate in gates:
        assert all(0 <= a < layout.A for a in gate_axes(gate)), gate
        assert is_canonical(gate, layout), ("not canonical", gate)
    invariant = [is_invariant(g, layout) for g in gates]
    n = len(data["latents"])
    classes, elig = [], []
    for i in range(n):
        ok = eligible(selection.get("filters", {}), data["valid"][i], data["amplitude"][i], data["half"][i])
        elig.append(1 if ok else 0)
        classes.append(classify(selection, layout, data["latents"][i]) if ok else [0] * layout.G)
    complement = [i for i in range(n) if elig[i] and not any(classes[i])]
    result = {"invariantGates": invariant, "eligible": elig, "classes": classes, "complementParticles": complement,
              "modes": {}}
    G, D, nG = layout.G, layout.D, len(gates)
    for poses in ("repose", "original"):
        rows = []
        for i in range(n):
            if elig[i]:
                rows += [[i, w, c] for w, c in plan_rows(classes[i], invariant, poses)]
        half = data["half"]
        counts = {"rows": n, "eligible": sum(elig), "union": len(rows), "unionParticles": 0,
                  "complement": len(complement), "perGate": [0] * nG, "perGateParticles": [0] * nG,
                  "unionByHalf": [0, 0], "unionParticlesByHalf": [0, 0],
                  "complementByHalf": [sum(1 for i in complement if half[i] == h) for h in (0, 1)],
                  "perGateByHalf": [[0, 0] for _ in range(nG)]}
        partial = [[[0.0] * D for _ in range(G)] for _ in range(nG)]
        particles, per_gate = set(), [set() for _ in range(nG)]
        for i, w, c in rows:
            counts["perGate"][c - 1] += 1
            if half[i] in (0, 1):
                counts["unionByHalf"][half[i]] += 1
                counts["perGateByHalf"][c - 1][half[i]] += 1
            particles.add(i)
            per_gate[c - 1].add(i)
            for j in range(D):
                partial[c - 1][w][j] += f32(data["latents"][i][j])
        counts["unionParticles"] = len(particles)
        counts["unionParticlesByHalf"] = [sum(1 for i in particles if half[i] == h) for h in (0, 1)]
        counts["perGateParticles"] = [len(s) for s in per_gate]
        assert counts["unionParticles"] + counts["complement"] == counts["eligible"]
        assert counts["union"] == sum(counts["perGate"])
        means, references = [], []
        for c in range(nG):
            total = [0.0] * D
            for w in range(G):
                for j in range(D):
                    total[j] += partial[c][w][layout.column(j, w)]
            m = counts["perGate"][c]
            mean = [t / m for t in total] if m else None
            means.append(mean)
            if mean is None:
                references.append(None)
            elif poses == "original":
                s = []
                for k in range(layout.K):
                    acc = 0.0
                    for g in range(G):
                        acc += mean[g * layout.K + k]
                    s.append(acc / G)
                references.append([s[j % layout.K] for j in range(D)])
            else:
                references.append(mean)
        result["modes"][poses] = {"counts": counts, "rows": rows, "reposedRows": sum(1 for r in rows if r[1] > 0),
                                  "gateMeans": means, "referenceLatents": references}
    return result


# ---------------------------------------------------------------------------------------------------------------------
# Files: MRC, npz, STAR
# ---------------------------------------------------------------------------------------------------------------------

def write_mrc(path, data, pixel):
    data = np.asarray(data, dtype=np.float32)
    nz, ny, nx = data.shape
    header = bytearray(1024)
    struct.pack_into("<3i", header, 0, nx, ny, nz)
    struct.pack_into("<i", header, 12, 2)
    struct.pack_into("<3i", header, 28, nx, ny, nz)
    struct.pack_into("<3f", header, 40, nx * pixel, ny * pixel, nz * pixel)
    struct.pack_into("<3f", header, 52, 90.0, 90.0, 90.0)
    struct.pack_into("<3i", header, 64, 1, 2, 3)
    struct.pack_into("<3f", header, 76, float(data.min()), float(data.max()), float(data.mean()))
    struct.pack_into("<i", header, 108, 20140)
    header[208:212] = b"MAP "
    header[212:216] = bytes([0x44, 0x44, 0, 0])
    struct.pack_into("<f", header, 216, float(data.std()))
    with open(path, "wb") as handle:
        handle.write(bytes(header))
        handle.write(data.astype("<f4").tobytes())


def read_mrc(path):
    raw = Path(path).read_bytes()
    nx, ny, nz, mode = struct.unpack_from("<4i", raw, 0)
    extended = struct.unpack_from("<i", raw, 92)[0]
    assert mode == 2, path
    return np.frombuffer(raw, dtype="<f4", count=nx * ny * nz, offset=1024 + extended).reshape(nz, ny, nx)


def star_float32(value):
    """Shortest text whose float32 is the value (so float32(STAR) == the npz value, as Beam guarantees)."""
    if not math.isfinite(value):
        return "nan" if math.isnan(value) else ("inf" if value > 0 else "-inf")
    return np.format_float_positional(np.float32(value), unique=True, trim="-")


def tokenize(line):
    tokens, i, n = [], 0, len(line)
    while i < n:
        if line[i].isspace():
            i += 1
            continue
        if line[i] in "'\"":
            q = line[i]
            j = line.index(q, i + 1)
            tokens.append(line[i:j + 1])
            i = j + 1
        else:
            j = i
            while j < n and not line[j].isspace():
                j += 1
            tokens.append(line[i:j])
            i = j
    return tokens


def read_particle_block(path):
    """Column names and token rows of the data_particles loop (or the only loop)."""
    lines = Path(path).read_text(encoding="utf-8").splitlines()
    start = next((i for i, l in enumerate(lines) if l.strip() == "data_particles"), None)
    if start is None:
        start = next(i for i, l in enumerate(lines) if l.strip().startswith("data_"))
    i = next(j for j in range(start, len(lines)) if lines[j].strip() == "loop_") + 1
    columns = []
    while lines[i].strip().startswith("_"):
        columns.append(lines[i].split()[0][1:])
        i += 1
    rows = []
    for line in lines[i:]:
        s = line.strip()
        if not s or s.startswith("#"):
            continue
        if s.startswith("data_"):
            break
        rows.append(tokenize(s))
    return columns, rows


# ---------------------------------------------------------------------------------------------------------------------
# Export expectation (contract 2.6)
# ---------------------------------------------------------------------------------------------------------------------

ANGLES = ("rlnAngleRot", "rlnAngleTilt", "rlnAnglePsi")
PRIORS = ("rlnAngleRotPrior", "rlnAngleTiltPrior", "rlnAnglePsiPrior")
SUBTOMO = ("rlnTomoSubtomogramRot", "rlnTomoSubtomogramTilt", "rlnTomoSubtomogramPsi")


def unquote(token):
    return token[1:-1] if len(token) >= 2 and token[0] == token[-1] and token[0] in "'\"" else token


def expected_export(columns, star_rows, layout, evaluation, selection, poses):
    """What Pca3DSelect writes: output columns of both files, and per Selected row its source row, relabelling, class,
    and the values that differ from the source tokens (re-posed angles and priors, the tomo name)."""
    gates = len(selection["gates"])
    reposing = poses == "repose" and layout.G > 1
    source = [c for c in columns if not c.startswith("bmPca3d")]
    dropped = [c for c in columns if c.startswith("bmPca3d")]
    priors_present = [p for p in PRIORS if p in columns]
    repose_priors = reposing and len(priors_present) == 3
    drop_priors = priors_present if reposing and 0 < len(priors_present) < 3 else []
    selected = [c for c in source if c not in drop_priors]
    appended = []
    if gates >= 2 and "rlnClassNumber" not in columns:
        appended.append("rlnClassNumber")
    tilt = "rlnTomoName" in columns
    if reposing and tilt and "rlnTomoParticleName" not in columns:
        assert "rlnTomoParticleId" in columns
        appended.append("rlnTomoParticleName")
    warnings = []
    if reposing and tilt and all(s in columns for s in SUBTOMO):
        if any(float(r[columns.index(s)]) != 0 for r in star_rows for s in SUBTOMO):
            warnings.append("subtomogramAngles")
    index = {c: columns.index(c) for c in columns}
    out_rows = []
    for i, w, c in evaluation["modes"][poses]["rows"]:
        r = star_rows[i]
        entry = {"row": i, "w": w, "class": c if gates >= 2 else None}
        if reposing and w > 0:
            h = layout.group.ops[w]
            entry["angles"] = repose(*(float(r[index[a]]) for a in ANGLES), h)
            if repose_priors:
                entry["priors"] = repose(*(float(r[index[p]]) for p in PRIORS), h)
        if reposing and tilt:
            if "rlnTomoParticleName" in index:
                base = unquote(r[index["rlnTomoParticleName"]])
            else:
                base = unquote(r[index["rlnTomoName"]]) + "/" + unquote(r[index["rlnTomoParticleId"]])
            if w > 0 or "rlnTomoParticleName" not in index:
                entry["tomoParticleName"] = base + (f"/sym{w + 1}" if w > 0 else "")
        out_rows.append(entry)
    return {"poses": poses, "selectedColumns": selected + appended, "complementColumns": source,
            "droppedColumns": dropped + drop_priors, "appendedColumns": appended, "reposedPriors": repose_priors,
            "warnings": warnings, "selected": out_rows, "complement": evaluation["complementParticles"],
            "reposedRows": sum(1 for e in out_rows if e["w"] > 0) if reposing else 0}


def reference_samples(mean, components, layout, latents, voxels):
    out = []
    for z in latents:
        if z is None:
            out.append(None)
            continue
        s = structure(mean, components, layout.group, z)
        flat = s.ravel()
        out.append({"sum": float(flat.sum()), "sumOfSquares": float((flat * flat).sum()),
                    "maxAbs": float(np.abs(flat).max()), "voxels": [float(flat[v]) for v in voxels]})
    return out


# ---------------------------------------------------------------------------------------------------------------------
# Synthetic runs
# ---------------------------------------------------------------------------------------------------------------------

def blob(n, centre, sigma, amplitude=1.0):
    c = n // 2
    iz, iy, ix = np.meshgrid(np.arange(n), np.arange(n), np.arange(n), indexing="ij")
    x, y, z = ix - c - centre[0], iy - c - centre[1], iz - c - centre[2]
    return amplitude * np.exp(-(x * x + y * y + z * z) / (2 * sigma * sigma))


def clear_edges(volume):
    v = np.array(volume, dtype=np.float64)
    v[0, :, :] = 0
    v[:, 0, :] = 0
    v[:, :, 0] = 0
    return v


def soft_sphere(n, radius, edge):
    c = n // 2
    iz, iy, ix = np.meshgrid(np.arange(n), np.arange(n), np.arange(n), indexing="ij")
    r = np.sqrt((ix - c) ** 2 + (iy - c) ** 2 + (iz - c) ** 2)
    m = np.where(r <= radius, 1.0, np.where(r >= radius + edge, 0.0, 0.5 + 0.5 * np.cos(math.pi * (r - radius) / edge)))
    return clear_edges(m)


def closure_statistics(mean, components, mask, group):
    """Beam's closure_report on the published maps (cosine-normalised gram, spectrum, rank >= 0.1 max, overlap,
    energy), float64."""
    w = mask.astype(np.float64)
    wm = mean.astype(np.float64) * w
    norm = float((wm * wm).sum())
    X = []
    for v in components:
        wv = v.astype(np.float64) * w
        X.append(wv - (float((wm * wv).sum()) / norm) * wm)
    orbit = [[rotate(x, h, e).ravel() for x in X] for h, e in zip(group.ops, group.exact)]
    stats = []
    for k in range(len(X)):
        copies = np.array([orbit[g][k] for g in range(group.G)])
        lengths = np.linalg.norm(copies, axis=1)
        matrix = (copies @ copies.T) / np.outer(lengths, lengths)
        values = np.linalg.eigvalsh(0.5 * (matrix + matrix.T))[::-1]
        top = max(values[0], 1e-300)
        others = [j for j in range(len(X)) if j != k]
        overlap = 0.0
        for j in others:
            for g in range(group.G):
                cos = float(orbit[g][j] @ orbit[0][k]) / (np.linalg.norm(orbit[0][k]) * np.linalg.norm(orbit[g][j]))
                overlap = max(overlap, abs(cos))
        stats.append({"masked_energy": float((X[k] ** 2).sum() / norm), "closure_gram": matrix[0].tolist(),
                      "closure_spectrum": np.clip(values / top, 0, None).tolist(),
                      "closure_rank": int((values >= 0.1 * top).sum()), "cross_closure_overlap": overlap})
    return stats


def cross_site_correlation(mu, cov, valid, G, K):
    """Beam's cross_site_correlations of mean(mu mu^T + Sigma) over valid particles: per generator the largest |corr|
    with any generator at another site."""
    if G == 1:
        return [None] * K
    m = mu[valid].astype(np.float64)
    s = cov[valid].astype(np.float64)
    moment = (m[:, :, None] * m[:, None, :] + s).mean(axis=0)
    scale = np.sqrt(np.clip(np.diag(moment), 1e-300, None))
    corr = np.abs(moment / np.outer(scale, scale)).reshape(G, K, G, K)
    out = np.zeros((K, K))
    for g in range(G):
        for h in range(G):
            if g != h:
                out = np.maximum(out, corr[g, :, h, :])
    return [float(out[k].max()) for k in range(K)]


SPEC = {
    # N = 16 at 6 A keeps the 96 A field of view, bands and FSC flags of the original N = 24 at 4 A design.
    "d4": dict(group="D4", K=2, N=16, pixel=6.0, particles=64, seed=404, target=12.0, shells=[8, 8, 6],
               fitted=[0.55, 0.45]),
    "c2": dict(group="C2", K=2, N=12, pixel=4.0, particles=96, seed=202, target=8.0, shells=[6, 6, 2],
               fitted=[0.55, 0.45]),
}


def a2_character(group):
    """D4's A2 character in Beam's orientation: chi(g) = h_g[2][2] (+1 for the rotations about z, -1 for the
    perpendicular two-folds)."""
    return [int(np.rint(h[2][2])) for h in group.ops]


def make_maps(name, group, N):
    c = N // 2
    if name == "d4":
        s = N / 24.0                                  # the geometry of the original N = 24 design, scaled
        m0 = blob(N, (0, 0, 0), 3.2 * s, 1.0) + blob(N, (6 * s, 2 * s, 3 * s), 1.6 * s, 0.6) + \
            blob(N, (3 * s, -5 * s, -2 * s), 1.4 * s, 0.4)
        x1 = blob(N, (7 * s, 3 * s, 3 * s), 1.3 * s, 0.35) - blob(N, (5 * s, 1 * s, 3 * s), 1.3 * s, 0.3)
        x2 = blob(N, (4 * s, 6 * s, -4 * s), 1.5 * s, 0.1)
        # PC2 = D4's A2 projection of x2: h_w.V2 = chi(w) V2.
        v2 = sum(ch * rotate(x2, h, e) for ch, h, e in zip(a2_character(group), group.ops, group.exact))
        maps = [symmetrize_map(m0, group), x1, v2]
        mask = soft_sphere(N, round((c - 4) * s), 2)
    else:
        m0 = blob(N, (0, 0, 0), 1.8, 1.0) + blob(N, (3, 1, 1), 0.9, 0.5)
        x1 = blob(N, (3.5, 1, 1.5), 0.8, 0.3)
        v1 = x1 + rotate(x1, group.ops[1], group.exact[1])
        x2 = blob(N, (-2, 2, -1.5), 0.9, 0.25) - blob(N, (-1.5, 2.5, -2), 0.9, 0.2)
        maps = [symmetrize_map(m0, group), v1, x2]
        mask = soft_sphere(N, c - 2, 1.5)
    maps = [clear_edges(m).astype(np.float32) for m in maps]
    return maps, mask.astype(np.float32)


def fitted_gaussians(name, D, K, group):
    if name == "d4":
        means = np.zeros((2, D))
        means[0, 0] = 1.3                       # PC1 up at site 1 only
        means[1, [0, 2]] = -1.1                 # PC1 down at sites 1 and 2
        for g, ch in enumerate(a2_character(group)):
            means[1, g * K + 1] = 0.5 * ch      # with PC2 along its character: signed site sum 0.5 * 8 / sqrt(8)
        covs = np.array([np.eye(D) * 0.3 ** 2 for _ in range(2)])
        covs[1, 0, 2] = covs[1, 2, 0] = 0.5 * 0.3 ** 2
        covs[0, 1, 3] = covs[0, 3, 1] = -0.4 * 0.3 ** 2
    else:
        means = np.zeros((2, D))
        means[0, [0, 2]] = 1.0                  # cooperative PC1 up at both sites
        means[1, [0, 2]] = -1.0
        means[1, 1] = 0.6
        covs = np.array([np.eye(D) * 0.35 ** 2 for _ in range(2)])
        covs[0, 0, 2] = covs[0, 2, 0] = 0.3 * 0.35 ** 2
    return means, covs


def orbit_closure(fitted, means, covs, layout):
    G, D = layout.G, layout.D
    M = len(fitted) * G
    weights, mus, sigmas = np.zeros(M), np.zeros((M, D)), np.zeros((M, D, D))
    for j in range(len(fitted)):
        for w in range(G):
            i = j * G + w
            p = layout.p(w)
            weights[i] = fitted[j] / G
            mus[i] = means[j][p]
            sigmas[i] = covs[j][np.ix_(p, p)]
    return weights, mus, sigmas


def synthesize(name, groups):
    spec = SPEC[name]
    group = groups[spec["group"]]
    K, N, R = spec["K"], spec["N"], spec["particles"]
    layout = Layout(group, K)
    G, D = layout.G, layout.D
    rng = np.random.default_rng(spec["seed"])
    maps, mask = make_maps(name, group, N)
    means, covs = fitted_gaussians(name, D, K, group)
    weights, mus, sigmas = orbit_closure(spec["fitted"], means, covs, layout)
    choice = rng.choice(len(weights), size=R, p=weights)
    truth = np.array([rng.multivariate_normal(mus[i], sigmas[i]) for i in choice])
    # Latents on a 0.001 grid keep the STAR short (the shortest float32 text is then at most 3 decimals) and put many
    # values exactly on gate bounds.
    embedding = np.round(truth, 3).astype(np.float32)
    model_embedding = np.round(truth + 0.05 * rng.normal(size=truth.shape), 3).astype(np.float32)
    data_embedding = np.round(truth + 0.1 * rng.normal(size=truth.shape), 3).astype(np.float32)
    post = np.eye(D) * 0.04 + 0.01 * np.ones((D, D)) / D
    covariance = np.broadcast_to(post, (R, D, D)).astype(np.float32)
    valid = np.array([not (i % 23 == 7) for i in range(R)])
    special = {"nanParticle": 7, "nanColumn": (G - 1) * K}    # an invalid particle with one NaN latent (last site, PC1)
    embedding[special["nanParticle"], special["nanColumn"]] = np.nan
    half = np.array([(i + (i // 10)) % 2 for i in range(R)], dtype=np.int64)
    amplitude = np.array([round(0.6 + 0.8 * ((i * 37) % R) / R, 4) for i in range(R)])
    amplitude[5] = 0.8                                          # exactly on an amplitudeMin bound
    amplitude_sd = 0.05 + 0.01 * (np.arange(R) % 7)
    rows = np.arange(R, dtype=np.int64)
    npz = {
        "rows": rows, "half": half, "amplitude": amplitude, "amplitude_sd": amplitude_sd, "embedding": embedding,
        "model_embedding": model_embedding, "data_embedding": data_embedding,
        "noise_inflation": np.full(R, 1.5, dtype=np.float64), "log_evidence": 4000 + rng.normal(size=R),
        "held_out_log_evidence": 4000 + rng.normal(size=R), "valid": valid, "operators": group.ops.copy(),
        "latent_site": np.repeat(np.arange(G), K).astype(np.int64),
        "latent_generator": np.tile(np.arange(K), G).astype(np.int64),
    }
    if name == "c2":
        # Beam also writes model_ and data_embedding_covariance; Relay reads none of the three, and one keeps the
        # [R, D, D] header case at a third of the size.
        npz["embedding_covariance"] = covariance
        order = ["rows", "half", "amplitude", "amplitude_sd", "embedding", "embedding_covariance", "model_embedding",
                 "data_embedding", "noise_inflation", "log_evidence", "held_out_log_evidence", "valid", "operators",
                 "latent_site", "latent_generator"]
    else:
        # D4 leaves out model_embedding, data_embedding and the covariance arrays (Relay reads none of them).
        order = ["rows", "half", "amplitude", "amplitude_sd", "embedding", "noise_inflation", "log_evidence",
                 "held_out_log_evidence", "valid", "operators", "latent_site", "latent_generator"]
    npz = {k: npz[k] for k in order}
    # Population mean and covariance of the published (relabel-invariant) mixture.
    pop_mean = weights @ mus
    pop_cov = sum(wt * (s + np.outer(m - pop_mean, m - pop_mean)) for wt, m, s in zip(weights, mus, sigmas))
    J = len(spec["fitted"])
    density = {
        "weights": weights, "means": mus, "covariances": sigmas,
        "orbit_source": (np.arange(J * G) // G).astype(np.int64),
        "orbit_permutation": (np.arange(J * G) % G).astype(np.int64),
        "candidates": np.arange(1, J + 2, dtype=np.int64),
        "held_out_log_likelihood": np.array([-9.0 + 0.1 * c for c in range(J + 1)]),
        "held_out_standard_error": np.array([0.01] * (J + 1)),
        "points": np.array(G * int(valid.sum()), dtype=np.int64), "particles": np.array(int(valid.sum()), dtype=np.int64),
        "noise_inflation_power": np.array(1.0), "population_mean": pop_mean, "population_covariance": pop_cov,
        "inflation_powers": np.array([0.0, 0.5, 1.0]), "inflation_held_out_log_likelihood": np.array([-8.2, -8.1, -8.0]),
    }
    return dict(name=name, spec=spec, group=group, layout=layout, maps=maps, mask=mask, npz=npz, density=density,
                fitted=(means, covs), special=special, covariance=covariance, choice=choice)


def star_rows(run, tilt):
    """Token rows and column names of the run's pca3d_particles.star (input columns, then Beam's)."""
    name, layout, npz = run["name"], run["layout"], run["npz"]
    R, G, K = len(npz["rows"]), layout.G, layout.K
    W = max(2, len(str(G)))
    beam_cols = ["bmPca3dAmplitude"] + [f"bmPca3dSite{g + 1:0{W}d}Latent{k + 1:03d}" for g in range(G) for k in range(K)] \
        + ["bmPca3dValid"]

    def angles(i):
        rot = -180.0 + (i * 47.3) % 360.0
        tilt_ = (i * 13.7) % 180.0
        psi = -180.0 + (i * 71.9 + 11.0) % 360.0
        if i % 31 == 4:
            tilt_ = 0.0                          # gimbal: tilt 0
        if i % 31 == 9:
            tilt_ = 180.0                        # gimbal: tilt 180
        if i % 29 == 3:
            rot = 180.0
        return rot, tilt_, psi

    def fmt(v):
        return f"{v:.6f}"

    rows = []
    if not tilt:
        cols = ["rlnCoordinateX", "rlnCoordinateY", "rlnImageName", "rlnMicrographName", "rlnOpticsGroup", *ANGLES]
        if name == "d4":
            cols += list(PRIORS)
        else:
            cols += ["rlnAngleTiltPrior", "rlnAnglePsiPrior"]
        cols += ["rlnOriginXAngst", "rlnOriginYAngst", "rlnDefocusU"]
        if name == "d4":
            cols.append("rlnClassNumber")
        cols.append("rlnRandomSubset")
        for i in range(R):
            rot, tilt_, psi = angles(i)
            image = f"{i + 1:06d}@Particles/stack_{i // 64 + 1:03d}.mrcs" if i % 5 else \
                f"'{i + 1:06d}@Particles/stack two {i // 64 + 1:03d}.mrcs'"
            v = [f"{100 + 17.25 * i:.1f}", f"{2000 - 9.5 * i:.1f}", image, f"Micrographs/mic_{i // 16 + 1:04d}.mrc",
                 str(1 + i % 2), fmt(rot), fmt(tilt_), fmt(psi)]
            if name == "d4":
                v += [fmt(rot + 2.5), fmt(min(180.0, tilt_ + 1.5)), fmt(psi - 3.0)]
            else:
                v += [fmt(min(180.0, tilt_ + 1.5)), fmt(psi - 3.0)]
            v += [fmt(1.25 * ((i % 9) - 4)), fmt(-0.75 * ((i % 7) - 3)), f"{15000 + 37 * i:.2f}"]
            if name == "d4":
                v.append(str(1 + i % 3))
            v.append(str(int(npz["half"][i]) + 1))
            rows.append(v)
    else:
        # Tilt-series particles (closure/c2 only): rlnTomoParticleId without names (Relay derives TS_nn/id), partial
        # priors, non-zero subtomogram angles (Relay warns), Z origins, no rlnClassNumber.
        assert name == "c2", "only closure/c2 has a tilt-series STAR"
        cols = ["rlnTomoName", "rlnTomoParticleId"]
        cols += ["rlnCoordinateX", "rlnCoordinateY", "rlnCoordinateZ", *ANGLES, "rlnAngleTiltPrior", "rlnAnglePsiPrior",
                 *SUBTOMO, "rlnOriginXAngst", "rlnOriginYAngst", "rlnOriginZAngst", "rlnImageName", "rlnOpticsGroup",
                 "rlnRandomSubset"]
        for i in range(R):
            rot, tilt_, psi = angles(i)
            tomo = f"TS_{i // 40 + 1:02d}"
            ident = [str(i % 40 + 1)]
            sub = [fmt(10.0 * (i % 3)), fmt(5.0 * (i % 2)), "0.000000"]
            rows.append([tomo, *ident, f"{300 + 4.5 * i:.2f}", f"{500 - 2.25 * i:.2f}", f"{120 + 0.75 * i:.2f}",
                         fmt(rot), fmt(tilt_), fmt(psi), fmt(min(180.0, tilt_ + 1.5)), fmt(psi - 3.0), *sub,
                         fmt(0.5 * ((i % 5) - 2)), fmt(-0.25 * ((i % 3) - 1)), fmt(0.75 * ((i % 4) - 1.5)),
                         f"Subtomograms/{tomo}/{i % 40 + 1:06d}_stack2d.mrcs", str(1 + i % 2),
                         str(int(npz["half"][i]) + 1)])
    for i, v in enumerate(rows):
        v.append(repr(float(npz["amplitude"][i])))
        v += [star_float32(float(x)) for x in npz["embedding"][i]]
        v.append("1" if npz["valid"][i] else "0")
    return cols + beam_cols, rows


def write_star(path, columns, rows, tilt, optics_dim):
    lines = []
    if tilt:
        lines += ["# version 50001", "", "data_general", "", "_rlnTomoSubTomosAre2DStacks                       1", ""]
    lines += ["# version 50001", "", "data_optics", "", "loop_", "_rlnOpticsGroup #1", "_rlnOpticsGroupName #2",
              "_rlnAmplitudeContrast #3", "_rlnSphericalAberration #4", "_rlnVoltage #5", "_rlnImagePixelSize #6",
              "_rlnImageSize #7", "_rlnImageDimensionality #8",
              f"1 opticsGroup1 0.1 2.7 300.0 4.0 {optics_dim} 2", f"2 opticsGroup2 0.1 2.7 300.0 4.0 {optics_dim} 2", "",
              "# version 50001", "", "data_particles", "", "loop_"]
    lines += [f"_{c} #{i + 1}" for i, c in enumerate(columns)]
    lines += [" ".join(r) for r in rows]
    Path(path).write_text("\n".join(lines) + "\n", encoding="utf-8")


def write_fsc(path, N, pixel, shells):
    names = ["mean"] + [f"component{k:03d}" for k in range(1, len(shells))]
    lines = ["\t".join(["shell", "resolution_angstrom"] + names), "0\tinf" + "\t" * len(names)]
    for s in range(1, N // 2 + 1):
        values = []
        for c, control in enumerate(shells):
            values.append(repr(float(1.0 / (1.0 + math.exp((s - control - 0.5) * 1.5)) * (0.999 if c == 0 else 0.98))))
        lines.append("\t".join([str(s), repr(N * pixel / s)] + values))
    Path(path).write_text("\n".join(lines) + "\n", encoding="utf-8")


def summary_for(run, outputs, stats, cross):
    spec, layout, npz = run["spec"], run["layout"], run["npz"]
    G, K, D, N, px = layout.G, layout.K, layout.D, spec["N"], spec["pixel"]
    W = max(2, len(str(G)))
    band = N * px / spec["target"]
    R, valid = len(npz["rows"]), int(npz["valid"].sum())
    J = len(spec["fitted"])

    def channel(c):
        return "mean" if c == 0 else f"component{c:03d}"

    fsc = []
    for c, shell in enumerate(spec["shells"]):
        fsc.append({"channel": channel(c), "control_shell": shell, "resolution": N * px / shell if shell else None,
                    "band_limited": shell >= max(2, int(math.floor(band))), "resolved": c == 0 or shell >= 6})
    warnings = ["Noise2Noise trains on the CPU: expect seconds per step, i.e. hours for the full schedule (progress follows)"]
    if G > 4 or D > 32:
        warnings.append(f"{G} symmetry operators x {K} generator(s) give a {D}-dimensional latent per particle; the "
                        f"per-view cost grows as (1 + {D})^2 = {(1 + D) ** 2} and the density fit as {D}-dimensional")
    for c, entry in enumerate(fsc[1:], start=1):
        if not entry["resolved"]:
            warnings.append(f"PC{c} is unresolved (half-set FSC control shell {entry['control_shell']} < 6): its map "
                            f"and latent coordinates describe noise")
    plan = {"modality": "single images", "input": ["particles.star"],
            "reference": "reference.mrc", "mask": "mask.mrc", "particles": R, "particles_in_input": R,
            "half_sets": [int((npz["half"] == 0).sum()), int((npz["half"] == 1).sum())], "half_source": "supplied",
            "working_box": N, "pixel_size": px, "field_of_view": N * px, "initial_band": N * px / 30.0,
            "target_band": band, "target_resolution": spec["target"], "components": K, "symmetry": spec["group"],
            "symmetry_sites": G, "latent_dimension": D, "stages": 12, "stage_epochs": 5, "combined_epochs": 5,
            "density": True, "output": "pca3d", "outputs": outputs}
    config = {"input": "particles.star", "reference": "reference.mrc", "mask": "mask.mrc", "output": "pca3d",
              "project_root": ".", "metadata_dir": None, "max_tilts": None, "cache_dir": None, "components": K,
              "resolution": spec["target"], "initial_resolution": 30.0, "symmetry": spec["group"],
              "particle_diameter": 80.0, "maximum_particles": None, "device": "cpu", "workers": 8, "batch_size": 256,
              "seed": 0, "stages": 12, "stage_epochs": 5, "combined_epochs": 5, "density": True, "dry_run": False,
              "quiet": False, "progress": True}
    components = []
    for k in range(K):
        entry = {"channel": channel(k + 1)}
        entry.update(stats[k])
        entry["cross_site_correlation"] = cross[k]
        components.append(entry)
    timings = {"band": 131.2, "noise2noise": 541.0, "combined": 50.8, "validation": 10.9, "writing": 0.21,
               "density": 218.4, "total": 952.6}
    return {
        "plan": plan, "config": config, "final_band": band, "final_band_resolution": spec["target"],
        "symmetry": {"group": spec["group"], "sites": G, "operators": layout.group.ops.tolist()},
        "latent_layout": {"order": "site-major", "sites": G, "generators": K, "dimension": D,
                          "columns": [{"index": j, "site": j // K + 1, "generator": j % K + 1,
                                       "star": f"bmPca3dSite{j // K + 1:0{W}d}Latent{j % K + 1:03d}"} for j in range(D)]},
        "half_set_fsc": fsc, "components": components, "held_out_evidence_per_particle": 4778.5,
        "split_sample_noise_scale": {"overall": 1.54, "components": 1.55, "amplitude": 1.5, "particles": R, "block": 8.0},
        "split_sample_noise_scale_finer": {"overall": 1.46, "components": 1.46, "amplitude": 1.5, "particles": R,
                                           "block": 4.0},
        "density_noise_inflation": {"block": 8.0, "noise_levels": [-1.68, -1.29], "factors": [1.55, 1.55],
                                    "particles": plan["half_sets"]},
        "valid_embedding_fraction": valid / R, "valid_embeddings": valid, "embedded_particles": R,
        "final_gauge": {"rounds": 9, "remaining": 2.7e-07, "latent_variance": [1.0] * K},
        "density": {"components": J, "mixture_components": J * G, "site_relabellings": G, "points": G * valid,
                    "particles": valid,
                    "held_out_log_likelihood": {str(c): -9.0 + 0.1 * c for c in range(1, J + 2)},
                    "held_out_standard_error": {str(c): 0.01 for c in range(1, J + 2)},
                    "held_out_reference": {"noise_inflation_power": 1.0, "components": J},
                    "noise_inflation_power": 1.0,
                    "inflation_held_out_log_likelihood": {"0": -8.2, "0.5": -8.1, "1": -8.0}},
        "density_skipped": None, "star_latents": "population", "star_latents_reason": None,
        "local_prior_active": [True] * (K + 1),
        "stages": [{"stage": 1, "band": N * px / 30.0, "band_resolution": 30.0, "next_band": band,
                    "control_shells": spec["shells"], "resolutions": [N * px / s if s else None for s in spec["shells"]],
                    "band_limited": [e["band_limited"] for e in fsc], "stop_reason": "band reached the target"}],
        "epochs": [], "fit_seconds": 733.0, "total_seconds": timings["total"], "timings": timings, "warnings": warnings,
        "provenance": {"beam_version": "0.0.1", "python_version": "3.12", "pytorch_version": "2.13.0",
                       "backend": "cpu", "device": "cpu", "note": "synthetic: Relay's make_closure_fixtures.py"},
    }


def tilt_variants(name):
    """STAR variants per fixture: single particles always; tilt-series particles for closure/c2 only (size)."""
    return (False, True) if name == "c2" else (False,)


def write_run(run, folder):
    folder.mkdir(parents=True, exist_ok=True)
    spec, layout = run["spec"], run["layout"]
    K, N, px = layout.K, spec["N"], spec["pixel"]
    with open(folder / "pca3d_embedding.npz", "wb") as handle:
        np.savez(handle, **run["npz"])
    with open(folder / "pca3d_density.npz", "wb") as handle:
        np.savez(handle, **run["density"])
    write_mrc(folder / "pca3d_mean.mrc", run["maps"][0], px)
    for k in range(K):
        write_mrc(folder / f"pca3d_component{k + 1:03d}.mrc", run["maps"][k + 1], px)
    write_mrc(folder / "pca3d_mask.mrc", run["mask"], px)
    write_fsc(folder / "pca3d_fsc.tsv", N, px, spec["shells"])
    for tilt in tilt_variants(run["name"]):
        cols, rows = star_rows(run, tilt)
        write_star(folder / ("pca3d_particles_tilt.star" if tilt else "pca3d_particles.star"), cols, rows, tilt, N)
    stale = folder / "pca3d_particles_tilt.star"
    if True not in tilt_variants(run["name"]) and stale.exists():
        stale.unlink()
    maps32 = [read_mrc(folder / "pca3d_mean.mrc")] + [read_mrc(folder / f"pca3d_component{k + 1:03d}.mrc")
                                                     for k in range(K)]
    stats = closure_statistics(maps32[0], maps32[1:], read_mrc(folder / "pca3d_mask.mrc"), layout.group)
    posterior = run["npz"].get("model_embedding", run["npz"]["embedding"])
    cross = cross_site_correlation(posterior, run["covariance"], run["npz"]["valid"], layout.G, K)
    outputs = ["summary.json", "pca3d_mask.mrc", "pca3d_fsc.tsv", "pca3d_particles.star", "pca3d_embedding.npz",
               "pca3d_mean.mrc"] + [f"pca3d_component{k + 1:03d}.mrc" for k in range(K)] + ["pca3d_density.npz"]
    summary = summary_for(run, outputs, stats, cross)
    (folder / "summary.json").write_text(json.dumps(summary, indent=1) + "\n", encoding="utf-8")
    return maps32, summary


# ---------------------------------------------------------------------------------------------------------------------
# Selections
# ---------------------------------------------------------------------------------------------------------------------

def gate(id_, shape, ax, ay=None, invert=False, **geometry):
    g = {"id": id_, "name": id_, "color": "#eb6834", "shape": shape, "axisX": ax}
    if ay is not None:
        g["axisY"] = ay
    g.update(geometry)
    g["invert"] = invert
    return g


def edge_gates(layout, latents, valid):
    """Slabs on sum axes whose bound is exactly one particle's u_k by the rule, placed so that the float32-accumulated
    alternative falls on the other side of the bound (first such particle in row order). The lower edge uses the plain
    sums, the upper edge the signed ones when the layout has any (d4: PC2), else the plain ones too."""
    def first(generators, wanted):
        for i, row in enumerate(latents):
            if not valid[i] or not all(math.isfinite(v) for v in row):
                continue
            for k in generators:
                u, alt = site_sum(row, layout, k), site_sum_float32_accumulation(row, layout, k)
                if wanted(alt, u):
                    return i, k, u, alt
        return None

    plain = [k for k in range(layout.K) if not layout.signed(k)]
    signed = [k for k in range(layout.K) if layout.signed(k)]
    below = first(plain, lambda alt, u: alt < u)
    above = first(signed or plain, lambda alt, u: alt > u)
    assert below and above, "no particle separates the float rule from float32 accumulation"
    D = layout.D
    i, k, u, alt = below
    lo_gate = gate("sum-edge-lo", "slab", D + k, slab={"lo": u, "hi": u + 0.25})
    j, k2, u2, alt2 = above
    hi_gate = gate("sum-edge-hi", "slab", D + k2, slab={"lo": u2 - 0.25, "hi": alt2})
    return [lo_gate, hi_gate], {
        "lo": {"particle": i, "generator": k, "character": layout.status[k], "rule": u, "float32Accumulation": alt},
        "hi": {"particle": j, "generator": k2, "character": layout.status[k2], "rule": u2, "float32Accumulation": alt2}}


def selections_for(name, layout, latents, valid):
    D, K = layout.D, layout.K
    s1 = lambda k: k                                  # site 1, generator k
    site = lambda g, k: g * K + k
    total = lambda k: D + k
    signed = [k for k in range(K) if layout.signed(k)]
    ks = signed[0] if signed else K - 1               # the signed generator (d4 PC2), else the last one's plain sum
    edges, edge_info = edge_gates(layout, latents, valid)
    sel = {}
    sel["mix"] = {"gates": [
        gate("site-rect", "rect", s1(0), site(1, 0), rect={"x0": 0.6, "x1": 2.5, "y0": -2.5, "y1": 0.4}),
        gate("sum-slab", "slab", total(0), slab={"lo": -2.0, "hi": -0.55}),
        gate("mixed-lasso", "polygon", s1(1), total(0),
             points=[[0.2, -0.6], [1.6, -0.9], [1.9, 0.9], [0.9, 1.4], [0.4, 0.5]] if name == "d4" else
             [[-0.6, 0.4], [0.7, 0.3], [0.9, 1.9], [-0.2, 2.1], [-0.7, 1.2]]),
        gate("site-slab-pc2", "slab", s1(1), slab={"lo": 0.45, "hi": 3.0} if not signed else {"lo": -3.0, "hi": -0.45}),
        gate("not-centre", "rect", s1(0), site(min(2, layout.G - 1), 1), invert=True,
             rect={"x0": -0.55, "x1": 0.55, "y0": -0.55, "y1": 0.55}),
    ], "combine": "union", "filters": {"validOnly": True, "amplitudeMin": 0.8}}
    sel["edges"] = {"gates": edges, "combine": "union", "filters": {"validOnly": True}}
    # An inverted invariant gate: on the plain sums of both generators, or (d4, whose PC2 is signed) on PC1's alone.
    sel["invariant"] = {"gates": [
        gate("not-sum-box", "rect", total(0), total(1), invert=True, rect={"x0": -0.7, "x1": 0.7, "y0": -0.7, "y1": 0.7})
        if not signed else gate("not-sum-slab", "slab", total(0), invert=True, slab={"lo": -0.7, "hi": 0.7}),
    ], "combine": "union", "filters": {"validOnly": True, "amplitudeMax": 1.3}}
    # Gates on a signed sum axis (d4: Sigma+-PC2) are site gates: each relabelling w reads chi(w) * u, so a slab above 0
    # holds the relabellings whose character matches the sign of u (4 of 8 on D4). On c2 the same gates read PC2's plain
    # sum (the slab and the sum box are then invariant). An invariant gate follows the signed ones.
    sel["signed-sum"] = {"gates": [
        gate("signed-up", "slab", total(ks), slab={"lo": 0.7, "hi": 3.0}),
        gate("pc1-by-signed", "rect", s1(0), total(ks), rect={"x0": 0.5, "x1": 2.5, "y0": -0.45, "y1": 0.45}),
        gate("sum-pc1-down", "slab", total(0), slab={"lo": -3.0, "hi": -0.9}),
        gate("not-sums-box", "rect", total(0), total(ks), invert=True,
             rect={"x0": -0.6, "x1": 0.6, "y0": -0.35, "y1": 0.35}),
    ], "combine": "union", "filters": {"validOnly": True}}
    sel["one-site"] = {"gates": [
        gate("site1-up", "rect", s1(0), site(1, 0), rect={"x0": 0.7, "x1": 3.0, "y0": -3.0, "y1": 3.0}),
    ], "combine": "union", "filters": {"validOnly": True, "halves": [0]}}
    # An invariant gate after a site gate: where the site gate owns w = 0, the invariant gate's one row goes to the first
    # relabelling it owns (w* > 0, re-posed).
    sel["sum-after-site"] = {"gates": [
        gate("site1-down", "slab", s1(0), slab={"lo": -3.0, "hi": -0.5}),
        gate("sum-down", "slab", total(0), slab={"lo": -2.5, "hi": -0.3}),
    ], "combine": "union", "filters": {"validOnly": True}}
    sel["export"] = {"gates": [
        gate("Site 1 PC1 up", "rect", s1(0), site(1, 0), rect={"x0": 0.8, "x1": 2.6, "y0": -0.6, "y1": 0.6}),
        gate("Sum PC1 down", "slab", total(0), slab={"lo": -2.4, "hi": -0.9}),
    ] + ([gate("Signed PC2 up", "slab", total(ks), slab={"lo": 0.7, "hi": 3.0})] if signed else []),
        "combine": "union", "filters": {"validOnly": True}}
    for s in sel.values():
        for g in s["gates"]:
            assert is_canonical(g, layout), g
    # Non-canonical gates (as a hand-edited or foreign draft could hold them) and their canonical images.
    last = layout.G - 1
    noncanonical = [
        gate("off-site-rect", "rect", site(last, 0), site(1 if last != 1 else 0, 0), rect={"x0": 0.6, "x1": 2.5, "y0": -2.5, "y1": 0.4}),
        gate("sum-then-site", "polygon", total(0), site(last, 1),
             points=[[-0.6, 0.2], [-0.9, 1.6], [0.9, 1.9], [1.4, 0.9], [0.5, 0.4]]),
        gate("off-site-slab", "slab", site(last, 1), slab={"lo": 0.45, "hi": 3.0}),
    ]
    if signed:
        # A site whose character is -1: the canonical form negates the signed axis' geometry.
        star = max(g for g in range(layout.G) if layout.chi[ks][g] == -1)
        noncanonical += [
            gate("off-site-by-signed", "rect", site(star, 0), total(ks),
                 rect={"x0": 0.4137, "x1": 2.6011, "y0": 0.3171, "y1": 2.9013}),
            gate("signed-then-site", "polygon", total(ks), site(star, 1),
                 points=[[0.3127, -0.6119], [1.7093, -0.9031], [2.1057, 0.8963], [0.9041, 1.4077]]),
        ]
    return sel, noncanonical, edge_info


def literal_particles(gate_, layout, data):
    """Particles with any relabelling inside one gate, and the relabellings, without the canonical-form assertion."""
    hits = []
    for i, row in enumerate(data["latents"]):
        if not data["valid"][i]:
            hits.append([])
            continue
        sums = [site_sum(row, layout, k) for k in range(layout.K)] if layout.G > 1 else []
        ws = [w for w in range(layout.G)
              if contains(gate_, axis_value(layout, row, sums, gate_["axisX"], w),
                          axis_value(layout, row, sums, gate_.get("axisY"), w))]
        hits.append(ws)
    return hits


VOXEL_SAMPLES = 24


def voxel_indices(N):
    rng = np.random.default_rng(N)
    c = N // 2
    fixed = [((c * N) + c) * N + c, ((c * N) + c) * N + c + 3, ((c + 2) * N + c - 3) * N + c + 5]
    return fixed + sorted(int(v) for v in rng.choice(N ** 3, size=VOXEL_SAMPLES - len(fixed), replace=False))


def run_goldens(name, run, maps32, folder, summary):
    # The sign characters of the sum axes come from the run's own closure statistics, as in Relay.
    layout = Layout(run["group"], run["layout"].K, closure_characters(run["group"], summary["components"]))
    npz = run["npz"]
    data = {"latents": [[float(v) for v in row] for row in npz["embedding"]], "valid": [bool(v) for v in npz["valid"]],
            "half": [int(v) for v in npz["half"]], "amplitude": [float(v) for v in npz["amplitude"]]}
    sels, noncanonical, edge_info = selections_for(name, layout, data["latents"], data["valid"])
    cases = {}
    for key, sel in sels.items():
        cases[key] = {"selection": sel, **evaluate(sel, layout, data)}
    canon = []
    for g in noncanonical:
        c, wmap, mirrored = canonicalize(g, layout)
        assert is_canonical(c, layout), g["id"]
        before, after = literal_particles(g, layout, data), literal_particles(c, layout, data)
        assert [bool(b) for b in before] == [bool(a) for a in after], g["id"]
        for i in range(len(before)):
            assert sorted(wmap[w] for w in before[i]) == after[i], (g["id"], i)
        assert any(before), ("a canonicalization case should hold particles", g["id"])
        canon.append({"gate": g, "canonical": c, "relabelling": wmap, "mirrored": mirrored,
                      "particles": [i for i, b in enumerate(before) if b]})
    # The left-sided (transposed-table) relabelling must give other classes on a non-abelian group.
    transposed = Layout(type("T", (), {"G": layout.G, "table": layout.group.table.T, "ops": layout.group.ops,
                                       "exact": layout.group.exact, "inverse": layout.group.inverse})(), layout.K,
                        (layout.chi, layout.status))
    wrong = [classify(cases["mix"]["selection"], transposed, row) if e else [0] * layout.G
             for row, e in zip(data["latents"], cases["mix"]["eligible"])]
    voxels = voxel_indices(run["spec"]["N"])
    exports = {}
    sel = sels["export"]
    for tilt in tilt_variants(name):
        cols, rows = read_particle_block(folder / ("pca3d_particles_tilt.star" if tilt else "pca3d_particles.star"))
        assert len(rows) == len(data["latents"])
        for poses in ("repose", "original"):
            exports[f"{'tilt' if tilt else 'single'}-{poses}"] = expected_export(
                cols, rows, layout, cases["export"], sel, poses)
    references = {poses: reference_samples(maps32[0], maps32[1:], layout,
                                           cases["export"]["modes"][poses]["referenceLatents"], voxels)
                  for poses in ("repose", "original")}
    return {
        "name": name, "folder": f"closure/{name}", "group": layout.group.name, "sites": layout.G,
        "generators": layout.K, "dimension": layout.D, "axes": layout.A, "particles": len(data["latents"]),
        "characters": layout.flat_characters(), "characterStatus": layout.status,
        "nanLatent": run["special"], "edgeGates": edge_info,
        "wrongSideDiffers": wrong != cases["mix"]["classes"], "cases": cases, "canonicalization": canon,
        "export": {"selectionCase": "export", "files": exports, "voxels": voxels, "references": references,
                   "tolerance": "angles modulo 360 to 1e-9 degrees; reference voxels and sums to 1e-5 x maxAbs"},
    }


# ---------------------------------------------------------------------------------------------------------------------
# closure-vectors.json: derived sections
# ---------------------------------------------------------------------------------------------------------------------

def derived_vectors(groups, seed):
    out = {}
    # Euler port against Beam's float64 re-pose results.
    port = []
    for v in seed["reposeVectors"]:
        got = repose(*v["in"], v["operator"])
        err = max(angle_distance(a, b) for a, b in zip(got, v["out"]))
        assert err < 1e-9, (v, got)
        port.append({"group": v["group"], "w": v["w"], "port": got, "maxErrorDegrees": err})
    out["reposePort"] = port
    # Relabelling tables and their composition, D4 and O (K = 2).
    relabel = {}
    for name in ("D4", "O"):
        layout = Layout(groups[name], 2)
        z = [round(0.25 + 1.5 * j, 2) for j in range(layout.D)]
        tables = [layout.p(w) for w in range(layout.G)]
        triples = []
        for v in range(layout.G):
            for w in range(layout.G):
                vw = int(layout.group.table[w][v])
                zv = [z[j] for j in tables[v]]
                assert [zv[j] for j in tables[w]] == [z[j] for j in tables[vw]]
                triples.append([v, w, vw])
        wrong_w = next(w for w in range(layout.G)
                       if [int(layout.group.table[w][g]) for g in range(layout.G)] !=
                       [int(layout.group.table[g][w]) for g in range(layout.G)])
        relabel[name] = {"generators": 2, "z": z, "p": tables,
                         "composition": triples,
                         "wrongSide": {"w": wrong_w, "p": [int(layout.group.table[wrong_w][j // 2]) * 2 + j % 2
                                                           for j in range(layout.D)]}}
    out["relabel"] = relabel
    # Small maps: exact rotations (checked against Beam's Closure.rotate in the scratch seed when present),
    # composition, trilinear with zero outside the box, and a structure S(z).
    rng = np.random.default_rng(5)
    vol6 = rng.normal(size=(6, 6, 6)).astype(np.float32)     # the volume of the scratch seed's Beam check
    index6 = np.arange(216, dtype=np.float64).reshape(6, 6, 6)
    # Exact rotations are gathers: source[i] = the box6 index output voxel i copies (box6's values are distinct), so the
    # rotated map is box6[source], bit for bit.
    exact = []
    for name, w in (("D4", 1), ("D4", 5), ("O", 7), ("O", 13)):
        g = groups[name]
        source = rotate(index6, g.ops[w], True).ravel().astype(np.int64)
        assert np.array_equal(vol6.ravel()[source], rotate(vol6, g.ops[w], True).ravel())
        exact.append({"group": name, "w": w, "source": source.tolist()})
    assert len(set(vol6.ravel().tolist())) == 216
    if "beamRotateCheck" in seed:
        b = seed["beamRotateCheck"]
        assert np.array_equal(np.array(b["volume"], dtype=np.float32).reshape(6, 6, 6), vol6)
        for e in exact:
            got = vol6.ravel()[e["source"]].astype(float).tolist()
            assert got == b["rotated"][e["group"]][str(e["w"])], ("beam rotate", e["group"], e["w"])
    O = groups["O"]
    composed = rotate(rotate(vol6, O.ops[7], True), O.ops[13], True)
    assert np.array_equal(composed, rotate(vol6, O.ops[int(O.table[7][13])], True))
    composed_source = rotate(rotate(index6, O.ops[7], True), O.ops[13], True).ravel().astype(np.int64)
    assert np.array_equal(vol6.ravel()[composed_source], composed.ravel())
    trilinear = []
    for name in ("C3", "D3", "T"):
        g = groups[name]
        w = next(i for i, e in enumerate(g.exact) if not e)
        trilinear.append({"group": name, "w": w, "exactOperators": [i for i, e in enumerate(g.exact) if e],
                          "rotated": rotate(vol6, g.ops[w], False).ravel().tolist()})
    constant = np.ones((8, 8, 8), dtype=np.float32)
    c3 = rotate(constant, groups["C3"].ops[1], False)
    # D4 structure on 6^3 maps: symmetric mean, K = 2 generators, a 16-value latent.
    D4 = groups["D4"]
    mean6 = symmetrize_map(rng.normal(size=(6, 6, 6)).astype(np.float32), D4).astype(np.float32)
    comps6 = [rng.normal(size=(6, 6, 6)).astype(np.float32) for _ in range(2)]
    z16 = [round(float(v), 6) for v in rng.normal(size=16)]
    s = structure(mean6, comps6, D4, z16)
    layout = Layout(D4, 2)
    for w in range(D4.G):
        zw = [z16[j] for j in layout.p(w)]
        assert np.allclose(rotate(structure(mean6, comps6, D4, zw), D4.ops[w], True), s, atol=1e-12)
    out["rotation"] = {
        "about": "Maps flat [z][y][x] (index (iz*N + iy)*N + ix), c = N // 2, (h.V)(x) = V(h x): out[iz, iy, ix] = "
                 "V[q_z, q_y, q_x] with q = h (ix - c, iy - c, iz - c) + c. Signed permutations: exact, indices mod N "
                 "(Beam's own result, bit for bit); exact and composition entries give source[i], the box6 index that "
                 "output voxel i copies, so the expected map is box6[source]. Others: trilinear in float64, zero "
                 "outside the box. Composition: h_w.(h_g.V) = (h_g h_w).V.",
        "box6": vol6.astype(float).ravel().tolist(), "exact": exact,
        "composition": {"group": "O", "g": 7, "w": 13, "gw": int(O.table[7][13]), "source": composed_source.tolist()},
        "trilinear": trilinear,
        "trilinearConstant": {"group": "C3", "w": 1, "box": 8, "corner": float(c3[0, 0, 0]), "centre": float(c3[4, 4, 4]),
                              "zeroVoxels": int((c3 == 0).sum()), "oneVoxels": int((np.abs(c3 - 1) < 1e-12).sum())},
        "structure": {"group": "D4", "generators": 2, "mean": mean6.astype(float).ravel().tolist(),
                      "components": [c.astype(float).ravel().tolist() for c in comps6], "z": z16,
                      "S": s.ravel().tolist(),
                      "about": "S(z) = m + sum_g h_g.(sum_k z[g*2 + k] V_k); h_w.S(z[p_w]) = S(z) for every w"},
    }
    # Site-sum float rule: rows where float32 accumulation or multiplying by 1/sqrt(G) would differ.
    sums = []
    for name in ("C2", "D4", "O"):
        layout = Layout(groups[name], 2)
        rng2 = np.random.default_rng(layout.G)
        found = []
        while len(found) < 4:
            row = rng2.normal(scale=1.3, size=layout.D).astype(np.float32).astype(float).tolist()
            u, alt = site_sum(row, layout, 0), site_sum_float32_accumulation(row, layout, 0)
            if u != alt:
                found.append({"row": row, "u0": u, "float32Accumulation": alt})
        sums.append({"group": name, "generators": 2, "cases": found})
    out["siteSums"] = {"about": "u_k = float32((sum over g ascending of the row's float32 values at g*K + k, in float64)"
                                " / sqrt(G)); every case differs from float32 accumulation", "groups": sums}
    out["characters"] = character_cases(groups)
    # Signed sums: one generator (K = 1) whose closure statistics give a non-trivial character.
    signed_sums = []
    for name in ("C2", "D4", "O"):
        group = groups[name]
        chi = next(c for c in one_dim_characters(group) if any(v < 0 for v in c))
        closure = [{"rank": 1, "gram": [float(v) for v in chi]}]
        layout = Layout(group, 1, ([chi], ["signed"]))
        assert closure_character(group, closure[0]) == (chi, "signed")
        rng2 = np.random.default_rng(100 + layout.G)
        found = []
        while len(found) < 4:
            row = rng2.normal(scale=1.3, size=layout.D).astype(np.float32).astype(float).tolist()
            u, alt = site_sum(row, layout, 0), site_sum_float32_accumulation(row, layout, 0)
            if u != alt:
                found.append({"row": row, "u0": u, "float32Accumulation": alt})
        signed_sums.append({"group": name, "generators": 1, "closure": closure, "characters": chi, "cases": found})
    out["signedSiteSums"] = {"about": "u_0 = float32((sum over g ascending of chi(g) * the row's float32 value at g, in "
                                      "float64) / sqrt(G)), chi from the closure statistics given; every case differs "
                                      "from float32 accumulation of chi(g) * value", "groups": signed_sums}
    return out


def one_dim_characters(group):
    """Every real one-dimensional character (signs) of a group: by enumeration up to 12 operators, else the trivial one
    and, for signed-permutation groups, the parity of the underlying axis permutation when that is a character."""
    G, table = group.G, group.table

    def valid(chi):
        return chi[0] == 1 and all(chi[int(table[a][b])] == chi[a] * chi[b] for a in range(G) for b in range(G))

    if G <= 12:
        found = []
        for bits in range(1 << (G - 1)):
            chi = [1] + [-1 if bits >> (g - 1) & 1 else 1 for g in range(1, G)]
            if valid(chi):
                found.append(chi)
        return found
    found = [[1] * G]
    if all(group.exact):
        parity = []
        for h in group.ops:
            perm = [int(np.argmax(np.abs(h[i]))) for i in range(3)]
            inversions = sum(1 for i in range(3) for j in range(i + 1, 3) if perm[i] > perm[j])
            parity.append(-1 if inversions % 2 else 1)
        if valid(parity) and any(v < 0 for v in parity):
            found.append(parity)
    return found


def character_cases(groups):
    """The sign rule (lead decision L1) on hand-made closure statistics: valid characters of every small group, signs
    that are not a character, exact zeros, other ranks, unknown statistics."""
    rng = np.random.default_rng(17)

    def gram_of(chi):
        return [1.0] + [float(c * round(float(rng.uniform(0.55, 0.99)), 4)) for c in chi[1:]]

    cases = []

    def add(group, closure, note):
        chi, status = closure_character(groups[group], closure)
        cases.append({"group": group, "closure": closure, "characters": chi, "status": status, "note": note})

    add("C1", {"rank": 1, "gram": [1.0]}, "one site: no sum axis")
    add("C2", {"rank": 1, "gram": [1.0, 0.888]}, "symmetric, rank 1 (c2coop PC1)")
    add("C2", {"rank": 1, "gram": [1.0, -0.93]}, "anti-symmetric, rank 1")
    add("C2", {"rank": 2, "gram": [1.0, -0.006]}, "independent sites")
    for name in ("C3", "C4", "C6", "D2", "D3", "D4", "T", "O"):
        for chi in one_dim_characters(groups[name]):
            add(name, {"rank": 1, "gram": gram_of(chi)},
                "trivial character" if all(c == 1 for c in chi) else "non-trivial character")
    d4 = groups["D4"]
    a2 = a2_character(d4)
    flipped = list(a2)
    flipped[3] = -flipped[3]
    add("D4", {"rank": 1, "gram": gram_of(flipped)}, "A2 with one sign flipped: not a character")
    zero_plus = gram_of(a2)
    zero_plus[next(g for g in range(1, 8) if a2[g] == 1)] = 0.0
    add("D4", {"rank": 1, "gram": zero_plus}, "A2 with an exact 0 where chi = +1 (0 counts as +1)")
    zero_minus = gram_of(a2)
    zero_minus[next(g for g in range(1, 8) if a2[g] == -1)] = 0.0
    add("D4", {"rank": 1, "gram": zero_minus}, "A2 with an exact 0 where chi = -1: not a character")
    add("D4", {"rank": 8, "gram": [1.0] + [-0.006] * 7}, "local generator (rank 8)")
    add("D4", {"rank": 1, "gram": None}, "statistics unknown")
    add("D4", {"rank": None, "gram": gram_of(a2)}, "rank unknown")
    add("D4", {"rank": 1, "gram": [1.0, -0.9]}, "statistics of another group size")
    add("T", {"rank": 1, "gram": gram_of([1, -1] * 6)}, "alternating signs: not a character")
    add("I", {"rank": 1, "gram": gram_of([1] * 60)}, "trivial character")
    add("I", {"rank": 1, "gram": gram_of([1, 1, -1] * 20)}, "I has no non-trivial sign character")
    for c in cases:
        if "not a character" in c["note"]:
            assert c["status"] == "invalid", c
    return {"about": "chi(g) = sign(gram[g]) (+1 for 0) when rank == 1 and these signs are a character of the group "
                     "(chi(0) = +1 and chi(table[a][b]) = chi(a) chi(b)); otherwise +1 everywhere. status: none (one "
                     "site, rank != 1, statistics unknown or of another length), trivial, signed, invalid (rank 1 but "
                     "not a character).", "cases": cases}


# ---------------------------------------------------------------------------------------------------------------------

def load_groups(seed):
    groups = {}
    for name, g in seed["groups"].items():
        group = Group(name, g["operators"])
        assert group.table.tolist() == g["table"], name
        assert group.inverse.tolist() == g["inverse"], name
        assert group.exact == g["exact"], name
        groups[name] = group
    return groups


def main_fixtures(seed_path):
    seed = json.loads(Path(seed_path).read_text(encoding="utf-8"))
    groups = load_groups(seed)
    vectors = {"about": "Beam's point groups (beam.symmetry.point_group_rotations: float32 values stored as float64, "
                        "identity first, acting on (x, y, z) column vectors) with table[a][b] = index of h_a h_b, "
                        "inverse[a] (table[a][inverse[a]] = 0), exact (signed permutation); re-pose vectors: "
                        "(rot, tilt, psi)' = RELION Euler_matrix2angles(Euler_angles2matrix(in) . h_w^T), degrees, "
                        "expected = Beam's float64 path (compare modulo 360 to 1e-9 degrees); relabelling "
                        "z'[g K + k] = z[table[g][w] K + k] and z[p_v][p_w] = z[p_(table[w][v])]. Derived sections "
                        "written by make_closure_fixtures.py.",
               "groups": seed["groups"], "reposeVectors": seed["reposeVectors"]}
    vectors.update(derived_vectors(groups, seed))
    (HERE / "closure-vectors.json").write_text(json.dumps(vectors, separators=(",", ":")) + "\n", encoding="utf-8")
    golden = {"about": "Written by make_closure_fixtures.py; see its docstring. classes[i][w] = 1 + the first gate "
                       "containing particle i under relabelling w (0: none or not eligible); rows = [particle, w, gate] "
                       "in output order.", "fixtures": []}
    expected_status = {"d4": ["none", "signed"], "c2": ["trivial", "none"]}
    for name in ("d4", "c2"):
        run = synthesize(name, groups)
        folder = HERE / "closure" / name
        maps32, summary = write_run(run, folder)
        fixture = run_goldens(name, run, maps32, folder, summary)
        assert fixture["characterStatus"] == expected_status[name], (name, fixture["characterStatus"])
        if name == "d4":
            assert fixture["characters"][run["layout"].G:] == a2_character(run["group"])
        golden["fixtures"].append(fixture)
    (HERE / "closure-gates-golden.json").write_text(json.dumps(golden, separators=(",", ":")) + "\n", encoding="utf-8")
    for fx in golden["fixtures"]:
        print(fx["name"], "characters", fx["characterStatus"], "wrongSideDiffers", fx["wrongSideDiffers"])
        for key, case in fx["cases"].items():
            m = case["modes"]
            print(f"  {key:15s} invariant {case['invariantGates']} repose rows {m['repose']['counts']['perGate']}"
                  f" particles {m['repose']['counts']['perGateParticles']} reposed {m['repose']['reposedRows']}"
                  f" | original {m['original']['counts']['perGate']} complement {m['repose']['counts']['complement']}")


def main_beam_run(folder, selection_path, out_path, seed_path):
    """Goldens for a real Beam run (c2coop): counts, classes, rows, means, references, re-posed angles."""
    folder = Path(folder)
    seed = json.loads(Path(seed_path).read_text(encoding="utf-8"))
    groups = load_groups(seed)
    summary = json.loads((folder / "summary.json").read_text(encoding="utf-8"))
    ops = np.load(folder / "pca3d_embedding.npz")["operators"]
    group = next(g for g in groups.values() if g.G == len(ops) and np.abs(g.ops - ops).max() < 1e-6)
    K = summary["latent_layout"]["generators"]
    layout = Layout(group, K, closure_characters(group, summary["components"]))
    print("characters", layout.status, layout.flat_characters())
    e = np.load(folder / "pca3d_embedding.npz")
    data = {"latents": e["embedding"].astype(float).tolist(), "valid": [bool(v) for v in e["valid"]],
            "half": [int(v) for v in e["half"]], "amplitude": [float(v) for v in e["amplitude"]]}
    selection = json.loads(Path(selection_path).read_text(encoding="utf-8"))["selection"]
    result = evaluate(selection, layout, data)
    cols, rows = read_particle_block(folder / "pca3d_particles.star")
    maps = [read_mrc(folder / "pca3d_mean.mrc")] + [read_mrc(folder / f"pca3d_component{k + 1:03d}.mrc")
                                                   for k in range(K)]
    voxels = voxel_indices(maps[0].shape[0])
    out = {"selection": selection, "group": group.name, "sites": layout.G, "generators": K, **result,
           "export": {p: expected_export(cols, rows, layout, result, selection, p) for p in ("repose", "original")},
           "voxels": voxels,
           "references": {p: reference_samples(maps[0], maps[1:], layout, result["modes"][p]["referenceLatents"], voxels)
                          for p in ("repose", "original")}}
    Path(out_path).write_text(json.dumps(out, separators=(",", ":")) + "\n", encoding="utf-8")
    for p in ("repose", "original"):
        print(p, out["modes"][p]["counts"], "reposed", out["modes"][p]["reposedRows"])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--seed", default=str(HERE / "closure-vectors.json"),
                        help="JSON with Beam's groups and re-pose vectors (default: closure-vectors.json here)")
    parser.add_argument("--beam-run", nargs=3, metavar=("FOLDER", "SELECTION", "OUT"))
    args = parser.parse_args()
    if args.beam_run:
        main_beam_run(*args.beam_run, args.seed)
    else:
        main_fixtures(args.seed)
