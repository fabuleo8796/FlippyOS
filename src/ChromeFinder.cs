using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace FlippyOS;

/// Finds a Chromium browser (Chrome, Edge, Brave, Chromium, Vivaldi) for the web apps, wherever it is:
///   1. the path in the config ([Browser] Path), if the player set one;
///   2. when the game runs through Wine (a Mac or Linux), that computer's own browser: it runs as a normal Mac/Linux
///      app, which works far better than a Windows Chrome inside Wine;
///   3. on Windows: the registry's App Paths, then the usual install folders on every drive.
static class ChromeFinder
{
    public sealed class Found
    {
        public string Exe;   // what Process.Start gets (under Wine: the Windows-style path of the Mac/Linux program)
        public bool Unix;    // a Mac/Linux program: give it Mac/Linux paths
        public string Name;  // for the log and Settings > About
    }

    static Found found;
    static bool searched;
    static readonly object gate = new();

    public static Found Find()
    {
        lock (gate)
        {
            if (!searched) { searched = true; found = Search(); }
            return found;
        }
    }

    static void Log(string m) => Plugin.Instance?.Log.LogInfo("Browser: " + m);

    static Found Search()
    {
        try
        {
            var custom = Plugin.ChromePath?.Value?.Trim().Trim('"');
            if (!string.IsNullOrEmpty(custom))
            {
                var f = Check(custom, "the browser from the config");
                if (f != null) { Log($"using {f.Name}: {custom}"); return f; }
                Log($"the config's [Browser] Path doesn't exist: {custom}; searching instead");
            }
            if (Wine.Active)
            {
                Log($"the game runs through Wine on {Wine.HostOs}: looking for that computer's own browser");
                foreach (var (name, unix) in UnixCandidates())
                {
                    var dos = Wine.DosPath(unix);
                    if (dos != null && File.Exists(dos)) { Log($"found {name} at {unix}"); return new Found { Exe = dos, Unix = true, Name = name }; }
                }
                Log("no Mac/Linux browser found; trying Windows browsers inside Wine");
            }
            foreach (var (name, path) in WindowsCandidates())
                if (File.Exists(path)) { Log($"found {name} at {path}"); return new Found { Exe = path, Name = name }; }
            Log("no Chrome, Edge, Brave, Chromium or Vivaldi found. Set its full path in BepInEx/config/com.flippyos.fih.cfg, [Browser] Path");
        }
        catch (Exception e) { Log("search failed: " + e.Message); }
        return null;
    }

    /// A path the player typed: a Windows path, or (under Wine) a Mac/Linux one, or a Mac .app folder.
    static Found Check(string path, string name)
    {
        if (path.StartsWith("/") && Wine.Active)
        {
            if (path.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".app/", StringComparison.OrdinalIgnoreCase))
            {
                var app = path.TrimEnd('/');
                path = app + "/Contents/MacOS/" + Path.GetFileNameWithoutExtension(app);
            }
            var dos = Wine.DosPath(path);
            return dos != null && File.Exists(dos) ? new Found { Exe = dos, Unix = true, Name = name } : null;
        }
        return File.Exists(path) ? new Found { Exe = path, Name = name } : null;
    }

    static IEnumerable<(string, string)> UnixCandidates()
    {
        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home) || !home.StartsWith("/"))
        {
            var user = Environment.GetEnvironmentVariable("USER") ?? Environment.UserName;
            home = Wine.HostOs == "Darwin" ? "/Users/" + user : "/home/" + user;
        }
        var mac = new[] { "Google Chrome", "Google Chrome Beta", "Google Chrome Dev", "Google Chrome Canary", "Chromium", "Microsoft Edge", "Brave Browser", "Vivaldi" };
        foreach (var root in new[] { "/Applications", home + "/Applications" })
            foreach (var n in mac)
                yield return (n + " (Mac)", $"{root}/{n}.app/Contents/MacOS/{n}");
        foreach (var p in new[] { "/usr/bin/google-chrome-stable", "/usr/bin/google-chrome", "/opt/google/chrome/chrome", "/usr/bin/chromium",
                                  "/usr/bin/chromium-browser", "/snap/bin/chromium", "/usr/bin/microsoft-edge", "/usr/bin/brave-browser", "/usr/bin/vivaldi" })
            yield return (Path.GetFileName(p) + " (Linux)", p);
    }

    static IEnumerable<(string, string)> WindowsCandidates()
    {
        // the installers register these (per machine or per user)
        foreach (var exe in new[] { "chrome.exe", "msedge.exe", "brave.exe", "vivaldi.exe" })
            foreach (var hive in new[] { HKLM, HKCU })
                if (AppPath(hive, exe) is { } p) yield return (exe, p);

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var rel = new[]
        {
            ("Google Chrome", @"Google\Chrome\Application\chrome.exe"), ("Google Chrome Beta", @"Google\Chrome Beta\Application\chrome.exe"),
            ("Microsoft Edge", @"Microsoft\Edge\Application\msedge.exe"), ("Brave", @"BraveSoftware\Brave-Browser\Application\brave.exe"),
            ("Chromium", @"Chromium\Application\chrome.exe"), ("Vivaldi", @"Vivaldi\Application\vivaldi.exe"),
        };
        var roots = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), local,
        };
        // the same folders on every other drive (D:\Program Files\..., a second SSD)
        foreach (var d in DriveInfo.GetDrives())
        {
            bool ok;
            try { ok = d.DriveType == DriveType.Fixed && d.IsReady; } catch { ok = false; }
            if (!ok) continue;
            roots.Add(Path.Combine(d.RootDirectory.FullName, "Program Files"));
            roots.Add(Path.Combine(d.RootDirectory.FullName, "Program Files (x86)"));
        }
        foreach (var root in roots)
            if (!string.IsNullOrEmpty(root))
                foreach (var (name, r) in rel)
                    yield return (name, Path.Combine(root, r));
    }

    // ------------------------------------------------------------------ registry (no Microsoft.Win32.Registry needed)

    static readonly IntPtr HKLM = new(unchecked((int)0x80000002)), HKCU = new(unchecked((int)0x80000001));

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegGetValueW(IntPtr hkey, string subKey, string value, uint flags, out uint type, StringBuilder data, ref uint size);

    static string AppPath(IntPtr hive, string exe)
    {
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity * 2;
            const uint RRF_RT_REG_SZ = 0x2;
            int r = RegGetValueW(hive, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe, null, RRF_RT_REG_SZ, out _, sb, ref size);
            return r == 0 && sb.Length > 0 ? sb.ToString().Trim('"') : null;
        }
        catch { return null; }
    }
}

/// Wine (how the game runs on a Mac or Linux): detecting it, and turning paths between Windows and Mac/Linux.
static class Wine
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll")] static extern IntPtr GetProcessHeap();
    [DllImport("kernel32.dll")] static extern bool HeapFree(IntPtr heap, uint flags, IntPtr mem);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "wine_get_unix_file_name")] static extern IntPtr GetUnix(string dos);
    [DllImport("kernel32.dll", EntryPoint = "wine_get_dos_file_name")] static extern IntPtr GetDos(byte[] unixUtf8);
    [DllImport("ntdll.dll", EntryPoint = "wine_get_host_version")] static extern void HostVersion(out IntPtr sysname, out IntPtr release);

    public static readonly bool Active = Detect();

    static bool Detect()
    {
        try { return GetProcAddress(GetModuleHandleW("ntdll.dll"), "wine_get_version") != IntPtr.Zero; }
        catch { return false; }
    }

    /// "Darwin" (a Mac), "Linux", or "" when not under Wine.
    public static string HostOs
    {
        get
        {
            if (!Active) return "";
            try { HostVersion(out var s, out _); return Marshal.PtrToStringAnsi(s) ?? ""; } catch { return ""; }
        }
    }

    /// C:\users\x\file -> /Users/x/.wine/drive_c/users/x/file (null when not under Wine).
    public static string UnixPath(string dos)
    {
        if (!Active || string.IsNullOrEmpty(dos)) return null;
        try
        {
            var p = GetUnix(dos);
            if (p == IntPtr.Zero) return null;
            var s = Marshal.PtrToStringUTF8(p);
            HeapFree(GetProcessHeap(), 0, p);
            return s;
        }
        catch { return null; }
    }

    /// /Applications/x -> Z:\Applications\x (or \\?\unix\... when no drive letter covers it).
    public static string DosPath(string unix)
    {
        if (!Active || string.IsNullOrEmpty(unix)) return null;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(unix + "\0");
            var p = GetDos(bytes);
            if (p == IntPtr.Zero) return null;
            var s = Marshal.PtrToStringUni(p);
            HeapFree(GetProcessHeap(), 0, p);
            return s;
        }
        catch { return null; }
    }
}
