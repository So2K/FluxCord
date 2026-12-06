namespace FluxCord;

public sealed partial class DiscordClient
{
    /// <summary>Raw (non-inherited) notify level: 0 all, 1 mentions, 2 nothing, 3 default/inherit.</summary>
    public int RawNotifyLevel(string guildId, string? channelId)
    {
        if (!NotifySettings.TryGetValue(guildId, out var ns)) return 3;
        if (channelId == null) return ns.Level;
        return ns.Channels.TryGetValue(channelId, out var co) ? co.Level : 3;
    }

    public void MarkChannelRead(string guildId, string channelId)
    {
        string last = "";
        if (Messages.TryGetValue(channelId, out var list)) lock (list) last = list.Count > 0 ? list[^1].Id : "";
        if (string.IsNullOrEmpty(last))
        {
            DiscordChannel? c = null;
            lock (Guilds) c = Guilds.FirstOrDefault(g => g.Id == guildId)?.AllChannels.FirstOrDefault(x => x.Id == channelId);
            if (c == null) lock (DmChannels) c = DmChannels.FirstOrDefault(x => x.Id == channelId);
            last = c?.LastMessageId ?? "";
        }
        ClearChannelUnreadLocal(channelId);
        if (!IsDemoMode && ulong.TryParse(last, out _)) _ = AckMessageAsync(channelId, last);
        Notify();
    }
}

public static unsafe partial class Shell
{
    private static readonly (string Label, int Minutes)[] MuteDurations =
        [("На 15 минут", 15), ("На 1 час", 60), ("На 3 часа", 180), ("На 8 часов", 480), ("На 24 часа", 1440), ("Пока я не включу снова", 0)];

    private static void OpenMuteMenu(float x, float y, string guildId, string? channelId, string title)
    {
        var dc = DiscordClient.Instance;
        var items = new List<MenuItem>();
        foreach (var d in MuteDurations)
        {
            int min = d.Minutes;
            items.Add(new MenuItem(d.Label, Th.Text, () => { _ = dc.SetMuteAsync(guildId, channelId, true, min); Toast(title + ": уведомления заглушены"); }));
        }
        OpenMenu(x, y, items, title);
    }

    private static void AddNotifyItems(List<MenuItem> items, string guildId, string? channelId)
    {
        var dc = DiscordClient.Instance;
        int cur = dc.RawNotifyLevel(guildId, channelId);
        string[] names = channelId == null
            ? ["Все сообщения", "Только @упоминания", "Ничего"]
            : ["Все сообщения", "Только @упоминания", "Ничего", "Как у категории/сервера"];
        int[] levels = channelId == null ? [0, 1, 2] : [0, 1, 2, 3];
        if (channelId == null && cur == 3) cur = dc.GuildDefaultNotify.TryGetValue(guildId, out var gd) ? gd : 0;
        for (int i = 0; i < levels.Length; i++)
        {
            int lv = levels[i];
            items.Add(new MenuItem((cur == lv ? "● " : "○ ") + names[i], cur == lv ? Th.Text : Th.Sub, () => _ = dc.SetNotifyLevelAsync(guildId, channelId, lv)));
        }
    }

    internal static void OpenGuildMenu(DiscordGuild g, float x, float y)
    {
        var dc = DiscordClient.Instance;
        bool muted = dc.IsGuildMuted(g.Id);
        var items = new List<MenuItem>
        {
            new("Отметить как прочитанное", Th.Text, () => { _ = dc.MarkGuildReadAsync(g.Id); Toast("Сервер отмечен прочитанным"); }),
            new("", 0, null, true),
        };
        var first = g.Channels.FirstOrDefault(c => c.Type is 0 or 5);
        if (first != null)
            items.Add(new MenuItem("Пригласить людей", Th.Brand, () => dc.CreateInviteThen(first.Id, url =>
            {
                if (url != null) App.InvokeOnUiThread(() => { W.CopyText(App.Hwnd, url); Toast("Ссылка-приглашение скопирована: " + url, 4000); });
                else Toast("Не удалось создать приглашение");
            })));
        items.Add(muted
            ? new MenuItem("Включить звук сервера", Th.Text, () => _ = dc.SetMuteAsync(g.Id, null, false))
            : new MenuItem("Заглушить сервер  ›", Th.Text, () => OpenMuteMenu(x, y, g.Id, null, g.Name)));
        items.Add(new MenuItem("", 0, null, true));
        AddNotifyItems(items, g.Id, null);
        items.Add(new MenuItem("", 0, null, true));
        items.Add(new MenuItem("Копировать ID сервера", Th.Sub, () => { W.CopyText(App.Hwnd, g.Id); Toast("ID скопирован"); }));
        OpenMenu(x, y, items, g.Name);
    }

    internal static void OpenChannelMenu(DiscordChannel ch, float x, float y)
    {
        var dc = DiscordClient.Instance;
        string gid = ch.IsDmOrGroup ? "@me" : ch.GuildId;
        bool muted = ch.IsDmOrGroup ? dc.EffectiveNotifyLevel("@me", ch.Id) == 1 : dc.IsChannelMuted(gid, ch.Id);
        string title = ch.IsDmOrGroup ? ch.Name : "#" + ch.Name;
        var items = new List<MenuItem>
        {
            new("Отметить как прочитанное", Th.Text, () => dc.MarkChannelRead(gid, ch.Id)),
            new("", 0, null, true),
        };
        items.Add(muted
            ? new MenuItem(ch.IsDmOrGroup ? "Включить уведомления" : "Включить звук канала", Th.Text, () => _ = dc.SetMuteAsync(gid, ch.Id, false))
            : new MenuItem((ch.IsDmOrGroup ? "Заглушить беседу" : "Заглушить канал") + "  ›", Th.Text, () => OpenMuteMenu(x, y, gid, ch.Id, title)));
        if (!ch.IsDmOrGroup)
        {
            items.Add(new MenuItem("", 0, null, true));
            AddNotifyItems(items, gid, ch.Id);
            items.Add(new MenuItem("", 0, null, true));
            items.Add(new MenuItem("Копировать ссылку", Th.Text, () => { W.CopyText(App.Hwnd, $"https://discord.com/channels/{gid}/{ch.Id}"); Toast("Ссылка скопирована"); }));
        }
        items.Add(new MenuItem("Копировать ID канала", Th.Sub, () => { W.CopyText(App.Hwnd, ch.Id); Toast("ID скопирован"); }));
        OpenMenu(x, y, items, title);
    }
}
