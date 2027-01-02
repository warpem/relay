"""relay update: install another relay-em version into the environment the relay command runs from."""

import shutil
import subprocess
import sys
import time
from pathlib import Path

from relay_em import ManagerError, installed_version, pidfile, process, runtime, settings
from relay_em.app import app_dir
from relay_em.setup import Prompter

DISTRIBUTION = "relay-em"

# State files Relay keeps in its home unless relay.json moves them (RelayConfiguration in Refund).
STATE_KEYS = {"ProjectsPath": "projects.relay", "UsersPath": "users.relay", "QueuesPath": "queues.relay",
              "TokensPath": "tokens.relay", "PatsPath": "pats.relay", "DataProtectionKeysPath": "keys"}


def update(home: Path, version: str | None, wheels: Path | None, prompter: Prompter) -> None:
    record = pidfile.read(home)
    current = pidfile.state(record)
    if current == "elsewhere":
        raise ManagerError(f"Relay runs on {record.host} (PID {record.pid}); stop it there before updating.")
    if current == "running":
        if not prompter.yes("Relay is running and must stop for the update; running jobs it owns are interrupted. "
                            "Stop it?", not prompter.interactive):
            raise ManagerError("Update cancelled.")
        process.stop(home)

    old = installed_version()
    backup = back_up_state(home, old)
    print(f"Copied Relay's state files to {backup}.")

    for command in install_commands(Path(sys.prefix), version, wheels):
        print("$ " + " ".join(command))
        if subprocess.run(command).returncode != 0:
            raise ManagerError("Installing failed; the previous version may still be installed. State backup: "
                               f"{backup}")

    # The new version's code does the rest, in a fresh interpreter.
    command = [sys.executable, "-m", "relay_em", "post-update", "--home", str(home), "--from", old]
    if not prompter.interactive:
        command.append("--yes")
    if subprocess.run(command).returncode != 0:
        raise ManagerError("The update's final step failed.")


def post_update(home: Path, old_version: str, prompter: Prompter) -> None:
    """Runs from the newly installed version: anything the new version needs that pip doesn't install."""
    app = app_dir()
    required = runtime.describe(runtime.required_version(app))
    if runtime.find_runtime(app) is None:
        if not prompter.yes(f"This version needs ASP.NET Core {required}. Install it into "
                            f"{runtime.DEFAULT_INSTALL_DIR}?", True):
            raise ManagerError(f"Relay needs ASP.NET Core {required}; install it, then run relay start.")
        runtime.install_runtime(app)
    print(f"Updated Relay from {old_version} to {installed_version()}. Start it with: relay start"
          + ("" if home == Path.home() / "relay" else f" --home {home}"))


def back_up_state(home: Path, version: str) -> Path:
    configured = settings.load(home).get("Relay", {})
    backup = home / "backups" / f"{time.strftime('%Y%m%d-%H%M%S')}-{version}"
    backup.mkdir(parents=True)
    queues = home / configured.get("QueuesPath", "queues.relay")
    paths = [home / configured.get(key, default) for key, default in STATE_KEYS.items()]
    paths += [queues.with_name(queues.name + ".executions"), settings.path(home)]
    for source in paths:
        if source.is_dir():
            shutil.copytree(source, backup / source.name)
        elif source.is_file():
            shutil.copy2(source, backup / source.name)
    return backup


def installer(prefix: Path) -> str:
    """Which tool manages the environment at prefix: 'uv', 'pipx' or 'pip'."""
    if (prefix / "uv-receipt.toml").is_file():
        return "uv"
    if (prefix / "pipx_metadata.json").is_file():
        return "pipx"
    return "pip"


def install_commands(prefix: Path, version: str | None, wheels: Path | None) -> list[list[str]]:
    tool = installer(prefix)
    if wheels is not None:
        files = sorted(str(f) for f in Path(wheels).glob("*.whl"))
        if not files:
            raise ManagerError(f"{wheels} holds no .whl files.")
        if tool == "uv":
            return [["uv", "tool", "install", "--reinstall", "--find-links", str(wheels), DISTRIBUTION]]
        pip = ["pipx", "runpip", DISTRIBUTION] if tool == "pipx" else [sys.executable, "-m", "pip"]
        # Builds of the same commit share a version, so a plain upgrade would keep the old files.
        return [pip + ["install", "--quiet", "--upgrade", *files],
                pip + ["install", "--quiet", "--force-reinstall", "--no-deps", *files]]

    requirement = f"{DISTRIBUTION}=={version}" if version else DISTRIBUTION
    if tool == "uv":
        return [["uv", "tool", "install", "--reinstall", requirement]]
    if tool == "pipx":
        return [["pipx", "install", "--force", requirement]]
    return [[sys.executable, "-m", "pip", "install", "--quiet", "--upgrade", requirement]]
