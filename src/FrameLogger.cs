using System;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace SilksongTAS
{
    /// <summary>
    /// One CSV row per TAS frame, written after the frame's game logic. Two runs of the same script are
    /// deterministic if their CSVs are identical (compare with tools/compare_runs.py).
    /// </summary>
    internal static class FrameLogger
    {
        private static StreamWriter _w;
        private static readonly StringBuilder _sb = new StringBuilder(256);
        public static string CurrentPath { get; private set; }

        public static void Begin(TasScript script, float dt)
        {
            End();
            var name = $"run-{DateTime.Now:yyyyMMdd-HHmmss-fff}.csv";
            CurrentPath = Path.Combine(Plugin.DataDir, "logs", name);
            _w = new StreamWriter(CurrentPath, false, new UTF8Encoding(false));
            _w.WriteLine($"# script={script.Path}");
            _w.WriteLine($"# dt={F(dt)} fixedDeltaTime={F(Time.fixedDeltaTime)} unity={Application.unityVersion}");
            _w.WriteLine("frame,waiting,scene,game_state,transition,accepting,keys,x,y,vx,vy,rng");
            Plugin.Log.LogInfo($"Frame log: {CurrentPath}");
        }

        public static void End()
        {
            if (_w == null) return;
            _w.Flush();
            _w.Dispose();
            _w = null;
        }

        public static void LogFrame(int frame, TasKeys keys, bool waiting)
        {
            if (_w == null) return;
            var gm = GameManager._instance;
            var hero = HeroController.instance;

            _sb.Clear();
            _sb.Append(frame).Append(',')
               .Append(waiting ? 1 : 0).Append(',')
               .Append(gm != null ? gm.sceneName : "").Append(',')
               .Append(gm != null ? gm.GameState.ToString() : "").Append(',')
               .Append(gm != null && gm.IsInSceneTransition ? 1 : 0).Append(',')
               .Append(hero != null && hero.acceptingInput ? 1 : 0).Append(',')
               .Append(TasScript.FormatKeys(keys)).Append(',');

            if (hero != null)
            {
                var body = hero.Body;
                var p = body != null ? (Vector3)body.position : hero.transform.position;
                var v = body != null ? body.linearVelocity : Vector2.zero;
                _sb.Append(F(p.x)).Append(',').Append(F(p.y)).Append(',').Append(F(v.x)).Append(',').Append(F(v.y)).Append(',');
            }
            else
            {
                _sb.Append(",,,,");
            }

            _sb.Append(RngHash());
            _w.WriteLine(_sb.ToString());
        }

        private static string F(float f) => f.ToString("R", CultureInfo.InvariantCulture);

        // UnityEngine.Random.State is an opaque struct; JsonUtility serialises its private seed fields.
        private static string RngHash()
        {
            var json = JsonUtility.ToJson(Patches.GetGameplayRngState());
            uint h = 2166136261;
            foreach (char c in json) { h ^= c; h *= 16777619; }
            return h.ToString("x8");
        }
    }
}
