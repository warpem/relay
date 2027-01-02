"""Relay's application files, the packages holding WarpLib and ElkSharp, and the environment Relay runs in."""

import importlib
import os
import sysconfig
from pathlib import Path

from relay_em import ManagerError

# Packages shipped separately for licensing reasons: (import name, distribution, assembly Relay needs from it).
SPLIT_PACKAGES = (("warplib_cpu", "warplib-cpu", "WarpLib.dll"), ("elksharp", "elksharp", "ElkSharp.dll"))


def app_dir() -> Path:
    """The published Relay inside this package, or the build folder RELAY_APP_DIR names in a development install."""
    bundled = Path(__file__).parent / "app"
    if (bundled / "Relay.dll").is_file():
        return bundled
    override = os.environ.get("RELAY_APP_DIR")
    if override and (Path(override) / "Relay.dll").is_file():
        return Path(override)
    raise ManagerError(
        "Relay's application files are missing from this installation. In a development install, set "
        "RELAY_APP_DIR to a Relay build folder such as bin/debug.")


def assembly_dirs(app: Path) -> list[str]:
    """Folders Relay loads WarpLib and ElkSharp from; a development build already has them next to Relay.dll."""
    directories = []
    for module_name, distribution, assembly in SPLIT_PACKAGES:
        if (app / assembly).is_file():
            continue
        try:
            module = importlib.import_module(module_name)
        except ImportError:
            raise ManagerError(f"{distribution} isn't installed in this Python environment; reinstall relay-em.")
        directories.append(str(module.ASSEMBLY_DIR))
    return directories


def scripts_dir() -> Path:
    """This environment's bin folder, where pip put the bakery command Relay runs."""
    return Path(sysconfig.get_path("scripts"))


def relay_environment(app: Path, dotnet_root: Path) -> dict[str, str]:
    env = dict(os.environ)
    env["DOTNET_ROOT"] = str(dotnet_root)
    env["PATH"] = os.pathsep.join([str(scripts_dir()), str(dotnet_root), env.get("PATH", "")])
    env["ASPNETCORE_ENVIRONMENT"] = "Production"
    directories = assembly_dirs(app)
    if directories:
        env["RELAY_ASSEMBLY_PATH"] = os.pathsep.join(directories)
    else:
        env.pop("RELAY_ASSEMBLY_PATH", None)
    return env
