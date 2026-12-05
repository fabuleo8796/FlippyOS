using System;
using System.IO;
using BepInEx;

namespace FlippyOS;

/// Test commands for checking FlippyOS inside the game without touching the keyboard (off unless [Debug] Commands = true).
/// Write one command per line to BepInEx/FlippyOS_cmd.txt; results go to the log.
///   state                   page, pointer, web page and its scroll position
///   go Chrome               open an app from where the phone is (like selecting its icon)
///   url https://...         open a web page in the Chrome app
///   hold down 1.5           hold a phone arrow (up/down/left/right) for N seconds
///   point 384 400           put the Chrome pointer at a design-pixel position
///   wheel -3                turn the mouse wheel N notches (negative = down)
///   click                   press Select
static class DebugCmd
{
    public static int HoldDir; // 1 left, 2 right, 3 up, 4 down
    public static float HoldUntil, Wheel;
    public static bool Click;
    static float nextPoll;

    static string File => Path.Combine(Paths.BepInExRootPath, "FlippyOS_cmd.txt");

    public static void Poll(float now)
    {
        if (!Plugin.Commands.Value || now < nextPoll) return;
        nextPoll = now + 0.25f;
        if (!System.IO.File.Exists(File)) return;
        string[] lines;
        try { lines = System.IO.File.ReadAllLines(File); System.IO.File.Delete(File); }
        catch { return; }
        foreach (var raw in lines)
        {
            var p = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) continue;
            try { Run(p, now); }
            catch (Exception e) { Plugin.Instance.Log.LogWarning($"[cmd] {raw}: {e.Message}"); }
        }
    }

    static void Run(string[] p, float now)
    {
        var log = Plugin.Instance.Log;
        var s = Plugin.Session;
        switch (p[0])
        {
            case "state":
                log.LogInfo("[cmd] " + (s == null ? "phone closed" : s.Describe()));
                break;
            case "go":
                if (s == null) { log.LogInfo("[cmd] phone closed"); break; }
                s.DebugOpen(p[1], now);
                break;
            case "url":
                Browser.Instance?.GetTab(p.Length > 2 ? p[2] : "chrome", 384, 253, 2, null).Navigate(p[1]);
                break;
            case "hold":
                HoldDir = p[1] switch { "left" => 1, "right" => 2, "up" => 3, _ => 4 };
                HoldUntil = now + float.Parse(p[2], System.Globalization.CultureInfo.InvariantCulture);
                break;
            case "point":
                s?.DebugPoint(float.Parse(p[1]), float.Parse(p[2]));
                break;
            case "wheel":
                Wheel += float.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture);
                break;
            case "click":
                Click = true;
                break;
        }
    }
}
