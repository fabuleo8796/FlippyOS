using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FlippyOS;

/// The real web engine behind the Chrome, YouTube and TikTok apps: the PC's own Chrome (or Edge), as normal windows
/// parked off-screen (no taskbar button), with its own profile in %LOCALAPPDATA%\FlippyOS, driven over the DevTools
/// protocol. Each app has its own tab (Tab): its page streams as frames and takes clicks, scrolls and typing. The
/// Chrome app's browser UI (address bar, toolbar) is rendered from shell.html in one more hidden window.
/// No Unity types here, so it also runs in the stand-alone test (tools/BrowserTest).
public sealed class Browser : IDisposable
{
    public static Browser Instance;
    public static Action<string> Log = _ => { };

    // Chrome's page area on the 768x672 screen (design pixels); pages render at device scale 2, like a phone
    public const int ViewX = 0, ViewY = 102, ViewW = 768, ViewH = 506, Scale = 2;

    const int OffX = -24000, OffY = -24000; // far beyond any monitor

    public sealed class Frame { public int W, H, Seq; public byte[] Rgba; public bool Bgra; } // Bgra: BGRA, rows top-down

    public volatile Frame Shell; // the Chrome app's address bar + toolbar picture
    public volatile bool Ready, Failed, Missing; // Missing: no Chrome or Edge on this PC
    public volatile string Error = "";

    readonly string home, profile, webDir;
    Process chrome;
    IntPtr job;
    ClientWebSocket ws;
    readonly SemaphoreSlim sendLock = new(1, 1);
    readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> waits = new();
    readonly ConcurrentDictionary<string, Tab> bySession = new(), byTarget = new();
    readonly Dictionary<string, Tab> tabs = new();
    int nextId, frameSeq;
    string shellTarget, shellSession, uaMajor = "131", uaFull = "131.0.0.0";
    readonly CancellationTokenSource stop = new();

    public int ChromePid => chrome?.Id ?? 0;
    public string NewTabUrl => WebFile("newtab.html");
    public string WebFile(string name) => FileUrl(Path.Combine(webDir, name));

    /// A file's address for the browser: a Mac/Linux browser (the game under Wine) needs the Mac/Linux path.
    public static string FileUrl(string path)
    {
        if (ChromeFinder.Find()?.Unix == true && Wine.UnixPath(path) is { } unix) return new Uri("file://" + unix).AbsoluteUri;
        return new Uri(path).AbsoluteUri;
    }
    public string ChromeVersion => uaFull;

    public Browser(string profileName = "chrome-profile")
    {
        home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlippyOS");
        profile = Path.Combine(home, profileName);
        webDir = Path.Combine(home, "web");
    }

    public static string FindChrome() => ChromeFinder.Find()?.Exe;

    /// Writes the web files (new tab page, browser UI) the mod carries.
    public void WriteWebFiles(Func<string, byte[]> resource)
    {
        Directory.CreateDirectory(webDir);
        foreach (var f in new[] { "newtab.html", "shell.html", "soccer.html", "store.html" })
            File.WriteAllBytes(Path.Combine(webDir, f), resource("web/" + f));
    }

    // ------------------------------------------------------------------ start

    public async Task Start()
    {
        try
        {
            var found = ChromeFinder.Find();
            if (found == null) { Missing = true; throw new FileNotFoundException("No Chrome, Edge, Brave or Chromium found (set [Browser] Path in the config)"); }
            var exe = found.Exe;
            unixBrowser = found.Unix;
            Directory.CreateDirectory(profile);
            var portFile = Path.Combine(profile, "DevToolsActivePort");
            // a Mac/Linux browser isn't tied to the game: one left over from last time may still be running. Use it.
            if (unixBrowser && await ReuseRunning(portFile)) goto connected;
            try { File.Delete(portFile); } catch { }
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            var profileArg = unixBrowser ? Wine.UnixPath(profile) ?? profile : profile;
            foreach (var a in new[]
            {
                // a normal Chrome window, parked off-screen (it keeps drawing while the game is in front)
                "--remote-debugging-port=0", "--user-data-dir=" + profileArg, "--no-first-run",
                "--no-default-browser-check", "--autoplay-policy=no-user-gesture-required", "--hide-crash-restore-bubble",
                "--disable-features=Translate,MediaRouter", "--disable-backgrounding-occluded-windows",
                "--disable-renderer-backgrounding", "--disable-background-timer-throttling",
                $"--window-position={OffX},{OffY}", "--window-size=800,720", "about:blank",
            })
                psi.ArgumentList.Add(a);
            // under Wine a Mac/Linux program starts without a Windows process handle: Process.Start returns null then
            try { chrome = Process.Start(psi); }
            catch (Exception e) when (unixBrowser)
            {
                // some Wine versions won't start a Mac/Linux program directly: Wine's own "start /unix" can
                Log($"Starting {found.Name} directly failed ({e.Message}); trying start /unix");
                var viaStart = new ProcessStartInfo("start.exe") { UseShellExecute = false, CreateNoWindow = true };
                viaStart.ArgumentList.Add("/unix");
                viaStart.ArgumentList.Add(Wine.UnixPath(exe) ?? exe);
                foreach (var a in psi.ArgumentList) viaStart.ArgumentList.Add(a);
                Process.Start(viaStart);
                chrome = null;
            }
            if (chrome == null && !unixBrowser) throw new InvalidOperationException("Chrome did not start");
            if (chrome != null && !unixBrowser) KeepWithGame(chrome);
            Log($"Started {found.Name} ({exe}), profile {profileArg}");

            string[] lines = null;
            for (int i = 0; i < 150 && lines == null; i++)
            {
                await Task.Delay(100);
                if (Exited) throw new InvalidOperationException("Chrome closed right away (is another FlippyOS Chrome still running?)");
                try
                {
                    if (File.Exists(portFile))
                    {
                        var l = File.ReadAllLines(portFile);
                        if (l.Length >= 2) lines = l;
                    }
                }
                catch (IOException) { }
            }
            if (lines == null) throw new TimeoutException("Chrome did not open its DevTools port");

            // Chrome writes the port file a moment before it accepts connections: try a few times
            for (int attempt = 0; ; attempt++)
            {
                ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                try
                {
                    await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{lines[0].Trim()}{lines[1].Trim()}"), stop.Token);
                    break;
                }
                catch when (attempt < 20 && !Exited)
                {
                    ws.Dispose();
                    await Task.Delay(250);
                    try { lines = File.ReadAllLines(portFile); } catch { }
                }
            }
        connected:
            _ = Task.Run(ReceiveLoop);

            await Send("Target.setDiscoverTargets", new { discover = true });
            var version = await Send("Browser.getVersion", new { });
            var product = version.GetProperty("product").GetString() ?? "Chrome/131.0.0.0";
            uaFull = product.Substring(product.IndexOf('/') + 1);
            uaMajor = uaFull.Split('.')[0];

            // the shell: the Chrome app's browser UI, rendered as a transparent picture
            (shellTarget, shellSession) = await NewWindow();
            await Send("Emulation.setDeviceMetricsOverride", new { width = 768, height = 672, deviceScaleFactor = 2, mobile = false }, shellSession);
            await Send("Emulation.setDefaultBackgroundColorOverride", new { color = new { r = 0, g = 0, b = 0, a = 0 } }, shellSession);
            await Send("Page.navigate", new { url = WebFile("shell.html") }, shellSession);
            await CloseBlankStartWindow(shellTarget);
            HideWindows();
            Ready = true;
            _ = Task.Run(async () => { await Task.Delay(1500); HideWindows(); });
        }
        catch (Exception e)
        {
            Failed = true;
            Error = e.Message;
            Log("Browser failed: " + e);
        }
    }

    /// A page in its own window (only a window's front tab draws), moved off-screen.
    async Task<(string Target, string Session)> NewWindow()
    {
        var t = await Send("Target.createTarget", new { url = "about:blank", newWindow = true, left = OffX, top = OffY, width = 800, height = 720 });
        var id = t.GetProperty("targetId").GetString();
        try
        {
            var w = await Send("Browser.getWindowForTarget", new { targetId = id });
            await Send("Browser.setWindowBounds", new { windowId = w.GetProperty("windowId").GetInt32(), bounds = new { left = OffX, top = OffY, width = 800, height = 720, windowState = "normal" } });
        }
        catch (Exception e) { Log("window move: " + e.Message); }
        var a = await Send("Target.attachToTarget", new { targetId = id, flatten = true });
        return (id, a.GetProperty("sessionId").GetString());
    }

    async Task CloseBlankStartWindow(string keep)
    {
        try
        {
            var r = await Send("Target.getTargets", new { });
            foreach (var t in r.GetProperty("targetInfos").EnumerateArray())
            {
                var id = t.GetProperty("targetId").GetString();
                if (t.GetProperty("type").GetString() == "page" && id != keep && !byTarget.ContainsKey(id ?? "") && t.GetProperty("url").GetString() == "about:blank")
                    await Send("Target.closeTarget", new { targetId = id });
            }
        }
        catch (Exception e) { Log("closing the start window: " + e.Message); }
    }

    /// The tab for one app (Chrome, YouTube, TikTok…): made on first use and kept for the whole game session, so the
    /// app is where you left it. cssW x cssH is its phone-sized viewport (device scale `scale`).
    /// Extra resolution for web pages over the phone's design size. Stays 1: Chrome's screencast never sends frames
    /// above 2x the CSS size (tested 2026-11-25: asking for 3x still gave 768x626), so more only costs GPU time.
    public const float Sharp = 1f;

    public Tab GetTab(string key, int cssW, int cssH, float scale, string startUrl, bool mobile = true, string binding = null)
    {
        lock (tabs)
        {
            if (tabs.TryGetValue(key, out var t)) return t;
            t = new Tab(this, key, cssW, cssH, scale) { Mobile = mobile, Binding = binding };
            tabs[key] = t;
            _ = OpenTab(t, startUrl);
            return t;
        }
    }

    async Task OpenTab(Tab t, string url)
    {
        try
        {
            while (!Ready && !Failed) await Task.Delay(100);
            if (Failed) return;
            var (target, session) = await NewWindow();
            t.Target = target;
            byTarget[target] = t;
            bySession[session] = t;
            await Send("Emulation.setDeviceMetricsOverride", new { width = t.CssW, height = t.CssH, deviceScaleFactor = t.Scale * Sharp, mobile = t.Mobile }, session);
            if (t.Mobile) await Send("Emulation.setTouchEmulationEnabled", new { enabled = true, maxTouchPoints = 5 }, session);
            if (t.Mobile) await Send("Emulation.setUserAgentOverride", new
            {
                userAgent = $"Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{uaMajor}.0.0.0 Mobile Safari/537.36",
                acceptLanguage = "en-US,en;q=0.9",
                platform = "Android",
                userAgentMetadata = new
                {
                    brands = new[] { new { brand = "Google Chrome", version = uaMajor }, new { brand = "Chromium", version = uaMajor }, new { brand = "Not_A Brand", version = "24" } },
                    fullVersion = uaFull, platform = "Android", platformVersion = "14.0.0", architecture = "", model = "Pixel 8", mobile = true,
                },
            }, session);
            await Send("Page.enable", new { }, session);
            if (t.Binding != null)
            {
                // a FlippyOS page (FIH Soccer) talks to the mod through window.<binding>(json); only that tab gets it
                await Send("Runtime.enable", new { }, session);
                await Send("Runtime.addBinding", new { name = t.Binding }, session);
            }
            // links that open new windows open in this tab instead (each FlippyOS app has one tab)
            await Send("Page.addScriptToEvaluateOnNewDocument", new
            {
                source = "window.open=function(u){if(u)location.href=u;return null};" +
                         "document.addEventListener('click',function(e){var a=e.target&&e.target.closest&&e.target.closest('a[target]');if(a)a.target='_self'},true);",
            }, session);
            t.Session = session;
            HideWindows();
            if (url != null) t.Navigate(url);
            if (t.WantsCast) { t.WantsCast = false; t.Resume(); }
            Log($"tab '{t.Id}' ready ({t.CssW}x{t.CssH} CSS px)");
        }
        catch (Exception e) { Log($"tab '{t.Id}' failed: {e.Message}"); }
    }

    /// One app's page: its own window, history, picture stream and input.
    public sealed class Tab
    {
        readonly Browser b;
        public readonly string Id;
        public readonly int CssW, CssH;
        public readonly float Scale;
        public volatile string Target, Session;
        public volatile Frame Page;
        public volatile string Url = "", Title = "";
        public volatile bool Loading, CanBack, CanForward;
        public int StateVersion;
        internal volatile bool WantsCast;
        public bool Mobile = true; // phone site (Android Chrome); false = the desktop site in a phone-sized window
        public string Binding;      // a window function the page can call to talk to FlippyOS (local app pages only)
        public readonly ConcurrentQueue<string> Calls = new(); // what the page sent through it
        List<int> historyIds = new();
        int historyIndex;
        bool casting;
        string frameWaiting;
        int decoding;
        // three frame buffers, reused: one on screen, one being read by the main thread, one being decoded into
        readonly object bufGate = new();
        readonly byte[][] bufs = new byte[3][];
        byte[] reading;

        byte[] Rent(int size)
        {
            lock (bufGate)
            {
                var shown = Page?.Rgba;
                for (int i = 0; i < bufs.Length; i++)
                {
                    var buf = bufs[i];
                    if (buf != null && buf.Length == size && (buf == shown || buf == reading)) continue;
                    if (buf == null || buf.Length != size) bufs[i] = buf = new byte[size];
                    return buf;
                }
                return new byte[size]; // can't happen with three buffers; never write into one in use
            }
        }

        /// The main thread copies a frame into its texture between these two calls; its buffer isn't reused meanwhile.
        public void BeginRead(Frame f) { lock (bufGate) reading = f?.Rgba; }
        public void EndRead() { lock (bufGate) reading = null; }

        internal Tab(Browser browser, string key, int w, int h, float scale) { b = browser; Id = key; CssW = w; CssH = h; Scale = scale; }

        public bool Ready => Session != null && b.Ready;
        public bool OnNewTab => Url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Url.EndsWith("newtab.html", StringComparison.OrdinalIgnoreCase);

        void Fire(string method, object args) { if (Session != null) b.Fire(method, args, Session); }
        public Task<JsonElement> Send(string method, object args) => b.Send(method, args, Session);

        int firstReal;
        /// Still on the blank page every tab starts with (a tab that went back too far in an older version).
        public bool Blank => Ready && !Loading && Url == "about:blank";
        public void Navigate(string url) => Fire("Page.navigate", new { url });
        public void Reload() => Fire("Page.reload", new { });
        public void StopLoading() => Fire("Page.stopLoading", new { });

        public void Back()
        {
            if (historyIndex > firstReal && historyIndex - 1 < historyIds.Count) Fire("Page.navigateToHistoryEntry", new { entryId = historyIds[historyIndex - 1] });
        }

        public void Forward()
        {
            if (historyIndex + 1 < historyIds.Count) Fire("Page.navigateToHistoryEntry", new { entryId = historyIds[historyIndex + 1] });
        }

        /// A tap at CSS pixel (x, y) of the page.
        public void Click(float x, float y)
        {
            Fire("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y });
            Fire("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount = 1 });
            Fire("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 });
        }

        public void Hover(float x, float y) => Fire("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y });

        public void Scroll(float x, float y, float dy) => Fire("Input.dispatchMouseEvent", new { type = "mouseWheel", x, y, deltaX = 0, deltaY = dy });

        public void Type(string text) => Fire("Input.insertText", new { text });

        /// A special key: Backspace, Enter, Delete, ArrowLeft/Right/Up/Down, Home, End. ctrl = Ctrl held (Ctrl+A).
        public void Key(string key, int vk, bool ctrl = false, string text = null, string command = null)
        {
            int mods = ctrl ? 2 : 0;
            if (command != null)
                Fire("Input.dispatchKeyEvent", new { type = "keyDown", key, code = "Key" + key.ToUpperInvariant(), windowsVirtualKeyCode = vk, modifiers = mods, commands = new[] { command } });
            else if (text != null)
                Fire("Input.dispatchKeyEvent", new { type = "keyDown", key, code = key, windowsVirtualKeyCode = vk, modifiers = mods, text, unmodifiedText = text });
            else
                Fire("Input.dispatchKeyEvent", new { type = "rawKeyDown", key, code = key, windowsVirtualKeyCode = vk, modifiers = mods });
            Fire("Input.dispatchKeyEvent", new { type = "keyUp", key, code = key, windowsVirtualKeyCode = vk, modifiers = mods });
        }

        public void Eval(string expression) => Fire("Runtime.evaluate", new { expression });

        public void Blur() => Eval("document.activeElement&&document.activeElement.blur()");

        /// True when the page's focused element takes typing (a text box, a search field, an editor).
        public async Task<bool> FocusIsEditable()
        {
            if (!Ready) return false;
            try
            {
                var r = await Send("Runtime.evaluate", new
                {
                    expression = "(function(){var e=document.activeElement;while(e&&e.shadowRoot&&e.shadowRoot.activeElement)e=e.shadowRoot.activeElement;" +
                                 "if(!e)return false;if(e.isContentEditable)return true;var t=e.tagName;if(t==='TEXTAREA')return true;" +
                                 "if(t!=='INPUT')return false;return !/^(button|submit|checkbox|radio|range|color|file|image|reset|hidden)$/i.test(e.type||'')})()",
                    returnByValue = true,
                });
                return r.GetProperty("result").TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.True;
            }
            catch { return false; }
        }

        /// Streams the page while its app is on screen.
        public void Resume()
        {
            if (!Ready) { WantsCast = true; return; }
            if (casting) return;
            casting = true;
            b.HideWindows();
            Fire("Page.setWebLifecycleState", new { state = "active" }); // it was frozen while hidden
            Fire("Page.startScreencast", new { format = "jpeg", quality = 88, maxWidth = (int)(CssW * Scale * Sharp), maxHeight = (int)(CssH * Scale * Sharp), everyNthFrame = 1 });
            _ = CaptureOnce();
        }

        /// Stops streaming and pauses videos and music when the app goes away.
        public void Pause()
        {
            WantsCast = false;
            if (!Ready || !casting) return;
            casting = false;
            Fire("Page.stopScreencast", new { });
            Eval("document.querySelectorAll('video,audio').forEach(function(m){try{m.pause()}catch(e){}})");
            // a hidden app's page stops running entirely (timers, scripts, layout) until it's opened again: Chrome
            // no longer eats CPU behind the game for apps you aren't looking at
            Fire("Page.setWebLifecycleState", new { state = "frozen" });
        }

        async Task CaptureOnce()
        {
            try
            {
                var r = await Send("Page.captureScreenshot", new { format = "jpeg", quality = 88 });
                Decode(r.GetProperty("data").GetString());
            }
            catch (Exception e) { Log("capture failed: " + e.Message); }
        }

        internal void OnEvent(string method, JsonElement p)
        {
            switch (method)
            {
                case "Page.screencastFrame":
                    Fire("Page.screencastFrameAck", new { sessionId = p.GetProperty("sessionId").GetInt32() });
                    QueueDecode(p.GetProperty("data").GetString());
                    break;
                case "Page.frameStartedLoading" when p.GetProperty("frameId").GetString() == Target:
                    Loading = true;
                    Interlocked.Increment(ref StateVersion);
                    break;
                case "Page.frameStoppedLoading" when p.GetProperty("frameId").GetString() == Target:
                    Loading = false;
                    Interlocked.Increment(ref StateVersion);
                    _ = RefreshHistory();
                    break;
                case "Page.navigatedWithinDocument":
                case "Page.frameNavigated":
                    _ = RefreshHistory();
                    break;
                case "Runtime.bindingCalled" when Binding != null && p.GetProperty("name").GetString() == Binding:
                    Calls.Enqueue(p.GetProperty("payload").GetString());
                    break;
                case "Page.javascriptDialogOpening":
                    Fire("Page.handleJavaScriptDialog", new { accept = false }); // no pop-up boxes on Flippy's face
                    break;
            }
        }

        internal void OnInfo(JsonElement info)
        {
            Url = info.GetProperty("url").GetString() ?? "";
            Title = info.GetProperty("title").GetString() ?? "";
            Interlocked.Increment(ref StateVersion);
        }

        async Task RefreshHistory()
        {
            try
            {
                var h = await Send("Page.getNavigationHistory", new { });
                var ids = new List<int>();
                int first = -1; // every tab starts on about:blank; going back never lands there (that was a black screen)
                foreach (var e in h.GetProperty("entries").EnumerateArray())
                {
                    if (first < 0 && e.GetProperty("url").GetString() != "about:blank") first = ids.Count;
                    ids.Add(e.GetProperty("id").GetInt32());
                }
                historyIds = ids;
                firstReal = Math.Max(0, first);
                historyIndex = h.GetProperty("currentIndex").GetInt32();
                CanBack = historyIndex > firstReal;
                CanForward = historyIndex + 1 < ids.Count;
                Interlocked.Increment(ref StateVersion);
            }
            catch { }
        }

        // frames are decoded on their own thread, newest first: a slow decode never holds up the connection
        /// Environment.TickCount of the last screencast frame. Typing into some pages (ChatGPT's editor) can leave the
        /// off-screen window's screencast silent until the app is reopened, so Web asks for a screenshot instead.
        public int LastFrameTick;
        int pokeBusy;
        public void Poke()
        {
            if (!Ready || !casting || Interlocked.Exchange(ref pokeBusy, 1) == 1) return;
            _ = PokeNow();
        }
        async Task PokeNow()
        {
            try { await CaptureOnce(); } finally { Interlocked.Exchange(ref pokeBusy, 0); }
        }

        void QueueDecode(string b64)
        {
            LastFrameTick = Environment.TickCount;
            Interlocked.Exchange(ref frameWaiting, b64);
            if (Interlocked.Exchange(ref decoding, 1) == 1) return;
            Task.Run(() =>
            {
                try
                {
                    string next;
                    while ((next = Interlocked.Exchange(ref frameWaiting, null)) != null) Decode(next);
                }
                finally { Interlocked.Exchange(ref decoding, 0); }
                if (frameWaiting != null) QueueDecode(Interlocked.Exchange(ref frameWaiting, null) ?? "");
            });
        }

        void Decode(string b64)
        {
            if (string.IsNullOrEmpty(b64)) return;
            try
            {
                var file = Convert.FromBase64String(b64);
                var px = Picture.DecodeFrame(file, Rent, out var w, out var h);
                if (px != null) { Page = new Frame { W = w, H = h, Rgba = px, Bgra = true, Seq = Interlocked.Increment(ref b.frameSeq) }; return; }
                var rgba = Picture.DecodeMemory(file, out w, out h);
                Page = new Frame { W = w, H = h, Rgba = rgba, Seq = Interlocked.Increment(ref b.frameSeq) };
            }
            catch (Exception e) { Log("frame decode failed: " + e.Message); }
        }
    }

    /// Turns what was typed in the address bar into a page: a web address, or a Google search.
    public static string ToUrl(string typed)
    {
        typed = typed.Trim();
        if (typed.Length == 0) return null;
        if (typed.Contains("://")) return typed;
        if (!typed.Contains(' ') && (typed.Contains('.') || typed.StartsWith("localhost")) && !typed.EndsWith("."))
            return "https://" + typed;
        return "https://www.google.com/search?q=" + Uri.EscapeDataString(typed);
    }

    /// Pauses every app's page (the phone closed).
    public void PauseAll()
    {
        lock (tabs) foreach (var t in tabs.Values) t.Pause();
    }

    /// Settings' "Clear History and Website Data": cookies, caches and site storage of every app.
    public void ClearData()
    {
        if (!Ready) return;
        lock (tabs)
            foreach (var t in tabs.Values)
                if (t.Session != null)
                {
                    Fire("Network.clearBrowserCookies", new { }, t.Session);
                    Fire("Network.clearBrowserCache", new { }, t.Session);
                    t.Eval("try{localStorage.clear();sessionStorage.clear()}catch(e){}");
                }
        Log("browser data cleared");
    }

    // ------------------------------------------------------------------ the browser UI picture

    int shellBusy;
    volatile string shellWanted;

    /// Renders the address bar and toolbar for this state (JSON for shell.html's render()); newest call wins.
    public void RenderShell(string stateJson)
    {
        shellWanted = stateJson;
        if (Interlocked.Exchange(ref shellBusy, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (Ready)
                {
                    var s = shellWanted;
                    shellWanted = null;
                    if (s == null) break;
                    await Send("Runtime.evaluate", new { expression = $"window.render({s})", awaitPromise = true }, shellSession);
                    var r = await Send("Page.captureScreenshot", new { format = "png" }, shellSession);
                    var bytes = Convert.FromBase64String(r.GetProperty("data").GetString());
                    var rgba = Picture.DecodeMemory(bytes, out var w, out var h);
                    Shell = new Frame { W = w, H = h, Rgba = rgba, Seq = Interlocked.Increment(ref frameSeq) };
                }
            }
            catch (Exception e) { Log("shell render failed: " + e.Message); }
            finally { Interlocked.Exchange(ref shellBusy, 0); }
            if (shellWanted != null) RenderShell(shellWanted);
        });
    }

    // ------------------------------------------------------------------ protocol plumbing

    static readonly JsonSerializerOptions json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public async Task<JsonElement> Send(string method, object args, string session = null)
    {
        int id = Interlocked.Increment(ref nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        waits[id] = tcs;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = args, sessionId = session }, json);
        await sendLock.WaitAsync();
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, stop.Token); }
        finally { sendLock.Release(); }
        var done = await Task.WhenAny(tcs.Task, Task.Delay(20000));
        if (done != tcs.Task) { waits.TryRemove(id, out _); throw new TimeoutException(method + " timed out"); }
        return await tcs.Task;
    }

    async void Fire(string method, object args, string session)
    {
        if (!Ready || ws == null) return;
        try { await Send(method, args, session); }
        catch (Exception e) { Log($"{method}: {e.Message}"); }
    }

    async Task ReceiveLoop()
    {
        var buf = new byte[1 << 16];
        var msg = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open && !stop.IsCancellationRequested)
            {
                msg.SetLength(0);
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf, stop.Token);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    msg.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);
                try { Handle(msg.ToArray()); }
                catch (Exception e) { Log("message failed: " + e.Message); }
            }
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            Log("DevTools connection lost: " + e.Message);
            Ready = false;
            Failed = true;
            Error = "Chrome stopped";
        }
        catch { }
    }

    void Handle(byte[] data)
    {
        using var doc = JsonDocument.Parse(data);
        var m = doc.RootElement;
        if (m.TryGetProperty("id", out var idEl))
        {
            if (waits.TryRemove(idEl.GetInt32(), out var tcs))
            {
                if (m.TryGetProperty("error", out var err)) tcs.TrySetException(new InvalidOperationException(err.GetProperty("message").GetString()));
                else tcs.TrySetResult(m.TryGetProperty("result", out var res) ? res.Clone() : default);
            }
            return;
        }
        var method = m.GetProperty("method").GetString();
        var p = m.GetProperty("params");
        if (method == "Target.targetInfoChanged")
        {
            var info = p.GetProperty("targetInfo");
            if (byTarget.TryGetValue(info.GetProperty("targetId").GetString() ?? "", out var tt)) tt.OnInfo(info);
            return;
        }
        if (m.TryGetProperty("sessionId", out var s) && bySession.TryGetValue(s.GetString() ?? "", out var tab)) tab.OnEvent(method, p);
    }

    // ------------------------------------------------------------------ no taskbar button, no Alt-Tab

    delegate bool EnumProc(IntPtr hwnd, IntPtr param);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr param);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);

    /// Turns Chrome's windows into off-screen tool windows: no taskbar button, no Alt-Tab entry. They stay shown,
    /// because Chrome stops drawing hidden windows.
    public int HideWindows()
    {
        if (chrome == null) return 0;
        int changed = 0;
        uint mine = (uint)chrome.Id;
        EnumProc proc = (hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != mine || !IsWindowVisible(hwnd)) return true;
            const int GWL_EXSTYLE = -20;
            long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            long want = (ex | 0x80 /* TOOLWINDOW */ | 0x08000000 /* NOACTIVATE */) & ~0x40000L /* APPWINDOW */;
            if (want != ex)
            {
                ShowWindow(hwnd, 0); // the taskbar only notices style changes on hide/show
                SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(want));
                ShowWindow(hwnd, 4); // SW_SHOWNOACTIVATE
                changed++;
            }
            SetWindowPos(hwnd, new IntPtr(1) /* HWND_BOTTOM */, OffX, OffY, 0, 0, 0x0001 | 0x0010 | 0x0020); // NOSIZE NOACTIVATE FRAMECHANGED
            return true;
        };
        try { EnumWindows(proc, IntPtr.Zero); }
        catch (Exception e) { Log("hiding windows: " + e.Message); }
        GC.KeepAlive(proc);
        return changed;
    }

    // ------------------------------------------------------------------ Chrome closes with the game

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimit
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimit
    {
        public BasicLimit Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimit info, int size);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    /// Puts Chrome in a job that Windows closes with the game, so Chrome never outlives it (even after a crash).
    void KeepWithGame(Process p)
    {
        try
        {
            job = CreateJobObject(IntPtr.Zero, null);
            var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = 0x2000 } }; // KILL_ON_JOB_CLOSE
            SetInformationJobObject(job, 9, ref info, Marshal.SizeOf<ExtendedLimit>());
            if (!AssignProcessToJobObject(job, p.Handle)) Log("Could not tie Chrome to the game (it will still close with the mod)");
        }
        catch (Exception e) { Log("job object: " + e.Message); }
    }

    bool unixBrowser;

    bool Exited { get { try { return chrome != null && chrome.HasExited; } catch { return false; } } }

    /// A Mac/Linux browser from last time that still has FlippyOS's profile open: connect to it instead.
    async Task<bool> ReuseRunning(string portFile)
    {
        try
        {
            if (!File.Exists(portFile)) return false;
            var l = File.ReadAllLines(portFile);
            if (l.Length < 2) return false;
            ws = new ClientWebSocket();
            using var cts = new CancellationTokenSource(1500);
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{l[0].Trim()}{l[1].Trim()}"), cts.Token);
            Log("Reusing the browser that was still open");
            return true;
        }
        catch { try { ws?.Dispose(); } catch { } ws = null; return false; }
    }

    public void Dispose()
    {
        Ready = false;
        // ask the browser to close (the only way for a Mac/Linux one, which isn't tied to the game)
        try { if (ws?.State == WebSocketState.Open) Send("Browser.close", new { }).Wait(700); } catch { }
        try { stop.Cancel(); } catch { }
        try { ws?.Abort(); } catch { }
        try { if (chrome != null && !chrome.HasExited) chrome.Kill(true); } catch { }
    }
}
