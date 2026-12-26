#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Perch.Core;

namespace Perch.Dock;

/// <summary>
/// Debug builds only: PERCH_STRESS=&lt;file&gt; squeezes days of use into about a minute (ticks, cards, rebuilds, edit
/// mode, hovering) and writes how much memory each step kept, so a leak shows up next to its cause.
/// </summary>
public sealed partial class DockWindow
{
    public async Task StressAsync(string file)
    {
        Settings.ReadOnly = true;
        var log = new StreamWriter(file) { AutoFlush = true };
        double last = 0;
        async Task Mark(string step)
        {
            await Task.Delay(1200);
            for (int i = 0; i < 2; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
            GC.Collect();
            await Task.Delay(300);
            using var p = Process.GetCurrentProcess();
            double priv = p.PrivateMemorySize64 / 1048576.0;
            log.WriteLine($"{step,-34} private {priv,6:0.0} MB ({priv - last,+6:+0.0;-0.0}), .NET live {GC.GetTotalMemory(false) / 1048576.0,5:0.0} MB, handles {p.HandleCount}");
            last = priv;
        }

        await Task.Delay(8000);
        await Mark("start");
        if (Environment.GetEnvironmentVariable("PERCH_STRESS_HOVER") == "1") { await Hover(log); await Mark("after hovering"); await EditCost(log); await Mark("after edit mode"); log.WriteLine("done"); log.Dispose(); return; }

        if (Environment.GetEnvironmentVariable("PERCH_STRESS_CARDS") == "1")
        {
            // One card at a time, to see which one costs what.
            foreach (var w in _widgets.Where(w => w.Id is not ("start" or "tray" or "screenshot" or "sep")).ToList())
            {
                OpenCard(w);
                await Task.Delay(500);
                CloseCard();
                await Mark("card: " + w.Id);
            }
            Quiet.Tidy();
            await Mark("after tidying");
            Quiet.Set(true);
            await Task.Delay(3500);
            using (var me = Process.GetCurrentProcess())
            {
                var c = me.TotalProcessorTime;
                await Task.Delay(8000);
                me.Refresh();
                log.WriteLine($"paused 8 s: CPU {(me.TotalProcessorTime - c).TotalMilliseconds / 80:0.00}% of one core, nvidia-smi copies: {Process.GetProcessesByName("nvidia-smi").Length}");
            }
            await Mark("paused");
            var before = SystemSampler.Instance.Latest;
            Quiet.Set(false);
            await Task.Delay(4000);
            log.WriteLine($"resumed: sampler updating {!ReferenceEquals(before, SystemSampler.Instance.Latest)}, nvidia-smi copies: {Process.GetProcessesByName("nvidia-smi").Length}, clock ticking {_second.IsEnabled}");
            log.WriteLine("done");
            log.Dispose();
            return;
        }

        for (int round = 1; round <= 2; round++)
        {
            _second.Interval = TimeSpan.FromMilliseconds(16);
            await Task.Delay(8000);
            _second.Interval = TimeSpan.FromSeconds(1);
            await Mark($"~500 ticks, round {round}");
        }

        for (int round = 1; round <= 3; round++)
        {
            foreach (var w in _widgets.Where(w => w.Id is not ("start" or "tray" or "screenshot")).ToList())
            {
                OpenCard(w);
                await Task.Delay(120);
                CloseCard();
                await Task.Delay(40);
            }
            await Mark($"every card once, round {round}");
        }

        for (int round = 1; round <= 2; round++)
        {
            for (int i = 0; i < 6; i++) { Rebuild(); await Task.Delay(150); }
            await Mark($"6 rebuilds, round {round}");
        }

        for (int round = 1; round <= 2; round++)
        {
            for (int i = 0; i < 2; i++) { EnterEditMode(); await Task.Delay(900); ExitEditMode(); await Task.Delay(200); }
            await Mark($"edit mode twice, round {round}");
        }

        await Hover(log);
        await Mark("hovering 5 s");
        log.WriteLine("done");
        log.Dispose();
    }

    /// <summary>What edit mode costs while every tile wiggles.</summary>
    async Task EditCost(StreamWriter log)
    {
        EnterEditMode();
        await Task.Delay(2500);
        using var me = Process.GetCurrentProcess();
        var c = me.TotalProcessorTime;
        await Task.Delay(4000);
        me.Refresh();
        log.WriteLine($"edit mode: CPU {(me.TotalProcessorTime - c).TotalMilliseconds / 40:0}% of one core");
        ExitEditMode();
    }

    /// <summary>Sweeps the pointer position along the dock and times the frames.</summary>
    async Task Hover(StreamWriter log)
    {
        var times = new List<double>();
        var clock = Stopwatch.StartNew();
        using var me = Process.GetCurrentProcess();
        var cpu = me.TotalProcessorTime;
        TimeSpan lastFrame = default;
        void Frame(object? s, EventArgs e)
        {
            var t = ((RenderingEventArgs)e).RenderingTime;
            if (t == lastFrame) return;
            lastFrame = t;
            times.Add(clock.Elapsed.TotalMilliseconds);
            _mouseX = _items.ActualWidth * (0.5 + 0.48 * Math.Sin(clock.Elapsed.TotalSeconds * 2.2));
            StartRendering();
        }
        CompositionTarget.Rendering += Frame;
        await Task.Delay(5000);
        CompositionTarget.Rendering -= Frame;
        me.Refresh();
        double used = (me.TotalProcessorTime - cpu).TotalMilliseconds / clock.Elapsed.TotalMilliseconds * 100;
        var gaps = times.Zip(times.Skip(1), (a, b) => b - a).OrderBy(x => x).ToList();
        if (gaps.Count > 10)
            log.WriteLine($"hover: {gaps.Count / 5.0:0} frames/s, median {gaps[gaps.Count / 2]:0.0} ms, 95% {gaps[(int)(gaps.Count * 0.95)]:0.0} ms, worst {gaps[^1]:0.0} ms, CPU {used:0}% of one core");
        // The pointer now rests where it stopped: the dock should settle and stop drawing.
        await Task.Delay(1500);
        me.Refresh();
        var rest = me.TotalProcessorTime;
        await Task.Delay(5000);
        me.Refresh();
        log.WriteLine($"pointer resting on the dock: CPU {(me.TotalProcessorTime - rest).TotalMilliseconds / 50:0.0}% of one core, still drawing {_rendering}");
        _mouseX = double.NaN;
        StartRendering();
    }
}
#endif
