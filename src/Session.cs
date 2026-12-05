using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using EHS;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace FlippyOS;

/// What the phone remembers between openings: which app is selected on each page, and the open photo.
public class Nav
{
    public readonly Dictionary<string, string> Focus = new();
    public int Photo;
}

/// One opening of the phone: FlippyOS draws inside the game's own face-screen canvas (no new canvas or camera),
/// hides the native screen's graphics while it runs, and puts them back when it closes.
public class Session
{
    readonly PhoneOsCanvas host;
    readonly Dictionary<int, (Graphic g, bool enabled, bool raycast)> originals = new();
    readonly Layout L;
    readonly Nav nav = Plugin.Nav;
    readonly List<string> stack = new();
    readonly List<View> views = new();
    bool cameraVideo;           // Camera app: VIDEO mode picked
    int seenPhotoCount = -1, recShown = -1, gridFirstRow;
    const int GridCols = 5, GridRows = 3;
    GameObject root;
    RectTransform rect;
    View cur;
    bool disposed;
    int held;
    float nextRepeat, busyUntil;
    string clockShown;

    public Session(PhoneOsCanvas canvas)
    {
        host = canvas;
        try
        {
            L = Assets.Layout;
            var screen = host.firstScreen?.GetComponent<RectTransform>() ?? throw new InvalidOperationException("Native screen RectTransform missing; refusing overlay fallback.");
            var c = screen.GetComponentInParent<Canvas>() ?? throw new InvalidOperationException("Native screen Canvas missing; refusing overlay fallback.");
            var crt = c.GetComponent<RectTransform>() ?? throw new InvalidOperationException("Native world-space Canvas has no RectTransform.");
            root = new GameObject("FlippyOS.FaceScreen");
            rect = root.AddComponent<RectTransform>();
            rect.SetParent(crt, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            rect.localRotation = Quaternion.identity;
            rect.localScale = Vector3.one;
            root.layer = c.gameObject.layer;
            root.AddComponent<LayoutElement>().ignoreLayout = true;
            root.AddComponent<RectMask2D>();
            rect.SetAsLastSibling();
            Guard();
            if (FirstRun.WantsBoot)
            {
                // first start: the phone boots (logo + chime), then the quick guide
                stack.Add("Boot");
                cur = Show("Boot", null);
                bootAt = Time.unscaledTime;
                cur.Anim(bootAt, 1.4f, Vector3.one * 0.9f, Vector3.one, Vector2.zero, Vector2.zero, 1, 1, false);
                BootSound.Play();
            }
            else if (Plugin.ResumeHome)
            {
                // back from the game's own phone (Skins / Game): Home again; a call: straight to it
                Plugin.ResumeHome = false;
                stack.Add("Home");
                string callPage = null;
                if (callPage != null) stack.Add(callPage);
                cur = Show(callPage ?? "Home", null);
                if (!Plugin.ReducedMotion.Value) cur.Anim(Time.unscaledTime, 0.3f, Vector3.one * 1.04f, Vector3.one, Vector2.zero, Vector2.zero, 1, 1, false);
            }
            else
            {
                stack.Add("Lock");
                cur = Show("Lock", null);
                // opaque from the first frame: fading in let Flippy's own face show through for a moment
                if (!Plugin.ReducedMotion.Value) cur.Anim(Time.unscaledTime, 0.3f, Vector3.one * 1.04f, Vector3.one, Vector2.zero, Vector2.zero, 1, 1, false);
            }
            Plugin.Instance.Log.LogInfo($"Screen takeover: {host.name} / {screen.name}; canvas={c.renderMode}; {crt.rect.width}x{crt.rect.height}. FlippyOS {Plugin.Version}.");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public bool Matches(PhoneOsCanvas c) => host != null && c != null && host.Pointer == c.Pointer;

    public bool Alive => host != null && host.isActiveAndEnabled && host.playerPhoneOs != null && host.playerPhoneOs.IsPhoneOsActive;

    /// Keeps the native screen's graphics hidden (the game turns some back on as it updates).
    public void Guard()
    {
        foreach (var g in host.GetComponentsInChildren<Graphic>(true))
        {
            if (g == null || g.transform.IsChildOf(rect)) continue;
            var id = g.GetInstanceID();
            if (!originals.ContainsKey(id)) originals[id] = (g, g.enabled, g.raycastTarget);
            g.enabled = false;
            g.raycastTarget = false;
        }
    }

    static bool Press(InputActionSO a) => a != null && a.InputAction != null && a.InputAction.WasPressedThisFrame();
    static bool Held(InputActionSO a) => a != null && a.InputAction != null && a.InputAction.IsPressed();
    void Consume() => host.playerPhoneOs.InputHandler?.ConsumeButtonsPressedByUI();

    public void Tick()
    {
        Guard();
        var now = Time.unscaledTime;
        Animate(now);
        Gallery.Pump();
        if (bootAt > 0 && cur?.Page.Name == "Boot" && now >= bootAt + 3.6f) EndBoot(now);
        AppTick(now);
        var web = cur?.Web;
        web?.PollKeys(now);
        if (GameManager.IsPauseMenuShown)
        {
            host.lastPauseMenuShownFrame = Time.frameCount;
            return;
        }
        if (Time.frameCount <= host.lastPauseMenuShownFrame + 1) return;

        if (web != null && now >= busyUntil)
        {
            var inp = new Web.PhoneInput
            {
                Back = Press(host.back), Select = Press(host.select), BackHeld = Held(host.back), SelectHeld = Held(host.select),
                Left = Held(host.left), Right = Held(host.right), Up = Held(host.up), Down = Held(host.down),
            };
            if (now < DebugCmd.HoldUntil)
            {
                inp.Left |= DebugCmd.HoldDir == 1; inp.Right |= DebugCmd.HoldDir == 2;
                inp.Up |= DebugCmd.HoldDir == 3; inp.Down |= DebugCmd.HoldDir == 4;
            }
            if (DebugCmd.Click) { DebugCmd.Click = false; inp.Select = true; }
            if (inp.Back || inp.Select || inp.Left || inp.Right || inp.Up || inp.Down || web.Typing || web.Editing) Consume();
            if (web.Tick(now, inp) == Web.Result.Leave && Back(now))
            {
                Plugin.Release();
                host.ExitPhoneOsMode();
                return;
            }
            if (Web.OpenRequest is { } want) { Web.OpenRequest = null; OpenApp(want, now); }
            return;
        }

        if (Press(host.back))
        {
            Consume();
            if (Back(now))
            {
                Plugin.Release();
                host.ExitPhoneOsMode();
                return;
            }
        }
        else if (Press(host.select))
        {
            Consume();
            if (now >= busyUntil) Select(now);
        }
        else
        {
            int dir = Held(host.left) ? 1 : Held(host.right) ? 2 : Held(host.up) ? 3 : Held(host.down) ? 4 : 0;
            bool fresh = Press(host.left) || Press(host.right) || Press(host.up) || Press(host.down);
            if (dir != 0 && (fresh || dir != held || now >= nextRepeat))
            {
                Consume();
                if (now >= busyUntil)
                    Move(dir == 1 ? -1 : dir == 2 ? 1 : 0, dir == 3 ? -1 : dir == 4 ? 1 : 0, now);
                nextRepeat = now + (dir == held && !fresh ? 0.13f : 0.35f);
            }
            held = dir;
        }
        var clock = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (clock != clockShown) { clockShown = clock; foreach (var v in views) v.DrawTexts(); }
    }

    // ---------------------------------------------------------------- test commands (DebugCmd)

    public string Describe()
    {
        var w = cur?.Web;
        return $"page {cur?.Page.Name} (stack {string.Join(">", stack)}), focus {cur?.Focused?.Id}" + (w == null ? "" : "; " + w.Describe());
    }

    public void DebugOpen(string page, float now)
    {
        if (!L.Pages.ContainsKey(page)) return;
        if (cur.Page.Name.StartsWith("Lock")) { stack.Clear(); stack.Add("Home"); Unlock(now); }
        var from = cur.Page.Find(page.ToLowerInvariant())?.R ?? new Rect(L.W / 2 - 56, L.H / 2 - 56, 112, 112);
        stack.Add(page);
        Open(page, from, now + 0.6f);
    }

    public void DebugPoint(float x, float y) => cur?.Web?.DebugPoint(x, y);

    // ---------------------------------------------------------------- navigation

    void Move(int dx, int dy, float now)
    {
        var page = cur.Page;
        int count = Gallery.Items.Count;
        if (page.Name == "PhotoView")
        {
            if (dx != 0 && count > 0)
            {
                nav.Photo = (nav.Photo + dx + count) % count;
                cur.ShowPhoto(now, dx);
            }
            return;
        }
        if (page.Name == "Brightness" && cur.Focused?.Id == "slider" && dx != 0)
        {
            Plugin.Brightness.Value = Math.Clamp(Plugin.Brightness.Value + dx, 1, 10);
            cur.DrawControls();
            return;
        }
        if (page.Name == "Photos" && count > 0)
        {
            int i = Math.Clamp(nav.Photo, 0, count - 1), ni = i;
            if (dx != 0 && (i + dx) / GridCols == i / GridCols && i + dx >= 0) ni = i + dx; // along the row
            if (dy != 0) ni = i + dy * GridCols;
            if (ni < 0 || ni >= count) { if (dy > 0 && i / GridCols < (count - 1) / GridCols) ni = count - 1; else return; }
            nav.Photo = ni;
            int row = ni / GridCols;
            if (row < gridFirstRow || row >= gridFirstRow + GridRows)
            {
                gridFirstRow = row < gridFirstRow ? row : row - GridRows + 1;
                cur.Page = L.Pages["Photos"].With(cur.BuildGrid(Gallery.Items, gridFirstRow));
            }
            nav.Focus["Photos"] = "g" + ni;
            cur.SetFocus(cur.Page.Find("g" + ni), now, true);
            return;
        }
        var from = cur.Focused;
        if (from == null) return;
        float cx = from.R.x + from.R.width / 2, cy = from.R.y + from.R.height / 2;
        Layout.Focus best = null;
        float bestScore = float.MaxValue;
        bool home = page.Name.StartsWith("Home");
        foreach (var f in page.Focus)
        {
            if (f == from) continue;
            float ex = f.R.x + f.R.width / 2 - cx, ey = f.R.y + f.R.height / 2 - cy;
            float primary = ex * dx + ey * dy;
            if (primary <= 4) continue;
            float perp = Math.Abs(dx != 0 ? ey : ex);
            // prefer things that overlap on the other axis (same row / same column)
            bool overlap = dx != 0 ? f.R.yMax > from.R.y && f.R.y < from.R.yMax : f.R.xMax > from.R.x && f.R.x < from.R.xMax;
            // Home: left/right stays in its row, so past the last icon you go to the next page (not down into the dock)
            if (home && dx != 0 && !overlap) continue;
            float score = primary + perp * (overlap ? 0.6f : 2.4f);
            if (score < bestScore) { bestScore = score; best = f; }
        }
        if (best == null)
        {
            // past the Home Screen's edge: the other page
            if (page.Name.StartsWith("Home") && dx != 0 && from.R.y < 470 && (dx > 0 ? homePage == 0 && Apps.Grid.Count > 6 : homePage == 1))
                SwitchHome(dx, now);
            return;
        }
        nav.Focus[page.Name.StartsWith("Home") ? "Home" : page.Name] = best.Id;
        cur.SetFocus(best, now, true);
    }

    void Select(float now)
    {
        if (cur.Page.Name == "PhotoView" && L.Pages.ContainsKey("VideoPlay") && Gallery.Items.Count > 0)
        {
            var item = Gallery.Items[Math.Clamp(nav.Photo, 0, Gallery.Items.Count - 1)];
            if (item.Video)
            {
                videoPath = item.Path;
                stack.Add("VideoPlay");
                Open("VideoPlay", new Rect(L.W / 2 - 48, L.H / 2 - 48, 96, 96), now);
                return;
            }
        }
        var f = cur.Focused;
        if (f == null) return;
        cur.Bump(now);
        switch (f.Act)
        {
            case "shutter": if (TripodLink.TakePhoto()) cur.Flash(now); return;
            case "record": TripodLink.ToggleRecording(); return;
            case "mode-video": cameraVideo = true; return;
            case "mode-photo": cameraVideo = false; return;
            case "get":
            {
                var id = StoreApp;
                var st = Store.StateOf(id);
                if (st == Store.State.Open) { var app = Apps.Get(id); if (app != null) { stack.Add(app.Page); Open(app.Page, f.R, now); } }
                else if (st == Store.State.Get || st == Store.State.Error) { Store.Install(id); cur.DrawControls(); }
                return;
            }
            case "airplane":
                Plugin.Airplane.Value = !Plugin.Airplane.Value;
                if (cur.Page.Name == "Offline" && !Plugin.Airplane.Value) Reopen(now); // back into the app
                else { cur.DrawControls(); cur.DrawTexts(); }
                return;
            case "motion": Plugin.ReducedMotion.Value = !Plugin.ReducedMotion.Value; cur.DrawControls(); return;
            case "cleardata": Browser.Instance?.ClearData(); clearedAt = now; cur.DrawTexts(); return;
            case "guidedone":
                FirstRun.Finish();
                Plugin.Release();
                host.ExitPhoneOsMode();
                return;
            case "avatar-pc": Avatar.PickFromPc(); return;
            case "avatar-reset": Avatar.Reset(); return;
            case "avatar-photos":
                stack.Add("Photos");
                Open("Photos", f.R, now);
                pickAvatar = true; // after Open: showing a page clears it
                return;
        }
        if (f.Act != null && f.Act.StartsWith("wall-"))
        {
            Plugin.Wallpaper.Value = f.Act.Substring(5);
            cur.DrawControls();
            return;
        }
        switch (f.Act)
        {
            case "native-skins":
            case "native-game":
                Native(f.Act == "native-skins");
                return;
            case "tripod":
                // placing the tripod needs the game's own view: close the phone, then start Tripod Cam's placing
                Plugin.PlaceTripodAt = now + 0.35f;
                Plugin.Release();
                host.ExitPhoneOsMode();
                return;
        }
        if (string.IsNullOrEmpty(f.Go) || !L.Pages.ContainsKey(f.Go)) return;
        if (f.Go == "AuthorApp") authorApp = f.Id.StartsWith("u:") ? f.Id.Substring(2) : f.Id;
        if (f.Go == "PhotoView" && pickAvatar)
        {
            // Photos was opened from Profile: this photo becomes the account picture
            if (f.Arg >= 0 && f.Arg < Gallery.Items.Count && !Gallery.Items[f.Arg].Video) { Avatar.Use(Gallery.Items[f.Arg].Path); Back(now); }
            return;
        }
        if (f.Go == "PhotoView") nav.Photo = Math.Clamp(f.Arg, 0, Math.Max(0, Gallery.Items.Count - 1));
        var fromPage = cur.Page.Name;
        if (fromPage.StartsWith("Lock") && f.Go == "Home")
        {
            stack.Clear();
            stack.Add("Home");
            Unlock(now);
            return;
        }
        stack.Add(f.Go);
        Open(f.Go, f.R, now);
    }

    /// Skins and Game: FlippyOS steps aside and the game's own phone takes over until the phone closes
    /// (the same hand-over as the game's own customization and minigame entrances, see Patches.NativeEntrances).
    void Native(bool skins)
    {
        var h = host;
        Plugin.Release();
        Plugin.NativeFlow = h;
        try
        {
            // the game's main menu first, so Back from Skins lands in the original phone menu
            if (h.screenStack == null || h.screenStack.Count == 0) h.OpenScreen(h.firstScreen);
            if (skins)
            {
                var item = h.customizationMainMenuItem; // press the game's own menu item, exactly like its menu does
                if (item != null) { h.PreselectMainMenuItem(item); item.ClickItem(h); }
                else h.OpenCustomizationScreen();
            }
            // Back below this depth comes back to FlippyOS's Home instead of closing the phone (Patches.NativeBack)
            Plugin.NativeDepth = Math.Max(skins ? 2 : 1, h.screenStack?.Count ?? 1);
            Plugin.Instance.Log.LogInfo(skins ? "Skins: the game's customization screen" : "Game: the game's own phone menu");
        }
        catch (Exception e) { Plugin.Instance.Log.LogWarning("Couldn't open the game's own phone: " + e.Message); }
    }

    /// Opens an installed app by id (from the App Store's Apps page).
    void OpenApp(string id, float now)
    {
        var app = Apps.Get(id);
        if (app == null || Store.StateOf(id) != Store.State.Open || !L.Pages.ContainsKey(app.Page)) return;
        if (app.Authored) authorApp = id;
        stack.Add(app.Page);
        Open(app.Page, new Rect(L.W / 2 - 56, L.H / 2 - 56, 112, 112), now);
    }

    float bootAt = -1;

    /// After the boot logo: the first guide page fades in over it.
    void EndBoot(float now)
    {
        bootAt = -1;
        stack.Clear();
        stack.Add("Guide1");
        var old = cur;
        cur = Show("Guide1", null);
        cur.Anim(now, 0.6f, Vector3.one * 1.04f, Vector3.one, Vector2.zero, Vector2.zero, 0, 1, false);
        old.Anim(now, 0.6f, Vector3.one, Vector3.one, Vector2.zero, Vector2.zero, 1, 1, true);
        busyUntil = now + 0.5f;
    }

    /// Slides to the other Home Screen page.
    void SwitchHome(int dx, float now)
    {
        homePage = dx > 0 ? 1 : 0;
        var old = cur;
        nav.Focus.Remove("Home");
        cur = Show("Home", null);
        if (Plugin.ReducedMotion.Value) { Kill(old); return; }
        float w = rect.rect.width;
        cur.Anim(now, 0.35f, Vector3.one, Vector3.one, new Vector2(w * dx, 0), Vector2.zero, 1, 1, false);
        old.Anim(now, 0.35f, Vector3.one, Vector3.one, Vector2.zero, new Vector2(-w * dx, 0), 1, 1, true);
        busyUntil = now + 0.3f;
    }

    /// Back: one page back with the closing animation; true when there is nothing left (close the phone).
    bool Back(float now)
    {
        if (now < busyUntil) return false;
        if (stack.Count <= 1) return true;
        stack.RemoveAt(stack.Count - 1);
        var target = stack[stack.Count - 1];
        var closing = cur;
        var next = Show(target, closing.Root);
        var into = next.Focused?.R ?? new Rect(L.W / 2 - 50, L.H / 2 - 50, 100, 100);
        cur = next;
        if (Plugin.ReducedMotion.Value) { Kill(closing); return false; }
        next.Anim(now, 0.42f, Vector3.one * 0.94f, Vector3.one, Vector2.zero, Vector2.zero, 1, 1, false);
        float s = into.width / L.W;
        closing.Anim(now, 0.42f, Vector3.one, Vector3.one * s, Vector2.zero, Center(into), 1, 0, true, fadeLate: true);
        busyUntil = now + 0.3f;
        return false;
    }

    void Open(string page, Rect from, float now)
    {
        var old = cur;
        cur = Show(page, null);
        if (Plugin.ReducedMotion.Value) { Kill(old); return; }
        float s = from.width / L.W;
        cur.Anim(now, 0.44f, Vector3.one * s, Vector3.one, Center(from), Vector2.zero, 0, 1, false, fadeEarly: true);
        old.Anim(now, 0.44f, Vector3.one, Vector3.one * 0.94f, Vector2.zero, Vector2.zero, 1, 1, true);
        busyUntil = now + 0.3f;
    }

    void Unlock(float now)
    {
        var lockView = cur;
        cur = Show("Home", lockView.Root);
        if (Plugin.ReducedMotion.Value) { Kill(lockView); return; }
        // Home sits under the lock screen and is opaque at once, so nothing (Flippy's face) shows through mid-slide
        cur.Anim(now, 0.5f, Vector3.one * 1.1f, Vector3.one, Vector2.zero, Vector2.zero, 1, 1, false);
        lockView.Anim(now, 0.42f, Vector3.one, Vector3.one, Vector2.zero, new Vector2(0, rect.rect.height), 1, 0, true);
        busyUntil = now + 0.3f;
    }

    /// The canvas-space offset of a design rect's centre from the screen centre.
    Vector2 Center(Rect r)
    {
        var size = rect.rect.size;
        return new Vector2(((r.x + r.width / 2) / L.W - 0.5f) * size.x, (0.5f - (r.y + r.height / 2) / L.H) * size.y);
    }

    View Show(string page, RectTransform below)
    {
        page = Variant(page);
        pickAvatar = false;
        var p = L.Pages[page];
        var v = new View(this, p);
        if (below != null) v.Root.SetSiblingIndex(below.GetSiblingIndex());
        views.Add(v);
        Layout.Focus start = null;
        if (page == "Photos")
        {
            nav.Photo = Math.Clamp(nav.Photo, 0, Gallery.Items.Count - 1);
            int row = nav.Photo / GridCols;
            if (row < gridFirstRow || row >= gridFirstRow + GridRows) gridFirstRow = Math.Max(0, row - GridRows + 1);
            v.Page = p.With(v.BuildGrid(Gallery.Items, gridFirstRow));
            start = v.Page.Find("g" + nav.Photo);
        }
        else if (page.StartsWith("Home"))
        {
            v.Page = p.With(v.BuildHome(homePage));
            if (nav.Focus.TryGetValue("Home", out var hid)) start = v.Page.Find(hid);
        }
        else if (nav.Focus.TryGetValue(page, out var id)) start = p.Find(id);
        v.SetFocus(start ?? v.Page.Start, Time.unscaledTime, false);
        v.DrawTexts();
        v.DrawControls();
        if (page == "PhotoView") v.ShowPhoto(Time.unscaledTime, 0);
        return v;
    }

    // ---------------------------------------------------------------- Camera (Tripod Cam) and Photos

    static bool IsCamera(string page) => page.StartsWith("Camera");

    /// The screen to show for a page, following what's installed: Camera comes from the App Store (Tripod Cam).
    string Variant(string page)
    {
        if (Plugin.Airplane.Value && page is "Chrome" or "YouTube" or "TikTok" or "AppStore" or "AppPage" or "GeminiPage"
                or "ChatGPT" or "Gemini" or "StoreAll") return "Offline";
        if (Plugin.Airplane.Value && page == "AuthorApp" && Apps.Get(authorApp)?.Mod != true) return "Offline"; // mods' apps are local
        switch (page)
        {
            case "Lock": return Wall("Lock");
            case "Home": return Wall(homePage == 0 ? "Home" : "Home2");
            case "Camera": return CameraPage();
            case "Photos":
                if (!TripodLink.Installed) return "PhotosNeedsCamera";
                return Gallery.Scan(true).Count == 0 ? "PhotosEmpty" : "Photos";
            case "FIHSoccer": return "SoccerGet"; // FIH Soccer compatibility: coming soon
            case "AppStore": case "AppPage": case "GeminiPage": case "StoreAll": case "ManageApps": Store.Refresh(); return page;
        }
        return page;
    }

    /// The wallpaper's version of the Lock / Home screens.
    string Wall(string page)
    {
        var w = Plugin.Wallpaper.Value;
        return w != "ocean" && L.Pages.ContainsKey(page + "@" + w) ? page + "@" + w : page;
    }

    /// The app an App Store page is about.
    static string StoreAppOf(string page) => page switch { "GeminiPage" => "gemini", _ => "camera" };
    string StoreApp => cur != null ? StoreAppOf(cur.Page.Name) : "camera";
    int homePage;
    string authorApp;           // the author's web app the AuthorApp page shows
    string videoPath;           // the video the VideoPlay page plays
    int homeIconsSeen, homeAppsSeen;
    string homeDlSeen = "";
    bool pickAvatar;            // Photos was opened from Profile to choose the account picture
    int avatarSeen = -1;

    string storeShown;
    float clearedAt = -10, infoAt;
    RawImage dim;

    /// Shows the current page again (after Airplane Mode is turned off on the Offline screen).
    void Reopen(float now)
    {
        var old = cur;
        cur = Show(stack[stack.Count - 1], null);
        if (Plugin.ReducedMotion.Value) { Kill(old); return; }
        cur.Anim(now, 0.3f, Vector3.one * 1.03f, Vector3.one, Vector2.zero, Vector2.zero, 0, 1, false);
        old.Anim(now, 0.3f, Vector3.one, Vector3.one, Vector2.zero, Vector2.zero, 1, 1, true);
    }

    /// Display & Brightness: a black veil over the whole screen.
    void UpdateDim()
    {
        if (dim == null)
        {
            var go = new GameObject("Brightness") { layer = root.layer };
            var rt = go.AddComponent<RectTransform>();
            rt.SetParent(rect, false);
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one; rt.offsetMin = rt.offsetMax = Vector2.zero;
            dim = go.AddComponent<RawImage>();
            dim.raycastTarget = false;
            dim.texture = Assets.White;
        }
        dim.color = new Color(0, 0, 0, (10 - Plugin.Brightness.Value) * 0.06f);
        dim.transform.SetAsLastSibling();
    }

    /// Which Camera screen fits Tripod Cam's state right now.
    string CameraPage()
    {
        if (!TripodLink.Installed) return "CameraNeedsTripod";
        if (!TripodLink.InLevel || !TripodLink.Planted) return "CameraNoTripod";
        if (TripodLink.Recording) return "CameraRec";
        return cameraVideo ? "CameraVideo" : "Camera";
    }

    /// Live text the pages ask for besides the clock.
    /// The keyboard keys a phone button is bound to (from the game's own bindings), e.g. "W, A, S, D".
    static string KeyNames(params InputActionSO[] actions)
    {
        try
        {
            var firsts = new List<string>();
            foreach (var so in actions)
            {
                var act = so?.InputAction;
                if (act == null) continue;
                var all = UnityEngine.InputSystem.InputActionRebindingExtensions.GetBindingDisplayString(act, (UnityEngine.InputSystem.InputBinding.DisplayStringOptions)0, null) ?? "";
                foreach (var part in all.Split('|'))
                {
                    var k = part.Trim();
                    if (k.Length == 0 || k.Contains("Stick") || k.Contains("Pad") || k.Contains("Button") || k.Contains("Trigger") || k.Contains("Shoulder")) continue;
                    firsts.Add(k.Replace(" Arrow", ""));
                    break;
                }
            }
            if (firsts.Count == 0) return null;
            var s = string.Join(", ", firsts);
            return s.Length > 28 ? s.Substring(0, 28) : s;
        }
        catch { return null; }
    }

    public string Text(string kind)
    {
        switch (kind)
        {
            case "count":
                int n = Gallery.Items.Count;
                int photos = 0;
                foreach (var i in Gallery.Items) if (!i.Video) photos++;
                int videos = n - photos;
                return (photos > 0 ? $"{photos} photo{(photos == 1 ? "" : "s")}" : "") + (photos > 0 && videos > 0 ? ", " : "") +
                       (videos > 0 ? $"{videos} video{(videos == 1 ? "" : "s")}" : "");
            case "wifi": return Plugin.Airplane.Value ? "Off" : SysInfo.Wifi;
            case "key-move": return KeyNames(host.up, host.left, host.down, host.right) ?? "Arrow keys";
            case "key-select": return KeyNames(host.select) ?? "Enter";
            case "key-back": return KeyNames(host.back) ?? "Escape";
            case "wallname": return char.ToUpperInvariant(Plugin.Wallpaper.Value[0]) + Plugin.Wallpaper.Value[1..];
            case "cleared": return Time.unscaledTime - clearedAt < 4f ? "Cleared" : "";
            case "about-name": return "Fabuleo's Flippy";
            case "avatarnote": return Avatar.Note;
            case "about-os": return "FlippyOS " + Plugin.Version;
            case "about-camera": return TripodLink.Installed ? "Camera (Tripod Cam)" : "Not installed";
            case "about-web": return Browser.Instance?.Ready == true ? "Chrome " + Browser.Instance.ChromeVersion : Browser.FindChrome() != null ? "Chrome (starts with an app)" : "No browser found";
            case "about-photos": { int c = 0; foreach (var i in Gallery.Scan()) if (!i.Video) c++; return c.ToString(); }
            case "about-videos": { int c = 0; foreach (var i in Gallery.Scan()) if (i.Video) c++; return c.ToString(); }
            case "about-storage":
            {
                long bytes = 0;
                foreach (var i in Gallery.Scan()) { try { bytes += new System.IO.FileInfo(i.Path).Length; } catch { } }
                return bytes >= 1L << 30 ? $"{bytes / 1073741824.0:0.0} GB" : $"{bytes / 1048576.0:0.0} MB";
            }
            case "appver": return Store.VersionText(StoreApp);
            case "appsize": return Store.SizeText(StoreApp);
            case "progress": return $"Downloading {(int)(Store.ProgressOf(StoreApp) * 100)}%";
            case "none": return "";
            case "rectime":
                var t = TimeSpan.FromSeconds(TripodLink.RecordingSeconds);
                return $"{(int)t.TotalMinutes:00}:{t.Seconds:00}";
        }
        return "";
    }

    void AppTick(float now)
    {
        UpdateDim();
        var v = cur;
        if (v == null) return;
        var name = v.Page.Name;
        ModApps.OpenId = name == "AuthorApp" && Apps.Get(authorApp)?.Mod == true ? authorApp : null;
        if ((name == "Settings" || name == "About") && now >= infoAt) { infoAt = now + 1f; v.DrawTexts(); } // Wi-Fi
        if (Avatar.Version != avatarSeen && v.Page.Slots.Exists(x => x.Id == "avatar"))
        {
            avatarSeen = Avatar.Version;
            v.DrawControls();
            v.DrawTexts();
        }
        if (IsCamera(name))
        {
            var want = CameraPage();
            if (want != name) v.SwapPage(L.Pages[want], now);
            if (v.Page.Photo != null) v.SetLive(TripodLink.LiveView());
            if (v.Page.Thumb != null)
            {
                int pc = TripodLink.PhotoCount;
                bool fresh = pc != seenPhotoCount;
                seenPhotoCount = pc;
                var items = Gallery.Scan(fresh);
                v.SetThumb(items.Count > 0 ? Gallery.Thumb(items[0]) : null);
            }
            if (v.Page.Name == "CameraRec")
            {
                int sec = (int)TripodLink.RecordingSeconds;
                if (sec != recShown) { recShown = sec; v.DrawTexts(); }
            }
        }
        else if (name is "AppStore" or "AppPage" or "GeminiPage")
        {
            var sig = $"{Store.StateOf("camera")}{Store.StateOf("gemini")}{(int)(Store.ProgressOf(StoreApp) * 100)}" +
                      Store.VersionText(StoreApp) + Store.SizeText(StoreApp);
            if (sig != storeShown) { storeShown = sig; v.DrawControls(); v.DrawTexts(); }
        }
        else if (name.StartsWith("Home") && (AuthorIcons.Version != homeIconsSeen || Apps.AuthoredVersion != homeAppsSeen || Store.DownloadSig() != homeDlSeen))
        {
            homeDlSeen = Store.DownloadSig();
            // an author's icon finished loading (or an app was added): draw the Home Screen again, same selection
            homeIconsSeen = AuthorIcons.Version;
            homeAppsSeen = Apps.AuthoredVersion;
            var keep = v.Focused?.Id;
            v.Page = L.Pages[name].With(v.BuildHome(homePage));
            v.SetFocus((keep != null ? v.Page.Find(keep) : null) ?? v.Page.Start, now, false);
        }
        else if (name == "Photos") v.FillGrid();
        else if (name == "PhotoView") v.RefreshPhoto();
    }

    void Kill(View v)
    {
        views.Remove(v);
        v.Destroy();
    }

    void Animate(float now)
    {
        for (int i = views.Count - 1; i >= 0; i--)
        {
            var v = views[i];
            if (v.Step(now) && v.DestroyAtEnd) Kill(v);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        ModApps.OpenId = null;
        foreach (var v in views) v.Destroy();
        views.Clear();
        if (root != null)
        {
            root.SetActive(false);
            Object.Destroy(root);
        }
        foreach (var (g, enabled, raycast) in originals.Values)
        {
            if (g == null) continue;
            g.enabled = enabled;
            g.raycastTarget = raycast;
        }
        originals.Clear();
    }

    // ---------------------------------------------------------------- one page on screen

    class View
    {
        readonly Session s;
        public Layout.Page Page;
        RawImage pageImage, thumb, badge;
        readonly List<(Gallery.Item Item, RawImage Img, bool Filled)> cells = new();
        readonly List<GameObject> gridNodes = new();
        Gallery.Item shown;
        public readonly RectTransform Root;
        readonly CanvasGroup group;
        readonly RectTransform textLayer;
        RawImage ring, oldRing, photo, flash;
        public Layout.Focus Focused;
        public Web Web;
        float ringT0 = -10, oldRingT0, bumpT0 = -10, flashT0 = -10, photoT0 = -10;
        int photoDir;
        // page transform animation
        float t0 = -10, dur = 1, a0 = 1, a1 = 1;
        Vector3 s0 = Vector3.one, s1 = Vector3.one;
        Vector2 p0, p1;
        bool fadeEarly, fadeLate;
        public bool DestroyAtEnd;

        public View(Session session, Layout.Page page)
        {
            s = session;
            Page = page;
            Root = Node(s.rect, "Page." + page.Name);
            group = Root.gameObject.AddComponent<CanvasGroup>();
            group.blocksRaycasts = false;
            group.interactable = false;
            pageImage = Image(Root);
            pageImage.texture = Assets.Texture("pages/" + page.Name + ".jpg");
            textLayer = Node(Root, "Text");
            var webApp = page.Name == "AuthorApp" ? WebApp.ForAuthor(s.authorApp) : page.Name == "VideoPlay" ? WebApp.ForVideo(s.videoPath) : WebApp.For(page.Name);
            if (webApp != null) Web = new Web(Root, s.L, webApp);
        }

        RectTransform Node(RectTransform parent, string name)
        {
            var go = new GameObject(name) { layer = parent.gameObject.layer };
            var rt = go.AddComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.offsetMin = rt.offsetMax = Vector2.zero;
            rt.localScale = Vector3.one;
            return rt;
        }

        RectTransform Node(RectTransform parent, string name, Rect r)
        {
            var rt = Node(parent, name);
            Place(rt, r);
            return rt;
        }

        void Place(RectTransform rt, Rect r)
        {
            float W = s.L.W, H = s.L.H;
            rt.anchorMin = new Vector2(r.x / W, 1 - (r.y + r.height) / H);
            rt.anchorMax = new Vector2((r.x + r.width) / W, 1 - r.y / H);
            rt.offsetMin = rt.offsetMax = Vector2.zero;
        }

        static RawImage Image(RectTransform rt)
        {
            var img = rt.gameObject.AddComponent<RawImage>();
            img.raycastTarget = false;
            return img;
        }

        public void Anim(float now, float duration, Vector3 fromScale, Vector3 toScale, Vector2 fromPos, Vector2 toPos, float fromAlpha, float toAlpha,
            bool destroy, bool fadeEarly = false, bool fadeLate = false)
        {
            t0 = now; dur = duration; s0 = fromScale; s1 = toScale; p0 = fromPos; p1 = toPos; a0 = fromAlpha; a1 = toAlpha;
            DestroyAtEnd = destroy; this.fadeEarly = fadeEarly; this.fadeLate = fadeLate;
            Step(now);
        }

        static float EaseOut(float t) { t = Math.Clamp(t, 0, 1); return 1 - MathF.Pow(1 - t, 4); }
        static float Smooth(float t) { t = Math.Clamp(t, 0, 1); return t * t * (3 - 2 * t); }

        /// Advances the animations; true when the page's own move is finished.
        public bool Step(float now)
        {
            float t = (now - t0) / dur;
            float e = EaseOut(t);
            Root.localScale = Vector3.LerpUnclamped(s0, s1, e);
            Root.anchoredPosition = Vector2.LerpUnclamped(p0, p1, e);
            float at = fadeEarly ? Smooth(t * 2.6f) : fadeLate ? Smooth((t - 0.35f) / 0.6f) : Smooth(t);
            group.alpha = Mathf.Lerp(a0, a1, at);

            if (ring != null)
            {
                float rt = (now - ringT0) / 0.22f;
                float bump = (now - bumpT0) / 0.25f;
                float sc = 1.07f - 0.07f * EaseOut(rt);
                if (bump < 1) sc *= 0.93f + 0.07f * EaseOut(bump);
                ring.rectTransform.localScale = Vector3.one * sc;
                float pulse = 0.86f + 0.14f * (0.5f + 0.5f * MathF.Sin(now * 3.2f));
                ring.color = new Color(1, 1, 1, Smooth(rt) * pulse);
            }
            if (oldRing != null)
            {
                float ot = (now - oldRingT0) / 0.16f;
                oldRing.color = new Color(1, 1, 1, 1 - Smooth(ot));
                if (ot >= 1) { Object.Destroy(oldRing.gameObject); oldRing = null; }
            }
            if (photo != null)
            {
                float pt = (now - photoT0) / 0.25f;
                var tint = photoTint;
                tint.a = 0.25f + 0.75f * Smooth(pt);
                photo.color = tint;
                photo.rectTransform.anchoredPosition = new Vector2(photoDir * 18 * (1 - EaseOut(pt)), 0);
            }
            if (flash != null)
            {
                float ft = (now - flashT0) / 0.45f;
                flash.color = new Color(1, 1, 1, 1 - Smooth(ft));
                if (ft >= 1) { Object.Destroy(flash.gameObject); flash = null; }
            }
            return t >= 1;
        }

        public void SetFocus(Layout.Focus f, float now, bool animate)
        {
            if (Web != null) return; // Chrome has its own pointer
            if (f == Focused && ring != null) return;
            Focused = f;
            if (oldRing != null) Object.Destroy(oldRing.gameObject);
            oldRing = ring;
            oldRingT0 = now;
            ring = null;
            if (f == null) return;
            const int pad = 16;
            float m = Page.Light ? 5 : 7;
            int w = (int)Math.Round(f.R.width + m * 2), h = (int)Math.Round(f.R.height + m * 2);
            var r = new Rect(f.R.x - m - pad, f.R.y - m - pad, w + pad * 2, h + pad * 2);
            var rt = Node(Root, "Focus." + f.Id, r);
            rt.SetSiblingIndex(textLayer.GetSiblingIndex());
            ring = Image(rt);
            ring.texture = Assets.Ring(w, h, f.Radius + m, Page.Light, pad);
            ringT0 = animate ? now : now - 1;
            Step(now);
        }

        public void Bump(float now) => bumpT0 = now;

        public void Flash(float now)
        {
            if (flash != null) Object.Destroy(flash.gameObject);
            var rt = Node(Root, "Flash");
            flash = Image(rt);
            flash.texture = Assets.White;
            flashT0 = now;
            Step(now);
        }

        /// The viewer's picture: the gallery item at nav.Photo (a photo, or a video's thumbnail with a play badge).
        public void ShowPhoto(float now, int dir)
        {
            if (Page.Photo == null) return;
            var items = Gallery.Items;
            if (items.Count == 0) return;
            if (photo == null)
            {
                var rt = Node(Root, "Photo", Page.Photo.Value);
                rt.SetSiblingIndex(0); // under the text, the selection ring and badges
                photo = Image(rt);
            }
            shown = items[Math.Clamp(s.nav.Photo, 0, items.Count - 1)];
            photo.texture = Assets.White;
            photoTint = Dark;
            needsPicture = true;
            photoDir = dir;
            photoT0 = dir == 0 ? now - 1 : now;
            if (badge != null) { Object.Destroy(badge.gameObject); badge = null; }
            if (shown.Video)
            {
                var r = Page.Photo.Value;
                var brt = Node(Root, "Play", new Rect(r.center.x - 48, r.center.y - 48, 96, 96));
                badge = Image(brt);
                badge.texture = Assets.PlayBadge;
            }
            RefreshPhoto();
            Step(now);
        }

        /// Puts the picture in once it has loaded (a thumbnail stands in meanwhile), cropped to fill the frame.
        public void RefreshPhoto()
        {
            if (photo == null || shown == null || !needsPicture) return;
            var full = Gallery.Full(shown);
            var tex = full ?? Gallery.Thumb(shown);
            if (tex == null) { photo.texture = Assets.White; photoTint = Dark; return; }
            photo.texture = tex;
            photoTint = Color.white;
            photo.uvRect = Cover(tex.width, tex.height, Page.Photo.Value);
            if (full != null) needsPicture = false;
        }

        bool needsPicture;
        Color photoTint = Color.white;
        static readonly Color Dark = new(0.07f, 0.07f, 0.08f, 1);

        static Rect Cover(float tw, float th, Rect slot)
        {
            float ta = tw / th, sa = slot.width / slot.height;
            if (ta > sa) { float w = sa / ta; return new Rect((1 - w) / 2, 0, w, 1); }
            float h = ta / sa;
            return new Rect(0, (1 - h) / 2, 1, h);
        }

        readonly List<GameObject> controls = new();

        /// Switches, the selected wallpaper's check and the brightness slider, drawn from the current settings.
        /// A picture from the sprites the art pipeline exported (app icons, store buttons), with its top-left at (x, y).
        RectTransform Sprite(string name, float x, float y, List<GameObject> into)
        {
            if (!s.L.Sprites.TryGetValue(name, out var size)) return null;
            var rt = Node(Root, name, new Rect(x, y, size.x, size.y));
            rt.SetSiblingIndex(textLayer.GetSiblingIndex());
            Image(rt).texture = Assets.Texture("sprites/" + name + ".png");
            into.Add(rt.gameObject);
            return rt;
        }

        /// An author's app on the Home Screen: its icon (grey while it loads) and its name.
        void LoadingTile(float progress, Vector2 at)
        {
            var rt = Node(Root, "loading", new Rect(at.x + 10, at.y, 112, 112));
            rt.SetSiblingIndex(textLayer.GetSiblingIndex());
            Image(rt).texture = Assets.Shape(112, 112, 26, new Color32(255, 255, 255, 70));
            gridNodes.Add(rt.gameObject);
            var ring = Node(Root, "loading.ring", new Rect(at.x + 10 + 28, at.y + 28, 56, 56));
            ring.SetSiblingIndex(textLayer.GetSiblingIndex());
            Image(ring).texture = Assets.Progress(56, progress);
            gridNodes.Add(ring.gameObject);
            Label("applabel", "Loading...", new Rect(at.x, at.y + 120, 132, 20), "center", gridNodes);
        }

        void AuthorTile(Apps.App app, Vector2 at)
        {
            var rt = Node(Root, "u." + app.Id, new Rect(at.x + 10, at.y, 112, 112));
            rt.SetSiblingIndex(textLayer.GetSiblingIndex());
            Image(rt).texture = AuthorIcons.Get(app.Id) ?? Assets.Shape(112, 112, 26, new Color32(255, 255, 255, 70));
            gridNodes.Add(rt.gameObject);
            Label("applabel", app.Name, new Rect(at.x, at.y + 120, 132, 20), "center", gridNodes);
        }

        // Home Screen slots (an app's left/top, like the .app boxes in screens.html)
        static readonly Vector2[] Page1 = { new(402, 64), new(570, 64), new(66, 228), new(234, 228), new(402, 228), new(570, 228) };
        static readonly Vector2[] Page2 = { new(66, 64), new(234, 64), new(402, 64), new(570, 64), new(66, 228), new(234, 228), new(402, 228), new(570, 228) };
        static readonly float[] DockX = { 76, 244, 412, 580 };

        /// The Home Screen's apps for page 0 or 1 (and the dock), placed live; returns everything selectable.
        public List<Layout.Focus> BuildHome(int page)
        {
            foreach (var g in gridNodes) if (g != null) Object.Destroy(g);
            gridNodes.Clear();
            var focus = new List<Layout.Focus>(Page.Focus); // the photo widget on page 1
            var grid = Apps.Grid;
            var slots = page == 0 ? Page1 : Page2;
            int first = page == 0 ? 0 : Page1.Length;
            for (int i = 0; i < slots.Length && first + i < grid.Count; i++)
            {
                var app = grid[first + i];
                var at = slots[i];
                if (app.Authored) AuthorTile(app, at);
                else if (Sprite("app-" + app.Id, at.x - 10, at.y - 10, gridNodes) == null) continue;
                focus.Add(new Layout.Focus { Id = app.Authored ? "u:" + app.Id : app.Id, Go = app.Page, Act = app.Act ?? "", Arg = -1, R = new Rect(at.x + 10, at.y, 112, 112), Radius = 26 });
            }
            // apps being downloaded from the App Store: a grey tile with a progress ring, like a phone does
            var downloads = Store.Downloads().Where(d => !grid.Any(g => g.Id == d.Id)).ToList();
            for (int k = 0; k < downloads.Count; k++)
            {
                int at = grid.Count + k - first;
                if (at < 0 || at >= slots.Length) continue;
                LoadingTile(downloads[k].Progress, slots[at]);
            }
            var dock = Apps.DockApps;
            for (int i = 0; i < dock.Count && i < DockX.Length; i++)
            {
                if (Sprite("dock-" + dock[i].Id, DockX[i], 490, gridNodes) == null) continue;
                focus.Add(new Layout.Focus { Id = dock[i].Id, Go = dock[i].Page, Act = "", Arg = -1, R = new Rect(DockX[i] + 10, 500, 112, 112), Radius = 26 });
            }
            // page dots
            int pages = grid.Count + downloads.Count > Page1.Length ? 2 : 1;
            for (int d = 0; d < pages; d++)
            {
                var rt = Node(Root, "Dot", new Rect(384 - pages * 8 + d * 16, 441, 9, 9));
                rt.SetSiblingIndex(textLayer.GetSiblingIndex());
                Image(rt).texture = Assets.Shape(9, 9, 4.5f, d == page ? new Color32(255, 255, 255, 255) : new Color32(255, 255, 255, 110));
                gridNodes.Add(rt.gameObject);
            }
            return focus;
        }

        public void DrawControls()
        {
            foreach (var g in controls) if (g != null) Object.Destroy(g);
            controls.Clear();
            foreach (var (id, r) in Page.Slots) DrawSlot(id, r);
            foreach (var (id, r) in Page.Toggles)
            {
                bool on = id switch { "airplane" => Plugin.Airplane.Value, "motion" => Plugin.ReducedMotion.Value, _ => false };
                var rt = Node(Root, "Toggle." + id, r);
                rt.SetSiblingIndex(textLayer.GetSiblingIndex());
                Image(rt).texture = Assets.Toggle(on);
                controls.Add(rt.gameObject);
            }
            foreach (var (id, r) in Page.Marks)
            {
                Texture2D tex = null;
                if (id == "wall-" + Plugin.Wallpaper.Value) tex = Assets.Check;
                if (tex == null) continue;
                var rt = Node(Root, "Mark." + id, r);
                Image(rt).texture = tex;
                controls.Add(rt.gameObject);
            }
            if (Page.Slider is Rect sr)
            {
                float f = Plugin.Brightness.Value / 10f;
                int fw = Math.Max((int)sr.height, (int)(sr.width * f));
                var fill = Node(Root, "Slider.Fill", new Rect(sr.x, sr.y, fw, sr.height));
                fill.SetSiblingIndex(textLayer.GetSiblingIndex());
                Image(fill).texture = Assets.Shape(fw, (int)sr.height, sr.height / 2, new Color32(10, 132, 255, 255));
                var knobSize = sr.height + 10;
                var knob = Node(Root, "Slider.Knob", new Rect(sr.x + fw - knobSize + 5, sr.y - 5 - 4, knobSize + 8, knobSize + 8));
                knob.SetSiblingIndex(textLayer.GetSiblingIndex());
                Image(knob).texture = Assets.Shape((int)knobSize, (int)knobSize, knobSize / 2, new Color32(255, 255, 255, 255), true);
                controls.Add(fill.gameObject);
                controls.Add(knob.gameObject);
            }
        }

        /// App Store buttons and notes, following each app's install state.
        void DrawSlot(string id, Rect r)
        {
            if (id == "avatar")
            {
                // the player's own picture over the default (Flippy's face, in the page itself)
                var pic = Avatar.Get();
                if (pic == null) return;
                var art = Node(Root, "Avatar", r);
                art.SetSiblingIndex(textLayer.GetSiblingIndex());
                Image(art).texture = pic;
                controls.Add(art.gameObject);
                return;
            }
            string app = id switch { "btn-camera" => "camera", "btn-gemini" => "gemini", _ => StoreAppOf(Page.Name) };
            var st = Store.StateOf(app);
            string sprite = null;
            switch (id)
            {
                case "btn-camera": sprite = st == Store.State.Open ? "cbtn-open" : "cbtn-get"; break;
                case "btn-gemini": sprite = st == Store.State.Open ? "sbtn-open" : "sbtn-get"; break;
                case "get":
                    sprite = st switch
                    {
                        Store.State.Open => "btn-open", Store.State.Loading => "btn-loading", Store.State.Restart or Store.State.Installed => "btn-installed",
                        Store.State.Error => "btn-retry", _ => "btn-get",
                    };
                    break;
                case "note":
                    sprite = st switch
                    {
                        Store.State.Restart => "note-restart", Store.State.Error => "note-error",
                        _ => Apps.Get(app)?.Web == true && st == Store.State.Get ? "note-login" : null,
                    };
                    break;
            }
            if (sprite != null) Sprite(sprite, r.x, r.y, controls);
            if (id == "get" && st == Store.State.Loading)
                Label("progress", $"{(int)(Store.ProgressOf(app) * 100)}%", r, "center");
        }

        /// One line of live text in a glyph style, inside r.
        void Label(string style, string str, Rect r, string align, List<GameObject> into = null)
        {
            if (!s.L.Glyphs.TryGetValue(style, out var set) || string.IsNullOrEmpty(str)) return;
            if (set.Upper) str = str.ToUpperInvariant();
            float Width(string t) { float w = 0; foreach (var c in t) if (set.G.TryGetValue(c, out var gg)) w += gg[4]; return w; }
            if (Width(str) > r.width) // too long: cut it with ".."
            {
                while (str.Length > 1 && Width(str + "..") > r.width) str = str.Substring(0, str.Length - 1);
                str = str.TrimEnd() + "..";
            }
            float width = Width(str);
            into ??= controls;
            float x = align == "center" ? r.x + (r.width - width) / 2 : r.x;
            float y = r.y + (r.height - set.LineHeight) / 2;
            var atlas = Assets.Texture("glyphs/" + set.Atlas);
            foreach (var ch in str)
            {
                if (!set.G.TryGetValue(ch, out var g)) continue;
                if (ch != ' ')
                {
                    var rt = Node(Root, "g", new Rect(x - set.Pad, y - set.Pad, g[2], g[3]));
                    var img = Image(rt);
                    img.texture = atlas;
                    img.uvRect = new Rect(g[0] / set.W, 1 - (g[1] + g[3]) / set.H, g[2] / set.W, g[3] / set.H);
                    into.Add(rt.gameObject);
                }
                x += g[4];
            }
        }

        /// Swaps to another variant of this screen (Camera's modes), keeping the selection when it exists there.
        public void SwapPage(Layout.Page p, float now)
        {
            var keep = Focused != null ? p.Find(Focused.Id) : null;
            Page = p;
            pageImage.texture = Assets.Texture("pages/" + p.Name + ".jpg");
            if (photo != null && p.Photo == null) { Object.Destroy(photo.gameObject); photo = null; }
            if (photo != null) Place(photo.rectTransform, p.Photo.Value);
            if (thumb != null && p.Thumb == null) { Object.Destroy(thumb.gameObject); thumb = null; }
            Focused = null;
            SetFocus(keep ?? p.Start, now, false);
            DrawTexts();
            DrawControls();
        }

        /// The Camera's viewfinder: Tripod Cam's live picture (dark until there is one).
        public void SetLive(Texture tex)
        {
            if (Page.Photo == null) return;
            if (photo == null)
            {
                var rt = Node(Root, "Live", Page.Photo.Value);
                rt.SetSiblingIndex(0); // under the text, the selection ring and badges
                photo = Image(rt);
            }
            photo.texture = tex != null ? tex : Assets.White;
            photo.uvRect = new Rect(0, 0, 1, 1);
            photoTint = tex != null ? Color.white : Dark;
        }

        /// The Camera's corner thumbnail: the newest photo or video.
        public void SetThumb(Texture tex)
        {
            if (Page.Thumb == null) return;
            if (thumb == null)
            {
                var r = Page.Thumb.Value;
                var rt = Node(Root, "Thumb", new Rect(r.x + 3, r.y + 3, r.width - 6, r.height - 6));
                rt.SetSiblingIndex(textLayer.GetSiblingIndex());
                thumb = Image(rt);
            }
            thumb.texture = tex;
            thumb.color = tex != null ? Color.white : new Color(0, 0, 0, 0);
        }

        /// The Photos grid for rows firstRow.. (5 across, 3 down); returns the selectable tiles.
        public List<Layout.Focus> BuildGrid(List<Gallery.Item> items, int firstRow)
        {
            foreach (var g in gridNodes) if (g != null) Object.Destroy(g);
            gridNodes.Clear();
            cells.Clear();
            var focus = new List<Layout.Focus>();
            var area = Page.Grid ?? new Rect(0, 112, s.L.W, 456);
            float cw = area.width / GridCols, ch = area.height / GridRows;
            int first = firstRow * GridCols;
            for (int i = first; i < Math.Min(items.Count, first + GridCols * GridRows); i++)
            {
                int col = (i - first) % GridCols, row = (i - first) / GridCols;
                var r = new Rect(area.x + col * cw + 1.5f, area.y + row * ch + 1.5f, cw - 3, ch - 3);
                var rt = Node(Root, "Tile", r);
                rt.SetSiblingIndex(0); // under the text, the selection ring and badges
                var img = Image(rt);
                img.color = new Color(0.11f, 0.11f, 0.12f, 1);
                gridNodes.Add(rt.gameObject);
                cells.Add((items[i], img, false));
                if (items[i].Video)
                {
                    var b = Node(Root, "Play", new Rect(r.x + 8, r.yMax - 40, 32, 32));
                    b.SetSiblingIndex(textLayer.GetSiblingIndex()); // over the tiles, under the ring
                    Image(b).texture = Assets.PlayBadge;
                    gridNodes.Add(b.gameObject);
                }
                focus.Add(new Layout.Focus { Id = "g" + i, Go = "PhotoView", Act = "", Arg = i, R = r, Radius = 0 });
            }
            FillGrid();
            return focus;
        }

        /// Puts thumbnails into the grid as they finish loading.
        public void FillGrid()
        {
            for (int i = 0; i < cells.Count; i++)
            {
                var c = cells[i];
                if (c.Filled || c.Img == null) continue;
                var tex = Gallery.Thumb(c.Item);
                if (tex == null) continue;
                c.Img.texture = tex;
                c.Img.color = Color.white;
                cells[i] = (c.Item, c.Img, true);
            }
        }

        /// Live text (clock, date) drawn from the glyph atlases rendered with the page.
        public void DrawTexts()
        {
            for (int i = textLayer.childCount - 1; i >= 0; i--) Object.Destroy(textLayer.GetChild(i).gameObject);
            var now = DateTime.Now;
            foreach (var t in Page.Texts)
            {
                if (!s.L.Glyphs.TryGetValue(t.Style, out var set)) continue;
                string str = t.Kind switch
                {
                    "status" or "lock" => now.ToString("HH:mm", CultureInfo.InvariantCulture),
                    "date" => now.ToString("dddd, d MMMM", CultureInfo.InvariantCulture),
                    "datecaps" => now.ToString("dddd d MMMM", CultureInfo.InvariantCulture),
                    _ => s.Text(t.Kind),
                };
                if (set.Upper) str = str.ToUpperInvariant();
                float width = 0;
                foreach (var ch in str) if (set.G.TryGetValue(ch, out var g)) width += g[4];
                float x = t.Align == "center" ? t.R.x + (t.R.width - width) / 2 : t.Align == "right" ? t.R.xMax - width : t.R.x;
                var atlas = Assets.Texture("glyphs/" + set.Atlas);
                foreach (var ch in str)
                {
                    if (!set.G.TryGetValue(ch, out var g)) continue;
                    if (ch != ' ')
                    {
                        var rt = Node(textLayer, "g", new Rect(x - set.Pad, t.R.y - set.Pad, g[2], g[3]));
                        var img = Image(rt);
                        img.texture = atlas;
                        img.uvRect = new Rect(g[0] / set.W, 1 - (g[1] + g[3]) / set.H, g[2] / set.W, g[3] / set.H);
                    }
                    x += g[4];
                }
            }
        }

        public void Destroy()
        {
            Web?.Hide();
            if (Root != null) Object.Destroy(Root.gameObject);
        }
    }
}
