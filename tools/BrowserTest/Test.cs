using System;
using System.IO;
using System.Threading.Tasks;
using FlippyOS;

/// Stand-alone engine test (no game): opens app tabs like FlippyOS does and saves their frames.
/// dotnet bin/BrowserTest.dll <outdir> apps
static class Test
{
    const string ScrollJs =
        "(function(x,y,dy){var d=document.scrollingElement||document.documentElement,c=[];" +
        "for(var e=document.elementFromPoint(x,y);e&&e!==document.body&&e!==document.documentElement;e=e.parentElement){" +
        "var o=getComputedStyle(e).overflowY;if((o==='auto'||o==='scroll'||o==='overlay')&&e.scrollHeight>e.clientHeight+1)c.push(e)}c.push(d);" +
        "for(var i=0;i<c.length;i++){var s=c[i],b=s.scrollTop;s.scrollBy({top:dy,behavior:'instant'});" +
        "if(s.scrollTop!==b||i===c.length-1)return [s.scrollTop<=1,s.scrollTop>=s.scrollHeight-s.clientHeight-1,s===d?'page':s.tagName.toLowerCase(),Math.round(s.scrollTop)]}})";

    static async Task<int> Main(string[] a)
    {
        var outDir = a[0];
        Directory.CreateDirectory(outDir);
        Browser.Log = s => Console.WriteLine("[browser] " + s);
        var b = new Browser("chrome-profile-test");
        var web = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "web"));
        b.WriteWebFiles(n => File.ReadAllBytes(Path.Combine(web, Path.GetFileName(n))));
        await b.Start();
        Console.WriteLine($"ready={b.Ready} failed={b.Failed} {b.Error}");
        if (!b.Ready) return 1;
        try
        {
            var mode = a.Length > 1 ? a[1] : "apps";
            if (mode == "tiktok")
            {
                var tt = b.GetTab("tiktok", 384, 313, 2, "https://www.tiktok.com/foryou");
                tt.Resume();
                await Task.Delay(8000);
                Console.WriteLine("start: " + tt.Url);
                tt.Click(32, 15); // Skip
                await Task.Delay(7000);
                Save(tt, outDir, "tts-0");
                Console.WriteLine("after Skip: " + tt.Url);
                Console.WriteLine("page: " + await Eval(tt, "document.title+' | videos '+document.querySelectorAll('video').length"));
                Console.WriteLine("scroll: " + await Eval(tt, ScrollJs + "(192,150,313)"));
                await Task.Delay(3000);
                Save(tt, outDir, "tts-1");
                Console.WriteLine("after scroll: " + tt.Url + " | " + await Eval(tt, "Array.from(document.querySelectorAll('video')).map(function(v){return Math.round(v.getBoundingClientRect().top)}).join(',')"));
                tt.Key("ArrowDown", 40);
                await Task.Delay(3000);
                Save(tt, outDir, "tts-2");
                Console.WriteLine("after ArrowDown: " + tt.Url + " | " + await Eval(tt, "Array.from(document.querySelectorAll('video')).map(function(v){return Math.round(v.getBoundingClientRect().top)}).join(',')"));
            }
            if (mode == "ttways")
            {
                var ways = new (string Key, string Url, bool Mobile)[]
                {
                    ("t1", "https://www.tiktok.com/explore", true),
                    ("t2", "https://www.tiktok.com/@tiktok", true),
                    ("t3", "https://www.tiktok.com/foryou", false),
                    ("t4", "https://www.tiktok.com/explore", false),
                };
                var list = new System.Collections.Generic.List<Browser.Tab>();
                foreach (var w in ways) { var t = b.GetTab(w.Key, 384, 313, 2, w.Url, w.Mobile); t.Resume(); list.Add(t); }
                await Task.Delay(12000);
                foreach (var t in list)
                {
                    Save(t, outDir, "way-" + t.Id);
                    Console.WriteLine($"{t.Id} mobile={t.Mobile}: {t.Url} | " + await Eval(t, "document.title+' | videos '+document.querySelectorAll('video').length+' | '+(document.body.innerText||'').slice(0,120).split(String.fromCharCode(10)).join(' ')"));
                }
            }
            if (mode == "ttdesk")
            {
                var tt = b.GetTab("tiktok", 384, 313, 2, "https://www.tiktok.com/foryou", false);
                tt.Resume();
                await Task.Delay(10000);
                tt.Click(351, 29); // Skip (the log-in box)
                await Task.Delay(3000);
                Save(tt, outDir, "td-0");
                const string where = "Array.from(document.querySelectorAll('video')).map(function(v){var r=v.getBoundingClientRect();return Math.round(r.top)+(v.paused?'p':'P')}).join(',')+' scrollY '+Math.round((document.scrollingElement||document.documentElement).scrollTop)";
                Console.WriteLine("after Skip: " + tt.Url + " | " + await Eval(tt, where));
                tt.Key("ArrowDown", 40);
                await Task.Delay(2500);
                Save(tt, outDir, "td-1");
                Console.WriteLine("after ArrowDown: " + tt.Url + " | " + await Eval(tt, where));
                Console.WriteLine("scroll js: " + await Eval(tt, ScrollJs + "(192,150,313)"));
                await Task.Delay(2500);
                Save(tt, outDir, "td-2");
                Console.WriteLine("after scroll: " + tt.Url + " | " + await Eval(tt, where));
            }
            if (mode == "messages")
            {
                var t = b.GetTab("messages", 384, 313, 2, b.WebFile("messages.html"), true, "flippyos");
                t.Resume();
                await Task.Delay(3000);
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                string friends = "[{\"id\":\"76561198000000001\",\"name\":\"MishaMIMI\",\"online\":true,\"avatar\":false,\"unread\":2,\"last\":{\"text\":\"bro the soccer mod is insane 😂\",\"time\":" + now + ",\"mine\":false}}," +
                                 "{\"id\":\"76561198000000002\",\"name\":\"Topper\",\"online\":false,\"avatar\":false,\"unread\":0,\"last\":{\"text\":\"added it to the catalog\",\"time\":" + (now - 86400000) + ",\"mine\":true}}," +
                                 "{\"id\":\"76561198000000003\",\"name\":\"grizzbx\",\"online\":true,\"avatar\":false,\"unread\":0,\"last\":null}]";
                t.Eval("window.update({\"ready\":true,\"me\":\"Fabuleo8796\",\"avatars\":\"file:///x/\",\"friends\":" + friends + ",\"open\":null})");
                await Task.Delay(1500);
                Save(t, outDir, "msg-list");
                t.Click(150, 75); // the first conversation
                await Task.Delay(800);
                Console.WriteLine("bridge calls: " + string.Join(" | ", t.Calls));
                t.Eval("window.update({\"ready\":true,\"me\":\"Fabuleo8796\",\"avatars\":\"file:///x/\",\"friends\":" + friends + ",\"open\":{\"id\":\"76561198000000001\",\"name\":\"MishaMIMI\",\"online\":true,\"avatar\":false,\"messages\":[{\"mine\":false,\"text\":\"yo you there?\",\"time\":" + (now - 120000) + "},{\"mine\":true,\"text\":\"yeah testing my phone OS lol\",\"time\":" + (now - 60000) + "},{\"mine\":false,\"text\":\"bro the soccer mod is insane 😂\",\"time\":" + now + "}]}})");
                await Task.Delay(1500);
                Save(t, outDir, "msg-chat");
                t.Click(150, 293); // the message box
                await Task.Delay(300);
                Console.WriteLine("box editable: " + await t.FocusIsEditable());
                t.Type("on my way");
                t.Key("Enter", 13, text: ((char)13).ToString());
                await Task.Delay(800);
                Console.WriteLine("bridge calls: " + string.Join(" | ", t.Calls));
            }
            if (mode == "ttsize")
            {
                var a1 = b.GetTab("t1", 384, 313, 2, "https://www.tiktok.com/foryou", false);
                var a2 = b.GetTab("t2", 512, 417, 1.5f, "https://www.tiktok.com/foryou", false);
                var a3 = b.GetTab("t3", 640, 522, 1.2f, "https://www.tiktok.com/foryou", false);
                a1.Resume(); a2.Resume(); a3.Resume();
                await Task.Delay(12000);
                Save(a1, outDir, "ts1"); Save(a2, outDir, "ts2"); Save(a3, outDir, "ts3");
            }
            if (mode == "ai")
            {
                var sites = new (string Key, string Url)[] { ("chatgpt", "https://chatgpt.com/"), ("claude", "https://claude.ai/login"), ("gemini", "https://gemini.google.com/app") };
                var tabs = new System.Collections.Generic.List<Browser.Tab>();
                foreach (var st in sites) { var t = b.GetTab(st.Key, 384, 313, 2, st.Url); t.Resume(); tabs.Add(t); }
                await Task.Delay(12000);
                foreach (var t in tabs)
                {
                    Save(t, outDir, t.Id + "-0");
                    Console.WriteLine($"{t.Id}: {t.Url} | webdriver={await Eval(t, "String(navigator.webdriver)")} | " + await Eval(t, "(document.body.innerText||'').slice(0,160).split(String.fromCharCode(10)).join(' ')"));
                }
                // the page's own sign-in / Google button (navigation only: nothing is typed or submitted)
                const string findBtn = "(function(re){var els=[...document.querySelectorAll('a,button,[role=button]')];var e=els.find(x=>re.test((x.innerText||x.getAttribute('aria-label')||'').trim()));if(!e)return 'none';var r=e.getBoundingClientRect();return [Math.round(r.left+r.width/2),Math.round(r.top+r.height/2),(e.innerText||'').trim().slice(0,40)].join('|')})";
                foreach (var t in tabs)
                {
                    var pattern = t.Id == "gemini" ? "/^sign in$/i" : "/google/i";
                    if (t.Id == "chatgpt")
                    {
                        var login = await Eval(t, findBtn + "(/^log in$/i)");
                        Console.WriteLine("chatgpt log in button: " + login);
                        var lp = login.Split('|'); if (lp.Length == 3) { t.Click(float.Parse(lp[0]), float.Parse(lp[1])); await Task.Delay(6000); }
                        Save(t, outDir, t.Id + "-1");
                        Console.WriteLine("chatgpt after Log in: " + t.Url);
                    }
                    var btn = await Eval(t, findBtn + "(" + pattern + ")");
                    Console.WriteLine($"{t.Id} button: {btn}");
                    var bp = btn.Split('|');
                    if (bp.Length == 3) { t.Click(float.Parse(bp[0]), float.Parse(bp[1])); await Task.Delay(8000); }
                    Save(t, outDir, t.Id + "-2");
                    Console.WriteLine($"{t.Id} -> {t.Url} | " + await Eval(t, "(document.body.innerText||'').slice(0,200).split(String.fromCharCode(10)).join(' ')"));
                }
            }
            if (mode == "yt")
            {
                var yt = b.GetTab("youtube", 384, 313, 2, "https://m.youtube.com/");
                yt.Resume();
                await Task.Delay(9000);
                const string Info = "(function(x,y){var d=document.scrollingElement;var c=[];for(var e=document.elementFromPoint(x,y);e;e=e.parentElement){var cs=getComputedStyle(e);c.push(e.tagName.toLowerCase()+(e.id?'#'+e.id:'')+'['+cs.overflowY+' '+e.scrollHeight+'/'+e.clientHeight+' '+cs.position+']')}return location.href+' | doc '+d.scrollHeight+'/'+d.clientHeight+' top '+d.scrollTop+' | body '+getComputedStyle(document.body).overflowY+' | '+c.slice(0,14).join(' > ')})";
                foreach (var step in new[] { "home", "watch" })
                {
                    if (step == "watch")
                    {
                        var href = await Eval(yt, "(function(){var a=document.querySelector('a[href*=\"/watch\"]');return a?a.href:''})()");
                        Console.WriteLine("watch link: " + href);
                        if (string.IsNullOrEmpty(href) || href == "\"\"") yt.Navigate("https://m.youtube.com/results?search_query=flipping+is+hard");
                        else yt.Navigate(href.Trim('"'));
                        await Task.Delay(9000);
                        if (yt.Url.Contains("results")) { var h2 = await Eval(yt, "(function(){var a=document.querySelector('a[href*=\"/watch\"]');return a?a.href:''})()"); yt.Navigate(h2.Trim('"')); await Task.Delay(9000); }
                    }
                    Save(yt, outDir, "yt-" + step);
                    foreach (var y in new[] { 60, 160, 280 })
                    {
                        Console.WriteLine($"[{step} y={y}] " + await Eval(yt, Info + "(192," + y + ")"));
                        Console.WriteLine($"[{step} y={y}] scroll -> " + await Eval(yt, ScrollJs + "(192," + y + ",300)"));
                    }
                }
            }
            if (mode == "shorts")
            {
                var yt = b.GetTab("youtube", 384, 313, 2, "https://m.youtube.com/shorts/hxC7qamO7wo");
                yt.Resume();
                await Task.Delay(10000);
                const string Info = "(function(x,y){var c=[];for(var e=document.elementFromPoint(x,y);e;e=e.parentElement){var cs=getComputedStyle(e);if(e.scrollHeight>e.clientHeight+1||cs.overflowY!=='visible')c.push(e.tagName.toLowerCase()+(e.id?'#'+e.id:'')+'['+cs.overflowY+' '+cs.scrollSnapType+' '+e.scrollHeight+'/'+e.clientHeight+' top '+e.scrollTop+']')}return location.pathname+' | '+c.join(' > ')})";
                Console.WriteLine("start: " + await Eval(yt, Info + "(192,150)"));
                Console.WriteLine("js scroll: " + await Eval(yt, ScrollJs + "(192,150,313)"));
                await Task.Delay(2500);
                Console.WriteLine("after js: " + await Eval(yt, Info + "(192,150)"));
                yt.Scroll(192, 150, 313);
                await Task.Delay(2500);
                Console.WriteLine("after wheel: " + await Eval(yt, Info + "(192,150)"));
                yt.Key("ArrowDown", 40);
                await Task.Delay(2500);
                Console.WriteLine("after ArrowDown: " + await Eval(yt, Info + "(192,150)"));
                Save(yt, outDir, "shorts");
            }
            if (mode == "perf")
            {
                var yt = b.GetTab("youtube", 384, 313, 2, "https://m.youtube.com/");
                yt.Resume();
                await Task.Delay(9000);
                var r = await yt.Send("Page.captureScreenshot", new { format = "jpeg", quality = 88 });
                var file = Convert.FromBase64String(r.GetProperty("data").GetString());
                int w = 0, h = 0;
                byte[] buf = null;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long before = GC.GetTotalAllocatedBytes(true);
                for (int i = 0; i < 40; i++) Picture.DecodeMemory(file, out w, out h);
                Console.WriteLine($"old decode {w}x{h}: {sw.Elapsed.TotalMilliseconds / 40:0.0} ms/frame, {(GC.GetTotalAllocatedBytes(true) - before) / 40 / 1024} KB garbage/frame");
                sw.Restart(); before = GC.GetTotalAllocatedBytes(true);
                for (int i = 0; i < 40; i++) Picture.DecodeFrame(file, n => buf ??= new byte[n], out w, out h);
                Console.WriteLine($"new decode {w}x{h}: {sw.Elapsed.TotalMilliseconds / 40:0.0} ms/frame, {(GC.GetTotalAllocatedBytes(true) - before) / 40 / 1024} KB garbage/frame, ok={buf != null}");
                yt.Eval("setInterval(function(){document.body.style.opacity=(0.9+Math.random()*0.1)},80)"); for (int k = 0; k < 4; k++) { await Task.Delay(700); Console.WriteLine($"live frame: {yt.Page?.W}x{yt.Page?.H} bgra={yt.Page?.Bgra} seq={yt.Page?.Seq}"); }
                yt.Pause();
                await Task.Delay(1500);
                Console.WriteLine("after pause: " + await Eval(yt, "document.visibilityState+' '+(document.wasDiscarded||false)"));
            }
            if (mode == "apps")
            {
                var chrome = b.GetTab("chrome", 384, 253, 2, b.NewTabUrl);
                var yt = b.GetTab("youtube", 384, 313, 2, "https://m.youtube.com/results?search_query=flipping+is+hard");
                var tt = b.GetTab("tiktok", 384, 313, 2, "https://www.tiktok.com/foryou");
                chrome.Resume(); yt.Resume(); tt.Resume();
                await Task.Delay(9000);
                Save(chrome, outDir, "chrome"); Save(yt, outDir, "yt-0"); Save(tt, outDir, "tt-0");
                Console.WriteLine($"chrome: {chrome.Url}\nyoutube: {yt.Url}\ntiktok: {tt.Url}");
                Console.WriteLine("yt scroll: " + await Eval(yt, ScrollJs + "(192,200,400)"));
                Console.WriteLine("tt scroll: " + await Eval(tt, ScrollJs + "(192,150,313)"));
                await Task.Delay(2500);
                Save(yt, outDir, "yt-1"); Save(tt, outDir, "tt-1");
                Console.WriteLine("tt after scroll: " + tt.Url);
                // TikTok's own next-video key
                tt.Key("ArrowDown", 40);
                await Task.Delay(2500);
                Save(tt, outDir, "tt-2");
                Console.WriteLine("tt after ArrowDown: " + tt.Url);
                Console.WriteLine("tt page: " + await Eval(tt, "document.title+' | videos '+document.querySelectorAll('video').length+' | '+(document.body.innerText||'').slice(0,200).replace(/\\n/g,' / ')"));
            }
        }
        finally { b.Dispose(); }
        return 0;
    }

    static async Task<string> Eval(Browser.Tab t, string e)
    {
        var r = await t.Send("Runtime.evaluate", new { expression = e, returnByValue = true });
        var v = r.GetProperty("result");
        return v.TryGetProperty("value", out var x) ? x.ToString() : v.ToString();
    }

    static void Save(Browser.Tab t, string dir, string name)
    {
        var f = t.Page;
        if (f == null) { Console.WriteLine(name + ": no frame"); return; }
        File.WriteAllBytes(Path.Combine(dir, $"{name}_{f.W}x{f.H}.rgba"), f.Rgba);
        Console.WriteLine($"{name}: {f.W}x{f.H}");
    }
}
