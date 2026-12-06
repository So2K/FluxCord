namespace FluxCord;

/// <summary>Discord-style user profile: popout card (left click), full profile modal and the user right-click menu.</summary>
public static unsafe partial class Shell
{
    private static string? _fullProfileUserId;
    private static string _fullProfileGuildId = "";
    private static int _fullProfileTab;
    private static float _fullProfileScroll, _fullProfileMax;
    private static int _profileField; // 0 none, 1 popout note, 2 popout message, 3 full-profile note
    private static float _profilePopH = 420, _profileInnerH = 120;
    private static float _ctxMenuH = 300;
    private static readonly HashSet<string> _profileSpoilers = [];

    private const string IcEllipsis = "";
    private const string IcUserPlus = "";
    private const string IcUserCheck = "";
    private const string IcMsg = "";
    private const string IcPhone = "";
    private const string IcAt = "";
    private const string IcNote = "";
    private const string IcBan = "";
    private const string IcUserX = "";
    private const string IcUserRound = "";
    private const string IcPen = "";

    private static readonly string[] RuMonthsShort = ["янв.", "февр.", "мар.", "апр.", "мая", "июн.", "июл.", "авг.", "сент.", "окт.", "нояб.", "дек."];
    private static string RuDate(DateTime d) => $"{d.Day} {RuMonthsShort[d.Month - 1]} {d.Year} г.";

    private static uint StatusDotColor(string status) => status switch { "online" => Th.Green, "idle" => Th.Amber, "dnd" => Th.Red, _ => 0xFF80848E };

    private static string StatusRu(string status) => status switch { "online" => "В сети", "idle" => "Неактивен", "dnd" => "Не беспокоить", _ => "Не в сети" };

    private static string PluralRu(int n, string one, string few, string many)
    {
        int a = Math.Abs(n) % 100, b = a % 10;
        if (a > 10 && a < 20) return many;
        if (b > 1 && b < 5) return few;
        return b == 1 ? one : many;
    }

    private sealed record ProfileView(string Uid, string GuildId, UserProfileData P, string Display, string Username, string AvatarUrl,
                                      string Status, string CustomStatus, string Activity, bool IsMe);

    private static ProfileView BuildProfileView(string uid, string guildId)
    {
        var dc = DiscordClient.Instance;
        var p = dc.GetProfile(uid, guildId);
        bool me = uid == dc.Me.Id;
        dc.Users.TryGetValue(uid, out var u);
        string gid = string.IsNullOrEmpty(guildId) ? "@me" : guildId;
        string nick = gid != "@me" && dc.GuildNicks.TryGetValue(gid + ":" + uid, out var nk) ? nk : "";
        if (nick.Length == 0) nick = p.GuildNick;
        string global = p.GlobalName.Length > 0 ? p.GlobalName : (me ? dc.Me.DisplayName : u?.DisplayName ?? "");
        string uname = p.Username.Length > 0 ? p.Username : (me ? dc.Me.Username : u?.Username ?? uid);
        string display = nick.Length > 0 ? nick : global.Length > 0 && global != "User" ? global : uname;
        string av = p.AvatarUrl(256);
        if (av.Length == 0)
        {
            string hash = me ? dc.Me.Avatar : u?.Avatar ?? "";
            if (hash.Length > 0) av = $"https://cdn.discordapp.com/avatars/{uid}/{hash}.png?size=256";
        }
        string status = me ? dc.Me.Status : u?.Status ?? "offline";
        if (!me && status == "offline")
            lock (dc.Friends) status = dc.Friends.FirstOrDefault(f => f.UserId == uid)?.Status ?? status;
        string cs = me
            ? ((dc.CustomStatusEmoji.Length > 0 ? dc.CustomStatusEmoji + " " : "") + dc.Me.CustomStatus).Trim()
            : u?.CustomStatus ?? "";
        string act = me ? "" : u?.ActivityText ?? "";
        if (!me && act.Length == 0)
            lock (dc.Friends) act = dc.Friends.FirstOrDefault(f => f.UserId == uid)?.ActivityText ?? "";
        if (act == cs) act = "";
        return new ProfileView(uid, gid, p, display, uname, av, status, cs, act, me);
    }

    private static (string Guild, string Channel)? FindUserVoice(string uid)
    {
        var dc = DiscordClient.Instance;
        lock (dc.Guilds)
        {
            foreach (var g in dc.Guilds)
            {
                VoiceMember? vm = null;
                lock (g.VoiceStates) g.VoiceStates.TryGetValue(uid, out vm);
                if (vm == null || string.IsNullOrEmpty(vm.ChannelId)) continue;
                var ch = g.AllChannels.FirstOrDefault(c => c.Id == vm.ChannelId) ?? g.Channels.FirstOrDefault(c => c.Id == vm.ChannelId);
                return (g.Name, ch?.Name ?? "голосовой канал");
            }
        }
        return null;
    }

    private static VoiceMember? FindVoiceMember(string uid)
    {
        var dc = DiscordClient.Instance;
        lock (dc.Guilds)
            foreach (var g in dc.Guilds)
                lock (g.VoiceStates)
                    if (g.VoiceStates.TryGetValue(uid, out var vm)) return vm;
        foreach (var call in dc.DmCalls.Values)
            lock (call)
                if (call.VoiceStates.TryGetValue(uid, out var vm2)) return vm2;
        return null;
    }

    // ---------------- open / close ----------------

    private static void OpenUserProfile(string userId, string guildId, float mx, float my)
    {
        _ctxUser = null; _ctxStreamUserId = null; _audioPopupMode = 0; _showStatusMenu = false; _showVoiceInfo = false; _menuItems = null;
        _profileUserId = userId;
        _profileGuildId = guildId;
        _profileField = 0;
        _profileX = Math.Clamp(mx + 12, RailW + 8, Gfx.W - 312);
        _profileY = Math.Clamp(my - 40, TopH + 8, Gfx.H - 200);
        DiscordClient.Instance.GetProfile(userId, guildId);
    }

    internal static void OpenFullProfile(string userId, string guildId, int tab = 0)
    {
        _profileUserId = null; _ctxUser = null; _menuItems = null;
        _fullProfileUserId = userId;
        _fullProfileGuildId = guildId;
        _fullProfileTab = tab;
        _fullProfileScroll = 0;
        _profileField = 0;
        DiscordClient.Instance.GetProfile(userId, guildId);
    }

    private static void CloseFullProfile()
    {
        _fullProfileUserId = null;
        if (_profileField == 3) _profileField = 0;
    }

    /// <summary>Enter in the shared search EDIT while a profile field is active: save note or send DM.</summary>
    private static bool SubmitProfileField(string text)
    {
        if (_profileField == 0) return false;
        var dc = DiscordClient.Instance;
        string? uid = _profileField == 3 ? _fullProfileUserId : _profileUserId;
        if (uid == null) { _profileField = 0; return false; }
        if (_profileField == 1 || _profileField == 3)
        {
            _ = dc.SetNoteAsync(uid, text.Trim());
            _profileField = 0;
            return true;
        }
        string msg = text.Trim();
        _profileField = 0;
        _profileUserId = null;
        if (msg.Length == 0) return true;
        _showFriendsView = false; _inVoiceStage = false;
        DiscordClient.Instance.SendDirectMessageAsync(uid, msg).ContinueWith(t =>
        {
            string? cid = t.IsCompletedSuccessfully ? t.Result : null;
            App.InvokeOnUiThread(() =>
            {
                if (cid == null) Toast("Не удалось открыть личные сообщения");
                else SwitchToChannel("@me", cid);
                App.Invalidate();
            });
        });
        return true;
    }

    /// <summary>Items shared by the popout "..." menu and the full profile "..." menu.</summary>
    private static List<MenuItem> BuildProfileMoreItems(string uid, string guildId, string username)
    {
        var dc = DiscordClient.Instance;
        bool me = uid == dc.Me.Id;
        var items = new List<MenuItem>();
        if (_fullProfileUserId == null)
            items.Add(new MenuItem("Открыть полный профиль", Th.Text, () => OpenFullProfile(uid, guildId)));
        items.Add(new MenuItem("Упомянуть", Th.Text, () => { App.AppendChatInputText($"<@{uid}> "); _profileUserId = null; CloseFullProfile(); }));
        if (!me)
        {
            items.Add(new MenuItem("Позвонить", Th.Text, () => { _profileUserId = null; CloseFullProfile(); _ = ShellAsync.OpenDmAndCallAsync(uid, _muted, _deafened); }));
            AddRelationshipItems(items, uid, username);
        }
        items.Add(new MenuItem("", 0, null, true));
        items.Add(new MenuItem("Копировать ID пользователя", Th.Sub, () => { W.CopyText(App.Hwnd, uid); Toast("ID скопирован: " + uid); }));
        return items;
    }

    private static void AddRelationshipItems(List<MenuItem> items, string uid, string username)
    {
        var dc = DiscordClient.Instance;
        int rel = dc.RelationshipType(uid);
        items.Add(new MenuItem("", 0, null, true));
        switch (rel)
        {
            case 1:
                items.Add(new MenuItem("Удалить из друзей", Th.Red, () => Confirm("Удалить «" + username + "»", "Вы уверены, что хотите удалить " + username + " из друзей?", "Удалить из друзей",
                    () => { _ = dc.RemoveRelationshipAsync(uid); Toast("Удалён из друзей"); })));
                break;
            case 3:
                items.Add(new MenuItem("Принять запрос дружбы", Th.Green, () => { _ = dc.AcceptFriendRequestAsync(uid); Toast("Запрос принят"); }));
                break;
            case 4:
                items.Add(new MenuItem("Отменить запрос дружбы", Th.Text, () => { _ = dc.RemoveRelationshipAsync(uid); Toast("Запрос отменён"); }));
                break;
            case 0:
                items.Add(new MenuItem("Добавить в друзья", Th.Text, () => { _ = dc.SendFriendRequestAsync(uid, username); Toast("Запрос дружбы отправлен"); }));
                break;
        }
        if (rel == 2)
            items.Add(new MenuItem("Разблокировать", Th.Text, () => { _ = dc.RemoveRelationshipAsync(uid); Toast("Пользователь разблокирован"); }));
        else
            items.Add(new MenuItem("Заблокировать", Th.Red, () => Confirm("Заблокировать «" + username + "»?", "Вы не будете видеть его сообщения, а он не сможет писать вам в личку.", "Заблокировать",
                () => { _ = dc.BlockUserAsync(uid); Toast("Пользователь заблокирован"); _profileUserId = null; CloseFullProfile(); })));
    }

    // ---------------- shared drawing pieces ----------------

    private static (uint Top, uint Bottom, bool Themed) ProfileColors(UserProfileData p)
    {
        if (p.ThemeColors is { Length: >= 2 } tc) return (tc[0], tc[1], true);
        return (0xFF232428, 0xFF232428, false);
    }

    private static void DrawProfileBanner(ProfileView v, R card, float bh, float radius)
    {
        var bannerR = new R(card.X, card.Y, card.W, bh);
        string burl = v.P.BannerUrl(card.W > 400 ? 1024 : 600);
        var bmp = burl.Length > 0 ? ImageCache.Get(burl, card.W > 400 ? 640 : 340) : null;
        Gfx.PushClip(bannerR);
        if (bmp != null) Gfx.DrawBitmapCover(bmp, new R(card.X, card.Y, card.W, bh + radius + 2), radius);
        else
        {
            uint col = v.P.AccentColor >= 0 ? 0xFF000000u | (uint)v.P.AccentColor
                : v.P.ThemeColors is { Length: >= 2 } tc ? tc[0]
                : ImageCache.GetCardColor(v.AvatarUrl, v.Uid);
            if (bmp == null && v.P.AccentColor < 0 && v.P.ThemeColors == null)
            {
                // Discord uses the avatar's dominant colour; make the dark fallback palette a bit livelier
                col = Gfx.Fade(col, 1f) | 0xFF000000;
            }
            Gfx.FillRect(new R(card.X, card.Y, card.W, bh + radius + 2), col, radius);
        }
        Gfx.PopClip();
    }

    private static R DrawProfileAvatar(ProfileView v, float cx, float cy, float size, uint ring, float ringW)
    {
        float rad = size * 0.5f;
        Gfx.FillCircle(cx, cy, rad + ringW, ring);
        var avR = new R(cx - rad, cy - rad, size, size);
        var av = v.AvatarUrl.Length > 0 ? ImageCache.Get(v.AvatarUrl, (int)size, ImgMask.Circle) : null;
        if (av != null) Gfx.DrawBitmap(av, avR);
        else
        {
            Gfx.FillCircle(cx, cy, rad, Th.Brand);
            Gfx.DrawText(FirstGrapheme(v.Display), new R(avR.X, cy - size * 0.22f, size, size * 0.5f), size * 0.38f, 0xFFFFFFFF, 700, 1);
        }
        if (v.P.DecorationUrl.Length > 0)
        {
            var deco = ImageCache.Get(v.P.DecorationUrl, (int)(size * 1.2f));
            if (deco != null) Gfx.DrawBitmap(deco, new R(cx - rad * 1.2f, cy - rad * 1.2f, size * 1.2f, size * 1.2f));
        }
        // status dot with cut-out ring
        float dr = MathF.Max(6f, size * 0.1f);
        float dx = cx + rad * 0.707f, dy = cy + rad * 0.707f;
        Gfx.FillCircle(dx, dy, dr + ringW * 0.6f + 1, ring);
        uint sc = StatusDotColor(v.Status);
        Gfx.FillCircle(dx, dy, dr, sc);
        if (v.Status is "offline" or "invisible" or "") Gfx.FillCircle(dx, dy, dr * 0.45f, ring);
        else if (v.Status == "idle") Gfx.FillCircle(dx - dr * 0.45f, dy - dr * 0.45f, dr * 0.62f, ring);
        else if (v.Status == "dnd") Gfx.FillRect(new R(dx - dr * 0.55f, dy - dr * 0.16f, dr * 1.1f, dr * 0.32f), ring, dr * 0.16f);
        return avR;
    }

    private static float DrawStatusBubble(string text, float bx, float by, float maxW, uint bg)
    {
        if (string.IsNullOrEmpty(text) || maxW < 60) return 0;
        float tw = MathF.Min(maxW - 20, Gfx.MeasureText(text, 12.5f, 500, maxW - 20).W + 2);
        float th = MathF.Min(36, Gfx.MeasureText(text, 12.5f, 500, tw).H);
        var r = new R(bx, by, tw + 20, th + 14);
        Gfx.FillCircle(bx - 3, r.Bottom - 2, 4.5f, bg);
        Gfx.FillCircle(bx - 10, r.Bottom + 5, 2.5f, bg);
        Gfx.FillRect(r, bg, 12);
        Gfx.DrawText(text, new R(r.X + 10, r.Y + 7, tw, th + 2), 12.5f, Th.Text, 500, 0, true);
        return r.H;
    }

    private static float DrawSectionHeader(string title, float x, float y, float w)
    {
        Gfx.DrawText(title, new R(x, y, w, 16), 11.5f, Th.Text, 700);
        return y + 20;
    }

    private static float DrawMemberSince(ProfileView v, float x, float y, float w)
    {
        y = DrawSectionHeader("В ЧИСЛЕ УЧАСТНИКОВ С", x, y, w);
        float cx = x;
        if (v.P.CreatedAt > DateTime.MinValue)
        {
            Gfx.FillCircle(cx + 8, y + 8, 8, Th.Brand);
            Gfx.DrawIcon(IcMsg, "D", new R(cx + 2, y + 2, 12, 12), 10, 0xFFFFFFFF);
            string d1 = RuDate(v.P.CreatedAt);
            Gfx.DrawText(d1, new R(cx + 22, y, 160, 16), 13, Th.Sub, 400);
            cx += 22 + Gfx.MeasureText(d1, 13, 400, 200).W + 10;
        }
        if (v.P.GuildJoinedAt is { } jd && v.GuildId != "@me")
        {
            DiscordGuild? g;
            var dc = DiscordClient.Instance;
            lock (dc.Guilds) g = dc.Guilds.FirstOrDefault(x2 => x2.Id == v.GuildId);
            Gfx.FillCircle(cx, y + 8, 2, Th.Dim);
            cx += 8;
            var gi = g?.IconUrl != null ? ImageCache.Get(g.IconUrl, 32, ImgMask.Circle) : null;
            if (gi != null) Gfx.DrawBitmap(gi, new R(cx, y, 16, 16));
            else { Gfx.FillCircle(cx + 8, y + 8, 8, Th.Card); Gfx.DrawText(FirstGrapheme(g?.Name ?? "?"), new R(cx, y + 1, 16, 14), 9, Th.Text, 700, 1); }
            Gfx.DrawText(RuDate(jd), new R(cx + 22, y, 160, 16), 13, Th.Sub, 400);
        }
        return y + 26;
    }

    private static float DrawRoleChips(ProfileView v, float x, float y, float w, uint chipBg)
    {
        if (v.GuildId == "@me") return y;
        var dc = DiscordClient.Instance;
        var roles = dc.GetMemberRoleList(v.GuildId, v.Uid);
        if (roles.Count == 0 && v.P.RoleIds.Count > 0)
        {
            DiscordGuild? g;
            lock (dc.Guilds) g = dc.Guilds.FirstOrDefault(x2 => x2.Id == v.GuildId);
            if (g != null) foreach (var rid in v.P.RoleIds) if (g.Roles.TryGetValue(rid, out var rr)) roles.Add(rr);
            roles.Sort((a, b) => b.Position.CompareTo(a.Position));
        }
        if (roles.Count == 0) return y;
        y = DrawSectionHeader(roles.Count == 1 ? "РОЛЬ" : "РОЛИ", x, y, w);
        float cx = x, rowH = 24;
        foreach (var role in roles)
        {
            float tw = Gfx.MeasureText(role.Name, 12, 500, w - 30).W;
            float cw = tw + 28;
            if (cx + cw > x + w && cx > x) { cx = x; y += rowH + 4; }
            var chip = new R(cx, y, cw, rowH);
            Gfx.FillRect(chip, chipBg, 4);
            Gfx.FillCircle(chip.X + 11, chip.Y + 12, 6, role.Color != 0 ? 0xFF000000u | role.Color : 0xFF80848E);
            Gfx.DrawText(role.Name, new R(chip.X + 21, chip.Y + 4, tw + 4, 16), 12, Th.Text, 500);
            cx += cw + 4;
        }
        return y + rowH + 14;
    }

    private static float DrawBioSection(ProfileView v, float x, float y, float w, float maxH)
    {
        string bio = v.P.EffectiveBio;
        if (string.IsNullOrWhiteSpace(bio)) return y;
        y = DrawSectionHeader("ОБО МНЕ", x, y, w);
        var (_, mh) = Gfx.MeasureMarkdownText(bio, 13.5f, w);
        float h = MathF.Min(mh, maxH);
        Gfx.PushClip(new R(x, y, w, h + 4));
        Gfx.DrawMarkdownText(bio, new R(x, y, w, mh + 6), 13.5f, Th.Text, "prof_" + v.Uid, _profileSpoilers, out var url, out var sp);
        Gfx.PopClip();
        if (url != null) W.OpenUrl(url);
        if (sp != null) { if (!_profileSpoilers.Add(sp)) _profileSpoilers.Remove(sp); }
        return y + h + 14;
    }

    private static float DrawActivitySection(ProfileView v, float x, float y, float w, uint cardBg)
    {
        var voice = FindUserVoice(v.Uid);
        if (voice is { } vc)
        {
            y = DrawSectionHeader("В ГОЛОСОВОМ КАНАЛЕ", x, y, w);
            var r = new R(x, y, w, 44);
            Gfx.FillRect(r, cardBg, 8);
            Gfx.FillRect(new R(r.X + 8, r.Y + 8, 28, 28), Th.Green, 6);
            Gfx.DrawIcon(IcVol, "", new R(r.X + 14, r.Y + 14, 16, 16), 14, 0xFFFFFFFF);
            Gfx.DrawText(vc.Channel, new R(r.X + 44, r.Y + 6, w - 52, 17), 13, Th.Text, 600);
            Gfx.DrawText("на сервере " + vc.Guild, new R(r.X + 44, r.Y + 23, w - 52, 15), 11.5f, Th.Sub, 400);
            return y + 54;
        }
        if (!string.IsNullOrEmpty(v.Activity))
        {
            y = DrawSectionHeader("АКТИВНОСТЬ", x, y, w);
            var r = new R(x, y, w, 40);
            Gfx.FillRect(r, cardBg, 8);
            Gfx.DrawText(v.Activity, new R(r.X + 12, r.Y + 11, w - 24, 18), 13, Th.Text, 500);
            return y + 50;
        }
        return y;
    }

    private static float DrawNoteSection(ProfileView v, float x, float y, float w, int fieldId, uint fieldBg)
    {
        y = DrawSectionHeader("ЗАМЕТКА (ВИДНА ТОЛЬКО ВАМ)", x, y, w);
        if (_profileField == fieldId)
        {
            var f = new R(x, y, w, 34);
            Gfx.FillRect(f, fieldBg, 4);
            Gfx.StrokeRect(f, Th.Brand, 1, 4);
            _searchInputRect = new R(f.X + 8, f.Y + 6, f.W - 16, 22);
            _wantSearchInput = true;
            Gfx.DrawText("Enter — сохранить, Esc — отмена", new R(x, y + 38, w, 14), 10.5f, Th.Dim, 400);
            return y + 60;
        }
        string note = v.P.Note;
        bool empty = string.IsNullOrEmpty(note);
        float th = empty ? 18 : MathF.Min(54, Gfx.MeasureText(note, 12.5f, 400, w - 4).H + 2);
        var nr = new R(x - 4, y - 2, w + 8, th + 6);
        if (UI.Hover(nr)) Gfx.FillRect(nr, Th.Hover, 4);
        Gfx.DrawText(empty ? "Нажмите, чтобы добавить заметку" : note, new R(x, y + 1, w, th), 12.5f, empty ? Th.Dim : Th.Sub, 400, 0, true);
        if (UI.Click(UI.Id("prof_note", fieldId), nr))
        {
            _profileField = fieldId;
            App.SetSearchInputText(note);
        }
        return y + th + 14;
    }

    private static void DrawBadgesRow(ProfileView v, float x, float y, float maxW)
    {
        float bx = x;
        for (int i = 0; i < v.P.Badges.Count && bx < x + maxW - 22; i++)
        {
            var b = v.P.Badges[i];
            var br = new R(bx, y, 22, 22);
            var bmp = b.IconUrl.Length > 0 ? ImageCache.Get(b.IconUrl, 44) : null;
            if (bmp != null) Gfx.DrawBitmap(bmp, new R(br.X + 1, br.Y + 1, 20, 20));
            else
            {
                Gfx.FillCircle(br.X + 11, br.Y + 11, 9, b.Id == "premium" ? 0xFFFF73FA : Th.Brand);
                Gfx.DrawText("◆", new R(br.X, br.Y + 3, 22, 16), 10, 0xFFFFFFFF, 700, 1);
            }
            if (UI.Hover(br) && b.Description.Length > 0) { _toolbarTip = b.Description; _toolbarTipRect = br; }
            bx += 26;
        }
    }

    // ---------------- popout card ----------------

    private static void DrawUserProfilePopup()
    {
        if (string.IsNullOrEmpty(_profileUserId)) return;
        var dc = DiscordClient.Instance;
        var v = BuildProfileView(_profileUserId, _profileGuildId);
        var (cTop, cBot, themed) = ProfileColors(v.P);

        float w = 300, h = _profilePopH;
        float x = Math.Clamp(_profileX, RailW + 8, Gfx.W - w - 12);
        float y = Math.Clamp(_profileY, TopH + 8, MathF.Max(TopH + 8, Gfx.H - h - 12));
        var card = new R(x, y, w, h);
        _overlayCutouts.Add(card);

        if ((UI.Pressed || UI.RightClicked) && !card.Contains(UI.MX, UI.MY) && _menuItems == null && _confirmTitle == null)
        { _profileUserId = null; if (_profileField is 1 or 2) _profileField = 0; return; }

        // drop shadow + body
        Gfx.FillRect(new R(card.X - 1, card.Y + 2, card.W + 2, card.H + 2), 0x50000000, 10);
        if (themed) Gfx.FillGradientV(card, cTop, cBot, 8); else Gfx.FillRect(card, cTop, 8);
        Gfx.StrokeRect(card, 0x22FFFFFF, 1, 8);

        bool hasBannerImg = v.P.BannerUrl().Length > 0;
        float bh = hasBannerImg ? 120 : 105;
        DrawProfileBanner(v, card, bh, 8);

        // banner action buttons
        float bx = card.Right - 38;
        var moreR = new R(bx, card.Y + 10, 28, 28);
        bool mh = UI.Hover(moreR);
        Gfx.FillCircle(moreR.X + 14, moreR.Y + 14, 14, mh ? 0xCC000000 : 0x80000000);
        Gfx.DrawIcon(IcEllipsis, "…", new R(moreR.X + 6, moreR.Y + 6, 16, 16), 15, 0xFFFFFFFF);
        if (UI.Click(UI.Id("prof_more"), moreR))
        { OpenMenu(moreR.X - 150, moreR.Bottom + 4, BuildProfileMoreItems(v.Uid, v.GuildId, v.Username)); _menuJustOpened = true; }
        int rel = dc.RelationshipType(v.Uid);
        if (!v.IsMe && !v.P.IsBot && rel is 0 or 4)
        {
            var addR = new R(bx - 34, card.Y + 10, 28, 28);
            bool ah = UI.Hover(addR);
            Gfx.FillCircle(addR.X + 14, addR.Y + 14, 14, ah ? 0xCC000000 : 0x80000000);
            Gfx.DrawIcon(rel == 4 ? IcUserCheck : IcUserPlus, "+", new R(addR.X + 6, addR.Y + 6, 16, 16), 15, 0xFFFFFFFF);
            if (ah) { _toolbarTip = rel == 4 ? "Запрос отправлен" : "Добавить в друзья"; _toolbarTipRect = addR; }
            if (rel == 0 && UI.Click(UI.Id("prof_add"), addR)) { _ = dc.SendFriendRequestAsync(v.Uid, v.Username); Toast("Запрос дружбы отправлен"); }
        }

        // avatar overlapping the banner
        var avR = DrawProfileAvatar(v, card.X + 16 + 40, card.Y + bh, 80, cTop, 6);
        if (UI.Click(UI.Id("prof_av"), avR)) { OpenFullProfile(v.Uid, v.GuildId); return; }

        // custom status thought bubble
        DrawStatusBubble(v.CustomStatus, avR.Right + 14, card.Y + bh + 8, card.Right - 12 - (avR.Right + 14), themed ? 0x66000000 : 0xFF111214);

        float cy = card.Y + bh + 48;
        float cw = w - 32, cx = card.X + 16;
        var nameR = new R(cx, cy, MathF.Min(cw, Gfx.MeasureText(v.Display, 20, 700, cw).W + 4), 26);
        Gfx.DrawText(v.Display, new R(cx, cy, cw, 26), 20, Th.Text, 700);
        if (UI.Hover(nameR)) Gfx.FillRect(new R(nameR.X, nameR.Bottom - 1, nameR.W - 4, 1), Th.Text);
        if (UI.Click(UI.Id("prof_name"), nameR)) { OpenFullProfile(v.Uid, v.GuildId); return; }
        cy += 27;

        string sub = v.Username + (v.P.EffectivePronouns.Length > 0 ? "  •  " + v.P.EffectivePronouns : "");
        float subW = Gfx.MeasureText(sub, 13.5f, 400, cw).W;
        Gfx.DrawText(sub, new R(cx, cy, cw, 18), 13.5f, Th.Text, 400);
        if (v.P.IsBot)
        {
            var tag = new R(cx + subW + 6, cy + 1, 34, 16);
            Gfx.FillRect(tag, Th.Brand, 4);
            Gfx.DrawText("БОТ", new R(tag.X, tag.Y + 1, tag.W, 14), 9.5f, 0xFFFFFFFF, 700, 1);
        }
        cy += 22;
        if (v.P.Badges.Count > 0)
        {
            var bp = new R(cx - 4, cy, MathF.Min(cw, v.P.Badges.Count * 26 + 6), 28);
            Gfx.FillRect(bp, themed ? 0x40000000 : 0xFF111214, 8);
            DrawBadgesRow(v, cx, cy + 3, cw);
            cy += 34;
        }
        cy += 6;

        // inner panel with sections
        uint innerBg = themed ? 0x59000000 : 0xFF111214;
        uint chipBg = themed ? 0x40FFFFFF & 0x33FFFFFF : 0xFF232428;
        var inner = new R(card.X + 12, cy, w - 24, _profileInnerH);
        Gfx.FillRect(inner, innerBg, 8);
        float ix = inner.X + 12, iw = inner.W - 24;
        float iy = inner.Y + 12;
        if (v.P.Loading && !v.P.Loaded)
        {
            Gfx.DrawText("Загрузка профиля…", new R(ix, iy, iw, 18), 12.5f, Th.Dim, 500);
            iy += 26;
        }
        iy = DrawBioSection(v, ix, iy, iw, 132);
        iy = DrawActivitySection(v, ix, iy, iw, chipBg);
        iy = DrawMemberSince(v, ix, iy, iw);
        iy = DrawRoleChips(v, ix, iy, iw, chipBg);
        if (!v.IsMe) iy = DrawNoteSection(v, ix, iy, iw, 1, chipBg);

        if (!v.IsMe && (v.P.MutualGuilds.Count > 0 || v.P.MutualFriendsCount > 0))
        {
            var parts = new List<string>();
            if (v.P.MutualFriendsCount > 0) parts.Add($"{v.P.MutualFriendsCount} {PluralRu(v.P.MutualFriendsCount, "общий друг", "общих друга", "общих друзей")}");
            if (v.P.MutualGuilds.Count > 0) parts.Add($"{v.P.MutualGuilds.Count} {PluralRu(v.P.MutualGuilds.Count, "общий сервер", "общих сервера", "общих серверов")}");
            string mt = string.Join("  •  ", parts);
            var mr = new R(ix, iy - 2, Gfx.MeasureText(mt, 12.5f, 500, iw).W + 2, 18);
            bool hov = UI.Hover(mr);
            Gfx.DrawText(mt, new R(ix, iy - 2, iw, 18), 12.5f, hov ? Th.Text : Th.Sub, 500);
            if (hov) Gfx.FillRect(new R(mr.X, mr.Bottom - 1, mr.W, 1), Th.Text);
            if (UI.Click(UI.Id("prof_mutual"), mr)) { OpenFullProfile(v.Uid, v.GuildId, v.P.MutualFriendsCount > 0 ? 1 : 2); return; }
            iy += 22;
        }
        float innerH = MathF.Max(40, iy - inner.Y);
        if (MathF.Abs(innerH - _profileInnerH) > 0.5f) { _profileInnerH = innerH; UI.Animate(); }
        cy = inner.Bottom + 12;

        // footer: message box (others) or status shortcut (me)
        var foot = new R(card.X + 12, cy, w - 24, 40);
        if (!v.IsMe)
        {
            bool active = _profileField == 2;
            Gfx.FillRect(foot, themed ? 0x59000000 : 0xFF383A40, 8);
            if (active)
            {
                Gfx.StrokeRect(foot, Th.Brand, 1, 8);
                _searchInputRect = new R(foot.X + 12, foot.Y + 9, foot.W - 24, 22);
                _wantSearchInput = true;
            }
            else
            {
                if (UI.Hover(foot)) Gfx.FillRect(foot, Th.Hover, 8);
                Gfx.DrawText("Написать @" + v.Username, new R(foot.X + 12, foot.Y + 11, foot.W - 24, 18), 13.5f, Th.Dim, 400);
                if (UI.Click(UI.Id("prof_msgbox"), foot)) { _profileField = 2; App.SetSearchInputText(""); }
            }
        }
        else
        {
            if (UI.Button(UI.Id("prof_mystatus"), foot, string.IsNullOrEmpty(v.CustomStatus) ? "Задать свой статус" : "Изменить свой статус", themed ? 0x59000000 : 0xFF383A40, Th.Text, 8, 13f, 600))
            { _profileUserId = null; OpenCustomStatus(); return; }
        }
        cy = foot.Bottom + 12;

        float newH = cy - card.Y;
        if (MathF.Abs(newH - _profilePopH) > 0.5f) { _profilePopH = newH; UI.Animate(); }
    }

    // ---------------- full profile modal ----------------

    private static void DrawFullProfileModal(R r)
    {
        if (_fullProfileUserId == null) return;
        var dc = DiscordClient.Instance;
        var v = BuildProfileView(_fullProfileUserId, _fullProfileGuildId);
        var (cTop, cBot, themed) = ProfileColors(v.P);
        Gfx.FillRect(r, 0xB8000000);
        _overlayCutouts.Add(r);

        float bw = MathF.Min(620, r.W - 40), bhh = MathF.Min(700, r.H - 50);
        var box = new R(r.X + (r.W - bw) * 0.5f, r.Y + (r.H - bhh) * 0.5f, bw, bhh);
        if (UI.Pressed && !box.Contains(UI.MX, UI.MY) && _menuItems == null && _confirmTitle == null) { CloseFullProfile(); return; }

        if (themed) Gfx.FillGradientV(box, cTop, cBot, 10); else Gfx.FillRect(box, cTop, 10);
        Gfx.StrokeRect(box, 0x22FFFFFF, 1, 10);
        float bannerH = v.P.BannerUrl().Length > 0 ? 212 : 160;
        DrawProfileBanner(v, box, bannerH, 10);

        var closeR = new R(box.Right - 40, box.Y + 10, 28, 28);
        Gfx.FillCircle(closeR.X + 14, closeR.Y + 14, 14, UI.Hover(closeR) ? 0xCC000000 : 0x80000000);
        Gfx.DrawIcon(IcX, "✕", new R(closeR.X + 7, closeR.Y + 7, 14, 14), 13, 0xFFFFFFFF);
        if (UI.Click(UI.Id("fp_close"), closeR)) { CloseFullProfile(); return; }

        var avR = DrawProfileAvatar(v, box.X + 24 + 64, box.Y + bannerH, 128, cTop, 8);

        // action buttons, right side under the banner
        float ay = box.Y + bannerH + 14, ax = box.Right - 20;
        var more = new R(ax - 36, ay, 36, 36);
        Gfx.FillRect(more, UI.Hover(more) ? 0xFF4E5058 : 0xFF3B3D44, 6);
        Gfx.DrawIcon(IcEllipsis, "…", new R(more.X + 10, more.Y + 10, 16, 16), 15, Th.Text);
        if (UI.Click(UI.Id("fp_more"), more)) { OpenMenu(more.Right - 220, more.Bottom + 4, BuildProfileMoreItems(v.Uid, v.GuildId, v.Username)); _menuJustOpened = true; }
        ax = more.X - 8;
        int rel = dc.RelationshipType(v.Uid);
        if (!v.IsMe)
        {
            if (!v.P.IsBot && rel is 0 or 4)
            {
                var add = new R(ax - 36, ay, 36, 36);
                Gfx.FillRect(add, UI.Hover(add) ? 0xFF4E5058 : 0xFF3B3D44, 6);
                Gfx.DrawIcon(rel == 4 ? IcUserCheck : IcUserPlus, "+", new R(add.X + 10, add.Y + 10, 16, 16), 15, Th.Text);
                if (UI.Hover(add)) { _toolbarTip = rel == 4 ? "Запрос отправлен" : "Добавить в друзья"; _toolbarTipRect = add; }
                if (rel == 0 && UI.Click(UI.Id("fp_add"), add)) { _ = dc.SendFriendRequestAsync(v.Uid, v.Username); Toast("Запрос дружбы отправлен"); }
                ax = add.X - 8;
            }
            const string msgLabel = "Отправить сообщение";
            float mw = Gfx.MeasureText(msgLabel, 13.5f, 600, 300).W + 48;
            var msgB = new R(ax - mw, ay, mw, 36);
            Gfx.FillRect(msgB, UI.Hover(msgB) ? Th.BrandHover : Th.Brand, 6);
            Gfx.DrawIcon(IcMsg, "", new R(msgB.X + 14, msgB.Y + 10, 16, 16), 15, 0xFFFFFFFF);
            Gfx.DrawText(msgLabel, new R(msgB.X + 36, msgB.Y + 9, mw - 44, 18), 13.5f, 0xFFFFFFFF, 600);
            if (UI.Click(UI.Id("fp_msg"), msgB))
            {
                CloseFullProfile(); _showFriendsView = false; _inVoiceStage = false;
                _ = ShellAsync.OpenDmAsync(v.Uid);
                return;
            }
        }
        else
        {
            const string lbl = "Изменить свой статус";
            float mw = Gfx.MeasureText(lbl, 13.5f, 600, 300).W + 28;
            if (UI.Button(UI.Id("fp_status"), new R(ax - mw, ay, mw, 36), lbl, 0xFF3B3D44, Th.Text, 6, 13.5f, 600)) { CloseFullProfile(); OpenCustomStatus(); return; }
        }

        // identity block
        float px = box.X + 24, pw = box.W - 48;
        float y = avR.Bottom + 14;
        Gfx.DrawText(v.Display, new R(px, y, pw, 30), 24, Th.Text, 700);
        y += 32;
        string sub = v.Username + (v.P.EffectivePronouns.Length > 0 ? "  •  " + v.P.EffectivePronouns : "");
        float subW = Gfx.MeasureText(sub, 14, 400, pw).W;
        Gfx.DrawText(sub, new R(px, y, pw, 18), 14, Th.Text, 400);
        if (v.P.IsBot)
        {
            var tag = new R(px + subW + 6, y + 1, 34, 16);
            Gfx.FillRect(tag, Th.Brand, 4);
            Gfx.DrawText("БОТ", new R(tag.X, tag.Y + 1, tag.W, 14), 9.5f, 0xFFFFFFFF, 700, 1);
        }
        if (v.P.Badges.Count > 0) DrawBadgesRow(v, px + subW + (v.P.IsBot ? 48 : 10), y - 2, pw - subW - 10);
        y += 24;
        if (!string.IsNullOrEmpty(v.CustomStatus))
        {
            Gfx.DrawText(v.CustomStatus, new R(px, y, pw, 18), 13.5f, Th.Sub, 500);
            y += 22;
        }
        else
        {
            var dot = StatusDotColor(v.Status);
            Gfx.FillCircle(px + 5, y + 9, 4.5f, dot);
            Gfx.DrawText(StatusRu(v.Status), new R(px + 16, y, pw, 18), 13, Th.Sub, 500);
            y += 22;
        }
        y += 6;

        // tabs
        var tabs = new List<(int Id, string Label)> { (0, "Обо мне") };
        if (!v.IsMe)
        {
            int fc = Math.Max(v.P.MutualFriendsCount, v.P.MutualFriends.Count);
            tabs.Add((1, fc > 0 ? $"Общие друзья — {fc}" : "Нет общих друзей"));
            tabs.Add((2, v.P.MutualGuilds.Count > 0 ? $"Общие серверы — {v.P.MutualGuilds.Count}" : "Нет общих серверов"));
        }
        float tx = px;
        foreach (var t in tabs)
        {
            float tw = Gfx.MeasureText(t.Label, 14, 600, 260).W;
            var tr = new R(tx, y, tw, 28);
            bool sel = _fullProfileTab == t.Id;
            bool hov = UI.Hover(tr);
            Gfx.DrawText(t.Label, new R(tr.X, tr.Y + 2, tw + 4, 20), 14, sel || hov ? Th.Text : Th.Sub, 600);
            if (sel) Gfx.FillRect(new R(tr.X, tr.Bottom - 2, tw, 2), Th.Text, 1);
            if (UI.Click(UI.Id("fp_tab", t.Id), tr)) { _fullProfileTab = t.Id; _fullProfileScroll = 0; }
            tx += tw + 28;
        }
        y += 30;
        Gfx.FillRect(new R(box.X, y, box.W, 1), 0x22FFFFFF);

        var content = new R(box.X + 1, y + 1, box.W - 2, box.Bottom - y - 2);
        if (UI.Hover(content) && UI.Wheel != 0) _fullProfileScroll = Math.Clamp(_fullProfileScroll - UI.Wheel * 48f, 0f, _fullProfileMax);
        else _fullProfileScroll = Math.Clamp(_fullProfileScroll, 0f, _fullProfileMax);
        Gfx.PushClip(content);
        float cy = content.Y + 16 - _fullProfileScroll;
        uint cardBg = themed ? 0x40000000 : 0xFF2B2D31;

        if (_fullProfileTab == 0)
        {
            if (v.P.Loading && !v.P.Loaded) { Gfx.DrawText("Загрузка профиля…", new R(px, cy, pw, 18), 13, Th.Dim, 500); cy += 28; }
            if (v.P.Failed && !v.P.Loaded) { Gfx.DrawText("Discord не отдал профиль, показаны данные из кэша.", new R(px, cy, pw, 18), 12.5f, Th.Dim, 500); cy += 26; }
            cy = DrawBioSection(v, px, cy, pw, 4000);
            cy = DrawActivitySection(v, px, cy, MathF.Min(pw, 420), cardBg);
            cy = DrawMemberSince(v, px, cy, pw);
            cy = DrawRoleChips(v, px, cy, pw, cardBg);
            if (v.P.Connections.Count > 0)
            {
                cy = DrawSectionHeader("ПОДКЛЮЧЕНИЯ", px, cy, pw);
                float colW = (pw - 8) * 0.5f;
                for (int i = 0; i < v.P.Connections.Count; i++)
                {
                    var c = v.P.Connections[i];
                    var cr = new R(px + (i % 2) * (colW + 8), cy + (i / 2) * 48, colW, 42);
                    Gfx.FillRect(cr, cardBg, 8);
                    string type = c.Type.Length > 0 ? char.ToUpperInvariant(c.Type[0]) + c.Type[1..] : "";
                    Gfx.DrawText(type, new R(cr.X + 12, cr.Y + 5, colW - 40, 14), 10.5f, Th.Sub, 700);
                    Gfx.DrawText(c.Name, new R(cr.X + 12, cr.Y + 20, colW - 40, 17), 13.5f, Th.Text, 600);
                    if (c.Verified)
                    {
                        Gfx.FillCircle(cr.Right - 18, cr.Y + 21, 8, Th.Brand);
                        Gfx.DrawIcon(IcCheck, "✓", new R(cr.Right - 24, cr.Y + 15, 12, 12), 10, 0xFFFFFFFF);
                    }
                }
                cy += ((v.P.Connections.Count + 1) / 2) * 48 + 10;
            }
            if (!v.IsMe) cy = DrawNoteSection(v, px, cy, pw, 3, cardBg);
        }
        else if (_fullProfileTab == 1)
        {
            if (v.P.MutualFriends.Count == 0)
            {
                Gfx.DrawText(v.P.Loading ? "Загрузка…" : "Нет общих друзей", new R(px, cy + 20, pw, 20), 14, Th.Dim, 500, 1);
                cy += 60;
            }
            foreach (var f in v.P.MutualFriends)
            {
                var row = new R(px - 8, cy, pw + 16, 52);
                bool hov = UI.Hover(row);
                if (hov) Gfx.FillRect(row, Th.Hover, 6);
                string? avu = string.IsNullOrEmpty(f.Avatar) ? null : $"https://cdn.discordapp.com/avatars/{f.Id}/{f.Avatar}.png?size=64";
                var av = ImageCache.Get(avu, 64, ImgMask.Circle);
                var avr = new R(row.X + 8, row.Y + 8, 36, 36);
                if (av != null) Gfx.DrawBitmap(av, avr);
                else { Gfx.FillCircle(avr.X + 18, avr.Y + 18, 18, Th.Brand); Gfx.DrawText(FirstGrapheme(f.DisplayName), new R(avr.X, avr.Y + 9, 36, 20), 14, 0xFFFFFFFF, 700, 1); }
                Gfx.DrawText(f.DisplayName, new R(row.X + 56, row.Y + 8, pw - 60, 18), 14, Th.Text, 600);
                Gfx.DrawText(f.Username, new R(row.X + 56, row.Y + 27, pw - 60, 16), 12, Th.Sub, 400);
                if (UI.Click(UI.Id("fp_fr_" + f.Id), row)) { OpenFullProfile(f.Id, "@me"); Gfx.PopClip(); return; }
                cy += 54;
            }
        }
        else
        {
            if (v.P.MutualGuilds.Count == 0)
            {
                Gfx.DrawText(v.P.Loading ? "Загрузка…" : "Нет общих серверов", new R(px, cy + 20, pw, 20), 14, Th.Dim, 500, 1);
                cy += 60;
            }
            foreach (var (gid, gnick) in v.P.MutualGuilds)
            {
                DiscordGuild? g;
                lock (dc.Guilds) g = dc.Guilds.FirstOrDefault(x2 => x2.Id == gid);
                if (g == null) continue;
                var row = new R(px - 8, cy, pw + 16, 52);
                bool hov = UI.Hover(row);
                if (hov) Gfx.FillRect(row, Th.Hover, 6);
                var gi = g.IconUrl != null ? ImageCache.Get(g.IconUrl, 64, ImgMask.Circle) : null;
                var gr = new R(row.X + 8, row.Y + 8, 36, 36);
                if (gi != null) Gfx.DrawBitmap(gi, gr);
                else { Gfx.FillRect(gr, Th.Card, 12); Gfx.DrawText(FirstGrapheme(g.Name), new R(gr.X, gr.Y + 9, 36, 20), 13, Th.Text, 700, 1); }
                Gfx.DrawText(g.Name, new R(row.X + 56, row.Y + (gnick.Length > 0 ? 8 : 16), pw - 60, 18), 14, Th.Text, 600);
                if (gnick.Length > 0) Gfx.DrawText(gnick, new R(row.X + 56, row.Y + 27, pw - 60, 16), 12, Th.Sub, 400);
                if (UI.Click(UI.Id("fp_g_" + gid), row))
                {
                    CloseFullProfile();
                    var first = g.Channels.FirstOrDefault(c => c.Type == 0 || c.Type == 5);
                    _showFriendsView = false; _inVoiceStage = false;
                    SwitchToChannel(g.Id, first?.Id ?? "");
                    Gfx.PopClip();
                    return;
                }
                cy += 54;
            }
        }
        float total = cy + _fullProfileScroll - content.Y + 12;
        _fullProfileMax = MathF.Max(0, total - content.H);
        Gfx.PopClip();
    }

    // ---------------- right-click user menu (Discord layout) ----------------

    /// <summary>Opens the user context menu for any user row (voice, member list, message author, DM).</summary>
    internal static void OpenUserContextMenu(string uid, string username, string guildId, float mx, float my, VoiceMember? voice = null)
    {
        _ctxStreamUserId = null; _audioPopupMode = 0; _profileUserId = null; _menuItems = null;
        var vm = voice ?? FindVoiceMember(uid);
        _ctxUser = vm ?? new VoiceMember { UserId = uid, Username = username };
        _ctxUserInVoice = vm != null;
        _ctxGuildId = string.IsNullOrEmpty(guildId) ? "@me" : guildId;
        _ctxX = Math.Clamp(mx, 8, Gfx.W - 252);
        _ctxY = my;
        _ctxOpenedTick = Environment.TickCount64;
        DiscordClient.Instance.GetProfile(uid, _ctxGuildId);
    }

    private static bool _ctxUserInVoice;
    private static long _ctxOpenedTick;

    private static bool CtxRow(R menu, ref float y, string id, string label, string icon, uint color)
    {
        var row = new R(menu.X + 6, y, menu.W - 12, 32);
        bool hov = UI.Hover(row);
        if (hov) Gfx.FillRect(row, color == Th.Red ? Th.Red : Th.Brand, 4);
        uint tc = hov ? 0xFFFFFFFF : color;
        Gfx.DrawText(label, new R(row.X + 10, row.Y + 8, row.W - 40, 17), 13.5f, tc, 500);
        if (icon.Length > 0) Gfx.DrawIcon(icon, "", new R(row.Right - 26, row.Y + 8, 16, 16), 15, tc);
        y += 34;
        return UI.Click(UI.Id("uctx_" + id), row);
    }

    private static void CtxSep(R menu, ref float y)
    {
        Gfx.FillRect(new R(menu.X + 12, y + 3, menu.W - 24, 1), 0x22FFFFFF);
        y += 8;
    }

    private static void DrawUserContextMenu()
    {
        if (_ctxUser == null) return;
        var vm = _ctxUser;
        var dc = DiscordClient.Instance;
        string uid = vm.UserId;
        bool me = uid == dc.Me.Id;
        string name = dc.GetMemberName(_ctxGuildId, uid, vm.Username);
        var p = dc.GetProfile(uid, _ctxGuildId);
        string uname = p.Username.Length > 0 ? p.Username : vm.Username;

        float h = _ctxMenuH;
        float my = Math.Clamp(_ctxY, TopH + 8, MathF.Max(TopH + 8, Gfx.H - h - 8));
        var menu = new R(_ctxX, my, 236, h);
        _overlayCutouts.Add(menu);
        if ((UI.Pressed || UI.RightClicked) && !menu.Contains(UI.MX, UI.MY) && Environment.TickCount64 - _ctxOpenedTick > 120)
        { _ctxUser = null; return; }

        Gfx.FillRect(new R(menu.X - 1, menu.Y + 2, menu.W + 2, menu.H + 2), 0x50000000, 8);
        Gfx.FillRect(menu, 0xFF111214, 6);
        Gfx.StrokeRect(menu, 0x22FFFFFF, 1, 6);

        float y = menu.Y + 6;
        if (CtxRow(menu, ref y, "profile", "Профиль", IcUserRound, Th.Text)) { var (px, py) = (menu.Right + 6, menu.Y); _ctxUser = null; OpenUserProfile(uid, _ctxGuildId, px - 12, py + 40); return; }
        if (CtxRow(menu, ref y, "mention", "Упомянуть", IcAt, Th.Text)) { App.AppendChatInputText($"<@{uid}> "); _ctxUser = null; return; }
        if (!me)
        {
            if (CtxRow(menu, ref y, "dm", "Написать сообщение", IcMsg, Th.Text))
            { _ctxUser = null; _showFriendsView = false; _inVoiceStage = false; _ = ShellAsync.OpenDmAsync(uid); return; }
            if (CtxRow(menu, ref y, "call", "Позвонить", IcPhone, Th.Text))
            { _ctxUser = null; _ = ShellAsync.OpenDmAndCallAsync(uid, _muted, _deafened); return; }
            if (CtxRow(menu, ref y, "note", string.IsNullOrEmpty(p.Note) ? "Добавить заметку" : "Изменить заметку", IcNote, Th.Text))
            {
                float px = menu.Right + 6, py = menu.Y;
                _ctxUser = null;
                OpenUserProfile(uid, _ctxGuildId, px - 12, py + 40);
                _profileField = 1;
                App.SetSearchInputText(p.Note);
                return;
            }
        }

        if (_ctxUserInVoice && !me)
        {
            CtxSep(menu, ref y);
            float volPct = dc.GetUserVolume(uid) * 100f;
            if (UI.Slider(UI.Id("ctx_vol"), new R(menu.X + 14, y, menu.W - 28, 38), "Громкость пользователя", ref volPct, 0f, 200f, "%"))
                dc.SetUserVolume(uid, volPct / 100f);
            y += 42;
            bool isMuted = volPct < 1f;
            if (UI.Toggle(UI.Id("ctx_mute"), new R(menu.X + 8, y, menu.W - 16, 30), "Заглушить", isMuted))
                dc.SetUserVolume(uid, isMuted ? 1.0f : 0.0f);
            y += 34;
            if (vm.SelfStream)
            {
                if (UI.Button(UI.Id("ctx_watch"), new R(menu.X + 8, y, menu.W - 16, 30), "Смотреть стрим", Th.Brand, 0xFFFFFFFF, 4, 13f))
                {
                    _inVoiceStage = true;
                    _ = dc.WatchStreamAsync(_ctxGuildId, vm.ChannelId, vm.UserId, vm.Username, focusImmediately: true, selfMute: _muted, selfDeaf: _deafened);
                    _ctxUser = null;
                    return;
                }
                y += 36;
            }
        }

        if (!me)
        {
            CtxSep(menu, ref y);
            int rel = dc.RelationshipType(uid);
            switch (rel)
            {
                case 1:
                    if (CtxRow(menu, ref y, "unfriend", "Удалить из друзей", "", Th.Red))
                    {
                        _ctxUser = null;
                        Confirm("Удалить «" + name + "»", "Вы уверены, что хотите удалить " + name + " из друзей?", "Удалить из друзей", () => { _ = dc.RemoveRelationshipAsync(uid); Toast("Удалён из друзей"); });
                        return;
                    }
                    break;
                case 3:
                    if (CtxRow(menu, ref y, "accept", "Принять запрос дружбы", IcUserCheck, Th.Green)) { _ = dc.AcceptFriendRequestAsync(uid); _ctxUser = null; Toast("Запрос принят"); return; }
                    break;
                case 4:
                    if (CtxRow(menu, ref y, "cancelreq", "Отменить запрос дружбы", "", Th.Text)) { _ = dc.RemoveRelationshipAsync(uid); _ctxUser = null; Toast("Запрос отменён"); return; }
                    break;
                case 0:
                    if (!p.IsBot && CtxRow(menu, ref y, "addfriend", "Добавить в друзья", IcUserPlus, Th.Text)) { _ = dc.SendFriendRequestAsync(uid, uname); _ctxUser = null; Toast("Запрос дружбы отправлен"); return; }
                    break;
            }
            if (rel == 2)
            {
                if (CtxRow(menu, ref y, "unblock", "Разблокировать", "", Th.Text)) { _ = dc.RemoveRelationshipAsync(uid); _ctxUser = null; Toast("Пользователь разблокирован"); return; }
            }
            else if (CtxRow(menu, ref y, "block", "Заблокировать", IcBan, Th.Red))
            {
                _ctxUser = null;
                Confirm("Заблокировать «" + name + "»?", "Вы не будете видеть его сообщения, а он не сможет писать вам в личку.", "Заблокировать", () => { _ = dc.BlockUserAsync(uid); Toast("Пользователь заблокирован"); });
                return;
            }
        }

        CtxSep(menu, ref y);
        if (CtxRow(menu, ref y, "copyid", "Копировать ID пользователя", IcCopy, Th.Sub))
        {
            W.CopyText(App.Hwnd, uid);
            Toast("ID скопирован: " + uid);
            _ctxUser = null;
            return;
        }
        float nh = y + 4 - menu.Y;
        if (MathF.Abs(nh - _ctxMenuH) > 0.5f) { _ctxMenuH = nh; UI.Animate(); }
    }
}
