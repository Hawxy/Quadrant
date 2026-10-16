using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Client.Video;

namespace Quadrant.Client.Views.Overlay;

internal enum MetricsMode
{
    Off,
    Compact,
    Detailed,
}

internal enum ButtonEdge
{
    Top,
    Right,
    Bottom,
    Left,
}

/// <summary>An entry in the overlay menu.</summary>
internal sealed class MenuItem
{
    public string Text { get; init; } = "";

    /// <summary>A Segoe Fluent Icons glyph.</summary>
    public string? Icon { get; init; }

    /// <summary>A shortcut shown on the right.</summary>
    public string? Hint { get; init; }

    public bool Checked { get; init; }

    public bool Enabled { get; init; } = true;

    public bool Danger { get; init; }

    public bool IsSeparator { get; private init; }

    /// <summary>Runs on the window thread after the menu closes.</summary>
    public Action? Invoke { get; init; }

    public Func<IReadOnlyList<MenuItem>>? Submenu { get; init; }

    public static MenuItem Separator() => new() { IsSeparator = true, Enabled = false };
}

/// <summary>
/// What a stream window draws over the picture: a floating button that can be dragged to any edge, the menu it
/// opens (with submenus, by mouse or keyboard), a metrics bar along the top, and short notices. Input and layout
/// happen on the window thread and drawing on the render thread, both under one lock; positions are in the window's
/// client pixels.
/// </summary>
internal sealed class StreamOverlay : IFrameOverlay
{
    private const float ButtonSize = 40;
    private const float Margin = 8;
    private const float ItemHeight = 36;
    private const float SeparatorHeight = 9;
    private const float PanelPadding = 4;
    private const float PanelRadius = 8;
    private const float IconColumn = 40;
    private const float MinMenuWidth = 240;
    private const float DragThreshold = 4;
    private const string ChevronGlyph = "";
    private const string CheckGlyph = "";

    private static readonly D3DCOLORVALUE PanelColor = Color(0.125f, 0.125f, 0.125f, 0.97f);
    private static readonly D3DCOLORVALUE BorderColor = Color(1, 1, 1, 0.1f);
    private static readonly D3DCOLORVALUE HoverColor = Color(1, 1, 1, 0.08f);
    private static readonly D3DCOLORVALUE TextColor = Color(1, 1, 1, 1);
    private static readonly D3DCOLORVALUE SecondaryColor = Color(1, 1, 1, 0.62f);
    private static readonly D3DCOLORVALUE DisabledColor = Color(1, 1, 1, 0.36f);
    private static readonly D3DCOLORVALUE DangerColor = Color(1, 0.6f, 0.64f, 1);
    private static readonly D3DCOLORVALUE AccentColor = Color(0.376f, 0.804f, 1, 1);
    private static readonly D3DCOLORVALUE ButtonColor = Color(0.125f, 0.125f, 0.125f, 0.8f);
    private static readonly D3DCOLORVALUE ButtonHoverColor = Color(0.2f, 0.2f, 0.2f, 0.92f);
    private static readonly D3DCOLORVALUE BarColor = Color(0, 0, 0, 0.62f);

    private readonly Lock _lock = new();
    private readonly OverlayPreferences _preferences;
    private readonly Func<IReadOnlyList<MenuItem>> _buildMenu;
    private readonly Action _redraw;
    private readonly List<Panel> _panels = [];
    private readonly Dictionary<D3DCOLORVALUE, IComObject<ID2D1SolidColorBrush>> _brushes = [];
    private object? _brushContext;
    private int _width = 1;
    private int _height = 1;
    private float _scale = 1;
    private volatile bool _menuOpen;
    private bool _hoverButton;
    private bool _pressingButton;
    private bool _dragging;
    private float _pressX;
    private float _pressY;
    private float _dragX;
    private float _dragY;
    private int _pressedPanel = -1;
    private int _pressedItem = -1;
    private int _lastMouseX = -1;
    private int _lastMouseY = -1;
    private string[] _metricsLines = [];
    private string[]? _rowsSource;
    private float _rowsMaxWidth;
    private float _rowsScale;
    private string[] _rows = [];
    private float _rowsWidth;
    private float _barBottom;
    private string? _notice;
    private long _noticeUntil;
    private string? _measuredNotice;
    private float _measuredNoticeScale;
    private float _noticeWidth;
    private int _dirty;
    private int _drawnVersion;

    public StreamOverlay(OverlayPreferences preferences, Func<IReadOnlyList<MenuItem>> buildMenu, Action redraw)
    {
        _preferences = preferences;
        _drawnVersion = preferences.Version;
        _buildMenu = buildMenu;
        _redraw = redraw;
    }

    /// <summary>The menu opened or closed; raised on the window thread.</summary>
    public event Action<bool>? MenuChanged;

    public bool MenuOpen => _menuOpen;

    public MetricsMode Metrics
    {
        get => _preferences.Metrics;
        set
        {
            _preferences.Metrics = value;
            Changed();
        }
    }

    public bool IsVisible => !_preferences.ButtonHidden || _menuOpen || _preferences.Metrics != MetricsMode.Off || Volatile.Read(ref _notice) is not null;

    /// <summary>Window thread.</summary>
    public void SetClientSize(int width, int height, float scale)
    {
        lock (_lock)
        {
            _width = Math.Max(width, 1);
            _height = Math.Max(height, 1);
            _scale = scale;
            if (_menuOpen)
                LayOutPanels();
        }

        Changed();
    }

    /// <summary>Shows a line of text in the middle of the top edge for a few seconds; any thread.</summary>
    public void ShowNotice(string text, TimeSpan duration)
    {
        lock (_lock)
        {
            _notice = text;
            _noticeUntil = Environment.TickCount64 + (long)duration.TotalMilliseconds;
        }

        Changed();
    }

    /// <summary>The metrics bar's lines; any thread.</summary>
    public void SetMetrics(string[] lines)
    {
        lock (_lock)
            _metricsLines = lines;

        if (_preferences.Metrics != MetricsMode.Off)
            Changed();
    }

    /// <summary>True once after anything changed that needs the window drawn again, here or in another window; render thread.</summary>
    public bool TakeRedraw()
    {
        if (_preferences.Version != Volatile.Read(ref _drawnVersion))
            return true;

        if (Volatile.Read(ref _notice) is not null && Environment.TickCount64 > Volatile.Read(ref _noticeUntil))
        {
            lock (_lock)
                _notice = null;

            return true;
        }

        return Interlocked.Exchange(ref _dirty, 0) != 0;
    }

    /// <summary>Window thread. True when the overlay takes the mouse instead of the host.</summary>
    public bool OnMouseMove(int x, int y)
    {
        bool consumed;
        lock (_lock)
        {
            consumed = MouseMoveLocked(x, y);
        }

        return consumed;
    }

    /// <summary>Window thread. True when the press belongs to the overlay, which then gets its release too.</summary>
    public bool OnLeftDown(int x, int y)
    {
        var closed = false;
        lock (_lock)
        {
            if (_menuOpen)
            {
                var (panel, item) = HitItem(x, y);
                if (panel >= 0)
                {
                    (_pressedPanel, _pressedItem) = (panel, item);
                    return true;
                }

                if (_panels.Any(p => p.Bounds.Contains(x, y)))
                    return true;

                // A click outside only closes the menu.
                if (!ButtonBounds().Contains(x, y))
                {
                    CloseMenuLocked();
                    closed = true;
                }
            }

            if (!closed && !_preferences.ButtonHidden && ButtonBounds().Contains(x, y))
            {
                _pressingButton = true;
                (_pressX, _pressY) = (x, y);
                return true;
            }
        }

        if (!closed)
            return false;

        Finish(false, null);
        return true;
    }

    /// <summary>Window thread: the release of a press <see cref="OnLeftDown"/> took.</summary>
    public void OnLeftUp(int x, int y)
    {
        Action? action = null;
        bool? menu = null;
        lock (_lock)
        {
            if (_pressingButton)
            {
                _pressingButton = false;
                if (_dragging)
                {
                    _dragging = false;
                    Snap(x, y);
                }
                else
                {
                    menu = ToggleMenuLocked(hoverFirst: false);
                }
            }
            else if (_pressedItem >= 0)
            {
                var pressed = (_pressedPanel, _pressedItem);
                (_pressedPanel, _pressedItem) = (-1, -1);
                if (HitItem(x, y) == pressed)
                    action = ActivateLocked(pressed.Item1, pressed.Item2, out menu);
            }
        }

        Finish(menu, action);
    }

    /// <summary>Window thread: any other button or the wheel. True when the overlay swallows it (the menu is open).</summary>
    public bool OnOtherInput(bool closeMenu)
    {
        if (!_menuOpen)
            return false;

        if (closeMenu)
            CloseMenu();

        return true;
    }

    /// <summary>Window thread: whether the local arrow should show instead of the host's cursor.</summary>
    public bool WantsCursor(int x, int y)
    {
        lock (_lock)
            return _menuOpen || _pressingButton || (!_preferences.ButtonHidden && ButtonBounds().Contains(x, y));
    }

    /// <summary>Window thread: opens the menu from the keyboard, showing the button again if it was hidden.</summary>
    public void ToggleMenuFromKeyboard()
    {
        bool open;
        lock (_lock)
        {
            _preferences.ButtonHidden = false;
            open = ToggleMenuLocked(hoverFirst: true);
        }

        Finish(open, null);
    }

    public void CloseMenu()
    {
        lock (_lock)
        {
            if (!_menuOpen)
                return;

            CloseMenuLocked();
        }

        Finish(false, null);
    }

    public void SetButtonHidden(bool hidden)
    {
        _preferences.ButtonHidden = hidden;
        Changed();
    }

    /// <summary>Window thread, while the menu is open: arrows, Enter, Space and Escape.</summary>
    public void OnKey(uint virtualKey)
    {
        Action? action = null;
        bool? menu = null;
        lock (_lock)
        {
            if (!_menuOpen || _panels.Count == 0)
                return;

            var panel = _panels[^1];
            var key = (VIRTUAL_KEY)virtualKey;
            switch (key)
            {
                case VIRTUAL_KEY.VK_ESCAPE when _panels.Count == 1:
                    CloseMenuLocked();
                    menu = false;
                    break;
                case VIRTUAL_KEY.VK_ESCAPE or VIRTUAL_KEY.VK_LEFT:
                    if (_panels.Count > 1)
                        _panels.RemoveAt(_panels.Count - 1);

                    break;
                case VIRTUAL_KEY.VK_UP or VIRTUAL_KEY.VK_DOWN:
                    panel.Hover = NextEnabled(panel, panel.Hover, key == VIRTUAL_KEY.VK_DOWN ? 1 : -1);
                    break;
                case VIRTUAL_KEY.VK_RIGHT when panel.Hover >= 0 && panel.Items[panel.Hover].Submenu is not null:
                    OpenSubmenu(_panels.Count - 1, panel.Hover);
                    _panels[^1].Hover = NextEnabled(_panels[^1], -1, 1);
                    break;
                case VIRTUAL_KEY.VK_RETURN or VIRTUAL_KEY.VK_SPACE when panel.Hover >= 0:
                    action = ActivateLocked(_panels.Count - 1, panel.Hover, out menu);
                    if (menu is null && _panels.Count > 0)
                        _panels[^1].Hover = Math.Max(_panels[^1].Hover, NextEnabled(_panels[^1], -1, 1));

                    break;
            }
        }

        Finish(menu, action);
    }

    public void Draw(ID2D1DeviceContext context, float width, float height)
    {
        lock (_lock)
        {
            Volatile.Write(ref _drawnVersion, _preferences.Version);
            if (!ReferenceEquals(_brushContext, context))
            {
                foreach (var brush in _brushes.Values)
                    brush.Dispose();

                _brushes.Clear();
                _brushContext = context;
            }

            _barBottom = 0;
            if (_preferences.Metrics != MetricsMode.Off && _metricsLines.Length > 0)
                DrawMetrics(context, width);

            if (_notice is { } notice)
                DrawNotice(context, width, notice);

            if (!_preferences.ButtonHidden || _menuOpen)
                DrawButton(context);

            foreach (var panel in _panels)
                DrawPanel(context, panel);
        }
    }

    private bool MouseMoveLocked(int x, int y)
    {
        var changed = false;
        try
        {
            var moved = (x, y) != (_lastMouseX, _lastMouseY);
            (_lastMouseX, _lastMouseY) = (x, y);

            if (_pressingButton)
            {
                if (!_dragging && MathF.Abs(x - _pressX) + MathF.Abs(y - _pressY) > DragThreshold * _scale)
                    _dragging = true;

                if (_dragging)
                {
                    (_dragX, _dragY) = (x, y);
                    changed = true;
                }

                return true;
            }

            var overButton = !_preferences.ButtonHidden && ButtonBounds().Contains(x, y);
            if (overButton != _hoverButton)
            {
                _hoverButton = overButton;
                changed = true;
            }

            if (!_menuOpen)
                return overButton;

            // Windows repeats the last position when a window changes under a still pointer; only real movement
            // takes the highlight away from the keyboard.
            if (moved)
                changed |= HoverMenu(x, y);

            return true;
        }
        finally
        {
            if (changed)
                Changed();
        }
    }

    /// <summary>Follows the pointer through the menu, opening a submenu when its item is under the pointer.</summary>
    private bool HoverMenu(int x, int y)
    {
        var (panelIndex, item) = HitItem(x, y);
        if (panelIndex < 0)
        {
            // Outside every item: forget the hover in the deepest panel only.
            var last = _panels[^1];
            if (last.Hover < 0 || last.Bounds.Contains(x, y))
                return false;

            last.Hover = -1;
            return true;
        }

        var panel = _panels[panelIndex];
        if (panel.Hover == item && (_panels.Count == panelIndex + 1 || _panels[panelIndex + 1].Parent == item))
            return false;

        panel.Hover = item;
        if (panel.Items[item].Submenu is not null && panel.Items[item].Enabled)
            OpenSubmenu(panelIndex, item);
        else if (_panels.Count > panelIndex + 1)
            _panels.RemoveRange(panelIndex + 1, _panels.Count - panelIndex - 1);

        return true;
    }

    /// <summary>Opens or closes the menu; true when it is now open.</summary>
    private bool ToggleMenuLocked(bool hoverFirst)
    {
        if (_menuOpen)
        {
            CloseMenuLocked();
            return false;
        }

        _panels.Clear();
        _panels.Add(new Panel(_buildMenu(), parent: -1));
        _menuOpen = true;
        LayOutPanels();
        if (hoverFirst)
            _panels[0].Hover = NextEnabled(_panels[0], -1, 1);

        return true;
    }

    private void CloseMenuLocked()
    {
        _menuOpen = false;
        _panels.Clear();
        (_pressedPanel, _pressedItem) = (-1, -1);
    }

    /// <summary>Opens a submenu, or returns the action of an ordinary item after closing the menu.</summary>
    private Action? ActivateLocked(int panelIndex, int itemIndex, out bool? menu)
    {
        menu = null;
        var item = _panels[panelIndex].Items[itemIndex];
        if (!item.Enabled)
            return null;

        if (item.Submenu is not null)
        {
            OpenSubmenu(panelIndex, itemIndex);
            return null;
        }

        CloseMenuLocked();
        menu = false;
        return item.Invoke;
    }

    private void OpenSubmenu(int panelIndex, int itemIndex)
    {
        if (_panels.Count > panelIndex + 1)
            _panels.RemoveRange(panelIndex + 1, _panels.Count - panelIndex - 1);

        _panels.Add(new Panel(_panels[panelIndex].Items[itemIndex].Submenu!(), itemIndex));
        LayOutPanels();
    }

    private void Finish(bool? menu, Action? action)
    {
        if (menu is { } open)
            MenuChanged?.Invoke(open);

        action?.Invoke();
        Changed();
    }

    private void Changed()
    {
        Interlocked.Exchange(ref _dirty, 1);
        _redraw();
    }

    private static int NextEnabled(Panel panel, int from, int step)
    {
        var count = panel.Items.Count;
        for (var i = 1; i <= count; i++)
        {
            var index = ((from + (i * step)) % count + count) % count;
            if (panel.Items[index].Enabled)
                return index;
        }

        return -1;
    }

    private (int Panel, int Item) HitItem(float x, float y)
    {
        for (var p = _panels.Count - 1; p >= 0; p--)
        {
            var panel = _panels[p];
            if (!panel.Bounds.Contains(x, y))
                continue;

            for (var i = 0; i < panel.ItemBounds.Length; i++)
            {
                if (!panel.Items[i].IsSeparator && panel.ItemBounds[i].Contains(x, y))
                    return (p, i);
            }
        }

        return (-1, -1);
    }

    private Rect ButtonBounds()
    {
        var size = ButtonSize * _scale;
        var margin = Margin * _scale;
        if (_dragging)
        {
            var left = Math.Clamp(_dragX - (size / 2), 0, Math.Max(_width - size, 0));
            var top = Math.Clamp(_dragY - (size / 2), 0, Math.Max(_height - size, 0));
            return new Rect(left, top, left + size, top + size);
        }

        var (edge, offset) = _preferences.Button;
        var alongX = margin + (offset * Math.Max(_width - size - (2 * margin), 0));
        var alongY = margin + (offset * Math.Max(_height - size - (2 * margin), 0));
        var (x, y) = edge switch
        {
            ButtonEdge.Top => (alongX, margin),
            ButtonEdge.Bottom => (alongX, _height - size - margin),
            ButtonEdge.Left => (margin, alongY),
            _ => (_width - size - margin, alongY),
        };
        return new Rect(x, y, x + size, y + size);
    }

    /// <summary>Drops the dragged button on the nearest edge.</summary>
    private void Snap(float x, float y)
    {
        var distances = new[] { y, _width - x, _height - y, x };
        var edge = (ButtonEdge)Array.IndexOf(distances, distances.Min());
        var size = ButtonSize * _scale;
        var margin = Margin * _scale;
        var offset = edge is ButtonEdge.Top or ButtonEdge.Bottom
            ? Math.Clamp((x - (size / 2) - margin) / Math.Max(_width - size - (2 * margin), 1), 0, 1)
            : Math.Clamp((y - (size / 2) - margin) / Math.Max(_height - size - (2 * margin), 1), 0, 1);
        _preferences.Button = new ButtonPlacement(edge, offset);
    }

    /// <summary>Sizes each open panel to its text and places it beside the button or its parent item, inside the window.</summary>
    private void LayOutPanels()
    {
        var s = _scale;
        var margin = Margin * s;
        for (var p = 0; p < _panels.Count; p++)
        {
            var panel = _panels[p];
            var width = panel.Width(s);
            var height = 2 * PanelPadding * s;
            foreach (var item in panel.Items)
                height += (item.IsSeparator ? SeparatorHeight : ItemHeight) * s;

            float left, top;
            if (p == 0)
            {
                var button = ButtonBounds();
                var gap = 4 * s;
                (left, top) = _preferences.Button.Edge switch
                {
                    ButtonEdge.Top => (button.Left, button.Bottom + gap),
                    ButtonEdge.Bottom => (button.Left, button.Top - gap - height),
                    ButtonEdge.Left => (button.Right + gap, button.Top),
                    _ => (button.Left - gap - width, button.Top),
                };
            }
            else
            {
                var parent = _panels[p - 1];
                var anchor = parent.ItemBounds[panel.Parent];
                left = parent.Bounds.Right + (2 * s);
                if (left + width > _width - margin)
                    left = parent.Bounds.Left - (2 * s) - width;

                top = anchor.Top - (PanelPadding * s);
            }

            left = Math.Clamp(left, margin, Math.Max(_width - width - margin, margin));
            top = Math.Clamp(top, margin, Math.Max(_height - height - margin, margin));
            panel.Bounds = new Rect(left, top, left + width, top + height);
            panel.ItemBounds = new Rect[panel.Items.Count];
            var y = top + (PanelPadding * s);
            for (var i = 0; i < panel.Items.Count; i++)
            {
                var itemHeight = (panel.Items[i].IsSeparator ? SeparatorHeight : ItemHeight) * s;
                panel.ItemBounds[i] = new Rect(left + (PanelPadding * s), y, left + width - (PanelPadding * s), y + itemHeight);
                y += itemHeight;
            }
        }
    }

    private void DrawButton(ID2D1DeviceContext context)
    {
        var bounds = ButtonBounds();
        var s = _scale;
        var background = _hoverButton || _menuOpen || _dragging ? ButtonHoverColor : ButtonColor;
        context.FillRoundedRectangle(Rounded(bounds, 8 * s), Brush(context, background));
        context.DrawRoundedRectangle(Rounded(bounds.Inflate(-0.5f), 8 * s), Brush(context, BorderColor), 1, null!);

        // Four squares, one per quadrant, the top-left one in the accent colour.
        var tile = 7 * s;
        var gap = 3 * s;
        var left = bounds.Left + ((bounds.Width - (2 * tile) - gap) / 2);
        var top = bounds.Top + ((bounds.Height - (2 * tile) - gap) / 2);
        for (var row = 0; row < 2; row++)
        {
            for (var column = 0; column < 2; column++)
            {
                var x = left + (column * (tile + gap));
                var y = top + (row * (tile + gap));
                context.FillRoundedRectangle(Rounded(new Rect(x, y, x + tile, y + tile), 2 * s), Brush(context, row + column == 0 ? AccentColor : TextColor));
            }
        }
    }

    private void DrawPanel(ID2D1DeviceContext context, Panel panel)
    {
        var s = _scale;
        context.FillRoundedRectangle(Rounded(panel.Bounds, PanelRadius * s), Brush(context, PanelColor));
        context.DrawRoundedRectangle(Rounded(panel.Bounds.Inflate(-0.5f), PanelRadius * s), Brush(context, BorderColor), 1, null!);
        for (var i = 0; i < panel.Items.Count; i++)
        {
            var item = panel.Items[i];
            var bounds = panel.ItemBounds[i];
            if (item.IsSeparator)
            {
                var middle = MathF.Round((bounds.Top + bounds.Bottom) / 2);
                context.FillRectangle(new Rect(bounds.Left - (PanelPadding * s), middle, bounds.Right + (PanelPadding * s), middle + 1).ToD2D(), Brush(context, BorderColor));
                continue;
            }

            if (i == panel.Hover && item.Enabled)
                context.FillRoundedRectangle(Rounded(bounds, 4 * s), Brush(context, HoverColor));

            var color = !item.Enabled ? DisabledColor : item.Danger ? DangerColor : TextColor;
            var icon = item.Checked ? CheckGlyph : item.Icon;
            if (icon is not null)
                DrawText(context, icon, TextStyle.Icon, new Rect(bounds.Left, bounds.Top, bounds.Left + (IconColumn * s), bounds.Bottom), item.Checked ? AccentColor : color);

            var textLeft = bounds.Left + (IconColumn * s);
            DrawText(context, item.Text, TextStyle.Body, new Rect(textLeft, bounds.Top, bounds.Right, bounds.Bottom), color);
            var right = bounds.Right - (12 * s);
            if (item.Submenu is not null)
            {
                DrawText(context, ChevronGlyph, TextStyle.Icon, new Rect(right - (16 * s), bounds.Top, right, bounds.Bottom), item.Enabled ? SecondaryColor : DisabledColor);
                right -= 24 * s;
            }

            if (item.Hint is not null)
                DrawText(context, item.Hint, TextStyle.Hint, new Rect(textLeft, bounds.Top, right, bounds.Bottom), item.Enabled ? SecondaryColor : DisabledColor);
        }
    }

    private void DrawMetrics(ID2D1DeviceContext context, float width)
    {
        var s = _scale;
        var lineHeight = 18 * s;
        var padding = 12 * s;
        var (rows, textWidth) = MetricsRows(width - (2 * (padding + (Margin * s))));
        var barWidth = textWidth + (2 * padding);
        var left = (width - barWidth) / 2;

        // Below the button when it sits on the top edge under the bar.
        var button = ButtonBounds();
        var top = !_preferences.ButtonHidden && _preferences.Button.Edge == ButtonEdge.Top && button.Right > left && button.Left < left + barWidth ? button.Bottom + (4 * s) : 0;
        var bounds = new Rect(left, top, left + barWidth, top + (rows.Length * lineHeight) + (8 * s));
        _barBottom = bounds.Bottom;
        context.FillRoundedRectangle(Rounded(bounds, 6 * s), Brush(context, BarColor));
        for (var i = 0; i < rows.Length; i++)
        {
            var rowTop = top + (4 * s) + (i * lineHeight);
            DrawText(context, rows[i], TextStyle.Metrics, new Rect(bounds.Left, rowTop, bounds.Right, rowTop + lineHeight), TextColor);
        }
    }

    /// <summary>
    /// The metrics lines broken at their " · " separators to fit <paramref name="maxWidth"/>, with the widest row's
    /// width. Kept until the lines, the width or the scale change, since measuring text is not free.
    /// </summary>
    private (string[] Rows, float Width) MetricsRows(float maxWidth)
    {
        if (ReferenceEquals(_rowsSource, _metricsLines) && _rowsMaxWidth == maxWidth && _rowsScale == _scale)
            return (_rows, _rowsWidth);

        var rows = new List<string>();
        var widest = 0f;
        foreach (var line in _metricsLines)
        {
            var row = "";
            foreach (var part in line.Split(" · "))
            {
                var candidate = row.Length == 0 ? part : $"{row} · {part}";
                if (row.Length > 0 && OverlayText.Measure(candidate, TextStyle.Metrics, _scale) > maxWidth)
                {
                    rows.Add(row);
                    row = part;
                }
                else
                {
                    row = candidate;
                }
            }

            rows.Add(row);
        }

        foreach (var row in rows)
            widest = Math.Max(widest, OverlayText.Measure(row, TextStyle.Metrics, _scale));

        (_rowsSource, _rowsMaxWidth, _rowsScale, _rows, _rowsWidth) = (_metricsLines, maxWidth, _scale, [.. rows], Math.Min(widest, Math.Max(maxWidth, 0)));
        return (_rows, _rowsWidth);
    }

    private void DrawNotice(ID2D1DeviceContext context, float width, string notice)
    {
        var s = _scale;
        if (!ReferenceEquals(notice, _measuredNotice) || _measuredNoticeScale != s)
            (_measuredNotice, _measuredNoticeScale, _noticeWidth) = (notice, s, OverlayText.Measure(notice, TextStyle.Body, s));

        var noticeWidth = Math.Min(_noticeWidth + (32 * s), width - (2 * Margin * s));
        var left = (width - noticeWidth) / 2;
        var top = _barBottom + (16 * s);
        var bounds = new Rect(left, top, left + noticeWidth, top + (36 * s));
        context.FillRoundedRectangle(Rounded(bounds, PanelRadius * s), Brush(context, PanelColor));
        context.DrawRoundedRectangle(Rounded(bounds.Inflate(-0.5f), PanelRadius * s), Brush(context, BorderColor), 1, null!);
        DrawText(context, notice, TextStyle.Body, new Rect(left + (16 * s), top, bounds.Right - (16 * s), bounds.Bottom), TextColor);
    }

    private unsafe void DrawText(ID2D1DeviceContext context, string text, TextStyle style, Rect bounds, D3DCOLORVALUE color)
    {
        fixed (char* chars = text)
        {
            context.DrawText(
                new PWSTR((nint)chars), (uint)text.Length, OverlayText.Format(style, _scale), bounds.ToD2D(), Brush(context, color),
                D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_CLIP, DWRITE_MEASURING_MODE.DWRITE_MEASURING_MODE_NATURAL);
        }
    }

    private ID2D1SolidColorBrush Brush(ID2D1DeviceContext context, D3DCOLORVALUE color)
    {
        if (!_brushes.TryGetValue(color, out var brush))
        {
            context.CreateSolidColorBrush(color, 0, out var created).ThrowOnError();
            brush = new ComObject<ID2D1SolidColorBrush>(created);
            _brushes[color] = brush;
        }

        return brush.Object;
    }

    private static D2D1_ROUNDED_RECT Rounded(Rect bounds, float radius) => new() { rect = bounds.ToD2D(), radiusX = radius, radiusY = radius };

    private static D3DCOLORVALUE Color(float r, float g, float b, float a) => new() { r = r, g = g, b = b, a = a };

    private readonly record struct Rect(float Left, float Top, float Right, float Bottom)
    {
        public float Width => Right - Left;

        public float Height => Bottom - Top;

        public bool Contains(float x, float y) => x >= Left && x < Right && y >= Top && y < Bottom;

        public Rect Inflate(float by) => new(Left - by, Top - by, Right + by, Bottom + by);

        public D2D_RECT_F ToD2D() => new() { left = Left, top = Top, right = Right, bottom = Bottom };
    }

    private sealed class Panel(IReadOnlyList<MenuItem> items, int parent)
    {
        private float _width;
        private float _widthScale;

        public IReadOnlyList<MenuItem> Items { get; } = items;

        /// <summary>The item in the previous panel that opened this one.</summary>
        public int Parent { get; } = parent;

        public Rect Bounds { get; set; }

        public Rect[] ItemBounds { get; set; } = [];

        public int Hover { get; set; } = -1;

        /// <summary>The width that fits every item, measured once per scale.</summary>
        public float Width(float scale)
        {
            if (_widthScale == scale)
                return _width;

            var width = MinMenuWidth * scale;
            foreach (var item in Items)
            {
                if (item.IsSeparator)
                    continue;

                var hint = item.Hint is null ? 0 : OverlayText.Measure(item.Hint, TextStyle.Hint, scale) + (24 * scale);
                width = Math.Max(width, (IconColumn * scale) + OverlayText.Measure(item.Text, TextStyle.Body, scale) + hint + (36 * scale));
            }

            (_width, _widthScale) = (width, scale);
            return width;
        }
    }
}
