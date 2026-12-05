using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FlippyOS;

/// FlippyOS's public API for other mods: put your mod's own app on Flippy's Home Screen.
///
/// Your app is an HTML page in your plugin folder. FlippyOS opens it full-screen on the phone (in its own Chrome tab,
/// with the pointer and keyboard), and the page talks to your C# code:
///   page -> mod:  window.flippyos(JSON.stringify({...}))   arrives in onMessage(json); a non-empty reply (JSON)
///                 is sent back to the page as window.update(reply)
///   mod -> page:  Api.Push(id, json)                       calls window.update(json) in the page
/// onMessage runs on the game's main thread, so it may use the game freely. Keep it quick.
///
/// Don't reference FlippyOS.dll: copy FlippyOSLink.cs (from the developer portal) into your mod; it finds this class
/// by name, so your mod still works without FlippyOS. Add
/// [BepInDependency("com.flippyos.fih", BepInDependency.DependencyFlags.SoftDependency)] so FlippyOS loads first.
public static class Api
{
    /// Goes up when the API gains something; FlippyOSLink checks it.
    public const int Version = 1;

    /// Adds (or updates) your app on the Home Screen. id: the same id as your app in the App Store (2-40 lowercase
    /// letters, numbers and dashes). name: up to 24 letters. iconPng: a square PNG or JPG (null = a plain tile).
    /// htmlFile: the full path of your app's page. onMessage: the page's messages (may be null).
    /// Returns false (and logs why) when something is wrong.
    public static bool RegisterApp(string id, string name, byte[] iconPng, string htmlFile, Func<string, string> onMessage) =>
        ModApps.Register(id, name, iconPng, htmlFile, onMessage);

    /// The same, with the page itself instead of a file: handy because the App Store installs a mod as one .dll, so
    /// keep app.html (with its CSS, JS and pictures inline) as an embedded resource. FlippyOS saves it to
    /// BepInEx/config/FlippyOS/modapps/<id>/index.html and opens it from there.
    public static bool RegisterAppHtml(string id, string name, byte[] iconPng, string html, Func<string, string> onMessage)
    {
        if (id == null || !Store.SafeId.IsMatch(id) || string.IsNullOrEmpty(html)) return ModApps.Register(id, name, iconPng, null, onMessage);
        try
        {
            var path = Path.Combine(BepInEx.Paths.ConfigPath, "FlippyOS", "modapps", id, "index.html");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, html);
            return ModApps.Register(id, name, iconPng, path, onMessage);
        }
        catch (Exception e) { Plugin.Instance?.Log.LogWarning("Api.RegisterAppHtml: " + e.Message); return false; }
    }

    /// Sends JSON to your app's page (window.update(json)) if it's open; otherwise nothing happens. Any thread.
    public static void Push(string id, string json) => ModApps.Push(id, json);

    /// True while the player has your app open on the phone.
    public static bool IsOpen(string id) => id != null && ModApps.OpenId == id;
}

/// The apps other mods registered through Api, shown on the Home Screen next to the store's web apps.
static class ModApps
{
    internal sealed class Entry
    {
        public Apps.App App;
        public string FileUrl;
        public Func<string, string> OnMessage;
        public readonly ConcurrentQueue<string> Pushes = new();
    }

    static readonly object gate = new();
    static readonly Dictionary<string, Entry> byId = new();
    static List<Apps.App> list = new();
    public static volatile string OpenId;

    /// The registered apps, in the order they were added.
    public static List<Apps.App> List => list;

    public static Entry Find(string id) { lock (gate) return id != null && byId.TryGetValue(id, out var e) ? e : null; }

    static void Warn(string m) => Plugin.Instance?.Log.LogWarning("Api.RegisterApp: " + m);

    public static bool Register(string id, string name, byte[] icon, string htmlFile, Func<string, string> onMessage)
    {
        try
        {
            if (id == null || !Store.SafeId.IsMatch(id)) { Warn($"bad id '{id}' (2-40 lowercase letters, numbers, dashes)"); return false; }
            if (Apps.All.Any(a => a.Id == id)) { Warn($"'{id}' is one of FlippyOS's own apps"); return false; }
            if (string.IsNullOrWhiteSpace(htmlFile)) { Warn("no htmlFile"); return false; }
            var path = Path.GetFullPath(htmlFile);
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".html" && ext != ".htm") { Warn($"htmlFile must be an .html file: {path}"); return false; }
            if (!File.Exists(path)) { Warn($"htmlFile not found: {path}"); return false; }
            name = (name ?? "").Trim();
            if (name.Length == 0) name = id;
            if (name.Length > 24) name = name.Substring(0, 24);

            if (icon != null && icon.Length > 0 && icon.Length <= 2 * 1024 * 1024)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Apps.IconPath(id)));
                File.WriteAllBytes(Apps.IconPath(id), icon);
            }
            else if (icon == null) { try { File.Delete(Apps.IconPath(id)); } catch { } }

            var url = Browser.FileUrl(path);
            lock (gate)
            {
                byId[id] = new Entry
                {
                    App = new Apps.App { Id = id, Page = "AuthorApp", Name = name, Url = url, Authored = true, Mod = true },
                    FileUrl = url,
                    OnMessage = onMessage,
                };
                list = byId.Values.Select(e => e.App).ToList();
            }
            AuthorIcons.Forget(id);
            Apps.AuthoredVersion++;
            Plugin.Instance?.Log.LogInfo($"Mod app '{id}' ({name}) is on the Home Screen: {path}");
            return true;
        }
        catch (Exception e) { Warn(e.Message); return false; }
    }

    public static void Push(string id, string json)
    {
        if (string.IsNullOrEmpty(json)) return;
        var e = Find(id);
        if (e == null || OpenId != id) return;
        while (e.Pushes.Count > 50 && e.Pushes.TryDequeue(out _)) { } // nobody reading: don't pile up
        e.Pushes.Enqueue(json);
    }
}
