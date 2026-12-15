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
            "wait-playing",
            "   30          # idle",
            "40,R",
            "10, r , J",
            "0,R            # zero-length lines are dropped",
            "***",
            "5,ok,BACK,X",
        });

        Check(s.Lines.Count == 8, $"line count 8 (got {s.Lines.Count})");
        Check(s.Lines[0].Kind == TasLineKind.Seed && s.Lines[0].IntArg == 12345, "seed");
        Check(s.Lines[1].Kind == TasLineKind.LoadSlot && s.Lines[1].IntArg == 1, "load-slot");
        Check(s.Lines[2].Kind == TasLineKind.WaitPlaying, "wait-playing");
        Check(s.Lines[3].Kind == TasLineKind.Input && s.Lines[3].Frames == 30 && s.Lines[3].Keys == TasKeys.None, "idle frames");
        Check(s.Lines[4].Keys == TasKeys.Right && s.Lines[4].Frames == 40, "40,R");
        Check(s.Lines[5].Keys == (TasKeys.Right | TasKeys.Jump), "case/whitespace-insensitive keys");
        Check(s.Lines[6].Kind == TasLineKind.Breakpoint && s.Lines[6].SourceLine == 9, "breakpoint keeps source line");
        Check(s.Lines[7].Keys == (TasKeys.MenuSubmit | TasKeys.MenuCancel | TasKeys.Dash), "multi-letter tokens");
        Check(TasScript.FormatKeys(TasKeys.Right | TasKeys.Jump) == "R+J", "FormatKeys");

        Throws("10,Z", "unknown key rejected");
        Throws("seed", "missing argument rejected");
        Throws("-3,R", "negative frames rejected");
        Throws("abc", "garbage rejected");

        Console.WriteLine(_failures == 0 ? "ALL PASS" : $"{_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }
}
