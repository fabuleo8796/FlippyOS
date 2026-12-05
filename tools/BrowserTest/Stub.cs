// stand-ins for the mod's Plugin (config + log) so Browser.cs and ChromeFinder.cs build outside the game
namespace FlippyOS
{
    class Plugin { public static Plugin Instance = new(); public static Cfg ChromePath = new(); public Logger Log = new(); }
    class Cfg { public string Value = System.Environment.GetEnvironmentVariable("FLIPPYOS_CHROME") ?? ""; }
    class Logger { public void LogInfo(string s) => System.Console.WriteLine("[info] " + s); }
}
