"""The relay command: set up, start, stop and update a Relay installation."""

from importlib.metadata import PackageNotFoundError, version


def installed_version() -> str:
    try:
        return version("relay-em")
    except PackageNotFoundError:
        return "dev"


class ManagerError(Exception):
    """A problem the person running the relay command can act on; printed without a traceback."""
