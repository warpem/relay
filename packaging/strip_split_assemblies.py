"""Removes from a published Relay the assemblies that only WarpLib and ElkSharp bring in; their own wheels ship them.

Usage: python strip_split_assemblies.py APP_DIR WHEEL...

Works from Relay.deps.json: everything reachable from Relay without passing through WarpLib or ElkSharp stays. The
removed assemblies' files and deps.json entries go, so the .NET host doesn't look for them next to Relay.dll. Fails if
the given wheels don't contain every removed assembly, which would leave Relay unable to load it.
"""

import json
import sys
import zipfile
from pathlib import Path, PurePosixPath

SPLIT_ROOTS = {"WarpLib", "ElkSharp"}


def main(app: Path, wheels: list[Path]) -> None:
    deps_path = app / "Relay.deps.json"
    deps = json.loads(deps_path.read_text())
    target_name, target = next(iter(deps["targets"].items()))
    graph = {key.split("/")[0]: set(entry.get("dependencies", {})) for key, entry in target.items()}

    def reachable(start: set[str], blocked: set[str]) -> set[str]:
        seen, stack = set(), list(start)
        while stack:
            name = stack.pop()
            if name in seen or name in blocked:
                continue
            seen.add(name)
            stack.extend(graph.get(name, ()))
        return seen

    everything = reachable({"Relay"}, set())
    kept = reachable({"Relay"}, SPLIT_ROOTS)
    removed = everything - kept

    assemblies, native = {}, []
    for key, entry in target.items():
        if key.split("/")[0] in removed:
            for asset in entry.get("runtime", {}):
                assemblies[PurePosixPath(asset).name] = key
            native += [*entry.get("native", {}), *entry.get("runtimeTargets", {}), *entry.get("resources", {})]
    shipped = set()
    for wheel in wheels:
        with zipfile.ZipFile(wheel) as archive:
            shipped |= {PurePosixPath(name).name for name in archive.namelist() if name.endswith(".dll")}
    missing = sorted(set(assemblies) - shipped)
    if missing:
        sys.exit(f"error: no wheel ships {', '.join(missing)}, which Relay would then lack")

    files = [Path(name).stem + suffix for name in assemblies for suffix in (".dll", ".pdb", ".xml", ".dll.config")]
    files += native
    for file in files:
        (app / file).unlink(missing_ok=True)
    # No copy of them may stay anywhere in Relay's wheel: legal keeps GPL binaries out of it.
    names = {PurePosixPath(file).name for file in files}
    left = sorted(str(f.relative_to(app)) for f in app.rglob("*") if f.is_file() and f.name in names)
    if left:
        sys.exit(f"error: files of split-out assemblies remain in {app}: {', '.join(left)}")
    for key in [k for k in target if k.split("/")[0] in removed]:
        del target[key]
        deps["libraries"].pop(key, None)
    for entry in target.values():
        for name in removed:
            entry.get("dependencies", {}).pop(name, None)
    deps_path.write_text(json.dumps(deps, indent=2))
    print(f"Removed from {target_name}: {', '.join(sorted(assemblies))}", file=sys.stderr)


if __name__ == "__main__":
    main(Path(sys.argv[1]), [Path(p) for p in sys.argv[2:]])
