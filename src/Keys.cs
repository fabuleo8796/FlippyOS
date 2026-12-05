using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace FlippyOS;

/// Typing for the Chrome app: reads the PC keyboard through Windows (layout-aware, so accents and AltGr work),
/// only while the game window is in front. Poll() once a frame while a text box is being typed in.
static class Keys
{
    public struct Press { public string Text; public int Vk; public bool Ctrl; }

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern short GetKeyState(int vk);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, StringBuilder buf, int size, uint flags, IntPtr layout);
    [DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr mem);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr mem);

    static readonly bool[] down = new bool[256];
    static readonly float[] nextRepeat = new float[256];
    static readonly byte[] state = new byte[256];
    static readonly uint myPid = (uint)Environment.ProcessId;

    public static bool GameInFront()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        return pid == myPid;
    }

    /// Forget held keys (call when typing starts, so the key that started it doesn't type).
    public static void Reset()
    {
        for (int vk = 0; vk < 256; vk++) down[vk] = (GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    public static List<Press> Poll(float now)
    {
        var list = new List<Press>();
        if (!GameInFront()) { Reset(); return list; }
        for (int vk = 0; vk < 256; vk++) state[vk] = (byte)((GetAsyncKeyState(vk) & 0x8000) != 0 ? 0x80 : 0);
        if ((GetKeyState(0x14) & 1) != 0) state[0x14] |= 1; // caps lock
        bool ctrl = state[0x11] != 0, alt = state[0x12] != 0;
        for (int vk = 0x08; vk < 0xFF; vk++)
        {
            if (vk is 0x10 or 0x11 or 0x12 or 0x14 or (>= 0xA0 and <= 0xA5) or 0x5B or 0x5C) continue; // modifiers
            bool isDown = state[vk] != 0;
            bool fire = false;
            if (isDown && !down[vk]) { fire = true; nextRepeat[vk] = now + 0.45f; }
            else if (isDown && now >= nextRepeat[vk]) { fire = true; nextRepeat[vk] = now + 0.035f; }
            down[vk] = isDown;
            if (!fire) continue;
            if (vk is 0x08 or 0x0D or 0x1B or 0x09 or 0x2E or (>= 0x21 and <= 0x28)) { list.Add(new Press { Vk = vk, Ctrl = ctrl }); continue; }
            if (ctrl && !alt)
            {
                if (vk == 'V') { var clip = Clipboard(); if (!string.IsNullOrEmpty(clip)) list.Add(new Press { Text = clip }); }
                else if (vk == 'A') list.Add(new Press { Vk = vk, Ctrl = true });
                continue;
            }
            var sb = new StringBuilder(8);
            int n = ToUnicodeEx((uint)vk, MapVirtualKey((uint)vk, 0), state, sb, sb.Capacity, 4, GetKeyboardLayout(0));
            if (n > 0)
            {
                var s = sb.ToString(0, n);
                if (s.Length > 0 && !char.IsControl(s[0])) list.Add(new Press { Text = s });
            }
        }
        return list;
    }

    static string Clipboard()
    {
        if (!OpenClipboard(IntPtr.Zero)) return null;
        try
        {
            var h = GetClipboardData(13); // CF_UNICODETEXT
            if (h == IntPtr.Zero) return null;
            var p = GlobalLock(h);
            try { return Marshal.PtrToStringUni(p)?.Replace("\r\n", " ").Replace('\n', ' '); }
            finally { GlobalUnlock(h); }
        }
        finally { CloseClipboard(); }
    }
}
