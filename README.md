# SilksongTAS

A Silksong-specific TAS tool for macOS and Windows 11, built as a BepInEx 5 plugin that runs inside the game.
v0.1 is a **determinism probe**: script playback, frame advance, and per-frame state logging, so we
can measure whether replaying the same inputs gives the same result.

## Build

```sh
dotnet build src/SilksongTAS.csproj -c Release                  # build only
dotnet build src/SilksongTAS.csproj -c Release -p:Deploy=true   # build + copy into BepInEx/plugins/SilksongTAS
dotnet run --project tests/ScriptTests                           # script parser tests (no game needed)
```

References resolve automatically against the default Steam install:
- **macOS:** `~/Library/Application Support/Steam/steamapps/common/Hollow Knight Silksong`
- **Windows:** `C:\Program Files (x86)\Steam\steamapps\common\Hollow Knight Silksong`

Override with `-p:GameDir="..."` (and `-p:ManagedDir="..."` if needed). Because the compiled
`SilksongTAS.dll` targets `net472`, a DLL built on macOS can also be dropped directly into
`BepInEx\plugins\SilksongTAS\` on Windows 11 without rebuilding.

## Script format

Scripts live in `BepInEx/SilksongTAS/scripts/` (default `current.tas`, created on first launch).

```
# comment
seed 12345                  # UnityEngine.Random.InitState (also seeds the game's per-scene System.Random)
load-slot 1                 # GameManager.LoadGameFromUI(1). Only works on the title screen
new-game 4 steel            # Start a new game in slot 1..4 (optional 'steel' for Steel Soul). Title screen only
save-checkpoint tut01_start # Snapshot SaveGameData + metadata to BepInEx/SilksongTAS/checkpoints/
load-checkpoint tut01_start # Restore a checkpoint cleanly (works from title screen or in-game)
skip-cutscene               # Skip an active cutscene (OpeningSequence, CutsceneHelper, or GameManager)
wait-playing                # no input until GameState==PLAYING, not in a transition, hero.acceptingInput
30                # 30 frames, no input
40,R              # hold Right for 40 frames
10,R,J            # Right + Jump for 10 frames
***               # breakpoint: playback pauses here; fast-forward stops here
```

Keys: `L R U D J`(ump) `A`(ttack) `X`(dash) `C`(ast) `Q`(uick cast) `S`(uper dash) `N`(needle / "Dream Nail" action)
`T`(aunt) `M`(ap) `I`(nventory) `P`(ause) `E`(vade) `OK` `BACK`.

## Controls

| Hotkey (default) | Action |
|---|---|
| `\` | start / restart the script |
| `'` | stop |
| `]` | pause / resume |
| `[` | frame advance (hold to repeat) |
| `=` | fast-forward to the next `***` |

Hotkeys only fire while the game window is focused. You can rebind them (as macOS `kVK_*` or Windows `VK_*`
virtual key codes) in `BepInEx/config/dev.local.silksongtas.cfg`.

You can also control it over loopback UDP, which works without focus and from SSH:

```sh
python3 tools/tasctl.py start | stop | pause | play | toggle | ff | menu | status
python3 tools/tasctl.py step 10
python3 tools/tasctl.py newgame 4 steel
python3 tools/tasctl.py save-cp tut01_start | load-cp tut01_start | list-cp
python3 tools/tasctl.py skip
python3 tools/tasctl.py state | geo
python3 tools/tasctl.py record-start human.tas | record-stop
python3 tools/solver_poc.py --out poc_solver.tas --checkpoint tut01_awake --rooms 2 --kills 1
```

## How it works

| Concern | Mechanism |
|---|---|
| Fixed time per frame | `Time.captureDeltaTime = dt` (default `Time.fixedDeltaTime`), `targetFrameRate = 1/dt`, vsync off. Fast-forward only uncaps fps, so game time per frame stays the same |
| Input | Harmony prefix on InControl `PlayerAction.UpdateBindings`. Every `HeroActions` action gets the scripted value, and real input is ignored. `MoveVector` is derived from Left/Right/Up/Down |
| InControl clock | `InputManager.UpdateCurrentTime` is replaced by the TAS clock instead of `realtimeSinceStartup` |
| Background | `InputManager.SuspendInBackground = false`, so InControl keeps ticking when the window is unfocused |
| RNG | `seed N` → `UnityEngine.Random.InitState`. The game derives `GameManager.SceneSeededRandom` from it. Per-scene seed trackers are cleared on start |
| Scene loads | dev flag `CheatManager.DisableAsyncSceneLoad = true`. Use `wait-playing` to absorb variable load time |
| Pause / frame advance | a PlayerLoop system at the start of `EarlyUpdate` blocks the main thread, so the whole frame freezes. Hotkeys are read with `CGEventSourceKeyState` (macOS) or `GetAsyncKeyState` (Windows), which keep working while blocked |
| Logging | one CSV row per frame (`BepInEx/SilksongTAS/logs/run-*.csv`): scene, state, keys, position, velocity, RNG-state hash |

Everything is restored on stop.

## Tonight's test plan

0. **Disable Sandevistan.** Move `BepInEx/plugins/Sandevistan` into `BepInEx/disabled_plugins/`. Its strings
   show it patches `timeScale` / `FixedDeltaTime`, which would break the fixed timestep.
1. Deploy: `dotnet build src/SilksongTAS.csproj -c Release -p:Deploy=true`, then launch the game from Steam.
2. Check `BepInEx/LogOutput.log` for:
   - `SilksongTAS 0.1.0 loaded. fixedDeltaTime=...`
   - `PlayerLoop hooks installed: EarlyUpdate=True PostLateUpdate=True`
   - no Harmony errors mentioning `UpdateBindings` / `UpdateCurrentTime`
3. On the title screen, edit `BepInEx/SilksongTAS/scripts/current.tas` so `load-slot` points at a save
   you're OK replaying (the default is slot 1). Press `\`. Expected: the save loads, Hornet idles, walks right, jumps,
   then pauses at `***`. Press `[` a few times to frame-advance, then `]` to resume.
   - If the hotkeys do nothing, try `tools/tasctl.py status`. macOS may require Input Monitoring permission
     for `CGEventSourceKeyState`.
   - If `load-slot` misbehaves, delete that line, load the save by hand, and start the script while in-game.
     It begins at `wait-playing`.
4. Determinism runs:
   - **A, same session:** after each run, quit to the title screen and press `\` again. Do 5 runs.
   - **B, fresh process:** quit the game completely between runs. Do 3 runs.
   - Then run `tools/compare_runs.py --latest 5` (and `--latest 3` for B).
5. Send me: the SilksongTAS lines from `LogOutput.log`, the `compare_runs.py` output, and what you saw.
   A `DIFF` with its first divergent frame and column is the most useful result. It tells us which
   source of randomness to fix next.

## Known risks / open questions

- `load-slot` calls `LoadGameFromUI` directly while skipping the save-select menu. UI state may not expect that.
- About 147 lines of decompiled code (InControl included) reference wall-clock time (`realtimeSinceStartup`, `unscaledDeltaTime`, `DateTime.Now`, `Stopwatch`).
  The heaviest are `SceneLoad` (10), `GameManager` (9), `UIManager` (8) and `CameraShakeManager` (5). Load
  timing is expected to vary. Gameplay-relevant uses will show up as a `DIFF`.
- Scene loading is still async (Addressables). `wait-playing` hides variable load length, but anything that
  starts *during* the load may still differ.
- While paused the main thread is blocked, so macOS may show a beach-ball cursor. That's harmless.
- Savestates aren't implemented yet. Next step after determinism holds: scene-level save/reload checkpoints.

## License and disclaimer

The code in this repository is released under the [MIT License](LICENSE). The license does not cover
Hollow Knight: Silksong itself or any other third-party software.

This is an unofficial fan project, not affiliated with or endorsed by Team Cherry. It requires a legally
owned copy of the game. Do not submit TAS runs as real-time human speedruns.
