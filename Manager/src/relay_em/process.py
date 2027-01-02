"""Starting, watching and stopping the Relay server process."""

import os
import re
import signal
import socket
import subprocess
import time
from pathlib import Path

from relay_em import ManagerError, installed_version, pidfile, runtime, settings
from relay_em.app import app_dir, relay_environment

# Relay logs this once it accepts requests and has written any setup link (Relay/Services/SetupLink.cs).
READY_MESSAGE = "Relay is ready"
SETUP_FILE = "setup-url"
LISTENING = re.compile(r"Now listening on: (\S+)")
WILDCARD_HOST = re.compile(r"(?<=://)(0\.0\.0\.0|\[::\]|\*|\+)(?=:)")


def log_path(home: Path) -> Path:
    return home / "logs" / "relay.log"


def _command(home: Path, port: int | None, extra: list[str]) -> tuple[list[str], dict[str, str]]:
    if not home.is_dir():
        raise ManagerError(f"{home} doesn't exist; set it up with: relay init {home}")
    app = app_dir()
    dotnet_root = runtime.find_runtime(app)
    if dotnet_root is None:
        raise ManagerError(f"No ASP.NET Core {runtime.describe(runtime.required_version(app))} runtime found; "
                           "install it with: relay init")
    command = [str(dotnet_root / "dotnet"), str(app / "Relay.dll")]
    if port is not None:
        command += ["--port", str(port)]
    return command + extra, relay_environment(app, dotnet_root)


def _refuse_if_running(home: Path) -> None:
    record = pidfile.read(home)
    current = pidfile.state(record)
    if current == "running":
        raise ManagerError(f"Relay is already running (PID {record.pid}).")
    if current == "elsewhere":
        raise ManagerError(f"Relay runs on {record.host} (PID {record.pid}). Stop it there, or delete "
                           f"{pidfile.path(home)} if that machine no longer runs it.")


def _record(home: Path, pid: int, port: int | None) -> None:
    pidfile.write(home, pidfile.PidRecord(pid=pid, host=pidfile.this_host(), started=pidfile.process_start_time(pid),
                                          port=port or settings.configured_port(home), version=installed_version()))


def start(home: Path, port: int | None = None, extra: list[str] = (), timeout: float = 120) -> None:
    """Starts Relay in the background and waits until it's ready; on failure, shows this start's log and fails."""
    _refuse_if_running(home)
    command, env = _command(home, port, list(extra))
    log = log_path(home)
    log.parent.mkdir(parents=True, exist_ok=True)
    offset = log.stat().st_size if log.exists() else 0

    with open(log, "ab") as output:
        process = subprocess.Popen(command, cwd=home, env=env, stdin=subprocess.DEVNULL, stdout=output,
                                   stderr=subprocess.STDOUT, start_new_session=True)
    _record(home, process.pid, port)

    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        text = _read_from(log, offset)
        if READY_MESSAGE in text:
            # Relay listening on every interface is reached through this machine's name.
            addresses = [WILDCARD_HOST.sub(socket.getfqdn(), a) for a in LISTENING.findall(text)]
            print(f"Relay is running (PID {process.pid})" + (f" at {', '.join(addresses)}" if addresses else "") + ".")
            setup = home / SETUP_FILE
            if setup.is_file():
                print(f"Create the administrator account at {setup.read_text().strip()}")
            return
        if process.poll() is not None:
            pidfile.remove(home)
            _print_tail(text)
            raise ManagerError(f"Relay exited during startup (exit code {process.returncode}).")
        time.sleep(0.5)

    _print_tail(_read_from(log, offset))
    raise ManagerError(f"Relay didn't report ready within {timeout:.0f} s. It's still running (PID {process.pid}) "
                       f"so you can investigate; stop it with: relay stop")


def run(home: Path, port: int | None = None, extra: list[str] = ()) -> None:
    """Runs Relay in the foreground, replacing this process: for sbatch scripts, systemd and containers."""
    _refuse_if_running(home)
    command, env = _command(home, port, list(extra))
    os.chdir(home)
    _record(home, os.getpid(), port)
    os.execve(command[0], command, env)


def stop(home: Path, timeout: float = 90) -> None:
    """Asks Relay to shut down, which cancels the work it runs itself, then kills what's left after the timeout."""
    record = pidfile.read(home)
    current = pidfile.state(record)
    if current in ("stopped", "stale"):
        pidfile.remove(home)
        print("Relay is not running.")
        return
    if current == "elsewhere":
        raise ManagerError(f"Relay runs on {record.host} (PID {record.pid}); stop it there.")

    os.kill(record.pid, signal.SIGTERM)
    deadline = time.monotonic() + timeout
    while pidfile.alive(record.pid) and time.monotonic() < deadline:
        time.sleep(0.5)
    if pidfile.alive(record.pid):
        print(f"Relay didn't stop within {timeout:.0f} s; killing it and its child processes.")
        try:
            if os.getpgid(record.pid) == record.pid:
                os.killpg(record.pid, signal.SIGKILL)
            else:
                os.kill(record.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        deadline = time.monotonic() + 10
        while pidfile.alive(record.pid):
            if time.monotonic() > deadline:
                raise ManagerError(f"Relay (PID {record.pid}) survived SIGKILL; check it with: ps -p {record.pid}")
            time.sleep(0.2)
    pidfile.remove(home)
    print("Relay stopped.")


def status(home: Path) -> bool:
    record = pidfile.read(home)
    current = pidfile.state(record)
    if current == "running":
        name = f"Relay {record.version}" if record.version else "Relay"
        details = [f"PID {record.pid}"] + ([f"port {record.port}"] if record.port else [])
        since = time.strftime("%Y-%m-%d %H:%M", time.localtime(pidfile.path(home).stat().st_mtime))
        print(f"{name} is running ({', '.join(details)}) since {since}.")
        setup = home / SETUP_FILE
        if setup.is_file():
            print(f"No accounts yet: create the administrator account at {setup.read_text().strip()}")
        return True
    if current == "elsewhere":
        print(f"relay.pid says Relay runs on {record.host} (PID {record.pid}); check there.")
        return True
    print("Relay is not running.")
    return False


def logs(home: Path, follow: bool = False, lines: int = 100) -> None:
    log = log_path(home)
    if not log.is_file():
        raise ManagerError(f"{log} doesn't exist yet.")
    with open(log, errors="replace") as file:
        for line in file.readlines()[-lines:]:
            print(line, end="")
        while follow:
            line = file.readline()
            if line:
                print(line, end="", flush=True)
            else:
                time.sleep(0.5)


def _read_from(log: Path, offset: int) -> str:
    with open(log, "rb") as file:
        file.seek(offset)
        return file.read().decode(errors="replace")


def _print_tail(text: str, lines: int = 200) -> None:
    print("--- Relay's log from this start ---")
    for line in text.splitlines()[-lines:]:
        print(line)
