namespace Poe2Verlay;

/// <summary>Farming session start / stop, as an overlay panel.</summary>
internal static class ReportPanels
{
    static OverlayPanel Panel(Rectangle client, Color accent)
    {
        var k = client.Height / 1080f;
        // Left of centre: clear of the inventory panel on the right.
        return new OverlayPanel
        {
            TopCenter = new PointF(client.Left + client.Width * 0.4f, client.Top + 80 * k),
            FontPx = Math.Clamp(17 * k, 14, 24),
            Accent = accent,
        };
    }

    public static OverlayPanel Session(string title, FarmSession session, PriceDb? db, AppSettings s, Rectangle client)
    {
        var p = Panel(client, Palette.Gold);
        p.Header.Add(new LabelLine { Text = title, Color = Palette.Gold, Bold = true, Size = 1.15f });
        if (session.Running || session.Played > TimeSpan.Zero) AddSessionLines(p.Header, session, db);
        p.Footer.Add(new LabelLine
        {
            Text = $"time only counts while you play: alt-tab or {s.SessionIdleSeconds} s without input (Esc menu, food) pauses it",
            Color = Palette.Dim, Size = 0.78f,
        });
        p.Footer.Add(new LabelLine { Text = $"profit = runs finished with {s.RunEndHotkey}  ·  {s.SessionHotkey} starts / stops  ·  saved in sessions.csv", Color = Palette.Dim, Size = 0.78f });
        return p;
    }

    /// <summary>Reforging Bench deals that pay now, on items that trade: fixed upgrades first, then the random catalyst pools.</summary>
    public static OverlayPanel Reforge(PriceDb db, AppSettings s, Rectangle client)
    {
        var p = Panel(client, Palette.Gold);
        var minVolume = Math.Max(0.5, s.LowTradeVolume);
        string N(double v) => Fmt.Number(v);
        p.Header.Add(new LabelLine { Text = "Reforge profits  ·  Reforging Bench, 3 → 1", Color = Palette.Gold, Bold = true, Size = 1.15f });
        p.Header.Add(new LabelLine
        {
            Text = $"sure: fixed upgrades, sorted by profit  ·  only items with at least {N(minVolume)} div traded (poe.ninja vol)  ·  prices of {db.UpdatedUtc.ToLocalTime():HH:mm}",
            Color = Palette.Dim, Size = 0.8f,
        });

        var (deals, thin) = global::Poe2Verlay.Reforge.FixedDeals(db, minVolume);
        p.RightAligned = new[] { false, false, true, true, true, true };
        p.Rows.Add(new OverlayRow { Cells = new[] { "buy", "reforge up to", "cost", "sells", "profit", "vol in → out" }, Color = Palette.Dim });
        foreach (var d in deals.Take(14))
        {
            p.Rows.Add(new OverlayRow
            {
                Cells = new[]
                {
                    $"{d.Count}× {d.From.Name}", d.To.Name, N(d.Cost), N(d.To.Divine),
                    $"+{N(d.Profit)}  ({d.Profit / d.Cost * 100:0}%)", $"{N(d.From.Volume)} → {N(d.To.Volume)}",
                },
                CellColors = new Color?[] { null, null, null, null, Palette.Best, Palette.Dim },
            });
        }
        if (deals.Count == 0)
            p.Rows.Add(new OverlayRow { Cells = new[] { "no fixed upgrade pays right now", "", "", "", "", "" }, Color = Palette.Dim });

        var random = global::Poe2Verlay.Reforge.RandomDeals(db, minVolume);
        if (random.Count > 0)
        {
            p.Footer.Add(new LabelLine { Text = "gamble: random catalysts, GGG doesn't publish the odds", Color = Palette.Warn, Bold = true, Size = 0.9f });
            foreach (var o in random)
            {
                var top = o.Hits[0];
                var hits = string.Join(", ", o.Hits.Take(3).Select(h => $"{h.Short} {N(h.Entry.Divine)} (pays {N(Math.Floor(h.PaysFor))} rolls)"));
                p.Footer.Add(new LabelLine
                {
                    Text = $"3× {o.CheapestInput!.Name} = {N(o.Cost)} div a roll  →  {hits}",
                    Color = Palette.Text, Size = 0.82f,
                });
                p.Footer.Add(new LabelLine
                {
                    Text = $"     pays if a {top.Short} comes at least once in {N(Math.Floor(top.PaysFor))} rolls; equal odds would give ~{N(o.EvenValue)} div a roll, but the market says the good ones are rarer",
                    Color = Palette.Dim, Size = 0.76f,
                });
            }
        }
        if (thin > 0)
            p.Footer.Add(new LabelLine { Text = $"{thin} more on items that barely trade: left out, their prices aren't real", Color = Palette.Dim, Size = 0.76f });
        p.Footer.Add(new LabelLine
        {
            Text = "prices are poe.ninja averages: buying costs a bit more, selling gets a bit less (deals under 15% left out)  ·  recipes from the game data (poe2db)",
            Color = Palette.Dim, Size = 0.74f,
        });
        p.Footer.Add(new LabelLine { Text = $"{s.ReforgeHotkey}, a click or Esc closes", Color = Palette.Dim, Size = 0.74f });
        return p;
    }

    static void AddSessionLines(List<LabelLine> lines, FarmSession session, PriceDb? db)
    {
        var hours = session.Played.TotalHours;
        lines.Add(new LabelLine
        {
            Text = $"Session: {Fmt.Range(session.ProfitMin, session.ProfitMax, signed: true)} div" +
                   (db != null ? $" ({Fmt.Range(session.ProfitMin * db.ChaosPerDivine, session.ProfitMax * db.ChaosPerDivine, signed: true)} c)" : "") +
                   (hours > 0.01 ? $"  ·  ≈ {Fmt.Range(session.ProfitMin / hours, session.ProfitMax / hours, signed: true)} div/h" : ""),
            Color = Palette.Gold, Bold = true, Size = 0.95f,
            Tag = session.Running && session.Paused ? "paused" : null, TagColor = Palette.Warn,
        });
        lines.Add(new LabelLine
        {
            Text = $"{Fmt.Duration(session.Played)} played  ·  {Fmt.Duration(session.PausedTime)} paused  ·  {session.Runs} run(s)  ·  {session.Maps} map(s)" +
                   (session.Maps > 0 ? $"  ·  ≈ {Fmt.Range(session.ProfitMin / session.Maps, session.ProfitMax / session.Maps, signed: true)} div/map" : "") +
                   $"  ·  since {session.Started:HH:mm}",
            Color = Palette.Text, Size = 0.85f,
        });
    }
}
