using System;
using System.IO;
using System.Net;
using System.Threading;
using GlobalEnums;
using HarmonyLib;
using InControl;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongTAS
{
    public enum TasState { Idle, Running, Paused, Driving, Recording }

    /// <summary>
    /// Owns playback, live recording, and external solver drive mode.
    /// Driven once per Unity frame from the start of EarlyUpdate (OnFrameStart) and the
    /// end of PostLateUpdate (OnFrameEnd).
    /// </summary>
    public static class TasRunner
    {
        public static TasState State { get; private set; } = TasState.Idle;
        public static bool OverridingInput => (State == TasState.Running || State == TasState.Paused || State == TasState.Driving) && _armStage == 0;
        public static TasKeys CurrentKeys { get; private set; }
        public static int Frame { get; private set; }          // TAS frames run so far
        public static float Dt { get; private set; }
        public static bool FastForwarding => _fastForward;
        public static bool Waiting => _waiting;
        public static int PostWaitFrame { get; private set; }
        public static TasScript Script => _script;
        public static int CurrentSourceLine => _current?.SourceLine ?? 0;
        public static string LastError { get; private set; }

        private static TasScript _script;
        private static int _lineIdx;
        private static TasLine _current;
        private static int _framesLeft;
        private static bool _waiting;
        private static int _armStage;        // 2: align FixedUpdate phase at frame end, 1: restore Dt, 0: running
        private static int? _lastSeed;       // re-applied on wait-playing release so load length doesn't drift RNG
        private static bool _ranThisFrame;
        private static int _stepBudget;
        private static bool _fastForward;
        private static TasRecorder _recorder;
        private static TasKeys _driveKeys;
        private static IPEndPoint _pendingReplyTo;
        private static bool _recordWasWaiting;

        private enum CheckpointPhase { WaitForMenu, WaitForLoaded, WaitForSceneWarp }

        private sealed class PendingCheckpoint
        {
            public CheckpointMeta Meta;
            public SaveGameData SaveData;
            public CheckpointPhase Phase;
        }

        private static PendingCheckpoint _pendingCheckpoint;

        // Saved state, restored on Stop.
        private static float _origCapture;
        private static int _origVSync, _origTargetFps;
        private static bool _origSuspendBg, _origDisableAsyncLoad;
        private static RigidbodyInterpolation2D? _origHeroInterp;

        // InControl clock override (see Patches.InControlClock).
        internal static float InControlBaseTime;
        public static float InControlTime => InControlBaseTime + Frame * Dt;

        // ---------------------------------------------------------------- frame hooks

        public static void OnFrameStart()
        {
            _ranThisFrame = false;
            while (true)
            {
                Controls.Poll(Handle);
                TickPendingCheckpoint();

                if (State == TasState.Idle) { CurrentKeys = TasKeys.None; return; }
                if (_armStage == 2) return; // OnFrameEnd will set a 1-frame alignment captureDeltaTime
                if (_armStage == 1)
                {
                    // Alignment frame is now running with the aligned Time.time; restore fixed Dt for Frame 1+.
                    Time.captureDeltaTime = Dt;
                    _armStage = 0;
                    return;
                }

                if (State == TasState.Driving)
                {
                    if (_waiting)
                    {
                        if (!HeroControllable())
                        {
                            CurrentKeys = TasKeys.None;
                            Frame++;
                            _ranThisFrame = true;
                            return;
                        }
                        _waiting = false;
                        if (_lastSeed.HasValue) Patches.SeedGameplayRng(_lastSeed.Value);
                        Plugin.Log.LogInfo($"drive-wait released at frame {Frame} scene={GameManager._instance?.sceneName}");
                        FlushPendingDriveReply();
                        continue;
                    }
                    if (_stepBudget == 0)
                    {
                        Thread.Sleep(4);
                        continue;
                    }
                    _stepBudget--;
                    CurrentKeys = _driveKeys;
                    Frame++;
                    PostWaitFrame++;
                    ApplyHeroBodyDeterminism();
                    _recorder?.RecordFrame(CurrentKeys);
                    _ranThisFrame = true;
                    return;
                }

                if (State == TasState.Recording)
                {
                    Frame++;
                    ApplyHeroBodyDeterminism();
                    _ranThisFrame = true;
                    return;
                }

                if (State == TasState.Paused && _stepBudget == 0)
                {
                    Thread.Sleep(4); // frame is frozen: nothing else in the player loop runs
                    continue;
                }

                if (!ResolveFrame(out bool hitBreakpoint)) return; // script finished
                if (hitBreakpoint)
                {
                    Plugin.Log.LogInfo($"Breakpoint at line {_current?.SourceLine}, frame {Frame}");
                    EnterPause();
                    continue;
                }

                if (State == TasState.Paused) _stepBudget--;
                Frame++;
                if (!_waiting) PostWaitFrame++;
                ApplyHeroBodyDeterminism();
                _ranThisFrame = true;
                return;
            }
        }

        public static void OnFrameEnd()
        {
            if (_armStage == 2)
            {
                double fdt = Time.fixedDeltaTime;
                double rem = Time.timeAsDouble - Time.fixedTimeAsDouble;
                double target = 0.5 * fdt;
                double delta = target - rem;
                while (delta < 0.001) delta += fdt;
                Time.captureDeltaTime = (float)delta;
                _armStage = 1;
                Plugin.Log.LogInfo($"FixedUpdate phase align: rem={rem:F6} -> alignDt={delta:F6} (target={target:F6})");
                return;
            }
            if (_ranThisFrame)
            {
                if (State == TasState.Recording && _recorder != null)
                {
                    bool controllable = HeroControllable();
                    if (!controllable)
                    {
                        if (!_recordWasWaiting)
                        {
                            _recorder.AddDirective("wait-playing");
                            _recordWasWaiting = true;
                        }
                    }
                    else
                    {
                        _recordWasWaiting = false;
                        CurrentKeys = TasRecorder.ReadLiveHeroKeys();
                        _recorder.RecordFrame(CurrentKeys);
                    }
                }
                else if (State == TasState.Driving)
                {
                    if (!_waiting && _stepBudget == 0 && _pendingReplyTo != null)
                        FlushPendingDriveReply();
                }
                else
                {
                    FrameLogger.LogFrame(Frame, CurrentKeys, _waiting);
                    if (VideoCapture.Active && !_waiting) VideoCapture.CaptureFrame();
                }
            }
        }

        // ---------------------------------------------------------------- script stepping

        /// <summary>Sets CurrentKeys for this frame. Returns false when the script ended (and stops).</summary>
        private static bool ResolveFrame(out bool hitBreakpoint)
        {
            hitBreakpoint = false;
            while (true)
            {
                if (_waiting)
                {
                    if (!HeroControllable()) { CurrentKeys = TasKeys.None; return true; }
                    _waiting = false;
                    if (_lastSeed.HasValue) Patches.SeedGameplayRng(_lastSeed.Value);
                    double phase = (Time.timeAsDouble - Time.fixedTimeAsDouble) / Time.fixedDeltaTime;
                    Plugin.Log.LogInfo($"wait-playing released at frame {Frame}" +
                                       (_lastSeed.HasValue ? $" (re-seeded {_lastSeed.Value})" : "") +
                                       $" phase={phase:F4}");
                }

                if (_framesLeft > 0)
                {
                    _framesLeft--;
                    CurrentKeys = _current.Keys;
                    return true;
                }

                if (_lineIdx >= _script.Lines.Count)
                {
                    Plugin.Log.LogInfo($"Script finished after {Frame} frames");
                    Stop();
                    return false;
                }

                var line = _script.Lines[_lineIdx++];
                _current = line;
                switch (line.Kind)
                {
                    case TasLineKind.Input:
                        _framesLeft = line.Frames;
                        break;
                    case TasLineKind.Seed:
                        _lastSeed = line.IntArg;
                        Patches.SeedGameplayRng(line.IntArg);
                        Plugin.Log.LogInfo($"seed {line.IntArg}");
                        break;
                    case TasLineKind.LoadSlot:
                        LoadSlot(line.IntArg);
                        break;
                    case TasLineKind.NewGame:
                        NewGame(line.IntArg, line.BoolArg);
                        break;
                    case TasLineKind.SaveCheckpoint:
                        if (!Checkpoints.Save(line.StringArg, _lastSeed, out var saveErr))
                            LastError = saveErr;
                        break;
                    case TasLineKind.LoadCheckpoint:
                        if (!BeginLoadCheckpoint(line.StringArg, out var loadErr))
                            LastError = loadErr;
                        break;
                    case TasLineKind.SkipCutscene:
                        SkipCutscene();
                        break;
                    case TasLineKind.WaitPlaying:
                        _waiting = true;
                        break;
                    case TasLineKind.Breakpoint:
                        hitBreakpoint = true;
                        CurrentKeys = TasKeys.None;
                        return true;
                }
            }
        }

        /// <summary>
        /// Re-seed RNG right when a scene finishes loading (before scene Start() / FSM timers roll random waits)
        /// so variable async load duration on Menu_Title does not drift gameplay scene initialization.
        /// </summary>
        internal static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (State == TasState.Idle || !_lastSeed.HasValue) return;
            Patches.SeedGameplayRng(_lastSeed.Value);
            Plugin.Log.LogInfo($"sceneLoaded '{scene.name}' (re-seeded {_lastSeed.Value})");
        }

        private static void ApplyHeroBodyDeterminism()
        {
            var body = HeroController.instance?.Body;
            if (body == null) return;
            if (!_origHeroInterp.HasValue) _origHeroInterp = body.interpolation;
            if (body.interpolation != RigidbodyInterpolation2D.None)
                body.interpolation = RigidbodyInterpolation2D.None;
        }

        private static void LoadSlot(int slot)
        {
            var gm = GameManager._instance;
            if (gm == null || !gm.IsMenuScene())
            {
                LastError = $"load-slot {slot}: not on the title screen (scene={gm?.sceneName})";
                Plugin.Log.LogError(LastError);
                return;
            }
            Plugin.Log.LogInfo($"load-slot {slot}");
            gm.LoadGameFromUI(slot);
        }

        private static void SkipCutscene()
        {
            var gm = GameManager._instance;
            if (gm == null) return;
            Plugin.Log.LogInfo($"skip-cutscene (scene={gm.sceneName})");
            var opening = UnityEngine.Object.FindAnyObjectByType<OpeningSequence>();
            if (opening != null)
            {
                opening.StartCoroutine(opening.Skip());
                return;
            }
            var helper = UnityEngine.Object.FindAnyObjectByType<CutsceneHelper>();
            if (helper != null)
            {
                helper.StartCoroutine(helper.Skip());
                return;
            }
            gm.SkipCutscene();
        }

        private static bool NewGame(int slot, bool steelSoul)
        {
            var gm = GameManager._instance;
            if (gm == null || !gm.IsMenuScene())
            {
                LastError = $"new-game {slot}: not on the title screen (scene={gm?.sceneName})";
                Plugin.Log.LogError(LastError);
                return false;
            }
            if (slot < 1 || slot > 4)
            {
                LastError = $"new-game: slot must be 1..4, got {slot}";
                Plugin.Log.LogError(LastError);
                return false;
            }

            LastError = null;
            gm.profileID = slot;
            Patches.ClearSceneSeedTrackers();
            if (_lastSeed.HasValue) Patches.SeedGameplayRng(_lastSeed.Value);

            Plugin.Log.LogInfo($"new-game slot={slot} steelSoul={steelSoul}");
            var ui = UIManager.instance;
            if (ui != null)
            {
                Traverse.Create(ui).Field("saveSlot").SetValue(slot);
                ui.StartNewGame(steelSoul, false);
            }
            else
            {
                gm.StartNewGame(steelSoul, false);
            }
            return true;
        }

        private static bool BeginLoadCheckpoint(string name, out string error)
        {
            if (!Checkpoints.Load(name, out var meta, out var saveData, out error))
                return false;

            var gm = GameManager._instance;
            if (gm == null)
            {
                error = "load-checkpoint: GameManager not ready";
                return false;
            }

            LastError = null;
            if (meta.hasSeed)
            {
                _lastSeed = meta.seed;
                Patches.SeedGameplayRng(meta.seed);
            }

            var pending = new PendingCheckpoint { Meta = meta, SaveData = saveData };
            if (gm.IsMenuScene())
            {
                StartCheckpointFromMenu(gm, pending);
            }
            else
            {
                pending.Phase = CheckpointPhase.WaitForMenu;
                _pendingCheckpoint = pending;
                Plugin.Log.LogInfo($"load-checkpoint '{name}': returning to menu before loading slot {meta.slot}");
                gm.ReturnToMainMenuNoSave();
            }
            return true;
        }

        private static void StartCheckpointFromMenu(GameManager gm, PendingCheckpoint pending)
        {
            int slot = pending.Meta.slot >= 1 && pending.Meta.slot <= 4 ? pending.Meta.slot : 4;
            Patches.ClearSceneSeedTrackers();
            if (pending.Meta.hasSeed) Patches.SeedGameplayRng(pending.Meta.seed);

            bool needsWarp = !string.IsNullOrEmpty(pending.Meta.scene) &&
                             !string.Equals(pending.Meta.scene, pending.SaveData.playerData?.respawnScene, StringComparison.Ordinal);

            Plugin.Log.LogInfo(
                $"load-checkpoint '{pending.Meta.name}': LoadGameFromUI(slot={slot}) " +
                $"respawn={pending.SaveData.playerData?.respawnScene} target={pending.Meta.scene} needsWarp={needsWarp}");

            gm.LoadGameFromUI(slot, pending.SaveData);

            if (needsWarp)
            {
                pending.Phase = CheckpointPhase.WaitForLoaded;
                _pendingCheckpoint = pending;
            }
            else
            {
                _pendingCheckpoint = null;
            }
        }

        private static void TickPendingCheckpoint()
        {
            if (_pendingCheckpoint == null) return;
            var gm = GameManager._instance;
            if (gm == null) return;

            switch (_pendingCheckpoint.Phase)
            {
                case CheckpointPhase.WaitForMenu:
                    if (gm.IsMenuScene() && !gm.IsInSceneTransition)
                        StartCheckpointFromMenu(gm, _pendingCheckpoint);
                    break;

                case CheckpointPhase.WaitForLoaded:
                    if (HeroControllableCore())
                    {
                        var meta = _pendingCheckpoint.Meta;
                        if (string.Equals(gm.sceneName, meta.scene, StringComparison.Ordinal))
                        {
                            _pendingCheckpoint = null;
                            break;
                        }
                        Plugin.Log.LogInfo($"load-checkpoint '{meta.name}': warping to scene={meta.scene} gate={meta.entryGateName}");
                        _pendingCheckpoint.Phase = CheckpointPhase.WaitForSceneWarp;
                        gm.ChangeToScene(meta.scene, meta.entryGateName ?? "", 0f);
                    }
                    break;

                case CheckpointPhase.WaitForSceneWarp:
                    if (string.Equals(gm.sceneName, _pendingCheckpoint.Meta.scene, StringComparison.Ordinal) &&
                        HeroControllableCore())
                    {
                        Plugin.Log.LogInfo($"load-checkpoint '{_pendingCheckpoint.Meta.name}': ready in {gm.sceneName}");
                        _pendingCheckpoint = null;
                    }
                    break;
            }
        }

        internal static bool HeroControllable() => _pendingCheckpoint == null && HeroControllableCore();

        private static bool HeroControllableCore()
        {
            var gm = GameManager._instance;
            if (gm == null || gm.GameState != GameState.PLAYING || gm.IsInSceneTransition) return false;
            var hero = HeroController.instance;
            return hero != null && (hero.acceptingInput || (hero.playerData != null && hero.playerData.atBench));
        }

        // ---------------------------------------------------------------- control

        private static void Handle(ControlCommand cmd)
        {
            switch (cmd.Action)
            {
                case ControlAction.StartOrRestart: Start(cmd.Arg); break;
                case ControlAction.Stop: if (State != TasState.Idle) Stop(); break;
                case ControlAction.PauseToggle:
                    if (State == TasState.Running) EnterPause();
                    else if (State == TasState.Paused) Resume();
                    break;
                case ControlAction.Pause: if (State == TasState.Running) EnterPause(); break;
                case ControlAction.Play: if (State == TasState.Paused) Resume(); break;
                case ControlAction.Step:
                    if (State == TasState.Running) EnterPause();
                    if (State == TasState.Paused) _stepBudget += Math.Max(1, cmd.Count);
                    break;
                case ControlAction.FastForward:
                    if (State == TasState.Idle) break;
                    _fastForward = !_fastForward;
                    if (_fastForward && State == TasState.Paused) Resume();
                    ApplyFrameRate();
                    break;
                case ControlAction.Status: break;
                case ControlAction.ReturnToMenu:
                    if (State != TasState.Idle) Stop();
                    _pendingCheckpoint = null;
                    var gm = GameManager._instance;
                    if (gm != null && !gm.IsMenuScene()) gm.ReturnToMainMenuNoSave();
                    break;
                case ControlAction.NewGame:
                    HandleNewGameCommand(cmd);
                    return;
                case ControlAction.SaveCheckpoint:
                    if (!Checkpoints.Save(cmd.Arg, _lastSeed, out var saveErr))
                    {
                        LastError = saveErr;
                        Controls.Reply(cmd, $"error: {saveErr}");
                        return;
                    }
                    LastError = null;
                    break;
                case ControlAction.LoadCheckpoint:
                    if (!BeginLoadCheckpoint(cmd.Arg, out var loadErr))
                    {
                        LastError = loadErr;
                        Controls.Reply(cmd, $"error: {loadErr}");
                        return;
                    }
                    break;
                case ControlAction.ListCheckpoints:
                    Controls.Reply(cmd, "checkpoints=" + string.Join(",", Checkpoints.List()));
                    return;
                case ControlAction.SkipCutscene:
                    SkipCutscene();
                    break;
                case ControlAction.State:
                    Controls.Reply(cmd, WorldState.CaptureStateJson(Frame));
                    return;
                case ControlAction.Geo:
                    Controls.Reply(cmd, WorldState.CaptureGeoJson());
                    return;
                case ControlAction.DriveStart:
                    HandleDriveStart(cmd);
                    return;
                case ControlAction.DriveStep:
                    HandleDriveStep(cmd);
                    return;
                case ControlAction.DriveWait:
                    HandleDriveWait(cmd);
                    return;
                case ControlAction.DriveStop:
                    HandleDriveStop(cmd);
                    return;
                case ControlAction.RecordStart:
                    HandleRecordStart(cmd);
                    return;
                case ControlAction.RecordStop:
                    HandleRecordStop(cmd);
                    return;
                case ControlAction.Warp:
                    HandleWarp(cmd);
                    return;
                case ControlAction.RngTrace:
                    Patches.TraceRng = !Patches.TraceRng;
                    Controls.Reply(cmd, $"rng_trace={Patches.TraceRng}");
                    return;
                case ControlAction.VideoStart:
                    var vpath = string.IsNullOrWhiteSpace(cmd.Arg)
                        ? Path.Combine(Plugin.DataDir, "logs", $"video-{DateTime.Now:yyyyMMdd-HHmmss}.mp4")
                        : cmd.Arg.Trim();
                    float vdt = Dt > 0f ? Dt : Time.fixedDeltaTime;
                    if (!VideoCapture.Start(vpath, vdt, out var verr))
                        Controls.Reply(cmd, $"error: {verr}");
                    else
                        Controls.Reply(cmd, $"video={vpath}");
                    return;
                case ControlAction.VideoStop:
                    var stoppedPath = VideoCapture.Stop();
                    Controls.Reply(cmd, $"video_stopped={stoppedPath}");
                    return;
            }
            Controls.Reply(cmd, StatusLine());
        }

        private static void HandleNewGameCommand(ControlCommand cmd)
        {
            var parts = (cmd.Arg ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 1 || !int.TryParse(parts[0], out int slot) || slot < 1 || slot > 4)
            {
                Controls.Reply(cmd, "error: usage: newgame <1..4> [steel]");
                return;
            }
            bool steel = parts.Length >= 2 &&
                (parts[1].Equals("steel", StringComparison.OrdinalIgnoreCase) ||
                 parts[1].Equals("steel-soul", StringComparison.OrdinalIgnoreCase) ||
                 parts[1].Equals("permadeath", StringComparison.OrdinalIgnoreCase));
            if (!NewGame(slot, steel))
            {
                Controls.Reply(cmd, $"error: {LastError}");
                return;
            }
            Controls.Reply(cmd, StatusLine());
        }

        public static string StatusLine()
        {
            var gm = GameManager._instance;
            var pd = gm?.playerData;
            return $"state={State} frame={Frame} line={CurrentSourceLine} keys={TasScript.FormatKeys(CurrentKeys)} " +
                   $"ff={_fastForward} waiting={_waiting} dt={Dt:R} scene={gm?.sceneName ?? ""} " +
                   $"slot={gm?.profileID ?? 0} steel={(pd != null ? pd.permadeathMode.ToString() : "")}" +
                   (_pendingCheckpoint != null ? $" cp={_pendingCheckpoint.Meta.name}:{_pendingCheckpoint.Phase}" : "") +
                   (LastError != null ? $" error={LastError}" : "");
        }

        public static void Start(string pathOverride = null)
        {
            if (State != TasState.Idle) Stop();

            var path = string.IsNullOrEmpty(pathOverride) ? Plugin.ScriptPath.Value : pathOverride;
            try
            {
                _script = TasScript.Load(path);
                LastError = null;
            }
            catch (Exception e)
            {
                LastError = e.Message;
                Plugin.Log.LogError($"Cannot load script {path}: {e.Message}");
                return;
            }

            Dt = Plugin.FrameDeltaTime.Value > 0f ? Plugin.FrameDeltaTime.Value : Time.fixedDeltaTime;

            _origCapture = Time.captureDeltaTime;
            _origVSync = QualitySettings.vSyncCount;
            _origTargetFps = Application.targetFrameRate;
            _origSuspendBg = InputManager.SuspendInBackground;
            _origDisableAsyncLoad = CheatManager.DisableAsyncSceneLoad;

            Time.captureDeltaTime = Dt;                // fixed game time per rendered frame
            InputManager.SuspendInBackground = false;  // keep InControl ticking when unfocused
            CheatManager.DisableAsyncSceneLoad = true; // dev flag: don't prefetch scenes before fade
            InControlBaseTime = Patches.ReadInControlTime();
            Patches.ClearSceneSeedTrackers();          // per-scene seeds otherwise survive until quit-to-menu

            _lineIdx = 0;
            _current = null;
            _framesLeft = 0;
            _waiting = false;
            _lastSeed = null;
            _origHeroInterp = null;
            PostWaitFrame = 0;
            _stepBudget = 0;
            _fastForward = false;
            Frame = 0;
            CurrentKeys = TasKeys.None;
            _armStage = 2;
            State = Plugin.StartPaused.Value ? TasState.Paused : TasState.Running;
            ApplyFrameRate();

            FrameLogger.Begin(_script, Dt);
            if (Patches.TraceRng)
            {
                var tp = Path.Combine(Plugin.DataDir, "logs", $"rng-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
                Patches.RngTraceWriter = new StreamWriter(tp, false, new System.Text.UTF8Encoding(false));
                Plugin.Log.LogInfo($"RNG trace: {tp}");
            }
            Plugin.Log.LogInfo($"TAS start: {path} ({_script.Lines.Count} lines) dt={Dt:R} fixedDeltaTime={Time.fixedDeltaTime:R} " +
                               $"InControl.updateMode={Patches.InControlUpdateMode()}");
        }

        public static void Stop()
        {
            if (State == TasState.Idle) return;
            State = TasState.Idle;
            _armStage = 0;
            _fastForward = false;
            CurrentKeys = TasKeys.None;

            Time.captureDeltaTime = _origCapture;
            QualitySettings.vSyncCount = _origVSync;
            Application.targetFrameRate = _origTargetFps;
            InputManager.SuspendInBackground = _origSuspendBg;
            CheatManager.DisableAsyncSceneLoad = _origDisableAsyncLoad;
            if (_origHeroInterp.HasValue && HeroController.instance?.Body != null)
                HeroController.instance.Body.interpolation = _origHeroInterp.Value;
            _origHeroInterp = null;
            _pendingReplyTo = null;
            _recorder = null;

            FrameLogger.End();
            if (VideoCapture.Active) VideoCapture.Stop();
            if (Patches.RngTraceWriter != null)
            {
                Patches.RngTraceWriter.Flush();
                Patches.RngTraceWriter.Dispose();
                Patches.RngTraceWriter = null;
            }
            Plugin.Log.LogInfo($"TAS stopped at frame {Frame}");
        }

        private static void BeginFixedTimestepSession(bool fastForward)
        {
            Dt = Plugin.FrameDeltaTime.Value > 0f ? Plugin.FrameDeltaTime.Value : Time.fixedDeltaTime;
            _origCapture = Time.captureDeltaTime;
            _origVSync = QualitySettings.vSyncCount;
            _origTargetFps = Application.targetFrameRate;
            _origSuspendBg = InputManager.SuspendInBackground;
            _origDisableAsyncLoad = CheatManager.DisableAsyncSceneLoad;

            Time.captureDeltaTime = Dt;
            InputManager.SuspendInBackground = false;
            CheatManager.DisableAsyncSceneLoad = true;
            InControlBaseTime = Patches.ReadInControlTime();
            Patches.ClearSceneSeedTrackers();

            _origHeroInterp = null;
            _stepBudget = 0;
            _waiting = false;
            _fastForward = fastForward;
            Frame = 0;
            PostWaitFrame = 0;
            CurrentKeys = TasKeys.None;
            _armStage = 2;
        }

        private static string ResolveScriptOutputPath(string arg, string defaultName)
        {
            var name = string.IsNullOrWhiteSpace(arg) ? defaultName : arg.Trim();
            if (Path.IsPathRooted(name)) return name;
            return Path.Combine(Plugin.DataDir, "scripts", name);
        }

        private static void FlushPendingDriveReply()
        {
            if (_pendingReplyTo == null) return;
            var ep = _pendingReplyTo;
            _pendingReplyTo = null;
            Controls.Reply(new ControlCommand { ReplyTo = ep }, WorldState.CaptureStateJson(Frame));
        }

        private static void HandleDriveStart(ControlCommand cmd)
        {
            if (State != TasState.Idle) Stop();
            var parts = (cmd.Arg ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            var outPath = ResolveScriptOutputPath(parts.Length >= 1 ? parts[0] : null, "recorded.tas");
            int? seed = null;
            string checkpoint = null;
            if (parts.Length >= 2 && int.TryParse(parts[1], out int parsedSeed))
            {
                seed = parsedSeed;
                if (parts.Length >= 3) checkpoint = parts[2];
            }
            else if (parts.Length >= 2)
            {
                checkpoint = parts[1];
            }

            BeginFixedTimestepSession(fastForward: true);
            _recorder = new TasRecorder(outPath);
            _recorder.AddComment($"Recorded in SilksongTAS Drive mode (dt={Dt:R})");
            _lastSeed = seed;
            if (seed.HasValue)
            {
                Patches.SeedGameplayRng(seed.Value);
                _recorder.AddDirective($"seed {seed.Value}");
            }
            if (!string.IsNullOrEmpty(checkpoint))
            {
                _recorder.AddDirective($"load-checkpoint {checkpoint}");
                if (!BeginLoadCheckpoint(checkpoint, out var cpErr))
                {
                    Stop();
                    Controls.Reply(cmd, $"error: {cpErr}");
                    return;
                }
            }

            State = TasState.Driving;
            ApplyFrameRate();
            Plugin.Log.LogInfo($"Drive start: out={outPath} seed={seed?.ToString() ?? "none"} cp={checkpoint ?? "none"}");
            Controls.Reply(cmd, StatusLine());
        }

        private static void HandleDriveStep(ControlCommand cmd)
        {
            if (State != TasState.Driving)
            {
                Controls.Reply(cmd, "error: not in Driving state (call drive-start first)");
                return;
            }
            var parts = (cmd.Arg ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 1 || !int.TryParse(parts[0], out int count) || count < 1)
            {
                Controls.Reply(cmd, "error: usage: drive-step <frames> [keys]");
                return;
            }
            TasKeys keys = TasKeys.None;
            if (parts.Length >= 2)
            {
                try { keys = TasScript.ParseKeys(parts[1]); }
                catch (FormatException e)
                {
                    Controls.Reply(cmd, $"error: {e.Message}");
                    return;
                }
            }
            _driveKeys = keys;
            _stepBudget = count;
            _pendingReplyTo = cmd.ReplyTo;
            // Reply is sent from OnFrameEnd once all `count` frames complete.
        }

        private static void HandleDriveWait(ControlCommand cmd)
        {
            if (State != TasState.Driving)
            {
                Controls.Reply(cmd, "error: not in Driving state (call drive-start first)");
                return;
            }
            _recorder?.AddDirective("wait-playing");
            _waiting = true;
            _pendingReplyTo = cmd.ReplyTo;
            // Reply is sent when HeroControllable() becomes true.
        }

        private static void HandleDriveStop(ControlCommand cmd)
        {
            if (State != TasState.Driving)
            {
                Controls.Reply(cmd, "error: not in Driving state");
                return;
            }
            var saved = _recorder?.Save() ?? "";
            int total = _recorder?.TotalFrames ?? 0;
            Stop();
            Plugin.Log.LogInfo($"Drive stop: saved={saved} frames={total}");
            Controls.Reply(cmd, $"saved={saved} frames={total}");
        }

        private static void HandleRecordStart(ControlCommand cmd)
        {
            if (State != TasState.Idle) Stop();
            var outPath = ResolveScriptOutputPath(cmd.Arg, "human_recorded.tas");
            BeginFixedTimestepSession(fastForward: false);
            _recorder = new TasRecorder(outPath);
            _recorder.AddComment($"Recorded in SilksongTAS human Record mode (dt={Dt:R})");
            _recordWasWaiting = false;
            State = TasState.Recording;
            ApplyFrameRate();
            Plugin.Log.LogInfo($"Record start: out={outPath}");
            Controls.Reply(cmd, StatusLine());
        }

        private static void HandleWarp(ControlCommand cmd)
        {
            var gm = GameManager._instance;
            if (gm == null || gm.IsMenuScene())
            {
                Controls.Reply(cmd, "error: warp requires an active gameplay scene");
                return;
            }
            var parts = (cmd.Arg ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 1)
            {
                Controls.Reply(cmd, "error: usage: warp <scene> [entryGate]");
                return;
            }
            var scene = parts[0];
            var gate = parts.Length >= 2 ? parts[1] : "";
            Plugin.Log.LogInfo($"warp scene={scene} gate={gate}");
            gm.ChangeToScene(scene, gate, 0f);
            Controls.Reply(cmd, StatusLine());
        }

        private static void HandleRecordStop(ControlCommand cmd)
        {
            if (State != TasState.Recording)
            {
                Controls.Reply(cmd, "error: not in Recording state");
                return;
            }
            var saved = _recorder?.Save() ?? "";
            int total = _recorder?.TotalFrames ?? 0;
            Stop();
            Plugin.Log.LogInfo($"Record stop: saved={saved} frames={total}");
            Controls.Reply(cmd, $"saved={saved} frames={total}");
        }

        private static void EnterPause()
        {
            State = TasState.Paused;
            _stepBudget = 0;
            _fastForward = false;
            ApplyFrameRate();
        }

        private static void Resume()
        {
            State = TasState.Running;
            _stepBudget = 0;
        }

        /// <summary>Real-time pacing: 1/Dt fps normally, uncapped while fast-forwarding.
        /// Game time per frame is fixed by captureDeltaTime either way, so pacing never changes the result.</summary>
        private static void ApplyFrameRate()
        {
            if (State == TasState.Idle) return;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = _fastForward ? -1 : Mathf.RoundToInt(1f / Dt);
        }
    }
}
