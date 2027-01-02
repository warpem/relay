import numpy as np

from bakery.particle_coordinates import read_particle_coordinates


def test_coordinates_are_read_by_column_name_wherever_they_are(tmp_path):
    # The header from the report: other columns before and after the coordinates.
    path = tmp_path / 'selected.star'
    path.write_text(
        "data_\n\nloop_\n_rlnMicrographName #1\n_rlnCoordinateX #2\n_rlnCoordinateY #3\n_rlnCoordinateZ #4\n"
        "_rlnAutopickFigureOfMerit #5\n_rlnOpticsGroup #6\n_rlnTomoName #7\n"
        "d8_L13_TS1_ts_002.tomostar 10.5 20 30 0.9 1 d8_L13_TS1\n"
        "d8_L13_TS1_ts_002.tomostar 11 21 31 0.8 1 d8_L13_TS1\n")

    assert np.array_equal(read_particle_coordinates(path), [[10.5, 20, 30], [11, 21, 31]])


def test_tables_without_coordinates_are_skipped(tmp_path):
    path = tmp_path / 'particles.star'
    path.write_text(
        "data_optics\n\nloop_\n_rlnOpticsGroup #1\n_rlnImagePixelSize #2\n1 1.5\n\n"
        "data_particles\n\nloop_\n_rlnTomoName #1\n_rlnCoordinateX #2\n_rlnCoordinateY #3\n_rlnCoordinateZ #4\n"
        "ts1 1 2 3\n")

    assert np.array_equal(read_particle_coordinates(path), [[1, 2, 3]])


def test_a_file_without_coordinates_has_no_particles(tmp_path):
    path = tmp_path / 'other.star'
    path.write_text("data_\n\nloop_\n_rlnTomoName #1\nts1\n")

    assert read_particle_coordinates(path).shape == (0, 3)
