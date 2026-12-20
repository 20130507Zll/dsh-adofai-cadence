# Third-party notices

`dsh-adofai-cadence` (Cadence) is a separate plugin that embeds a modified build of an
external open-source project. It is **not** part of `dsh-adofai-player` and does
not change that plugin's offline `.adofai` parser.

## ADOFAI Auto Player

- Project: **JunkoLegend/Adofai-Auto-Player**
- Version: v1.1.0 source tree (adapted locally for this plugin)
- License: MIT — full text in `engine/upstream-src/LICENSE`
- Upstream role: reads the current chart/song clock from the running game and
  sends ordinary Windows `SendInput` key presses. The local modifications are
  listed below.

### Local modifications (all in `engine/upstream-src` and the bundled DLL)

1. `Program.cs` — data directory can be redirected with `ADOFAI_AUTO_DATA`, so
   the plugin's telemetry lives under `~/.dsh/adofai-cadence` and does not touch
   the upstream app's `%LOCALAPPDATA%` folder.
2. `Playback.cs` — run telemetry/CSV is written to `DataDirectory/logs`.
3. `AppSettings.cs` — defaults changed for a new **Precision** profile:
   - 8-key adaptive layout: left `A,S,D,F`, right `J,K,L,SEMICOLON`
   - `ExactTiming = true`, `JitterMs = 0`, `ChordSpreadMs = 0`
   - shorter holds: `HoldMinMs = 10`, `HoldMaxMs = 18`
   - `Humanize` remains true so the settings/persistence contract of upstream
     self-tests keeps working; exact mode still pins all timing noise to zero.
4. `MainWindow.cs` — when `ADOFAI_LIVE_AUTO_ENABLE=1`, the UI arms `Playback`
   immediately at startup. This lets the DSH plugin start in a wait-ready state
   without a physical F8 press. F10 / the Stop button still work.
5. `Playback.cs` — the upstream "state not updated for >30ms → abort run"
   watchdog was relaxed to **250ms** (both the main loop and `Eligible`).
   On a busy Windows desktop a transient frame/GC stall aborted an otherwise
   perfect R run at 171/729 with all 171 judgments `XPerfect`. At 250ms the
   next full R run cleared 729/729 from floor 0 with 0 deaths. The snapshot is
   still timestamped; this only stops treating a brief stall as fatal.

No game executable, save file, or anti-cheat is modified by this project.
Memory is read from the game process and inputs are real keyboard events.

## Other

The DSH host glue (`index.js`, `lib/telemetry.js`, `engine/run-live.ps1`) is
original work written for this plugin and released under the same MIT license
as the rest of the workspace project. See `LICENSE`.
