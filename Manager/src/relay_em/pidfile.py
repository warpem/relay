"""relay.pid in the Relay home: which process runs Relay, and on which machine."""

import json
import os
import socket
import subprocess
from dataclasses import asdict, dataclass
from pathlib import Path

FILE_NAME = "relay.pid"


@dataclass
class PidRecord:
    pid: int
    host: str
    started: str | None = None
    port: int | None = None
    version: str | None = None


def path(home: Path) -> Path:
    return home / FILE_NAME


def this_host() -> str:
    return socket.gethostname()


def read(home: Path) -> PidRecord | None:
    try:
        text = path(home).read_text().strip()
    except FileNotFoundError:
        return None
    if text.isdigit():
        # Written by the scripts/relay.sh of earlier releases: a bare PID on this machine.
        return PidRecord(pid=int(text), host=this_host())
    try:
        return PidRecord(**json.loads(text))
    except (ValueError, TypeError):
        return None


def write(home: Path, record: PidRecord) -> None:
    path(home).write_text(json.dumps(asdict(record)) + "\n")


def remove(home: Path) -> None:
    path(home).unlink(missing_ok=True)


def process_start_time(pid: int) -> str | None:
    """Distinguishes the recorded process from a later one that got the same PID."""
    try:
        stat = Path(f"/proc/{pid}/stat").read_text()
        return stat[stat.rindex(")") + 2:].split()[19]
    except (OSError, ValueError, IndexError):
        pass
    try:
        output = subprocess.run(["ps", "-o", "lstart=", "-p", str(pid)], capture_output=True, text=True).stdout.strip()
        return output or None
    except OSError:
        return None


def alive(pid: int) -> bool:
    try:
        finished, _ = os.waitpid(pid, os.WNOHANG)
        if finished == pid:
            return False
    except ChildProcessError:
        pass
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:
        return True
    # An exited process whose parent doesn't reap it (a container's PID 1 often doesn't) still answers signals.
    return not _zombie(pid)


def _zombie(pid: int) -> bool:
    try:
        stat = Path(f"/proc/{pid}/stat").read_text()
        return stat[stat.rindex(")") + 2:].startswith("Z")
    except (OSError, ValueError):
        pass
    try:
        return subprocess.run(["ps", "-o", "stat=", "-p", str(pid)], capture_output=True, text=True).stdout.startswith("Z")
    except OSError:
        return False


def state(record: PidRecord | None) -> str:
    """'running', 'elsewhere' (another machine, can't be checked from here), 'stale' or 'stopped'."""
    if record is None:
        return "stopped"
    if record.host != this_host():
        return "elsewhere"
    if not alive(record.pid):
        return "stale"
    if record.started and process_start_time(record.pid) != record.started:
        return "stale"
    return "running"
