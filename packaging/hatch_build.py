"""Stamps the relay-em wheel with what scripts/build-wheels.sh determined: version, pins and platform."""

import os

from hatchling.builders.hooks.plugin.interface import BuildHookInterface
from hatchling.metadata.plugin.interface import MetadataHookInterface

# The wheels of WarpLib and ElkSharp built from the same checkout; Relay is compiled against exactly these versions.
PINNED = (("RELAY_WARPLIB_VERSION", "warplib-cpu"), ("RELAY_ELKSHARP_VERSION", "elksharp"))


class RelayMetadataHook(MetadataHookInterface):
    def update(self, metadata):
        metadata["version"] = os.environ.get("RELAY_VERSION", "0.0.0.dev0")
        dependencies = list(self.config.get("dependencies", []))
        for variable, distribution in PINNED:
            if os.environ.get(variable):
                dependencies.append(f"{distribution}=={os.environ[variable]}")
        metadata["dependencies"] = dependencies


class RelayWheelHook(BuildHookInterface):
    def initialize(self, version, build_data):
        # The published application contains native libraries (SkiaSharp) and a Linux runner executable.
        platform = os.environ.get("RELAY_WHEEL_PLATFORM")
        if self.target_name == "wheel" and platform:
            build_data["pure_python"] = False
            build_data["tag"] = f"py3-none-{platform}"
