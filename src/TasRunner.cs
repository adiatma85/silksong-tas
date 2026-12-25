using System;
using System.Threading;
using GlobalEnums;
using InControl;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongTAS
{
    public enum TasState { Idle, Running, Paused }

    /// <summary>
    /// Owns playback. Driven once per Unity frame from the start of EarlyUpdate (OnFrameStart) and the
    /// end of PostLateUpdate (OnFrameEnd).
    /// </summary>
    public static class TasRunner
    {
        public static TasState State { get; private set; } = TasState.Idle;
        public static bool OverridingInput => State != TasState.Idle && _armStage == 0;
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

                if (State == TasState.Idle) { CurrentKeys = TasKeys.None; return; }
                if (_armStage == 2) return; // OnFrameEnd will set a 1-frame alignment captureDeltaTime
                if (_armStage == 1)
                {
                    // Alignment frame is now running with the aligned Time.time; restore fixed Dt for Frame 1+.
                    Time.captureDeltaTime = Dt;
                    _armStage = 0;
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
            if (_ranThisFrame) FrameLogger.LogFrame(Frame, CurrentKeys, _waiting);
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
                    if (_lastSeed.HasValue) UnityEngine.Random.InitState(_lastSeed.Value);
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
                        UnityEngine.Random.InitState(line.IntArg);
                        Plugin.Log.LogInfo($"seed {line.IntArg}");
                        break;
                    case TasLineKind.LoadSlot:
                        LoadSlot(line.IntArg);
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
            UnityEngine.Random.InitState(_lastSeed.Value);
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
                Plugin.Log.LogError($"load-slot {slot}: not on the title screen (scene={gm?.sceneName}); ignored");
                return;
            }
            Plugin.Log.LogInfo($"load-slot {slot}");
            gm.LoadGameFromUI(slot);
        }

        internal static bool HeroControllable()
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
                    var gm = GameManager._instance;
                    if (gm != null && !gm.IsMenuScene()) gm.ReturnToMainMenuNoSave();
                    break;
            }
            Controls.Reply(cmd, StatusLine());
        }

        public static string StatusLine() =>
            $"state={State} frame={Frame} line={CurrentSourceLine} keys={TasScript.FormatKeys(CurrentKeys)} " +
            $"ff={_fastForward} waiting={_waiting} dt={Dt:R} scene={GameManager._instance?.sceneName ?? ""}" +
            (LastError != null ? $" error={LastError}" : "");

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

            FrameLogger.End();
            Plugin.Log.LogInfo($"TAS stopped at frame {Frame}");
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
