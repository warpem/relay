import os
import socket

import pytest

from relay_em import ManagerError, pidfile, process


def test_start_waits_until_ready_and_stop_ends_it(installation, monkeypatch, capsys):
    monkeypatch.setattr(socket, "getfqdn", lambda: "relay.test")
    monkeypatch.setenv("FAKE_SETUP", "http://relay.test:5001/login?token=abc123")

    process.start(installation, port=5002, timeout=20)
    output = capsys.readouterr().out
    assert "Relay is running" in output and "http://relay.test:5001" in output
    assert "http://relay.test:5001/login?token=abc123" in output

    record = pidfile.read(installation)
    assert pidfile.state(record) == "running"
    assert record.port == 5002
    log = process.log_path(installation).read_text()
    assert "args:" in log and "--port 5002" in log
    assert "assemblies: \n" in log  # the development app has WarpLib and ElkSharp itself

    assert process.status(installation)
    with pytest.raises(ManagerError, match="already running"):
        process.start(installation, timeout=5)

    process.stop(installation, timeout=10)
    assert not pidfile.alive(record.pid)
    assert pidfile.read(installation) is None
    assert "stopping" in process.log_path(installation).read_text()


def test_a_failed_start_shows_that_starts_log(installation, monkeypatch, capsys):
    process.log_path(installation).parent.mkdir()
    process.log_path(installation).write_text("an earlier start's output\n")
    monkeypatch.setenv("FAKE_RELAY", "fail")

    with pytest.raises(ManagerError, match="exited during startup"):
        process.start(installation, timeout=20)

    output = capsys.readouterr().out
    assert "relay.json is broken" in output
    assert "an earlier start" not in output
    assert pidfile.read(installation) is None


def test_a_relay_that_never_gets_ready_is_left_running(installation, monkeypatch):
    monkeypatch.setenv("FAKE_RELAY", "hang")
    with pytest.raises(ManagerError, match="still running"):
        process.start(installation, timeout=1)
    record = pidfile.read(installation)
    assert pidfile.state(record) == "running"
    process.stop(installation, timeout=10)


def test_stop_without_relay_running(installation, capsys):
    process.stop(installation)
    assert "not running" in capsys.readouterr().out


def test_start_refuses_when_the_pid_file_names_another_machine(installation):
    pidfile.write(installation, pidfile.PidRecord(pid=os.getpid(), host="other-node"))
    with pytest.raises(ManagerError, match="runs on other-node"):
        process.start(installation, timeout=5)
    with pytest.raises(ManagerError, match="stop it there"):
        process.stop(installation)


def test_a_home_that_was_never_set_up(tmp_path, installation):
    with pytest.raises(ManagerError, match="relay init"):
        process.start(tmp_path / "missing", timeout=5)
