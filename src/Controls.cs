using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEngine;

namespace SilksongTAS
{
    internal enum ControlAction
    {
        StartOrRestart, Stop, PauseToggle, Pause, Play, Step, FastForward, Status, ReturnToMenu,
        NewGame, SaveCheckpoint, LoadCheckpoint, ListCheckpoints, SkipCutscene,
        State, Geo, DriveStart, DriveStep, DriveWait, DriveStop, RecordStart, RecordStop, Warp, RngTrace,
        VideoStart, VideoStop
    }

    internal struct ControlCommand
    {
        public ControlAction Action;
        public int Count;          // Step count
        public string Arg;         // Start: optional script path
        public IPEndPoint ReplyTo; // UDP sender, null for hotkeys
    }

    /// <summary>
    /// Hotkeys (macOS CGEventSourceKeyState / Windows GetAsyncKeyState — both keep working while the main
    /// thread is blocked in pause) plus a loopback UDP command socket for tools/tasctl.py.
    /// </summary>
    internal static class Controls
    {
        [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
        private static extern bool CGEventSourceKeyState(int stateId, ushort key);
        private const int CombinedSessionState = 0;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private static readonly bool IsWindows =
            Application.platform == RuntimePlatform.WindowsPlayer ||
            Application.platform == RuntimePlatform.WindowsEditor;
        private static readonly bool IsMac =
            Application.platform == RuntimePlatform.OSXPlayer ||
            Application.platform == RuntimePlatform.OSXEditor;

        private static bool _keysAvailable = true;
        private static readonly bool[] _prev = new bool[5];
        private static readonly Stopwatch _advanceHeld = new Stopwatch();
        private static long _lastRepeatMs;
        private const int RepeatDelayMs = 400, RepeatIntervalMs = 50;

        private static UdpClient _udp;
        private static Thread _udpThread;
        private static readonly ConcurrentQueue<ControlCommand> _queue = new ConcurrentQueue<ControlCommand>();

        public static void Init(int port)
        {
            if (port <= 0) return;
            try
            {
                _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
                _udpThread = new Thread(UdpLoop) { IsBackground = true, Name = "SilksongTAS-UDP" };
                _udpThread.Start();
                Plugin.Log.LogInfo($"Control socket on udp://127.0.0.1:{port}");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Control socket disabled: {e.Message}");
            }
        }

        public static void Shutdown()
        {
            try { _udp?.Close(); } catch { }
        }

        public static void Reply(ControlCommand cmd, string text)
        {
            if (cmd.ReplyTo == null || _udp == null) return;
            try
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                _udp.Send(bytes, bytes.Length, cmd.ReplyTo);
            }
            catch (Exception e) { Plugin.Log.LogWarning($"reply failed: {e.Message}"); }
        }

        /// <summary>Poll hotkeys once and return every pending command (hotkeys first, then UDP).</summary>
        public static void Poll(Action<ControlCommand> handle)
        {
            PollKeys(handle);
            while (_queue.TryDequeue(out var cmd)) handle(cmd);
        }

        private static void PollKeys(Action<ControlCommand> handle)
        {
            if (!_keysAvailable) return;
            // Keys are global on macOS: ignore them unless the game window is focused.
            // (Application.isFocused is a cached value, so it is still readable while we block the frame.)
            bool focused = Application.isFocused;

            Edge(0, Plugin.KeyStart.Value, focused, () => handle(new ControlCommand { Action = ControlAction.StartOrRestart }));
            Edge(1, Plugin.KeyStop.Value, focused, () => handle(new ControlCommand { Action = ControlAction.Stop }));
            Edge(2, Plugin.KeyPauseToggle.Value, focused, () => handle(new ControlCommand { Action = ControlAction.PauseToggle }));
            Edge(4, Plugin.KeyFastForward.Value, focused, () => handle(new ControlCommand { Action = ControlAction.FastForward }));

            // Frame advance: press = 1 frame; hold = repeat after a short delay.
            bool down = focused && KeyDown(Plugin.KeyFrameAdvance.Value);
            if (down && !_prev[3])
            {
                _advanceHeld.Restart();
                _lastRepeatMs = 0;
                handle(new ControlCommand { Action = ControlAction.Step, Count = 1 });
            }
            else if (down && _advanceHeld.ElapsedMilliseconds > RepeatDelayMs &&
                     _advanceHeld.ElapsedMilliseconds - _lastRepeatMs > RepeatIntervalMs)
            {
                _lastRepeatMs = _advanceHeld.ElapsedMilliseconds;
                handle(new ControlCommand { Action = ControlAction.Step, Count = 1 });
            }
            _prev[3] = down;
        }

        private static void Edge(int slot, int keyCode, bool focused, Action onPress)
        {
            bool down = focused && KeyDown(keyCode);
            if (down && !_prev[slot]) onPress();
            _prev[slot] = down;
        }

        private static bool KeyDown(int keyCode)
        {
            try
            {
                if (IsWindows) return (GetAsyncKeyState(keyCode) & 0x8000) != 0;
                if (IsMac) return CGEventSourceKeyState(CombinedSessionState, (ushort)keyCode);
                _keysAvailable = false;
                Plugin.Log.LogWarning($"Hotkeys disabled on {Application.platform}. Use tools/tasctl.py.");
                return false;
            }
            catch (Exception e)
            {
                _keysAvailable = false;
                Plugin.Log.LogWarning($"Hotkeys disabled (native key polling unavailable: {e.Message}). Use tools/tasctl.py.");
                return false;
            }
        }

        private static void UdpLoop()
        {
            while (true)
            {
                try
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    var data = _udp.Receive(ref from);
                    var text = Encoding.UTF8.GetString(data).Trim();
                    if (TryParse(text, out var cmd))
                    {
                        cmd.ReplyTo = from;
                        _queue.Enqueue(cmd);
                    }
                    else
                    {
                        var err = Encoding.UTF8.GetBytes($"error: unknown command '{text}'");
                        _udp.Send(err, err.Length, from);
                    }
                }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { return; }
                catch (Exception e) { Plugin.Log.LogWarning($"UDP: {e.Message}"); }
            }
        }

        private static bool TryParse(string text, out ControlCommand cmd)
        {
            cmd = default;
            var parts = text.Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            var arg = parts.Length > 1 ? parts[1].Trim() : null;
            switch (parts[0].ToLowerInvariant())
            {
                case "start": cmd.Action = ControlAction.StartOrRestart; cmd.Arg = arg; return true;
                case "stop": cmd.Action = ControlAction.Stop; return true;
                case "pause": cmd.Action = ControlAction.Pause; return true;
                case "play": cmd.Action = ControlAction.Play; return true;
                case "toggle": cmd.Action = ControlAction.PauseToggle; return true;
                case "ff": cmd.Action = ControlAction.FastForward; return true;
                case "status": cmd.Action = ControlAction.Status; return true;
                case "menu": cmd.Action = ControlAction.ReturnToMenu; return true;
                case "newgame":
                case "new-game":
                    if (string.IsNullOrEmpty(arg)) return false;
                    cmd.Action = ControlAction.NewGame;
                    cmd.Arg = arg;
                    return true;
                case "save-cp":
                case "save-checkpoint":
                    if (string.IsNullOrEmpty(arg)) return false;
                    cmd.Action = ControlAction.SaveCheckpoint;
                    cmd.Arg = arg;
                    return true;
                case "load-cp":
                case "load-checkpoint":
                    if (string.IsNullOrEmpty(arg)) return false;
                    cmd.Action = ControlAction.LoadCheckpoint;
                    cmd.Arg = arg;
                    return true;
                case "list-cp":
                case "checkpoints":
                    cmd.Action = ControlAction.ListCheckpoints;
                    return true;
                case "skip":
                case "skip-cutscene":
                    cmd.Action = ControlAction.SkipCutscene;
                    return true;
                case "state":
                    cmd.Action = ControlAction.State;
                    return true;
                case "geo":
                    cmd.Action = ControlAction.Geo;
                    return true;
                case "drive-start":
                    cmd.Action = ControlAction.DriveStart;
                    cmd.Arg = arg;
                    return true;
                case "drive-step":
                    if (string.IsNullOrEmpty(arg)) return false;
                    cmd.Action = ControlAction.DriveStep;
                    cmd.Arg = arg;
                    return true;
                case "drive-wait":
                    cmd.Action = ControlAction.DriveWait;
                    return true;
                case "drive-stop":
                    cmd.Action = ControlAction.DriveStop;
                    return true;
                case "record-start":
                    cmd.Action = ControlAction.RecordStart;
                    cmd.Arg = arg;
                    return true;
                case "record-stop":
                    cmd.Action = ControlAction.RecordStop;
                    return true;
                case "warp":
                    if (string.IsNullOrEmpty(arg)) return false;
                    cmd.Action = ControlAction.Warp;
                    cmd.Arg = arg;
                    return true;
                case "rng-trace":
                    cmd.Action = ControlAction.RngTrace;
                    return true;
                case "video-start":
                    cmd.Action = ControlAction.VideoStart;
                    cmd.Arg = arg;
                    return true;
                case "video-stop":
                    cmd.Action = ControlAction.VideoStop;
                    return true;
                case "step":
                    cmd.Action = ControlAction.Step;
                    cmd.Count = 1;
                    if (arg != null && (!int.TryParse(arg, out cmd.Count) || cmd.Count < 1)) return false;
                    return true;
                default: return false;
            }
        }
    }
}
