import json
import os
import stat
from pathlib import Path

import pytest

FAKE_DOTNET = """#!/bin/sh
# Stands in for `dotnet Relay.dll`: behaves like Relay's startup, controlled by FAKE_RELAY.
trap 'echo "stopping"; exit 0' TERM
case "$FAKE_RELAY" in
  fail) echo "Unhandled exception. relay.json is broken"; exit 3 ;;
  hang) sleep 60 ;;
esac
echo "args: $*"
echo "assemblies: $RELAY_ASSEMBLY_PATH"
[ -n "$FAKE_SETUP" ] && echo "$FAKE_SETUP" > setup-url
echo "[12:00:00 INF] Now listening on: http://0.0.0.0:5001"
echo "[12:00:00 INF] Relay is ready"
while true; do sleep 1; done
"""


def make_dotnet_root(root: Path, aspnetcore_version: str) -> Path:
    (root / "shared" / "Microsoft.AspNetCore.App" / aspnetcore_version).mkdir(parents=True)
    dotnet = root / "dotnet"
    dotnet.write_text(FAKE_DOTNET)
    dotnet.chmod(dotnet.stat().st_mode | stat.S_IXUSR)
    return root


def make_app(app: Path, aspnetcore_version: str = "10.0.0", with_split_assemblies: bool = True) -> Path:
    app.mkdir(parents=True)
    (app / "Relay.dll").write_bytes(b"")
    (app / "Relay.runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {"tfm": "net10.0", "frameworks": [
        {"name": "Microsoft.NETCore.App", "version": aspnetcore_version},
        {"name": "Microsoft.AspNetCore.App", "version": aspnetcore_version}]}}))
    if with_split_assemblies:
        (app / "WarpLib.dll").write_bytes(b"")
        (app / "ElkSharp.dll").write_bytes(b"")
    return app


@pytest.fixture
def installation(tmp_path, monkeypatch):
    """A Relay home, a fake published Relay and a fake .NET install that satisfies it."""
    app = make_app(tmp_path / "app")
    root = make_dotnet_root(tmp_path / "dotnet", "10.0.3")
    home = tmp_path / "home"
    home.mkdir()
    monkeypatch.setenv("RELAY_APP_DIR", str(app))
    monkeypatch.setenv("DOTNET_ROOT", str(root))
    monkeypatch.delenv("FAKE_RELAY", raising=False)
    monkeypatch.delenv("FAKE_SETUP", raising=False)
    return home
