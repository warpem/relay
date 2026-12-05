#!/usr/bin/env python3
"""Run actual Relay + disk queue + WarpWorker2 in an isolated workspace: --mock workers on synthetic movies by
default, or real GPU workers on real data with --settings (a JSON file of Warp settings overrides, kept outside the
repository because it names data locations). With --tomo, a Warp Tomo session: on --mock workers it takes synthetic
tilt series, their tilt movies and a growing mdoc each, written over time, matched against a synthetic template file
and exported as particles; with --settings (Warp Tomo settings, by section) it takes the tilt movies and mdocs the
settings name, and writes none. `restart` stops Relay through its normal shutdown and starts it again on the
same state, as an upgrade does; acquisition and the scheduler's workers carry on."""
from __future__ import annotations
import argparse
import array
import fcntl
import hashlib
import json
import math
import os
from pathlib import Path
import secrets
import shlex
import shutil
import signal
import socket
import socketserver
import struct
import subprocess
import sys
import threading
import time
import urllib.request
import uuid

MARKER = '.warp-development'
CONDITIONS = ('normal', 'highmotion', 'badctf', 'nosignal', 'thickice', 'fewparticles', 'fail')
# Mock states get the same easy login; real-worker states, which may run on shared hosts, a random password.
DEV_USERNAME = 'warp-dev'
DEV_PASSWORD = 'warp-dev'


def save_json(path, data):
    temporary = path.with_suffix(path.suffix + '.tmp')
    temporary.write_text(json.dumps(data, indent=2) + '\n')
    temporary.chmod(0o600)
    temporary.replace(path)


def socket_path(state):
    # Kept apart from the default state directory, which must stay empty until bootstrap.
    directory = Path('/tmp') / ('relay-warp-sockets-' + str(os.getuid()))
    directory.mkdir(mode=0o700, exist_ok=True)
    if directory.stat().st_uid != os.getuid() or directory.is_symlink():
        raise RuntimeError('Development socket directory must be owned by this user')
    directory.chmod(0o700)
    return directory / (hashlib.sha256(str(state).encode()).hexdigest()[:20] + '.sock')


# Relay's normal shutdown stops its sessions and writes what they measured; it can take several seconds.
RELAY_SHUTDOWN_SECONDS = 60


def rpc(state, operation, **values):
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as client:
        # A restart waits for Relay's shutdown and its next start.
        client.settimeout(RELAY_SHUTDOWN_SECONDS + 120 if operation == 'restart' else 20)
        client.connect(str(socket_path(state)))
        client.sendall((json.dumps(dict(operation=operation, **values)) + '\n').encode())
        reply = json.loads(client.makefile('r').readline())
    if 'error' in reply:
        raise RuntimeError(reply['error'])
    return reply['result']


def mrc_header(nx, ny, nz, pixel, minimum, maximum, label):
    """A little-endian float MRC header for an nx × ny × nz map at pixel Å/px."""
    header = bytearray(1024)
    struct.pack_into('<4i', header, 0, nx, ny, nz, 2)
    struct.pack_into('<3i', header, 28, nx, ny, nz)
    struct.pack_into('<3f', header, 40, nx * pixel, ny * pixel, nz * pixel)
    struct.pack_into('<3f', header, 52, 90., 90., 90.)
    struct.pack_into('<3i', header, 64, 1, 2, 3)
    struct.pack_into('<3f', header, 76, minimum, maximum, 0.)
    header[208:212] = b'MAP '
    header[212:216] = b'DD\0\0'
    struct.pack_into('<i', header, 220, 1)
    header[224:224 + len(label)] = label
    return header


def write_movie(path, index, size=256, frames=4):
    """Valid little-endian float MRC; input only, never fabricated processing results."""
    header = mrc_header(size, size, frames, 2., -2., 2., b'MOCK development input; synthetic data, no scientific interpretation')
    plane = array.array('f', (math.sin(x * .093 + index) * math.cos(y * .071) + .3 * math.sin(x * .31 + y * .17) for y in range(size) for x in range(size)))
    if sys.byteorder != 'little':
        plane.byteswap()
    temporary = path.with_suffix('.arriving')
    with temporary.open('wb') as stream:
        stream.write(header)
        for _ in range(frames):
            plane.tofile(stream)
    temporary.replace(path)


def write_template(path, size=16, pixel=4.):
    """A synthetic template map: a Gaussian blob, off centre in X so it has a handedness, as a little-endian float MRC."""
    header = mrc_header(size, size, size, pixel, 0., 1., b'MOCK development template; synthetic data')
    c = (size - 1) / 2
    volume = array.array('f', (math.exp(-((x - c - 2) ** 2 + (y - c) ** 2 + (z - c) ** 2) / 12) for z in range(size) for y in range(size) for x in range(size)))
    if sys.byteorder != 'little':
        volume.byteswap()
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open('wb') as stream:
        stream.write(header)
        volume.tofile(stream)


# Dose-symmetric acquisition order around 0°, in degrees.
def tilt_angles(count, step=10):
    angles = [0.]
    for k in range(1, count):
        angles.append(((k + 1) // 2) * step * (1 if k % 2 else -1))
    return angles


MDOC_TIME = '%d-%b-%y  %H:%M:%S'


def write_mdoc(path, name, tilts):
    """A SerialEM-style mdoc listing the tilts acquired so far, each (angle, acquisition time in epoch seconds), naming
    the movies the launcher writes; the tilt axis is the one the mock's search starts from."""
    sections = ''.join(f'[ZValue = {t}]\nTiltAngle = {a:.2f}\nSubFramePath = D:\\frames\\{name}_{t:03d}.mrc\n'
                       f'DateTime = {time.strftime(MDOC_TIME, time.localtime(at))}\n\n' for t, (a, at) in enumerate(tilts))
    temporary = path.with_suffix('.arriving')
    temporary.write_text('PixelSpacing = 1.0\n[T = Tilt axis angle = 85.0, binning = 1]\n\n' + sections)
    temporary.replace(path)


def mdoc_times(path):
    """The acquisition times of the tilts an mdoc lists, in its order; none without the file."""
    if not path.exists():
        return []
    return [time.mktime(time.strptime(line.split('=', 1)[1].strip(), MDOC_TIME)) for line in path.read_text().splitlines() if line.startswith('DateTime')]


def minimum_tilts(tilts):
    """The session's minimum tilts: the short series' count, so its quiet time completes it."""
    return max(3, tilts - 2)


def terminate(process, grace=10):
    """Stops the process group; true when it had to be killed after the grace period, in seconds."""
    # Handles belong to this live supervisor. No PID is loaded from persistent state.
    # A pool script exits at once, but its workers finish their current task before honoring SIGTERM, and a
    # training task can run for many minutes: wait for the whole group, then kill what is left.
    # macOS answers EPERM for a group whose members have all exited but are not yet reaped: that group is gone too.
    try:
        os.killpg(process.pid, signal.SIGTERM)
    except (ProcessLookupError, PermissionError):
        return False
    killed = False
    deadline = time.monotonic() + grace
    while time.monotonic() < deadline:
        process.poll()
        try:
            os.killpg(process.pid, 0)
        except (ProcessLookupError, PermissionError):
            break
        time.sleep(.2)
    else:
        killed = True
        try:
            os.killpg(process.pid, signal.SIGKILL)
        except (ProcessLookupError, PermissionError):
            pass
    try:
        process.wait(timeout=5)
    except subprocess.TimeoutExpired:
        pass
    return killed


class Supervisor:
    def __init__(self, state, args):
        self.state, self.args = state, args
        self.jobs = {}
        self.lock = threading.RLock()
        self.source_lock = threading.Lock()
        self.stop = threading.Event()
        self.paused = False
        # The running Relay server and how to start it again on this state; see restart.
        self.relay_lock = threading.Lock()
        self.relay = None
        self.start_relay = None
        self.env = dict(os.environ, PATH=str(state / 'bin') + os.pathsep + os.environ.get('PATH', ''))

    def status(self, receipt):
        record = self.jobs.get(receipt)
        if record is None:
            return 'CANCELED'  # Receipt from an earlier launcher has no owned process.
        if record['canceled']:
            return 'CANCELED'
        code = record['process'].poll()
        return 'RUNNING' if code is None else ('SUCCEEDED' if code == 0 else 'FAILED')

    def restart(self):
        """Stops Relay through its normal shutdown and starts it again on the same state, once it answers."""
        with self.relay_lock:
            if self.relay is None or self.stop.is_set():
                raise ValueError('Relay is not running')
            killed = terminate(self.relay, RELAY_SHUTDOWN_SECONDS)
            self.relay = self.start_relay()
        return 'Relay was killed after its shutdown grace period and restarted' if killed else 'Relay restarted'

    def dispatch(self, request):
        operation = request['operation']
        if operation == 'restart':
            return self.restart()
        with self.lock:
            if operation == 'submit':
                script = Path(request['script']).resolve()
                if not script.is_relative_to(self.state) or not script.is_file():
                    raise ValueError('Only scripts inside this development state may be submitted')
                receipt = uuid.uuid4().hex
                log = (self.state / 'logs' / ('scheduler-' + receipt + '.log')).open('ab')
                try:
                    process = subprocess.Popen(['/bin/bash', str(script)], cwd=script.parent, env=self.env, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
                finally:
                    log.close()
                self.jobs[receipt] = dict(process=process, canceled=False)
                return 'receipt=' + receipt
            if operation == 'job-status':
                return self.status(request['receipt'])
            if operation == 'cancel':
                record = self.jobs.get(request['receipt'])
                if record:
                    record['canceled'] = True
                    terminate(record['process'])
                return 'CANCELED'
            if operation == 'list':
                return '\n'.join(receipt + ' ' + self.status(receipt) for receipt in self.jobs)
            if operation in ('pause', 'resume'):
                self.paused = operation == 'pause'
                return 'Source paused' if self.paused else 'Source resumed'
            if operation == 'stop':
                self.stop.set()
                return 'Development host stopping'
            if operation == 'status':
                if self.args.tomo:
                    return dict(sourcePaused=self.paused, series=len(list((self.state / 'input').glob('*/*.mdoc'))), seriesTarget=self.args.series,
                                tilts=len(list((self.state / 'input').glob('*/*.mrc'))), jobs={key: self.status(key) for key in self.jobs})
                return dict(sourcePaused=self.paused, inputs=len(list((self.state / 'input').glob('*.mrc'))), inputTarget=self.args.count, jobs={key: self.status(key) for key in self.jobs})
        if operation == 'inject':
            return str(self.inject(request.get('condition', 'normal')))
        raise ValueError('Unknown development operation: ' + operation)

    def inject(self, condition):
        if self.args.tomo:
            raise ValueError('A tilt-series session streams whole series; inject is for movies')
        if condition not in CONDITIONS:
            raise ValueError('Unknown mock condition')
        with self.source_lock:
            existing = list((self.state / 'input').glob('mock_*.mrc'))
            index = max((int(p.name.split('_')[1]) for p in existing), default=0) + 1
            path = self.state / 'input' / f'mock_{index:06d}_{condition}.mrc'
            write_movie(path, index, self.args.size, self.args.frames)
            return path

    def stream_series(self):
        """One series at a time, a tilt movie and the mdoc listing it every --interval seconds, each tilt stamped with the
        time it was written. A restart continues each series where its mdoc ends. The --short-series stops two tilts
        early, so the quiet time completes it; the --missing-movie-series lists its last tilt without writing the movie,
        so it waits for missing movies."""
        angles = tilt_angles(self.args.tilts)
        for number in range(1, self.args.series + 1):
            name = f'TS_{number:02d}'
            folder = self.state / 'input' / name
            folder.mkdir(exist_ok=True)
            mdoc = folder / (name + '.mdoc')
            acquired = mdoc_times(mdoc)
            count = len(angles) - 2 if number == self.args.short_series else len(angles)
            for t in range(len(acquired), count):
                while self.paused and not self.stop.is_set():
                    self.stop.wait(.25)
                if self.stop.is_set():
                    return
                movie = folder / f'{name}_{t:03d}.mrc'
                if not movie.exists() and not (number == self.args.missing_movie_series and t == count - 1):
                    write_movie(movie, number * 100 + t, self.args.size, self.args.frames)
                acquired.append(time.time())
                write_mdoc(mdoc, name, list(zip(angles, acquired)))
                if self.stop.wait(.05 if number <= self.args.initial else self.args.interval):
                    return

    def stream(self):
        while not self.stop.is_set():
            count = len(list((self.state / 'input').glob('*.mrc')))
            if not self.paused and count < self.args.count:
                # Occasional image-quality episodes, all explicitly mock data.
                condition = {9: 'highmotion', 13: 'badctf', 17: 'thickice', 21: 'fewparticles', 7: 'nosignal'}.get(count, 'normal')
                self.inject(condition)
                delay = .05 if count + 1 < self.args.initial else self.args.interval
            else:
                delay = .25
            self.stop.wait(delay)

    def close(self):
        self.stop.set()
        with self.lock:
            for record in self.jobs.values():
                terminate(record['process'])


class RpcHandler(socketserver.StreamRequestHandler):
    def handle(self):
        try:
            line = self.rfile.readline(65537)
            if len(line) > 65536:
                raise ValueError('Request too large')
            result = self.server.supervisor.dispatch(json.loads(line))
            reply = dict(result=result)
        except Exception as error:
            reply = dict(error=str(error))
        self.wfile.write((json.dumps(reply) + '\n').encode())


class RpcServer(socketserver.ThreadingUnixStreamServer):
    daemon_threads = True


def run(args, state):
    if any(character in str(state) for character in "'\n\r"):
        raise ValueError('Development state path cannot contain quotes or line breaks')
    state.mkdir(parents=True, exist_ok=True, mode=0o700)
    if not (state / MARKER).exists() and any(state.iterdir()):
        raise RuntimeError('Refusing nonempty unmarked directory; choose a fresh --state path')
    state.chmod(0o700)
    (state / MARKER).touch(mode=0o600)
    lock = (state / '.launcher.lock').open('w')
    try:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        raise RuntimeError('A launcher already owns this state')
    with socket.socket() as probe:
        # Reject a live listener only: like Kestrel, ignore connections a just-stopped host left in
        # TIME_WAIT, which otherwise fail quick restarts for about 30 seconds.
        probe.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        probe.bind(('127.0.0.1', args.port))
    for directory in ('logs', 'bin', 'input', 'space', 'build'):
        (state / directory).mkdir(exist_ok=True)
    repo = Path(__file__).resolve().parents[1]
    dotnet = shutil.which('dotnet')
    if not dotnet:
        raise RuntimeError('.NET 10 SDK is required')
    if not args.no_build:
        for project in ('Relay/Relay.csproj', 'Warp/WarpWorker2/WarpWorker2.csproj'):
            subprocess.run([dotnet, 'build', str(repo / project), '-c', 'Debug', '--nologo', '-v', 'minimal'], cwd=repo, check=True)
    build = repo / 'bin' / 'debug'
    worker = repo / 'Warp' / 'bin' / 'WarpWorker2.dll'
    if not (build / 'Relay.dll').is_file() or not worker.is_file():
        raise RuntimeError('Build Relay and its Warp/WarpWorker2 first, or omit --no-build')
    script = str(Path(__file__).resolve())
    command = shlex.join([sys.executable, script, '--state', str(state)])
    metadata_path = state / 'dev-session.json'
    real = args.settings is not None
    metadata = json.loads(metadata_path.read_text()) if metadata_path.exists() else dict(username=DEV_USERNAME, password=secrets.token_urlsafe(18) if real else DEV_PASSWORD)
    # A state keeps the mode it was made in.
    if 'tomo' in metadata:
        args.tomo = metadata['tomo']
    metadata['tomo'] = args.tomo
    settings = json.loads(args.settings.expanduser().read_text()) if real else None
    if real and not isinstance(settings, dict):
        raise ValueError('--settings must hold a JSON object of settings')
    queue = json.loads(args.queue.expanduser().read_text()) if args.queue else None
    if queue is not None and (not real or not isinstance(queue, dict)):
        raise ValueError('--queue takes a JSON object of a cluster queue, with --settings')
    worker_args = [] if real else ['--mock', '--mock-delay-ms', str(args.mock_delay_ms)]
    if args.mock_fail_command:
        worker_args += ['--mock-fail-command', args.mock_fail_command]
    if args.mock_fail_path:
        worker_args += ['--mock-fail-path', args.mock_fail_path]
    save_json(state / 'worker.json', dict(dotnet=dotnet, dll=str(worker), args=worker_args))
    wrapper = state / 'bin' / 'WarpWorker2'
    wrapper.write_text('#!/bin/bash\nexec ' + command + ' worker -- "$@"\n')
    wrapper.chmod(0o700)
    endpoint = socket_path(state)
    endpoint.unlink(missing_ok=True)  # Lock proves no live launcher owns this socket.
    supervisor = Supervisor(state, args)
    server = RpcServer(str(endpoint), RpcHandler)
    server.supervisor = supervisor
    endpoint.chmod(0o600)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    try:
        if not (state / 'bootstrap-result.json').exists():
            template = state / 'template' / 'blob.mrc'
            if args.tomo and not real:
                write_template(template)
            save_json(state / 'bootstrap.json', dict(state=str(state), schedulerCommand=command, username=metadata['username'], password=metadata['password'],
                                                     settings=settings, queue=queue, pool=dict(size=args.pool, perDevice=args.per_device),
                                                     tomo=(dict() if real else dict(tilts=args.tilts, minimumTilts=minimum_tilts(args.tilts), template=str(template))) if args.tomo else None))
            seeder = repo / 'scripts' / 'warp-dev' / 'Seeder' / 'Seeder.csproj'
            subprocess.run([dotnet, 'build', str(seeder), '-o', str(state / 'build'), '-p:RelayBuildDir=' + str(build), '-p:BaseIntermediateOutputPath=' + str(state / 'build' / 'obj') + '/', '--nologo', '-v', 'minimal'], check=True)
            subprocess.run([dotnet, 'exec', '--runtimeconfig', str(build / 'Relay.runtimeconfig.json'), '--depsfile', str(build / 'Relay.deps.json'), str(state / 'build' / 'Seeder.dll'), str(build), str(state / 'bootstrap.json')], cwd=state, env=supervisor.env, check=True)
        metadata.update(json.loads((state / 'bootstrap-result.json').read_text()))
        metadata.update(url=f'http://127.0.0.1:{args.port}', state=str(state), socketPath=str(endpoint))
        save_json(metadata_path, metadata)
        env = dict(supervisor.env, ASPNETCORE_ENVIRONMENT='Development', ASPNETCORE_URLS=metadata['url'], ASPNETCORE_CONTENTROOT=str(repo / 'Relay'))

        def start_relay():
            with (state / 'logs' / 'relay.log').open('ab') as log:
                relay = subprocess.Popen([dotnet, str(build / 'Relay.dll')], cwd=state, env=env, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
            for _ in range(180):
                if relay.poll() is not None:
                    raise RuntimeError('Relay exited; see ' + str(state / 'logs' / 'relay.log'))
                try:
                    urllib.request.urlopen(metadata['url'], timeout=1).close()
                    return relay
                except Exception:
                    time.sleep(.5)
            terminate(relay, RELAY_SHUTDOWN_SECONDS)
            raise RuntimeError('Relay did not become ready; see logs/relay.log')
        supervisor.start_relay = start_relay
        with supervisor.relay_lock:
            supervisor.relay = start_relay()
        if not real:
            threading.Thread(target=supervisor.stream_series if args.tomo else supervisor.stream, daemon=True).start()
        print(('\n' if real else '\nMOCK ') + ('Warp Tomo session' if args.tomo else 'Warp session') + (' with real GPU workers: ' if real else ': ') + metadata['url'] + metadata['route'], flush=True)
        print('Login: ' + metadata['username'] + (', password in ' + str(metadata_path) if real else ' / ' + metadata['password']), flush=True)
        print('Click Start processing in the session view. Ctrl+C stops this host and its owned workers.', flush=True)
        print('Runtime metadata: ' + str(metadata_path), flush=True)
        while not supervisor.stop.is_set():
            with supervisor.relay_lock:
                if supervisor.relay.poll() is not None:
                    break
            time.sleep(.5)
    finally:
        supervisor.stop.set()
        with supervisor.relay_lock:
            if supervisor.relay:
                terminate(supervisor.relay, RELAY_SHUTDOWN_SECONDS)
        supervisor.close()
        server.shutdown()
        server.server_close()
        endpoint.unlink(missing_ok=True)
        lock.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__, epilog='Example: python3 scripts/warp-dev.py --no-build; use pause/resume/status/restart/stop in a second terminal. Without --settings, no real GPU work is submitted.')
    parser.add_argument('--state', type=Path, default=Path('/tmp') / ('relay-warp-dev-' + str(os.getuid())))
    parser.add_argument('--port', type=int, default=5241)
    parser.add_argument('--no-build', action='store_true')
    parser.add_argument('--count', type=int, default=24, help='Total arriving inputs; persisted inputs count toward this target')
    parser.add_argument('--interval', type=float, default=2, help='Seconds between arrivals after initial burst')
    parser.add_argument('--initial', type=int, default=4)
    parser.add_argument('--size', type=int, default=256, help='Synthetic MRC width and height')
    parser.add_argument('--frames', type=int, default=4)
    parser.add_argument('--mock-delay-ms', type=int, default=250)
    parser.add_argument('--mock-fail-command')
    parser.add_argument('--mock-fail-path')
    parser.add_argument('--settings', type=Path, help='Real GPU workers: JSON object of settings for a new state (input folders, gain, microscope); with --tomo, Warp Tomo settings by section')
    parser.add_argument('--queue', type=Path, help='Real GPU workers: a cluster queue for them, as Relay stores one in queues.relay, in place of this launcher\'s scheduler (new state only)')
    parser.add_argument('--pool', type=int, default=1, help='Worker processes in the pool (new state only)')
    parser.add_argument('--per-device', type=int, default=1, help='Worker processes per GPU (new state only)')
    parser.add_argument('--tomo', action='store_true', help='A Warp Tomo session, on synthetic tilt series unless --settings (new state only)')
    parser.add_argument('--series', type=int, default=8, help='Tilt series to write (--tomo)')
    parser.add_argument('--tilts', type=int, default=9, help='Tilts per series (--tomo)')
    parser.add_argument('--short-series', type=int, default=3, help='The series that stops two tilts early, 0 for none (--tomo)')
    parser.add_argument('--missing-movie-series', type=int, default=5, help='The series whose last tilt movie never comes, 0 for none (--tomo)')
    parser.add_argument('action', nargs='?', default='run', choices=('run', 'status', 'pause', 'resume', 'restart', 'stop', 'inject', 'submit', 'job-status', 'cancel', 'list', 'worker'))
    parser.add_argument('value', nargs='?')
    parser.add_argument('--condition', choices=CONDITIONS, default='normal')
    raw = sys.argv[1:]
    worker_args = []
    if '--' in raw:
        position = raw.index('--')
        raw, worker_args = raw[:position], raw[position + 1:]
    args = parser.parse_args(raw)
    state = args.state.expanduser().resolve()
    if args.action == 'run':
        def stop_signal(signum, frame):
            raise KeyboardInterrupt
        signal.signal(signal.SIGTERM, stop_signal)
    if args.action == 'worker':
        config = json.loads((state / 'worker.json').read_text())
        os.execv(config['dotnet'], [config['dotnet'], config['dll'], *config['args'], *worker_args])
    if args.action == 'run':
        if args.tomo and (args.series < 0 or args.tilts < 5 or args.size > 512):
            parser.error('Use series >= 0, tilts >= 5 and size <= 512 with --tomo')
        if args.count < 0 or args.interval <= 0 or args.size < 64 or args.size > 2048 or args.frames < 1 or args.frames > 64:
            parser.error('Use count >= 0, interval > 0, size 64..2048, frames 1..64')
        run(args, state)
    else:
        values = dict(script=args.value) if args.action == 'submit' else dict(receipt=args.value)
        if args.action == 'inject':
            values = dict(condition=args.condition)
        result = rpc(state, args.action, **values)
        print(json.dumps(result, indent=2) if isinstance(result, dict) else result)


if __name__ == '__main__':
    try:
        main()
    except KeyboardInterrupt:
        pass
    except (RuntimeError, ValueError, OSError, subprocess.CalledProcessError) as error:
        print('warp-dev: ' + str(error), file=sys.stderr)
        sys.exit(1)
