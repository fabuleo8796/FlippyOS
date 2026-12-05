# FlippyOS App Store

The App Store is a Supabase project: a database with the app catalog, and storage for mod files and icons.
Other people publish apps with the developer portal (`portal/`); you review every version before players see it.

## Set it up (once)

1. Make a free project at supabase.com.
2. Open the SQL editor and run `schema.sql`. It creates:
   - authors, admins, apps and versions;
   - the `catalog` view that the phone reads;
   - the `apps` and `icons` storage buckets;
   - every rule about who may change what.
3. Project Settings > API: copy the Project URL and the anon / publishable key (never the service_role key). Put them in:
   - `portal/config.js` (`url`, `key`);
   - FlippyOS's config `BepInEx/config/com.flippyos.fih.cfg`, section `[Store]` (`Url`, `PublicKey`). Alternatively, put them in `DefaultStoreUrl` and `DefaultStoreKey` in `src/Plugin.cs`, so every player gets them.
4. Open `portal/index.html`. It needs to be served over http(s), for example on GitHub Pages. Sign up and pick your author name.
5. Make yourself the admin in the SQL editor:
   `insert into public.admins (id) select id from auth.users where email = 'YOUR_EMAIL';`
6. Publish the Camera app from the portal. As admin you may use the reserved id `camera`:
   - kind Mod;
   - plugin folder `TripodCam`;
   - file `files/camera/0.6.0/TripodCam.dll`.

   Then approve it in the review queue.

## How it works

- **Authors** sign up in the portal. They create an app with an id, name, tagline, icon, description and an install-and-use guide, then publish versions:
  - a **web app** version is an https address. It opens full-screen on Flippy's phone, with its own Chrome tab, pointer and keyboard.
  - a **mod** version is a BepInEx .dll that adds its own phone app with FlippyOSLink (same id). Mods without a phone app are not allowed in the store. The portal computes its SHA-256 in the browser and uploads it to `apps/<author id>/<app>/<version>/`.
- **Review:** every new version is `pending`. Only admins can approve or reject it; the author sees the note. Approved versions can't be edited, and their files can't be replaced: an update is a new version.
- **The phone:** App Store > **Apps** tab (`web/store.html`) lists the catalog: icon, author, kind, version, size, description and the guide.
  - GET on a web app puts it on the Home Screen. Its icon is cropped and rounded; the list is saved in `config/FlippyOS/apps.json`.
  - GET on a mod downloads it. The SHA-256 is checked, then the file goes to `BepInEx/plugins/<folder>`, and the game needs a restart.
  - The mod refuses a folder that another mod already uses, folders like `FlippyOS` and `BepInEx`, and anything that isn't a .dll or is bigger than 64 MB. `config/FlippyOS/store-installed.json` remembers which folder belongs to which app.
- Reserved ids, such as camera, claude, gemini, chatgpt and photos, can only be created by an admin.

## Files

- `schema.sql`: the database, the rules and the buckets. It's safe to run again.
- `portal/`: the developer portal. One HTML file plus `config.js`, using supabase-js from jsDelivr.
- `files/camera/0.6.0/TripodCam.dll`: the Camera app to publish (SHA-256 `da64223081d34749f9d99bf754ab70d05c088da4214611ec84ed843c0f85814c`).

## Automatic virus check (VirusTotal)

Every new version is scanned by `functions/scan-version`:
- **Nothing found:** the version is approved by itself.
- **Flagged, or the scan failed:** it stays pending for you, and you get an email.

The review queue shows each result and has a **Scan again** button.

Set it up once:

1. **SQL Editor:** run `virustotal.sql`. It adds the scan columns, lets the scanner approve, and makes every new version start the scan by itself.
2. **VirusTotal key:** make a free account at virustotal.com, then go to your profile → **API key** and copy it.
3. **Email (optional):** make a free account at resend.com with the email you want the warnings at, then **API Keys → Create** and copy it.
4. **Supabase → Edge Functions → Secrets:** add these three. Paste the keys there yourself; never into chats or files.
   - `VT_API_KEY`
   - `RESEND_API_KEY`
   - `ADMIN_EMAIL`: your email.
5. **Edge Functions → Deploy a new function → Via Editor:**
   - name it `scan-version`;
   - paste `functions/scan-version/index.ts`;
   - turn **Verify JWT** OFF (the new keys aren't JWTs). That's safe: the function only re-reads pending versions from the database itself, so a fake call can't approve anything.
   - press **Deploy**.

Note: VirusTotal only knows malware that antivirus companies have already seen. A brand-new harmful mod usually scans clean, so "clean" doesn't guarantee a mod is safe. Web apps are lower risk, because they run inside Chrome, not on the PC.

## Mods with a phone app (FlippyOS API)

A mod puts its own app on the Home Screen with `FlippyOS.Api.RegisterAppHtml`. Authors call it through the copy-paste `portal/sdk/FlippyOSLink.cs`, which finds it by reflection, so their mod has no hard dependency on FlippyOS.

- The page goes to `config/FlippyOS/modapps/<id>/index.html` and opens in its own Chrome tab.
- `window.flippyos(json)` goes to the mod's `onMessage`, and the reply comes back as `window.update(json)`.
- The example is `portal/sdk/HelloFlippy`, also downloadable as `sdk/HelloFlippy.zip`.
- The creation guide is the portal's **Creation guide** tab.
