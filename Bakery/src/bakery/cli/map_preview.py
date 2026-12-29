from pathlib import Path

import matplotlib.pyplot as plt
import typer

from ._cli import cli
from ..map_preview import read_z_projection, draw_map_preview


@cli.command(no_args_is_help=True, help="Square z-projection miniature of a volume, as on job cards")
def map_preview(
    volume_file: Path = typer.Option(...),
    output_file: Path = typer.Option(...),
    size_px: int = typer.Option(default=160, min=16, max=2048),
):
    projection = read_z_projection(volume_file)
    fig = plt.figure(figsize=(size_px / 100, size_px / 100), dpi=100)
    ax = fig.add_axes((0, 0, 1, 1))
    draw_map_preview(ax, projection)
    fig.savefig(output_file, dpi=100)
    plt.close(fig)
