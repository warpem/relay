"""relay service install: a systemd unit that starts Relay at boot and restarts it after a crash."""

import getpass
import shutil
import sys
from pathlib import Path

from relay_em import ManagerError
from relay_em.app import scripts_dir


def unit(home: Path, user_service: bool) -> str:
    relay = scripts_dir() / "relay"
    account = "" if user_service else f"User={getpass.getuser()}\n"
    return f"""[Unit]
Description=Relay cryo-EM processing server
Wants=network-online.target
After=network-online.target remote-fs.target

[Service]
Type=simple
{account}WorkingDirectory={home}
ExecStart={relay} run --home {home}
UMask=0007
KillMode=mixed
TimeoutStopSec=90
Restart=on-failure
RestartSec=10

[Install]
WantedBy={'default.target' if user_service else 'multi-user.target'}
"""


def install(home: Path, user_service: bool) -> None:
    if not shutil.which("systemctl"):
        raise ManagerError("systemd isn't available here; start Relay with relay start, or relay run in a job script.")
    text = unit(home, user_service)
    if user_service:
        target = Path.home() / ".config" / "systemd" / "user" / "relay.service"
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text)
        print(f"Wrote {target}. Enable it with:\n"
              "  systemctl --user daemon-reload\n"
              "  systemctl --user enable --now relay\n"
              "To keep it running while you're logged out, an administrator runs: "
              f"loginctl enable-linger {getpass.getuser()}")
    else:
        target = home / "relay.service"
        target.write_text(text)
        print(f"Wrote {target}. Install it as root with:\n"
              f"  sudo cp {target} /etc/systemd/system/relay.service\n"
              "  sudo systemctl daemon-reload\n"
              "  sudo systemctl enable --now relay")
    if sys.prefix == sys.base_prefix:
        print("Note: relay isn't installed in its own environment; the unit runs whichever relay is at "
              f"{scripts_dir() / 'relay'}.")
