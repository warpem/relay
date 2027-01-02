"""Point groups as RELION names and orients them (src/symmetries.cpp, SymList::fill_symmetry_class).

scipy's Rotation.create_group knows only I, O, T, Dn and Cn, and orients T and I differently, so it can't stand in
for RELION's groups: RELION's T has a 3-fold axis along z, and I (= I2), I1, I3 and I4 are four different settings.
"""
import re
from functools import lru_cache

import numpy as np

_INVERSION = -np.eye(3)


def _rotation(n: int, axis) -> np.ndarray:
    """Rotation by 360°/n about axis (Rodrigues)."""
    a = np.asarray(axis, dtype=float)
    a = a / np.linalg.norm(a)
    angle = 2 * np.pi / n
    k = np.array([[0, -a[2], a[1]], [a[2], 0, -a[0]], [-a[1], a[0], 0]])
    return np.eye(3) + np.sin(angle) * k + (1 - np.cos(angle)) * (k @ k)


def _mirror(normal) -> np.ndarray:
    nrm = np.asarray(normal, dtype=float)
    nrm = nrm / np.linalg.norm(nrm)
    return np.eye(3) - 2 * np.outer(nrm, nrm)


_Z = (0, 0, 1)
_I2 = [_rotation(2, _Z), _rotation(5, (0.525731114, 0, 0.850650807)), _rotation(3, (0, 0.356822076, 0.934172364))]
_I1 = [_rotation(2, (1, 0, 0)), _rotation(5, (0.85065080702670, 0, -0.5257311142635)),
       _rotation(3, (0.9341723640, 0.3568220765, 0))]
_I3 = [_rotation(2, (-0.5257311143, 0, 0.8506508070)), _rotation(5, _Z),
       _rotation(3, (-0.4911234778630044, 0.3568220764705179, 0.7946544753759428))]
_I4 = [_rotation(2, (0.5257311143, 0, 0.8506508070)), _rotation(5, (0.8944271932547096, 0, 0.4472135909903704)),
       _rotation(3, (0.4911234778630044, 0.3568220764705179, 0.7946544753759428))]
_T = [_rotation(3, _Z), _rotation(2, (0, 0.816496, 0.577350))]
_O = [_rotation(3, (1, 1, 1)), _rotation(4, _Z)]

_FIXED = {
    'T': _T,
    'TD': _T + [_mirror((1.4142136, 2.4494897, 0))],
    'TH': [_rotation(3, _Z), _rotation(2, (0, -0.816496, -0.577350)), _INVERSION],
    'O': _O,
    'OH': _O + [_mirror((0, 1, 1))],
    'I': _I2, 'I2': _I2, 'I1': _I1, 'I3': _I3, 'I4': _I4,
    'IH': _I2 + [_mirror((1, 0, 0))], 'I2H': _I2 + [_mirror((1, 0, 0))],
    'I1H': _I1 + [_mirror((0, 0, -1))],
    'I3H': _I3 + [_mirror((0.850650807, 0, 0.525731114))],
    'I4H': _I4 + [_mirror((0.850650807, 0, -0.525731114))],
    'CI': [_INVERSION],
    'CS': [_mirror(_Z)],
}


def _generators(name: str) -> list:
    if name in _FIXED:
        return _FIXED[name]
    match = re.fullmatch(r'([CDS])([1-9][0-9]*)([VH]?)', name)
    if match is None:
        raise ValueError(f"'{name}' is not a point group")
    kind, n, suffix = match.group(1), int(match.group(2)), match.group(3)
    if kind == 'S':
        if suffix or n % 2:
            raise ValueError(f"'{name}' is not a point group: Sn needs an even n")
        return [_rotation(n // 2, _Z), _INVERSION]
    if kind == 'C':
        return [_rotation(n, _Z)] + {'': [], 'V': [_mirror((0, 1, 0))], 'H': [_mirror(_Z)]}[suffix]
    axes = ([_rotation(n, _Z)] if n > 1 else []) + [_rotation(2, (1, 0, 0))]
    return axes + {'': [], 'V': [_mirror((1, 0, 0))], 'H': [_mirror(_Z)]}[suffix]


@lru_cache(maxsize=None)
def point_group(name: str) -> np.ndarray:
    """
    The operators of a point group named as RELION names it (case-insensitive), as a (G, 3, 3) array acting on column
    vectors, identity first. Improper groups include their mirror and inversion operators.
    """
    elements = [np.eye(3)]
    frontier = [np.eye(3)]
    generators = _generators(name.strip().upper())
    while frontier:
        new = []
        for element in frontier:
            for generator in generators:
                product = generator @ element
                if not any(np.abs(product - known).max() < 1e-4 for known in elements):
                    elements.append(product)
                    new.append(product)
        frontier = new
        if len(elements) > 400:
            raise ValueError(f"'{name}' does not close into a point group")
    result = np.stack(elements)
    result.setflags(write=False)
    return result
