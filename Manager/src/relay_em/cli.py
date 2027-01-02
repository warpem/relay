"""The relay command."""

import argparse
from importlib import metadata
import os
import sys
from pathlib import Path

from relay_em import ManagerError, installed_version, process, service, setup, update

DEFAULT_HOME = Path.home() / "relay"


def resolve_home(value: str | None) -> Path:
    return Path(value or os.environ.get("RELAY_HOME") or DEFAULT_HOME).expanduser().resolve()


def version_text() -> str:
    """relay-em's version and the Warp version it was built against, which the compute nodes should run too."""
    try:
        warp = f"; built against Warp {metadata.version('warplib-cpu')}"
    except metadata.PackageNotFoundError:
        warp = ""
    return f"relay-em {installed_version()}{warp}"


def parser() -> argparse.ArgumentParser:
    home = argparse.ArgumentParser(add_help=False)
    home.add_argument("--home", help=f"Relay's folder for relay.json, state and logs (default: $RELAY_HOME or {DEFAULT_HOME})")

    main = argparse.ArgumentParser(prog="relay", description="Set up, start, stop and update Relay.",
                                   formatter_class=argparse.RawDescriptionHelpFormatter)  # keeps --version on one line
    main.add_argument("--version", action="version", version=version_text())
    commands = main.add_subparsers(dest="command", required=True, metavar="command")

    init = commands.add_parser("init", parents=[home], help="set up a Relay home: network, HTTPS, sign-in, runtime")
    init.add_argument("folder", nargs="?", help="the Relay home to set up (same as --home)")
    init.add_argument("--address", help="IP address to listen on, e.g. 0.0.0.0 or 127.0.0.1")
    init.add_argument("--port", type=int)
    init.add_argument("--certificate", help=".pem or .pfx file for HTTPS")
    init.add_argument("--certificate-key", help="private key file for a .pem certificate")
    init.add_argument("--certificate-password")
    init.add_argument("--http", action="store_true", help="serve plain HTTP, without a certificate")
    init.add_argument("--sso-authority", help="issuer URL of an OpenID Connect provider")
    init.add_argument("--sso-client-id")
    init.add_argument("--no-sso", action="store_true", help="use Relay's own accounts")
    init.add_argument("--no-runtime-install", action="store_true", help="don't offer to install ASP.NET Core")
    init.add_argument("--no-input", action="store_true", help="ask nothing; use the options and current settings")

    for name, description in (("start", "start Relay in the background"), ("run", "run Relay in the foreground"),
                              ("restart", "stop and start Relay")):
        command = commands.add_parser(name, parents=[home], help=description)
        command.add_argument("--port", type=int, help="listen on this port instead of relay.json's")
        command.add_argument("--drop-unloadable-spaces", action="store_true",
                             help="start without spaces that can't be loaded, removing them from their projects")
    commands.add_parser("stop", parents=[home], help="stop Relay")
    commands.add_parser("status", parents=[home], help="is Relay running?")
    logs = commands.add_parser("logs", parents=[home], help="show Relay's log")
    logs.add_argument("-f", "--follow", action="store_true")
    logs.add_argument("-n", "--lines", type=int, default=100)

    upgrade = commands.add_parser("update", parents=[home], help="install another relay-em version")
    source = upgrade.add_mutually_exclusive_group()
    source.add_argument("--version", dest="target_version", help="the version to install (default: the latest)")
    source.add_argument("--wheels", type=Path, help="install the .whl files in this folder")
    upgrade.add_argument("--yes", action="store_true", help="ask nothing: stop Relay and install")

    post = commands.add_parser("post-update", parents=[home], help=argparse.SUPPRESS)
    post.add_argument("--from", dest="old_version", required=True)
    post.add_argument("--yes", action="store_true")

    systemd = commands.add_parser("service", parents=[home], help="systemd integration")
    systemd.add_argument("action", choices=["install"])
    systemd.add_argument("--user", action="store_true", help="a user service, which needs no root access")
    return main


def relay_arguments(args) -> list[str]:
    return ["--drop-unloadable-spaces"] if args.drop_unloadable_spaces else []


def main(argv: list[str] | None = None) -> int:
    # Keep this command's messages in order with those of the programs it runs (pip, dotnet-install) in CI logs.
    sys.stdout.reconfigure(line_buffering=True)
    args = parser().parse_args(argv)
    home = resolve_home(getattr(args, "folder", None) or args.home)
    try:
        match args.command:
            case "init":
                args.home_is_default = home == resolve_home(None)
                setup.initialize(home, args, setup.Prompter(interactive=not args.no_input and sys.stdin.isatty()))
            case "start":
                process.start(home, args.port, relay_arguments(args))
            case "run":
                process.run(home, args.port, relay_arguments(args))
            case "restart":
                process.stop(home)
                process.start(home, args.port, relay_arguments(args))
            case "stop":
                process.stop(home)
            case "status":
                return 0 if process.status(home) else 3
            case "logs":
                process.logs(home, args.follow, args.lines)
            case "update":
                update.update(home, args.target_version, args.wheels,
                              setup.Prompter(interactive=not args.yes and sys.stdin.isatty()))
            case "post-update":
                update.post_update(home, args.old_version, setup.Prompter(interactive=not args.yes and sys.stdin.isatty()))
            case "service":
                service.install(home, args.user)
    except ManagerError as e:
        print(f"relay: {e}", file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        return 130
    return 0
