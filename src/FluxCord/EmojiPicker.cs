namespace FluxCord;

/// <summary>Discord-style emoji picker: search, recents, server emojis, 7 unicode categories; inserts or reacts.</summary>
public static unsafe partial class Shell
{
    private static float _emojiScroll;
    private static int _emojiHoverCat = -1;
    private static string _emojiHoverName = "";
    private static string _emojiHoverGlyph = "";
    private static string _emojiHoverUrl = "";
    private static bool _emojiPickerWasOpen;

    private readonly record struct EmojiCell(string Glyph, string Name, string? Url, string Insert, string ReactKey);

    private static List<(string Title, string? IconGlyph, string? IconUrl, List<EmojiCell> Cells)> BuildEmojiSections(string q)
    {
        var dc = DiscordClient.Instance;
        var res = new List<(string, string?, string?, List<EmojiCell>)>();
        q = q.Trim().Trim(':').ToLowerInvariant().Replace(' ', '_');

        // Server emojis: current server first, then the rest (Nitro-free users can still react with them in their own server)
        var guilds = new List<DiscordGuild>();
        lock (dc.Guilds) guilds.AddRange(dc.Guilds);
        guilds.Sort((a, b) => (b.Id == dc.ActiveGuildId).CompareTo(a.Id == dc.ActiveGuildId));

        if (q.Length == 0)
        {
            var rec = new List<EmojiCell>();
            foreach (var r in SettingsStore.Current.RecentEmoji.Take(27))
            {
                if (r.StartsWith('<'))
                {
                    var parts = r.Trim('<', '>').Split(':');
                    if (parts.Length == 3)
                    {
                        bool anim = parts[0] == "a";
                        rec.Add(new EmojiCell("", parts[1], $"https://cdn.discordapp.com/emojis/{parts[2]}.{(anim ? "gif" : "png")}?size=96", r, parts[1] + ":" + parts[2]));
                    }
                }
                else rec.Add(new EmojiCell(r, "", null, r, r));
            }
            if (rec.Count > 0) res.Add(("Часто используемые", "🕘", null, rec));
        }

        foreach (var g in guilds)
        {
            var cells = new List<EmojiCell>();
            foreach (var e in g.Emojis)
            {
                if (q.Length > 0 && !e.Name.ToLowerInvariant().Contains(q)) continue;
                string ins = $"<{(e.Animated ? "a" : "")}:{e.Name}:{e.Id}>";
                cells.Add(new EmojiCell("", e.Name, e.Url, ins, e.Name + ":" + e.Id));
            }
            if (cells.Count > 0) res.Add((g.Name, null, g.IconUrl ?? "", cells));
        }

        for (int c = 0; c < EmojiData.Emoji.Length; c++)
        {
            var cells = new List<EmojiCell>();
            var em = EmojiData.Emoji[c];
            var nm = EmojiData.Names[c];
            for (int i = 0; i < em.Length; i++)
            {
                if (q.Length > 0 && !nm[i].Contains(q)) continue;
                cells.Add(new EmojiCell(em[i], nm[i], null, em[i], em[i]));
            }
            if (cells.Count > 0) res.Add((EmojiData.CategoryNames[c], EmojiData.CategoryIcons[c], null, cells));
        }
        return res;
    }

    private static void RememberEmoji(string insert)
    {
        var list = SettingsStore.Current.RecentEmoji;
        list.Remove(insert);
        list.Insert(0, insert);
        if (list.Count > 36) list.RemoveRange(36, list.Count - 36);
        SettingsStore.Save();
    }

    private static void ApplyEmojiCell(EmojiCell cell)
    {
        RememberEmoji(cell.Insert);
        if (_reactTargetMsg != null)
        {
            var m = _reactTargetMsg;
            bool already = m.Reactions.Any(r => r.ApiKey == cell.ReactKey && r.Me);
            if (!already) _ = DiscordClient.Instance.ToggleReactionAsync(m.ChannelId, m.Id, cell.ReactKey);
            if (!W.KeyDown(W.VK_SHIFT)) CloseEmojiPicker();
        }
        else
        {
            string cur = App.PeekChatInputText();
            App.AppendChatInputText((cur.Length > 0 && !cur.EndsWith(' ') && cell.Insert.StartsWith('<') ? " " : "") + cell.Insert);
            if (!W.KeyDown(W.VK_SHIFT)) CloseEmojiPicker();
        }
    }

    private static void PickFirstEmojiResult()
    {
        var secs = BuildEmojiSections(_searchQuery);
        foreach (var s in secs) if (s.Cells.Count > 0) { ApplyEmojiCell(s.Cells[0]); return; }
    }

    private static void CloseEmojiPicker()
    {
        _showEmojiPicker = false;
        _emojiPickerWasOpen = false;
        _reactTargetMsg = null;
        _searchQuery = "";
        App.SetSearchInputText("");
    }

    private static void DrawEmojiPicker()
    {
        if (!_emojiPickerWasOpen)
        {
            _emojiPickerWasOpen = true;
            _emojiScroll = 0;
            _showChannelSearch = false;
            _searchQuery = "";
            App.SetSearchInputText("");
        }
        float w = 440, h = 440;
        float px = _reactTargetMsg != null ? Math.Clamp(_emojiAnchorX - w + 40, RailW + SideW + 8, Gfx.W - w - 12) : Math.Clamp(_chatInputRect.Right - w + 42, RailW + SideW + 8, Gfx.W - w - 12);
        float py = _reactTargetMsg != null ? Math.Clamp(_emojiAnchorY - h * 0.5f, TopH + 8, Gfx.H - h - 12) : _chatInputRect.Y - h - 10;
        var pop = new R(px, py, w, h);
        _overlayCutouts.Add(pop);
        if ((UI.Pressed || UI.RightClicked) && !pop.Contains(UI.MX, UI.MY)) { CloseEmojiPicker(); return; }

        Gfx.FillRect(pop, 0xFF2B2D31, 8);
        Gfx.StrokeRect(pop, 0x33000000, 1, 8);

        // Search box (native EDIT reused)
        _searchInputRect = new R(pop.X + 12, pop.Y + 12, w - 24, 30);
        _wantSearchInput = true;
        Gfx.FillRect(_searchInputRect.Inset(-2, -2), 0xFF1E1F22, 4);
        if (string.IsNullOrEmpty(_searchQuery))
            Gfx.DrawText("Ищите идеальный эмодзи", new R(_searchInputRect.X + 6, _searchInputRect.Y + 7, 300, 18), 13f, Th.Dim);

        var secs = BuildEmojiSections(_searchQuery);
        float sideW = 48, gridX = pop.X + sideW + 6, gridY = pop.Y + 52, gridW = w - sideW - 14, footerH = 44;
        var grid = new R(gridX, gridY, gridW, h - 52 - footerH);
        const float cell = 40f;
        int cols = Math.Max(1, (int)(gridW / cell));

        // Category rail
        var rail = new R(pop.X, pop.Y + 50, sideW, h - 50 - footerH);
        Gfx.FillRect(rail, 0xFF232428);
        // Section offsets
        var offsets = new List<float>();
        float total = 0;
        foreach (var s in secs)
        {
            offsets.Add(total);
            total += 26 + MathF.Ceiling(s.Cells.Count / (float)cols) * cell + 6;
        }
        float maxScroll = MathF.Max(0, total - grid.H);
        if (UI.Hover(grid) && UI.Wheel != 0) _emojiScroll = Math.Clamp(_emojiScroll - UI.Wheel * 80f, 0, maxScroll);
        _emojiScroll = Math.Clamp(_emojiScroll, 0, maxScroll);

        float ry = rail.Y + 6;
        Gfx.PushClip(rail);
        for (int si = 0; si < secs.Count; si++)
        {
            var s = secs[si];
            var ir = new R(rail.X + 8, ry, 32, 32);
            bool cur = _emojiScroll >= offsets[si] - 1 && (si + 1 >= offsets.Count || _emojiScroll < offsets[si + 1] - 1);
            if (cur || UI.Hover(ir)) Gfx.FillRect(ir, Th.Hover, 6);
            if (s.IconUrl != null)
            {
                var b = string.IsNullOrEmpty(s.IconUrl) ? null : ImageCache.Get(s.IconUrl, 64, ImgMask.Circle);
                if (b != null) Gfx.DrawBitmap(b, ir.Inset(4));
                else { Gfx.FillCircle(ir.X + 16, ir.Y + 16, 12, Th.Card); Gfx.DrawText(FirstGrapheme(s.Title), new R(ir.X, ir.Y + 8, 32, 16), 11, Th.Text, 700, 1); }
            }
            else Gfx.DrawText(s.IconGlyph ?? "", new R(ir.X, ir.Y + 5, 32, 24), 17f, Th.Text, 400, 1);
            if (UI.Click(UI.Id("emo_cat", si), ir)) _emojiScroll = Math.Min(offsets[si], maxScroll);
            ry += 38;
        }
        Gfx.PopClip();

        // Grid
        _emojiHoverName = ""; _emojiHoverGlyph = ""; _emojiHoverUrl = "";
        Gfx.PushClip(grid);
        for (int si = 0; si < secs.Count; si++)
        {
            var s = secs[si];
            float sy = grid.Y + offsets[si] - _emojiScroll;
            float secH = 26 + MathF.Ceiling(s.Cells.Count / (float)cols) * cell;
            if (sy + secH < grid.Y || sy > grid.Bottom) continue;
            Gfx.DrawText(s.Title.ToUpperInvariant(), new R(grid.X + 4, sy + 6, grid.W - 8, 16), 11.5f, Th.Sub, 700);
            for (int i = 0; i < s.Cells.Count; i++)
            {
                int col = i % cols, row = i / cols;
                var cr = new R(grid.X + col * cell, sy + 26 + row * cell, cell - 2, cell - 2);
                if (cr.Bottom < grid.Y || cr.Y > grid.Bottom) continue;
                var c = s.Cells[i];
                bool hov = UI.Hover(cr);
                if (hov)
                {
                    Gfx.FillRect(cr, Th.Hover, 4);
                    _emojiHoverName = c.Name; _emojiHoverGlyph = c.Glyph; _emojiHoverUrl = c.Url ?? "";
                }
                if (c.Url != null)
                {
                    var b = ImageCache.Get(c.Url, 48, ImgMask.None);
                    if (b != null)
                    {
                        float sc = MathF.Min(28f / MathF.Max(1, b.PixelSize.Width), 28f / MathF.Max(1, b.PixelSize.Height));
                        float dw = b.PixelSize.Width * sc, dh = b.PixelSize.Height * sc;
                        Gfx.DrawBitmap(b, new R(cr.X + (cr.W - dw) * 0.5f, cr.Y + (cr.H - dh) * 0.5f, dw, dh));
                    }
                }
                else Gfx.DrawText(c.Glyph, new R(cr.X, cr.Y + 4, cr.W, cr.H - 4), 24f, Th.Text, 400, 1);
                if (UI.Click(UI.Id("emo_cell_" + si, i), cr)) { ApplyEmojiCell(c); return; }
            }
        }
        if (secs.Count == 0) Gfx.DrawText("Ничего не найдено", new R(grid.X, grid.Y + 60, grid.W, 20), 13f, Th.Sub, 600, 1);
        Gfx.PopClip();

        // Footer preview
        var foot = new R(pop.X, pop.Bottom - footerH, w, footerH);
        Gfx.FillRect(foot, 0xFF232428, 8);
        if (!string.IsNullOrEmpty(_emojiHoverName))
        {
            if (!string.IsNullOrEmpty(_emojiHoverUrl)) { var b = ImageCache.Get(_emojiHoverUrl, 48, ImgMask.None); if (b != null) Gfx.DrawBitmap(b, new R(foot.X + 12, foot.Y + 8, 28, 28)); }
            else Gfx.DrawText(_emojiHoverGlyph, new R(foot.X + 10, foot.Y + 8, 32, 28), 22f, Th.Text, 400, 1);
            Gfx.DrawText(":" + _emojiHoverName + ":", new R(foot.X + 50, foot.Y + 13, w - 60, 18), 14f, Th.Text, 600);
        }
        else Gfx.DrawText(_reactTargetMsg != null ? "Shift + клик — несколько реакций" : "Shift + клик — выбрать несколько", new R(foot.X + 14, foot.Y + 14, w - 28, 16), 12f, Th.Dim);
    }

    private static float _emojiAnchorY, _emojiAnchorX;

    internal static void OpenReactionPicker(DiscordMessage m, float anchorY)
    {
        _reactTargetMsg = m;
        _emojiAnchorY = anchorY;
        _emojiAnchorX = UI.MX;
        _emojiPickerWasOpen = false;
        _showEmojiPicker = true;
        App.WakeUi();
    }
}
