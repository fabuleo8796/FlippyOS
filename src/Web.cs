using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace FlippyOS;

/// A web app on Flippy's screen (Chrome, YouTube, TikTok): what it opens and where its page sits.
internal sealed class WebApp
{
    public string Key, Name, Start;
    public Rect View;   // design pixels on the 768x672 screen
    public float Scale = 2;    // page zoom: CSS pixels are View / Scale (2 = a phone)
    public bool Shell;  // Chrome's address bar + toolbar
    public bool Mobile = true; // phone site; false = desktop site in the phone-sized window (TikTok: its feed works there)
    public bool Swipe;  // pushing past the top/bottom edge (or the wheel) = previous/next video, not scrolling
    public string StartFile;  // a FlippyOS page from the web folder instead of a website
    public string Binding;    // that page talks to the mod through window.<Binding>(json)
    public bool KeepTyping;   // Enter sends but stays in the text box (chat apps)
    public string ModId, FileUrl; // another mod's app (Api.RegisterApp): its own page, which may use the bridge
    public string Hash = "";       // added to StartFile's address (the video player gets its file this way)

    static readonly Rect Full = new(0, 46, 768, 626);
    public static readonly WebApp Chrome = new() { Key = "chrome", Name = "Chrome", View = new Rect(Browser.ViewX, Browser.ViewY, Browser.ViewW, Browser.ViewH), Shell = true };
    public static readonly WebApp YouTube = new() { Key = "youtube", Name = "YouTube", Start = "https://m.youtube.com/", View = Full };
    // desktop TikTok at 640x522 CSS: the whole video, its buttons and controls fit (at 384 wide they were cut off)
    public static readonly WebApp TikTok = new() { Key = "tiktok", Name = "TikTok", Start = "https://www.tiktok.com/foryou", View = Full, Scale = 1.2f, Mobile = false, Swipe = true };
    public static readonly WebApp ChatGPT = new() { Key = "chatgpt", Name = "ChatGPT", Start = "https://chatgpt.com/", View = Full, KeepTyping = true };
    public static readonly WebApp Gemini = new() { Key = "gemini", Name = "Gemini", Start = "https://gemini.google.com/app", View = Full, KeepTyping = true };
    public static readonly WebApp Soccer = new() { Key = "fihsoccer", Name = "FIH Soccer", StartFile = "soccer.html", View = Full, Binding = "flippyos" };
    public static readonly WebApp StoreApps = new() { Key = "store", Name = "App Store", StartFile = "store.html", View = Full, Binding = "flippyos" };
    // Settings > Apps: the same page, listing what's installed with Uninstall buttons
    public static readonly WebApp ManageApps = new() { Key = "manage", Name = "Apps", StartFile = "store.html", View = Full, Binding = "flippyos" };

    static readonly System.Collections.Generic.Dictionary<string, WebApp> authored = new();

    /// An author's web app from the App Store: its own tab, never the FlippyOS bridge.
    public static WebApp ForAuthor(string id)
    {
        var a = Apps.Get(id);
        if (a == null || !a.Authored) return null;
        if (authored.TryGetValue(id, out var w) && w.Start == a.Url) return w;
        if (a.Mod) return authored[id] = new WebApp { Key = "m-" + id, Name = a.Name, Start = a.Url, View = Full, Binding = "flippyos", ModId = id, FileUrl = a.Url };
        return authored[id] = new WebApp { Key = "u-" + id, Name = a.Name, Start = a.Url, View = Full, KeepTyping = true };
    }

    /// Photos' video player: web/video.html playing one of Tripod Cam's videos (its own tab per video).
    public static WebApp ForVideo(string path) => new()
    {
        Key = "video:" + path, Name = "Video", StartFile = "video.html", View = Full, Scale = 1.2f, Mobile = false,
        Hash = "#" + Uri.EscapeDataString(Browser.FileUrl(path)),
    };

    public static WebApp For(string page) => page switch
    {
        "Chrome" => Chrome, "YouTube" => YouTube, "TikTok" => TikTok, "ChatGPT" => ChatGPT, "Gemini" => Gemini,
        "FIHSoccer" => Soccer, "StoreAll" => StoreApps, "ManageApps" => ManageApps, _ => null,
    };
}

/// A web app's live layer: the real page (a Browser tab) under the app's own UI, plus a pointer moved with the phone's
/// arrows (or the mouse). Select clicks, pushing against the top/bottom of the page scrolls, the keyboard types.
internal class Web
{
    public struct PhoneInput { public bool Back, Select, BackHeld, SelectHeld, Left, Right, Up, Down; }
    public enum Result { Handled, Leave }

    static Browser B => Browser.Instance;
    readonly Layout L;
    readonly WebApp app;
    Browser.Tab tab;
    readonly RawImage content, shell, pointer, error;
    Texture2D contentTex, shellTex;
    int contentSeq, shellSeq, seenVersion = -1;
    string shellState;
    Vector2 at = new(384, 300); // pointer, design pixels
    float holdStart = -1, lastHover;
    float focusCheckAt = -1, pokeAt;
    bool swallow;
    volatile bool wantTyping;
    public bool Typing { get; private set; }   // typing into the page
    public bool Editing { get; private set; }  // typing into the address bar
    string typed = "";

    // browser UI hit areas (design pixels), mirrored from web/shell.html
    static readonly Rect Pill = new(20, 50, 680, 46), ReloadBtn = new(700, 50, 52, 46);
    const float BarTop = 608;

    public Web(RectTransform root, Layout layout, WebApp app)
    {
        L = layout;
        this.app = app;
        content = Image(root, "Web.Page", app.View);
        content.color = new Color(1, 1, 1, 0);
        shell = Image(root, "Web.UI", new Rect(0, 0, L.W, L.H));
        shell.color = new Color(1, 1, 1, 0);
        pointer = Image(root, "Web.Pointer", new Rect(0, 0, 40, 40));
        error = Image(root, "Web.Error", new Rect(0, 0, L.W, L.H)); // no browser / browser failed: a built-in page
        error.gameObject.SetActive(false);
        pointer.texture = PointerTexture();
        Place();
        if (B == null)
        {
            Browser.Log = s => Plugin.Instance.Log.LogInfo("[chrome] " + s);
            Browser.Instance = new Browser();
            try
            {
                Browser.Instance.WriteWebFiles(Assets.Bytes);
                _ = Task.Run(Browser.Instance.Start);
            }
            catch (Exception e)
            {
                Browser.Instance.Failed = true;
                Browser.Instance.Error = e.Message;
            }
        }
        var v = app.View;
        tab = B.GetTab(app.Key, (int)Math.Round(v.width / app.Scale), (int)Math.Round(v.height / app.Scale), app.Scale,
            app.StartFile != null ? B.WebFile(app.StartFile) + app.Hash : app.Start ?? B.NewTabUrl, app.Mobile, app.Binding);
    }

    // TikTok, and YouTube Shorts: a feed of videos that the arrow keys move through (Shorts don't scroll)
    bool SwipeMode => app.Swipe || (tab?.Url?.IndexOf("/shorts/", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0;

    float VX => app.View.x;
    float VY => app.View.y;
    float VH => app.View.height;
    float Css(float design, float origin) => (design - origin) / app.Scale;

    // ------------------------------------------------------------------ nodes

    RawImage Image(RectTransform parent, string name, Rect r)
    {
        var go = new GameObject(name) { layer = parent.gameObject.layer };
        var rt = go.AddComponent<RectTransform>();
        rt.SetParent(parent, false);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.localScale = Vector3.one;
        SetRect(rt, r);
        var img = go.AddComponent<RawImage>();
        img.raycastTarget = false;
        return img;
    }

    void SetRect(RectTransform rt, Rect r)
    {
        rt.anchorMin = new Vector2(r.x / L.W, 1 - (r.y + r.height) / L.H);
        rt.anchorMax = new Vector2((r.x + r.width) / L.W, 1 - r.y / L.H);
        rt.offsetMin = rt.offsetMax = Vector2.zero;
    }

    void Place() => SetRect(pointer.rectTransform, new Rect(at.x - 20, at.y - 20, 40, 40));

    static Texture2D pointerTex;
    static Texture2D PointerTexture()
    {
        if (pointerTex != null) return pointerTex;
        const int S = 40;
        var px = new byte[S * S * 4];
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float dx = x + 0.5f - S / 2f, dy = y + 0.5f - S / 2f + 1.2f, d = MathF.Sqrt(dx * dx + dy * dy);
                // iPad-style round pointer: grey glass dot, white rim, soft shadow
                float fill = Math.Clamp(13.5f - d, 0, 1);
                float rim = Math.Clamp(1.4f - Math.Abs(d - 13f), 0, 1);
                float shadow = d > 13 ? 0.28f * MathF.Exp(-(d - 13) / 2.5f) : 0;
                float a = Math.Max(Math.Max(fill * 0.55f, rim * 0.95f), shadow);
                float c = rim > 0.01f ? 1f : fill > 0 ? 0.35f : 0f;
                int i = (y * S + x) * 4;
                px[i] = px[i + 1] = px[i + 2] = (byte)(c * 255);
                px[i + 3] = (byte)(Math.Clamp(a, 0, 1) * 255);
            }
        return pointerTex = Assets.Upload(S, S, px);
    }

    // ------------------------------------------------------------------ per frame

    /// Typing runs before the pause-menu check so Esc always leaves the text box first.
    public void PollKeys(float now)
    {
        if (!Typing && !Editing) return;
        foreach (var k in Keys.Poll(now))
        {
            if (Editing) EditKey(k);
            else PageKey(k);
        }
    }

    public Result Tick(float now, PhoneInput inp)
    {
        var b = B;
        Upload();
        if (wantTyping) { wantTyping = false; Keys.Reset(); Typing = true; }
        if (b != null && b.Failed)
        {
            if (!error.gameObject.activeSelf)
            {
                error.texture = Assets.Texture(b.Missing ? "pages/ChromeMissing.jpg" : "pages/ChromeFailed.jpg");
                error.gameObject.SetActive(true);
                pointer.gameObject.SetActive(false);
                Typing = Editing = false;
            }
            return inp.Back || inp.Select ? Result.Leave : Result.Handled;
        }
        if (b == null || !b.Ready || !tab.Ready)
        {
            tab?.Resume(); // starts streaming as soon as the tab is up
            RenderShell(now);
            return inp.Back ? Result.Leave : Result.Handled;
        }
        tab.Resume();
        if (tab.Blank && !reopened)
        {
            reopened = true; // stuck on the blank start page: open the app's own page again
            tab.Navigate(app.StartFile != null ? B.WebFile(app.StartFile) + app.Hash : app.Start ?? B.NewTabUrl);
        }
        if (tab.StateVersion != seenVersion) { seenVersion = tab.StateVersion; atTop = atBottom = false; }

        if (Typing || Editing)
        {
            // phone buttons are keyboard keys too, so they wait while typing; Esc or Enter ends it
            if (Typing && now >= focusCheckAt)
            {
                focusCheckAt = now + 0.6f;
                _ = StillTyping();
            }
            // what you type (and the reply that streams in) must show at once, even if the screencast goes quiet
            if (Typing && now >= pokeAt && Environment.TickCount - tab.LastFrameTick > 200)
            {
                pokeAt = now + 0.2f;
                tab.Poke();
            }
            pointer.color = new Color(1, 1, 1, 0.35f);
            RenderShell(now);
            return Result.Handled;
        }
        pointer.color = Color.white;
        // a quiet screencast after typing (a chat reply streaming in) still gets a fresh picture every second
        if (now >= pokeAt && Environment.TickCount - tab.LastFrameTick > 1000)
        {
            pokeAt = now + 1f;
            tab.Poke();
        }
        if (swallow)
        {
            if (inp.BackHeld || inp.SelectHeld) inp.Back = inp.Select = false;
            else swallow = false;
        }

        if (app.Binding != null) Bridge();
        if (inp.Back)
        {
            if (tab.CanBack && !tab.OnNewTab) tab.Back();
            else return Result.Leave;
        }
        else if (inp.Select) Click(now);

        // pointer: arrows (speeding up while held) and the mouse
        int dx = (inp.Right ? 1 : 0) - (inp.Left ? 1 : 0), dy = (inp.Down ? 1 : 0) - (inp.Up ? 1 : 0);
        float dt = Math.Min(Time.unscaledDeltaTime, 0.05f);
        Vector2 move = Vector2.zero;
        if (dx != 0 || dy != 0)
        {
            if (holdStart < 0) holdStart = now;
            float speed = 240 + 760 * Mathf.SmoothStep(0, 1, (now - holdStart) / 0.8f);
            move = new Vector2(dx, dy).normalized * speed * dt;
        }
        else holdStart = -1;
        move += MouseDelta();
        float wheel = MouseWheel();
        if (DebugCmd.Wheel != 0) { wheel += DebugCmd.Wheel; DebugCmd.Wheel = 0; }
        if (wheel != 0 && InPage(at))
        {
            // Unity gives about 1 per notch (older setups 120): one notch scrolls about 120 CSS px, through the same
            // scroll code as edge pushing (a synthetic wheel event can be dropped while the game window is in front)
            float notches = Math.Abs(wheel) >= 20 ? wheel / 120f : wheel;
            if (SwipeMode) { Swipe(notches < 0, now); notches = 0; }
            if (!loggedWheel) { loggedWheel = true; Plugin.Instance.Log.LogInfo($"[chrome] mouse wheel works (raw {wheel})"); }
            if (notches != 0) QueueScroll(at.x, at.y, -notches * 120);
        }

        // the push direction comes from the pointer's real movement, so the mouse scrolls at the edges too
        if (move != Vector2.zero) MovePointer(move, Math.Sign(Mathf.Abs(move.y) > 0.01f ? move.y : 0), now, dt);
        else { edgeStart = -1; stuckSince = -1; }
        if (focusCheckAt > 0 && now >= focusCheckAt)
        {
            focusCheckAt = -1;
            _ = StartTyping();
        }
        RenderShell(now);
        return Result.Handled;
    }

    void MovePointer(Vector2 move, int dy, float now, float dt)
    {
        float top = VY + 6, bottom = VY + VH - 6;
        var next = at + move;
        bool wasInPage = InPage(at);
        // Pushing against the page's top or bottom edge scrolls (whatever box is under the pointer), with its own speed
        // that ramps up. When the page is already at its end for a moment, the pointer goes on into the bars.
        bool pushUp = wasInPage && next.y < top && dy < 0, pushDown = wasInPage && next.y > bottom && dy > 0;
        if ((pushUp || pushDown) && SwipeMode)
        {
            Swipe(pushDown, now); // like swiping the feed: one video per push
            next.y = pushUp ? top : bottom;
        }
        else if (pushUp || pushDown)
        {
            if (edgeStart < 0) edgeStart = now;
            bool atEnd = pushUp ? atTop : atBottom;
            if (atEnd && stuckSince < 0) stuckSince = now;
            if (!atEnd) stuckSince = -1;
            if (!(atEnd && now - stuckSince > 0.3f))
            {
                float speed = 700 + 2600 * Mathf.SmoothStep(0, 1, (now - edgeStart) / 0.9f); // CSS px per second
                QueueScroll(at.x, pushUp ? top : bottom, (pushUp ? -1 : 1) * speed * dt);
                next.y = pushUp ? top : bottom;
            }
        }
        else { edgeStart = -1; stuckSince = -1; }
        next.x = Mathf.Clamp(next.x, 6, L.W - 6);
        next.y = Mathf.Clamp(next.y, 48, L.H - 6);
        at = next;
        Place();
        if (InPage(at) && now - lastHover > 0.05f)
        {
            lastHover = now;
            tab.Hover(Css(at.x, VX), Css(at.y, VY));
        }
    }

    // ------------------------------------------------------------------ FIH Soccer: the page <-> the FIH Soccer mod

    int pushed = -1;
    float nextPush;

    /// The store page asked to open an app (its id); Session opens it.
    public static string OpenRequest;

    static string Downloading()
    {
        foreach (var a in Store.All()) if (Store.StateOf(a.Id) == Store.State.Loading) return a.Id;
        return "";
    }

    /// Takes the page's requests (only from FlippyOS's own page, never a website) and keeps it up to date.
    void Bridge()
    {
        var url = tab.Url ?? "";
        int cut = url.IndexOfAny(new[] { '#', '?' });
        if (cut >= 0) url = url.Substring(0, cut);
        bool ours = app.FileUrl != null
            ? string.Equals(Uri.UnescapeDataString(url), Uri.UnescapeDataString(app.FileUrl), StringComparison.OrdinalIgnoreCase)
            : url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && url.EndsWith("/" + app.StartFile, StringComparison.OrdinalIgnoreCase);
        if (app.ModId != null) { ModBridge(ours); return; }
        while (tab.Calls.TryDequeue(out var raw))
        {
            if (!ours) continue; // a website can never use the bridge
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var r = doc.RootElement;
                string a = r.GetProperty("a").GetString(), id = r.TryGetProperty("id", out var i) ? i.GetString() : null;
                if (app == WebApp.StoreApps || app == WebApp.ManageApps)
                {
                    if (id != null && !Store.SafeId.IsMatch(id)) continue;
                    switch (a)
                    {
                        case "get": if (id != null) Store.Install(id); break;
                        case "open": if (id != null) OpenRequest = id; break;
                        case "remove": if (id != null && Apps.Get(id) is { Authored: true, Mod: false }) Apps.RemoveAuthored(id); break;
                        case "refresh": Store.Refresh(true); break;
                        case "uninstall": if (id != null) Store.Uninstall(id); break;
                    }
                    pushed = -1;
                    continue;
                }
                switch (a)
                {
                    case "host": SoccerLink.Host(); break;
                    case "leave": SoccerLink.Leave(); break;
                    case "start": SoccerLink.Start(); break;
                    case "toggle": SoccerLink.ToggleReady(); break;
                    case "invite": if (id != null) SoccerLink.Invite(id); break;
                    case "join": if (id != null) SoccerLink.Join(id); break;
                    case "team": SoccerLink.SetTeam(r.GetProperty("team").GetInt32() == 1 ? 1 : 0); break;
                }
                pushed = -1; // "ready" and every action: send the page the new state
            }
            catch (Exception e) { Browser.Log("FIH Soccer page: " + e.Message); }
        }
        if (!ours) return;
        bool store = app == WebApp.StoreApps || app == WebApp.ManageApps;
        int rev = store ? Store.Revision * 31 + Apps.AuthoredVersion + (int)(Store.ProgressOf(Downloading()) * 100) : SoccerLink.Revision;
        float now = Time.unscaledTime;
        if (rev == pushed && now < nextPush) return; // friends change without a revision: refresh every 3 s anyway
        pushed = rev;
        nextPush = now + 3f;
        var json = store ? Store.StateJson(app == WebApp.ManageApps) : SoccerLink.StateJson();
        if (json != null) tab.Eval("window.update&&window.update(" + json + ")");
    }

    /// Another mod's app: its page's messages go to the mod, the mod's replies and pushes go to window.update.
    void ModBridge(bool ours)
    {
        var e = ModApps.Find(app.ModId);
        while (tab.Calls.TryDequeue(out var raw))
        {
            if (!ours || e?.OnMessage == null) continue; // only the mod's own page (not a site it links to)
            string reply = null;
            try { reply = e.OnMessage(raw); }
            catch (Exception ex) { Browser.Log($"{app.ModId}: its onMessage failed: {ex.Message}"); }
            if (!string.IsNullOrWhiteSpace(reply)) tab.Eval("window.update&&window.update(" + reply + ")");
        }
        if (e == null) return;
        while (e.Pushes.TryDequeue(out var json))
            if (ours) tab.Eval("window.update&&window.update(" + json + ")");
    }

    float nextSwipe;

    /// TikTok: the next (or previous) video, with the site's own keys.
    void Swipe(bool down, float now)
    {
        if (now < nextSwipe) return;
        nextSwipe = now + 0.55f;
        if (down) tab.Key("ArrowDown", 40); else tab.Key("ArrowUp", 38);
    }

    // One scroll in flight at a time; what piles up meanwhile goes in the next one (no backlog, no lag).
    float pendingScroll, scrollX, scrollY;
    long lastScrollLog;
    bool loggedWheel, reopened;
    int scrolling;
    volatile bool atTop, atBottom;
    float edgeStart = -1, stuckSince = -1;

    void QueueScroll(float x, float y, float cssDy)
    {
        pendingScroll += cssDy;
        scrollX = Css(x, VX);
        scrollY = Css(y, VY);
        if (Interlocked.Exchange(ref scrolling, 1) == 0) _ = RunScroll(tab);
    }

    // Scrolls the first box under the point (from the inside out) that really moves, else the whole page; returns
    // [at top, at bottom, what scrolled, its scroll position]
    const string ScrollJs =
        "(function(x,y,dy){var d=document.scrollingElement||document.documentElement,c=[];" +
        "for(var e=document.elementFromPoint(x,y);e&&e!==document.body&&e!==document.documentElement;e=e.parentElement){" +
        "var o=getComputedStyle(e).overflowY;if((o==='auto'||o==='scroll'||o==='overlay')&&e.scrollHeight>e.clientHeight+1)c.push(e)}c.push(d);" +
        "for(var i=0;i<c.length;i++){var s=c[i],b=s.scrollTop;s.scrollBy({top:dy,behavior:'instant'});" +
        "if(s.scrollTop!==b||i===c.length-1)return [s.scrollTop<=1,s.scrollTop>=s.scrollHeight-s.clientHeight-1,s===d?'page':s.tagName.toLowerCase(),Math.round(s.scrollTop)]}})";

    async Task RunScroll(Browser.Tab t)
    {
        try
        {
            while (Math.Abs(pendingScroll) >= 0.5f)
            {
                float dy = pendingScroll;
                pendingScroll = 0;
                var expr = ScrollJs + "(" + scrollX.ToString("0.#", CultureInfo.InvariantCulture) + "," +
                           scrollY.ToString("0.#", CultureInfo.InvariantCulture) + "," + dy.ToString("0.#", CultureInfo.InvariantCulture) + ")";
                var r = await t.Send("Runtime.evaluate", new { expression = expr, returnByValue = true });
                var v = r.GetProperty("result").GetProperty("value");
                atTop = v[0].GetBoolean();
                atBottom = v[1].GetBoolean();
                // nothing the page script can reach moved (Google's cookie popup lives in another frame / a closed
                // box): send a real mouse wheel at that point, which Chrome routes to whatever is under it
                bool native = v[2].GetString() == "page" && atTop && atBottom;
                if (native) { t.Scroll(scrollX, scrollY, dy); atTop = atBottom = false; }
                if (Environment.TickCount64 - lastScrollLog > 1500) // runs off the main thread: no Unity calls here
                {
                    lastScrollLog = Environment.TickCount64;
                    Browser.Log($"{t.Id}: scroll {dy:0} px -> {v[2].GetString()} at {v[3]} (top {atTop}, bottom {atBottom})");
                }
            }
        }
        catch (Exception e) { Browser.Log("scroll failed: " + e.Message); }
        finally { Interlocked.Exchange(ref scrolling, 0); }
    }

    async Task StillTyping()
    {
        if (!await tab.FocusIsEditable()) Typing = false;
    }

    async Task StartTyping()
    {
        if (await tab.FocusIsEditable()) wantTyping = true;
    }

    bool InPage(Vector2 p) => p.y >= VY && p.y < VY + VH;

    void Click(float now)
    {
        if (!InPage(at))
        {
            if (!app.Shell) return; // the status bar
            if (at.y < VY)
            {
                if (ReloadBtn.Contains(at)) { if (tab.Loading) tab.StopLoading(); else tab.Reload(); }
                else if (Pill.Contains(at)) { Editing = true; typed = ""; Keys.Reset(); }
                return;
            }
            float x = at.x;
            if (Math.Abs(x - 128) < 64) tab.Back();
            else if (Math.Abs(x - 256) < 64) tab.Forward();
            else if (Math.Abs(x - 384) < 64) tab.Navigate(B.NewTabUrl);
            return;
        }
        tab.Click(Css(at.x, VX), Css(at.y, VY));
        // if the tap landed in a text box, typing starts
        focusCheckAt = now + 0.25f;
        atTop = atBottom = false;
    }

    void EditKey(Keys.Press k)
    {
        if (k.Text != null) { typed += k.Text; return; }
        switch (k.Vk)
        {
            case 0x08: if (typed.Length > 0) typed = typed.Substring(0, typed.Length - 1); break;
            case 'A' when k.Ctrl: typed = ""; break;
            case 0x0D:
                var url = Browser.ToUrl(typed);
                if (url != null) tab.Navigate(url);
                EndTyping();
                break;
            case 0x1B: EndTyping(); break;
        }
    }

    /// Leaves typing: the pointer comes back, and the phone's Back/Select (often the same Esc/Enter keys) are ignored
    /// until they're released, so Esc doesn't also leave Chrome and Enter doesn't also click.
    void EndTyping()
    {
        Typing = false;
        Editing = false;
        swallow = true;
    }

    void PageKey(Keys.Press k)
    {
        var b = tab;
        if (k.Text != null) { b.Type(k.Text); return; }
        switch (k.Vk)
        {
            case 0x08: b.Key("Backspace", 8); break;
            case 0x2E: b.Key("Delete", 46); break;
            case 0x0D when app.KeepTyping: b.Key("Enter", 13, text: "\r"); break; // chat: send and keep typing
            case 0x0D: b.Key("Enter", 13, text: "\r"); b.Blur(); EndTyping(); break; // sent: back to the pointer
            case 0x1B: b.Blur(); EndTyping(); break;
            case 0x25: b.Key("ArrowLeft", 37); break;
            case 0x27: b.Key("ArrowRight", 39); break;
            case 0x26: b.Key("ArrowUp", 38); break;
            case 0x28: b.Key("ArrowDown", 40); break;
            case 0x24: b.Key("Home", 36); break;
            case 0x23: b.Key("End", 35); break;
            case 'A' when k.Ctrl: b.Key("a", 65, ctrl: true, command: "selectAll"); break;
        }
    }

    // ------------------------------------------------------------------ pictures

    void Upload()
    {
        var b = B;
        if (b == null) return;
        var f = tab?.Page;
        if (f != null && f.Seq != contentSeq)
        {
            contentSeq = f.Seq;
            tab.BeginRead(f);
            try { contentTex = Fill(contentTex, f); }
            finally { tab.EndRead(); }
            content.texture = contentTex;
            content.uvRect = f.Bgra ? new Rect(0, 1, 1, -1) : new Rect(0, 0, 1, 1); // BGRA frames are top-down
            content.color = Color.white;
        }
        var s = b.Shell;
        if (s != null && s.Seq != shellSeq)
        {
            shellSeq = s.Seq;
            shellTex = Fill(shellTex, s);
            shell.texture = shellTex;
            shell.color = Color.white;
        }
    }

    static Texture2D Fill(Texture2D tex, Browser.Frame f)
    {
        var fmt = f.Bgra ? TextureFormat.BGRA32 : TextureFormat.RGBA32;
        if (tex == null || tex.width != f.W || tex.height != f.H || tex.format != fmt)
        {
            if (tex != null) Object.Destroy(tex);
            return Assets.Upload(f.W, f.H, f.Rgba, fmt);
        }
        var pin = GCHandle.Alloc(f.Rgba, GCHandleType.Pinned);
        try { tex.LoadRawTextureData(pin.AddrOfPinnedObject(), f.Rgba.Length); }
        finally { pin.Free(); }
        tex.Apply(false, false);
        return tex;
    }

    void RenderShell(float now)
    {
        var b = B;
        if (b == null || !app.Shell) return;
        string status = null, detail = null;
        if (b.Failed) { status = "Chrome couldn't start"; detail = b.Error; }
        else if (!b.Ready) status = "Starting Chrome";
        var state = JsonSerializer.Serialize(new
        {
            time = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture),
            url = tab.Url, newtab = tab.OnNewTab, loading = tab.Loading, canBack = tab.CanBack, canForward = tab.CanForward,
            typing = Typing, editing = Editing, typed, status, detail, failed = b.Failed,
        });
        if (state == shellState) return;
        shellState = state;
        if (b.Ready) b.RenderShell(state);
    }

    // ------------------------------------------------------------------ mouse (optional)

    static bool mouseBroken;

    Vector2 MouseDelta()
    {
        if (mouseBroken) return Vector2.zero;
        try
        {
            var m = UnityEngine.InputSystem.Mouse.current;
            if (m == null) return Vector2.zero;
            var d = new Vector2(m.delta.x.ReadValue(), -m.delta.y.ReadValue());
            if (m.leftButton.wasPressedThisFrame) Click(Time.unscaledTime);
            return d * 0.9f;
        }
        catch (Exception e)
        {
            mouseBroken = true;
            Plugin.Instance.Log.LogWarning("Mouse pointer off: " + e.Message);
            return Vector2.zero;
        }
    }

    float MouseWheel()
    {
        if (mouseBroken) return 0;
        try
        {
            var m = UnityEngine.InputSystem.Mouse.current;
            return m == null ? 0 : m.scroll.y.ReadValue();
        }
        catch { mouseBroken = true; return 0; }
    }

    public string Describe()
    {
        var b = B;
        return $"pointer ({at.x:0},{at.y:0}), typing {Typing}, editing {Editing}, top {atTop}, bottom {atBottom}" +
               (b == null ? ", no browser" : $", ready {b.Ready}, failed {b.Failed}, {app.Key} url {tab?.Url}, frame {tab?.Page?.Seq}");
    }

    public void DebugPoint(float x, float y) { at = new Vector2(x, y); Place(); }

    /// The page stops streaming (and pauses media) while its app isn't on screen.
    public void Hide() => tab?.Pause();
}
