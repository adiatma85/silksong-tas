using System;
using System.Diagnostics;
using System.IO;
using UnityEngine;

namespace SilksongTAS
{
    /// <summary>
    /// Captures exact-framerate game-only video directly from Unity's framebuffer and pipes raw RGB24
    /// frames into ffmpeg to produce a clean MP4 (no OS Screen Recording permission required).
    /// </summary>
    internal static class VideoCapture
    {
        private static Process _ffmpeg;
        private static Stream _stdin;
        private static RenderTexture _rt;
        private static Texture2D _tex;
        private static int _width = 1280;
        private static int _height = 720;
        private static int _stride = 2; // capture every 2nd TAS frame -> 25 fps at 50 Hz fixedDeltaTime
        private static int _counter;
        private static int _written;
        public static string OutputPath { get; private set; }
        public static bool Active => _ffmpeg != null && !_ffmpeg.HasExited;

        public static bool Start(string outputPath, float dt, out string error)
        {
            error = null;
            Stop();

            var ffmpegBin = FindFfmpeg();
            if (ffmpegBin == null)
            {
                error = "ffmpeg not found (checked /opt/homebrew/bin/ffmpeg, /usr/local/bin/ffmpeg, PATH)";
                return false;
            }

            try
            {
                var dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                double fps = dt > 0f ? (1.0 / dt) / _stride : 25.0;
                var args =
                    $"-y -f rawvideo -pix_fmt rgb24 -s {_width}x{_height} -r {fps:F2} -i - " +
                    $"-vf vflip -c:v libx264 -preset veryfast -crf 23 -pix_fmt yuv420p -movflags +faststart \"{outputPath}\"";

                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegBin,
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                _ffmpeg = Process.Start(psi);
                _ffmpeg.BeginErrorReadLine(); // drain stderr so ffmpeg never blocks
                _stdin = _ffmpeg.StandardInput.BaseStream;

                _rt = new RenderTexture(_width, _height, 0, RenderTextureFormat.ARGB32);
                _tex = new Texture2D(_width, _height, TextureFormat.RGB24, false);
                _counter = 0;
                _written = 0;
                OutputPath = outputPath;

                Plugin.Log.LogInfo($"VideoCapture started: {outputPath} ({_width}x{_height} @ {fps:F1}fps)");
                return true;
            }
            catch (Exception e)
            {
                error = $"VideoCapture failed: {e.Message}";
                Plugin.Log.LogError(error);
                Stop();
                return false;
            }
        }

        public static void CaptureFrame()
        {
            if (!Active || _stdin == null || _rt == null || _tex == null) return;
            if ((_counter++ % _stride) != 0) return;

            try
            {
                ScreenCapture.CaptureScreenshotIntoRenderTexture(_rt);
                var prev = RenderTexture.active;
                RenderTexture.active = _rt;
                _tex.ReadPixels(new Rect(0, 0, _width, _height), 0, 0, false);
                RenderTexture.active = prev;

                var bytes = _tex.GetRawTextureData();
                _stdin.Write(bytes, 0, bytes.Length);
                _written++;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"VideoCapture frame failed: {e.Message}");
                Stop();
            }
        }

        public static string Stop()
        {
            var path = OutputPath;
            int frames = _written;

            try { _stdin?.Flush(); _stdin?.Close(); } catch { }
            _stdin = null;

            if (_ffmpeg != null)
            {
                try
                {
                    if (!_ffmpeg.HasExited) _ffmpeg.WaitForExit(5000);
                    if (!_ffmpeg.HasExited) _ffmpeg.Kill();
                }
                catch { }
                _ffmpeg.Dispose();
                _ffmpeg = null;
            }

            if (_rt != null) { UnityEngine.Object.Destroy(_rt); _rt = null; }
            if (_tex != null) { UnityEngine.Object.Destroy(_tex); _tex = null; }
            OutputPath = null;

            if (!string.IsNullOrEmpty(path))
                Plugin.Log.LogInfo($"VideoCapture stopped: {path} ({frames} frames)");
            return path ?? "";
        }

        private static string FindFfmpeg()
        {
            foreach (var p in new[] { "/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/usr/bin/ffmpeg", "ffmpeg" })
            {
                if (p == "ffmpeg" || File.Exists(p)) return p;
            }
            return null;
        }
    }
}
