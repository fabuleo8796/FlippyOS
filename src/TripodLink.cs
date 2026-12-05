using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace FlippyOS;

/// The link to the Tripod Cam mod (its public TripodCam.Api class), found by name while the game runs: FlippyOS loads
/// and works without Tripod Cam, and the Camera app says it needs it.
static class TripodLink
{
    static Type api;
    static float lookedAt = -100;
    static bool broken;
    static readonly Dictionary<string, MemberInfo> members = new();

    /// Look again right away (a mod was just started by the App Store).
    public static void Rescan() { if (api == null) lookedAt = -100; }

    public static bool Installed
    {
        get
        {
            if (broken) return false;
            if (api == null && Time.unscaledTime - lookedAt > 5f)
            {
                lookedAt = Time.unscaledTime;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type t = null;
                    try { t = asm.GetType("TripodCam.Api", false); } catch { }
                    if (t == null) continue;
                    var v = t.GetField("Version")?.GetValue(null);
                    if (v is int ver && ver >= 1) { api = t; Plugin.Instance.Log.LogInfo($"Tripod Cam found (API {ver}): the Camera app films through it"); }
                    break;
                }
            }
            return api != null;
        }
    }

    static object Call(string name, params object[] args)
    {
        if (!Installed) return null;
        try
        {
            if (!members.TryGetValue(name, out var m))
            {
                m = (MemberInfo)api.GetProperty(name) ?? api.GetMethod(name);
                members[name] = m;
            }
            return m switch
            {
                PropertyInfo p => p.GetValue(null),
                MethodInfo mi => mi.Invoke(null, args),
                _ => null,
            };
        }
        catch (Exception e)
        {
            broken = true; // a Tripod Cam this FlippyOS doesn't understand: act as if it isn't there
            Plugin.Instance.Log.LogWarning($"Tripod Cam link stopped ({name}): {e.GetBaseException().Message}");
            return null;
        }
    }

    public static bool InLevel => Call("InLevel") is true;
    public static bool Planted => Call("Planted") is true;
    public static bool Recording => Call("Recording") is true;
    public static double RecordingSeconds => Call("RecordingSeconds") is double d ? d : 0;
    public static int PhotoCount => Call("PhotoCount") is int n ? n : 0;
    public static string PhotoFolder => Call("PhotoFolder") as string;
    public static string VideoFolder => Call("VideoFolder") as string;
    public static RenderTexture LiveView() => Call("LiveView") as RenderTexture;
    public static bool TakePhoto() => Call("TakePhoto") is true;
    public static void ToggleRecording() => Call("ToggleRecording");
    public static void StartPlacing() => Call("StartPlacing");
    public static string ThumbnailFor(string video) => Call("ThumbnailFor", video) as string;
}
