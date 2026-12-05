using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;

namespace FlippyOS;

/// The Photos app's library: the real photos (Camera app / Tripod Cam, in Pictures\Flipping is Hard) and Tripod Cam's
/// videos (Videos\Flipping is Hard), newest first. Pictures are decoded on background threads and uploaded here.
static class Gallery
{
    public sealed class Item
    {
        public string Path;
        public bool Video;
        public DateTime Time;
        public double Seconds; // videos: length (0 = unknown)
    }

    static List<Item> items = new();
    static float scannedAt = -100;
    static readonly Dictionary<string, Texture2D> thumbs = new(), fulls = new();
    static readonly HashSet<string> loading = new();
    static readonly ConcurrentQueue<(string Key, bool Full, int W, int H, byte[] Rgba)> done = new();

    public static List<Item> Items => items;

    static string PhotoFolder => TripodLink.PhotoFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Flipping is Hard");
    static string VideoFolder => TripodLink.VideoFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Flipping is Hard");

    /// Re-reads the folders (at most every 2 s unless forced).
    public static List<Item> Scan(bool force = false)
    {
        if (!force && Time.unscaledTime - scannedAt < 2f) return items;
        scannedAt = Time.unscaledTime;
        var list = new List<Item>();
        try
        {
            var pf = PhotoFolder;
            if (Directory.Exists(pf))
                foreach (var f in Directory.EnumerateFiles(pf))
                {
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext is ".png" or ".jpg" or ".jpeg") list.Add(new Item { Path = f, Time = File.GetLastWriteTime(f) });
                }
            var vf = VideoFolder;
            if (Directory.Exists(vf))
                foreach (var f in Directory.EnumerateFiles(vf, "*.mp4"))
                    list.Add(new Item { Path = f, Video = true, Time = File.GetLastWriteTime(f) });
        }
        catch (Exception e) { Plugin.Instance.Log.LogWarning("Photos: couldn't read the folders: " + e.Message); }
        // keep the lengths already worked out
        var known = items.Where(i => i.Video).ToDictionary(i => i.Path, i => i.Seconds);
        foreach (var i in list) if (i.Video && known.TryGetValue(i.Path, out var sec)) i.Seconds = sec;
        items = list.OrderByDescending(i => i.Time).ToList();
        foreach (var i in items.Where(i => i.Video && i.Seconds == 0))
        {
            var it = i;
            Task.Run(() => it.Seconds = Mp4Seconds(it.Path));
        }
        return items;
    }

    /// Main thread, every frame: turns finished decodes into textures (a few per frame).
    public static void Pump()
    {
        for (int n = 0; n < 4 && done.TryDequeue(out var d); n++)
        {
            loading.Remove((d.Full ? "F:" : "T:") + d.Key);
            if (d.Rgba == null) continue;
            var tex = Assets.Upload(d.W, d.H, d.Rgba);
            var cache = d.Full ? fulls : thumbs;
            if (cache.TryGetValue(d.Key, out var old) && old != null) UnityEngine.Object.Destroy(old);
            cache[d.Key] = tex;
            if (d.Full && fulls.Count > 6) // only a few big pictures at a time
                foreach (var k in fulls.Keys.Where(k => k != d.Key).Take(fulls.Count - 6).ToList())
                {
                    if (fulls[k] != null) UnityEngine.Object.Destroy(fulls[k]);
                    fulls.Remove(k);
                }
        }
    }

    /// A square thumbnail (null while it loads, or for a video Tripod Cam has no thumbnail for).
    public static Texture2D Thumb(Item it) => Get(it, false);

    /// The picture for the viewer (null while it loads).
    public static Texture2D Full(Item it) => Get(it, true);

    static Texture2D Get(Item it, bool full)
    {
        var cache = full ? fulls : thumbs;
        if (cache.TryGetValue(it.Path, out var tex) && tex != null) return tex;
        var key = (full ? "F:" : "T:") + it.Path;
        if (loading.Contains(key)) return null;
        string source = it.Video ? TripodLink.ThumbnailFor(it.Path) : it.Path;
        if (source == null) return null;
        loading.Add(key);
        Task.Run(() =>
        {
            try
            {
                var rgba = Picture.DecodeMemory(File.ReadAllBytes(source), out var w, out var h);
                if (full) { var s = Shrink(rgba, w, h, 1280, out var w2, out var h2); done.Enqueue((it.Path, true, w2, h2, s)); }
                else { var sq = Square(rgba, w, h, 192); done.Enqueue((it.Path, false, 192, 192, sq)); }
            }
            catch (Exception e)
            {
                Plugin.Instance.Log.LogWarning($"Photos: couldn't open {Path.GetFileName(source)}: {e.Message}");
                done.Enqueue((it.Path, full, 0, 0, null));
            }
        });
        return null;
    }

    /// Centre-cropped square, size x size (rows bottom-up in and out), box-averaged.
    static byte[] Square(byte[] src, int w, int h, int size)
    {
        int side = Math.Min(w, h), ox = (w - side) / 2, oy = (h - side) / 2;
        var dst = new byte[size * size * 4];
        float step = side / (float)size;
        int k = Math.Max(1, (int)step);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int sx = ox + (int)(x * step), sy = oy + (int)(y * step);
                int r = 0, g = 0, b = 0, n = 0;
                for (int yy = 0; yy < k; yy += Math.Max(1, k / 3))
                    for (int xx = 0; xx < k; xx += Math.Max(1, k / 3))
                    {
                        int i = (Math.Min(sy + yy, h - 1) * w + Math.Min(sx + xx, w - 1)) * 4;
                        r += src[i]; g += src[i + 1]; b += src[i + 2]; n++;
                    }
                int d = (y * size + x) * 4;
                dst[d] = (byte)(r / n); dst[d + 1] = (byte)(g / n); dst[d + 2] = (byte)(b / n); dst[d + 3] = 255;
            }
        return dst;
    }

    static byte[] Shrink(byte[] src, int w, int h, int maxW, out int w2, out int h2)
    {
        if (w <= maxW) { w2 = w; h2 = h; return src; }
        int step = (int)Math.Ceiling(w / (double)maxW);
        w2 = w / step; h2 = h / step;
        var dst = new byte[w2 * h2 * 4];
        for (int y = 0; y < h2; y++)
            for (int x = 0; x < w2; x++)
            {
                int s = ((y * step) * w + x * step) * 4, d = (y * w2 + x) * 4;
                dst[d] = src[s]; dst[d + 1] = src[s + 1]; dst[d + 2] = src[s + 2]; dst[d + 3] = 255;
            }
        return dst;
    }

    /// A video's length from its MP4 header (moov/mvhd), without reading the whole file.
    static double Mp4Seconds(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            var head = new byte[16];
            long pos = 0, end = f.Length;
            while (pos + 8 <= end)
            {
                f.Position = pos;
                if (f.Read(head, 0, 8) < 8) break;
                long size = BE32(head, 0);
                string type = System.Text.Encoding.ASCII.GetString(head, 4, 4);
                if (size == 1) { f.Read(head, 8, 8); size = (long)BE64(head, 8); }
                if (size < 8) break;
                if (type == "moov")
                {
                    var moov = new byte[Math.Min(size, 1 << 20)];
                    f.Position = pos;
                    f.Read(moov, 0, moov.Length);
                    for (int i = 8; i + 32 < moov.Length; i++)
                        if (moov[i] == 'm' && moov[i + 1] == 'v' && moov[i + 2] == 'h' && moov[i + 3] == 'd')
                        {
                            int v = moov[i + 4];
                            if (v == 1) return BE64(moov, i + 28) / (double)Math.Max(1, BE32(moov, i + 24));
                            return BE32(moov, i + 20) / (double)Math.Max(1, BE32(moov, i + 16));
                        }
                    break;
                }
                pos += size;
            }
        }
        catch { }
        return 0;
    }

    static long BE32(byte[] b, int i) => (long)((uint)(b[i] << 24 | b[i + 1] << 16 | b[i + 2] << 8 | b[i + 3]));
    static ulong BE64(byte[] b, int i) => (ulong)BE32(b, i) << 32 | (ulong)BE32(b, i + 4);
}
