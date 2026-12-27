#if DEBUG
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Perch.Core;

namespace Perch.Dock;

/// <summary>
/// Debug builds only: PERCH_START_CHECK=&lt;file&gt; moves Start to every place on the dock through the same code a
/// drag uses (without touching the pointer), checks where it ends up, and saves pictures. Settings aren't saved.
/// </summary>
public sealed partial class DockWindow
{
    public async Task StartCheckAsync(string file)
    {
        Settings.ReadOnly = true;
        using var log = new StreamWriter(file) { AutoFlush = true };
        int bad = 0;
        void Check(bool ok, string what) { if (!ok) bad++; log.WriteLine((ok ? "ok    " : "WRONG ") + what); }
        await Task.Delay(4000);

        // What is on the dock from left to right, with the apps group opened up. Dividers are left out.
        string Order()
        {
            _root.UpdateLayout();
            return string.Join(" ", _slots.Where(s => s.IsVisible && s.Widget?.Id != "sep")
                .OrderBy(s => s.TranslatePoint(new Point(0, 0), _root).X).Select(s => s.App != null ? "[" + s.App.Label + "]" : s.Widget!.Id));
        }
        string Rest() => string.Join(" ", Settings.Current.Items.Where(i => i != "start"));
        Slot Start() => _slots.Single(s => s.Widget?.Id == "start");
        void Shot(string name)
        {
            _root.UpdateLayout();
            var bmp = new RenderTargetBitmap((int)_root.ActualWidth, (int)_root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var all = new Rect(0, 0, _root.ActualWidth, _root.ActualHeight);
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x23, 0x2E, 0x4A)), null, all);
                dc.DrawRectangle(new VisualBrush(_root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = all, Stretch = Stretch.None }, null, all);
            }
            bmp.Render(dv);
            using var fs = File.Create(Path.ChangeExtension(file, null) + "-" + name + ".png");
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            enc.Save(fs);
        }

        log.WriteLine("before: " + Order());
        string rest = Rest();
        // Sweep across the dock both ways: the gap must only ever move the way the pointer does.
        var spots = new List<DropSpot>();
        foreach (bool right in new[] { true, false })
        {
            var slot = Start();
            BeginDrag(slot, (FrameworkElement)slot.Child, slot.ActualWidth);
            _root.UpdateLayout();
            double l = _bar.TranslatePoint(new Point(0, 0), _root).X - 40, r = l + _bar.ActualWidth + 80;
            var seen = new List<DropSpot>();
            double lastX = double.NaN;
            bool steady = true;
            for (double d = 0; d <= r - l; d += 3)
            {
                var spot = SpotAt(right ? l + d : r - d, true);
                PlaceGap(spot, animate: false);
                _root.UpdateLayout();
                if (seen.Count > 0 && seen[^1] == spot) continue;
                double gx = _gap.TranslatePoint(new Point(0, 0), _root).X;
                if (!double.IsNaN(lastX) && (right ? gx < lastX - 1 : gx > lastX + 1)) steady = false;
                lastX = gx;
                if (seen.Contains(spot)) steady = false;
                seen.Add(spot);
            }
            if (right) PlaceGap(new(true, 1), false);
            if (right) Shot("gap");
            EndDrag(slot);
            Check(steady, $"sweep {(right ? "right" : "left")}: {seen.Count} places, no jumping back");
            if (right) spots = seen; else Check(seen.ToHashSet().SetEquals(spots), "the same places both ways");
        }
        int apps = _appIcons.Count;
        Check(spots.Count(s => s.InApps) == apps + 1, $"{spots.Count(s => s.InApps)} places among {apps} apps");

        var orders = new HashSet<string>();
        foreach (var spot in spots)
        {
            _dragSlot = Start();
            PlaceStart(spot);
            _dragSlot = null;
            await Task.Delay(60);
            var order = Order();
            orders.Add(order + (spot.InApps ? "in" : "out") + spot.Index);
            bool inside = _apps!.Children.Contains(Start());
            bool at = inside ? _apps.Children.IndexOf(Start()) == spot.Index : _items.Children.IndexOf(Start()) == spot.Index;
            Check(inside == spot.InApps && at && Rest() == rest, $"{(spot.InApps ? "among apps" : "on the bar")} {spot.Index}: {order}");
        }
        Check(orders.Count == spots.Count, "every place is different");

        // With Start among the apps, the other ways of changing the dock keep it there.
        int mid = Math.Min(1, apps);
        _dragSlot = Start(); PlaceStart(new(true, mid)); _dragSlot = null;
        await Task.Delay(1200);
        Shot("between");
        InsertItem("clock", 0);
        Check(Settings.Current.Items.Contains("start") && _apps!.Children.IndexOf(Start()) == mid, "moving another widget: " + Order());
        var sep = _widgets.First(w => w.Id == "clock");
        Remove(sep);
        Check(Settings.Current.Items.Contains("start") && _apps!.Children.IndexOf(Start()) == mid, "removing another widget: " + Order());
        PlaceStart(new(true, 0)); // as if dragged from the gallery while already there
        Check(_apps!.Children.IndexOf(Start()) == 0 && _slots.Count(s => s.Widget?.Id == "start") == 1, "from the gallery: " + Order());

        // Moving and unpinning apps around it.
        if (_apps!.Children.OfType<Slot>().Count(s => s.App?.Pin != null) >= 2)
        {
            PlaceStart(new(true, 1));
            _root.UpdateLayout();
            var first = (Slot)_apps!.Children[0];
            string name = first.App!.Label;
            var st = Start();
            DropApp(first, st.TranslatePoint(new Point(st.ActualWidth, 0), _apps).X);
            Check(_apps.Children.IndexOf(Start()) == 0 && ((Slot)_apps.Children[1]).App!.Label == name, "app dragged past Start: " + Order());
            _root.UpdateLayout();
            DropApp((Slot)_apps.Children[1], -10);
            Check(_apps.Children.IndexOf(Start()) == 1 && ((Slot)_apps.Children[0]).App!.Label == name, "and back: " + Order());
            PlaceStart(new(true, 2));
            var stays = ((Slot)_apps!.Children[1]).App!.Label;
            var gone = ((Slot)_apps.Children[0]).App!;
            bool open = gone.Running;
            Apps.Unpin(gone.Pin!);
            RefreshApps();
            int si = _apps.Children.IndexOf(Start());
            Check(((Slot)_apps.Children[si - 1]).App!.Label == stays, $"unpinned an app before Start (open: {open}): " + Order());
        }

        // Taking the group off leaves Start on the bar; Start itself can still be taken off.
        PlaceStart(new(true, 0));
        EnterEditMode();
        await Task.Delay(1500);
        Shot("edit");
        ExitEditMode();
        Settings.Update(s => s.Items.Remove("apps"), rebuild: true);
        Check(_items.Children.Contains(Start()), "apps group removed: " + Order());
        Settings.Update(s => s.Items.Insert(0, "apps"), rebuild: true);
        Check(_apps!.Children.Contains(Start()), "apps group back: " + Order());
        Remove(Start().Widget!);
        Check(!Settings.Current.Items.Contains("start") && _startInApps == null, "Start removed: " + Order());
        log.WriteLine(bad == 0 ? "done, all right" : $"done, {bad} WRONG");
    }
}
#endif
