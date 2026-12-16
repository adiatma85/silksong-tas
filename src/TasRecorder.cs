using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SilksongTAS
{
    /// <summary>
    /// Run-length encodes per-frame TasKeys (plus optional script directives) into a replayable .tas file.
    /// Used by both human live recording (record-start/stop) and external solver drive mode (drive-start/step/stop).
    /// </summary>
    internal sealed class TasRecorder
    {
        private readonly List<string> _lines = new List<string>();
        private TasKeys _runKeys;
        private int _runFrames;

        public string OutputPath { get; }
        public int TotalFrames { get; private set; }

        public TasRecorder(string outputPath)
        {
            OutputPath = outputPath;
        }

        public void AddComment(string comment)
        {
            FlushRun();
            _lines.Add($"# {comment}");
        }

        public void AddDirective(string directive)
        {
            FlushRun();
            _lines.Add(directive);
        }

        public void RecordFrame(TasKeys keys)
        {
            TotalFrames++;
            if (_runFrames > 0 && _runKeys == keys)
            {
                _runFrames++;
                return;
            }
            FlushRun();
            _runKeys = keys;
            _runFrames = 1;
        }

        public void FlushRun()
        {
            if (_runFrames <= 0) return;
            if (_runKeys == TasKeys.None)
            {
                _lines.Add(_runFrames.ToString());
            }
            else
            {
                var tokens = TasScript.FormatKeys(_runKeys).Replace('+', ',');
                _lines.Add($"{_runFrames},{tokens}");
            }
            _runFrames = 0;
            _runKeys = TasKeys.None;
        }

        public string Save()
        {
            FlushRun();
            var dir = Path.GetDirectoryName(OutputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllLines(OutputPath, _lines, new UTF8Encoding(false));
            return OutputPath;
        }

        /// <summary>Reads the player's live HeroActions state for human recording mode.</summary>
        public static TasKeys ReadLiveHeroKeys()
        {
            var ih = InputHandler.Instance;
            var a = ih?.inputActions;
            if (a == null) return TasKeys.None;

            TasKeys k = TasKeys.None;
            if (a.Left.IsPressed) k |= TasKeys.Left;
            if (a.Right.IsPressed) k |= TasKeys.Right;
            if (a.Up.IsPressed) k |= TasKeys.Up;
            if (a.Down.IsPressed) k |= TasKeys.Down;
            if (a.Jump.IsPressed) k |= TasKeys.Jump;
            if (a.Attack.IsPressed) k |= TasKeys.Attack;
            if (a.Dash.IsPressed) k |= TasKeys.Dash;
            if (a.Cast.IsPressed) k |= TasKeys.Cast;
            if (a.QuickCast.IsPressed) k |= TasKeys.QuickCast;
            if (a.SuperDash.IsPressed) k |= TasKeys.SuperDash;
            if (a.DreamNail.IsPressed) k |= TasKeys.DreamNail;
            if (a.Taunt.IsPressed) k |= TasKeys.Taunt;
            if (a.QuickMap.IsPressed) k |= TasKeys.QuickMap;
            if (a.OpenInventory.IsPressed) k |= TasKeys.Inventory;
            if (a.Pause.IsPressed) k |= TasKeys.Pause;
            if (a.MenuSubmit.IsPressed) k |= TasKeys.MenuSubmit;
            if (a.MenuCancel.IsPressed) k |= TasKeys.MenuCancel;
            if (a.Evade.IsPressed) k |= TasKeys.Evade;
            return k;
        }
    }
}
