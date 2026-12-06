namespace FluxCord;

/// <summary>Discord composer autocomplete: @members/roles, #channels, :emoji:. Up on empty input edits the last own message.</summary>
public static unsafe partial class Shell
{
    private sealed record AcItem(string Label, string Sub, string Insert, string Send, string? ImageUrl, string Glyph, uint Color);

    private static List<AcItem> _acItems = [];
    private static int _acSel, _acStart, _acEnd;
    private static char _acKind;
    private static string _acDismissed = "";
    private static float _acLastMX, _acLastMY;
    private static readonly List<(string Shown, string Sent)> _composerTokens = [];

    private static void UpdateAutocomplete()
    {
        _acItems = [];
        if (!_wantChatInput) return;
        string text = App.PeekChatInputText();
        int caret = Math.Clamp(App.GetChatCaret(), 0, text.Length);
        int s = caret;
        while (s > 0 && !char.IsWhiteSpace(text[s - 1])) s--;
        if (s >= caret) return;
        string tok = text[s..caret];
        char kind = tok[0];
        if (kind is not ('@' or '#' or ':')) return;
        if (_acDismissed == s + tok) return;
        string q = tok[1..];
        if (kind == ':' && (q.Length < 2 || q.Contains(':'))) return;
        if (kind != ':' && q.Contains(kind)) return;
        var items = kind switch { '@' => BuildMentionItems(q), '#' => BuildChannelItems(q), _ => BuildEmojiItems(q) };
        if (items.Count == 0) return;
        if (_acKind != kind || _acStart != s) _acSel = 0;
        _acItems = items;
        _acKind = kind; _acStart = s; _acEnd = caret;
        _acSel = Math.Clamp(_acSel, 0, items.Count - 1);
    }

    private static bool Fuzzy(string name, string q) => q.Length == 0 || name.Contains(q, StringComparison.OrdinalIgnoreCase);

    private static List<AcItem> BuildMentionItems(string q)
    {
        var dc = DiscordClient.Instance;
        var res = new List<(int Score, AcItem Item)>();
        var seen = new HashSet<string>();
        string gid = dc.ActiveGuildId;
        void AddUser(string uid)
        {
            if (string.IsNullOrEmpty(uid) || !seen.Add(uid)) return;
            dc.Users.TryGetValue(uid, out var u);
            string shown = dc.GetMemberName(gid, uid, u?.DisplayName ?? "");
            string un = u?.Username ?? "";
            if (string.IsNullOrEmpty(shown)) shown = un;
            if (string.IsNullOrEmpty(shown)) return;
            if (!Fuzzy(shown, q) && !Fuzzy(un, q)) return;
            int score = shown.StartsWith(q, StringComparison.OrdinalIgnoreCase) || un.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            uint col = dc.GetMemberColor(gid, uid);
            res.Add((score, new AcItem(shown, un, "@" + shown + " ", "<@" + uid + ">", u?.AvatarUrl, "", col == 0 ? Th.Text : col)));
        }
        // recent authors first (Discord ranks people who talk in the channel higher)
        if (dc.Messages.TryGetValue(dc.ActiveChannelId, out var list))
        {
            string[] authors;
            lock (list) authors = list.Select(m => m.AuthorId).Reverse().Distinct().Take(60).ToArray();
            foreach (var a in authors) AddUser(a);
        }
        if (gid == "@me")
        {
            DiscordChannel? dm;
            lock (dc.DmChannels) dm = dc.DmChannels.FirstOrDefault(x => x.Id == dc.ActiveChannelId);
            if (dm != null) { foreach (var r in dm.RecipientIds) AddUser(r); AddUser(dm.RecipientId); }
        }
        else
        {
            string pre = gid + ":";
            foreach (var k in dc.MemberRoles.Keys)
            {
                if (res.Count > 200) break;
                if (k.StartsWith(pre, StringComparison.Ordinal)) AddUser(k[pre.Length..]);
            }
            DiscordGuild? g;
            lock (dc.Guilds) g = dc.Guilds.FirstOrDefault(x => x.Id == gid);
            if (g != null)
                foreach (var r in g.Roles.Values)
                    if (r.Name != "@everyone" && Fuzzy(r.Name, q))
                        res.Add((2, new AcItem("@" + r.Name, "Роль", "@" + r.Name + " ", "<@&" + r.Id + ">", null, "@", r.Color == 0 ? Th.Sub : 0xFF000000u | r.Color)));
            foreach (var sp in new[] { ("everyone", "Уведомить всех на сервере"), ("here", "Уведомить всех в сети") })
                if (Fuzzy(sp.Item1, q)) res.Add((3, new AcItem("@" + sp.Item1, sp.Item2, "@" + sp.Item1 + " ", "@" + sp.Item1, null, "@", Th.Text)));
        }
        return res.OrderBy(x => x.Score).ThenBy(x => x.Item.Label.Length).Select(x => x.Item).Take(10).ToList();
    }

    private static List<AcItem> BuildChannelItems(string q)
    {
        var dc = DiscordClient.Instance;
        DiscordGuild? g;
        lock (dc.Guilds) g = dc.Guilds.FirstOrDefault(x => x.Id == dc.ActiveGuildId);
        if (g == null) return [];
        var chans = g.AllChannels.Count > 0 ? g.AllChannels : g.Channels;
        var cats = chans.Where(c => c.Type == 4).ToDictionary(c => c.Id, c => c.Name);
        return chans.Where(c => c.Type is 0 or 2 or 5 or 13 or 15 && Fuzzy(c.Name, q))
            .OrderBy(c => c.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(c => c.Position)
            .Take(10)
            .Select(c => new AcItem(c.Name, cats.TryGetValue(c.ParentId, out var cn) ? cn.ToUpperInvariant() : "",
                "#" + c.Name + " ", "<#" + c.Id + ">", null, c.Type is 2 or 13 ? "🔊" : "#", Th.Text)).ToList();
    }

    private static List<AcItem> BuildEmojiItems(string q)
    {
        var dc = DiscordClient.Instance;
        var res = new List<(int Score, AcItem Item)>();
        lock (dc.Guilds)
            foreach (var g in dc.Guilds)
                foreach (var e in g.Emojis)
                    if (Fuzzy(e.Name, q))
                        res.Add((e.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 2,
                            new AcItem(":" + e.Name + ":", g.Name, ":" + e.Name + ": ", (e.Animated ? "<a:" : "<:") + e.Name + ":" + e.Id + ">", e.Url, "", Th.Text)));
        for (int c = 0; c < EmojiData.Emoji.Length; c++)
            for (int i = 0; i < EmojiData.Emoji[c].Length; i++)
            {
                string n = EmojiData.Names[c][i];
                if (!Fuzzy(n, q)) continue;
                int score = n.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : (n.Contains("_" + q, StringComparison.OrdinalIgnoreCase) ? 1 : 3);
                res.Add((score, new AcItem(":" + n + ":", "", EmojiData.Emoji[c][i], "", null, EmojiData.Emoji[c][i], Th.Text)));
                if (res.Count > 400) break;
            }
        return res.OrderBy(x => x.Score).ThenBy(x => x.Item.Label.Length).Select(x => x.Item).Take(10).ToList();
    }

    private static void AcceptAutocomplete(int idx)
    {
        if (idx < 0 || idx >= _acItems.Count) return;
        var it = _acItems[idx];
        App.ReplaceChatRange(_acStart, _acEnd, it.Insert);
        if (!string.IsNullOrEmpty(it.Send)) _composerTokens.Add((it.Insert.TrimEnd(), it.Send));
        if (it.Send.Length == 0 && _acKind == ':') RememberEmoji(it.Insert);
        _acItems = [];
        App.WakeUi();
    }

    /// <summary>Composer keys from the native EDIT. Returns true when consumed.</summary>
    public static bool OnComposerKey(int vk)
    {
        if (vk is W.VK_UP or W.VK_DOWN or 9 or W.VK_RETURN or W.VK_ESCAPE) UpdateAutocomplete();
        if (_acItems.Count > 0)
        {
            switch (vk)
            {
                case W.VK_UP: _acSel = (_acSel - 1 + _acItems.Count) % _acItems.Count; App.WakeUi(); return true;
                case W.VK_DOWN: _acSel = (_acSel + 1) % _acItems.Count; App.WakeUi(); return true;
                case 9:
                case W.VK_RETURN when !W.KeyDown(W.VK_SHIFT):
                    AcceptAutocomplete(_acSel); return true;
                case W.VK_ESCAPE:
                    string text = App.PeekChatInputText();
                    _acDismissed = _acStart + text[_acStart..Math.Min(_acEnd, text.Length)];
                    _acItems = []; App.WakeUi(); return true;
            }
            return false;
        }
        if (vk == W.VK_UP && string.IsNullOrEmpty(_editingMsgId) && App.PeekChatInputText().Length == 0)
        {
            var dc = DiscordClient.Instance;
            if (dc.Messages.TryGetValue(dc.ActiveChannelId, out var list))
            {
                DiscordMessage? last;
                lock (list) last = list.LastOrDefault(m => m.AuthorId == dc.Me.Id && !m.IsSystemOrCall && !m.Pending);
                if (last != null) { StartEdit(last); App.WakeUi(); return true; }
            }
        }
        return false;
    }

    /// <summary>Turn the friendly "@name" / "#channel" / ":emoji:" picked from autocomplete into Discord markup.</summary>
    private static string ApplyComposerTokens(string text)
    {
        if (_composerTokens.Count == 0) return text;
        foreach (var t in _composerTokens.OrderByDescending(t => t.Shown.Length))
        {
            int at = 0;
            while ((at = text.IndexOf(t.Shown, at, StringComparison.Ordinal)) >= 0)
            {
                int end = at + t.Shown.Length;
                bool okEnd = end >= text.Length || !char.IsLetterOrDigit(text[end]);
                bool okStart = at == 0 || char.IsWhiteSpace(text[at - 1]);
                if (okEnd && okStart) { text = text[..at] + t.Sent + text[end..]; at += t.Sent.Length; }
                else at = end;
            }
        }
        _composerTokens.Clear();
        return text;
    }

    private static void DrawAutocomplete()
    {
        UpdateAutocomplete();
        if (_acItems.Count == 0) return;
        var input = _chatInputRect;
        float rowH = 38, headH = 30;
        float h = headH + _acItems.Count * rowH + 8;
        var pop = new R(input.X - 42, input.Y - h - 10, input.W + 170, h);
        _overlayCutouts.Add(pop);
        Gfx.FillRect(pop, 0xFF2B2D31, 8);
        Gfx.StrokeRect(pop, 0x33000000, 1, 8);
        string head = _acKind switch { '@' => "УЧАСТНИКИ", '#' => "ТЕКСТОВЫЕ КАНАЛЫ", _ => "ЭМОДЗИ, СОВПАДАЮЩИЕ С " + App.PeekChatInputText()[_acStart..Math.Min(_acEnd, App.PeekChatInputText().Length)].ToUpperInvariant() };
        Gfx.DrawText(head, new R(pop.X + 14, pop.Y + 10, pop.W - 28, 16), 11.5f, Th.Sub, 700);
        for (int i = 0; i < _acItems.Count; i++)
        {
            var it = _acItems[i];
            var rr = new R(pop.X + 6, pop.Y + headH + i * rowH, pop.W - 12, rowH - 2);
            bool hov = UI.Hover(rr);
            if (hov && (UI.MX != _acLastMX || UI.MY != _acLastMY)) { _acSel = i; _acLastMX = UI.MX; _acLastMY = UI.MY; }
            if (i == _acSel) Gfx.FillRect(rr, 0xFF404249, 4);
            float x = rr.X + 10;
            if (it.ImageUrl != null)
            {
                var bmp = ImageCache.Get(it.ImageUrl, 48, _acKind == '@' ? ImgMask.Circle : ImgMask.None);
                if (bmp != null) Gfx.DrawBitmap(bmp, new R(x, rr.Y + 7, 24, 24));
                else Gfx.FillRect(new R(x, rr.Y + 7, 24, 24), Th.Card, 12);
            }
            else if (_acKind == '@' && it.Glyph.Length == 0)
            {
                Gfx.FillRect(new R(x, rr.Y + 7, 24, 24), Th.Brand, 12);
                Gfx.DrawText(it.Label[..1].ToUpperInvariant(), new R(x, rr.Y + 10, 24, 18), 12, 0xFFFFFFFF, 700, 1);
            }
            else Gfx.DrawText(it.Glyph, new R(x, rr.Y + 8, 24, 22), it.Glyph.Length > 1 || _acKind == ':' ? 17f : 18f, Th.Sub, 500, 1);
            x += 34;
            float lw = MathF.Min(Gfx.MeasureText(it.Label, 14, 500, 400).W + 4, rr.W * 0.6f);
            Gfx.DrawText(it.Label, new R(x, rr.Y + 10, lw, 18), 14f, it.Color, 500);
            if (!string.IsNullOrEmpty(it.Sub))
                Gfx.DrawText(it.Sub, new R(x + lw + 8, rr.Y + 11, rr.Right - x - lw - 18, 17), 12.5f, Th.Dim, 400);
            if (UI.Click(UI.Id("ac_" + _acKind, i), rr)) { AcceptAutocomplete(i); return; }
        }
    }
}
