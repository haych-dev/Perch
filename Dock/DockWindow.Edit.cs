using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Perch.Core;
using Shapes = System.Windows.Shapes;

namespace Perch.Dock;

/// <summary>
/// Edit mode: the tiles wiggle and get a ✕, a gallery of live widgets opens above the dock, widgets are dragged
/// in from the gallery and dragged off the dock to remove them. Also the drag and drop used outside edit mode
/// (reordering), with a floating copy of the tile under the pointer and a gap where it will land.
/// </summary>
public sealed partial class DockWindow
{
    public const string SlotFormat = "perch/slot";
    public const string NewWidgetFormat = "perch/new-widget";

    /// <summary>A widget being dragged in from the gallery.</summary>
    public sealed record NewWidgetDrag(string Id, double Width);

    /// <summary>The running dock, for windows that want to open edit mode.</summary>
    public static DockWindow? Current { get; private set; }

    bool _editing;
    public bool Editing => _editing;
    Popup? _gallery;
    WidgetGallery? _galleryView;
    readonly List<(AdornerLayer Layer, Adorner Badge)> _badges = [];
    static readonly Random Wobble = new();

    // ───────────────────────── Entering and leaving ─────────────────────────

    public void EnterEditMode()
    {
        if (_editing) { Activate(); return; }
        _editing = true;
        CloseCard();
        HidePreview();
        _label.Visibility = Visibility.Collapsed;
        _slideTarget = 0; // an auto-hidden dock comes up while it's being edited
        Slide();
        _mouseX = double.NaN;
        foreach (var sl in _slots) { sl.Current = 1; sl.ScaleT.ScaleX = sl.ScaleT.ScaleY = 1; }
        _root.UpdateLayout();
        foreach (var sl in _slots) Wiggle(sl, true);
        AddBadges();
        OpenGallery();
    }

    public void ExitEditMode()
    {
        if (!_editing) return;
        _editing = false;
        ClearBadges();
        foreach (var sl in _slots) Wiggle(sl, false);
        if (_gallery != null) { _gallery.IsOpen = false; _gallery = null; }
        _galleryView?.Close();
        _galleryView = null;
        Quiet.TidySoon();
        StartRendering();
    }

    /// <summary>After the dock is rebuilt (a widget added, removed or moved) the new tiles join in.</summary>
    void RefreshEditMode()
    {
        if (!_editing) return;
        _root.UpdateLayout();
        foreach (var sl in _slots) Wiggle(sl, true);
        AddBadges();
        _galleryView?.RefreshOnDock();
    }

    void OpenGallery()
    {
        double barTop = _bar.TranslatePoint(new Point(0, 0), _root).Y;
        double barBottom = barTop + _bar.ActualHeight;
        double centre = _bar.TranslatePoint(new Point(_bar.ActualWidth / 2, 0), _root).X;
        double width = Math.Min(1060, ActualWidth - 48);
        double height = Math.Clamp((_mon.Work.Bottom - _mon.Work.Top) / _scale * 0.45, 300, 460);

        _galleryView = new WidgetGallery(this, width, height);
        var card = _galleryView.View;
        card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = card.DesiredSize; // includes the card's shadow margin
        _gallery = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = true,
            PlacementTarget = _root,
            Placement = PlacementMode.Relative,
            HorizontalOffset = Math.Clamp(centre - size.Width / 2, 0, Math.Max(0, ActualWidth - size.Width)),
            VerticalOffset = AtTop ? barBottom + 2 : barTop - 2 - size.Height,
            PopupAnimation = PopupAnimation.Fade,
            Child = card,
        };
        _gallery.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { ExitEditMode(); e.Handled = true; } };
        Activate();
        _gallery.IsOpen = true;
    }

    // ───────────────────────── Wiggle and ✕ ─────────────────────────

    void Wiggle(Slot slot, bool on)
    {
        if (!on)
        {
            if (slot.RenderTransform is RotateTransform old) old.BeginAnimation(RotateTransform.AngleProperty, null);
            slot.RenderTransform = Transform.Identity;
            return;
        }
        if (slot.RenderTransform is RotateTransform) return; // already wiggling
        var rot = new RotateTransform();
        slot.RenderTransformOrigin = new Point(0.5, 0.5);
        slot.RenderTransform = rot;
        // Wide tiles turn less, so their ends don't swing further than an icon's corners.
        double w = Math.Max(1, slot.ActualWidth);
        double amp = Math.Clamp(1.8 * Settings.Current.IconSize / w, 0.35, 1.8);
        var anim = new DoubleAnimation(-amp, amp, TimeSpan.FromMilliseconds(130 + Wobble.Next(50)))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            BeginTime = TimeSpan.FromMilliseconds(Wobble.Next(160)),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Timeline.SetDesiredFrameRate(anim, 30); // smooth enough, and half the redraws of 60
        rot.BeginAnimation(RotateTransform.AngleProperty, anim);
    }

    void AddBadges()
    {
        ClearBadges();
        foreach (var slot in _slots.Where(s => s.Widget != null))
        {
            var w = slot.Widget!;
            AddBadge(slot, () => RemoveWithPuff(slot, () => Remove(w)));
        }
        if (_appsGroup is { Visibility: Visibility.Visible } group)
            AddBadge(group, () => RemoveWithPuff(group, () => Settings.Update(s => s.Items.Remove("apps"), rebuild: true)),
                right: _startInApps != null && _apps?.Children.IndexOf(_startInApps) == 0); // Start's own ✕ has the left corner
    }

    void AddBadge(UIElement target, Action remove, bool right = false)
    {
        var layer = AdornerLayer.GetAdornerLayer(target);
        if (layer == null) return;
        var badge = new RemoveBadge(target, remove, right);
        layer.Add(badge);
        _badges.Add((layer, badge));
    }

    void ClearBadges()
    {
        foreach (var (layer, badge) in _badges) layer.Remove(badge);
        _badges.Clear();
    }

    void RemoveWithPuff(FrameworkElement target, Action remove)
    {
        try
        {
            var p = target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
            Puff(new Native.POINT { X = (int)p.X, Y = (int)p.Y });
        }
        catch { }
        remove();
    }

    /// <summary>The ✕ in the corner of a tile in edit mode.</summary>
    sealed class RemoveBadge : Adorner
    {
        readonly Border _b;
        readonly bool _right;

        public RemoveBadge(UIElement target, Action remove, bool right) : base(target)
        {
            _right = right;
            var glyph = Ui.Glyph("", 9, "Card.Text");
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            _b = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Child = glyph, Cursor = Cursors.Hand, ToolTip = "Remove from dock" };
            _b.SetResourceReference(Border.BackgroundProperty, "Card.Fill");
            _b.SetResourceReference(Border.BorderBrushProperty, "Card.Stroke");
            _b.MouseEnter += (_, _) => _b.SetResourceReference(Border.BackgroundProperty, "Bad");
            _b.MouseLeave += (_, _) => _b.SetResourceReference(Border.BackgroundProperty, "Card.Fill");
            _b.MouseLeftButtonDown += (_, e) => e.Handled = true;
            _b.MouseLeftButtonUp += (_, e) => { e.Handled = true; remove(); };
            AddVisualChild(_b);
        }

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => _b;
        protected override Size MeasureOverride(Size constraint) { _b.Measure(new Size(20, 20)); return AdornedElement.RenderSize; }
        protected override Size ArrangeOverride(Size finalSize) { _b.Arrange(new Rect(_right ? finalSize.Width - 13 : -7, -7, 20, 20)); return finalSize; }
    }

    // ───────────────────────── Adding from the gallery ─────────────────────────

    /// <summary>A click in the gallery: adds the widget where the old list put it, or shows where it already is.</summary>
    public void AddFromGallery(string id)
    {
        if (id != "sep" && Settings.Current.Items.Contains(id)) { BounceItem(id); return; }
        Settings.Update(s =>
        {
            int clock = s.Items.IndexOf("clock");
            if (id == "apps" || id == "start") s.Items.Insert(0, id);
            else if (clock >= 0) s.Items.Insert(clock, id);
            else s.Items.Add(id);
        }, rebuild: true);
        BounceItem(id);
    }

    void BounceItem(string id)
    {
        Dispatcher.BeginInvoke(() =>
        {
            UIElement? item = id == "apps" ? _appsGroup : _slots.LastOrDefault(s => s.Widget?.Id == id);
            if (item is Slot { Child: FrameworkElement tile }) Bounce(tile);
            else if (item is FrameworkElement fe) Bounce(fe);
        }, DispatcherPriority.Loaded);
    }

    void InsertItem(string id, int index)
    {
        var ids = _itemIds.ToList();
        if (id != "sep" && ids.IndexOf(id) is int old and >= 0)
        {
            ids.RemoveAt(old); // already on the dock: this moves it
            if (old < index) index--;
        }
        ids.Insert(Math.Clamp(index, 0, ids.Count), id);
        SaveItems(ids);
        BounceItem(id);
    }

    /// <summary>
    /// Saves the bar's items in this order. Start isn't one of them while it sits among the app icons, so it is
    /// added back beside the apps group: that is where it goes if the group is ever taken off the dock.
    /// </summary>
    void SaveItems(List<string> ids, bool startToo = true)
    {
        if (startToo && _startInApps != null && !ids.Contains("start")) ids.Insert(ids.IndexOf("apps") + 1, "start");
        Settings.Update(s => s.Items = ids, rebuild: true);
    }

    /// <summary>Puts Start where it was dropped: among the app icons, or anywhere else on the bar.</summary>
    void PlaceStart(DropSpot spot)
    {
        var ids = _itemIds.ToList();
        int old = ids.IndexOf("start"), to = spot.Index;
        if (old >= 0)
        {
            ids.RemoveAt(old);
            // A drop from the gallery counts the Start already on the bar; dragging Start itself doesn't.
            if (_dragSlot?.Widget?.Id != "start" && old < to) to--;
        }
        ids.Insert(Math.Clamp(spot.InApps ? ids.IndexOf("apps") + 1 : to, 0, ids.Count), "start");
        Settings.Update(s => { s.Items = ids; s.StartInApps = spot.InApps ? spot.Index : null; }, rebuild: true);
        BounceItem("start");
    }

    // ───────────────────────── Dragging ─────────────────────────

    // One drag at a time: what is moving, the gap that shows where it will land, and how it ended.
    Slot? _dragSlot;
    DragGhost? _ghost;
    readonly Border _gap = new() { IsHitTestVisible = false };
    double _gapWidth;
    int _gapIndex = -1;
    bool _dropDone, _dragCancelled;

    /// <summary>A gallery tile dragged towards the dock.</summary>
    public void DragNewWidget(FrameworkElement source, string id, FrameworkElement tile)
    {
        if (_dragging) return;
        BeginDrag(null, tile, tile.ActualWidth);
        source.GiveFeedback += OnGiveFeedback;
        source.QueryContinueDrag += OnQueryContinueDrag;
        try { DragDrop.DoDragDrop(source, new DataObject(NewWidgetFormat, new NewWidgetDrag(id, tile.ActualWidth)), DragDropEffects.Copy); }
        finally
        {
            source.GiveFeedback -= OnGiveFeedback;
            source.QueryContinueDrag -= OnQueryContinueDrag;
            EndDrag(source);
        }
    }

    void MaybeStartDrag(Slot slot, MouseEventArgs e)
    {
        if (_pressSlot != slot || e.LeftButton != MouseButtonState.Pressed || _dragging) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _pressPoint.X) < 8 && Math.Abs(p.Y - _pressPoint.Y) < 8) return;
        if (Settings.Current.Locked && !_editing)
        {
            // Say why nothing moves, instead of silently ignoring the drag.
            _dragged = true; // so releasing doesn't count as a click
            _hover = slot;
            _labelText.Text = "The dock is locked. Right-click the dock and choose Edit dock, or untick Lock dock, to move things.";
            _label.Visibility = Visibility.Visible;
            PlaceLabel();
            return;
        }
        if (slot.App != null && slot.App.Pin == null && slot.App.Group == null) return;
        _dragged = true;
        slot.ReleaseMouseCapture(); // drag and drop takes over the pointer from here
        var tile = slot.Child as FrameworkElement ?? slot;
        BeginDrag(slot, tile, slot.ActualWidth);
        try { DragDrop.DoDragDrop(slot, new DataObject(SlotFormat, slot), DragDropEffects.Move); }
        finally { EndDrag(slot); }
        _pressSlot = null;

        // Let go away from the dock in edit mode: take it off.
        if (_editing && !_dropDone && !_dragCancelled)
        {
            Native.GetCursorPos(out var pt);
            if (FarFromBar(pt))
            {
                Puff(pt);
                if (slot.Widget is { } w) Remove(w);
                else if (slot.App?.Pin is { } pin) { Apps.Unpin(pin); _appSignature = ""; RefreshApps(); }
            }
        }
    }

    void BeginDrag(Slot? slot, FrameworkElement tile, double width)
    {
        _dragging = true;
        _dragSlot = slot;
        _dropDone = _dragCancelled = false;
        _gapIndex = -1;
        HidePreview();
        CloseCard();
        _label.Visibility = Visibility.Collapsed;
        _mouseX = double.NaN;
        foreach (var sl in _slots) { sl.Current = 1; sl.ScaleT.ScaleX = sl.ScaleT.ScaleY = 1; }
        _ghost = new DragGhost(_root, tile);
        _root.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)); // catch drops anywhere on the strip
        _gapWidth = width;
        if (slot is { App: null })
        {
            // The tile lifts out and leaves its space open.
            int at = _items.Children.IndexOf(slot);
            slot.Visibility = Visibility.Collapsed;
            if (at >= 0) PlaceGap(new(false, _itemIds.Count > 0 ? Math.Min(at, _itemIds.Count - 1) : 0), animate: false);
            else if (slot == _startInApps && _apps != null)
                PlaceGap(new(true, _apps.Children.OfType<Slot>().TakeWhile(s => s != slot).Count()), animate: false);
        }
        else if (slot != null) slot.Opacity = 0.35; // app icons reorder inside their group, without a gap
    }

    void EndDrag(FrameworkElement source)
    {
        _ghost?.Close();
        _ghost = null;
        RemoveGap();
        _root.Background = null;
        if (_dragSlot != null) { _dragSlot.Visibility = Visibility.Visible; _dragSlot.Opacity = 1; }
        _dragSlot = null;
        _dragging = false;
        Mouse.OverrideCursor = null;
        _ = source;
    }

    /// <summary>Follows the pointer with the floating tile, and shows when letting go would remove it.</summary>
    void OnGiveFeedback(object sender, GiveFeedbackEventArgs e)
    {
        if (_ghost == null) return;
        Native.GetCursorPos(out var pt);
        bool far = FarFromBar(pt);
        bool removing = far && _editing && _dragSlot != null;
        if (far && _gap.Parent != null) RemoveGap();
        _ghost.Move(pt, removing, faded: far && !removing);
        if (far)
        {
            // Not the "no entry" cursor: away from the dock is a place you can drop, it just removes the tile.
            e.UseDefaultCursors = false;
            Mouse.SetCursor(Cursors.Arrow);
            e.Handled = true;
        }
    }

    void OnQueryContinueDrag(object sender, QueryContinueDragEventArgs e)
    {
        if (e.EscapePressed) _dragCancelled = true;
    }

    void OnDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(SlotFormat) is Slot slot)
        {
            e.Effects = DragDropEffects.Move;
            if (slot.App == null) UpdateGap(e, slot.Widget?.Id == "start");
            return;
        }
        if (e.Data.GetData(NewWidgetFormat) is NewWidgetDrag add)
        {
            e.Effects = DragDropEffects.Copy;
            UpdateGap(e, add.Id == "start");
            return;
        }
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
    }

    void OnDragLeave(object sender, DragEventArgs e)
    {
        // DragLeave also fires moving between tiles; only close the gap once the pointer has left the dock.
        Native.GetCursorPos(out var pt);
        if (FarFromBar(pt)) RemoveGap();
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        Native.GetCursorPos(out var pt);
        if (e.Data.GetData(SlotFormat) is Slot slot)
        {
            if (slot.App != null) { DropApp(slot, e); _dropDone = true; return; }
            if (_editing && FarFromBar(pt)) return; // taken off the dock once the drag ends
            if (slot.Widget?.Id == "start")
            {
                var spot = CurrentSpot(e, true);
                _dropDone = true;
                RemoveGap();
                PlaceStart(spot);
                return;
            }
            int to = CurrentSpot(e, false).Index;
            int from = _itemIds.Count == 0 ? -1 : _items.Children.OfType<UIElement>().Where(c => c != _gap).ToList().IndexOf(slot);
            _dropDone = true;
            if (from < 0) return;
            var ids = _itemIds.ToList();
            var id = ids[from];
            ids.RemoveAt(from);
            ids.Insert(Math.Clamp(to, 0, ids.Count), id);
            RemoveGap();
            SaveItems(ids);
            return;
        }
        if (e.Data.GetData(NewWidgetFormat) is NewWidgetDrag add)
        {
            if (FarFromBar(pt)) return;
            var spot = CurrentSpot(e, add.Id == "start");
            _dropDone = true;
            RemoveGap();
            if (add.Id == "start") PlaceStart(spot);
            else InsertItem(add.Id, spot.Index);
            return;
        }
        // Files, folders and shortcuts dropped on the dock get pinned.
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            foreach (var f in files)
                if (Apps.FromFile(f) is { } pin) Apps.Pin(pin);
    }

    // ───────────────────────── The gap ─────────────────────────

    /// <summary>A place on the dock: before the bar's item number Index, or among the app icons after that many.</summary>
    readonly record struct DropSpot(bool InApps, int Index);

    /// <summary>The place the gap shows, or the one under the pointer if it isn't open.</summary>
    DropSpot CurrentSpot(DragEventArgs e, bool start) =>
        _gapIndex >= 0 && _gap.Parent != null ? new(_gap.Parent == _apps, _gapIndex) : SpotAt(e.GetPosition(_root).X, start);

    /// <summary>Only Start can go among the app icons; to anything else the apps are one block.</summary>
    DropSpot SpotAt(double x, bool start)
    {
        if (start && _apps != null && _appsGroup is { Visibility: Visibility.Visible } group)
        {
            double left = group.TranslatePoint(new Point(0, 0), _root).X;
            if (x >= left && x <= left + group.ActualWidth)
                return new(true, _apps.Children.OfType<Slot>().Count(s => s.App != null && s.TranslatePoint(new Point(s.ActualWidth / 2, 0), _root).X < x));
        }
        return new(false, TargetIndex(x));
    }

    /// <summary>
    /// Where an item dropped at <paramref name="x"/> goes, counting only the other items, measured on the dock as
    /// it looks now (with the gap open). The gap is as wide as the tile, so the dock keeps its width while it
    /// moves and the items either side of the pointer stay put: the gap can't chase the pointer.
    /// </summary>
    int TargetIndex(double x)
    {
        int n = 0;
        double last = double.NegativeInfinity;
        foreach (UIElement child in _items.Children)
        {
            if (child == _gap || child == _dragSlot) continue;
            var fe = (FrameworkElement)child;
            // A hidden item (the Apps group with nothing in it) counts as sitting where the one before it is.
            if (fe.Visibility == Visibility.Visible) last = fe.TranslatePoint(new Point(fe.ActualWidth / 2, 0), _root).X;
            if (last < x) n++;
        }
        return n;
    }

    void UpdateGap(DragEventArgs e, bool start)
    {
        Native.GetCursorPos(out var pt);
        if (FarFromBar(pt)) { RemoveGap(); return; }
        PlaceGap(SpotAt(e.GetPosition(_root).X, start), animate: true);
    }

    void PlaceGap(DropSpot spot, bool animate)
    {
        int index = spot.Index;
        Panel panel = spot.InApps && _apps != null ? _apps : _items;
        if (_gapIndex == index && _gap.Parent == panel) return;
        (_gap.Parent as Panel)?.Children.Remove(_gap);
        _gapIndex = index;
        var s = Settings.Current;
        _gap.Height = s.IconSize;
        _gap.Margin = new Thickness(s.Spacing / 2.0, 0, s.Spacing / 2.0, 0);
        _gap.VerticalAlignment = AtTop ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        _gap.CornerRadius = new CornerRadius(Math.Min(14, s.IconSize * 0.3));
        _gap.BorderThickness = new Thickness(1.5);
        _gap.SetResourceReference(Border.BorderBrushProperty, "Accent");
        _gap.SetResourceReference(Border.BackgroundProperty, "AccentSoft");
        _gap.Opacity = 0.55;
        // Children index: count the other items up to the target, skipping the lifted tile (and, among the apps, Start).
        int seen = 0, at = panel.Children.Count;
        for (int i = 0; i < panel.Children.Count; i++)
        {
            if (panel.Children[i] == _dragSlot || (panel == _apps && panel.Children[i] is Slot { App: null })) continue;
            if (seen == index) { at = i; break; }
            seen++;
        }
        panel.Children.Insert(at, _gap);
        double width = Math.Max(12, _gapWidth);
        if (animate) _gap.BeginAnimation(WidthProperty, new DoubleAnimation(0, width, TimeSpan.FromMilliseconds(120)) { EasingFunction = new QuadraticEase() });
        else { _gap.BeginAnimation(WidthProperty, null); _gap.Width = width; }
    }

    void RemoveGap()
    {
        (_gap.Parent as Panel)?.Children.Remove(_gap);
        _gapIndex = -1;
    }

    /// <summary>True when the pointer is well away from the bar: above it (below it for a top dock) or past its ends.</summary>
    bool FarFromBar(Native.POINT pt)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var tl = _bar.PointToScreen(new Point(0, 0));
            double w = _bar.ActualWidth * dpi.DpiScaleX, h = _bar.ActualHeight * dpi.DpiScaleY;
            double reachY = 34 * dpi.DpiScaleY, reachX = 90 * dpi.DpiScaleX;
            bool outY = AtTop ? pt.Y > tl.Y + h + reachY : pt.Y < tl.Y - reachY;
            bool outX = pt.X < tl.X - reachX || pt.X > tl.X + w + reachX;
            return outY || outX;
        }
        catch { return false; }
    }

    // ───────────────────────── The floating tile and the puff ─────────────────────────

    /// <summary>A picture of the dragged tile that follows the pointer. Clicks and drops go straight through it.</summary>
    sealed class DragGhost
    {
        readonly Popup _popup;
        readonly FrameworkElement _root;
        readonly Image _img;
        readonly Border _cross;
        readonly double _w, _h;

        public DragGhost(FrameworkElement root, FrameworkElement source)
        {
            _root = root;
            _w = Math.Max(1, source.ActualWidth);
            _h = Math.Max(1, source.ActualHeight);
            var dpi = VisualTreeHelper.GetDpi(source);
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(_w * dpi.DpiScaleX), (int)Math.Ceiling(_h * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                dc.DrawRectangle(new VisualBrush(source) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, _w, _h) }, null, new Rect(0, 0, _w, _h));
            bmp.Render(dv);
            bmp.Freeze();
            _img = new Image { Source = bmp, Width = _w, Height = _h, Opacity = 0.92 };
            var x = Ui.Glyph("", 9, "OnAccent");
            x.HorizontalAlignment = HorizontalAlignment.Center;
            _cross = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Child = x, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -8, -8, 0), Visibility = Visibility.Collapsed };
            _cross.SetResourceReference(Border.BackgroundProperty, "Bad");
            var grid = new Grid { IsHitTestVisible = false, Margin = new Thickness(10), Children = { _img, _cross } };
            grid.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.4, Direction = 270 };
            _popup = new Popup { AllowsTransparency = true, PlacementTarget = root, Placement = PlacementMode.Relative, Child = grid, IsHitTestVisible = false };
            _popup.Opened += (_, _) =>
            {
                if (PresentationSource.FromVisual(grid) is HwndSource src)
                    Native.AddExStyle(src.Handle, Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE);
            };
        }

        public void Move(Native.POINT pt, bool removing, bool faded)
        {
            try
            {
                var p = _root.PointFromScreen(new Point(pt.X, pt.Y));
                _popup.HorizontalOffset = p.X - _w / 2 - 10;
                _popup.VerticalOffset = p.Y - _h / 2 - 10;
            }
            catch { return; }
            _cross.Visibility = removing ? Visibility.Visible : Visibility.Collapsed;
            _img.Opacity = removing || faded ? 0.55 : 0.92;
            if (!_popup.IsOpen) _popup.IsOpen = true;
        }

        public void Close() => _popup.IsOpen = false;
    }

    /// <summary>A small burst where a tile was taken off the dock.</summary>
    void Puff(Native.POINT pt)
    {
        Point at;
        try { at = _root.PointFromScreen(new Point(pt.X, pt.Y)); } catch { return; }
        const double size = 90;
        var canvas = new Canvas { Width = size, Height = size, IsHitTestVisible = false };
        var duration = TimeSpan.FromMilliseconds(420);
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var ring = new Shapes.Ellipse { Width = size * 0.5, Height = size * 0.5, StrokeThickness = 2.5 };
        ring.SetResourceReference(Shapes.Shape.StrokeProperty, "Card.Text");
        Canvas.SetLeft(ring, size / 4); Canvas.SetTop(ring, size / 4);
        canvas.Children.Add(ring);
        var grow = new ScaleTransform(0.3, 0.3, size / 4, size / 4);
        ring.RenderTransform = grow;
        grow.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.3, 1.5, duration) { EasingFunction = ease });
        grow.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.3, 1.5, duration) { EasingFunction = ease });
        for (int i = 0; i < 8; i++)
        {
            double a = i * Math.PI / 4 + 0.3;
            var dot = new Shapes.Ellipse { Width = 7, Height = 7 };
            dot.SetResourceReference(Shapes.Shape.FillProperty, i % 2 == 0 ? "Card.Text" : "Accent");
            Canvas.SetLeft(dot, size / 2 - 3.5); Canvas.SetTop(dot, size / 2 - 3.5);
            var move = new TranslateTransform();
            dot.RenderTransform = move;
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, Math.Cos(a) * size * 0.42, duration) { EasingFunction = ease });
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, Math.Sin(a) * size * 0.42, duration) { EasingFunction = ease });
            canvas.Children.Add(dot);
        }
        canvas.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, duration) { BeginTime = TimeSpan.FromMilliseconds(60) });
        var popup = new Popup
        {
            AllowsTransparency = true,
            PlacementTarget = _root,
            Placement = PlacementMode.Relative,
            HorizontalOffset = at.X - size / 2,
            VerticalOffset = at.Y - size / 2,
            Child = canvas,
            IsHitTestVisible = false,
        };
        popup.IsOpen = true;
        var close = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(520) };
        close.Tick += (_, _) => { close.Stop(); popup.IsOpen = false; };
        close.Start();
    }
}
