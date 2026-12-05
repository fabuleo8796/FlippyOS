using System;
using System.IO;
using System.Threading.Tasks;
using FlippyOS;

static class YTTest
{
    // NEW scroll JS: the first box (from the point outward) that really moves, else the page
    public const string Js =
        "(function(x,y,dy){var d=document.scrollingElement||document.documentElement,c=[];" +
        "for(var e=document.elementFromPoint(x,y);e&&e!==document.body&&e!==document.documentElement;e=e.parentElement){" +
        "var o=getComputedStyle(e).overflowY;if((o==='auto'||o==='scroll'||o==='overlay')&&e.scrollHeight>e.clientHeight+1)c.push(e)}c.push(d);" +
        "for(var i=0;i<c.length;i++){var s=c[i],b=s.scrollTop;s.scrollBy({top:dy,behavior:'instant'});" +
        "if(s.scrollTop!==b||i===c.length-1){var dd=d.scrollTop<=1;return [s.scrollTop<=1,s.scrollTop>=s.scrollHeight-s.clientHeight-1,s===d?'PAGE':s.tagName,Math.round(s.scrollTop)]}}})";
    const string OldJs =
        "(function(x,y,dy){var s=null;for(var e=document.elementFromPoint(x,y);e&&e!==document.body&&e!==document.documentElement;e=e.parentElement){" +
        "var o=getComputedStyle(e).overflowY;if((o==='auto'||o==='scroll'||o==='overlay')&&e.scrollHeight>e.clientHeight+1){s=e;break}}" +
        "if(!s)s=document.scrollingElement||document.documentElement;s.scrollBy({top:dy,behavior:'instant'});" +
        "return [s.scrollTop<=1,s.scrollTop>=s.scrollHeight-s.clientHeight-1,s.tagName,Math.round(s.scrollTop)]})";

    public static async Task Run(Browser b, string outDir, string url)
    {
        foreach (var u in url.Split('|'))
        {
            b.Navigate(u);
            await Task.Delay(7000);
            Console.WriteLine("== " + b.Url);
            int fails = 0, total = 0;
            string fail = "";
            foreach (var y in new[] { 3, 60, 125, 190, 250 })
                foreach (var x in new[] { 20, 100, 192, 290, 365 })
                {
                    total++;
                    await Eval(b, "window.scrollTo(0,300);0");
                    var before = await Eval(b, "Math.round((document.scrollingElement||document.documentElement).scrollTop)");
                    var r = await Eval(b, Js + "(" + x + "," + y + ",150)");
                    var after = await Eval(b, "Math.round((document.scrollingElement||document.documentElement).scrollTop)");
                    if (before == after) { fails++; fail += $"  ({x},{y}) page stayed {before}, old code scrolled {r}" + Environment.NewLine; }
                }
            Console.WriteLine($"new code failed at {fails}/{total} points");
            Console.Write(fail);
        }
    }

    public static void Save(Browser b, string dir, string name)
    {
        var f = b.Page; if (f == null) return;
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, $"{name}_{f.W}x{f.H}.rgba"), f.Rgba);
    }

    static async Task<string> Eval(Browser b, string e)
    {
        var r = await b.Send("Runtime.evaluate", new { expression = e, returnByValue = true }, b.PageSession);
        var v = r.GetProperty("result");
        return v.TryGetProperty("value", out var x) ? x.ToString() : v.ToString();
    }
}
