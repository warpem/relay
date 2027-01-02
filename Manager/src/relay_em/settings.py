"""relay.json in the Relay home, which Relay reads at startup."""

import json
import os
from pathlib import Path

from relay_em import ManagerError

FILE_NAME = "relay.json"
DEFAULT_PORT = 5001


def path(home: Path) -> Path:
    return home / FILE_NAME


def load(home: Path) -> dict:
    try:
        return json.loads(path(home).read_text())
    except FileNotFoundError:
        return {}
    except ValueError as e:
        raise ManagerError(f"{path(home)} isn't valid JSON: {e}")


def save(home: Path, settings: dict) -> None:
    """Readable by its owner only: it can hold a certificate password."""
    target = path(home)
    temporary = target.with_name(target.name + ".new")
    descriptor = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(descriptor, "w") as file:
        json.dump(settings, file, indent=2)
        file.write("\n")
    os.chmod(temporary, 0o600)
    os.replace(temporary, target)


def configured_port(home: Path) -> int:
    value = load(home).get("Server", {}).get("Port", DEFAULT_PORT)
    try:
        return int(value)
    except (TypeError, ValueError):
        raise ManagerError(f"Server:Port in {path(home)} isn't a number: {value!r}")
