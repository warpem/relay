import mrcfile
import numpy as np
import pandas as pd
import pytest
import starfile
from matplotlib import pyplot as plt

from bakery.cli.import_particles_job_card import import_particles_job_card, read_image_names_and_pixel_sizes
from bakery.cli.particle_image_atlas import particle_image_atlas
from bakery.image_utils import butterworth_lowpass
from bakery.particle_images import read_particle_images


@pytest.fixture
def particle_inputs(tmp_path):
    single = np.arange(64, dtype=np.float32).reshape(8, 8)
    multiple = np.stack([single + 100, single + 200])
    mrcfile.write(tmp_path / 'single.mrc', single)
    mrcfile.write(tmp_path / 'multiple.mrcs', multiple)
    names = [f'1@{tmp_path / "single.mrc"}',
             f'2@{tmp_path / "multiple.mrcs"}',
             f'1@{tmp_path / "multiple.mrcs"}']
    star = tmp_path / 'particles.star'
    starfile.write({'particles': pd.DataFrame({'rlnImageName': names})}, star)
    return names, star, [single, multiple[1], multiple[0]]


def test_mixed_single_image_and_multi_image_stacks_keep_full_planes(particle_inputs):
    names, _, expected = particle_inputs
    images = read_particle_images(names + [names[0]])
    for actual, wanted in zip(images, expected + [expected[0]]):
        np.testing.assert_array_equal(actual, wanted)
        assert actual.shape == (8, 8)


@pytest.mark.parametrize('command', ['card', 'atlas'])
def test_import_previews_render_mixed_stack_depths(particle_inputs, tmp_path, command):
    _, star, _ = particle_inputs
    output = tmp_path / f'{command}.png'
    try:
        if command == 'card':
            import_particles_job_card([star], output)
        else:
            particle_image_atlas([star], 20, output)
        assert output.stat().st_size > 0
    finally:
        plt.close('all')


def test_single_image_rejects_a_second_particle_index(particle_inputs):
    names, _, _ = particle_inputs
    with pytest.raises(ValueError, match='particle index 2 exceeds stack bounds'):
        read_particle_images([names[0].replace('1@', '2@', 1)])


@pytest.mark.parametrize('axis', [0, 1])
@pytest.mark.parametrize('period, gain', [(40.0, 1 / np.sqrt(1 + 0.5 ** 8)), (20.0, 1 / np.sqrt(2)), (10.0, 1 / np.sqrt(1 + 2 ** 8))])
def test_butterworth_lowpass_gain_follows_physical_frequency_on_both_axes(axis, period, gain):
    pixel_size, shape = 2.0, (80, 120)  # 160 Å x 240 Å, so every period below fits an integer number of cycles
    position = np.arange(shape[axis]) * pixel_size
    wave = np.cos(2 * np.pi * position / period)
    image = np.broadcast_to(wave[:, None] if axis == 0 else wave[None, :], shape)
    filtered = butterworth_lowpass(image, pixel_size, resolution=20.0)
    np.testing.assert_allclose(filtered, gain * image, atol=1e-9)


def test_particle_pixel_sizes_come_from_optics_groups_or_particle_rows(tmp_path):
    optics = pd.DataFrame({'rlnOpticsGroup': [1, 2], 'rlnImagePixelSize': [1.5, 3.0]})
    names = ['1@a.mrcs', '2@a.mrcs', '1@b.mrcs']
    cases = {
        'optics': ({'optics': optics, 'particles': pd.DataFrame({'rlnImageName': names, 'rlnOpticsGroup': [2, 1, 2]})}, [3.0, 1.5, 3.0]),
        'rows': ({'particles': pd.DataFrame({'rlnImageName': names, 'rlnImagePixelSize': [0.8, 0.8, 1.6]})}, [0.8, 0.8, 1.6]),
        'unknown': ({'particles': pd.DataFrame({'rlnImageName': names})}, [np.nan] * 3),
    }
    for name, (blocks, expected) in cases.items():
        star = tmp_path / f'{name}.star'
        starfile.write(blocks, star)
        table = read_image_names_and_pixel_sizes(star)
        assert list(table['rlnImageName']) == names
        np.testing.assert_array_equal(table['pixel_size'], expected)
