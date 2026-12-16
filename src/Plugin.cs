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

            ScriptPath = Config.Bind("General", "ScriptPath", Path.Combine(DataDir, "scripts", "current.tas"),
                "TAS script loaded by the Start hotkey / 'start' command.");
            FrameDeltaTime = Config.Bind("General", "FrameDeltaTime", 0f,
                "Game seconds per TAS frame (Time.captureDeltaTime). 0 = use Time.fixedDeltaTime at start.");
            StartPaused = Config.Bind("General", "StartPaused", false, "Pause on the first frame after Start.");
            ShowHud = Config.Bind("General", "ShowHud", true, "Draw the TAS info overlay.");
            ControlPort = Config.Bind("Control", "UdpPort", 47774,
                "Loopback UDP port for tools/tasctl.py. 0 disables the control socket.");

            // macOS virtual key codes (Carbon kVK_*). Polled via CGEventSourceKeyState so they work while paused.
            KeyStart = Config.Bind("Hotkeys", "StartOrRestart", 0x2A, "Default 0x2A = backslash");
            KeyStop = Config.Bind("Hotkeys", "Stop", 0x27, "Default 0x27 = quote (')");
            KeyPauseToggle = Config.Bind("Hotkeys", "PauseToggle", 0x1E, "Default 0x1E = ]");
            KeyFrameAdvance = Config.Bind("Hotkeys", "FrameAdvance", 0x21, "Default 0x21 = [ (hold to repeat)");
            KeyFastForward = Config.Bind("Hotkeys", "FastForwardToggle", 0x18, "Default 0x18 = '=' (runs to next *** breakpoint)");

            WriteExampleScriptIfMissing();

            new Harmony(Guid).PatchAll(typeof(Plugin).Assembly);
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
