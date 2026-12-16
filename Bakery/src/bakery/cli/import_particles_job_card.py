from pathlib import Path
from typing import List

import matplotlib
import numpy as np
import pandas as pd
import starfile
import typer
from matplotlib import pyplot as plt

from ..image_utils import butterworth_lowpass
from ..particle_images import read_particle_images
from ._cli import cli

LOWPASS_RESOLUTION_ANGSTROM = 20.0


@cli.command(no_args_is_help=True)
def import_particles_job_card(
    particle_star_files: list[Path] = typer.Option(..., "--particle-star-file", help="supply this option multiple times to pass multiple files"),
    output_file: Path = typer.Option(...)
):
    nrows, ncols = 3, 9

    particles = pd.concat(
        [read_image_names_and_pixel_sizes(star) for star in particle_star_files],
        ignore_index=True,
    )

    # take random subset
    n_particles_in_star_file = len(particles)
    n_particle_images = min(nrows * ncols, n_particles_in_star_file)
    rng = np.random.default_rng(seed=44)
    subset_idx = rng.choice(n_particles_in_star_file, size=n_particle_images, replace=False)
    particles = particles.iloc[subset_idx]

    # Raw particles are dominated by high-frequency noise. Without a known pixel size the cutoff can't be placed,
    # so those particles are shown unfiltered.
    particle_image_subset = [
        image if np.isnan(pixel_size) else butterworth_lowpass(image, pixel_size, LOWPASS_RESOLUTION_ANGSTROM)
        for image, pixel_size
        in zip(read_particle_images(particles["rlnImageName"]), particles["pixel_size"])
    ]

    # setup plot
    n_rows, n_cols = 3, 9
    fig, axs = plt.subplots(figsize=(3, 1), nrows=n_rows, ncols=n_cols)

    for i in range(n_rows):
        for j in range(n_cols):
            idx = (i * n_cols) + j
            if idx < n_particle_images:
                draw_image_panel(
                    ax=axs[i, j],
                    image=particle_image_subset[idx],
                )
            axs[i, j].axis("off")

    plt.tight_layout(pad=0.15)
    fig.savefig(output_file, dpi=2 * 144, transparent=True)
    fig.savefig(str(output_file.with_suffix('.pdf')), dpi=2 * 144, transparent=True)


def read_image_names_and_pixel_sizes(star: Path) -> pd.DataFrame:
    """Image names with each particle's pixel size in Å (NaN where the STAR file doesn't record it)."""
    blocks = starfile.read(star, always_dict=True)
    table = blocks["particles"]
    optics = blocks.get("optics")
    if "rlnImagePixelSize" in table:
        pixel_size = table["rlnImagePixelSize"].astype(float)
    elif optics is not None and {"rlnOpticsGroup", "rlnImagePixelSize"} <= set(optics) and "rlnOpticsGroup" in table:
        pixel_size = table["rlnOpticsGroup"].map(dict(zip(optics["rlnOpticsGroup"], optics["rlnImagePixelSize"]))).astype(float)
    else:
        pixel_size = np.nan
    return pd.DataFrame({"rlnImageName": table["rlnImageName"], "pixel_size": pixel_size})


def draw_image_panel(
    ax: matplotlib.axes.Axes,
    image: np.ndarray,
):
    # draw image, image==0 at 25% gray
    # 12/18/24 having weird issues with normalisation/colormapping here so am
    # letting default mpl colormapping take care of this
    std_scale = 2
    ax.imshow(
        image,
        cmap="gray",
        origin="lower",
        interpolation='sinc',
        interpolation_stage='data',
        # vmin=-0.25 * std_scale,
        # vmax=0.75 * std_scale,
    )
