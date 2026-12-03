"""Writes the .npz fixtures that the npz reader tests (C# and JavaScript) read.

Run with: python3 make_fixtures.py [output directory, default: this directory]

Every value follows a closed formula so the tests can recompute it. The beam fixtures mirror how
``beam pca3d`` writes ``pca3d_embedding.npz`` and ``pca3d_density.npz`` (``np.savez`` into an open
file handle, the same keys, dtypes and order): 120 particles under a 2-fold symmetry, so 240 rows,
and 3 components.
"""

import io
import struct
import sys
import zipfile
import zlib
from pathlib import Path

import numpy as np


def dtype_arrays():
    return {
        "f8_2d": np.arange(15, dtype=np.float64).reshape(5, 3) * 0.25 - 1.5,
        "f8_3d": np.arange(24, dtype=np.float64).reshape(2, 3, 4) * 0.125,
        "f4_1d": (np.arange(7, dtype=np.float32) * np.float32(1.5) - np.float32(2)).astype(np.float32),
        "f2_1d": np.array([0.0, 1.0, -2.0, 0.5, 65504.0, 2.0**-24, -(2.0**-14), np.inf, -np.inf, np.nan],
                          dtype=np.float16),
        "i8_1d": np.array([-3, 0, 5, 2**40, -(2**40), 2**53 - 1, -(2**53 - 1)], dtype=np.int64),
        "i8_small": np.array([[0, 1], [2, -3], [4, 5]], dtype=np.int64),
        "i8_unsafe": np.array([1, 2**53 + 1], dtype=np.int64),
        "u8_1d": np.array([0, 7, 2**53 - 1], dtype=np.uint64),
        "i4_1d": np.array([-2**31, -1, 0, 1, 2**31 - 1], dtype=np.int32),
        "i2_1d": np.array([-32768, -1, 0, 32767], dtype=np.int16),
        "u4_1d": np.array([0, 1, 2**32 - 1], dtype=np.uint32),
        "u2_1d": np.array([0, 1, 65535], dtype=np.uint16),
        "u1_1d": np.array([0, 1, 255], dtype=np.uint8),
        "i1_1d": np.array([-128, -1, 0, 127], dtype=np.int8),
        "b1_1d": np.array([True, False, True, True, False]),
        "empty_f8": np.zeros(0),
        "empty_f4_2d": np.zeros((0, 3), dtype=np.float32),
        "scalar_f8": np.asarray(2.5),
        "scalar_i8": np.asarray(7),
        "rows_f8": np.arange(4000, dtype=np.float64).reshape(1000, 4) * 0.5,
        "f8_big_endian": np.arange(3, dtype=">f8"),
        "f8_fortran": np.asfortranarray(np.arange(6, dtype=np.float64).reshape(2, 3)),
    }


def beam_embedding_arrays(particles=120, copies=2, components=3):
    r = np.arange(particles * copies)
    k = np.arange(components)
    embedding = 0.01 * r[:, None] - 0.5 * k[None, :]
    eye = np.eye(components)
    offdiagonal = 0.1 * (k[:, None] + k[None, :]) * (1 - eye)
    covariance = 0.001 * r[:, None, None] + eye + offdiagonal
    # Keys, dtypes and order as beam's _write_embedding; noise_inflation is torch's default float32
    # NaN when the split-sample calibration is off.
    return {
        "rows": (r // copies).astype(np.int64),
        "copy": (r % copies).astype(np.int64),
        "half": ((r // copies) % 2).astype(np.int64),
        "amplitude": 1.0 + 0.01 * r,
        "amplitude_sd": 0.001 * (r + 1),
        "embedding": embedding,
        "embedding_covariance": covariance,
        "model_embedding": embedding * 0.9,
        "model_embedding_covariance": covariance * 0.9,
        "data_embedding": embedding * 1.1,
        "data_embedding_covariance": covariance * 1.1,
        "noise_inflation": np.full(r.size, np.nan, dtype=np.float32),
        "log_evidence": -1000.0 + r,
        "held_out_log_evidence": -1001.0 + r,
        "valid": (r % 7) != 3,
        "copy_weight": np.ones(r.size),
    }


def beam_density_arrays(components=3):
    j = np.arange(3)
    eye = np.eye(components)
    return {
        "weights": np.array([0.5, 0.3, 0.2]),
        "means": np.arange(3 * components, dtype=np.float64).reshape(3, components) * 0.1,
        "covariances": (j[:, None, None] + 1) * 0.01 * eye[None],
        "candidates": np.asarray([1, 2, 4, 8]),
        "held_out_log_likelihood": np.asarray([-3.1, -2.9, -2.95, -3.0]),
        "held_out_standard_error": np.asarray([0.1, 0.0, 0.05, 0.07]),
        "points": np.asarray(240),
        "noise_inflation_power": np.asarray(0.5),
        "population_mean": np.full(components, 0.05),
        "population_covariance": eye * 0.02,
        "inflation_powers": np.asarray([0.0, 0.5, 1.0]),
        "inflation_held_out_log_likelihood": np.asarray([-3.2, -2.9, -3.05]),
    }


def python_zip64_arrays(particles=150, copies=2, components=3):
    """Arrays for the archives that Python itself writes in ZIP64 form (see savez_python_zip64), with symmetry copies
    interleaved as beam writes them: row = particle * copies + copy."""
    r = np.arange(particles * copies)
    return {
        "copy": (r % copies).astype(np.int64),
        "embedding": np.arange(r.size * components, dtype=np.float64).reshape(r.size, components) * 0.5,
        "valid": (r % 5) != 1,
        "small": np.arange(3, dtype=np.float32),
    }


def deflated_large_arrays(count=8192):
    """An entry that deflate cannot shrink below 16 KiB, so a reader inflates its .npy header from a truncated prefix
    of the compressed data, then a small entry after it. The values are a multiplicative hash, which a reader can
    recompute exactly: (i * 2654435761 + 12345) mod 2^32."""
    i = np.arange(count, dtype=np.uint64)
    return {
        "noise": ((i * np.uint64(2654435761) + np.uint64(12345)) & np.uint64(0xFFFFFFFF)).astype(np.uint32),
        "after": np.arange(5, dtype=np.float64) - 2,
    }


def savez(path, arrays, compressed=False):
    with path.open("wb") as handle:
        (np.savez_compressed if compressed else np.savez)(handle, **arrays)


def savez_python_zip64(path, arrays, compressed=False):
    """np.savez as Python writes archives past 4 GiB, in a few KB: with zipfile's ZIP64 limit lowered to 200 bytes,
    entries larger than that get ZIP64 extra fields in the central directory, and the archive a ZIP64 end record and
    locator after an end record whose fields are not saturated."""
    limit = zipfile.ZIP64_LIMIT
    zipfile.ZIP64_LIMIT = 200
    try:
        savez(path, arrays, compressed)
    finally:
        zipfile.ZIP64_LIMIT = limit


def npy_bytes(array, version=None):
    buffer = io.BytesIO()
    np.lib.format.write_array(buffer, np.asanyarray(array), version=version)
    return buffer.getvalue()


def write_npy_versions(path):
    """One array per .npy format version (1.0, 2.0, 3.0) in a stored archive."""
    with zipfile.ZipFile(path, "w", zipfile.ZIP_STORED) as archive:
        for major in (1, 2, 3):
            array = np.arange(6, dtype=np.float32).reshape(2, 3) + major
            archive.writestr(f"v{major}.npy", npy_bytes(array, (major, 0)))


def write_zip64(path):
    """A small archive in full ZIP64 form: every size and offset saturated in the 32-bit fields and
    given in ZIP64 extra fields, with a ZIP64 end record and locator. Entry a is stored, b deflated
    (raw deflate) and c stored."""
    entries = [
        ("a.npy", 0, npy_bytes(np.arange(8, dtype=np.float64).reshape(4, 2) * 1.25)),
        ("b.npy", 8, npy_bytes(np.arange(10, dtype=np.int32) - 5)),
        ("c.npy", 0, npy_bytes(np.array([True, True, False]))),
    ]
    out = bytearray()
    central = bytearray()
    saturated = 0xFFFFFFFF
    for name, method, raw in entries:
        if method == 8:
            packer = zlib.compressobj(6, zlib.DEFLATED, -15)
            data = packer.compress(raw) + packer.flush()
        else:
            data = raw
        crc = zlib.crc32(raw)
        name_bytes = name.encode()
        offset = len(out)
        local_extra = struct.pack("<HHQQ", 1, 16, len(raw), len(data))
        out += struct.pack("<IHHHHHIIIHH", 0x04034B50, 45, 0, method, 0, 0x21, crc, saturated, saturated,
                           len(name_bytes), len(local_extra))
        out += name_bytes + local_extra + data
        central_extra = struct.pack("<HHQQQ", 1, 24, len(raw), len(data), offset)
        central += struct.pack("<IHHHHHHIIIHHHHHII", 0x02014B50, 45, 45, 0, method, 0, 0x21, crc, saturated,
                               saturated, len(name_bytes), len(central_extra), 0, 0, 0, 0, saturated)
        central += name_bytes + central_extra
    central_offset = len(out)
    out += central
    record_offset = len(out)
    out += struct.pack("<IQHHIIQQQQ", 0x06064B50, 44, 45, 45, 0, 0, len(entries), len(entries), len(central),
                       central_offset)
    out += struct.pack("<IIQI", 0x07064B50, 0, record_offset, 1)
    out += struct.pack("<IHHHHIIH", 0x06054B50, 0, 0, 0xFFFF, 0xFFFF, saturated, saturated, 0)
    path.write_bytes(bytes(out))


def check(path, expected):
    with zipfile.ZipFile(path) as archive:
        assert archive.testzip() is None, path
    with np.load(path) as loaded:
        assert list(loaded.keys()) == list(expected.keys()), path
        for key, value in expected.items():
            np.testing.assert_array_equal(loaded[key], value, err_msg=f"{path}:{key}")
            assert loaded[key].dtype == np.asarray(value).dtype, f"{path}:{key}"


def main():
    folder = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).resolve().parent
    folder.mkdir(parents=True, exist_ok=True)
    arrays = dtype_arrays()
    for name, compressed in (("dtypes_stored.npz", False), ("dtypes_compressed.npz", True)):
        savez(folder / name, arrays, compressed)
        check(folder / name, arrays)
    for name, arrays in (("beam_embedding.npz", beam_embedding_arrays()), ("beam_density.npz", beam_density_arrays())):
        savez(folder / name, arrays)
        check(folder / name, arrays)
    write_npy_versions(folder / "npy_versions.npz")
    check(folder / "npy_versions.npz",
          {f"v{m}": np.arange(6, dtype=np.float32).reshape(2, 3) + m for m in (1, 2, 3)})
    write_zip64(folder / "zip64_small.npz")
    check(folder / "zip64_small.npz", {
        "a": np.arange(8, dtype=np.float64).reshape(4, 2) * 1.25,
        "b": np.arange(10, dtype=np.int32) - 5,
        "c": np.array([True, True, False]),
    })
    arrays = python_zip64_arrays()
    for name, compressed in (("python_zip64.npz", False), ("python_zip64_compressed.npz", True)):
        savez_python_zip64(folder / name, arrays, compressed)
        check(folder / name, arrays)
        tail = (folder / name).read_bytes()[-22:]
        assert tail[:4] == b"PK\x05\x06" and struct.unpack("<I", tail[16:20])[0] != 0xFFFFFFFF, name
    arrays = deflated_large_arrays()
    savez(folder / "deflated_large.npz", arrays, compressed=True)
    check(folder / "deflated_large.npz", arrays)
    with zipfile.ZipFile(folder / "deflated_large.npz") as archive:
        assert archive.getinfo("noise.npy").compress_size > 16384


if __name__ == "__main__":
    main()
