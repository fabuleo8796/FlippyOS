// Renders art/screens.html into the mod's page images with headless Chrome (DevTools protocol, no npm packages).
// node tools/render.mjs  ->  art/out/pages/<Page>.jpg, art/out/glyphs/<style>.png, art/out/layout.json
import { spawn } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import os from "node:os";
import { fileURLToPath, pathToFileURL } from "node:url";

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const ART = path.join(ROOT, "art");
const OUT = path.join(ART, "out");
const CHROME = process.env.CHROME || "C:/Program Files/Google/Chrome/Application/chrome.exe";
const PORT = 9400 + Math.floor(Math.random() * 400);
const W = 768, H = 672;

fs.mkdirSync(path.join(OUT, "pages"), { recursive: true });
fs.mkdirSync(path.join(OUT, "glyphs"), { recursive: true });
const profile = fs.mkdtempSync(path.join(os.tmpdir(), "flippyos-chrome-"));
const chrome = spawn(CHROME, ["--headless=new", `--remote-debugging-port=${PORT}`, `--user-data-dir=${profile}`,
  "--hide-scrollbars", "--force-device-scale-factor=1", "--allow-file-access-from-files", "--no-first-run", "about:blank"], { stdio: "ignore" });

const sleep = ms => new Promise(r => setTimeout(r, ms));
async function json(p, method = "GET") {
  for (let i = 0; i < 60; i++) {
    try { const r = await fetch(`http://127.0.0.1:${PORT}${p}`, { method }); return await r.json(); } catch { await sleep(250); }
  }
  throw new Error("Chrome did not start");
}

let ws, nextId = 1;
const pending = new Map();
function send(method, params = {}) {
  const id = nextId++;
  ws.send(JSON.stringify({ id, method, params }));
  return new Promise((res, rej) => pending.set(id, { res, rej, method }));
}
async function evaluate(expr) {
  const r = await send("Runtime.evaluate", { expression: expr, awaitPromise: true, returnByValue: true });
  if (r.exceptionDetails) throw new Error(JSON.stringify(r.exceptionDetails).slice(0, 800));
  return r.result.value;
}

try {
  const target = await json("/json/new?about:blank", "PUT");
  ws = new WebSocket(target.webSocketDebuggerUrl);
  await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
  ws.onmessage = ev => {
    const m = JSON.parse(ev.data);
    if (m.id && pending.has(m.id)) {
      const p = pending.get(m.id); pending.delete(m.id);
      m.error ? p.rej(new Error(p.method + ": " + m.error.message)) : p.res(m.result);
    }
  };
  await send("Page.enable");
  await send("Runtime.enable");
  await send("Emulation.setDeviceMetricsOverride", { width: 2400, height: 3600, deviceScaleFactor: 1, mobile: false });
  await send("Page.navigate", { url: pathToFileURL(path.join(ART, "screens.html")).href });
  await sleep(500);
  await evaluate(`(async () => { while (!window.__ready) await new Promise(r => setTimeout(r, 50)); await window.__ready;
    await Promise.all([...document.images].map(i => i.complete ? 0 : new Promise(r => i.onload = i.onerror = r)));
    await new Promise(r => setTimeout(r, 800)); return true; })()`);

  // ---- layout: pages, focusables, live text, photo slot
  const layout = await evaluate(`(() => {
    const pages = {};
    const styles = {};
    for (const s of document.querySelectorAll("section.screen")) {
      const name = s.dataset.page, sr = s.getBoundingClientRect();
      const rel = el => { const r = el.getBoundingClientRect(); return [Math.round(r.left - sr.left), Math.round(r.top - sr.top), Math.round(r.width), Math.round(r.height)]; };
      const focus = [...s.querySelectorAll("[data-focus]")].map(el => {
        const cs = getComputedStyle(el);
        let rad = el.dataset.fr !== undefined ? +el.dataset.fr : parseFloat(cs.borderTopLeftRadius) || 0;
        let rect = rel(el);
        const ic = el.querySelector("[data-ic]");
        if (ic) { rect = rel(ic); rad = parseFloat(getComputedStyle(ic).borderTopLeftRadius) || 0; }
        return { id: el.dataset.focus, rect, r: Math.round(rad), go: el.dataset.go || "", act: el.dataset.act || "",
                 arg: el.dataset.arg !== undefined ? +el.dataset.arg : -1, start: el.dataset.start !== undefined };
      });
      const texts = [...s.querySelectorAll("[data-text]")].map(el => {
        const kind = el.dataset.text;
        // one glyph atlas per text style (its t-… class), shared by every text drawn in that style
        const cls = [...el.classList].find(c => c.startsWith("t-"));
        const base = cls ? cls.slice(2) : kind;
        const key = base + (el.classList.contains("darkink") ? "-dark" : "");
        const cs = getComputedStyle(el);
        if (!styles[key]) styles[key] = { kind: base, font: cs.font, size: parseFloat(cs.fontSize), weight: cs.fontWeight, family: cs.fontFamily,
          lineHeight: parseFloat(cs.lineHeight), letterSpacing: cs.letterSpacing, color: cs.color, shadow: cs.textShadow,
          upper: cs.textTransform === "uppercase" };
        return { kind, style: key, rect: rel(el), align: el.dataset.align || "left" };
      });
      const ph = s.querySelector("[data-photo]");
      const gr = s.querySelector("[data-grid]");
      const th = s.querySelector("[data-thumb]");
      const sl = s.querySelector("[data-slider]");
      const toggles = [...s.querySelectorAll("[data-toggle]")].map(el => ({ id: el.dataset.toggle, rect: rel(el) }));
      const marks = [...s.querySelectorAll("[data-mark]")].map(el => ({ id: el.dataset.mark, rect: rel(el) }));
      const slots = [...s.querySelectorAll("[data-slot]")].map(el => ({ id: el.dataset.slot, rect: rel(el) }));
      pages[name] = { tone: s.dataset.tone || "dark", back: s.dataset.back || "Home", skip: s.dataset.skip !== undefined,
        focus, texts, photo: ph ? rel(ph) : null, grid: gr ? rel(gr) : null, thumb: th ? rel(th) : null,
        slider: sl ? rel(sl) : null, toggles, marks, slots, at: [Math.round(sr.left + scrollX), Math.round(sr.top + scrollY)] };
    }
    return { pages, styles };
  })()`);

  // ---- page screenshots (live text hidden). SS: pictures are rendered at SS x the design size (the layout stays in
  // design pixels; the mod maps everything by fractions), so the face screen stays sharp up close.
  const SS = 2;
  await evaluate(`document.querySelectorAll("[data-text]").forEach(e => e.style.visibility = "hidden"); true`);
  for (const [name, p] of Object.entries(layout.pages)) {
    const shot = await send("Page.captureScreenshot", { format: "jpeg", quality: 88, captureBeyondViewport: true,
      clip: { x: p.at[0], y: p.at[1], width: W, height: H, scale: SS } });
    fs.writeFileSync(path.join(OUT, "pages", name + ".jpg"), Buffer.from(shot.data, "base64"));
    console.log("page", name, p.focus.length, "focus,", p.texts.length, "text");
  }
  // full preview with text visible
  await evaluate(`document.querySelectorAll("[data-text]").forEach(e => e.style.visibility = ""); true`);
  const full = await send("Page.captureScreenshot", { format: "jpeg", quality: 85, captureBeyondViewport: true });
  fs.writeFileSync(path.join(OUT, "preview-all.jpg"), Buffer.from(full.data, "base64"));

  // ---- glyph atlases for live text
  const SETS = {
    status: "0123456789:", lock: "0123456789:", rectime: "0123456789:",
    date: "0123456789, .%ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz",
    datecaps: "0123456789 ABCDEFGHIJKLMNOPQRSTUVWXYZ",
    setval: "0123456789, .%ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_()'&!/:#@+",
    applabel: "0123456789, .%ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_()'&!/:#@+",
    callname: "0123456789, .%ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_()'&!/:#@+[]{}~*^=|<>?$;\"`",
    callbig: "0123456789, .%ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_()'&!/:#@+[]{}~*^=|<>?$;\"`",
    hudname: "0123456789, .%ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_()'&!/:#@+[]{}~*^=|<>?$;\"`",
    callstate: "0123456789, .%ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_()'&!/:#@+",
    callnote: "0123456789, .%ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_()'&!/:#@+",
    hudsub: "0123456789, .%ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_()'&!/:#@+",
  };
  await send("Emulation.setDefaultBackgroundColorOverride", { color: { r: 0, g: 0, b: 0, a: 0 } });
  layout.glyphs = {};
  for (const [key, st] of Object.entries(layout.styles)) {
    const chars = SETS[st.kind] || SETS.date;
    const info = await evaluate(`(() => {
      document.body.style.background = "transparent"; document.documentElement.style.background = "transparent";
      for (const s of document.querySelectorAll("section.screen")) s.style.display = "none";
      let box = document.getElementById("atlas"); if (box) box.remove();
      box = document.createElement("div"); box.id = "atlas";
      box.style.cssText = "position:absolute;left:0;top:0;width:1024px;height:4000px";
      document.body.appendChild(box);
      const st = ${JSON.stringify(st)};
      const font = "font:" + st.font + ";letter-spacing:" + st.letterSpacing + ";color:" + st.color + ";text-shadow:" + st.shadow + ";white-space:pre;-webkit-font-smoothing:antialiased";
      const pad = Math.ceil(st.size * 0.22), lh = Math.ceil(st.lineHeight);
      const chars = ${JSON.stringify(chars)};
      const glyphs = {}; let x = 0, y = 0;
      for (const ch of chars) {
        const m = document.createElement("span"); m.style.cssText = font + ";position:absolute;visibility:hidden"; m.textContent = ch;
        box.appendChild(m); const adv = m.getBoundingClientRect().width; m.remove();
        const cw = Math.ceil(adv + pad * 2), chh = lh + pad * 2;
        if (x + cw > 1024) { x = 0; y += chh; }
        if (ch !== " ") {
          const g = document.createElement("div");
          g.style.cssText = font + ";position:absolute;left:" + (x + pad) + "px;top:" + (y + pad) + "px;height:" + lh + "px;line-height:" + lh + "px";
          g.textContent = ch; box.appendChild(g);
        }
        glyphs[ch] = [x, y, cw, chh, +adv.toFixed(2)];
        x += cw;
      }
      return { glyphs, pad, lh, h: y + lh + pad * 2 };
    })()`);
    const atlasH = Math.ceil(info.h);
    const shot = await send("Page.captureScreenshot", { format: "png", captureBeyondViewport: true, clip: { x: 0, y: 0, width: 1024, height: atlasH, scale: SS } });
    fs.writeFileSync(path.join(OUT, "glyphs", key + ".png"), Buffer.from(shot.data, "base64"));
    layout.glyphs[key] = { atlas: key + ".png", w: 1024, h: atlasH, pad: info.pad, lineHeight: info.lh, upper: st.upper, glyphs: info.glyphs };
    console.log("glyphs", key, Object.keys(info.glyphs).length, "chars, atlas 1024x" + atlasH);
  }

  // ---- sprites: app icons, store buttons and notes the mod places live (transparent PNGs)
  fs.mkdirSync(path.join(OUT, "sprites"), { recursive: true });
  const spriteRects = await evaluate(`(() => {
    const atlas = document.getElementById("atlas"); if (atlas) atlas.remove();
    document.body.style.background = "transparent"; document.documentElement.style.background = "transparent";
    for (const s of document.querySelectorAll("section.screen")) s.style.display = s.dataset.page === "_Sprites" ? "block" : "none";
    return [...document.querySelectorAll("[data-sprite]")].map(el => { const r = el.getBoundingClientRect();
      return { name: el.dataset.sprite, x: Math.round(r.left + scrollX), y: Math.round(r.top + scrollY), w: Math.round(r.width), h: Math.round(r.height) }; });
  })()`);
  await new Promise(r => setTimeout(r, 300));
  layout.sprites = {};
  for (const sp of spriteRects) {
    const shot = await send("Page.captureScreenshot", { format: "png", captureBeyondViewport: true, clip: { x: sp.x, y: sp.y, width: sp.w, height: sp.h, scale: SS } });
    fs.writeFileSync(path.join(OUT, "sprites", sp.name + ".png"), Buffer.from(shot.data, "base64"));
    layout.sprites[sp.name] = [sp.w, sp.h];
  }
  console.log("sprites", spriteRects.length);

  for (const p of Object.values(layout.pages)) delete p.at;
  delete layout.styles;
  layout.size = [W, H];
  fs.writeFileSync(path.join(OUT, "layout.json"), JSON.stringify(layout, null, 1));
  console.log("wrote", path.join(OUT, "layout.json"));
} finally {
  try { ws && ws.close(); } catch {}
  chrome.kill();
  await sleep(500);
  try { fs.rmSync(profile, { recursive: true, force: true }); } catch {}
}
