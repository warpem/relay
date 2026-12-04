# Local Warp development

From the Relay checkout, run:

```sh
python3 scripts/warp-dev.py
```

Requires Python 3.9+, .NET 10 SDK, and Relay's initialized `Warp` submodule. The launcher builds Relay and **its referenced** `Warp/WarpWorker2`, then opens an isolated development server at `http://127.0.0.1:5241`. It prints the session URL and the fixed local login, `warp-dev` / `warp-dev`. Log in and click **Start processing** in the Warp view. No GPU or cluster account is needed.

This is the actual Relay job, session manager, external worker pool, disk protocol, and WarpWorker2 executable. A development-only custom scheduler launches local processes, and a private PATH wrapper adds `--mock` to WarpWorker2. Workers generate illustrative outputs; **MOCK data are not scientific results**. No fake catalog, preprocessed movie, or denoiser state is inserted into the application.

## Iterate

```sh
# Reuse your previous settings and results after rebuilding affected projects:
python3 scripts/warp-dev.py --no-build

# Separate state and port; 24 total inputs with four arriving immediately by default:
python3 scripts/warp-dev.py --state /tmp/my-warp-dev --port 5242 --count 80 --interval 3

# From another terminal (include the same --state when using a custom path):
python3 scripts/warp-dev.py status
python3 scripts/warp-dev.py pause
python3 scripts/warp-dev.py resume
# Gracefully stop the host and its workers from another terminal:
python3 scripts/warp-dev.py stop
python3 scripts/warp-dev.py inject --condition highmotion
python3 scripts/warp-dev.py inject --condition badctf
```

Use Start, Stop, worker count, settings, filters, and exports in the normal UI. `pause` stops new input arrivals, not workers. `--count` is the total input target, including files retained from a previous run. `inject` adds one extra input immediately, even when the source is paused or the count is reached. Other conditions are `normal`, `nosignal` (no Thon rings, as in an empty hole), `thickice`, `fewparticles`, and `fail`.

Inputs are valid, small float MRC stacks, written to temporary names and renamed into the watched directory. `--size` (default 256) and `--frames` (default 4) set input dimensions. The four-movie training trigger and ten training iterations keep a fresh session quick. Fresh sessions enable thickness fitting so the synthetic ice episode appears in its plot. Existing session settings are preserved on restart. `--mock-delay-ms` (default 250) adjusts mock command latency.

For a deterministic failure/retry exercise, launch with `--mock-fail-command MovieProcessCTF --mock-fail-path fail`, then `inject --condition fail`. Stop the launcher, restart without the failure options, and retry the failed exposure in the UI.

## Tilt series

```sh
python3 scripts/warp-dev.py --tomo --state /tmp/my-tomo-dev --port 5243
```

A fresh state with `--tomo` holds a Warp Tomo session instead, on the same mock workers in its Live, Heavy and Denoiser lanes. The launcher writes `--series` tilt series (default 8) of `--tilts` tilts each (default 9, dose-symmetric in 10° steps) into `input/TS_NN/`: one tilt movie every `--interval` seconds, each followed by the series' mdoc listing the tilts so far, so series grow and complete while you watch. Each tilt is stamped with the time it was written, and a restart continues each series where its mdoc ends. The first `--initial` series arrive at once. The minimum tilts are two fewer than `--tilts`: `--short-series` (default 3) stops there and completes after the quiet time, and `--missing-movie-series` (default 5) lists its last tilt without its movie and waits for missing movies; 0 turns either off. Template matching is off; the denoiser trains after three tomograms. `pause`, `resume`, `status` and `stop` work as above; `inject` is for movies only. A state keeps the mode it was made in.

## State and cleanup

Default state is `/tmp/relay-warp-dev-<uid>` (on macOS this resolves to `/private/tmp/...`). `dev-session.json` contains URL, route, and credentials for local browser automation; state directories created before the fixed login keep the generated password recorded there. `logs/relay.log` and `logs/scheduler-*.log` contain application and worker logs. `input/` holds synthetic arrivals; `space/` holds normal Relay job files and exports.

`python3 scripts/warp-dev.py stop`, Ctrl+C, or SIGTERM stops the development host and its owned worker processes. Relaunching reuses the isolated state; use a new `--state` directory for a fresh session. Remove an old state directory only after stopping its launcher. The launcher refuses a nonempty directory without its development marker and prevents simultaneous ownership of a state directory. Existing Relay servers on other ports are untouched. Use fresh state after moving the checkout, because queue templates retain the launcher path.

The scheduler socket and state directory are private to the current OS user. Scheduler receipts are in-memory references to processes created by this launcher. Receipts from an earlier launch report canceled; persisted PIDs are never adopted or killed. This local scheduler is only a development helper, not a production cluster adapter.

## Checks

```sh
python3 -m unittest discover -s scripts/warp-dev -p 'test_*.py'
```

For the real browser regression, follow the command in [Warp documentation](../../docs/warp.md). The browser test requires this launcher to be running and intentionally starts/stops its MOCK session.
