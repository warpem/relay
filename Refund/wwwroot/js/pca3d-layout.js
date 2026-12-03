/**
 * The latent layout of a Beam pca3d run: G symmetry sites × K generators = D latent columns (site-major: column
 * g·K + k is generator k at site g), the point group's operators and table, the generators' sign characters, and the
 * explorer's axes. Pure (no DOM, no worker globals, no imports), so pages, workers and node:test share it.
 * Refund/Utils/Pca3DSymmetry.cs implements the same rules in C#.
 *
 * Axes: a < D is latent column a ("s{g+1}PC{k+1}", or "PC{k+1}" when G = 1); when G > 1, a = D + k is the sum axis of
 * generator k, u_k = (Σ_g χ_k(g)·z[g·K + k]) / √G ("ΣPC{k+1}", or "Σ±PC{k+1}" when χ_k is not trivial).
 * A = D + (G > 1 ? K : 0) axes in all.
 *
 * Sign characters (lead decision L1): χ_k(g) = sign(closure_gram_k[g]) (+1 for 0) when closure_rank_k is 1 and these
 * signs are a character of the group (χ(0) = +1, χ(table[a][b]) = χ(a)·χ(b)); otherwise χ_k ≡ +1 (the plain site sum).
 * A generator of closure rank 1 changes the structure only through Σ_g χ(g)·z_g, whether its sites move together
 * (χ trivial) or with the signs of a non-trivial character.
 *
 * Relabelling w (re-posing a particle so that its site w becomes site 1, A' = A·h_wᵀ) maps latent column
 * j = g·K + k to p_w[j] = table[g][w]·K + k: z'[j] = z[p_w[j]]. table[a][b] is the index of h_a·h_b. A sum axis
 * reads χ_k(w)·u_k under relabelling w (an exact negation where χ_k(w) = −1), so sums with a trivial character are
 * the same for every relabelling and signed sums change sign.
 *
 * Canonical gates and plots (round 3, contract §2.2): with G > 1 the first site axis of a gate or plot pair reads site 1.
 * A pair (s_a, s_b) shows exactly the points of (s_1, s_c), c = table[b][inverse[a]], so nothing is lost, and re-posing
 * a match then puts the matched state at site 1.
 */

/** Two operators are the same when every entry differs by less than this (beam's Closure rule). */
export const OPERATOR_TOLERANCE = 1e-4;

/** Entries within this of 0 or ±1 make an operator a signed permutation (an exact voxel permutation). */
export const PERMUTATION_TOLERANCE = 1e-5;

/**
 * Sign-character statuses of a generator: 'none' (one site, closure rank other than 1, or no closure statistics),
 * 'trivial' (rank 1, every sign +), 'signed' (rank 1, a non-trivial character), 'invalid' (rank 1, but the signs are
 * not a character of the group: the plain site sum is used).
 */
export const CHARACTER_STATUSES = Object.freeze(['none', 'trivial', 'signed', 'invalid']);

const IDENTITY = Object.freeze([[1, 0, 0], [0, 1, 0], [0, 0, 1]]);

function fail(message) {
    throw new Error(`pca3d layout: ${message}`);
}

/** Operators as G nested 3×3 arrays of numbers, from nested arrays or a flat array of 9·G values (row-major). */
export function operatorList(operators) {
    if (operators == null) return [IDENTITY];
    if (typeof operators.length !== 'number' || operators.length === 0) fail('operators must be a non-empty list');
    if (typeof operators[0] === 'number') {
        if (operators.length % 9 !== 0) fail('a flat operator list needs 9 values per operator');
        return Array.from({ length: operators.length / 9 }, (_, g) =>
            [0, 1, 2].map(i => [0, 1, 2].map(j => Number(operators[g * 9 + i * 3 + j]))));
    }
    return Array.from(operators, (h, g) => {
        if (!h || h.length !== 3 || [0, 1, 2].some(i => !h[i] || h[i].length !== 3))
            fail(`operator ${g} must be 3×3`);
        return [0, 1, 2].map(i => [0, 1, 2].map(j => Number(h[i][j])));
    });
}

function product(a, b) {
    return [0, 1, 2].map(i => [0, 1, 2].map(j => a[i][0] * b[0][j] + a[i][1] * b[1][j] + a[i][2] * b[2][j]));
}

function distance(a, b) {
    let d = 0;
    for (let i = 0; i < 3; i++) for (let j = 0; j < 3; j++) d = Math.max(d, Math.abs(a[i][j] - b[i][j]));
    return d;
}

/** Whether every entry is within PERMUTATION_TOLERANCE of 0 or ±1 with one nonzero per row and column. */
export function isSignedPermutation(h) {
    const rows = [0, 0, 0], cols = [0, 0, 0];
    for (let i = 0; i < 3; i++) for (let j = 0; j < 3; j++) {
        const a = Math.abs(h[i][j]);
        if (a <= PERMUTATION_TOLERANCE) continue;
        if (Math.abs(a - 1) > PERMUTATION_TOLERANCE) return false;
        rows[i]++;
        cols[j]++;
    }
    return rows.every(r => r === 1) && cols.every(c => c === 1);
}

/**
 * table[a·G + b] = the index c with max|h_c − h_a·h_b| < OPERATOR_TOLERANCE (exactly one), and inverse[a] = the b
 * with table[a·G + b] = 0. Throws unless the operators are a group with the identity first.
 */
export function groupTable(operators) {
    const ops = operatorList(operators);
    const G = ops.length;
    if (distance(ops[0], IDENTITY) >= 1e-6) fail('the first operator must be the identity');
    const table = new Int32Array(G * G);
    for (let a = 0; a < G; a++) for (let b = 0; b < G; b++) {
        const p = product(ops[a], ops[b]);
        let found = -1;
        for (let c = 0; c < G; c++) {
            if (distance(ops[c], p) < OPERATOR_TOLERANCE) {
                if (found >= 0) fail(`operators ${found} and ${c} coincide`);
                found = c;
            }
        }
        if (found < 0) fail(`h_${a}·h_${b} is not one of the operators: they are not a group`);
        table[a * G + b] = found;
    }
    const inverse = new Int32Array(G);
    for (let a = 0; a < G; a++) {
        let b = 0;
        while (table[a * G + b] !== 0) b++;
        inverse[a] = b;
    }
    return { table, inverse };
}

/** Whether chi (G values of ±1) is a character of the group: chi[0] = +1 and chi[table[a][b]] = chi[a]·chi[b]. */
export function isCharacter({ sites: G, table }, chi) {
    if (!chi || chi.length !== G || chi[0] !== 1) return false;
    for (let g = 0; g < G; g++) if (chi[g] !== 1 && chi[g] !== -1) return false;
    for (let a = 0; a < G; a++) for (let b = 0; b < G; b++)
        if (chi[table[a * G + b]] !== chi[a] * chi[b]) return false;
    return true;
}

/**
 * The sign character of one generator from Beam's closure statistics ({rank, gram}, as summary.json's closure_rank and
 * closure_gram): chi[g] = sign(gram[g]) (+1 for 0) when rank is 1 and those signs are a character of the group,
 * otherwise +1 everywhere. groupLike is a layout or {sites, table}. → { character: Int8Array(G), status }
 */
export function closureCharacter(groupLike, closure) {
    const G = groupLike.sites;
    const ones = new Int8Array(G).fill(1);
    if (G === 1 || closure == null || closure.rank !== 1) return { character: ones, status: 'none' };
    const gram = closure.gram;
    if (!gram || typeof gram.length !== 'number' || gram.length !== G) return { character: ones, status: 'none' };
    const chi = new Int8Array(G);
    for (let g = 0; g < G; g++) {
        const v = gram[g];
        if (typeof v !== 'number' || !Number.isFinite(v)) return { character: ones, status: 'none' };
        chi[g] = v >= 0 ? 1 : -1;
    }
    if (!isCharacter(groupLike, chi)) return { character: ones, status: 'invalid' };
    return { character: chi, status: chi.every(c => c === 1) ? 'trivial' : 'signed' };
}

/**
 * The layout of a run: { format, symmetry, sites G, generators K, dimension D, axisCount A, operators (nested,
 * frozen), table Int32Array(G·G), inverse Int32Array(G), exact Uint8Array(G), characters Int8Array(K·G)
 * (characters[k·G + g] = χ_k(g)), characterStatus (K statuses, frozen), signed Uint8Array(K) }. format is 'closure'
 * (one row per particle, G·K latents), 'copies' (an older Beam: one row per symmetry copy, shown by copy 0 with G = 1
 * here) or 'plain' (no symmetry information: G = 1). closure: null, or K entries {rank, gram} (null entries allowed)
 * giving each generator's sign character; without it every character is trivial.
 */
export function makeLayout({ format = 'closure', symmetry = null, operators = null, generators, closure = null }) {
    if (!Number.isInteger(generators) || generators < 1) fail('generators must be a positive integer');
    if (!['closure', 'copies', 'plain'].includes(format)) fail(`unknown format ${JSON.stringify(format)}`);
    const ops = format === 'closure' ? operatorList(operators) : [IDENTITY];
    const { table, inverse } = groupTable(ops);
    const G = ops.length, K = generators, D = G * K;
    if (closure != null && (typeof closure.length !== 'number' || closure.length !== K))
        fail(`closure statistics must list ${K} generators`);
    const characters = new Int8Array(K * G);
    const status = [];
    const signed = new Uint8Array(K);
    for (let k = 0; k < K; k++) {
        const { character, status: s } = closureCharacter({ sites: G, table }, closure?.[k] ?? null);
        characters.set(character, k * G);
        status.push(s);
        signed[k] = s === 'signed' ? 1 : 0;
    }
    return Object.freeze({
        format,
        symmetry,
        sites: G,
        generators: K,
        dimension: D,
        axisCount: D + (G > 1 ? K : 0),
        operators: Object.freeze(ops.map(h => Object.freeze(h.map(r => Object.freeze(r))))),
        table,
        inverse,
        exact: Uint8Array.from(ops, h => (isSignedPermutation(h) ? 1 : 0)),
        characters,
        characterStatus: Object.freeze(status),
        signed
    });
}

/** A one-site layout of `components` latent columns (C1, an older copy-format run, or tests). */
export function singleSiteLayout(components, format = 'plain') {
    return makeLayout({ format, generators: components });
}

/** p_w: Int32Array(D) with p_w[g·K + k] = table[g][w]·K + k, so that z'[j] = z[p_w[j]]. */
export function relabelIndex(layout, w) {
    const { sites: G, generators: K, table } = layout;
    if (!Number.isInteger(w) || w < 0 || w >= G) fail(`relabelling ${w} is out of range for ${G} sites`);
    const p = new Int32Array(G * K);
    for (let g = 0; g < G; g++) for (let k = 0; k < K; k++) p[g * K + k] = table[g * G + w] * K + k;
    return p;
}

/**
 * { kind: 'site', site, generator, signed: false } for a < D, { kind: 'sum', site: null, generator, signed } for a sum
 * axis (signed: its character is not trivial).
 */
export function axisKind(layout, a) {
    if (!Number.isInteger(a) || a < 0 || a >= layout.axisCount)
        fail(`axis ${a} is out of range for ${layout.axisCount} axes`);
    const D = layout.dimension, K = layout.generators;
    if (a < D) return { kind: 'site', site: Math.floor(a / K), generator: a % K, signed: false };
    return { kind: 'sum', site: null, generator: a - D, signed: layout.signed[a - D] === 1 };
}

/** 'PC1' (G = 1), 's2PC1', 'ΣPC1' (plain site sum) or 'Σ±PC2' (signed by a non-trivial character). */
export function axisLabel(layout, a) {
    const { kind, site, generator, signed } = axisKind(layout, a);
    if (kind === 'sum') return `${signed ? 'Σ±' : 'Σ'}PC${generator + 1}`;
    return layout.sites === 1 ? `PC${generator + 1}` : `s${site + 1}PC${generator + 1}`;
}

/** 1-based sites where generator k's character is + and −. → { plus: number[], minus: number[] } */
export function characterSites(layout, k) {
    const G = layout.sites, plus = [], minus = [];
    for (let g = 0; g < G; g++) (layout.characters[k * G + g] === 1 ? plus : minus).push(g + 1);
    return { plus, minus };
}

/** "1–4, 7, 9" from sorted 1-based site numbers (runs of three or more as ranges). */
export function siteList(sites) {
    const parts = [];
    for (let i = 0; i < sites.length;) {
        let j = i;
        while (j + 1 < sites.length && sites[j + 1] === sites[j] + 1) j++;
        if (j - i >= 2) parts.push(`${sites[i]}–${sites[j]}`);
        else for (let t = i; t <= j; t++) parts.push(String(sites[t]));
        i = j + 1;
    }
    return parts.join(', ');
}

/** The tooltip of a signed sum axis (lead decision L1), null for every other axis. */
export function axisTooltip(layout, a) {
    const { kind, generator: k, signed } = axisKind(layout, a);
    if (kind !== 'sum' || !signed) return null;
    const { plus, minus } = characterSites(layout, k);
    return `Site sum signed by PC${k + 1}'s symmetry character: + at sites ${siteList(plus)}, − at sites ` +
        `${siteList(minus)}; for a generator whose sites move oppositely this is the informative coordinate`;
}

/** Latent column that site axis a reads under relabelling w: table[g][w]·K + k; −1 for a sum axis. */
export function axisColumn(layout, a, w) {
    const { kind, site, generator } = axisKind(layout, a);
    if (kind === 'sum') return -1;
    return layout.table[site * layout.sites + w] * layout.generators + generator;
}

/** The factor a sum axis' value takes under relabelling w: χ_k(w) (±1); 1 for site axes. */
export function axisSign(layout, a, w = 0) {
    const { kind, generator: k } = axisKind(layout, a);
    return kind === 'sum' ? layout.characters[k * layout.sites + w] : 1;
}

/**
 * The sum axis value of generator k of one latent row, exactly as gates compare it: the float64 sum of
 * χ_k(g)·(row value at column g·K + k) for g = 0, 1, …, G − 1 in that order, divided by Math.sqrt(G), rounded to
 * float32. Under relabelling w the axis reads χ_k(w) times this value.
 */
export function siteSum(row, layout, k) {
    const { sites: G, generators: K, characters } = layout;
    let sum = 0;
    for (let g = 0; g < G; g++) sum += characters[k * G + g] * Number(row[g * K + k]);
    return Math.fround(sum / Math.sqrt(G));
}

/** The K sum-axis columns u_k of float32 latent columns (Float32Array[D]), by siteSum's rule (relabelling 0). */
export function siteSumColumns(latents, layout) {
    const { sites: G, generators: K, dimension: D, characters } = layout;
    if (latents.length !== D) fail(`expected ${D} latent columns, got ${latents.length}`);
    const n = D ? latents[0].length : 0, root = Math.sqrt(G);
    return Array.from({ length: K }, (_, k) => {
        const out = new Float32Array(n);
        for (let i = 0; i < n; i++) {
            let sum = 0;
            for (let g = 0; g < G; g++) sum += characters[k * G + g] * latents[g * K + k][i];
            out[i] = sum / root;
        }
        return out;
    });
}

/**
 * Where latent z (float64, D values) lies on axis a under relabelling w (default 0): a site axis reads
 * z[axisColumn(a, w)], a sum axis χ_k(w)·(Σ_g χ_k(g)·z[g·K + k]) / √G. No float32 rounding: for pins, walks and
 * readouts; gates use siteSum / siteSumColumns.
 */
export function axisValue(layout, z, a, w = 0) {
    const { kind, generator: k } = axisKind(layout, a);
    if (kind === 'site') return Number(z[axisColumn(layout, a, w)]);
    const { sites: G, generators: K, characters } = layout;
    let sum = 0;
    for (let g = 0; g < G; g++) sum += characters[k * G + g] * Number(z[g * K + k]);
    return characters[k * G + w] * (sum / Math.sqrt(G));
}

/** sym(z)[g·K + k] = (Σ_g' z[g'·K + k]) / G (float64, g' ascending): the latent of the group-averaged structure. */
export function symmetrize(z, layout) {
    const { sites: G, generators: K } = layout;
    const out = new Float64Array(G * K);
    for (let k = 0; k < K; k++) {
        let sum = 0;
        for (let g = 0; g < G; g++) sum += Number(z[g * K + k]);
        const mean = sum / G;
        for (let g = 0; g < G; g++) out[g * K + k] = mean;
    }
    return out;
}

/**
 * The minimum-norm latent reproducing displayed axis values: shown = [{ axis, value }] (at most one entry per
 * axis; values as read at relabelling 0). Site axes set their column; a sum axis value u of generator k sets every
 * site g of k that no site axis sets to χ_k(g)·(u·√G − Σ_{shown sites g'} χ_k(g')·value_{g'}) / free. Every other
 * coordinate is 0.
 */
export function minNormLatent(layout, shown) {
    const { sites: G, generators: K, dimension: D, characters } = layout;
    const z = new Float64Array(D);
    const fixed = new Uint8Array(D);
    for (const { axis, value } of shown) {
        if (axisKind(layout, axis).kind !== 'site') continue;
        z[axis] = Number(value);
        fixed[axis] = 1;
    }
    for (const { axis, value } of shown) {
        const { kind, generator: k } = axisKind(layout, axis);
        if (kind !== 'sum') continue;
        let rest = Number(value) * Math.sqrt(G), free = 0;
        for (let g = 0; g < G; g++) {
            if (fixed[g * K + k]) rest -= characters[k * G + g] * z[g * K + k];
            else free++;
        }
        if (free === 0) continue;
        for (let g = 0; g < G; g++) if (!fixed[g * K + k]) z[g * K + k] = characters[k * G + g] * (rest / free);
    }
    return z;
}

/**
 * The axis as a linear functional of z at relabelling 0: { columns: Int32Array, weights: Float64Array } (one-hot, or
 * χ_k(g)/√G on generator k's G columns), for density marginals.
 */
export function axisFunctional(layout, a) {
    const { kind, generator: k } = axisKind(layout, a);
    if (kind === 'site') return { columns: Int32Array.of(a), weights: Float64Array.of(1) };
    const { sites: G, generators: K, characters } = layout;
    return {
        columns: Int32Array.from({ length: G }, (_, g) => g * K + k),
        weights: Float64Array.from({ length: G }, (_, g) => characters[k * G + g] / Math.sqrt(G))
    };
}

function usedAxes(gateOrPair) {
    return [gateOrPair.axisX, gateOrPair.axisY].filter(a => a != null && a >= 0);
}

/**
 * Whether a gate is invariant (G > 1 and every axis it uses is a sum axis whose character is trivial): its containment
 * is the same for every relabelling, and it writes one row per particle.
 */
export function isInvariantGate(layout, gate) {
    if (layout.sites === 1) return false;
    const axes = usedAxes(gate);
    return axes.length > 0 && axes.every(a => {
        const { kind, signed } = axisKind(layout, a);
        return kind === 'sum' && !signed;
    });
}

/** Whether a gate or axis pair ({axisX, axisY}) reads site 1 first, or only sum axes. Always true when G = 1. */
export function isCanonicalGate(layout, gate) {
    if (layout.sites === 1) return true;
    for (const a of usedAxes(gate)) {
        const { kind, site } = axisKind(layout, a);
        if (kind === 'site') return site === 0;
    }
    return true;
}

function negatedGeometry(gate, mirrorX, mirrorY) {
    const out = { ...gate };
    if (gate.shape === 'slab' && gate.slab) {
        if (mirrorX) out.slab = { ...gate.slab, lo: -gate.slab.hi, hi: -gate.slab.lo };
    } else if (gate.shape === 'rect' && gate.rect) {
        const r = gate.rect;
        out.rect = { ...r };
        if (mirrorX) { out.rect.x0 = -r.x1; out.rect.x1 = -r.x0; }
        if (mirrorY) { out.rect.y0 = -r.y1; out.rect.y1 = -r.y0; }
    } else if (gate.points) {
        out.points = gate.points.map(([x, y]) => [mirrorX ? -x : x, mirrorY ? -y : y]);
    }
    return out;
}

/**
 * The canonical form of a gate or axis pair: with g* the site of its first site axis, every site axis' site s becomes
 * table[s][inverse[g*]]; a signed sum axis of generator k with χ_k(g*) = −1 has its geometry negated (slab and rect
 * bounds negated and swapped, polygon coordinates negated), because the canonical form reads χ_k(g*) times the
 * original's value. Every other field is kept. Each particle keeps its membership (except points exactly on a negated
 * bound or edge), and the original's relabelling w corresponds to relabellingMap[w] = table[g*][w] of the canonical
 * form. → { gate (a new object), relabellingMap: Int32Array(G), mirrored: ('axisX' | 'axisY')[] }
 */
export function canonicalizeGate(layout, gate) {
    const G = layout.sites, K = layout.generators;
    let star = 0;
    for (const a of usedAxes(gate)) {
        const { kind, site } = axisKind(layout, a);
        if (kind === 'site') { star = site; break; }
    }
    const relabellingMap = Int32Array.from({ length: G }, (_, w) => layout.table[star * G + w]);
    if (star === 0) return { gate: { ...gate }, relabellingMap, mirrored: [] };
    const inv = layout.inverse[star];
    const mirrored = [];
    const map = (a, key) => {
        if (a == null || a < 0) return a;
        const { kind, site, generator } = axisKind(layout, a);
        if (kind === 'site') return layout.table[site * G + inv] * K + generator;
        if (layout.characters[generator * G + star] === -1) mirrored.push(key);
        return a;
    };
    let out = { ...gate, axisX: map(gate.axisX, 'axisX') };
    if ('axisY' in gate) out.axisY = map(gate.axisY, 'axisY');
    if (mirrored.length) out = negatedGeometry(out, mirrored.includes('axisX'), mirrored.includes('axisY'));
    return { gate: out, relabellingMap, mirrored };
}

/**
 * Beam's closure statistics give the symmetric (trivial-irrep) share of a generator as the mean of closure_gram; a
 * displayed diagnostic (its cards), not a decision rule.
 */
export function symmetricShare(closure) {
    const gram = closure?.gram;
    if (!gram || typeof gram.length !== 'number' || gram.length === 0) return null;
    let sum = 0;
    for (const v of gram) {
        if (typeof v !== 'number' || !Number.isFinite(v)) return null;
        sum += v;
    }
    return sum / gram.length;
}

/**
 * Whether generator k's sites move as one (decision C as amended by L1): G > 1, closure rank 1 and a valid character,
 * trivial or signed. Its (signed) site sum then carries the signal and a per-site coordinate shows noise.
 */
export function sitesMoveAsOne(layout, k) {
    const s = layout.characterStatus[k];
    return layout.sites > 1 && (s === 'trivial' || s === 'signed');
}

/**
 * The axis that carries a generator's signal, for default axes and component walks: its sum axis D + k when its
 * sites move as one (sitesMoveAsOne); otherwise site 1 (axis k).
 */
export function informativeAxis(layout, k) {
    return sitesMoveAsOne(layout, k) ? layout.dimension + k : k;
}

/**
 * The hover plane of a displayed pair: minNormLatent(layout, [{axisX, x}, {axisY, y}]) = x·cx + y·cy exactly
 * (it is linear in the shown values). axisY null: cy = 0. → { cx: Float64Array(D), cy: Float64Array(D) }
 */
export function planeCoefficients(layout, axisX, axisY = null) {
    const shown = v => (axisY == null || axisY < 0
        ? [{ axis: axisX, value: v[0] }]
        : [{ axis: axisX, value: v[0] }, { axis: axisY, value: v[1] }]);
    return {
        cx: minNormLatent(layout, shown([1, 0])),
        cy: axisY == null || axisY < 0 ? new Float64Array(layout.dimension) : minNormLatent(layout, shown([0, 1]))
    };
}
