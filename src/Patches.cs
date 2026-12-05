using System;
using System.Collections.Generic;
using System.Reflection;
using EHS;
using HarmonyLib;

namespace FlippyOS;

// Same hooks as FlippyOS 0.4 (they worked in game): FlippyOS runs inside the game's own phone screen and steps aside
// whenever the game opens one of its own flows (minigame, checkpoints, customization) through the phone.

[HarmonyPatch(typeof(PhoneOsCanvas), "Update")]
static class PhoneUpdate
{
    static bool Prefix(PhoneOsCanvas __instance)
    {
        if (!Plugin.Enabled.Value || Plugin.Faulted) return true;
        try
        {
            var os = __instance.playerPhoneOs;
            var me = PlayerRef.LocalPlayer;
            if (me == null || me.playerPhoneOs == null || os == null || me.playerPhoneOs.Pointer != os.Pointer) return true;
            if (Plugin.NativeFlow != null && Plugin.NativeFlow.Pointer == __instance.Pointer)
            {
                if (os.IsPhoneOsActive) return true;
                Plugin.NativeFlow = null;
                Plugin.NativeDepth = 0;
            }
            if (os == null || !__instance.isInitialized || !os.IsPhoneOsActive)
            {
                if (Plugin.Session != null && Plugin.Session.Matches(__instance)) Plugin.Release();
                Plugin.ResumeHome = false; // the phone closed before FlippyOS came back: the next open starts on Lock
                return true;
            }
            Plugin.Session ??= new Session(__instance);
            if (!Plugin.Session.Matches(__instance)) return true;
            Plugin.Session.Tick();
            return false;
        }
        catch (Exception e)
        {
            Plugin.Fail(e);
            return true;
        }
    }
}

[HarmonyPatch(typeof(PhoneOsCanvas), "OpenScreen")]
static class PreventNativeNavigation
{
    static bool Prefix(PhoneOsCanvas __instance) => !(Plugin.Session?.Matches(__instance) ?? false);
}

[HarmonyPatch(typeof(PhoneOsCanvas), "OnDisable")]
static class PhoneDisabled
{
    static void Prefix(PhoneOsCanvas __instance) => Patches.Gone(__instance);
}

[HarmonyPatch(typeof(PhoneOsCanvas), "DeInit")]
static class PhoneDeInit
{
    static void Prefix(PhoneOsCanvas __instance) => Patches.Gone(__instance);
}

[HarmonyPatch]
static class NativeEntrances
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var name in new[] { "OpenMinigameViaInteractable", "OpenCheckpointsViaInteractable", "OpenCustomizationScreen" })
            yield return AccessTools.Method(typeof(PhoneOsCanvas), name);
    }

    static void Prefix(PhoneOsCanvas __instance)
    {
        var me = PlayerRef.LocalPlayer;
        if (me == null || me.playerPhoneOs == null || __instance.playerPhoneOs == null) return;
        if (me.playerPhoneOs.Pointer != __instance.playerPhoneOs.Pointer) return;
        if (Plugin.Session?.Matches(__instance) ?? false) Plugin.Release();
        // already in the game's phone from Skins / Game (e.g. Customize from Game's menu): keep Back-to-Home working
        bool fromOs = Plugin.NativeFlow != null && Plugin.NativeFlow.Pointer == __instance.Pointer && Plugin.NativeDepth > 0;
        Plugin.NativeFlow = __instance;
        if (fromOs) return;
        Plugin.NativeDepth = 0; // the game's own entrance (an interactable): its Back closes the phone as usual
    }
}

// Skins / Game: Back in the game's own phone, once it's back where the app opened it, returns to FlippyOS's Home
// instead of closing the phone.
[HarmonyPatch(typeof(PhoneOsCanvas), "GoToPreviousScreen")]
static class NativeBack
{
    static void Postfix(PhoneOsCanvas __instance) => Patches.BackToOs(__instance, false);
}

[HarmonyPatch(typeof(PhoneOsCanvas), "CloseCustomizationScreen")]
static class NativeSkinsClosed
{
    static void Postfix(PhoneOsCanvas __instance) => Patches.BackToOs(__instance, false);
}

[HarmonyPatch(typeof(PhoneOsCanvas), "ExitPhoneOsMode")]
static class NativeExit
{
    // Back on the game's main menu closes the phone: from Skins / Game, go back to FlippyOS instead.
    // Leaving for a checkpoint or a minigame (not Back) still closes it.
    static bool Prefix(PhoneOsCanvas __instance) => !Patches.BackToOs(__instance, true);
}

static class Patches
{
    public static void Gone(PhoneOsCanvas c)
    {
        if (Plugin.Session?.Matches(c) ?? false) Plugin.Release();
        if (Plugin.NativeFlow != null && Plugin.NativeFlow.Pointer == c.Pointer) { Plugin.NativeFlow = null; Plugin.NativeDepth = 0; }
    }

    /// True when the game's own phone, opened by Skins / Game, has been backed out of: FlippyOS takes the screen again
    /// (next frame, on its Home Screen).
    public static bool BackToOs(PhoneOsCanvas c, bool exiting)
    {
        try
        {
            if (Plugin.NativeDepth <= 0 || Plugin.NativeFlow == null || c == null || Plugin.NativeFlow.Pointer != c.Pointer) return false;
            if (!Plugin.Enabled.Value || Plugin.Faulted) return false;
            if (exiting)
            {
                var back = c.back?.InputAction;
                if (back == null || !back.WasPressedThisFrame()) { Plugin.NativeDepth = 0; return false; } // a checkpoint / minigame: let it close
            }
            else
            {
                var st = c.screenStack;
                if (st != null && st.Count >= Plugin.NativeDepth) return false;
            }
            Plugin.NativeFlow = null;
            Plugin.NativeDepth = 0;
            Plugin.ResumeHome = true;
            try { c.playerPhoneOs?.InputHandler?.ConsumeButtonsPressedByUI(); } catch { }
            Plugin.Instance.Log.LogInfo("Back from the game's own phone: FlippyOS Home");
            return true;
        }
        catch (Exception e)
        {
            Plugin.Instance.Log.LogWarning("Back to FlippyOS: " + e.Message);
            return false;
        }
    }
}
