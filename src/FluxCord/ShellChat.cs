namespace FluxCord;

/// <summary>Chat glue: notification targets, read-state acks on focus, mention clicks, context menus.</summary>
public static unsafe partial class Shell
{
    private static string _pendingNotifGuild = "", _pendingNotifChannel = "";
    private static long _lastFocusAckTick;

    public static bool IsPinsOpen => _showPinsPopup;

    public static void SetPendingNotificationTarget(string guildId, string channelId)
    {
        _pendingNotifGuild = guildId;
        _pendingNotifChannel = channelId;
    }

    public static void OpenPendingNotificationTarget()
    {
        if (string.IsNullOrEmpty(_pendingNotifChannel)) return;
        SwitchToChannel(_pendingNotifGuild, _pendingNotifChannel);
        _pendingNotifChannel = "";
        App.WakeUi();
    }

    /// <summary>Called every drawn frame: when the user actually sees the active channel, mark it read on Discord.</summary>
    private static void AckVisibleChannelIfNeeded()
    {
        var dc = DiscordClient.Instance;
        if (_inVoiceStage || _showFriendsView || string.IsNullOrEmpty(dc.ActiveChannelId) || _chatScroll > 200f) return;
        if (App.IsHiddenToTray || W.GetForegroundWindow() != App.Hwnd) return;
        long now = Environment.TickCount64;
        if (now - _lastFocusAckTick < 1000) return;
        _lastFocusAckTick = now;
        if (!dc.Messages.TryGetValue(dc.ActiveChannelId, out var list)) return;
        string last;
        lock (list) last = list.Count > 0 ? list[^1].Id : "";
        if (!ulong.TryParse(last, out var lid)) return;
        if (dc.LastReadIds.TryGetValue(dc.ActiveChannelId, out var lr) && lr >= lid) return;
        _ = dc.AckMessageAsync(dc.ActiveChannelId, last);
    }

    internal static void InstallMentionHandlers()
    {
        Gfx.MdMentionClicked = (kind, id, x, y) =>
        {
            var dc = DiscordClient.Instance;
            if (kind == 7) OpenUserProfile(id, dc.ActiveGuildId == "@me" ? "" : dc.ActiveGuildId, x, y);
            else if (kind == 11)
            {
                string gid = dc.GuildIdOfChannel(id);
                if (!string.IsNullOrEmpty(gid)) SwitchToChannel(gid, id);
            }
        };
    }
}

public static unsafe partial class Shell
{
    // ───────────────────────────── Generic popup menu ─────────────────────────────
    private sealed record MenuItem(string Label, uint Color, Action? OnClick, bool Separator = false);
    private static List<MenuItem>? _menuItems;
    private static float _menuX, _menuY;
    private static string _menuTitle = "";
    private static bool _menuJustOpened;

    private static void OpenMenu(float x, float y, List<MenuItem> items, string title = "")
    {
        _menuItems = items;
        _menuTitle = title;
        _menuJustOpened = true;
        float h = MenuHeight(items, title);
        _menuX = Math.Clamp(x, 8, Gfx.W - 258);
        float maxBottom = Gfx.H - 8;
        if (_chatInputRect.H > 0 && x + 250 > _chatInputRect.X - 60) maxBottom = MathF.Min(maxBottom, _chatInputRect.Y - 10);
        _menuY = Math.Clamp(y, TopH + 8, MathF.Max(TopH + 8, maxBottom - h));
        App.WakeUi();
    }

    private static float MenuHeight(List<MenuItem> items, string title)
    {
        float h = 8 + (string.IsNullOrEmpty(title) ? 0 : 28);
        foreach (var it in items) h += it.Separator ? 9 : 32;
        return h + 6;
    }

    private static void DrawPopupMenu()
    {
        if (_menuItems == null) return;
        var items = _menuItems;
        var menu = new R(_menuX, _menuY, 250, MenuHeight(items, _menuTitle));
        _overlayCutouts.Add(menu);
        if (!_menuJustOpened && (UI.Pressed || UI.RightClicked) && !menu.Contains(UI.MX, UI.MY)) { _menuItems = null; return; }
        _menuJustOpened = false;
        Gfx.FillRect(menu, 0xFA111214, 8);
        Gfx.StrokeRect(menu, Th.Border, 1, 8);
        float y = menu.Y + 6;
        if (!string.IsNullOrEmpty(_menuTitle))
        {
            Gfx.DrawText(_menuTitle, new R(menu.X + 12, y + 4, menu.W - 24, 18), 12f, Th.Sub, 700);
            y += 28;
        }
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it.Separator) { Gfx.FillRect(new R(menu.X + 10, y + 4, menu.W - 20, 1), Th.Border); y += 9; continue; }
            var ir = new R(menu.X + 6, y, menu.W - 12, 30);
            bool hov = UI.Hover(ir);
            if (hov) Gfx.FillRect(ir, it.Color == Th.Red ? Th.Red : Th.Brand, 4);
            Gfx.DrawText(it.Label, new R(ir.X + 8, ir.Y + 7, ir.W - 16, 18), 13f, hov ? 0xFFFFFFFF : it.Color, 500);
            if (UI.Click(UI.Id("pmenu_" + _menuTitle, i), ir))
            {
                _menuItems = null;
                it.OnClick?.Invoke();
                return;
            }
            y += 32;
        }
    }

    // ───────────────────────────── Confirm dialog ─────────────────────────────
    private static string? _confirmTitle;
    private static string _confirmBody = "", _confirmOk = "";
    private static Action? _confirmAction;

    private static void Confirm(string title, string body, string okLabel, Action onOk)
    {
        _confirmTitle = title; _confirmBody = body; _confirmOk = okLabel; _confirmAction = onOk;
        App.WakeUi();
    }

    private static void DrawConfirmDialog(R r)
    {
        if (_confirmTitle == null) return;
        Gfx.FillRect(r, 0xB0000000);
        var box = new R(r.X + (r.W - 440) * 0.5f, r.Y + (r.H - 200) * 0.5f, 440, 200);
        _overlayCutouts.Add(r);
        Gfx.FillRect(box, Th.Panel, 8);
        Gfx.DrawText(_confirmTitle, new R(box.X + 18, box.Y + 18, box.W - 36, 24), 18f, Th.Text, 700);
        Gfx.DrawText(_confirmBody, new R(box.X + 18, box.Y + 54, box.W - 36, 80), 13.5f, Th.Sub, 400, 0, true);
        var bar = new R(box.X, box.Bottom - 60, box.W, 60);
        Gfx.FillRect(bar, Th.Sidebar, 8);
        if (UI.Button(UI.Id("cfm_no"), new R(box.Right - 236, bar.Y + 13, 100, 34), "Отмена", 0x00000000, Th.Text, 4, 13f, 500) ||
            (UI.Pressed && !box.Contains(UI.MX, UI.MY)))
        { _confirmTitle = null; _confirmAction = null; return; }
        if (UI.Button(UI.Id("cfm_ok"), new R(box.Right - 126, bar.Y + 13, 110, 34), _confirmOk, Th.Red, 0xFFFFFFFF, 4, 13f, 600))
        {
            var a = _confirmAction;
            _confirmTitle = null; _confirmAction = null;
            a?.Invoke();
        }
    }

    // ───────────────────────────── Message actions ─────────────────────────────
    private static string _jumpTargetId = "";
    private static string _jumpFlashId = "";
    private static long _jumpFlashUntil;

    internal static void RequestDeleteMessage(DiscordMessage m)
    {
        var dc = DiscordClient.Instance;
        if (W.KeyDown(W.VK_SHIFT)) { _ = dc.DeleteMessageAsync(m.ChannelId, m.Id); return; }
        string preview = dc.ToSnippet(m.Content);
        if (preview.Length > 140) preview = preview[..140] + "…";
        Confirm("Удалить сообщение", "Вы точно хотите удалить это сообщение?\n" + preview + "\n\nСовет: Shift + клик удаляет без подтверждения.", "Удалить",
            () => _ = dc.DeleteMessageAsync(m.ChannelId, m.Id));
    }

    internal static void StartReply(DiscordMessage m)
    {
        var dc = DiscordClient.Instance;
        _replyToId = m.Id;
        _replyToLabel = "Ответ пользователю " + dc.GetMemberName(m.GuildId, m.AuthorId, m.AuthorName);
        _editingMsgId = "";
    }

    internal static void StartEdit(DiscordMessage m)
    {
        _editingMsgId = m.Id;
        _editingOrigText = m.Content;
        _replyToId = "";
        App.SetChatInputText(_editingOrigText);
    }

    internal static string MessageLink(DiscordMessage m)
    {
        string gid = string.IsNullOrEmpty(m.GuildId) ? "@me" : m.GuildId;
        return $"https://discord.com/channels/{gid}/{m.ChannelId}/{m.Id}";
    }

    internal static void OpenMessageMenu(DiscordMessage m, float x, float y)
    {
        var dc = DiscordClient.Instance;
        bool own = m.AuthorId == dc.Me.Id;
        bool pinned = dc.IsPinned(m.ChannelId, m.Id);
        var items = new List<MenuItem>();
        if (!m.IsSystemOrCall) items.Add(new MenuItem("Ответить", Th.Text, () => StartReply(m)));
        if (own && !m.IsSystemOrCall) items.Add(new MenuItem("Редактировать", Th.Text, () => StartEdit(m)));
        items.Add(new MenuItem("Добавить реакцию", Th.Text, () => { OpenReactionPicker(m, y); _emojiAnchorX = x + 40; }));
        items.Add(new MenuItem("", 0, null, true));
        if (!string.IsNullOrEmpty(m.Content)) items.Add(new MenuItem("Копировать текст", Th.Text, () => { W.CopyText(App.Hwnd, m.Content); Toast("Текст скопирован"); }));
        items.Add(new MenuItem(pinned ? "Открепить сообщение" : "Закрепить сообщение", Th.Text, () => _ = dc.SetPinnedAsync(m.ChannelId, m.Id, !pinned)));
        items.Add(new MenuItem("Отметить как непрочитанное", Th.Text, () => _ = dc.MarkUnreadAsync(m.ChannelId, m.Id)));
        items.Add(new MenuItem("Копировать ссылку на сообщение", Th.Text, () => { W.CopyText(App.Hwnd, MessageLink(m)); Toast("Ссылка скопирована"); }));
        items.Add(new MenuItem("", 0, null, true));
        if (own) items.Add(new MenuItem("Удалить сообщение", Th.Red, () => RequestDeleteMessage(m)));
        items.Add(new MenuItem("Копировать ID сообщения", Th.Sub, () => { W.CopyText(App.Hwnd, m.Id); Toast("ID скопирован"); }));
        OpenMenu(x, y, items);
    }

    /// <summary>Scroll to a message (loads older history if needed) and flash it.</summary>
    internal static void JumpToMessage(string channelId, string messageId)
    {
        if (string.IsNullOrEmpty(messageId)) return;
        var dc = DiscordClient.Instance;
        _jumpTargetId = messageId;
        _jumpFlashId = messageId;
        _jumpFlashUntil = Environment.TickCount64 + 2200;
        bool present = dc.Messages.TryGetValue(channelId, out var list) && WithLock(list, l => l.Any(x => x.Id == messageId));
        if (!present)
        {
            _ = dc.LoadUntilMessageAsync(channelId, messageId);
       }
        App.WakeUi();
    }

    private static bool WithLock(List<DiscordMessage> l, Func<List<DiscordMessage>, bool> f) { lock (l) return f(l); }

    private static DiscordMessage? _reactTargetMsg;
}

public static unsafe partial class Shell
{
    // ───────────────────────────── Message row helpers ─────────────────────────────
    private static readonly string[] QuickReactions = ["👍", "😂", "❤️", "🔥"];

    /// <summary>Discord groups consecutive messages of one author sent within 7 minutes (snowflake time).</summary>
    private static bool SameGroupWindow(string prevId, string id)
    {
        if (!ulong.TryParse(prevId, out var a) || !ulong.TryParse(id, out var b)) return true;
        long ta = (long)(a >> 22), tb = (long)(b >> 22);
        return Math.Abs(tb - ta) < 7 * 60 * 1000;
    }

    private static string? ReplyAvatarUrl(DiscordMessage m)
    {
        if (string.IsNullOrEmpty(m.ReplyAuthorId)) return null;
        if (!string.IsNullOrEmpty(m.ReplyAuthorAvatar))
            return $"https://cdn.discordapp.com/avatars/{m.ReplyAuthorId}/{m.ReplyAuthorAvatar}.png?size=32";
        ulong.TryParse(m.ReplyAuthorId, out var uid);
        return $"https://cdn.discordapp.com/embed/avatars/{(uid >> 22) % 6}.png";
    }

    /// <summary>Discord-style reply line above a message: curved spine, 16px avatar, coloured name, one-line snippet. Click jumps.</summary>
    private static void DrawReplyHeader(DiscordMessage m, R r)
    {
        var dc = DiscordClient.Instance;
        // spine from the avatar column up to the reply line
        Gfx.FillRect(new R(r.X + 33, r.Y + 9, 2, 12), 0xFF4E5058, 1);
        Gfx.FillRect(new R(r.X + 33, r.Y + 8, 22, 2), 0xFF4E5058, 1);
        float x = r.X + 60;
        var av = ImageCache.Get(ReplyAvatarUrl(m), 32, ImgMask.Circle);
        if (av != null) Gfx.DrawBitmap(av, new R(x, r.Y + 1, 16, 16));
        else Gfx.FillRect(new R(x, r.Y + 1, 16, 16), Th.Card, 8);
        x += 20;
        string name;
        uint col;
        if (string.IsNullOrEmpty(m.ReplyAuthorId))
        {
            Gfx.DrawText(string.IsNullOrEmpty(m.ReplyContent) ? "Исходное сообщение удалено" : m.ReplyContent,
                new R(x, r.Y + 1, r.Right - x - 8, 16), 12f, Th.Dim, 400);
            return;
        }
        name = "@" + dc.GetMemberName(m.GuildId, m.ReplyAuthorId, m.ReplyAuthorName);
        col = dc.GetMemberColor(m.GuildId, m.ReplyAuthorId);
        if (col == 0) col = Th.Text;
        float nw = MathF.Min(Gfx.MeasureText(name, 12.5f, 600, 400).W + 2, 220);
        Gfx.DrawText(name, new R(x, r.Y, nw, 17), 12.5f, col, 600);
        x += nw + 4;
        string snippet = dc.ToSnippet(m.ReplyContent);
        if (string.IsNullOrWhiteSpace(snippet)) snippet = "Нажмите, чтобы увидеть вложение";
        var hit = new R(r.X + 56, r.Y, r.Right - r.X - 64, 18);
        bool hov = UI.Hover(hit);
        Gfx.DrawText(snippet, new R(x, r.Y + 1, r.Right - x - 8, 16), 12.5f, hov ? Th.Text : Th.Sub, 400);

        if (UI.Click(UI.Id("reply_" + m.Id), hit)) JumpToMessage(m.ChannelId, m.ReplyToId);
    }

    /// <summary>Floating hover toolbar like Discord: 4 quick reactions | add reaction | reply | edit | ⋯ (delete on Shift).</summary>
    private static void DrawMessageToolbar(DiscordMessage m, R anchor)
    {
        var dc = DiscordClient.Instance;
        bool own = m.AuthorId == dc.Me.Id;
        bool shift = W.KeyDown(W.VK_SHIFT);
        var buttons = new List<(string Icon, string Tip, Action Act, uint Color)>();
        foreach (var q in QuickReactions)
        {
            string e = q;
            buttons.Add((e, "Реакция " + e, () => _ = dc.ToggleReactionAsync(m.ChannelId, m.Id, e), Th.Text));
        }
        buttons.Add(("☺", "Добавить реакцию", () => OpenReactionPicker(m, anchor.Y + 32), Th.Text));
        if (!m.IsSystemOrCall) buttons.Add(("↩", "Ответить", () => StartReply(m), Th.Text));
        if (own && !m.IsSystemOrCall) buttons.Add(("✎", "Редактировать", () => StartEdit(m), Th.Text));
        if (own && shift) buttons.Add(("🗑", "Удалить", () => RequestDeleteMessage(m), Th.Red));
        else buttons.Add(("⋯", "Ещё", () => OpenMessageMenu(m, anchor.X - 250, anchor.Y + 32), Th.Text));
        float bw = 32, w = buttons.Count * bw + 8;
        var bar = new R(anchor.X - w, MathF.Max(anchor.Y, 0), w, 32);
        Gfx.FillRect(bar, Th.Panel, 6);
        Gfx.StrokeRect(bar, Th.Border, 1, 6);
        for (int i = 0; i < buttons.Count; i++)
        {
            var b = buttons[i];
            var br = new R(bar.X + 4 + i * bw, bar.Y + 2, bw, 28);
            bool hov = UI.Hover(br);
            if (hov) { Gfx.FillRect(br, Th.Hover, 4); _toolbarTip = b.Tip; _toolbarTipRect = br; }
            Gfx.DrawText(b.Icon, new R(br.X, br.Y + 5, br.W, 18), i < QuickReactions.Length ? 15f : 16f, hov ? (b.Color == Th.Red ? Th.Red : Th.Text) : (b.Color == Th.Red ? Th.Red : Th.Sub), 500, 1);
            if (UI.Click(UI.Id("mtb_" + m.Id, i), br)) b.Act();
        }
    }

    private static string _toolbarTip = "";
    private static R _toolbarTipRect;

    private static void DrawToolbarTip()
    {
        if (string.IsNullOrEmpty(_toolbarTip)) return;
        if (!_toolbarTipRect.Contains(UI.MX, UI.MY)) { _toolbarTip = ""; return; }
        float tw = Gfx.MeasureText(_toolbarTip, 12.5f, 600, 300).W + 20;
        var tr = new R(_toolbarTipRect.X + _toolbarTipRect.W * 0.5f - tw * 0.5f, _toolbarTipRect.Y - 34, tw, 28);
        Gfx.FillRect(tr, 0xFF111214, 5);
        Gfx.DrawText(_toolbarTip, new R(tr.X, tr.Y + 6, tr.W, 16), 12.5f, Th.Text, 600, 1);
    }

    /// <summary>Reaction chip: custom emoji drawn from CDN, unicode as text. Returns the chip width.</summary>
    private static float DrawReactionChip(DiscordMessage m, ReactionEntry re, float x, float y, int idx)
    {
        var dc = DiscordClient.Instance;
        int colon = re.ApiKey.LastIndexOf(':');
        bool custom = colon > 0 && ulong.TryParse(re.ApiKey[(colon + 1)..], out _);
        string count = re.Count.ToString();
        float cw = Gfx.MeasureText(count, 12, 600, 60).W;
        float iconW = custom ? 18 : Gfx.MeasureText(re.Display, 14, 400, 80).W;
        float rw = 8 + iconW + 6 + cw + 9;
        var rr = new R(x, y, rw, 24);
        bool hov = UI.Hover(rr);
        Gfx.FillRect(rr, re.Me ? 0x4D5865F2 : (hov ? Th.Hover : Th.Card), 8);
        Gfx.StrokeRect(rr, re.Me ? Th.Brand : (hov ? Th.Border : Th.Card), 1, 8);
        if (custom)
        {
            string id = re.ApiKey[(colon + 1)..];
            var bmp = ImageCache.Get($"https://cdn.discordapp.com/emojis/{id}.png?size=48", 48, ImgMask.None);
            if (bmp != null) Gfx.DrawBitmap(bmp, new R(x + 8, y + 3, 18, 18));
            else Gfx.DrawText(":" + re.ApiKey[..colon] + ":", new R(x + 4, y + 5, iconW + 8, 16), 10, Th.Sub, 400);
        }
        else Gfx.DrawText(re.Display, new R(x + 8, y + 3, iconW + 2, 18), 14, Th.Text, 400);
        Gfx.DrawText(count, new R(x + 8 + iconW + 6, y + 5, cw + 2, 16), 12, re.Me ? 0xFFDEE0FC : Th.Sub, 600);
        if (hov) { _toolbarTip = (custom ? ":" + re.ApiKey[..colon] + ":" : re.Display) + (re.Me ? " — вы" + (re.Count > 1 ? " и ещё " + (re.Count - 1) : "") : " — " + re.Count); _toolbarTipRect = rr; }
        if (UI.Click(UI.Id("mreact_" + m.Id, idx), rr))
            _ = dc.ToggleReactionAsync(m.ChannelId, m.Id, re.ApiKey);
        return rw;
    }
}
