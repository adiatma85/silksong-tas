using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace SilksongTAS
{
    /// <summary>Buttons the TAS can hold on a frame. Mapped to HeroActions by PlayerAction.Name.</summary>
    [Flags]
    public enum TasKeys
    {
        None = 0,
        Left = 1 << 0,
        Right = 1 << 1,
        Up = 1 << 2,
        Down = 1 << 3,
        Jump = 1 << 4,
        Attack = 1 << 5,
        Dash = 1 << 6,
        Cast = 1 << 7,
        QuickCast = 1 << 8,
        SuperDash = 1 << 9,
        DreamNail = 1 << 10,
        Taunt = 1 << 11,
        QuickMap = 1 << 12,
        Inventory = 1 << 13,
        Pause = 1 << 14,
        MenuSubmit = 1 << 15,
        MenuCancel = 1 << 16,
        Evade = 1 << 17,
    }

    public enum TasLineKind
    {
        Input,          // hold Keys for Frames frames
        Seed,           // UnityEngine.Random.InitState(IntArg)
        LoadSlot,       // GameManager.LoadGameFromUI(IntArg) — must be on the title screen
        NewGame,        // StartNewGame in slot IntArg (BoolArg = Steel Soul / permadeath) — title screen
        SaveCheckpoint, // snapshot SaveGameData + metadata to checkpoints/<StringArg>
        LoadCheckpoint, // restore checkpoints/<StringArg> cleanly (works from menu or in-game)
        SkipCutscene,   // GameManager.SkipCutscene()
        WaitPlaying,    // feed no input until the hero is controllable
        Breakpoint,     // "***": pause playback here (fast-forward stops here too)
    }

    public sealed class TasLine
    {
        public TasLineKind Kind;
        public int Frames;
        public TasKeys Keys;
        public int IntArg;
        public bool BoolArg;
        public string StringArg;
        public int SourceLine;

        public override string ToString() => Kind switch
        {
            TasLineKind.Input => $"{Frames},{TasScript.FormatKeys(Keys)}",
            TasLineKind.NewGame => BoolArg ? $"NewGame {IntArg} steel" : $"NewGame {IntArg}",
            TasLineKind.SaveCheckpoint => $"SaveCheckpoint {StringArg}",
            TasLineKind.LoadCheckpoint => $"LoadCheckpoint {StringArg}",
            _ => $"{Kind} {IntArg}",
        };
    }

    /// <summary>
    /// Script format (one command per line, '#' starts a comment):
    ///   seed 12345          seed UnityEngine.Random (also drives the game's per-scene System.Random)
    ///   load-slot 1         load save slot 1 from the title screen
    ///   wait-playing        no input until GameState == PLAYING, not in transition, hero accepting input
    ///   ***                 breakpoint: playback pauses here
    ///   12,R,J              hold Right+Jump for 12 frames
    ///   5                   5 frames of no input
    /// Key tokens: L R U D J(ump) A(ttack) X(dash) C(ast) Q(uickcast) S(uperdash) N(eedle/dreamnail)
    ///             T(aunt) M(ap) I(nventory) P(ause) E(vade) OK BACK
    /// </summary>
    public sealed class TasScript
    {
        public readonly List<TasLine> Lines = new List<TasLine>();
        public string Path;

        private static readonly Dictionary<string, TasKeys> Tokens = new Dictionary<string, TasKeys>(StringComparer.OrdinalIgnoreCase)
        {
            ["L"] = TasKeys.Left, ["R"] = TasKeys.Right, ["U"] = TasKeys.Up, ["D"] = TasKeys.Down,
            ["J"] = TasKeys.Jump, ["A"] = TasKeys.Attack, ["X"] = TasKeys.Dash, ["C"] = TasKeys.Cast,
            ["Q"] = TasKeys.QuickCast, ["S"] = TasKeys.SuperDash, ["N"] = TasKeys.DreamNail,
            ["T"] = TasKeys.Taunt, ["M"] = TasKeys.QuickMap, ["I"] = TasKeys.Inventory,
            ["P"] = TasKeys.Pause, ["E"] = TasKeys.Evade, ["OK"] = TasKeys.MenuSubmit, ["BACK"] = TasKeys.MenuCancel,
        };

        public static TasScript Load(string path)
        {
            var s = Parse(File.ReadAllLines(path));
            s.Path = path;
            return s;
        }

        public static TasScript Parse(IEnumerable<string> rawLines)
        {
            var script = new TasScript();
            int n = 0;
            foreach (var raw in rawLines)
            {
                n++;
                var line = raw;
                int hash = line.IndexOf('#');
                if (hash >= 0) line = line.Substring(0, hash);
                line = line.Trim();
                if (line.Length == 0) continue;

                var parsed = ParseLine(line, n);
                if (parsed.Kind == TasLineKind.Input && parsed.Frames == 0) continue;
                script.Lines.Add(parsed);
            }
            return script;
        }

        private static TasLine ParseLine(string line, int n)
        {
            if (line == "***") return new TasLine { Kind = TasLineKind.Breakpoint, SourceLine = n };

            var words = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            switch (words[0].ToLowerInvariant())
            {
                case "seed":
                    return new TasLine { Kind = TasLineKind.Seed, IntArg = ParseInt(Arg(words, n), n), SourceLine = n };
                case "load-slot":
                    return new TasLine { Kind = TasLineKind.LoadSlot, IntArg = ParseSlot(Arg(words, n), n), SourceLine = n };
                case "new-game":
                    return ParseNewGame(words, n);
                case "save-checkpoint":
                    return new TasLine { Kind = TasLineKind.SaveCheckpoint, StringArg = ParseCheckpointName(Arg(words, n), n), SourceLine = n };
                case "load-checkpoint":
                    return new TasLine { Kind = TasLineKind.LoadCheckpoint, StringArg = ParseCheckpointName(Arg(words, n), n), SourceLine = n };
                case "skip-cutscene":
                    return new TasLine { Kind = TasLineKind.SkipCutscene, SourceLine = n };
                case "wait-playing":
                    return new TasLine { Kind = TasLineKind.WaitPlaying, SourceLine = n };
            }

            var parts = line.Split(',');
            var result = new TasLine { Kind = TasLineKind.Input, Frames = ParseInt(parts[0].Trim(), n), SourceLine = n };
            if (result.Frames < 0) throw new FormatException($"line {n}: negative frame count");
            for (int i = 1; i < parts.Length; i++)
            {
                var tok = parts[i].Trim();
                if (tok.Length == 0) continue;
                if (!Tokens.TryGetValue(tok, out var key))
                    throw new FormatException($"line {n}: unknown key '{tok}'");
                result.Keys |= key;
            }
            return result;
        }

        private static TasLine ParseNewGame(string[] words, int n)
        {
            int slot = ParseSlot(Arg(words, n), n);
            bool steel = false;
            if (words.Length >= 3)
            {
                var mode = words[2].ToLowerInvariant();
                if (mode == "steel" || mode == "steel-soul" || mode == "steelsoul" || mode == "permadeath")
                    steel = true;
                else if (mode != "normal" && mode != "classic")
                    throw new FormatException($"line {n}: unknown new-game mode '{words[2]}' (expected 'steel' or 'normal')");
            }
            return new TasLine { Kind = TasLineKind.NewGame, IntArg = slot, BoolArg = steel, SourceLine = n };
        }

        private static int ParseSlot(string s, int n)
        {
            int slot = ParseInt(s, n);
            if (slot < 1 || slot > 4)
                throw new FormatException($"line {n}: save slot must be 1..4, got {slot}");
            return slot;
        }

        private static string ParseCheckpointName(string s, int n)
        {
            if (string.IsNullOrWhiteSpace(s))
                throw new FormatException($"line {n}: checkpoint name cannot be empty");
            foreach (char c in s)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') || c == '_' || c == '-';
                if (!ok)
                    throw new FormatException($"line {n}: invalid checkpoint name '{s}' (use letters, digits, '_' or '-')");
            }
            return s;
        }

        private static string Arg(string[] words, int n)
        {
            if (words.Length < 2) throw new FormatException($"line {n}: '{words[0]}' needs an argument");
            return words[1];
        }

        private static int ParseInt(string s, int n)
        {
            if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                throw new FormatException($"line {n}: expected a number, got '{s}'");
            return v;
        }

        public static TasKeys ParseKeys(string spec)
        {
            if (string.IsNullOrWhiteSpace(spec) ||
                spec.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                spec == "-")
                return TasKeys.None;

            TasKeys result = TasKeys.None;
            foreach (var raw in spec.Split(new[] { '+', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var tok = raw.Trim();
                if (tok.Length == 0) continue;
                if (!Tokens.TryGetValue(tok, out var key))
                    throw new FormatException($"unknown key '{tok}'");
                result |= key;
            }
            return result;
        }

        public static string FormatKeys(TasKeys keys)
        {
            if (keys == TasKeys.None) return "";
            var list = new List<string>();
            foreach (var kv in Tokens)
                if ((keys & kv.Value) != 0) list.Add(kv.Key);
            return string.Join("+", list);
        }
    }
}
