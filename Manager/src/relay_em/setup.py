"""relay init: writes relay.json for the settings Relay's web interface can't change, and checks the runtime."""

import getpass
import json
import shutil
import subprocess
import urllib.request
from pathlib import Path

from relay_em import ManagerError, runtime, settings
from relay_em.app import app_dir, scripts_dir

SCHEDULER_COMMANDS = ("sbatch", "squeue", "sacct", "bsub", "qsub", "flux")


class Prompter:
    """Asks on the terminal, or takes the default when there's no one to ask."""

    def __init__(self, interactive: bool):
        self.interactive = interactive

    def text(self, question: str, default: str = "") -> str:
        if not self.interactive:
            return default
        suffix = f" [{default}]" if default else ""
        answer = input(f"{question}{suffix}: ").strip()
        return answer or default

    def secret(self, question: str, default: str = "") -> str:
        if not self.interactive:
            return default
        answer = getpass.getpass(f"{question}{' [keep current]' if default else ''}: ")
        return answer or default

    def yes(self, question: str, default: bool) -> bool:
        if not self.interactive:
            return default
        answer = input(f"{question} [{'Y/n' if default else 'y/N'}]: ").strip().lower()
        return default if not answer else answer.startswith("y")


def initialize(home: Path, options, prompter: Prompter) -> None:
    home.mkdir(parents=True, exist_ok=True)
    config = settings.load(home)
    if config:
        print(f"Updating {settings.path(home)}.")

    _server(config, options, prompter)
    _sign_in(config, options, prompter)
    settings.save(home, config)
    print(f"Wrote {settings.path(home)}.")

    _runtime(options, prompter)
    _report_tools()

    start = "relay start" if options.home_is_default else f"relay start --home {home}"
    print(f"\nStart Relay with: {start}")


def _server(config: dict, options, prompter: Prompter) -> None:
    server = config.setdefault("Server", {})
    server["Address"] = options.address or prompter.text(
        "Address to listen on (0.0.0.0 for every network interface, 127.0.0.1 for this machine only)",
        server.get("Address", "0.0.0.0"))
    port = options.port or prompter.text("Port", str(server.get("Port", settings.DEFAULT_PORT)))
    try:
        server["Port"] = int(port)
    except ValueError:
        raise ManagerError(f"The port must be a number, not {port!r}.")

    if options.http:
        certificate = ""
    elif options.certificate is not None:
        certificate = options.certificate
    else:
        certificate = prompter.text("TLS certificate file (.pem or .pfx; leave empty for plain HTTP)",
                                    server.get("Certificate", ""))
    if not certificate:
        for key in ("Certificate", "CertificateKey", "CertificatePassword"):
            server.pop(key, None)
        if server["Address"] not in ("127.0.0.1", "localhost", "::1"):
            print("Without a certificate, passwords cross the network unencrypted.")
        return

    certificate_path = Path(certificate).expanduser().resolve()
    if not certificate_path.is_file():
        raise ManagerError(f"{certificate_path} doesn't exist.")
    server["Certificate"] = str(certificate_path)
    if certificate_path.suffix.lower() in (".pfx", ".p12"):
        server.pop("CertificateKey", None)
        password = options.certificate_password
        if password is None:
            password = prompter.secret("Certificate password (leave empty if it has none)",
                                       server.get("CertificatePassword", ""))
    else:
        key = options.certificate_key
        if key is None:
            key = prompter.text("Private key file (leave empty if the certificate file contains it)",
                                server.get("CertificateKey", ""))
        if key:
            key_path = Path(key).expanduser().resolve()
            if not key_path.is_file():
                raise ManagerError(f"{key_path} doesn't exist.")
            server["CertificateKey"] = str(key_path)
        else:
            server.pop("CertificateKey", None)
        password = options.certificate_password or ""
    if password:
        server["CertificatePassword"] = password
    else:
        server.pop("CertificatePassword", None)


def _sign_in(config: dict, options, prompter: Prompter) -> None:
    current = config.get("Sso", {})
    if options.no_sso:
        config.pop("Sso", None)
        return
    if options.sso_authority:
        authority, client_id = options.sso_authority, options.sso_client_id
        if not client_id:
            raise ManagerError("--sso-authority needs --sso-client-id.")
    elif prompter.yes("Sign in through your institution's OpenID Connect provider instead of Relay accounts?",
                      bool(current.get("Authority"))):
        authority = prompter.text("Issuer URL (it serves /.well-known/openid-configuration)", current.get("Authority", ""))
        client_id = prompter.text("Client ID registered for Relay", current.get("ClientId", ""))
        if not authority or not client_id:
            raise ManagerError("Single sign-on needs both the issuer URL and the client ID.")
    else:
        config.pop("Sso", None)
        return

    problem = check_discovery(authority)
    if problem:
        print(f"Warning: {problem}")
        if prompter.interactive and not prompter.yes("Keep these single sign-on settings anyway?", False):
            raise ManagerError("Single sign-on settings not saved.")
    config["Sso"] = {**current, "Authority": authority.rstrip("/"), "ClientId": client_id}


def check_discovery(authority: str) -> str | None:
    """None if the provider's discovery document names this issuer, else what's wrong."""
    url = authority.rstrip("/") + "/.well-known/openid-configuration"
    try:
        with urllib.request.urlopen(url, timeout=15) as response:
            document = json.load(response)
    except (OSError, ValueError) as e:
        return f"couldn't read {url}: {e}"
    issuer = str(document.get("issuer", "")).rstrip("/")
    if issuer != authority.rstrip("/"):
        return f"the provider's issuer is {issuer}, not {authority}; use that as the issuer URL."
    return None


def _runtime(options, prompter: Prompter) -> None:
    app = app_dir()
    required = runtime.describe(runtime.required_version(app))
    found = runtime.find_runtime(app)
    if found:
        print(f"ASP.NET Core runtime ({required} or newer): {found}")
        return
    if options.no_runtime_install or not prompter.yes(
            f"Relay needs ASP.NET Core {required} or newer. Install it into {runtime.DEFAULT_INSTALL_DIR}?", True):
        print(f"Relay needs ASP.NET Core {required} or newer. Install it and set DOTNET_ROOT, or rerun relay init.")
        return
    runtime.install_runtime(app)
    print(f"Installed ASP.NET Core into {runtime.DEFAULT_INSTALL_DIR}.")


def _report_tools() -> None:
    bakery = scripts_dir() / "bakery"
    working = bakery.is_file() and subprocess.run([str(bakery), "--help"], capture_output=True).returncode == 0
    print(f"Bakery, which draws Relay's plots: {'works' if working else 'not working: reinstall relay-em'}")
    found = [name for name in SCHEDULER_COMMANDS if shutil.which(name)]
    print(f"Scheduler commands on PATH: {', '.join(found) if found else 'none (queues can still run jobs on this machine)'}")
