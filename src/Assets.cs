using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using UnityEngine;

namespace FlippyOS;

/// The pictures embedded in the DLL (pages, photos, glyph atlases) and the layout made by tools/render.mjs.
/// Pictures are decoded with GDI+ on a background thread when the plugin loads, then uploaded to textures on first use.
static class Assets
{
    static readonly Assembly asm = typeof(Assets).Assembly;
    // pictures decoded (with their mipmaps) and waiting to become textures; dropped once uploaded
    static readonly Dictionary<string, Prepared> decoded = new();
    static readonly System.Collections.Concurrent.ConcurrentQueue<string> ready = new();
    static readonly Dictionary<string, Texture2D> textures = new();
    static readonly object gate = new();
    static Layout layout;
    static int uploadedCount;
    static double uploadMs, uploadMax;
    static bool reported;

    public static Layout Layout => layout ??= Layout.Parse(Bytes("layout.json"));

    /// One embedded picture ready for the GPU: every mip level, back to back, in Unity's raw layout.
    sealed class Prepared { public int W, H; public bool Opaque; public byte[] Raw; }

    public static byte[] Bytes(string name)
    {
        using var s = asm.GetManifestResourceStream(name) ?? throw new FileNotFoundException("missing resource " + name);
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    public static void StartPreload()
    {
        var names = asm.GetManifestResourceNames().Where(n => n.EndsWith(".jpg") || n.EndsWith(".png"))
            .OrderBy(n => n.StartsWith("pages/Lock") || n.StartsWith("pages/Home") || n.StartsWith("glyphs/") ? 0 : 1).ToArray();
        var t = new Thread(() =>
        {
            foreach (var n in names)
            {
                try { Decode(n); ready.Enqueue(n); }
                catch (Exception e) { Plugin.Instance.Log.LogWarning($"Preload of {n} failed: {e.Message}"); }
            }
        }) { IsBackground = true, Name = "FlippyOS preload", Priority = System.Threading.ThreadPriority.BelowNormal };
        t.Start();
    }

    static Prepared Decode(string name)
    {
        lock (gate)
        {
            if (decoded.TryGetValue(name, out var d)) return d;
        }
        var rgba = Picture.DecodeMemory(Bytes(name), out var w, out var h);
        bool opaque = name.EndsWith(".jpg");
        var p = new Prepared { W = w, H = h, Opaque = opaque, Raw = opaque ? MipsRgb(rgba, w, h) : MipsRgba(rgba, w, h) };
        lock (gate) decoded[name] = p;
        return p;
    }

    /// Uploads one preloaded picture per frame (called by the Driver), so the CPU copies don't pile up in memory.
    public static void Pump()
    {
        if (!ready.TryDequeue(out var name)) return;
        if (textures.ContainsKey(name)) { lock (gate) decoded.Remove(name); } // decoded twice in a race: drop the spare
        else Texture(name);
        if (ready.IsEmpty && !reported && uploadedCount > 60)
        {
            reported = true;
            Plugin.Instance.Log.LogInfo($"Pictures: {uploadedCount} sharp textures ready ({uploadMs:0} ms of uploads, longest {uploadMax:0} ms).");
        }
    }

    /// The texture for an embedded picture (rows bottom-up, as Unity wants), with mipmaps and trilinear filtering so
    /// it stays clean when the phone is small or tilted. Opaque pages are compressed (DXT1) to keep memory low.
    public static Texture2D Texture(string name)
    {
        if (textures.TryGetValue(name, out var tex) && tex != null) return tex;
        var p = Decode(name);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        tex = new Texture2D(p.W, p.H, p.Opaque ? TextureFormat.RGB24 : TextureFormat.RGBA32, true)
        {
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Trilinear,
            anisoLevel = 4,
            mipMapBias = -0.35f, // a touch sharper than plain trilinear: text stays crisp
            hideFlags = HideFlags.HideAndDontSave,
        };
        var pin = GCHandle.Alloc(p.Raw, GCHandleType.Pinned);
        try { tex.LoadRawTextureData(pin.AddrOfPinnedObject(), p.Raw.Length); }
        finally { pin.Free(); }
        if (p.Opaque && p.W % 4 == 0 && p.H % 4 == 0)
        {
            try { tex.Compress(false); } catch (Exception e) { Plugin.Instance.Log.LogWarning($"compressing {name}: {e.Message}"); }
        }
        tex.Apply(false, true); // to the GPU; the CPU copy is freed
        textures[name] = tex;
        lock (gate) decoded.Remove(name);
        double ms = sw.Elapsed.TotalMilliseconds;
        uploadedCount++; uploadMs += ms; uploadMax = Math.Max(uploadMax, ms);
        return tex;
    }

    static int MipCount(int w, int h)
    {
        int n = 1;
        while (w > 1 || h > 1) { w = Math.Max(1, w >> 1); h = Math.Max(1, h >> 1); n++; }
        return n;
    }

    /// RGB24 mip chain of an opaque RGBA picture (2x2 box filter).
    static byte[] MipsRgb(byte[] rgba, int w, int h)
    {
        int levels = MipCount(w, h), total = 0;
        for (int i = 0, lw = w, lh = h; i < levels; i++, lw = Math.Max(1, lw >> 1), lh = Math.Max(1, lh >> 1)) total += lw * lh * 3;
        var raw = new byte[total];
        for (int i = 0, n = w * h; i < n; i++) { raw[i * 3] = rgba[i * 4]; raw[i * 3 + 1] = rgba[i * 4 + 1]; raw[i * 3 + 2] = rgba[i * 4 + 2]; }
        int src = 0, sw = w, sh = h, dst = w * h * 3;
        for (int l = 1; l < levels; l++)
        {
            int dw = Math.Max(1, sw >> 1), dh = Math.Max(1, sh >> 1);
            for (int y = 0; y < dh; y++)
            {
                int y0 = Math.Min(y * 2, sh - 1), y1 = Math.Min(y * 2 + 1, sh - 1);
                for (int x = 0; x < dw; x++)
                {
                    int x0 = Math.Min(x * 2, sw - 1), x1 = Math.Min(x * 2 + 1, sw - 1);
                    int a = src + (y0 * sw + x0) * 3, b = src + (y0 * sw + x1) * 3, c = src + (y1 * sw + x0) * 3, d = src + (y1 * sw + x1) * 3;
                    int o = dst + (y * dw + x) * 3;
                    for (int k = 0; k < 3; k++) raw[o + k] = (byte)((raw[a + k] + raw[b + k] + raw[c + k] + raw[d + k] + 2) >> 2);
                }
            }
            src = dst; dst += dw * dh * 3; sw = dw; sh = dh;
        }
        return raw;
    }

    /// RGBA32 mip chain; colour is averaged by alpha so see-through edges don't go dark.
    static byte[] MipsRgba(byte[] rgba, int w, int h)
    {
        int levels = MipCount(w, h), total = 0;
        for (int i = 0, lw = w, lh = h; i < levels; i++, lw = Math.Max(1, lw >> 1), lh = Math.Max(1, lh >> 1)) total += lw * lh * 4;
        var raw = new byte[total];
        Buffer.BlockCopy(rgba, 0, raw, 0, w * h * 4);
        int src = 0, sw = w, sh = h, dst = w * h * 4;
        for (int l = 1; l < levels; l++)
        {
            int dw = Math.Max(1, sw >> 1), dh = Math.Max(1, sh >> 1);
            for (int y = 0; y < dh; y++)
            {
                int y0 = Math.Min(y * 2, sh - 1), y1 = Math.Min(y * 2 + 1, sh - 1);
                for (int x = 0; x < dw; x++)
                {
                    int x0 = Math.Min(x * 2, sw - 1), x1 = Math.Min(x * 2 + 1, sw - 1);
                    int p0 = src + (y0 * sw + x0) * 4, p1 = src + (y0 * sw + x1) * 4, p2 = src + (y1 * sw + x0) * 4, p3 = src + (y1 * sw + x1) * 4;
                    int a0 = raw[p0 + 3], a1 = raw[p1 + 3], a2 = raw[p2 + 3], a3 = raw[p3 + 3], at = a0 + a1 + a2 + a3;
                    int o = dst + (y * dw + x) * 4;
                    for (int k = 0; k < 3; k++)
                        raw[o + k] = at == 0 ? (byte)((raw[p0 + k] + raw[p1 + k] + raw[p2 + k] + raw[p3 + k] + 2) >> 2)
                                             : (byte)((raw[p0 + k] * a0 + raw[p1 + k] * a1 + raw[p2 + k] * a2 + raw[p3 + k] * a3 + at / 2) / at);
                    raw[o + 3] = (byte)((at + 2) >> 2);
                }
            }
            src = dst; dst += dw * dh * 4; sw = dw; sh = dh;
        }
        return raw;
    }

    public static Texture2D Upload(int w, int h, byte[] rgba, TextureFormat format = TextureFormat.RGBA32)
    {
        var tex = new Texture2D(w, h, format, false)
        {
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
            hideFlags = HideFlags.HideAndDontSave,
        };
        var pin = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try { tex.LoadRawTextureData(pin.AddrOfPinnedObject(), rgba.Length); }
        finally { pin.Free(); }
        tex.Apply(false, false);
        return tex;
    }

    static readonly Dictionary<string, Texture2D> rings = new();

    /// A rounded-rectangle glass focus ring for a w x h rect (design pixels) with corner radius r, plus `pad` pixels
    /// of soft glow around it. The texture is (w + 2 pad) x (h + 2 pad).
    public static Texture2D Ring(int w, int h, float r, bool light, int pad)
    {
        var key = $"{w}x{h}r{r}{(light ? "L" : "D")}{pad}";
        if (rings.TryGetValue(key, out var tex) && tex != null) return tex;
        int tw = w + pad * 2, th = h + pad * 2;
        var px = new byte[tw * th * 4];
        // colours: on dark pages a white glass ring, on light pages iOS blue
        float cr = light ? 10 / 255f : 1f, cg = light ? 132 / 255f : 1f, cb = light ? 1f : 1f;
        float hw = w / 2f, hh = h / 2f, rr = Math.Min(r, Math.Min(hw, hh));
        const float stroke = 3.2f;
        for (int y = 0; y < th; y++)
        {
            float py = (th - 1 - y) + 0.5f - pad - hh; // texture rows are bottom-up
            for (int x = 0; x < tw; x++)
            {
                float pxx = x + 0.5f - pad - hw;
                // signed distance to the rounded rect outline
                float qx = Math.Abs(pxx) - (hw - rr), qy = Math.Abs(py) - (hh - rr);
                float ox = Math.Max(qx, 0), oy = Math.Max(qy, 0);
                float dist = MathF.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - rr;
                float a = 0;
                float ring = 1 - Math.Clamp((Math.Abs(dist + stroke / 2) - stroke / 2) + 0.5f, 0, 1); // crisp stroke just inside
                a = Math.Max(a, ring * 0.95f);
                if (dist > 0) a = Math.Max(a, (light ? 0.30f : 0.42f) * MathF.Exp(-dist / (pad * 0.38f))); // outer glow
                else if (dist > -14) a = Math.Max(a, (light ? 0.08f : 0.16f) * (1 + dist / 14)); // inner sheen
                int i = (y * tw + x) * 4;
                px[i] = (byte)(cr * 255); px[i + 1] = (byte)(cg * 255); px[i + 2] = (byte)(cb * 255);
                px[i + 3] = (byte)(Math.Clamp(a, 0, 1) * 255);
            }
        }
        tex = Upload(tw, th, px);
        rings[key] = tex;
        return tex;
    }

    static readonly Dictionary<int, Texture2D> progressRings = new();

    /// A download ring: a faint track with a white arc from the top, clockwise, for `fraction` (0..1, in 2.5% steps).
    public static Texture2D Progress(int size, float fraction)
    {
        int step = Math.Clamp((int)Math.Round(fraction * 40), 0, 40);
        int key = size * 100 + step;
        if (progressRings.TryGetValue(key, out var tex) && tex != null) return tex;
        float f = Math.Max(step / 40f, 0.04f); // always a little arc, so it reads as "started"
        var px = new byte[size * size * 4];
        float c = size / 2f, outer = c - 1, inner = outer - Math.Max(4, size / 9f);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float dx = x + 0.5f - c, dy = (size - 1 - y) + 0.5f - c; // rows are bottom-up
                float r = MathF.Sqrt(dx * dx + dy * dy);
                float band = Math.Clamp(Math.Min(outer - r, r - inner) + 0.5f, 0, 1);
                if (band <= 0) continue;
                float a = MathF.Atan2(dx, -dy) / (2 * MathF.PI); // 0 at the top, clockwise
                if (a < 0) a += 1;
                bool done = a <= f;
                int i = (y * size + x) * 4;
                px[i] = px[i + 1] = px[i + 2] = 255;
                px[i + 3] = (byte)(band * (done ? 245 : 70));
            }
        tex = Upload(size, size, px);
        progressRings[key] = tex;
        return tex;
    }

    static readonly Dictionary<string, Texture2D> shapes = new();

    /// A soft-edged rounded rectangle (or circle) of one colour, w x h pixels, with an optional drop shadow.
    public static Texture2D Shape(int w, int h, float r, Color32 c, bool shadow = false)
    {
        var key = $"{w}x{h}r{r}{c.r},{c.g},{c.b},{c.a}{shadow}";
        if (shapes.TryGetValue(key, out var tex) && tex != null) return tex;
        int pad = shadow ? 4 : 0, tw = w + pad * 2, th = h + pad * 2;
        var px = new byte[tw * th * 4];
        float hw = w / 2f, hh = h / 2f, rr = Math.Min(r, Math.Min(hw, hh));
        for (int y = 0; y < th; y++)
            for (int x = 0; x < tw; x++)
            {
                float px0 = x + 0.5f - pad - hw, py0 = (th - 1 - y) + 0.5f - pad - hh;
                float qx = Math.Abs(px0) - (hw - rr), qy = Math.Abs(py0) - (hh - rr);
                float d = MathF.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0)) + Math.Min(Math.Max(qx, qy), 0) - rr;
                float a = Math.Clamp(0.5f - d, 0, 1) * c.a / 255f;
                int i = (y * tw + x) * 4;
                if (a > 0) { px[i] = c.r; px[i + 1] = c.g; px[i + 2] = c.b; px[i + 3] = (byte)(a * 255); }
                else if (shadow && d < pad) { px[i + 3] = (byte)(40 * (1 - d / pad)); }
            }
        tex = Upload(tw, th, px);
        shapes[key] = tex;
        return tex;
    }

    /// An iOS switch (52 x 32), on = green.
    public static Texture2D Toggle(bool on)
    {
        var key = "toggle" + on;
        if (shapes.TryGetValue(key, out var tex) && tex != null) return tex;
        const int W = 104, H = 64; // drawn at 2x for crisp edges
        var px = new byte[W * H * 4];
        Color32 track = on ? new Color32(52, 199, 89, 255) : new Color32(233, 233, 235, 255);
        float kx = on ? W - H / 2f : H / 2f, ky = H / 2f, kr = H / 2f - 4;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                float fx = x + 0.5f, fy = y + 0.5f;
                float qx = Math.Abs(fx - W / 2f) - (W / 2f - H / 2f), dTrack = MathF.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + (fy - H / 2f) * (fy - H / 2f)) - H / 2f;
                float dKnob = MathF.Sqrt((fx - kx) * (fx - kx) + (fy - ky) * (fy - ky)) - kr;
                float aT = Math.Clamp(0.5f - dTrack, 0, 1), aK = Math.Clamp(0.5f - dKnob, 0, 1);
                float shadow = dKnob > 0 ? 0.18f * MathF.Exp(-dKnob / 2.2f) * aT : 0;
                int i = (y * W + x) * 4;
                float r = track.r, g = track.g, b = track.b;
                r = r * (1 - shadow); g = g * (1 - shadow); b = b * (1 - shadow);
                r = r + (255 - r) * aK; g = g + (255 - g) * aK; b = b + (255 - b) * aK;
                px[i] = (byte)r; px[i + 1] = (byte)g; px[i + 2] = (byte)b; px[i + 3] = (byte)(Math.Max(aT, aK) * 255);
            }
        tex = Upload(W, H, px);
        shapes[key] = tex;
        return tex;
    }

    /// The selected-wallpaper check: a blue circle with a white tick.
    public static Texture2D Check
    {
        get
        {
            if (shapes.TryGetValue("check", out var tex) && tex != null) return tex;
            const int S = 60;
            var px = new byte[S * S * 4];
            for (int y = 0; y < S; y++)
                for (int x = 0; x < S; x++)
                {
                    float fx = x + 0.5f - S / 2f, fy = (S - 1 - y) + 0.5f - S / 2f;
                    float d = MathF.Sqrt(fx * fx + fy * fy);
                    float circle = Math.Clamp(S / 2f - 2 - d, 0, 1), ring = Math.Clamp(1.5f - Math.Abs(d - (S / 2f - 2.5f)), 0, 1);
                    // tick: two segments (-13,0)->(-4,9)->(13,-9)
                    float t1 = SegDist(fx, fy, -12, 1, -4, 9), t2 = SegDist(fx, fy, -4, 9, 13, -9);
                    float tick = Math.Clamp(3.2f - Math.Min(t1, t2), 0, 1);
                    int i = (y * S + x) * 4;
                    float w = Math.Max(tick, ring);
                    px[i] = (byte)(10 + (245 * w)); px[i + 1] = (byte)(132 + 123 * w); px[i + 2] = 255;
                    px[i + 3] = (byte)(Math.Max(circle, ring) * 255);
                }
            tex = Upload(S, S, px);
            shapes["check"] = tex;
            return tex;
        }
    }

    /// iOS's "not downloaded yet" mark: a white circle with a blue cloud and arrow.
    public static Texture2D Cloud
    {
        get
        {
            if (shapes.TryGetValue("cloud", out var tex) && tex != null) return tex;
            const int S = 72;
            var px = new byte[S * S * 4];
            for (int y = 0; y < S; y++)
                for (int x = 0; x < S; x++)
                {
                    float fx = x + 0.5f - S / 2f, fy = (S - 1 - y) + 0.5f - S / 2f;
                    float d = MathF.Sqrt(fx * fx + fy * fy);
                    float disc = Math.Clamp(S / 2f - 3 - d, 0, 1);
                    float shadow = d > S / 2f - 3 ? 0.25f * MathF.Exp(-(d - (S / 2f - 3)) / 2f) : 0;
                    // cloud: three bumps, then a down arrow cut out of it
                    float c1 = MathF.Sqrt((fx + 9) * (fx + 9) + (fy + 2) * (fy + 2)) - 10;
                    float c2 = MathF.Sqrt((fx - 3) * (fx - 3) + (fy + 8) * (fy + 8)) - 13;
                    float c3 = MathF.Sqrt((fx - 14) * (fx - 14) + (fy + 1) * (fy + 1)) - 9;
                    float body = Math.Max(Math.Abs(fy - 3) - 6, Math.Abs(fx - 2) - 16);
                    float cloud = Math.Min(Math.Min(c1, c2), Math.Min(c3, body));
                    float arrow = Math.Min(SegDist(fx, fy, 2, -10, 2, 6), Math.Min(SegDist(fx, fy, -5, -1, 2, 7), SegDist(fx, fy, 9, -1, 2, 7))) - 2.4f;
                    float blue = Math.Clamp(0.5f - cloud, 0, 1) * (1 - Math.Clamp(0.5f - arrow, 0, 1));
                    int i = (y * S + x) * 4;
                    float a = Math.Max(disc, shadow);
                    px[i] = (byte)(255 - (255 - 10) * blue); px[i + 1] = (byte)(255 - (255 - 132) * blue); px[i + 2] = 255;
                    px[i + 3] = (byte)(Math.Clamp(a, 0, 1) * 255);
                }
            tex = Upload(S, S, px);
            shapes["cloud"] = tex;
            return tex;
        }
    }

    static float SegDist(float px, float py, float ax, float ay, float bx, float by)
    {
        float vx = bx - ax, vy = by - ay, wx = px - ax, wy = py - ay;
        float t = Math.Clamp((wx * vx + wy * vy) / (vx * vx + vy * vy), 0, 1);
        float dx = wx - vx * t, dy = wy - vy * t;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    static Texture2D play;
    /// A round play badge for videos (dark glass circle, white triangle).
    public static Texture2D PlayBadge
    {
        get
        {
            if (play != null) return play;
            const int S = 96;
            var px = new byte[S * S * 4];
            for (int y = 0; y < S; y++)
                for (int x = 0; x < S; x++)
                {
                    float dx = x + 0.5f - S / 2f, dy = y + 0.5f - S / 2f, d = MathF.Sqrt(dx * dx + dy * dy);
                    float circle = Math.Clamp(S / 2f - 1 - d, 0, 1);
                    // triangle pointing right, centred a little right of the middle
                    float tx = dx + 4, ty = dy;
                    float tri = Math.Clamp(Math.Min(Math.Min(tx + 13, 15 - tx - Math.Abs(ty) * 1.15f), 99) * 1f, 0, 1);
                    float a = Math.Max(circle * 0.5f, tri);
                    int i = (y * S + x) * 4;
                    byte c = (byte)(tri > 0.01f ? 255 : 20);
                    px[i] = px[i + 1] = px[i + 2] = c;
                    px[i + 3] = (byte)(Math.Clamp(a, 0, 1) * 255);
                }
            return play = Upload(S, S, px);
        }
    }

    static Texture2D white;
    public static Texture2D White
    {
        get
        {
            if (white != null) return white;
            var px = new byte[4 * 4 * 4];
            for (int i = 0; i < px.Length; i++) px[i] = 255;
            return white = Upload(4, 4, px);
        }
    }
}

/// out/layout.json: where every selectable thing and live text sits on each page.
class Layout
{
    public float W, H;
    public Dictionary<string, Page> Pages = new();
    public Dictionary<string, GlyphSet> Glyphs = new();
    public Dictionary<string, Vector2> Sprites = new(); // name -> size (design pixels)

    public class Page
    {
        public string Name, Back;
        public bool Light;
        public List<Focus> Focus = new();
        public List<Text> Texts = new();
        public Rect? Photo, Grid, Thumb, Slider;
        public List<(string Id, Rect R)> Toggles = new(), Marks = new(), Slots = new();
        public Focus Start => Focus.FirstOrDefault(f => f.Start) ?? Focus.FirstOrDefault();
        public Focus Find(string id) => Focus.FirstOrDefault(f => f.Id == id);

        /// A copy with its own focus list (pages whose items are made live, like the Photos grid).
        public Page With(List<Focus> focus) => new()
        {
            Name = Name, Back = Back, Light = Light, Focus = focus, Texts = Texts, Photo = Photo, Grid = Grid, Thumb = Thumb,
            Slider = Slider, Toggles = Toggles, Marks = Marks, Slots = Slots,
        };
    }

    /// Rects are in design pixels, x/y from the page's top-left.
    public class Focus { public string Id, Go, Act; public Rect R; public float Radius; public int Arg; public bool Start; }
    public class Text { public string Kind, Style, Align; public Rect R; }
    public class GlyphSet { public string Atlas; public int W, H, Pad; public float LineHeight; public bool Upper; public Dictionary<char, float[]> G = new(); }

    static Rect R(JsonElement a) => new(a[0].GetSingle(), a[1].GetSingle(), a[2].GetSingle(), a[3].GetSingle());

    public static Layout Parse(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var L = new Layout { W = root.GetProperty("size")[0].GetSingle(), H = root.GetProperty("size")[1].GetSingle() };
        foreach (var p in root.GetProperty("pages").EnumerateObject())
        {
            var v = p.Value;
            if (v.GetProperty("skip").GetBoolean()) continue;
            var page = new Page { Name = p.Name, Back = v.GetProperty("back").GetString(), Light = v.GetProperty("tone").GetString() == "light" };
            foreach (var f in v.GetProperty("focus").EnumerateArray())
                page.Focus.Add(new Focus
                {
                    Id = f.GetProperty("id").GetString(), Go = f.GetProperty("go").GetString(), Act = f.GetProperty("act").GetString(),
                    R = R(f.GetProperty("rect")), Radius = f.GetProperty("r").GetSingle(), Arg = f.GetProperty("arg").GetInt32(),
                    Start = f.GetProperty("start").GetBoolean(),
                });
            foreach (var t in v.GetProperty("texts").EnumerateArray())
                page.Texts.Add(new Text { Kind = t.GetProperty("kind").GetString(), Style = t.GetProperty("style").GetString(), Align = t.GetProperty("align").GetString(), R = R(t.GetProperty("rect")) });
            if (v.GetProperty("photo").ValueKind == JsonValueKind.Array) page.Photo = R(v.GetProperty("photo"));
            if (v.TryGetProperty("grid", out var gr) && gr.ValueKind == JsonValueKind.Array) page.Grid = R(gr);
            if (v.TryGetProperty("thumb", out var th) && th.ValueKind == JsonValueKind.Array) page.Thumb = R(th);
            if (v.TryGetProperty("slider", out var sl) && sl.ValueKind == JsonValueKind.Array) page.Slider = R(sl);
            if (v.TryGetProperty("toggles", out var tg))
                foreach (var t in tg.EnumerateArray()) page.Toggles.Add((t.GetProperty("id").GetString(), R(t.GetProperty("rect"))));
            if (v.TryGetProperty("slots", out var so))
                foreach (var m in so.EnumerateArray()) page.Slots.Add((m.GetProperty("id").GetString(), R(m.GetProperty("rect"))));
            if (v.TryGetProperty("marks", out var mk))
                foreach (var m in mk.EnumerateArray()) page.Marks.Add((m.GetProperty("id").GetString(), R(m.GetProperty("rect"))));
            L.Pages[p.Name] = page;
        }
        if (root.TryGetProperty("sprites", out var sp))
            foreach (var x in sp.EnumerateObject()) L.Sprites[x.Name] = new Vector2(x.Value[0].GetSingle(), x.Value[1].GetSingle());
        foreach (var g in root.GetProperty("glyphs").EnumerateObject())
        {
            var v = g.Value;
            var set = new GlyphSet
            {
                Atlas = v.GetProperty("atlas").GetString(), W = v.GetProperty("w").GetInt32(), H = v.GetProperty("h").GetInt32(),
                Pad = v.GetProperty("pad").GetInt32(), LineHeight = v.GetProperty("lineHeight").GetSingle(), Upper = v.GetProperty("upper").GetBoolean(),
            };
            foreach (var c in v.GetProperty("glyphs").EnumerateObject())
                set.G[c.Name[0]] = c.Value.EnumerateArray().Select(e => e.GetSingle()).ToArray();
            L.Glyphs[g.Name] = set;
        }
        return L;
    }
}
