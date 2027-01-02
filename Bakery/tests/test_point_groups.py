import numpy as np
import pytest

from bakery.point_groups import point_group


def contains(group, matrix):
    return any(np.abs(element - matrix).max() < 1e-4 for element in group)


def rotation(n, axis):
    a = np.asarray(axis, dtype=float) / np.linalg.norm(axis)
    angle = 2 * np.pi / n
    k = np.array([[0, -a[2], a[1]], [a[2], 0, -a[0]], [-a[1], a[0], 0]])
    return np.eye(3) + np.sin(angle) * k + (1 - np.cos(angle)) * (k @ k)


@pytest.mark.parametrize('name, order', [
    ('C1', 1), ('C7', 7), ('Ci', 2), ('Cs', 2), ('C3v', 6), ('C3h', 6), ('S4', 4), ('D1', 2), ('D7', 14),
    ('D3v', 12), ('D3h', 12), ('T', 12), ('Td', 24), ('Th', 24), ('O', 24), ('Oh', 48),
    ('I', 60), ('I1', 60), ('I2', 60), ('I3', 60), ('I4', 60), ('Ih', 120), ('I1h', 120), ('I3h', 120), ('I4h', 120),
])
def test_groups_have_their_order_and_close(name, order):
    group = point_group(name)
    assert len(group) == order
    for a in group[::max(1, order // 12)]:
        for b in group[::max(1, order // 12)]:
            assert contains(group, a @ b)


def test_groups_are_oriented_as_relion_orients_them():
    # Axes from RELION's symmetries.cpp; scipy's T and I are oriented differently.
    assert contains(point_group('T'), rotation(3, (0, 0, 1)))
    assert contains(point_group('I1'), rotation(2, (1, 0, 0)))
    assert contains(point_group('I2'), rotation(2, (0, 0, 1)))
    # I1 and I2 are both 222 settings; their 5-fold axes differ.
    assert contains(point_group('I2'), rotation(5, (0.525731114, 0, 0.850650807)))
    assert not contains(point_group('I1'), rotation(5, (0.525731114, 0, 0.850650807)))
    assert contains(point_group('I3'), rotation(5, (0, 0, 1)))
    assert contains(point_group('I4'), rotation(5, (0.8944271932547096, 0, 0.4472135909903704)))
    assert np.allclose(point_group('I'), point_group('I2'))
    assert contains(point_group('D3'), rotation(2, (1, 0, 0)))


def test_improper_groups_include_their_mirrors():
    mirror_y = np.diag([1., -1., 1.])
    assert contains(point_group('C2v'), mirror_y)
    assert any(np.linalg.det(m) < 0 for m in point_group('Oh'))


@pytest.mark.parametrize('name', ['I5', 'S3', 'X2', 'C0', ''])
def test_unknown_groups_are_refused(name):
    with pytest.raises(ValueError):
        point_group(name)
