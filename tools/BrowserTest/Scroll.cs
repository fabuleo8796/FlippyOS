using System;
using System.Diagnostics;
using System.Threading.Tasks;
using FlippyOS;

static class ScrollTest
{
    // the same JS Web.cs uses
    const string ScrollJs =
        "(function(x,y,dy){var s=null;for(var e=document.elementFromPoint(x,y);e&&e!==document.body&&e!==document.documentElement;e=e.parentElement){" +
        "var o=getComputedStyle(e).overflowY;if((o==='auto'||o==='scroll'||o==='overlay')&&e.scrollHeight>e.clientHeight+1){s=e;break}}" +
        "if(!s)s=document.scrollingElement||document.documentElement;s.scrollBy({top:dy,behavior:'instant'});" +
        "return [s.scrollTop<=1,s.scrollTop>=s.scrollHeight-s.clientHeight-1,s.scrollTop]})";

    public static async Task Run(Browser b)
    {
        b.Navigate("https://en.m.wikipedia.org/wiki/Smartphone");
        await Task.Delay(5000);
        var sw = Stopwatch.StartNew();
        string last = "";
        for (int i = 0; i < 60; i++)
        {
            var r = await b.Send("Runtime.evaluate", new { expression = ScrollJs + "(192,240,40)", returnByValue = true }, b.PageSession);
            last = r.GetProperty("result").GetProperty("value").ToString();
        }
        Console.WriteLine($"60 scroll steps in {sw.ElapsedMilliseconds} ms ({sw.ElapsedMilliseconds / 60.0:0.0} ms each), last {last}");
        for (int i = 0; i < 200; i++)
        {
            var r = await b.Send("Runtime.evaluate", new { expression = ScrollJs + "(192,240,-400)", returnByValue = true }, b.PageSession);
            last = r.GetProperty("result").GetProperty("value").ToString();
            if (last.StartsWith("[true")) break;
        }
        Console.WriteLine("back to top: " + last);
        await Task.Delay(500);
        int frames = 0, seq = b.Page?.Seq ?? 0;
        var sw2 = Stopwatch.StartNew();
        while (sw2.ElapsedMilliseconds < 3000)
        {
            await b.Send("Runtime.evaluate", new { expression = ScrollJs + "(192,240,25)", returnByValue = true }, b.PageSession);
            await Task.Delay(16);
            var s = b.Page?.Seq ?? 0;
            if (s != seq) { frames++; seq = s; }
        }
        Console.WriteLine($"while scrolling: {frames / 3.0:0} new frames per second");
    }
}
