"""Finding or installing the ASP.NET Core runtime Relay needs."""

import json
import os
import re
import shutil
import subprocess
import tempfile
import urllib.request
from pathlib import Path

from relay_em import ManagerError

ASPNETCORE = "Microsoft.AspNetCore.App"
INSTALL_SCRIPT_URL = "https://dot.net/v1/dotnet-install.sh"
DEFAULT_INSTALL_DIR = Path.home() / ".dotnet"

Version = tuple[int, int, int]


def parse_version(text: str) -> Version | None:
    match = re.match(r"(\d+)\.(\d+)\.(\d+)", text)
    return tuple(int(part) for part in match.groups()) if match else None


def required_version(app: Path) -> Version:
    """The ASP.NET Core version Relay.runtimeconfig.json asks for."""
    config = json.loads((app / "Relay.runtimeconfig.json").read_text())
    options = config.get("runtimeOptions", {})
    frameworks = options.get("frameworks") or [options.get("framework", {})]
    for framework in frameworks:
        if framework.get("name") == ASPNETCORE:
            version = parse_version(framework.get("version", ""))
            if version:
                return version
    raise ManagerError(f"{app / 'Relay.runtimeconfig.json'} names no {ASPNETCORE} version.")


def installed_versions(root: Path) -> list[Version]:
    shared = root / "shared" / ASPNETCORE
    if not shared.is_dir():
        return []
    return sorted(v for v in (parse_version(entry.name) for entry in shared.iterdir()) if v)


def satisfies(installed: Version, required: Version) -> bool:
    """.NET rolls forward to newer minor and patch releases of the same major version."""
    return installed[0] == required[0] and installed >= required


def candidate_roots() -> list[Path]:
    roots = []
    if os.environ.get("DOTNET_ROOT"):
        roots.append(Path(os.environ["DOTNET_ROOT"]))
    roots.append(DEFAULT_INSTALL_DIR)
    on_path = shutil.which("dotnet")
    if on_path:
        roots.append(Path(on_path).resolve().parent)
    roots += [Path(p) for p in ("/usr/share/dotnet", "/usr/lib/dotnet", "/usr/lib64/dotnet",
                                "/usr/local/share/dotnet", "/opt/dotnet")]
    unique = []
    for root in roots:
        if root not in unique:
            unique.append(root)
    return unique


def find_runtime(app: Path, roots: list[Path] | None = None) -> Path | None:
    required = required_version(app)
    for root in roots if roots is not None else candidate_roots():
        if (root / "dotnet").is_file() and any(satisfies(v, required) for v in installed_versions(root)):
            return root
    return None


def install_runtime(app: Path, target: Path = DEFAULT_INSTALL_DIR) -> Path:
    """Installs ASP.NET Core into target with Microsoft's dotnet-install.sh; needs no administrator rights."""
    major, minor, _ = required_version(app)
    with tempfile.TemporaryDirectory() as scratch:
        script = Path(scratch) / "dotnet-install.sh"
        try:
            with urllib.request.urlopen(INSTALL_SCRIPT_URL, timeout=60) as response:
                script.write_bytes(response.read())
        except OSError as e:
            raise ManagerError(f"Couldn't download {INSTALL_SCRIPT_URL}: {e}. Install ASP.NET Core "
                               f"{major}.{minor} yourself and set DOTNET_ROOT to its folder.")
        result = subprocess.run(["bash", str(script), "--runtime", "aspnetcore", "--channel", f"{major}.{minor}",
                                 "--install-dir", str(target)])
    if result.returncode != 0 or find_runtime(app, [target]) is None:
        raise ManagerError(f"Installing ASP.NET Core {major}.{minor} into {target} failed.")
    return target


def describe(version: Version) -> str:
    return ".".join(str(part) for part in version)
