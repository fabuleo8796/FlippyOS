using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using UnityEngine;

namespace FlippyOS;

/// The account picture. The default is Flippy's face, already in the pre-rendered pages; a picture the player
/// chose (from their in-game photos or a file on the PC) is saved to config/FlippyOS/avatar.img and drawn round
/// over every data-slot="avatar".
static class Avatar
{
    const int S = 256;
    const long MaxFile = 25L * 1024 * 1024;
    static string FilePath => Path.Combine(Paths.ConfigPath, "FlippyOS", "avatar.img");

    static Texture2D tex;
    static byte[] ready;
    static bool working, stale = true;
    static readonly object gate = new();
    static int picking;

    /// Changes whenever the picture or the note changes (redraw then).
    public static volatile int Version;
    /// One line under the picture on the Profile page ("" when there's nothing to say).
    public static volatile string Note = "";

    /// The chosen picture, round; null for the default (Flippy's face) or while it loads. Main thread only.
    public static Texture2D Get()
    {
        lock (gate)
        {
            if (ready != null) { tex = Assets.Upload(S, S, ready); ready = null; working = false; return tex; }
            if (!stale || working) return tex;
            stale = false;
            if (!File.Exists(FilePath)) { tex = null; return null; }
            working = true;
        }
        Task.Run(() =>
        {
            byte[] px = null;
            try { px = Make(File.ReadAllBytes(FilePath)); } catch { }
            lock (gate) { if (px != null) ready = px; else { working = false; tex = null; } }
            Version++;
        });
        return tex;
    }

    /// Uses a picture file as the account picture (checked in the background first).
    public static void Use(string path)
    {
        Say("Loading...");
        Task.Run(() =>
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) { Say("That file is gone"); return; }
                if (info.Length > MaxFile) { Say("That picture is too big (max 25 MB)"); return; }
                var bytes = File.ReadAllBytes(path);
                Make(bytes); // throws if it isn't a picture
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllBytes(FilePath, bytes);
                lock (gate) stale = true;
                Say("");
            }
            catch { Say("That file isn't a picture"); }
        });
    }

    /// Back to Flippy's face.
    public static void Reset()
    {
        try { File.Delete(FilePath); } catch { }
        lock (gate) { stale = true; ready = null; tex = null; }
        Say("");
    }

    static void Say(string note) { Note = note; Version++; }

    // ---------------------------------------------------------------- the PC's own Open dialog

    /// Opens Windows' Open dialog (on its own thread, so the game keeps running) and uses the picture picked there.
    public static void PickFromPc()
    {
        if (Interlocked.Exchange(ref picking, 1) == 1) return;
        Say("Pick a picture in the window on your PC");
        var owner = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
        var t = new Thread(() =>
        {
            try
            {
                var path = OpenDialog(owner);
                if (path != null) Use(path); else Say("");
            }
            catch { Say(""); }
            finally { picking = 0; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    class OpenFileName
    {
        public int lStructSize;
        public IntPtr hwndOwner, hInstance;
        public string lpstrFilter, lpstrCustomFilter;
        public int nMaxCustFilter, nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public IntPtr lpstrFileTitle;
        public int nMaxFileTitle;
        public string lpstrInitialDir, lpstrTitle;
        public int Flags;
        public short nFileOffset, nFileExtension;
        public string lpstrDefExt;
        public IntPtr lCustData, lpfnHook;
        public string lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved, FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetOpenFileNameW")]
    static extern bool GetOpenFileName([In, Out] OpenFileName ofn);

    static string OpenDialog(IntPtr owner)
    {
        const int Max = 1024;
        var buf = Marshal.AllocHGlobal(Max * 2);
        try
        {
            Marshal.Copy(new byte[Max * 2], 0, buf, Max * 2);
            var ofn = new OpenFileName
            {
                hwndOwner = owner,
                lpstrFilter = "Pictures\0*.png;*.jpg;*.jpeg;*.bmp;*.gif\0\0",
                nFilterIndex = 1,
                lpstrFile = buf,
                nMaxFile = Max,
                lpstrInitialDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                lpstrTitle = "Choose a profile picture for Flippy",
                Flags = 0x00080000 | 0x00001000 | 0x00000800 | 0x00000008, // explorer, file and path must exist, keep the game's folder
            };
            ofn.lStructSize = Marshal.SizeOf<OpenFileName>();
            return GetOpenFileName(ofn) ? Marshal.PtrToStringUni(buf) : null;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    // ---------------------------------------------------------------- pixels

    /// Any picture -> a 256x256 circle (cover-cropped from the middle), RGBA bottom row first.
    static byte[] Make(byte[] file)
    {
        var src = Picture.DecodeMemory(file, out int w, out int h);
        if (src == null || w <= 0 || h <= 0) throw new InvalidDataException();
        var px = new byte[S * S * 4];
        float scale = Math.Min(w, h) / (float)S, ox = (w - S * scale) / 2, oy = (h - S * scale) / 2;
        const float r = S / 2f;
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float sx = ox + (x + 0.5f) * scale - 0.5f, sy = oy + (y + 0.5f) * scale - 0.5f;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, w - 1), y0 = Math.Clamp((int)Math.Floor(sy), 0, h - 1);
                int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
                float fx = Math.Clamp(sx - x0, 0, 1), fy = Math.Clamp(sy - y0, 0, 1);
                int i = (y * S + x) * 4;
                for (int c = 0; c < 4; c++)
                {
                    float a = src[(y0 * w + x0) * 4 + c] * (1 - fx) + src[(y0 * w + x1) * 4 + c] * fx;
                    float b = src[(y1 * w + x0) * 4 + c] * (1 - fx) + src[(y1 * w + x1) * 4 + c] * fx;
                    px[i + c] = (byte)(a * (1 - fy) + b * fy);
                }
                // white behind see-through pictures, then the round edge (anti-aliased)
                float al = px[i + 3] / 255f;
                for (int c = 0; c < 3; c++) px[i + c] = (byte)(px[i + c] * al + 255 * (1 - al));
                float d = MathF.Sqrt((x + 0.5f - r) * (x + 0.5f - r) + (y + 0.5f - r) * (y + 0.5f - r));
                px[i + 3] = (byte)(255 * Math.Clamp(r - d + 0.5f, 0, 1));
            }
        return px;
    }
}
