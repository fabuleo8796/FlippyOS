using System.Linq;
using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using UnityEngine;

namespace FlippyOS;

/// FlippyOS: Flippy's face screen becomes a liquid-glass phone OS.
/// The hook into the game's phone (PhoneOsCanvas) is the one proven in 0.4; the screens are pre-rendered from
/// art/screens.html and shown by Session, with live clock text, a glass focus ring and app-open animations.
[BepInPlugin("com.flippyos.fih", "FlippyOS", Version)]
public class Plugin : BasePlugin
{
    public const string Version = "0.23.0";
    // The App Store database (Supabase). The key is the public read-only one: safe to ship in the mod.
    public const string DefaultStoreUrl = "https://rysbqbfkburokhzrgmzj.supabase.co";
    public const string DefaultStoreKey = "sb_publishable_t_oGCsAUQPCsQAoBGVIaNQ_aDqoOKVV";
    public static Plugin Instance;
    public static ConfigEntry<bool> Enabled, ReducedMotion, Commands, Airplane, FirstStartDone;
    public static ConfigEntry<string> Wallpaper, WebApps;
    public static ConfigEntry<int> Brightness;
    public static ConfigEntry<string> StoreUrl, StoreKey, ChromePath;
    public static Session Session;
    public static EHS.PhoneOsCanvas NativeFlow;
    public static int NativeDepth;   // Skins / Game: Back below this many native screens comes back to FlippyOS (0: the game's own entrance)
    public static bool ResumeHome;   // the next FlippyOS session starts on the Home Screen (back from Skins / Game)
    public static bool Faulted;
    public static float PlaceTripodAt; // the Camera's "Place tripod": Tripod Cam starts placing once the phone has closed
    public static readonly Nav Nav = new();
    Harmony harmony;
    Driver driver;

    public override void Load()
    {
        Instance = this;
        if (OsmCheck.Found())
        {
            Log.LogError("FlippyOS couldn't load because the Official Speedrun Mod (OSM) is installed. Remove one of the two mods.");
            OsmCheck.ShowError();
            return;
        }
        Enabled = Config.Bind("OS", "Enabled", true, "Replace the native phone interface. Restart after changing this file.");
        ReducedMotion = Config.Bind("Appearance", "ReducedMotion", false, "No zoom animations; pages switch instantly.");
        Wallpaper = Config.Bind("Appearance", "Wallpaper", "ocean", "Lock and Home Screen wallpaper: ocean, sunset, aurora or midnight (Settings > Wallpaper).");
        Brightness = Config.Bind("Appearance", "Brightness", 10, new ConfigDescription("Screen brightness 1-10 (Settings > Display & Brightness).", new AcceptableValueRange<int>(1, 10)));
        WebApps = Config.Bind("OS", "WebApps", "", "Web apps added from the App Store (Gemini), comma-separated.");
        // Claude was removed (claude.ai blocks the phone's remote-controlled browser): take it off old Home Screens
        WebApps.Value = string.Join(",", WebApps.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(x => x != "claude"));
        Airplane = Config.Bind("OS", "AirplaneMode", false, "Airplane Mode: the internet apps stay offline (Settings).");
        Commands = Config.Bind("Debug", "Commands", false, "Read test commands from BepInEx/FlippyOS_cmd.txt (for testing).");
        StoreUrl = Config.Bind("Store", "Url", DefaultStoreUrl, "The App Store's Supabase project (https://<project>.supabase.co).");
        StoreKey = Config.Bind("Store", "PublicKey", DefaultStoreKey, "The project's public (anon / publishable) key. Read-only: it can only read the catalog and download apps.");
        ChromePath = Config.Bind("Browser", "Path", "", "Leave empty: FlippyOS finds Chrome, Edge, Brave, Chromium or Vivaldi by itself (on a Mac through Wine too). " +
            "Or the full path of the browser to use, e.g. C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe or /Applications/Google Chrome.app");
        try { Store.FinishUninstalls(); } catch (Exception e) { Log.LogWarning("finishing uninstalls: " + e.Message); }
        FirstStartDone = Config.Bind("OS", "FirstStartDone", false, "False: the next level starts with Flippy switched off, the boot and the quick guide. Set it back to false to see them again.");
        Assets.StartPreload();
        driver = AddComponent<Driver>();
        harmony = new Harmony("com.flippyos.fih");
        harmony.PatchAll();
        Log.LogInfo($"FlippyOS {Version} ready: real-app screens, live clock, glass focus.");
    }

    public static void Release()
    {
        var s = Session;
        Session = null;
        s?.Dispose();
    }

    public static void Fail(Exception ex)
    {
        Faulted = true;
        try { Release(); } catch { }
        Instance.Log.LogError("FlippyOS restored the native phone after an error. Restart to retry. " + ex);
    }

    public override bool Unload()
    {
        Release();
        try { FirstRun.Shutdown(); } catch (Exception e) { Log.LogWarning("switch off (first start): " + e.Message); }
        Browser.Instance?.Dispose();
        harmony?.UnpatchSelf();
        if (driver != null) UnityEngine.Object.Destroy(driver);
        return true;
    }
}

public class Driver : MonoBehaviour
{
    public Driver(IntPtr p) : base(p) { }

    void LateUpdate()
    {
        try
        {
            DebugCmd.Poll(Time.unscaledTime);
            HotLoad.Pump();
            FirstRun.Tick();
            Assets.Pump();
            if (Plugin.PlaceTripodAt > 0 && Time.unscaledTime >= Plugin.PlaceTripodAt && Plugin.Session == null)
            {
                Plugin.PlaceTripodAt = 0;
                TripodLink.StartPlacing();
            }
            var s = Plugin.Session;
            if (s == null) return;
            if (!Plugin.Enabled.Value || !s.Alive) Plugin.Release();
            else s.Guard();
        }
        catch (Exception e) { Plugin.Fail(e); }
    }

    void OnDestroy() => Plugin.Release();
}
