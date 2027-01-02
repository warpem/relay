import json
import os
import stat
import subprocess
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from types import SimpleNamespace

import pytest

from conftest import make_app, make_dotnet_root
from relay_em import ManagerError, app, pidfile, runtime, settings, setup, update


# --- pid file ---

def test_a_bare_pid_from_the_old_script_is_read_as_this_machine(tmp_path):
    pidfile.path(tmp_path).write_text(f"{os.getpid()}\n")
    record = pidfile.read(tmp_path)
    assert record.pid == os.getpid() and record.host == pidfile.this_host()
    assert pidfile.state(record) == "running"


def test_an_exited_process_nobody_reaps_is_not_running():
    # Relay's parent after relay start exits is PID 1, which in a container often never reaps it.
    parent = subprocess.Popen([sys.executable, "-c", "import os, time\npid = os.fork()\nif pid == 0:\n    os._exit(0)\n"
                               "print(pid, flush=True)\ntime.sleep(60)"], stdout=subprocess.PIPE, text=True)
    try:
        pid = int(parent.stdout.readline())
        time.sleep(0.5)
        assert not pidfile.alive(pid)
    finally:
        parent.kill()
        parent.wait()


def test_a_reused_pid_is_stale(tmp_path):
    record = pidfile.PidRecord(pid=os.getpid(), host=pidfile.this_host(), started="not this process")
    assert pidfile.state(record) == "stale"


def test_another_machine_is_not_checked_from_here():
    assert pidfile.state(pidfile.PidRecord(pid=1, host="elsewhere.example.org")) == "elsewhere"


# --- runtime ---

def test_the_runtime_must_match_the_major_version_and_be_at_least_as_new(tmp_path):
    published = make_app(tmp_path / "app", aspnetcore_version="10.0.2")
    assert runtime.required_version(published) == (10, 0, 2)
    older = make_dotnet_root(tmp_path / "older", "10.0.1")
    other_major = make_dotnet_root(tmp_path / "eleven", "11.0.0")
    newer_patch = make_dotnet_root(tmp_path / "newer", "10.0.5")
    assert runtime.find_runtime(published, [older, other_major]) is None
    assert runtime.find_runtime(published, [older, other_major, newer_patch]) == newer_patch


def test_a_runtime_folder_without_the_dotnet_host_doesnt_count(tmp_path):
    published = make_app(tmp_path / "app")
    root = make_dotnet_root(tmp_path / "root", "10.0.3")
    (root / "dotnet").unlink()
    assert runtime.find_runtime(published, [root]) is None


# --- split-out assemblies ---

def test_the_published_app_gets_warplib_and_elksharp_from_their_packages(tmp_path, monkeypatch):
    published = make_app(tmp_path / "app", with_split_assemblies=False)
    for module in ("warplib_cpu", "elksharp"):
        package = tmp_path / "site" / module
        (package / "lib").mkdir(parents=True)
        (package / "__init__.py").write_text("from pathlib import Path\nASSEMBLY_DIR = Path(__file__).parent / 'lib'\n")
    monkeypatch.syspath_prepend(str(tmp_path / "site"))
    directories = app.assembly_dirs(published)
    assert directories == [str(tmp_path / "site" / "warplib_cpu" / "lib"), str(tmp_path / "site" / "elksharp" / "lib")]


def test_a_missing_split_package_is_named(tmp_path, monkeypatch):
    published = make_app(tmp_path / "app", with_split_assemblies=False)
    monkeypatch.setitem(sys.modules, "warplib_cpu", None)
    with pytest.raises(ManagerError, match="warplib-cpu isn't installed"):
        app.assembly_dirs(published)


# --- relay.json ---

def test_relay_json_is_private_and_keeps_other_settings(tmp_path):
    settings.path(tmp_path).write_text(json.dumps({"Relay": {"Storage": {"Workers": 4}}}))
    config = settings.load(tmp_path)
    config["Server"] = {"Port": 6001}
    settings.save(tmp_path, config)
    assert stat.S_IMODE(settings.path(tmp_path).stat().st_mode) == 0o600
    assert settings.load(tmp_path) == {"Relay": {"Storage": {"Workers": 4}}, "Server": {"Port": 6001}}
    assert settings.configured_port(tmp_path) == 6001


def init_options(**overrides):
    values = dict(address=None, port=None, certificate=None, certificate_key=None, certificate_password=None,
                  http=False, sso_authority=None, sso_client_id=None, no_sso=False, no_runtime_install=True,
                  home_is_default=False)
    values.update(overrides)
    return SimpleNamespace(**values)


def test_init_writes_the_server_and_certificate(installation, tmp_path):
    certificate = tmp_path / "relay.pfx"
    certificate.write_bytes(b"")
    setup.initialize(installation, init_options(address="127.0.0.1", port=6001, certificate=str(certificate),
                                                certificate_password="secret"), setup.Prompter(False))
    assert settings.load(installation)["Server"] == {
        "Address": "127.0.0.1", "Port": 6001, "Certificate": str(certificate), "CertificatePassword": "secret"}

    setup.initialize(installation, init_options(http=True), setup.Prompter(False))
    assert settings.load(installation)["Server"] == {"Address": "127.0.0.1", "Port": 6001}


def test_init_refuses_a_missing_certificate(installation, tmp_path):
    with pytest.raises(ManagerError, match="doesn't exist"):
        setup.initialize(installation, init_options(certificate=str(tmp_path / "none.pem")), setup.Prompter(False))


class Discovery(BaseHTTPRequestHandler):
    issuer = ""

    def do_GET(self):
        body = json.dumps({"issuer": Discovery.issuer}).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


def test_discovery_must_name_the_configured_issuer():
    server = HTTPServer(("127.0.0.1", 0), Discovery)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    authority = f"http://127.0.0.1:{server.server_port}/realms/cryoem"
    try:
        Discovery.issuer = authority
        assert setup.check_discovery(authority + "/") is None
        Discovery.issuer = "https://idp.example.org/pool"
        assert "https://idp.example.org/pool" in setup.check_discovery(authority)
    finally:
        server.shutdown()


# --- update ---

def test_the_installer_is_recognized_by_its_environment(tmp_path):
    assert update.installer(tmp_path) == "pip"
    (tmp_path / "uv-receipt.toml").write_text("")
    assert update.installer(tmp_path) == "uv"


def test_local_wheels_are_force_reinstalled_with_pip(tmp_path):
    for name in ("relay_em-1.0-py3-none-any.whl", "warplib_cpu-2.0-py3-none-any.whl"):
        (tmp_path / name).write_bytes(b"")
    commands = update.install_commands(tmp_path / "venv", None, tmp_path)
    assert commands[0][-3:] == ["--upgrade", str(tmp_path / "relay_em-1.0-py3-none-any.whl"),
                                str(tmp_path / "warplib_cpu-2.0-py3-none-any.whl")]
    assert "--force-reinstall" in commands[1] and "--no-deps" in commands[1]
    with pytest.raises(ManagerError, match="no .whl"):
        update.install_commands(tmp_path / "venv", None, tmp_path / "venv")


def test_the_backup_holds_the_state_files_wherever_relay_json_puts_them(tmp_path):
    home = tmp_path / "home"
    (home / "keys").mkdir(parents=True)
    (home / "keys" / "key-1.xml").write_text("key")
    elsewhere = tmp_path / "state"
    elsewhere.mkdir()
    (elsewhere / "queues.relay").write_text("queues")
    (elsewhere / "queues.relay.executions").write_text("attempts")
    (home / "users.relay").write_text("users")
    settings.save(home, {"Relay": {"QueuesPath": str(elsewhere / "queues.relay")}})

    backup = update.back_up_state(home, "1.0")
    assert sorted(p.name for p in backup.iterdir()) == [
        "keys", "queues.relay", "queues.relay.executions", "relay.json", "users.relay"]
    assert (backup / "keys" / "key-1.xml").read_text() == "key"


def test_the_version_stays_on_one_line(monkeypatch, capsys):
    from relay_em import cli
    monkeypatch.setattr(cli, "version_text", lambda: "relay-em 0.1.0.dev501+g78161a4; built against Warp " + "2.0.0.dev41+75.g1db03bf54fcf")
    with pytest.raises(SystemExit):
        cli.parser().parse_args(["--version"])
    assert capsys.readouterr().out.count("\n") == 1
