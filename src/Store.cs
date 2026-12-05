using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BepInEx;

namespace FlippyOS;

/// The App Store's back end. The catalog is the Supabase view `catalog` (each app's newest APPROVED version, published
/// by its author from the developer portal, store/portal). Mod files live in the public storage bucket `apps`, icons
/// in `icons`. Installing a mod downloads it, checks its SHA-256 against the catalog (a broken or altered download is
/// never installed) and puts it in BepInEx\plugins\<folder>. A web app just goes on the Home Screen.
static class Store
{
    public enum State { Get, Loading, Restart, Open, Error, Installed } // Installed: a mod without a phone app, loaded

    public sealed class App
    {
        public string Id, Name, Author, Tagline, Description, Guide, Kind, Version, WebUrl, Folder, File, Path, Sha256, IconPath, Updated;
        public long Size;
        public bool Featured;
        public bool IsWeb => Kind == "web";
    }

    const long MaxDownload = 64L << 20, MaxIcon = 2L << 20;
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(5) };
    static readonly Dictionary<string, App> catalog = new();
    static Task fetching;
    static float fetchedAt = -1000;
    static readonly HashSet<string> downloading = new(), failed = new(), installedNow = new();
    static readonly Dictionary<string, float> progress = new();
    static readonly Dictionary<string, string> errors = new();
    public static volatile string Problem;
    public static volatile int Revision; // bumps whenever the catalog or an install changes (the store page refreshes)

    // an empty value in an old config means "not set": use the built-in store (older FlippyOS saved empty ones)
    static string Url => (string.IsNullOrWhiteSpace(Plugin.StoreUrl.Value) ? Plugin.DefaultStoreUrl : Plugin.StoreUrl.Value.Trim()).TrimEnd('/');
    static string Key => string.IsNullOrWhiteSpace(Plugin.StoreKey.Value) ? Plugin.DefaultStoreKey : Plugin.StoreKey.Value.Trim();
    public static bool Configured => !string.IsNullOrEmpty(Url) && !string.IsNullOrEmpty(Key);
    public static string IconUrl(App a) => string.IsNullOrEmpty(a?.IconPath) ? null : $"{Url}/storage/v1/object/public/icons/{a.IconPath}";

    /// Loaded in the game right now (built-in apps: their mod answered; authors' web apps: on the Home Screen).
    public static bool Loaded(string id) => Apps.Get(id) is { } a && (a.Authored || Apps.Installed(id));

    public static State StateOf(string id)
    {
        if (Loaded(id)) return State.Open;
        lock (downloading)
        {
            if (downloading.Contains(id)) return State.Loading;
            if (installedNow.Contains(id)) return State.Restart;
        }
        if (InstalledOnDisk(id)) return State.Installed; // there since the game started: it is running
        lock (downloading) if (failed.Contains(id)) return State.Error;
        return State.Get;
    }

    /// The mod was started without a restart (HotLoad): it's running now.
    public static void StartedNow(string id)
    {
        lock (downloading) installedNow.Remove(id); // now it counts as installed (hash on disk) or Open (its app registered)
        Revision++;
    }

    // ------------------------------------------------------------------ uninstall (Settings > Apps)

    static string PendingPath => System.IO.Path.Combine(Paths.ConfigPath, "FlippyOS", "uninstall.json");
    static Dictionary<string, string> pendingUninstall; // plugin folder -> app id, deleted once the game has closed

    static Dictionary<string, string> Pending()
    {
        if (pendingUninstall != null) return pendingUninstall;
        try { pendingUninstall = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(PendingPath)) ?? new(); }
        catch { pendingUninstall = new(); }
        return pendingUninstall;
    }

    static void SavePending()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PendingPath)!);
            File.WriteAllText(PendingPath, JsonSerializer.Serialize(Pending()));
        }
        catch (Exception e) { Plugin.Instance.Log.LogWarning("uninstall list: " + e.Message); }
    }

    public static bool UninstallPending(string id) { lock (downloading) return Pending().ContainsValue(id); }

    /// What Settings > Apps lists: Gemini, authors' web apps, and mods the App Store installed (never the player's own mods).
    public static List<(string Id, string Name, string Kind, string Icon, bool Pending)> InstalledList()
    {
        var list = new List<(string, string, string, string, bool)>();
        if (Apps.Installed("gemini")) list.Add(("gemini", "Gemini", "web", "builtin:gemini", false));
        foreach (var a in Apps.Authored()) list.Add((a.Id, a.Name, "web", IconUrl(Find(a.Id)) ?? "", false));
        Dictionary<string, string> pend;
        lock (downloading) pend = new(Pending());
        foreach (var (folder, id) in Manifest())
        {
            var dir = System.IO.Path.Combine(Paths.PluginPath, folder);
            if (!Directory.Exists(dir) || !Directory.EnumerateFiles(dir, "*.dll").Any()) continue;
            list.Add((id, Find(id)?.Name ?? id, "mod", id == "camera" ? "builtin:camera" : IconUrl(Find(id)) ?? "", pend.ContainsKey(folder)));
        }
        return list;
    }

    /// Removes an app. Web apps go at once. A mod's .dll is locked while the game runs, so its app leaves the Home
    /// Screen now and a hidden helper deletes the file as soon as the game has closed (and FlippyOS tries again at the
    /// next start if that didn't happen). Only folders the App Store installed itself can ever be touched.
    public static void Uninstall(string id)
    {
        try
        {
            if (id == "gemini") { Apps.RemoveWeb(id); Plugin.Instance.Log.LogInfo("Uninstalled Gemini"); return; }
            if (Apps.Get(id) is { Authored: true, Mod: false }) { Apps.RemoveAuthored(id); Plugin.Instance.Log.LogInfo($"Uninstalled {id}"); return; }
            var folder = Manifest().FirstOrDefault(kv => kv.Value == id).Key;
            if (folder == null || !SafeName.IsMatch(folder)) { Plugin.Instance.Log.LogWarning($"Uninstall: {id} wasn't installed by the App Store"); return; }
            lock (downloading) { Pending()[folder] = id; SavePending(); }
            Apps.AuthoredVersion++;
            Plugin.Instance.Log.LogInfo($"Uninstall: {id} leaves the Home Screen now; plugins\\{folder} is deleted when the game closes");
            DeleteAfterExit(folder);
        }
        catch (Exception e) { Plugin.Instance.Log.LogWarning($"Uninstall {id}: {e.Message}"); }
        finally { Revision++; }
    }

    /// Next start: whatever the helper couldn't delete gets another try (it works when FlippyOS loads before that mod).
    public static void FinishUninstalls()
    {
        var pend = Pending();
        if (pend.Count == 0) return;
        foreach (var folder in pend.Keys.ToList())
        {
            if (TryDelete(folder))
            {
                pend.Remove(folder);
                var m = Manifest();
                if (m.Remove(folder.ToLowerInvariant()) | m.Remove(folder)) SaveManifest(m);
                Plugin.Instance.Log.LogInfo($"Uninstall finished: plugins\\{folder} removed");
            }
            else DeleteAfterExit(folder); // still loaded this time: the helper deletes it when the game closes
        }
        SavePending();
    }

    static bool TryDelete(string folder)
    {
        var dir = System.IO.Path.Combine(Paths.PluginPath, folder);
        if (!Directory.Exists(dir)) return true;
        try
        {
            foreach (var f in Directory.GetFiles(dir, "*.dll")) File.Delete(f);
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            return true;
        }
        catch { return false; }
    }

    // a hidden PowerShell that waits for the game to close, then deletes the store-installed .dll files of that folder
    static void DeleteAfterExit(string folder)
    {
        try
        {
            var dir = System.IO.Path.Combine(Paths.PluginPath, folder);
            string q(string s) => "'" + s.Replace("'", "''") + "'";
            var script = $"Wait-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; Start-Sleep -Seconds 1; " +
                         $"Get-ChildItem -LiteralPath {q(dir)} -Filter *.dll -File -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue; " +
                         $"if (-not (Get-ChildItem -LiteralPath {q(dir)} -Force -ErrorAction SilentlyContinue)) {{ Remove-Item -LiteralPath {q(dir)} -Force -ErrorAction SilentlyContinue }}";
            var enc = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + enc)
            { UseShellExecute = false, CreateNoWindow = true };
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception e) { Plugin.Instance.Log.LogInfo($"Uninstall helper didn't start ({e.Message}); FlippyOS finishes it at the next start"); }
    }

    /// Apps being downloaded right now, for the Home Screen's loading tiles.
    public static List<(string Id, string Name, float Progress)> Downloads()
    {
        var list = new List<(string, string, float)>();
        lock (downloading)
            foreach (var id in downloading)
                list.Add((id, Find(id)?.Name ?? id, progress.TryGetValue(id, out var p) ? p : 0));
        return list;
    }

    /// Changes whenever a download starts, moves on (in 5% steps) or ends.
    public static string DownloadSig()
    {
        lock (downloading)
        {
            if (downloading.Count == 0) return "";
            var sb = new System.Text.StringBuilder();
            foreach (var id in downloading) sb.Append(id).Append(':').Append((int)((progress.TryGetValue(id, out var p) ? p : 0) * 20)).Append(';');
            return sb.ToString();
        }
    }

    public static float ProgressOf(string id) { lock (downloading) return progress.TryGetValue(id, out var p) ? p : 0; }
    public static string ErrorOf(string id) { lock (downloading) return errors.TryGetValue(id, out var e) ? e : null; }

    public static App Find(string id) { lock (catalog) return catalog.TryGetValue(id, out var a) ? a : null; }
    public static List<App> All() { lock (catalog) return catalog.Values.OrderByDescending(a => a.Featured).ThenBy(a => a.Name).ToList(); }

    public static string VersionText(string id) => Find(id)?.Version ?? "";
    public static string SizeText(string id) => SizeText(Find(id)?.Size ?? 0);
    public static string SizeText(long size) => size <= 0 ? "" : size >= 1 << 20 ? $"{size / 1048576.0:0.0} MB" : $"{Math.Max(1, size / 1024)} KB";

    /// Reads the catalog (at most every 20 s; force from the store page's refresh).
    public static void Refresh(bool force = false)
    {
        if (fetching != null && !fetching.IsCompleted) return;
        float now = UnityEngine.Time.unscaledTime;
        if (!force && now - fetchedAt < 20f && catalog.Count > 0) return;
        fetchedAt = now;
        fetching = FetchCatalog();
    }

    static async Task FetchCatalog()
    {
        if (!Configured) { Problem = "The App Store isn't connected yet ([Store] in the FlippyOS config)."; Revision++; return; }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{Url}/rest/v1/catalog?select=*");
            req.Headers.Add("apikey", Key);
            using var res = await http.SendAsync(req);
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsByteArrayAsync());
            int count;
            lock (catalog)
            {
                catalog.Clear();
                foreach (var e in doc.RootElement.EnumerateArray())
                {
                    var a = new App
                    {
                        Id = Str(e, "id"), Name = Str(e, "name"), Author = Str(e, "author"), Tagline = Str(e, "tagline"),
                        Description = Str(e, "description"), Guide = Str(e, "guide"), Kind = Str(e, "kind"), Version = Str(e, "version"),
                        WebUrl = Str(e, "web_url"), Folder = Str(e, "folder"), File = Str(e, "file_name"), Path = Str(e, "storage_path"),
                        Sha256 = Str(e, "sha256")?.ToLowerInvariant(), IconPath = Str(e, "icon_path"), Updated = Str(e, "updated_at"),
                        Size = e.TryGetProperty("size_bytes", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0,
                        Featured = e.TryGetProperty("featured", out var f) && f.ValueKind == JsonValueKind.True,
                    };
                    if (a.Id != null && SafeId.IsMatch(a.Id) && a.Name != null) catalog[a.Id] = a;
                }
                count = catalog.Count;
            }
            Problem = null;
            Plugin.Instance.Log.LogInfo($"App Store: {count} app(s) in the catalog");
            Apps.RefreshAuthored(); // an approved update of an installed web app
        }
        catch (Exception e)
        {
            Problem = "Couldn't reach the App Store.";
            Plugin.Instance.Log.LogWarning("App Store catalog: " + e.Message);
        }
        Revision++;
    }

    static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ------------------------------------------------------------------ where a mod may go

    public static readonly Regex SafeId = new("^[a-z0-9][a-z0-9-]{1,39}$");
    static readonly Regex SafeName = new(@"^[A-Za-z0-9][A-Za-z0-9._ -]{0,63}$");
    // folders a store app may never write into (FlippyOS itself and the game's loader)
    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "FlippyOS", "BepInEx", "core", "interop", "patchers", "config", "unity-libs" };

    static string Target(App a) => System.IO.Path.Combine(Paths.PluginPath, a.Folder, a.File);

    /// Which app put which folder in plugins: an app may only ever (re)write its own folder, never another mod's.
    static string ManifestPath => System.IO.Path.Combine(Paths.ConfigPath, "FlippyOS", "store-installed.json");
    static Dictionary<string, string> Manifest()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(ManifestPath)) ?? new(); }
        catch { return new(); }
    }
    static void SaveManifest(Dictionary<string, string> m)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ManifestPath)!);
        File.WriteAllText(ManifestPath, JsonSerializer.Serialize(m));
    }

    static void CheckTarget(App a)
    {
        if (string.IsNullOrEmpty(a.Sha256) || string.IsNullOrEmpty(a.Path) || string.IsNullOrEmpty(a.Folder) || string.IsNullOrEmpty(a.File))
            throw new InvalidOperationException("the catalog entry is incomplete");
        if (!SafeName.IsMatch(a.Folder) || !SafeName.IsMatch(a.File) || a.Folder.Contains("..") || a.File.Contains("..") || a.Folder.EndsWith(".") || Reserved.Contains(a.Folder))
            throw new InvalidOperationException("bad folder or file name in the catalog");
        if (!a.File.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("only .dll plugins can be installed");
        var dir = System.IO.Path.GetFullPath(System.IO.Path.Combine(Paths.PluginPath, a.Folder));
        if (!dir.StartsWith(System.IO.Path.GetFullPath(Paths.PluginPath) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("bad folder in the catalog");
        if (Directory.Exists(dir) && (!Manifest().TryGetValue(a.Folder.ToLowerInvariant(), out var owner) || owner != a.Id))
            throw new InvalidOperationException($"plugins\\{a.Folder} already belongs to another mod");
    }

    /// True when this app's current file is already in plugins (it loads at the next start).
    static readonly Dictionary<string, (DateTime Time, bool Same)> checkedFiles = new();
    static bool InstalledOnDisk(string id)
    {
        var a = Find(id);
        if (a == null || a.IsWeb || string.IsNullOrEmpty(a.Sha256) || string.IsNullOrEmpty(a.Folder) || string.IsNullOrEmpty(a.File)) return false;
        if (!SafeName.IsMatch(a.Folder) || !SafeName.IsMatch(a.File)) return false;
        var target = Target(a);
        if (!File.Exists(target)) return false;
        var time = File.GetLastWriteTimeUtc(target);
        if (checkedFiles.TryGetValue(target, out var c) && c.Time == time) return c.Same;
        bool same;
        try { same = Hash(File.ReadAllBytes(target)) == a.Sha256; } catch { same = false; }
        checkedFiles[target] = (time, same);
        return same;
    }

    static string Hash(byte[] data)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(data)).ToLowerInvariant();
    }

    static void Fail(string id, string why)
    {
        lock (downloading) { failed.Add(id); errors[id] = why; }
        Plugin.Instance.Log.LogWarning($"App Store: installing '{id}' failed: {why}");
    }

    /// GET: installs an app (fire and forget; the screens follow StateOf / ProgressOf).
    public static void Install(string id)
    {
        if (Apps.Get(id) is { Web: true, Authored: false }) { Apps.AddWeb(id); Revision++; return; } // Gemini
        lock (downloading)
        {
            if (downloading.Contains(id)) return;
            downloading.Add(id);
            failed.Remove(id);
            errors.Remove(id);
            progress[id] = 0;
        }
        Revision++;
        _ = Task.Run(async () =>
        {
            try
            {
                if (Find(id) == null) await FetchCatalog();
                var a = Find(id) ?? throw new InvalidOperationException(Problem ?? "This app isn't out in the App Store yet (it has no approved version).");
                if (a.IsWeb)
                {
                    if (a.WebUrl == null || !a.WebUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("the app has no https address");
                    var icon = await Fetch(IconUrl(a), MaxIcon, null);
                    Apps.AddAuthored(a, icon);
                    Plugin.Instance.Log.LogInfo($"App Store: added {a.Name} {a.Version} by {a.Author} to the Home Screen");
                    return;
                }
                CheckTarget(a);
                var data = await Fetch($"{Url}/storage/v1/object/public/apps/{a.Path}", MaxDownload, id) ?? throw new InvalidOperationException("the download failed");
                var got = Hash(data);
                if (got != a.Sha256) throw new InvalidOperationException($"the download doesn't match the App Store's fingerprint ({got[..12]}…), not installed");

                var target = Target(a);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                var m = Manifest();
                m[a.Folder.ToLowerInvariant()] = a.Id;
                SaveManifest(m);
                var part = target + ".part";
                File.WriteAllBytes(part, data);
                File.Move(part, target, true);
                lock (downloading) { progress[id] = 1; installedNow.Add(id); }
                Plugin.Instance.Log.LogInfo($"App Store: installed {a.Name} {a.Version} to {target} ({data.Length / 1024} KB, SHA-256 checked).");
                HotLoad.Request(id, target); // starts it now; if it can't, it stays "restart to finish"
            }
            catch (Exception e) { Fail(id, e.Message); }
            finally { lock (downloading) downloading.Remove(id); Revision++; }
        });
    }

    /// Downloads up to `max` bytes (null when there's no url); reports progress for `id`.
    static async Task<byte[]> Fetch(string url, long max, string id)
    {
        if (url == null) return null;
        using var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        res.EnsureSuccessStatusCode();
        long total = res.Content.Headers.ContentLength ?? 0;
        if (total > max) throw new InvalidOperationException("the file is too big");
        using var src = await res.Content.ReadAsStreamAsync();
        using var mem = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = await src.ReadAsync(buf, 0, buf.Length)) > 0)
        {
            mem.Write(buf, 0, n);
            if (mem.Length > max) throw new InvalidOperationException("the file is too big");
            if (id != null && total > 0) lock (downloading) progress[id] = Math.Min(0.99f, mem.Length / (float)total);
        }
        return mem.ToArray();
    }

    // ------------------------------------------------------------------ the store page (web/store.html)

    static string Json(string s) => JsonSerializer.Serialize(s ?? "");

    /// Everything the store page shows: the built-in web apps plus every approved app in the catalog.
    public static string StateJson(bool manage = false)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("{\"ready\":true,\"mode\":").Append(manage ? "\"manage\"" : "\"store\"");
        if (manage)
        {
            sb.Append(",\"installed\":[");
            bool f1 = true;
            foreach (var (id, name, kind, icon, pending) in InstalledList())
            {
                if (!f1) sb.Append(',');
                f1 = false;
                sb.Append("{\"id\":").Append(Json(id)).Append(",\"name\":").Append(Json(name)).Append(",\"kind\":").Append(Json(kind))
                  .Append(",\"icon\":").Append(Json(icon)).Append(",\"pending\":").Append(pending ? "true" : "false").Append('}');
            }
            sb.Append(']');
        }
        sb.Append(",\"problem\":").Append(Json(Problem)).Append(",\"apps\":[");
        bool first = true;
        void Item(string id, string name, string author, string tagline, string desc, string guide, string kind, string version, long size, string icon, bool featured)
        {
            if (!first) sb.Append(',');
            first = false;
            var st = StateOf(id);
            sb.Append("{\"id\":").Append(Json(id)).Append(",\"name\":").Append(Json(name)).Append(",\"author\":").Append(Json(author))
              .Append(",\"tagline\":").Append(Json(tagline)).Append(",\"description\":").Append(Json(desc)).Append(",\"guide\":").Append(Json(guide))
              .Append(",\"kind\":").Append(Json(kind)).Append(",\"version\":").Append(Json(version)).Append(",\"size\":").Append(Json(SizeText(size)))
              .Append(",\"icon\":").Append(Json(icon)).Append(",\"featured\":").Append(featured ? "true" : "false")
              .Append(",\"state\":").Append(Json(st.ToString())).Append(",\"progress\":").Append((int)(ProgressOf(id) * 100))
              .Append(",\"error\":").Append(Json(ErrorOf(id))).Append(",\"removable\":").Append(Apps.Get(id) is { Authored: true, Mod: false } ? "true" : "false").Append('}');
        }
        Item("gemini", "Gemini", "Google", "Google's AI · log in with your Google account", "Gemini on your phone. Works without an account; sign in to keep your chats.", "", "web", "", 0, "builtin:gemini", true);
        foreach (var a in All())
        {
            if (a.Id is "claude" or "gemini") continue; // Claude was removed (its site blocks the phone's browser)
            Item(a.Id, a.Name, a.Author, a.Tagline, a.Description, a.Guide, a.Kind, a.Version, a.Size, a.Id == "camera" ? "builtin:camera" : IconUrl(a), a.Featured);
        }
        sb.Append("]}");
        return sb.ToString();
    }
}
