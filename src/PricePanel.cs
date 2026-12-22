using System.Drawing.Drawing2D;
using System.Globalization;

namespace Poe2Verlay;

/// <summary>
/// The price check of gear: next to the inventory or stash, every mod of the item as a line to tick with its min / max,
/// and the cheapest offers for what is ticked. The game keeps the keyboard until the mouse goes onto the panel, and
/// gets it back when the mouse leaves, so the next item can be checked right away.
/// </summary>
internal sealed class PricePanel : Form
{
    sealed record Hit(Rectangle Area, Action? Click, Action<int>? Wheel = null, TradeListing? Listing = null);

    static readonly Color Back = Color.FromArgb(20, 18, 16), Field = Color.FromArgb(38, 35, 31), Line = Color.FromArgb(62, 57, 50),
        Hover = Color.FromArgb(46, 42, 36), OnBack = Color.FromArgb(84, 66, 26);
    static readonly TextFormatFlags Flat = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;

    static readonly (string Id, string Text)[] Statuses =
    {
        ("available", "instant + in person"), ("securable", "instant buyout"), ("online", "in person, online"), ("any", "any, also offline"),
    };
    static readonly (string Id, string Text)[] Ages = { ("", "listed any time"), ("1day", "listed ≤ 1 day"), ("3days", "listed ≤ 3 days"), ("1week", "listed ≤ 1 week") };

    readonly TradeChecker _trade;
    readonly AppSettings _s;
    readonly Func<string, double?> _divineOf;
    readonly Func<string> _league;
    readonly List<Hit> _hits = new();
    readonly TextBox _edit = new() { BorderStyle = BorderStyle.None, BackColor = Field, ForeColor = Color.White, TextAlign = HorizontalAlignment.Center, Visible = false };
    readonly ItemPreview _preview = new();
    Font _font = SystemFonts.DefaultFont, _small = SystemFonts.DefaultFont, _bold = SystemFonts.DefaultFont, _title = SystemFonts.DefaultFont;
    float _scale; // 0 = no fonts yet
    Rectangle _client;

    string _name = "", _rarity = "";
    string? _ninja, _note;
    Color _noteColor = Palette.Dim;
    PriceDb? _db;
    PriceCheck? _check;
    HashSet<CheckRow> _best = new();
    TradeResult? _result;
    bool _more, _changed, _searching;
    int _scroll, _height, _search;
    Hit? _hover;
    Action<string>? _commit;
    IntPtr _game;

    /// <summary>Something on it was clicked, typed or scrolled.</summary>
    public bool Used { get; private set; }
    /// <summary>A min / max is being typed.</summary>
    public bool Editing => _edit.Visible;
    /// <summary>The last search on the trade site, or null.</summary>
    public string? Url => _result?.Url;
    /// <summary>The game window it was opened over.</summary>
    public IntPtr Game => _game;
    /// <summary>Asked to open the current search in the trade browser.</summary>
    public event Action? OpenBrowser;

    public PricePanel(TradeChecker trade, AppSettings settings, Func<string> league, Func<string, double?> divineOf)
    {
        (_trade, _s, _league, _divineOf) = (trade, settings, league, divineOf);
        Text = "poe2verlay – price check";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        BackColor = Back;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Controls.Add(_edit);
        _edit.LostFocus += (_, _) => EndEdit(commit: true);
        _edit.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            EndEdit(commit: true);
            _ = SearchAsync(adjust: false);
        };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Like the price labels: never in the screenshots that get OCR'd.
        Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
    }

    // ---------------------------------------------------------------- what it shows

    /// <summary>Opens for an item, before anything is known about it.</summary>
    /// <param name="client">The game's client area on the screen.</param>
    public void Open(IntPtr game, Rectangle client, Point cursor, string name, string rarity, string? ninja, PriceDb? db)
    {
        EndEdit(commit: false);
        _preview.Hide();
        (_game, _client, _name, _rarity, _ninja, _db) = (game, client, name, rarity, ninja, db);
        (_check, _result, _more, _changed, _searching, _scroll, _hover) = (null, null, false, false, false, 0, null);
        _search++;
        Used = false;
        SetNote("loading trade data…", Palette.Dim);
        SetScale(Math.Clamp(client.Height / 1080f, 0.8f, 2.5f));

        // The game's side panels (inventory, stash) are 0.616 of its height wide: right beside them, off the item.
        var side = (int)(client.Height * 0.6163);
        Width = U(460);
        Left = cursor.X > client.Left + client.Width / 2
            ? Math.Max(client.Left, Math.Min(client.Right - side, cursor.X - U(30)) - Width - U(4))
            : Math.Min(client.Right - Width, Math.Max(client.Left + side, cursor.X + U(30)) + U(4));
        Top = client.Top + U(20);
        Arrange();
        if (!Visible) Show();
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOACTIVATE);
    }

    public void SetCheck(PriceCheck check)
    {
        _check = check;
        _best = check.Rows.Where(r => r.On).ToHashSet();
        SetNote(null, Palette.Dim);
        Arrange();
    }

    public void SetNote(string? text, Color color)
    {
        (_note, _noteColor) = (text, color);
        if (IsHandleCreated) Arrange();
    }

    /// <summary>Searches what is ticked and shows the cheapest offers.</summary>
    /// <param name="adjust">The first, automatic search: changes the ticks while almost nothing or far too much matches.</param>
    public async Task SearchAsync(bool adjust)
    {
        if (_check is not { } check || _searching) return;
        if (check.Category != null && !check.ByBase && !check.Ticked.Any())
        {
            // Nothing ticked: the answer would be the cheapest junk of the whole category.
            SetNote("tick at least one mod first (or pick the exact base)", Palette.Warn);
            return;
        }
        var search = ++_search;
        SetHover(null); // the offer under the mouse goes away, its preview too
        (_searching, _changed, _result) = (true, false, null);
        SetNote("searching the trade site…", Palette.Dim);
        try
        {
            var result = await _trade.SearchAsync(check, _league(), adjust);
            if (search != _search) return;
            _result = result;
            SetNote(result.Total == 0 ? "nothing listed like this: untick something or lower a min" : null, Palette.Warn);
            while (result.Listings.Count < 2 * TradeChecker.PageSize && await _trade.FetchAsync(result, _divineOf))
            {
                if (search != _search) return;
                Arrange();
            }
        }
        catch (TradeException ex)
        {
            if (search != _search) return;
            SetNote(ex.Message.Contains("browser check", StringComparison.Ordinal) && !string.IsNullOrEmpty(_s.TradeBrowserHotkey)
                ? $"pathofexile.com wants a browser check: press {_s.TradeBrowserHotkey}, pass it, close it and search again"
                : ex.Message, Palette.Warn);
        }
        catch (Exception ex)
        {
            Log.Write("price check: " + ex);
            if (search == _search) SetNote("the search failed (see the log)", Palette.Warn);
        }
        finally
        {
            if (search == _search)
            {
                _searching = false;
                Arrange();
            }
        }
    }

    /// <summary>Hides it; the game gets the keyboard back if the panel had it.</summary>
    public void Dismiss()
    {
        if (!Visible) return;
        _search++;
        _searching = false;
        EndEdit(commit: false);
        _preview.Hide();
        var front = Native.GetForegroundWindow() == Handle;
        Hide();
        if (front && _game != IntPtr.Zero) Native.SetForegroundWindow(_game);
    }

    void Changed()
    {
        _changed = true;
        Arrange();
    }

    // ---------------------------------------------------------------- drawing

    int U(float v) => (int)Math.Round(v * _scale);

    void SetScale(float scale)
    {
        if (_scale == scale) return;
        _scale = scale;
        Font F(float px, FontStyle style = FontStyle.Regular) => new("Segoe UI", px * scale, style, GraphicsUnit.Pixel);
        (_font, _small, _bold, _title) = (F(13.5f), F(12), F(13.5f, FontStyle.Bold), F(16, FontStyle.Bold));
        _edit.Font = _font;
    }

    /// <summary>Measures the content, fits the window to it and repaints.</summary>
    void Arrange()
    {
        using (var bmp = new Bitmap(1, 1))
        using (var g = Graphics.FromImage(bmp)) _height = Draw(g);
        var fit = Math.Min(_height, Math.Max(U(200), _client.Height - U(40)));
        _scroll = Math.Clamp(_scroll, 0, Math.Max(0, _height - fit));
        if (Height != fit) Height = fit;
        Invalidate();
    }

    /// <summary>The panel as a picture, at its full height (self-test).</summary>
    public Bitmap Snapshot()
    {
        var bmp = new Bitmap(Width, _height);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Back);
        var scroll = _scroll;
        _scroll = 0;
        Draw(g);
        _scroll = scroll;
        return bmp;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Back);
        Draw(e.Graphics);
        using var frame = new Pen(Line);
        e.Graphics.DrawRectangle(frame, 0, 0, Width - 1, Height - 1);
    }

    static Color RarityColor(string rarity) => rarity switch
    {
        "Unique" => Color.FromArgb(225, 130, 70), "Rare" => Color.FromArgb(245, 235, 110), "Magic" => Color.FromArgb(140, 150, 245),
        "Gem" => Color.FromArgb(60, 190, 175), _ => Palette.Text,
    };

    static Color TagColor(string tag) => tag switch
    {
        "fractured" => Color.FromArgb(200, 175, 110), "desecrated" => Color.FromArgb(130, 200, 120), "crafted" => Color.FromArgb(160, 190, 245),
        "total" => Color.FromArgb(120, 170, 200), "skill" => Color.FromArgb(60, 190, 175), _ => Palette.Dim,
    };

    static int Measure(Graphics g, string text, Font font) => TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, 0), Flat).Width;

    static void Put(Graphics g, string text, Font font, Rectangle area, Color color, TextFormatFlags more = 0) =>
        TextRenderer.DrawText(g, text, font, area, color, Flat | TextFormatFlags.EndEllipsis | more);

    void Box(Graphics g, Rectangle r, Color fill, Color border)
    {
        using var path = new GraphicsPath();
        var d = U(6);
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        using (var p = new Pen(border)) g.DrawPath(p, path);
        g.SmoothingMode = SmoothingMode.None;
    }

    bool IsHover(Rectangle area) => _hover != null && _hover.Area == area;

    /// <summary>Draws everything and notes what can be clicked. Returns the height of the content.</summary>
    int Draw(Graphics g)
    {
        _hits.Clear();
        var pad = U(12);
        var width = Width - 2 * pad;
        var y = U(9) - _scroll;

        // Item.
        var close = new Rectangle(Width - pad - U(18), y, U(20), U(22));
        Put(g, "✕", _font, close, IsHover(close) ? Palette.Text : Palette.Dim, TextFormatFlags.HorizontalCenter);
        _hits.Add(new Hit(close, Dismiss));
        Put(g, _name, _title, new Rectangle(pad, y, width - U(26), U(22)), RarityColor(_rarity));
        y += U(23);
        if (Summary() is { Length: > 0 } summary)
        {
            Put(g, summary, _small, new Rectangle(pad, y, width, U(17)), Palette.Dim);
            y += U(18);
        }
        if (_check?.Grade is { } grade)
        {
            var (text, color) = grade.Garbage ? ("GARBAGE: nothing on it that buyers pay for", Palette.Bad)
                : ($"GRADE {grade.Grade}  ·  {grade.Type}" + (grade.Missing != null ? $"  ·  {grade.Missing}" : ""),
                    grade.Grade switch { "S" => Palette.Best, "A" => Palette.Gold, "B" => Palette.Text, _ => Palette.Dim });
            Put(g, text, _bold, new Rectangle(pad, y, width, U(19)), color);
            y += U(20);
        }
        if (_ninja != null)
        {
            Put(g, _ninja, _small, new Rectangle(pad, y, width, U(17)), Palette.Dim);
            y += U(18);
        }
        y += U(5);

        if (_check is { } check)
        {
            y = DrawChips(g, pad, y, width, ItemChips(check)) + U(4);
            y = DrawRows(g, check, pad, y, width);

            // Search button and who / when / in what currency.
            y += U(6);
            var button = new Rectangle(pad, y, width, U(30));
            var hot = _changed || _result == null && !_searching;
            Box(g, button, hot ? IsHover(button) ? Color.FromArgb(150, 112, 34) : Color.FromArgb(122, 92, 28) : IsHover(button) ? Hover : Field, hot ? Palette.Gold : Line);
            Put(g, _searching ? "searching…" : _changed ? "Search with these filters" : "Search", _bold, button, hot ? Color.White : Palette.Dim, TextFormatFlags.HorizontalCenter);
            _hits.Add(new Hit(button, () => _ = SearchAsync(adjust: false)));
            y += U(36);
            y = DrawChips(g, pad, y, width, TradeChips(check)) + U(2);
        }

        if (_note != null)
        {
            var size = TextRenderer.MeasureText(g, _note, _font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, _note, _font, new Rectangle(pad, y + U(3), width, size.Height), _noteColor, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            y += size.Height + U(8);
        }
        if (_result is { Total: > 0 } result) y = DrawResult(g, result, pad, y, width);
        return y + _scroll + U(8);
    }

    string Summary()
    {
        if (_check is not { } c) return "";
        var parts = new List<string>();
        if (c.Base != null && c.Base != _name) parts.Add(c.Base);
        if (c.Item.ItemLevel is { } ilvl) parts.Add($"item level {ilvl}");
        if (c.Item.Quality is > 0 and var q) parts.Add($"{q}% quality");
        if (c.Item.Corrupted) parts.Add("corrupted");
        if (c.Item.Mirrored) parts.Add("mirrored");
        return string.Join("  ·  ", parts);
    }

    sealed record Chip(string Text, bool On, Action Click, Action<int>? Wheel = null);

    IEnumerable<Chip> ItemChips(PriceCheck c)
    {
        if (c.CanSwitchBase)
        {
            yield return new Chip("any base", !c.ByBase, () => { c.ByBase = false; Changed(); });
            yield return new Chip(c.Base!, c.ByBase, () => { c.ByBase = true; Changed(); });
        }
        if (c.ItemLevel is { } ilvl)
            yield return new Chip($"ilvl ≥ {ilvl}", c.ItemLevelOn, () => { c.ItemLevelOn = !c.ItemLevelOn; Changed(); },
                d => { c.ItemLevel = Math.Clamp(ilvl + d, 1, 100); c.ItemLevelOn = true; Changed(); });
        if (c.Quality is { } quality)
            yield return new Chip($"quality ≥ {quality}%", c.QualityOn, () => { c.QualityOn = !c.QualityOn; Changed(); },
                d => { c.Quality = Math.Clamp(quality + d, 1, 100); c.QualityOn = true; Changed(); });
        if (c.Sockets is { } sockets)
            yield return new Chip($"sockets ≥ {sockets}", c.SocketsOn, () => { c.SocketsOn = !c.SocketsOn; Changed(); },
                d => { c.Sockets = Math.Clamp(sockets + d, 1, 9); c.SocketsOn = true; Changed(); });
        if (c.Rarity is "magic" or "nonunique" && c.Item.Rarity == "Magic")
            yield return new Chip("only magic", c.Rarity == "magic", () => { c.Rarity = c.Rarity == "magic" ? "nonunique" : "magic"; Changed(); });
        yield return new Chip(c.Corrupted switch { true => "corrupted", false => "not corrupted", _ => "corrupted or not" }, c.Corrupted != null,
            () => { c.Corrupted = c.Corrupted switch { null => false, false => true, _ => null }; Changed(); });
        if (c.Rows.Count > 0)
        {
            var any = c.Rows.Any(r => r.On);
            yield return new Chip(any ? "untick all" : "tick the best", false, () =>
            {
                foreach (var r in c.Rows) r.On = !any && (_best.Count == 0 ? !r.Hidden && r.Id != null : _best.Contains(r));
                Changed();
            });
        }
    }

    IEnumerable<Chip> TradeChips(PriceCheck c)
    {
        static T Next<T>(T[] all, int at) => all[(at + 1) % all.Length];
        var status = Math.Max(0, Array.FindIndex(Statuses, x => x.Id == c.Status));
        var age = Math.Max(0, Array.FindIndex(Ages, x => x.Id == c.Listed));
        yield return new Chip(Statuses[status].Text, true, () => { c.Status = Next(Statuses, status).Id; Changed(); });
        yield return new Chip(Ages[age].Text, age > 0, () => { c.Listed = Next(Ages, age).Id; Changed(); });
        yield return new Chip("ex / div only", c.ExaltedDivineOnly, () => { c.ExaltedDivineOnly = !c.ExaltedDivineOnly; Changed(); });
    }

    int DrawChips(Graphics g, int x0, int y, int width, IEnumerable<Chip> chips)
    {
        var (x, h) = (x0, U(22));
        foreach (var chip in chips)
        {
            var w = Math.Min(width, Measure(g, chip.Text, _small) + U(16));
            if (x > x0 && x + w > x0 + width) (x, y) = (x0, y + h + U(4));
            var area = new Rectangle(x, y, w, h);
            Box(g, area, chip.On ? OnBack : IsHover(area) ? Hover : Field, chip.On ? Color.FromArgb(150, 120, 50) : Line);
            Put(g, chip.Text, _small, Rectangle.Inflate(area, -U(7), 0), chip.On ? Palette.Text : Palette.Dim, TextFormatFlags.HorizontalCenter);
            _hits.Add(new Hit(area, chip.Click, chip.Wheel));
            x += w + U(5);
        }
        return y + h + U(2);
    }

    int DrawRows(Graphics g, PriceCheck check, int pad, int y, int width)
    {
        int h = U(25), cell = U(50);
        var hidden = check.Rows.Count(r => r.Hidden && !r.On);
        foreach (var row in check.Rows)
        {
            if (row.Hidden && !row.On && !_more) continue;
            var line = new Rectangle(pad - U(6), y, width + U(12), h);
            var can = row.Id != null;
            var max = new Rectangle(pad + width - cell, y + U(2), cell, h - U(4));
            var min = max with { X = max.X - cell - U(4) };
            var label = new Rectangle(line.X, y, min.X - U(6) - line.X, h);
            if (can && IsHover(label))
            {
                using var b = new SolidBrush(Hover);
                g.FillRectangle(b, line);
            }

            var box = new Rectangle(pad, y + (h - U(14)) / 2, U(14), U(14));
            if (can) Box(g, box, row.On ? Color.FromArgb(190, 145, 45) : Field, row.On ? Palette.Gold : Line);
            if (row.On) Put(g, "✓", _small, box, Color.Black, TextFormatFlags.HorizontalCenter);

            var right = min.X - U(8);
            var tag = string.Join(" ", new[] { row.Relaxed ? row.On ? "lowered" : "too few with it" : can ? row.Tag : "not searchable", row.Tier }.Where(t => t.Length > 0));
            if (tag.Length > 0 && !IsHover(label)) // under the mouse: the whole text
            {
                var w = Measure(g, tag, _small);
                Put(g, tag, _small, new Rectangle(right - w, y, w + 1, h), row.Relaxed ? Palette.Warn : row.Tier.Length > 0 && row.Tag.Length == 0 ? TierColor(row.Tier) : TagColor(row.Tag));
                right -= w + U(6);
            }
            Put(g, row.Text, _font, new Rectangle(pad + U(21), y, right - pad - U(21), h), row.On ? Color.White : can ? Color.FromArgb(185, 182, 175) : Palette.Dim);
            if (can)
            {
                _hits.Add(new Hit(label, () => { row.On = !row.On; row.Relaxed = false; Changed(); }));
                if (row.Value != null)
                {
                    DrawNumber(g, min, "min", row, () => row.Min, v => row.Min = v);
                    DrawNumber(g, max, "max", row, () => row.Max, v => row.Max = v);
                }
            }
            y += h;
        }
        if (hidden > 0 || _more)
        {
            var toggle = new Rectangle(pad, y, width, U(21));
            Put(g, _more ? "▴  fewer filters" : $"▾  {hidden} more filter{(hidden == 1 ? "" : "s")}", _small, toggle, IsHover(toggle) ? Palette.Text : Palette.Dim);
            _hits.Add(new Hit(toggle, () => { _more = !_more; Arrange(); }));
            if (check.Rows.Any(r => r.Tier.EndsWith('%') && (!r.Hidden || r.On || _more)))
                Put(g, "% = of the best possible roll", _small, toggle, Color.FromArgb(105, 101, 94), TextFormatFlags.Right);
            y += U(22);
        }
        return y;
    }

    /// <summary>"P1" or "97%" green, "S2" or "80%" gold.</summary>
    static Color TierColor(string tier) =>
        tier.EndsWith('%') ? (int.TryParse(tier[..^1], out var share) ? share >= 90 ? Palette.Best : share >= 75 ? Palette.Gold : Palette.Dim : Palette.Dim)
        : tier.Length == 2 && tier[1] == '1' ? Palette.Best : tier.Length == 2 && tier[1] == '2' ? Palette.Gold : Palette.Dim;

    static string Plain(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    void DrawNumber(Graphics g, Rectangle area, string hint, CheckRow row, Func<double?> get, Action<double?> set)
    {
        var value = get();
        Box(g, area, IsHover(area) ? Hover : Field, row.On && value != null ? Color.FromArgb(120, 98, 48) : Line);
        Put(g, value is { } v ? Plain(v) : hint, _small, area, value == null ? Color.FromArgb(95, 91, 84) : row.On ? Color.White : Palette.Dim, TextFormatFlags.HorizontalCenter);
        void Set(double? n)
        {
            set(n);
            row.On = true;
            row.Relaxed = false;
            Changed();
        }
        _hits.Add(new Hit(area, () => BeginEdit(area, value is { } now ? Plain(now) : "", text =>
            {
                text = text.Trim().Replace(',', '.');
                double? typed = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
                if ((typed != null || text.Length == 0) && typed != value) Set(typed);
            }),
            notches =>
            {
                var from = value ?? row.Value ?? 0;
                var step = Math.Abs(from) >= 200 ? 10 : Math.Abs(from) >= 50 ? 5 : from == Math.Floor(from) ? 1 : 0.1;
                Set(Math.Round(from + notches * step, 2));
            }));
    }

    int DrawResult(Graphics g, TradeResult result, int pad, int y, int width)
    {
        y += U(4);
        using (var pen = new Pen(Line)) g.DrawLine(pen, pad, y, pad + width, y);
        y += U(5);

        // The middle of the ten cheapest, against the sell threshold.
        var inEx = _db is { ExaltedPerDivine: > 0 } && result.Estimate < 0.5;
        string Money(double div) => inEx ? $"{Fmt.Number(div * _db!.ExaltedPerDivine)} ex" : $"{Fmt.Number(div)} div";
        var x = pad;
        (string Text, Color Color) verdict = ("", Palette.Dim);
        if (result.Estimate is { } estimate)
        {
            var head = "~ " + Money(estimate) + (inEx && estimate * _db!.ChaosPerDivine >= 1 ? $"  ({Fmt.Number(estimate * _db.ChaosPerDivine)} c)" : "");
            Put(g, head, _title, new Rectangle(x, y, width, U(24)), Palette.Gold);
            x += Measure(g, head, _title) + U(10);
            if (_db is { ChaosPerDivine: > 0 } db && _check?.Item.IsGem == false)
            {
                verdict = Math.Round(estimate * db.ChaosPerDivine, 1) >= _s.SellAboveChaos ? ("SELL", Palette.Best) : ($"VENDOR < {Fmt.Number(_s.SellAboveChaos)} c", Palette.Bad);
            }
        }
        var open = "open on trade ↗";
        var ow = Measure(g, open, _small);
        var link = new Rectangle(pad + width - ow, y, ow + 1, U(24));
        Put(g, open, _small, link, IsHover(link) ? Palette.Text : Palette.Dim);
        _hits.Add(new Hit(link, () => OpenBrowser?.Invoke()));
        var count = $"{result.Total} listed";
        var cw = Measure(g, count, _small);
        Put(g, verdict.Text, _bold, new Rectangle(x, y, link.X - cw - U(20) - x, U(24)), verdict.Color);
        Put(g, count, _small, new Rectangle(link.X - cw - U(12), y, cw + 1, U(24)), Palette.Dim);
        y += U(27);

        if (result.OddPrices)
        {
            Put(g, "mostly odd currencies, likely price fixing: try \"ex / div only\"", _small, new Rectangle(pad, y, width, U(18)), Palette.Warn);
            y += U(20);
        }

        var columns = new[] { 0f, 0.46f, 0.57f, 0.69f }.Select(f => pad + (int)(width * f)).Append(pad + width).ToArray();
        Rectangle Cell(int i, int h) => new(columns[i], y, columns[i + 1] - columns[i] - U(6), h);
        foreach (var (text, i) in new[] { "price", "ilvl", "listed", "seller" }.Select((t, i) => (t, i))) Put(g, text, _small, Cell(i, U(18)), Palette.Dim);
        y += U(19);
        var dim = _changed; // the filters were changed since: these offers are for the old ones
        for (var n = 0; n < result.Listings.Count; n++)
        {
            var l = result.Listings[n];
            var h = U(21);
            var area = new Rectangle(pad - U(6), y, width + U(12), h);
            if (IsHover(area) || n % 2 == 1)
            {
                using var b = new SolidBrush(IsHover(area) ? Hover : Color.FromArgb(27, 25, 22));
                g.FillRectangle(b, area);
            }
            var price = Cell(0, h);
            Put(g, l.Price, _bold, price, dim ? Palette.Dim : Palette.Text);
            if (l.Divine is { } div && !(l.Currency == "divine" && !inEx) && !(l.Currency == "exalted" && inEx))
            {
                var w = Measure(g, l.Price, _bold) + U(7);
                Put(g, $"({Money(div)})", _small, new Rectangle(price.X + w, y, price.Width - w, h), Palette.Dim);
            }
            Put(g, l.ItemLevel?.ToString(CultureInfo.InvariantCulture) ?? "", _small, Cell(1, h), Palette.Dim);
            Put(g, l.Age, _small, Cell(2, h), Palette.Dim);
            Put(g, l.Seller, _small, Cell(3, h), l.Instant ? Palette.Up : l.Online ? Palette.Text : Palette.Dim);
            _hits.Add(new Hit(area, null, null, l));
            y += h;
        }
        if (result.Listings.Any(l => l.Instant))
        {
            Put(g, "green seller = instant buyout", _small, new Rectangle(pad, y + U(2), width, U(17)), Color.FromArgb(105, 101, 94));
            y += U(19);
        }
        return y;
    }

    // ---------------------------------------------------------------- mouse and keyboard

    Hit? HitAt(Point p) => _hits.LastOrDefault(h => h.Area.Contains(p));

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        // Takes the focus, so that clicks and typing on the panel can't reach the game.
        if (Native.GetForegroundWindow() != Handle) Native.ForceForeground(Handle);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (Bounds.Contains(Cursor.Position)) return; // onto the number being typed
        SetHover(null);
        if (!_edit.Visible && Native.GetForegroundWindow() == Handle && _game != IntPtr.Zero) Native.SetForegroundWindow(_game);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        SetHover(HitAt(e.Location));
    }

    void SetHover(Hit? hit)
    {
        if (hit?.Area == _hover?.Area) return;
        _hover = hit;
        Cursor = hit?.Click != null ? Cursors.Hand : Cursors.Default;
        if (hit?.Listing is { } listing) _preview.ShowFor(listing, this, RectangleToScreen(hit.Area).Top, _client, _scale);
        else _preview.Hide();
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Used = true;
        EndEdit(commit: true); // first: it can move what was clicked
        if (e.Button == MouseButtons.Left) HitAt(e.Location)?.Click?.Invoke();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        Used = true;
        var notches = Math.Sign(e.Delta);
        if (HitAt(e.Location) is { Wheel: { } wheel })
        {
            wheel(notches);
            return;
        }
        var scroll = Math.Clamp(_scroll - notches * U(50), 0, Math.Max(0, _height - Height));
        if (scroll == _scroll) return;
        EndEdit(commit: true);
        SetHover(null);
        _scroll = scroll;
        Invalidate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode != Keys.Enter || _edit.Visible) return;
        e.SuppressKeyPress = true;
        _ = SearchAsync(adjust: false);
    }

    void BeginEdit(Rectangle area, string text, Action<string> commit)
    {
        _edit.Text = text;
        _edit.SetBounds(area.X + U(3), area.Y + (area.Height - _edit.PreferredHeight) / 2, area.Width - U(6), _edit.PreferredHeight);
        _commit = commit;
        _edit.Visible = true;
        _edit.Focus();
        _edit.SelectAll();
    }

    void EndEdit(bool commit)
    {
        if (_commit is not { } done) return;
        _commit = null; // hiding the box raises LostFocus
        var text = _edit.Text;
        _edit.Visible = false;
        if (commit) done(text);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _preview.Dispose();
        base.Dispose(disposing);
    }

    // ---------------------------------------------------------------- for the self-test

    public IReadOnlyList<Rectangle> ClickAreas => _hits.Where(h => h.Click != null).Select(h => h.Area).ToList();
    public void ClickAt(Point p) => OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, p.X, p.Y, 0));
    public void WheelAt(Point p, int notches) => OnMouseWheel(new MouseEventArgs(MouseButtons.None, 0, p.X, p.Y, notches * 120));
    /// <summary>Types into the number being edited and leaves it.</summary>
    public void TypeInto(string text)
    {
        _edit.Text = text;
        EndEdit(commit: true);
    }
    public Bitmap PreviewSnapshot(TradeListing listing) => ItemPreview.Render(listing, _scale);
    public PriceCheck? Check => _check;
    public TradeResult? Result => _result;
    public string? Note => _note;
}

/// <summary>
/// When the price check panel goes away: like the price labels, once the mouse leaves the item for anything but the
/// panel, or leaves the panel (a bit later when its filters were used). Its time only runs out while the mouse is off it.
/// </summary>
internal sealed class PanelWatch
{
    readonly Point _item;
    DateTime _leftAt = DateTime.MaxValue;
    double _distance = double.MaxValue;

    /// <summary>MaxValue while it is still searching.</summary>
    public DateTime HideAt = DateTime.MaxValue;

    /// <param name="item">Where the mouse was on the item.</param>
    public PanelWatch(Point item) => _item = item;

    /// <param name="k">Screen height / 1080.</param>
    public bool Done(DateTime now, Point mouse, Rectangle panel, double k, bool used, bool editing)
    {
        double dx = Math.Max(0, Math.Max(panel.Left - mouse.X, mouse.X - panel.Right)), dy = Math.Max(0, Math.Max(panel.Top - mouse.Y, mouse.Y - panel.Bottom));
        var distance = Math.Sqrt(dx * dx + dy * dy);
        var coming = distance < _distance - 4; // on its way from the item to the panel
        _distance = distance;
        if (editing || distance <= 50 * k)
        {
            _leftAt = DateTime.MaxValue;
            if (HideAt != DateTime.MaxValue && HideAt < now.AddSeconds(5)) HideAt = now.AddSeconds(5);
            return false;
        }
        if (now >= HideAt) return true;
        double ix = mouse.X - _item.X, iy = mouse.Y - _item.Y;
        if (coming || Math.Sqrt(ix * ix + iy * iy) <= 220 * k)
        {
            _leftAt = DateTime.MaxValue;
            return false;
        }
        if (_leftAt == DateTime.MaxValue) _leftAt = now;
        return now - _leftAt >= TimeSpan.FromSeconds(used ? 4 : 0.6);
    }
}

/// <summary>An offered item, beside the price check panel while the mouse is on its line.</summary>
internal sealed class ItemPreview : Form
{
    Bitmap? _picture;

    public ItemPreview()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.SetWindowDisplayAffinity(Handle, Native.WDA_EXCLUDEFROMCAPTURE);
    }

    public void ShowFor(TradeListing listing, Form beside, int top, Rectangle screen, float scale)
    {
        _picture?.Dispose();
        _picture = Render(listing, scale);
        Size = _picture.Size;
        Left = beside.Left - Width - 4 >= screen.Left ? beside.Left - Width - 4 : beside.Right + 4;
        Top = Math.Max(screen.Top, Math.Min(top, screen.Bottom - Height));
        if (!Visible) Show();
        Invalidate();
    }

    public static Bitmap Render(TradeListing listing, float scale)
    {
        int U(float v) => (int)Math.Round(v * scale);
        using var font = new Font("Segoe UI", 13 * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var bold = new Font("Segoe UI", 14 * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        const TextFormatFlags Flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.WordBreak;
        var width = U(330);
        var inner = width - U(20);
        var lines = new List<(string Text, Font Font, Color Color)> { (listing.Title, bold, Color.FromArgb(245, 235, 110)) };
        foreach (var (text, kind) in listing.Lines)
            lines.Add((text, font, kind switch
            {
                "property" => Palette.Dim,
                "explicit" => Color.FromArgb(150, 160, 250),
                "implicit" or "enchant" or "rune" => Color.FromArgb(150, 190, 215),
                "fractured" => Color.FromArgb(200, 175, 110),
                "desecrated" => Color.FromArgb(130, 200, 120),
                "corrupted" => Palette.Bad,
                _ => Palette.Text,
            }));
        var heights = lines.Select(l => TextRenderer.MeasureText(l.Text, l.Font, new Size(inner, int.MaxValue), Flags).Height + U(2)).ToList();
        var bmp = new Bitmap(width, heights.Sum() + U(18));
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(14, 12, 10));
        var y = U(8);
        for (var i = 0; i < lines.Count; i++)
        {
            TextRenderer.DrawText(g, lines[i].Text, lines[i].Font, new Rectangle(U(10), y, inner, heights[i]), lines[i].Color, Flags);
            y += heights[i];
        }
        using var pen = new Pen(Color.FromArgb(90, 80, 60));
        g.DrawRectangle(pen, 0, 0, bmp.Width - 1, bmp.Height - 1);
        return bmp;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (_picture != null) e.Graphics.DrawImageUnscaled(_picture, 0, 0);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _picture?.Dispose();
        base.Dispose(disposing);
    }
}
