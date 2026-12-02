using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Perch.Core;
using Perch.Widgets;

namespace Perch.Dock;

/// <summary>
/// The panel above the dock in edit mode: every widget drawn as a live tile, grouped by category.
/// Drag a tile onto the dock (or click it) to add it; hover one to see its card.
/// The preview widgets are real widgets with their own data, so they're thrown away when the panel closes.
/// </summary>
public sealed class WidgetGallery
{
    /// <summary>The preview widgets' host: they can't open cards or bounce, and they're never on the dock.</summary>
    sealed class PreviewHost(WidgetGallery gallery, IntPtr handle) : IDockHost
    {
        public IntPtr Handle => handle;
        public bool AtTop => Settings.Current.Edge == "top";
        public void ToggleCard(Widget w) { }
        public void OpenCard(Widget w) { }
        public void CloseCard() { }
        public void RefreshCard(Widget w) => gallery.RefreshPeek(w);
        public void Remove(Widget w) { }
        public void Bounce(FrameworkElement e) { }
    }

    sealed record Cell(string Id, string Name, string Description, string Category, Border View, TextBlock State, Widget? Preview, FrameworkElement Tile);

    readonly DockWindow? _dock; // null only for the debug render check
    readonly List<Widget> _previews = [];
    readonly List<Cell> _cells = [];
    readonly List<(string Category, UIElement Header, WrapPanel Panel)> _sections = [];
    readonly DispatcherTimer _tick = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _peekDelay = new() { Interval = TimeSpan.FromMilliseconds(650) };
    readonly PreviewHost _host;
    Popup? _peek;
    Cell? _peekCell, _hoverCell;
    Point _press;
    Cell? _pressCell;
    string _filter = "";

    public Border View { get; }

    public WidgetGallery(DockWindow? dock, double width, double height)
    {
        _dock = dock;
        _host = new PreviewHost(this, dock?.Handle ?? IntPtr.Zero);

        var hint = Ui.Wrap(Ui.Dim("Drag a widget onto the dock, or click it to add it. Drag a tile up off the dock, or click its ✕, to remove it. Drag tiles along the dock to reorder them.", 12));
        var search = Ui.Field(out var box, "", "Search widgets");
        search.Width = 220;
        box.TextChanged += (_, _) => { _filter = box.Text.Trim(); ApplyFilter(); };
        var done = Ui.Button("Done", () => dock?.ExitEditMode(), "Primary");
        done.Margin = new Thickness(10, 0, 0, 0);
        var title = Ui.Text("Edit dock", 17, FontWeights.SemiBold);
        title.FontFamily = (FontFamily)Application.Current.Resources["F.Display"];
        var top = Ui.Line(title, Ui.Row(0, search, done));
        hint.Margin = new Thickness(0, 6, 0, 10);

        var body = new StackPanel();
        Fill(body);
        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Height = Math.Max(120, height - 96),
        };

        var content = Ui.Col(0, top, hint, scroll);
        View = Ui.Card(content, width);
        // Cards are slightly see-through; this panel is big and sits over whatever is open, so it's solid.
        var fill = Theme.ColorOf("Card.Fill");
        View.Background = new SolidColorBrush(Color.FromRgb(fill.R, fill.G, fill.B));
        // Dock tiles dragged onto the panel are taken off the dock; let the drag know it may drop here.
        View.AllowDrop = true;
        View.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DockWindow.SlotFormat) ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        };
        View.Drop += (_, e) => e.Handled = true; // the dock removes the tile once the drag ends

        _tick.Tick += (_, _) => { foreach (var w in _previews) { try { w.Tick(); } catch { } } };
        _tick.Start();
        _peekDelay.Tick += (_, _) => { _peekDelay.Stop(); ShowPeek(); };
        RefreshOnDock();
    }

    void Fill(StackPanel body)
    {
        var catalogue = WidgetRegistry.Catalogue();
        foreach (var cat in WidgetRegistry.Categories)
        {
            var panel = new WrapPanel { Orientation = Orientation.Horizontal };
            if (cat == "Essentials") panel.Children.Add(MakeCell("apps", "Apps", "Pinned apps and open windows, like the taskbar.", cat, null, AppsTile()).View);
            foreach (var w in catalogue.Where(w => w.Category == cat))
            {
                FrameworkElement tile;
                try
                {
                    w.Host = _host;
                    tile = w.Tile;
                    _previews.Add(w);
                }
                catch (Exception ex) { App.Log(ex); try { w.Detach(); } catch { } continue; }
                panel.Children.Add(MakeCell(w.Id, w.Name, w.Description, cat, w, tile).View);
            }
            // Widgets that were only made to be listed, not shown, still let go of what they subscribed to.
            if (panel.Children.Count == 0) continue;
            var header = Ui.Text(cat.ToUpperInvariant(), 11.5, FontWeights.SemiBold, "Card.Dim");
            header.Margin = new Thickness(4, _sections.Count == 0 ? 0 : 12, 0, 4);
            body.Children.Add(header);
            body.Children.Add(panel);
            _sections.Add((cat, header, panel));
        }
        foreach (var w in catalogue.Where(w => !_previews.Contains(w))) { try { w.Detach(); } catch { } }
    }

    /// <summary>The Apps item isn't a widget; it gets a simple tile of its own.</summary>
    static FrameworkElement AppsTile()
    {
        double size = Settings.Current.IconSize;
        var glyph = Ui.Glyph("", 19 * size / 44, "Dock.Text");
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        var b = new Border { Width = size * 2.2, Height = size, CornerRadius = new CornerRadius(Math.Min(14, size * 0.3)), BorderThickness = new Thickness(1), Child = glyph };
        b.SetResourceReference(Border.BackgroundProperty, "Tile.Fill");
        b.SetResourceReference(Border.BorderBrushProperty, "Tile.Stroke");
        return b;
    }

    Cell MakeCell(string id, string name, string description, string category, Widget? preview, FrameworkElement tile)
    {
        var holder = new Border { Child = tile, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left };
        var label = Ui.Text(name, 12.5);
        var state = Ui.Text("", 11, null, "Accent");
        var view = new Border
        {
            Padding = new Thickness(10, 10, 10, 8),
            Margin = new Thickness(0, 0, 6, 6),
            CornerRadius = new CornerRadius(12),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = Ui.Col(6, holder, Ui.Row(6, label, state)),
            MaxWidth = 420,
        };
        var cell = new Cell(id, name, description, category, view, state, preview, tile);
        view.MouseEnter += (_, _) =>
        {
            view.SetResourceReference(Border.BackgroundProperty, "Card.Hover");
            _hoverCell = cell;
            if (cell.Preview != null) { _peekDelay.Stop(); _peekDelay.Start(); }
        };
        view.MouseLeave += (_, _) =>
        {
            view.Background = Brushes.Transparent;
            if (_hoverCell == cell) _hoverCell = null;
            _peekDelay.Stop();
            ClosePeek();
        };
        view.PreviewMouseLeftButtonDown += (_, e) => { _press = e.GetPosition(View); _pressCell = cell; };
        view.PreviewMouseMove += (_, e) =>
        {
            if (_pressCell != cell || e.LeftButton != MouseButtonState.Pressed) return;
            var p = e.GetPosition(View);
            if (Math.Abs(p.X - _press.X) < 6 && Math.Abs(p.Y - _press.Y) < 6) return;
            _pressCell = null;
            _peekDelay.Stop();
            ClosePeek();
            _dock?.DragNewWidget(view, cell.Id, cell.Tile);
        };
        view.MouseLeftButtonUp += (_, e) =>
        {
            if (_pressCell != cell) return;
            _pressCell = null;
            ClosePeek();
            _dock?.AddFromGallery(cell.Id);
            e.Handled = true;
        };
        _cells.Add(cell);
        return cell;
    }

    /// <summary>Marks what's already on the dock. A divider can be added any number of times.</summary>
    public void RefreshOnDock()
    {
        var items = Settings.Current.Items;
        foreach (var c in _cells)
        {
            bool on = c.Id != "sep" && items.Contains(c.Id);
            c.State.Text = on ? "On dock" : "";
            c.View.Opacity = on ? 0.6 : 1;
            c.View.ToolTip = null;
        }
    }

    void ApplyFilter()
    {
        foreach (var c in _cells)
        {
            bool match = _filter.Length == 0 || c.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase) || c.Description.Contains(_filter, StringComparison.OrdinalIgnoreCase);
            c.View.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (var (_, header, panel) in _sections)
        {
            bool any = panel.Children.OfType<UIElement>().Any(x => x.Visibility == Visibility.Visible);
            header.Visibility = panel.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ───────────── Card previews on hover ─────────────

    void ShowPeek()
    {
        var cell = _hoverCell;
        if (cell?.Preview is not { } w || Mouse.LeftButton == MouseButtonState.Pressed) return;
        ClosePeek();
        FrameworkElement? content;
        w.CardOpen = true;
        try { content = w.BuildCard(); } catch (Exception ex) { App.Log(ex); content = null; }
        if (content == null) { w.CardOpen = false; return; }
        _peekCell = cell;
        _peek = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = true,
            PlacementTarget = cell.View,
            Placement = Settings.Current.Edge == "top" ? PlacementMode.Bottom : PlacementMode.Top,
            PopupAnimation = PopupAnimation.Fade,
            IsHitTestVisible = false,
            Child = Ui.Card(content, w.CardWidth),
        };
        _peek.Child.IsHitTestVisible = false;
        _peek.IsOpen = true;
    }

    void RefreshPeek(Widget w)
    {
        if (_peek == null || _peekCell?.Preview != w) return;
        try { if (w.BuildCard() is { } c) _peek.Child = new Border { IsHitTestVisible = false, Child = Ui.Card(c, w.CardWidth) }; } catch { }
    }

    void ClosePeek()
    {
        if (_peek != null) { _peek.IsOpen = false; _peek = null; }
        if (_peekCell?.Preview is { } w)
        {
            w.CardOpen = false;
            try { w.OnCardClosed(); } catch { }
        }
        _peekCell = null;
    }

    /// <summary>Stops the previews and lets go of everything they subscribed to.</summary>
    public void Close()
    {
        _tick.Stop();
        _peekDelay.Stop();
        ClosePeek();
        foreach (var w in _previews) { try { w.Detach(); } catch { } }
        _previews.Clear();
    }
}
