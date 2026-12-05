# FlippyOS

A phone OS on Flippy's face, for **Flipping is Hard**. Press **Tab** and Flippy boots up a full liquid-glass OS with real apps that work in game.

- **Chrome, YouTube, TikTok, Gemini**: the real websites, running on his screen (you can type, scroll and click)
- **Photos and Camera**: take pictures and videos of yourself (Camera comes from the App Store and uses Tripod Cam)
- **App Store**: get more apps, including phone apps other modders make for FlippyOS
- **Settings**: wallpapers, brightness, airplane mode, your own profile picture, manage apps
- **Skins and Game**: the game's own customization screen and phone menu, one tap away

## Install

1. Install BepInEx 6 (IL2CPP) for Flipping is Hard.
2. Download `FlippyOS-v0.22.2.zip` from [Releases](../../releases) and extract it into your game folder (where `Flipping is Hard.exe` is).
3. You need Chrome or Edge installed on your PC: the web apps run through it.

FlippyOS doesn't load together with the Official Speedrun Mod.

## Controls

- **Tab** opens the phone. The first time, Flippy boots up and shows a quick guide.
- Arrow keys or the mouse to move, **Enter** or click to open, the phone's Back key to go back.

## Make an app for FlippyOS

Other mods can add their own phone app (an HTML page with a bridge back to the mod) through `FlippyOS.Api`. The SDK, an example app and the developer portal are here: https://fabuleo8796.github.io/flippyos-portal/

## Building

- `src/`: the BepInEx plugin (C#). `python tools/build.py` compiles it with Unity's Roslyn against the game's interop DLLs and embeds the art.
- `art/screens.html`: every screen, pre-rendered by `node tools/render.mjs` (headless Chrome) into pages, glyph atlases and sprites.
- `web/`: the pages the phone's browser shows (store, shell, video player).
- `store/`: the App Store backend (Supabase schema, virus-scan function).

The pictures used by the art (wallpapers, game art) aren't in this repo.

## License

MIT. Flipping is Hard and its art belong to their owners; this is a fan mod.
