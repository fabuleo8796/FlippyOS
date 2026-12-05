using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using BepInEx.Unity.IL2CPP;

namespace FlippyOS;

/// Starts a mod the App Store just installed, right away, through BepInEx's own loader (the same one that loads
/// plugins at game start), so its phone app shows up without restarting the game.
static class HotLoad
{
    static readonly ConcurrentQueue<(string id, string dll)> queue = new();

    /// From the download thread: load it on the main thread (plugins touch Unity in Load).
    public static void Request(string id, string dll) => queue.Enqueue((id, dll));

    /// Called every frame by the Driver.
    public static void Pump()
    {
        while (queue.TryDequeue(out var job)) Load(job.id, job.dll);
    }

    static void Load(string id, string dll)
    {
        try
        {
            var full = Path.GetFullPath(dll);
            var chain = IL2CPPChainloader.Instance;
            // an update of a mod that is already running can't replace it in memory: that one needs a restart
            if (chain.Plugins.Values.Any(p => string.Equals(Path.GetFullPath(p.Location ?? ""), full, StringComparison.OrdinalIgnoreCase)))
            {
                Plugin.Instance.Log.LogInfo($"App Store: {Path.GetFileName(dll)} was already running; the update starts after a restart.");
                return;
            }
            var loaded = chain.LoadPlugins(Path.GetDirectoryName(full));
            if (loaded == null || loaded.Count == 0)
            {
                Plugin.Instance.Log.LogWarning($"App Store: BepInEx found no plugin to start in {Path.GetFileName(dll)}; it starts after a restart.");
                return;
            }
            Store.StartedNow(id);
            TripodLink.Rescan();     // Camera is the built-in app Tripod Cam powers
            Apps.AuthoredVersion++;  // the Home Screen redraws with the new app
            Plugin.Instance.Log.LogInfo($"App Store: started {string.Join(", ", loaded.Select(p => p.Metadata.Name))} without a restart.");
        }
        catch (Exception e) { Plugin.Instance.Log.LogWarning($"App Store: couldn't start {Path.GetFileName(dll)} now ({e.Message}); it starts after a restart."); }
    }
}
