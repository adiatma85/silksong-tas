using System;
using SilksongTAS;

internal static class Program
{
    private static int _failures;

    private static void Check(bool cond, string what)
    {
        Console.WriteLine($"{(cond ? "PASS" : "FAIL")}  {what}");
        if (!cond) _failures++;
    }

    private static void Throws(string src, string what)
    {
        try { TasScript.Parse(src.Split('\n')); Check(false, what); }
        catch (FormatException e) { Check(true, $"{what} ({e.Message})"); }
    }

    private static int Main()
    {
        var s = TasScript.Parse(new[]
        {
            "# header comment",
            "seed 12345",
            "load-slot 1",
            "new-game 4 steel",
            "new-game 2",
            "save-checkpoint act1_start",
            "load-checkpoint act1_start",
            "skip-cutscene",
            "wait-playing",
            "   30          # idle",
            "40,R",
            "10, r , J",
            "0,R            # zero-length lines are dropped",
            "***",
            "5,ok,BACK,X",
        });

        Check(s.Lines.Count == 13, $"line count 13 (got {s.Lines.Count})");
        Check(s.Lines[0].Kind == TasLineKind.Seed && s.Lines[0].IntArg == 12345, "seed");
        Check(s.Lines[1].Kind == TasLineKind.LoadSlot && s.Lines[1].IntArg == 1, "load-slot");
        Check(s.Lines[2].Kind == TasLineKind.NewGame && s.Lines[2].IntArg == 4 && s.Lines[2].BoolArg, "new-game steel");
        Check(s.Lines[3].Kind == TasLineKind.NewGame && s.Lines[3].IntArg == 2 && !s.Lines[3].BoolArg, "new-game normal");
        Check(s.Lines[4].Kind == TasLineKind.SaveCheckpoint && s.Lines[4].StringArg == "act1_start", "save-checkpoint");
        Check(s.Lines[5].Kind == TasLineKind.LoadCheckpoint && s.Lines[5].StringArg == "act1_start", "load-checkpoint");
        Check(s.Lines[6].Kind == TasLineKind.SkipCutscene, "skip-cutscene");
        Check(s.Lines[7].Kind == TasLineKind.WaitPlaying, "wait-playing");
        Check(s.Lines[8].Kind == TasLineKind.Input && s.Lines[8].Frames == 30 && s.Lines[8].Keys == TasKeys.None, "idle frames");
        Check(s.Lines[9].Keys == TasKeys.Right && s.Lines[9].Frames == 40, "40,R");
        Check(s.Lines[10].Keys == (TasKeys.Right | TasKeys.Jump), "case/whitespace-insensitive keys");
        Check(s.Lines[11].Kind == TasLineKind.Breakpoint && s.Lines[11].SourceLine == 14, "breakpoint keeps source line");
        Check(s.Lines[12].Keys == (TasKeys.MenuSubmit | TasKeys.MenuCancel | TasKeys.Dash), "multi-letter tokens");
        Check(TasScript.FormatKeys(TasKeys.Right | TasKeys.Jump) == "R+J", "FormatKeys");

        Throws("10,Z", "unknown key rejected");
        Throws("seed", "missing argument rejected");
        Throws("load-slot 5", "out-of-range slot rejected");
        Throws("new-game 0", "slot 0 rejected");
        Throws("new-game 4 bogus", "invalid new-game mode rejected");
        Throws("save-checkpoint ../evil", "invalid checkpoint name rejected");
        Throws("load-checkpoint", "missing checkpoint name rejected");
        Throws("-3,R", "negative frames rejected");
        Throws("abc", "garbage rejected");

        Console.WriteLine(_failures == 0 ? "ALL PASS" : $"{_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }
}
