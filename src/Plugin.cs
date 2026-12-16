using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongTAS
{
    [BepInPlugin(Guid, Name, Version)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "dev.local.silksongtas";
        public const string Name = "SilksongTAS";
        public const string Version = "0.1.0";

        internal static ManualLogSource Log;
        internal static string DataDir;

        internal static ConfigEntry<string> ScriptPath;
        internal static ConfigEntry<float> FrameDeltaTime;
        internal static ConfigEntry<bool> StartPaused;
        internal static ConfigEntry<bool> ShowHud;
        internal static ConfigEntry<int> ControlPort;
        internal static ConfigEntry<int> KeyStart, KeyStop, KeyPauseToggle, KeyFrameAdvance, KeyFastForward;

        private void Awake()
        {
            Log = Logger;
            DataDir = Path.Combine(Paths.BepInExRootPath, "SilksongTAS");
            Directory.CreateDirectory(Path.Combine(DataDir, "scripts"));
            Directory.CreateDirectory(Path.Combine(DataDir, "logs"));
            Directory.CreateDirectory(Path.Combine(DataDir, "checkpoints"));

            ScriptPath = Config.Bind("General", "ScriptPath", Path.Combine(DataDir, "scripts", "current.tas"),
                "TAS script loaded by the Start hotkey / 'start' command.");
            FrameDeltaTime = Config.Bind("General", "FrameDeltaTime", 0f,
                "Game seconds per TAS frame (Time.captureDeltaTime). 0 = use Time.fixedDeltaTime at start.");
            StartPaused = Config.Bind("General", "StartPaused", false, "Pause on the first frame after Start.");
            ShowHud = Config.Bind("General", "ShowHud", true, "Draw the TAS info overlay.");
            ControlPort = Config.Bind("Control", "UdpPort", 47774,
                "Loopback UDP port for tools/tasctl.py. 0 disables the control socket.");

            // Native virtual key codes (macOS Carbon kVK_* / Windows VK_*). Polled via native APIs so they work while paused.
            bool isWindows = Application.platform == RuntimePlatform.WindowsPlayer ||
                             Application.platform == RuntimePlatform.WindowsEditor;
            KeyStart = Config.Bind("Hotkeys", "StartOrRestart", isWindows ? 0xDC : 0x2A,
                "Default backslash (macOS 0x2A / Windows 0xDC)");
            KeyStop = Config.Bind("Hotkeys", "Stop", isWindows ? 0xDE : 0x27,
                "Default quote ' (macOS 0x27 / Windows 0xDE)");
            KeyPauseToggle = Config.Bind("Hotkeys", "PauseToggle", isWindows ? 0xDD : 0x1E,
                "Default ] (macOS 0x1E / Windows 0xDD)");
            KeyFrameAdvance = Config.Bind("Hotkeys", "FrameAdvance", isWindows ? 0xDB : 0x21,
                "Default [ (macOS 0x21 / Windows 0xDB, hold to repeat)");
            KeyFastForward = Config.Bind("Hotkeys", "FastForwardToggle", isWindows ? 0xBB : 0x18,
                "Default = (macOS 0x18 / Windows 0xBB, runs to next *** breakpoint)");

            WriteExampleScriptIfMissing();

            var harmony = new Harmony(Guid);
            harmony.PatchAll(typeof(Plugin).Assembly);
            Patches.InstallGameplayRngIsolation(harmony);
            PlayerLoopHook.Install(TasRunner.OnFrameStart, TasRunner.OnFrameEnd);
            SceneManager.sceneLoaded += TasRunner.OnSceneLoaded;
            Controls.Init(ControlPort.Value);

            Log.LogInfo($"{Name} {Version} loaded. fixedDeltaTime={Time.fixedDeltaTime:R} script={ScriptPath.Value}");
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= TasRunner.OnSceneLoaded;
            Controls.Shutdown();
        }

        private void OnGUI()
        {
            if (ShowHud.Value) Hud.Draw();
        }

        private static void WriteExampleScriptIfMissing()
        {
            var path = ScriptPath.Value;
            if (File.Exists(path)) return;
            File.WriteAllText(path,
                "# SilksongTAS example. Start from the title screen with the save slot present.\n" +
                "seed 12345\n" +
                "load-slot 1\n" +
                "wait-playing\n" +
                "30\n" +
                "40,R\n" +
                "10,R,J\n" +
                "20,R\n" +
                "8,L,J\n" +
                "***\n" +
                "60,R\n" +
                "60\n");
        }
    }
}
