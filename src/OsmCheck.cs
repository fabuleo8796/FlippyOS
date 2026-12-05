using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx;
using BepInEx.Unity.IL2CPP;

/// FlippyOS does not run together with the Official Speedrun Mod (its author asked for no integrations).
static class OsmCheck
{
    const string Guid = "com.flippingishard.officialspeedrunmod";

    public static bool Found()
    {
        try { if (IL2CPPChainloader.Instance.Plugins.ContainsKey(Guid)) return true; } catch { }
        try
        {
            return Directory.EnumerateFiles(Paths.PluginPath, "*.dll", SearchOption.AllDirectories)
                .Any(f => Path.GetFileName(f).Equals("OfficialSpeedrunMod.dll", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    public static void ShowError()
    {
        // own thread so the game keeps loading behind the box
        new Thread(() =>
        {
            try
            {
                MessageBoxW(IntPtr.Zero,
                    "FlippyOS couldn't load because the Official Speedrun Mod (OSM) is loaded.\n\n" +
                    "The game runs normally, just without FlippyOS.\nTo use FlippyOS, remove OSM from BepInEx/plugins and restart the game.",
                    "FlippyOS", 0x10 | 0x40000 | 0x10000); // error icon, topmost, foreground
            }
            catch { }
        }) { IsBackground = true }.Start();
    }
}
