using System;
using System.Threading;
using GlobalEnums;
using InControl;
using UnityEngine;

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
        public static bool OverridingInput => State != TasState.Idle && !_armed;
        public static TasKeys CurrentKeys { get; private set; }
        public static int Frame { get; private set; }          // TAS frames run so far
        public static float Dt { get; private set; }
        public static bool FastForwarding => _fastForward;
        public static bool Waiting => _waiting;
        public static TasScript Script => _script;
        public static int CurrentSourceLine => _current?.SourceLine ?? 0;
        public static string LastError { get; private set; }

        private static TasScript _script;
        private static int _lineIdx;
        private static TasLine _current;
        private static int _framesLeft;
        private static bool _waiting;
        private static bool _armed;          // Start requested; first TAS frame begins next frame
        private static bool _ranThisFrame;
        private static int _stepBudget;
        private static bool _fastForward;

        // Saved state, restored on Stop.
        private static float _origCapture;
        private static int _origVSync, _origTargetFps;
        private static bool _origSuspendBg, _origDisableAsyncLoad;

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
                if (_armed) { _armed = false; return; } // let captureDeltaTime take effect first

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
                _ranThisFrame = true;
                return;
            }
        }

        public static void OnFrameEnd()
        {
            if (_ranThisFrame) FrameLogger.LogFrame(Frame, CurrentKeys);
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
                    Plugin.Log.LogInfo($"wait-playing released at frame {Frame}");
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
            return hero != null && hero.acceptingInput;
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
            }
            Controls.Reply(cmd, StatusLine());
        }

        public static string StatusLine() =>
            $"state={State} frame={Frame} line={CurrentSourceLine} keys={TasScript.FormatKeys(CurrentKeys)} " +
            $"ff={_fastForward} waiting={_waiting} dt={Dt:R}" + (LastError != null ? $" error={LastError}" : "");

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
            _stepBudget = 0;
            _fastForward = false;
            Frame = 0;
            CurrentKeys = TasKeys.None;
            _armed = true;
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
            _armed = false;
            _fastForward = false;
            CurrentKeys = TasKeys.None;

            Time.captureDeltaTime = _origCapture;
            QualitySettings.vSyncCount = _origVSync;
            Application.targetFrameRate = _origTargetFps;
            InputManager.SuspendInBackground = _origSuspendBg;
            CheatManager.DisableAsyncSceneLoad = _origDisableAsyncLoad;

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
