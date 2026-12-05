// FlippyOS App Store: scans every new version with VirusTotal.
//   nothing found -> approved automatically (the author sees "Approved automatically ...")
//   flagged       -> stays pending for the admin, and an email goes to ADMIN_EMAIL
//   scan failed   -> stays pending, email too (press "Scan again" in the portal's review queue)
// Started by a Database Webhook on INSERT into public.versions (see store/README.md), or by the portal's "Scan again".
// It only ever reads the version from the database itself, so a forged call can't approve anything: at most it
// re-scans a pending version.
//
// Secrets (Edge Functions > Secrets): VT_API_KEY (virustotal.com, free account), RESEND_API_KEY (resend.com, optional),
// ADMIN_EMAIL (where warnings go). SUPABASE_URL and SUPABASE_SERVICE_ROLE_KEY are there by default.
import { createClient } from "npm:@supabase/supabase-js@2.50.0";

const VT_KEY = Deno.env.get("VT_API_KEY") ?? "";
const RESEND_KEY = Deno.env.get("RESEND_API_KEY") ?? "";
const ADMIN_EMAIL = Deno.env.get("ADMIN_EMAIL") ?? "";
const SUPA_URL = Deno.env.get("SUPABASE_URL")!;
const db = createClient(SUPA_URL, Deno.env.get("SUPABASE_SERVICE_ROLE_KEY")!);
const VT = "https://www.virustotal.com/api/v3";
const PORTAL = "https://fabuleo8796.github.io/flippyos-portal/";

const cors = { "Access-Control-Allow-Origin": "*", "Access-Control-Allow-Headers": "authorization, x-client-info, apikey, content-type" };
const reply = (msg: string, status = 200) => new Response(JSON.stringify({ msg }), { status, headers: { ...cors, "Content-Type": "application/json" } });
const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

type Stats = { malicious: number; suspicious: number; undetected: number; harmless: number };

Deno.serve(async (req) => {
  if (req.method === "OPTIONS") return new Response("ok", { headers: cors });
  let id: number;
  try { id = Number((await req.json())?.record?.id); } catch { return reply("bad request", 400); }
  if (!id) return reply("no version id", 400);

  const { data: v, error } = await db.from("versions").select("*, apps(name, kind)").eq("id", id).maybeSingle();
  if (error) return reply("database: " + error.message, 500); // e.g. missing grants for service_role (store/service-grants.sql)
  if (!v) return reply("no such version", 404);
  if (v.status !== "pending" || v.scan.startsWith("clean") || v.scan.startsWith("flagged")) return reply("nothing to do"); // new, failed or stuck: scan
  if (!VT_KEY) return reply("VT_API_KEY is not set", 500);

  await db.from("versions").update({ scan: "scanning" }).eq("id", id);
  // answer the webhook now and scan in the background (a scan takes up to ~2 minutes)
  // @ts-ignore EdgeRuntime is Supabase's runtime
  EdgeRuntime.waitUntil(scan(id, v));
  return reply("scanning");
});

// deno-lint-ignore no-explicit-any
async function scan(id: number, v: any) {
  const set = (row: Record<string, unknown>) => db.from("versions").update(row).eq("id", id);
  const what = `${v.apps?.name ?? v.app_id} ${v.version}`;
  try {
    const { stats, link } = v.apps?.kind === "web" ? await scanUrl(v.web_url) : await scanFile(v);
    const bad = stats.malicious + stats.suspicious;
    const total = bad + stats.undetected + stats.harmless;
    if (bad === 0) {
      await set({ scan: `clean 0/${total}`, scan_link: link, status: "approved",
                  review_note: `Approved automatically: VirusTotal found nothing (0/${total}).` });
      return;
    }
    await set({ scan: `flagged ${bad}/${total}`, scan_link: link });
    await mail(`FlippyOS Store: ${what} was flagged (${bad}/${total})`,
      `<p><b>${esc(what)}</b> was flagged by ${bad} of ${total} virus scanners, so it's waiting for you.</p>
       <p><a href="${link}">See the VirusTotal report</a> · <a href="${PORTAL}">Review it in the portal</a></p>`);
  } catch (e) {
    const msg = String((e as Error)?.message ?? e).slice(0, 180);
    await set({ scan: "error: " + msg });
    await mail(`FlippyOS Store: couldn't scan ${what}`,
      `<p>The VirusTotal scan of <b>${esc(what)}</b> didn't finish: ${esc(msg)}</p>
       <p>It's waiting in your <a href="${PORTAL}">review queue</a>; press <b>Scan again</b> there, or check it yourself.</p>`);
  }
}

// a mod's .dll: VirusTotal may know it already (by its SHA-256); otherwise upload it and wait for the result
async function scanFile(v: { storage_path: string; sha256: string }) {
  const link = `https://www.virustotal.com/gui/file/${v.sha256}`;
  const known = await vt(`/files/${v.sha256}`);
  if (known.ok) {
    const a = (await known.json()).data?.attributes;
    if (a?.last_analysis_date && a.last_analysis_stats) return { stats: a.last_analysis_stats as Stats, link };
  } else if (known.status !== 404) throw new Error(`VirusTotal said ${known.status}`);

  const file = await fetch(`${SUPA_URL}/storage/v1/object/public/apps/${v.storage_path}`);
  if (!file.ok) throw new Error(`couldn't download the file (${file.status})`);
  const bytes = new Uint8Array(await file.arrayBuffer());
  const hash = [...new Uint8Array(await crypto.subtle.digest("SHA-256", bytes))].map((b) => b.toString(16).padStart(2, "0")).join("");
  if (hash !== v.sha256) throw new Error("the uploaded file doesn't match its SHA-256");
  if (bytes.length > 32 * 1024 * 1024) throw new Error("bigger than 32 MB: VirusTotal's free upload limit, check it yourself");

  const form = new FormData();
  form.append("file", new Blob([bytes]), v.storage_path.split("/").pop() ?? "plugin.dll");
  const up = await vt("/files", { method: "POST", body: form });
  if (!up.ok) throw new Error(`VirusTotal upload said ${up.status}`);
  return { stats: await waitFor((await up.json()).data.id), link };
}

// a web app's address
async function scanUrl(url: string) {
  const id = btoa(url).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
  const r = await vt("/urls", { method: "POST", body: new URLSearchParams({ url }) });
  if (!r.ok) throw new Error(`VirusTotal said ${r.status}`);
  return { stats: await waitFor((await r.json()).data.id), link: `https://www.virustotal.com/gui/url/${id}` };
}

// the free API allows 4 requests a minute: check every 20 s, for up to 2 minutes
async function waitFor(analysis: string): Promise<Stats> {
  for (let i = 0; i < 6; i++) {
    await sleep(20000);
    const r = await vt(`/analyses/${analysis}`);
    if (!r.ok) continue;
    const a = (await r.json()).data?.attributes;
    if (a?.status === "completed") return a.stats as Stats;
  }
  throw new Error("VirusTotal is still scanning it (try Scan again in a few minutes)");
}

function vt(path: string, init: RequestInit = {}) {
  return fetch(VT + path, { ...init, headers: { ...(init.headers ?? {}), "x-apikey": VT_KEY } });
}

async function mail(subject: string, html: string) {
  if (!RESEND_KEY || !ADMIN_EMAIL) return;
  await fetch("https://api.resend.com/emails", {
    method: "POST",
    headers: { Authorization: `Bearer ${RESEND_KEY}`, "Content-Type": "application/json" },
    body: JSON.stringify({ from: "FlippyOS Store <onboarding@resend.dev>", to: [ADMIN_EMAIL], subject, html }),
  }).catch(() => {});
}

function esc(s: string) {
  return String(s).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]!));
}
