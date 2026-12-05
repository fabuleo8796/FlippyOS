using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace FlippyOS;

/// Real numbers for Settings: the Wi-Fi network it's on (read through Windows).
static class SysInfo
{
    static volatile string wifi = "";
    static DateTime wifiAt = DateTime.MinValue;

    /// The Wi-Fi network's name (refreshed in the background, at most every 15 s).
    public static string Wifi
    {
        get
        {
            if ((DateTime.Now - wifiAt).TotalSeconds > 15)
            {
                wifiAt = DateTime.Now;
                Task.Run(ReadWifi);
            }
            return wifi;
        }
    }

    static void ReadWifi()
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", "wlan show interfaces") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi);
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            string name = null;
            bool connected = false;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                int colon = line.IndexOf(':');
                if (colon < 0) continue;
                var key = line[..colon].Trim();
                var val = line[(colon + 1)..].Trim();
                if (key.Equals("SSID", StringComparison.OrdinalIgnoreCase)) name = val;
                if (key.Equals("State", StringComparison.OrdinalIgnoreCase) && val.StartsWith("connected", StringComparison.OrdinalIgnoreCase)) connected = true;
            }
            wifi = connected && !string.IsNullOrEmpty(name) ? name : "Not connected";
        }
        catch { wifi = "Not connected"; }
    }
}
