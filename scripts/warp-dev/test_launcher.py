"""CPU-only regression checks for the development scheduler, without launching Relay."""
import importlib.util
import pathlib
import struct
import tempfile
import types
import unittest

script = pathlib.Path(__file__).resolve().parents[1] / 'warp-dev.py'
spec = importlib.util.spec_from_file_location('warp_dev', script)
launcher = importlib.util.module_from_spec(spec)
spec.loader.exec_module(launcher)


class LauncherTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.state = pathlib.Path(self.temporary.name).resolve()
        for name in ('input', 'logs', 'bin'):
            (self.state / name).mkdir()
        self.supervisor = launcher.Supervisor(self.state, types.SimpleNamespace(count=4, initial=2, interval=.1, size=64, frames=2, tomo=False))

    def tearDown(self):
        self.supervisor.close()
        self.temporary.cleanup()

    def test_cancel_only_owned_process_and_unknown_receipts(self):
        script = self.state / 'worker.sh'
        script.write_text('sleep 30\n')
        receipt = self.supervisor.dispatch(dict(operation='submit', script=str(script))).split('=')[1]
        self.assertEqual('RUNNING', self.supervisor.status(receipt))
        self.assertEqual('CANCELED', self.supervisor.dispatch(dict(operation='cancel', receipt=receipt)))
        self.assertIsNotNone(self.supervisor.jobs[receipt]['process'].poll())
        self.assertEqual('CANCELED', self.supervisor.status('prior-launch-receipt'))
        self.assertEqual('CANCELED', self.supervisor.dispatch(dict(operation='cancel', receipt='prior-launch-receipt')))

    def test_submission_requires_script_in_isolated_state(self):
        with self.assertRaises(ValueError):
            self.supervisor.dispatch(dict(operation='submit', script='/bin/sh'))
        link = self.state / 'escape.sh'
        link.symlink_to('/bin/sh')
        with self.assertRaises(ValueError):
            self.supervisor.dispatch(dict(operation='submit', script=str(link)))

    def test_process_exit_status_and_list(self):
        script = self.state / 'failure.sh'
        script.write_text('exit 7\n')
        receipt = self.supervisor.dispatch(dict(operation='submit', script=str(script))).split('=')[1]
        self.supervisor.jobs[receipt]['process'].wait(timeout=5)
        self.assertEqual('FAILED', self.supervisor.status(receipt))
        self.assertIn(receipt + ' FAILED', self.supervisor.dispatch(dict(operation='list')))

    def test_stop_requests_owned_host_shutdown(self):
        self.supervisor.dispatch(dict(operation='pause'))
        self.assertFalse(self.supervisor.stop.is_set())
        self.assertEqual('Development host stopping', self.supervisor.dispatch(dict(operation='stop')))
        self.assertTrue(self.supervisor.stop.is_set())

    def test_pause_injection_and_valid_mrc(self):
        self.supervisor.dispatch(dict(operation='pause'))
        self.assertTrue(self.supervisor.dispatch(dict(operation='status'))['sourcePaused'])
        path = pathlib.Path(self.supervisor.dispatch(dict(operation='inject', condition='badctf')))
        self.assertEqual('mock_000001_badctf.mrc', path.name)
        data = path.read_bytes()
        self.assertEqual((64, 64, 2, 2), struct.unpack_from('<4i', data))
        self.assertEqual(b'MAP ', data[208:212])
        self.assertEqual(1024 + 64 * 64 * 2 * 4, len(data))
        self.assertFalse(list(path.parent.glob('*.arriving')))
        self.supervisor.dispatch(dict(operation='resume'))
        self.assertFalse(self.supervisor.paused)
        self.assertEqual('mock_000002_normal.mrc', self.supervisor.inject('normal').name)


    def tomo_args(self, **values):
        return types.SimpleNamespace(**dict(count=0, initial=6, interval=.1, size=64, frames=2, tomo=True, series=5, tilts=5, short_series=3, missing_movie_series=5) | values)

    def test_tilt_series_grow_one_stops_early_and_one_waits_for_a_movie(self):
        self.supervisor.args = self.tomo_args()
        self.assertEqual([0, 10, -10, 20, -20], launcher.tilt_angles(5))
        self.supervisor.stream_series()
        status = self.supervisor.dispatch(dict(operation='status'))
        self.assertEqual((5, 5 * 5 - 2 - 1), (status['series'], status['tilts']))
        self.assertEqual(3, launcher.minimum_tilts(5))
        self.assertEqual(3, (self.state / 'input' / 'TS_03' / 'TS_03.mdoc').read_text().count('[ZValue = '))
        mdoc = (self.state / 'input' / 'TS_05' / 'TS_05.mdoc').read_text()
        self.assertEqual(5, mdoc.count('[ZValue = '))
        self.assertIn('TiltAngle = -20.00', mdoc)
        self.assertIn('SubFramePath = D:\\frames\\TS_05_004.mrc', mdoc)
        self.assertFalse((self.state / 'input' / 'TS_05' / 'TS_05_004.mrc').exists())
        with self.assertRaises(ValueError):
            self.supervisor.dispatch(dict(operation='inject', condition='normal'))

    def test_a_restart_continues_the_series_where_their_mdocs_end(self):
        self.supervisor.args = self.tomo_args(series=2, short_series=0, missing_movie_series=0)
        folder = self.state / 'input' / 'TS_02'
        folder.mkdir()
        launcher.write_mdoc(folder / 'TS_02.mdoc', 'TS_02', [(0., 1_700_000_000.), (10., 1_700_000_060.)])
        before = launcher.mdoc_times(folder / 'TS_02.mdoc')
        self.supervisor.stream_series()
        times = launcher.mdoc_times(folder / 'TS_02.mdoc')
        self.assertEqual((5, before), (len(times), times[:2]))
        # The first two movies are the earlier run's to write; this run writes only the tilts it adds.
        self.assertEqual(['TS_02_002.mrc', 'TS_02_003.mrc', 'TS_02_004.mrc'], sorted(p.name for p in folder.glob('*.mrc')))


if __name__ == '__main__':
    unittest.main()
