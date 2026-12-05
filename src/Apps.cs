using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BepInEx;
using UnityEngine;

namespace FlippyOS;

/// Every app FlippyOS knows: what opens it, its Home icon, and whether it's installed. Built-in apps are always
/// there; Camera and FIH Soccer come with their mods (Tripod Cam, FIH Soccer); Gemini is added from the
/// App Store; other authors' web apps come from the App Store's catalog (saved in config\FlippyOS\apps.json).
static class Apps
{
    public sealed class App { public string Id, Page, Name, Url, Version, Act; public bool Dock, Store, Web, Authored, Mod; } // Mod: registered by another mod (Api)

    public static readonly App[] All =
    {
        // the game's own phone, always there: Skins opens its customization screen, Game its whole original menu
        new() { Id = "skins", Page = "", Act = "native-skins" },
        new() { Id = "game", Page = "", Act = "native-game" },
        new() { Id = "chatgpt", Page = "ChatGPT" },
        new() { Id = "photos", Page = "Photos" },
        new() { Id = "settings", Page = "Settings" },
        new() { Id = "camera", Page = "Camera", Store = true },
        new() { Id = "fihsoccer", Page = "FIHSoccer" },
        new() { Id = "gemini", Page = "Gemini", Store = true, Web = true },
        new() { Id = "chrome", Page = "Chrome", Dock = true },
        new() { Id = "youtube", Page = "YouTube", Dock = true },
        new() { Id = "tiktok", Page = "TikTok", Dock = true },
        new() { Id = "appstore", Page = "AppStore", Dock = true },
    };

    public static App Get(string id) => All.FirstOrDefault(a => a.Id == id) ?? Authored().FirstOrDefault(a => a.Id == id) ?? ModApps.Find(id)?.App;

    static HashSet<string> WebInstalled => new(Plugin.WebApps.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    public static bool Installed(string id) => id switch
    {
        _ when Store.UninstallPending(id) => false, // uninstalled: gone from the Home Screen now, from disk when the game closes
        "camera" => TripodLink.Installed,
        "fihsoccer" => SoccerLink.Installed,
        "gemini" => WebInstalled.Contains(id),
        _ => All.Any(a => a.Id == id) || Authored().Any(a => a.Id == id) || ModApps.Find(id) != null,
    };

    /// Takes a built-in web app (Gemini) off the Home Screen.
    public static void RemoveWeb(string id)
    {
        var set = WebInstalled;
        if (set.Remove(id)) Plugin.WebApps.Value = string.Join(",", set);
    }

    /// Adds a built-in web app to the Home Screen (App Store GET).
    public static void AddWeb(string id)
    {
        var set = WebInstalled;
        if (set.Add(id)) Plugin.WebApps.Value = string.Join(",", set);
    }

    /// The Home Screen's grid, in order (the dock is separate).
    public static List<App> Grid
    {
        get
        {
            var web = Authored();
            return All.Where(a => !a.Dock && (Installed(a.Id) || a.Id == "fihsoccer")).Concat(web)
                      .Concat(ModApps.List.Where(m => !web.Any(w => w.Id == m.Id) && !Store.UninstallPending(m.Id))).ToList();
        }
    }
    public static List<App> DockApps => All.Where(a => a.Dock).ToList();

    // ------------------------------------------------------------------ apps from other authors (App Store web apps)

    sealed class Saved { public string id { get; set; } public string name { get; set; } public string url { get; set; } public string version { get; set; } }

    static readonly object gate = new();
    static string Dir => Path.Combine(Paths.ConfigPath, "FlippyOS");
    static string SavedPath => Path.Combine(Dir, "apps.json");
    public static string IconPath(string id) => Path.Combine(Dir, "icons", id + ".png");
    static List<App> authored;
    public static volatile int AuthoredVersion;

    static App Make(string id, string name, string url, string version) =>
        new() { Id = id, Page = "AuthorApp", Name = name ?? id, Url = url, Version = version, Web = true, Authored = true };

    static bool Https(string url) => url != null && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// The authors' web apps on the Home Screen, in the order they were added.
    public static List<App> Authored()
    {
        var list = authored;
        if (list != null) return list;
        list = new List<App>();
        try
        {
            if (File.Exists(SavedPath))
                foreach (var a in JsonSerializer.Deserialize<List<Saved>>(File.ReadAllText(SavedPath)) ?? new())
                    if (a.id != null && Store.SafeId.IsMatch(a.id) && Https(a.url) && !All.Any(b => b.Id == a.id))
                        list.Add(Make(a.id, a.name, a.url, a.version));
        }
        catch (Exception e) { Plugin.Instance.Log.LogWarning("apps.json: " + e.Message); }
        return authored = list;
    }

    static void Save(List<App> list)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(SavedPath, JsonSerializer.Serialize(list.Select(a => new Saved { id = a.Id, name = a.Name, url = a.Url, version = a.Version }).ToList()));
        authored = list;
        AuthoredVersion++;
    }

    /// App Store GET of an author's web app (runs off the main thread).
    public static void AddAuthored(Store.App a, byte[] icon)
    {
        if (!Https(a.WebUrl) || All.Any(b => b.Id == a.Id)) throw new InvalidOperationException("not a web app");
        lock (gate)
        {
            if (icon != null) { Directory.CreateDirectory(Path.Combine(Dir, "icons")); File.WriteAllBytes(IconPath(a.Id), icon); }
            var list = Authored().Where(x => x.Id != a.Id).ToList();
            list.Add(Make(a.Id, a.Name, a.WebUrl, a.Version));
            Save(list);
        }
        AuthorIcons.Forget(a.Id);
    }

    /// Takes an author's web app off the Home Screen.
    public static void RemoveAuthored(string id)
    {
        lock (gate)
        {
            Save(Authored().Where(x => x.Id != id).ToList());
            try { File.Delete(IconPath(id)); } catch { }
        }
        AuthorIcons.Forget(id);
    }

    /// After a catalog read: installed web apps follow their newest approved version (address and name). Apps taken
    /// out of the store stay until the player removes them.
    public static void RefreshAuthored()
    {
        lock (gate)
        {
            bool changed = false;
            var list = Authored().Select(x =>
            {
                var c = Store.Find(x.Id);
                if (c == null || !c.IsWeb || !Https(c.WebUrl) || (c.WebUrl == x.Url && c.Name == x.Name)) return x;
                changed = true;
                return Make(x.Id, c.Name, c.WebUrl, c.Version);
            }).ToList();
            if (changed) Save(list);
        }
    }
}

/// Home Screen icons for the authors' apps: their PNG/JPG, decoded in the background, scaled to 112 px with the
/// rounded app shape.
static class AuthorIcons
{
    const int S = 112;
    static readonly Dictionary<string, Texture2D> done = new();
    static readonly Dictionary<string, byte[]> ready = new();
    static readonly HashSet<string> working = new(), forgotten = new();
    public static volatile int Version;

    /// Drops the cached icon (a new one was downloaded); safe from any thread.
    public static void Forget(string id) { lock (ready) { working.Remove(id); ready.Remove(id); forgotten.Add(id); } Version++; }

    /// The icon, or null while it's still being made (Version changes when it's there). Main thread only.
    public static Texture2D Get(string id)
    {
        lock (ready)
        {
            if (forgotten.Remove(id)) done.Remove(id);
            if (done.TryGetValue(id, out var t) && t != null) return t;
            if (ready.Remove(id, out var px)) { working.Remove(id); return done[id] = Assets.Upload(S, S, px); }
            if (working.Contains(id)) return null;
            working.Add(id);
        }
        System.Threading.Tasks.Task.Run(() =>
        {
            byte[] px;
            try { px = Make(File.ReadAllBytes(Apps.IconPath(id))); }
            catch { px = Blank(); }
            lock (ready) if (working.Contains(id)) ready[id] = px;
            Version++;
        });
        return null;
    }

    static byte[] Blank()
    {
        var px = new byte[S * S * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 120; px[i + 1] = 124; px[i + 2] = 140; px[i + 3] = 255; }
        return Mask(px);
    }

    static byte[] Make(byte[] file)
    {
        var src = Picture.DecodeMemory(file, out int w, out int h); // RGBA, bottom row first (so is the result)
        var px = new byte[S * S * 4];
        // cover: the shorter side fills the tile
        float scale = Math.Min(w, h) / (float)S, ox = (w - S * scale) / 2, oy = (h - S * scale) / 2;
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float sx = ox + (x + 0.5f) * scale - 0.5f, sy = oy + (y + 0.5f) * scale - 0.5f;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, w - 1), y0 = Math.Clamp((int)Math.Floor(sy), 0, h - 1);
                int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
                float fx = Math.Clamp(sx - x0, 0, 1), fy = Math.Clamp(sy - y0, 0, 1);
                for (int c = 0; c < 4; c++)
                {
                    float a = src[(y0 * w + x0) * 4 + c] * (1 - fx) + src[(y0 * w + x1) * 4 + c] * fx;
                    float b = src[(y1 * w + x0) * 4 + c] * (1 - fx) + src[(y1 * w + x1) * 4 + c] * fx;
                    px[(y * S + x) * 4 + c] = (byte)(a * (1 - fy) + b * fy);
                }
            }
        return Mask(px);
    }

    /// The rounded-square app shape (radius 26), anti-aliased; see-through icons get a white tile behind them.
    static byte[] Mask(byte[] px)
    {
        const float r = 26;
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float cx = Math.Clamp(x + 0.5f, r, S - r), cy = Math.Clamp(y + 0.5f, r, S - r);
                float d = MathF.Sqrt((x + 0.5f - cx) * (x + 0.5f - cx) + (y + 0.5f - cy) * (y + 0.5f - cy));
                float cover = Math.Clamp(r - d + 0.5f, 0, 1);
                int i = (y * S + x) * 4;
                float a = px[i + 3] / 255f;
                for (int c = 0; c < 3; c++) px[i + c] = (byte)(px[i + c] * a + 255 * (1 - a));
                px[i + 3] = (byte)(255 * cover);
            }
        return px;
    }
}

/// The link to FIH Soccer (its public FIHSoccer.Api), found by name while the game runs.
static class SoccerLink
{
    static Type api;
    static float lookedAt = -100;
    static bool broken;
    static readonly Dictionary<string, MemberInfo> members = new();

    public static bool Installed
    {
        get
        {
            if (broken) return false;
            if (api == null && Time.unscaledTime - lookedAt > 5f)
            {
                lookedAt = Time.unscaledTime;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type t = null;
                    try { t = asm.GetType("FIHSoccer.Api", false); } catch { }
                    if (t == null) continue;
                    if (t.GetField("Version")?.GetValue(null) is int v && v >= 1) { api = t; Plugin.Instance.Log.LogInfo($"FIH Soccer found (API {v})"); }
                    break;
                }
            }
            return api != null;
        }
    }

    static object Call(string name, params object[] args)
    {
        if (!Installed) return null;
        try
        {
            if (!members.TryGetValue(name, out var m)) members[name] = m = (MemberInfo)api.GetProperty(name) ?? api.GetMethod(name);
            return m switch { PropertyInfo p => p.GetValue(null), MethodInfo mi => mi.Invoke(null, args), _ => null };
        }
        catch (Exception e)
        {
            broken = true;
            Plugin.Instance.Log.LogWarning($"FIH Soccer link stopped ({name}): {e.GetBaseException().Message}");
            return null;
        }
    }

    public static int Revision => Call("Revision") is int n ? n : 0;
    public static string StateJson() => Call("StateJson") as string;
    public static void Host() => Call("Host");
    public static void Leave() => Call("Leave");
    public static void Invite(string id) => Call("Invite", id);
    public static void Join(string host) => Call("Join", host);
    public static void Start() => Call("Start");
    public static void SetTeam(int team) => Call("SetTeam", team);
    public static void ToggleReady() => Call("ToggleReady");
}
