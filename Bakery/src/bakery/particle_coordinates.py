from pathlib import Path

import numpy as np
import pandas as pd
import starfile

COORDINATE_COLUMNS = ['rlnCoordinateX', 'rlnCoordinateY', 'rlnCoordinateZ']


def read_particle_coordinates(star_file: Path) -> np.ndarray:
    """X, Y, Z of each particle, shape (N, 3), from the first table of a STAR file that has all three columns."""
    for table in starfile.read(star_file, always_dict=True).values():
        if isinstance(table, pd.DataFrame) and set(COORDINATE_COLUMNS) <= set(table.columns):
            return table[COORDINATE_COLUMNS].to_numpy(dtype=float)
    return np.empty((0, 3))
