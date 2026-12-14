using System;
using System.Collections.Generic;
using EHS;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace FlippyOS;

/// The very first time FlippyOS runs in a level: Flippy is switched off. The screen is black and Flippy can't move;
/// trying to move shows "Press Tab to turn on FlippyOS". Tab opens the phone, which boots (logo + chime) into a short
/// guide; finishing it (or closing the phone) turns Flippy on for good. Saved as [OS] FirstStartDone in the cfg.
static class FirstRun
{
    enum Phase { Off, Booting, Done }
    static Phase phase = Phase.Off;
    static GameObject overlay;
    static RawImage black, hint;
    static float hintShownAt = -1, fadeFrom = -1;
    static readonly List<(Rigidbody body, bool kinematic)> frozen = new();

    public static bool Active => !Plugin.FirstStartDone.Value && phase != Phase.Done;
    /// The phone should boot (not show the Lock Screen) when it opens now.
    public static bool WantsBoot => Active && phase == Phase.Off && PlayerRef.LocalPlayer != null; // in a level, not the main menu's phone

    public static void Tick()
    {
        if (!Active) return;
        var me = PlayerRef.LocalPlayer;
        if (me == null) { Hide(); Unfreeze(); return; } // main menu, loading: nothing to do yet
        float now = Time.unscaledTime;

        if (phase == Phase.Off)
        {
            Freeze(me);
            Show();
            if (Plugin.Session != null) { phase = Phase.Booting; fadeFrom = now; Plugin.Instance.Log.LogInfo("First start: booting FlippyOS"); }
            else if (TriesToMove() && hintShownAt < 0) hintShownAt = now;
        }
        else if (phase == Phase.Booting && Plugin.Session == null) Finish(); // the phone closed: Flippy is on now

        // overlay: black while off (hidden behind the pause menu), fades away once the phone boots
        if (overlay != null)
        {
            bool paused = GameManager.IsPauseMenuShown;
            float a = phase == Phase.Booting ? 1 - Mathf.Clamp01((now - fadeFrom) / 0.7f) : paused ? 0 : 1;
            black.color = new Color(0, 0, 0, a);
            float h = hintShownAt < 0 ? 0 : Mathf.Clamp01((now - hintShownAt) / 0.4f);
            hint.color = new Color(1, 1, 1, h * a * (0.82f + 0.18f * Mathf.Sin(now * 3f)));
            if (phase == Phase.Booting && a <= 0) Hide();
        }
    }

    /// The guide's last button, or the phone closing after the boot.
    /// The mod is being switched off (FIH Mods Menu): Flippy can move again, the black screen and boot sound go.
    /// The first start isn't marked done, so it still plays next time.
    public static void Shutdown()
    {
        if (phase != Phase.Done) { try { Unfreeze(); } catch { } }
        Hide();
        BootSound.Shutdown();
    }

    public static void Finish()
    {
        if (phase == Phase.Done) return;
        phase = Phase.Done;
        Plugin.FirstStartDone.Value = true;
        Unfreeze();
        Hide();
        Plugin.Instance.Log.LogInfo("First start done: Flippy is on");
    }

    // ------------------------------------------------------------------ Flippy can't move while he's off

    static void Freeze(PlayerRef me)
    {
        if (frozen.Count > 0) return;
        StandUp(me);
        try
        {
            foreach (var rb in me.GetComponentsInChildren<Rigidbody>(true))
            {
                if (rb == null) continue;
                frozen.Add((rb, rb.isKinematic));
                rb.velocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
                rb.isKinematic = true;
            }
        }
        catch (Exception e) { Plugin.Instance.Log.LogWarning("First start: couldn't hold Flippy still: " + e.Message); }
    }

    /// Levels start with Flippy lying on his face, so the boot screen would be in the grass: stand him up, a bit
    /// above the ground, screen turned to the camera (the game's own teleport, like a respawn).
    static void StandUp(PlayerRef me)
    {
        try
        {
            var cam = Camera.main;
            var pos = me.rb != null ? me.rb.position : me.transform.position;
            var to = cam != null ? cam.transform.position - pos : -me.transform.forward;
            to.y = 0;
            var rot = to.sqrMagnitude > 0.01f ? Quaternion.LookRotation(to.normalized, Vector3.up) : Quaternion.identity;
            var target = new GameObject("FlippyOS stand-up");
            target.transform.position = pos + Vector3.up * 0.35f;
            target.transform.rotation = rot;
            if (me.playerTeleportController != null) me.playerTeleportController.TeleportTo(target.transform);
            else { me.transform.SetPositionAndRotation(target.transform.position, rot); }
            Object.Destroy(target);
        }
        catch (Exception e) { Plugin.Instance.Log.LogWarning("First start: couldn't stand Flippy up: " + e.Message); }
    }

    static void Unfreeze()
    {
        foreach (var (rb, was) in frozen)
            try { if (rb != null) rb.isKinematic = was; } catch { }
        frozen.Clear();
    }

    static bool TriesToMove()
    {
        try
        {
            var k = Keyboard.current;
            if (k != null && (k.wKey.isPressed || k.aKey.isPressed || k.sKey.isPressed || k.dKey.isPressed || k.spaceKey.isPressed
                              || k.upArrowKey.isPressed || k.downArrowKey.isPressed || k.leftArrowKey.isPressed || k.rightArrowKey.isPressed)) return true;
            var m = Mouse.current;
            if (m != null && (m.leftButton.isPressed || m.rightButton.isPressed)) return true;
            var g = Gamepad.current;
            if (g != null && (g.leftStick.ReadValue().sqrMagnitude > 0.2f || g.buttonSouth.isPressed)) return true;
        }
        catch { }
        return false;
    }

    // ------------------------------------------------------------------ the black screen

    static void Show()
    {
        if (overlay != null) return;
        overlay = new GameObject("FlippyOS.Off");
        Object.DontDestroyOnLoad(overlay);
        var canvas = overlay.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 30000;
        black = Full(overlay.transform, "Black");
        black.color = Color.black;
        hint = Full(overlay.transform, "Hint");
        hint.texture = Assets.Texture("sprites/boot-hint.png");
        var rt = hint.rectTransform;
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.42f);
        float scale = Mathf.Max(0.6f, Screen.height / 1080f);
        rt.sizeDelta = new Vector2(900, 170) * scale;
        hint.color = new Color(1, 1, 1, 0);
    }

    static RawImage Full(Transform parent, string name)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        var img = go.AddComponent<RawImage>();
        img.raycastTarget = false;
        var rt = img.rectTransform;
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = rt.offsetMax = Vector2.zero;
        return img;
    }

    static void Hide()
    {
        if (overlay != null) Object.Destroy(overlay);
        overlay = null;
        black = hint = null;
    }
}

/// FlippyOS's own startup chime: an original warm chord (C major 9) with a soft attack, a slow fade and a little
/// sparkle on top, made in code (no sound file, nobody else's sound).
static class BootSound
{
    static AudioClip clip;
    static AudioSource source;

    public static void Shutdown()
    {
        if (source != null) Object.Destroy(source.gameObject);
        source = null;
    }

    public static void Play()
    {
        try
        {
            if (clip == null) clip = Make();
            if (source == null)
            {
                var go = new GameObject("FlippyOS.Sound");
                Object.DontDestroyOnLoad(go);
                source = go.AddComponent<AudioSource>();
                source.spatialBlend = 0;
                source.playOnAwake = false;
                source.ignoreListenerPause = true;
            }
            source.PlayOneShot(clip, 0.9f);
        }
        catch (Exception e) { Plugin.Instance.Log.LogWarning("Boot sound: " + e.Message); }
    }

    static AudioClip Make()
    {
        const int rate = 48000;
        const float length = 4.2f;
        int n = (int)(rate * length);
        var data = new float[n * 2];
        // (frequency, loudness, pan -1..1, start)
        var notes = new (float f, float g, float pan, float t0)[]
        {
            (130.81f, 0.55f, 0f, 0f), (196.00f, 0.45f, -0.25f, 0f), (329.63f, 0.38f, 0.25f, 0.012f),
            (493.88f, 0.28f, -0.35f, 0.024f), (587.33f, 0.24f, 0.35f, 0.036f),
            (1046.50f, 0.10f, -0.5f, 0.22f), (1567.98f, 0.07f, 0.5f, 0.30f), // sparkle
        };
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)rate, l = 0, r = 0;
            foreach (var (f, g, pan, t0) in notes)
            {
                float u = t - t0;
                if (u < 0) continue;
                bool spark = f > 1000;
                float attack = Mathf.Clamp01(u / (spark ? 0.02f : 0.09f));
                attack *= attack * (3 - 2 * attack);
                float env = attack * Mathf.Exp(-u / (spark ? 0.7f : 1.55f));
                float w = 2 * Mathf.PI * f * u;
                // a soft, slightly detuned tone with a couple of quiet harmonics
                float s = Mathf.Sin(w) + 0.5f * Mathf.Sin(w * 1.0035f) + 0.22f * Mathf.Sin(2 * w) + 0.07f * Mathf.Sin(3 * w);
                s *= g * env;
                l += s * (1 - pan) * 0.5f;
                r += s * (1 + pan) * 0.5f;
            }
            data[i * 2] = l;
            data[i * 2 + 1] = r;
        }
        float peak = 0;
        foreach (var v in data) peak = Math.Max(peak, Math.Abs(v));
        float k = peak > 0 ? 0.62f / peak : 1;
        for (int i = 0; i < data.Length; i++) data[i] *= k;
        // a short fade at the very end so it never clicks
        for (int i = 0; i < rate / 10; i++) { float f = i / (rate / 10f); data[(n - 1 - i) * 2] *= f; data[(n - 1 - i) * 2 + 1] *= f; }
        var c = AudioClip.Create("FlippyOS boot", n, 2, rate, false);
        c.SetData(data, 0);
        c.hideFlags = HideFlags.HideAndDontSave;
        return c;
    }
}
