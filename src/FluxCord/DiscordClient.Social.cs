using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace FluxCord;

public sealed class GuildRole
{
    public string Id = "";
    public string Name = "";
    public uint Color;        // 0xRRGGBB, 0 = no colour
    public int Position;
    public bool Hoist;
}

public sealed class GuildEmoji
{
    public string Id = "";
    public string Name = "";
    public bool Animated;
    public string GuildId = "";
    public string Url => $"https://cdn.discordapp.com/emojis/{Id}.{(Animated ? "gif" : "png")}?size=96";
}

/// <summary>Per-guild / per-channel notification settings (user_guild_settings).</summary>
public sealed class GuildNotifySettings
{
    public bool Muted;
    public long MuteUntilMs;         // 0 = forever
    public int Level = 3;            // 0 all, 1 mentions, 2 nothing, 3 default
    public bool SuppressEveryone;
    public bool SuppressRoles;
    public Dictionary<string, (bool Muted, long Until, int Level)> Channels = new();
}

/// <summary>Roles, member data, notification policy, read-state sync and extra gateway events.</summary>
public sealed partial class DiscordClient
{
    /// <summary>"guildId:userId" -> role ids</summary>
    public ConcurrentDictionary<string, string[]> MemberRoles { get; } = new();
    /// <summary>guildId -> settings</summary>
    public ConcurrentDictionary<string, GuildNotifySettings> NotifySettings { get; } = new();
    /// <summary>guildId -> default_message_notifications (0 all, 1 mentions)</summary>
    public ConcurrentDictionary<string, int> GuildDefaultNotify { get; } = new();
    /// <summary>channelId -> last read message id (snowflake)</summary>
    public ConcurrentDictionary<string, ulong> LastReadIds { get; } = new();
    /// <summary>channelId -> users currently typing (userId -> (name, until))</summary>
    public ConcurrentDictionary<string, ConcurrentDictionary<string, (string Name, long Until)>> TypingMulti { get; } = new();

    private string _myCustomStatusJson = ""; // activity object for op 3 so a status change never wipes the custom status
    private readonly ConcurrentDictionary<string, long> _lastAckTick = new();
    private readonly ConcurrentDictionary<string, byte> _requestedMembers = new();

    // ───────────────────────────── Resolvers for the markdown renderer ─────────────────────────────

    public void InstallMarkdownResolvers()
    {
        Gfx.MdResolveUser = id =>
        {
            string gid = ActiveGuildId;
            if (!string.IsNullOrEmpty(gid) && gid != "@me" && GuildNicks.TryGetValue(gid + ":" + id, out var nick) && !string.IsNullOrEmpty(nick)) return nick;
            if (Users.TryGetValue(id, out var u)) return !string.IsNullOrEmpty(u.DisplayName) ? u.DisplayName : u.Username;
            if (id == Me.Id) return Me.DisplayName;
            return null;
        };
        Gfx.MdResolveRole = id =>
        {
            lock (Guilds)
                foreach (var g in Guilds)
                    if (g.Roles.TryGetValue(id, out var r)) return (r.Name, r.Color);
            return null;
        };
        Gfx.MdResolveChannel = id =>
        {
            lock (Guilds)
                foreach (var g in Guilds)
                {
                    var c = g.AllChannels.FirstOrDefault(x => x.Id == id) ?? g.Channels.FirstOrDefault(x => x.Id == id);
                    if (c != null) return c.Name;
                }
            lock (DmChannels) { var d = DmChannels.FirstOrDefault(x => x.Id == id); if (d != null) return d.Name; }
            return null;
        };
        Gfx.MdMyId = Me.Id;
    }

    // ───────────────────────────── Roles / names / colours ─────────────────────────────

    public string GuildIdOfChannel(string channelId)
    {
        if (string.IsNullOrEmpty(channelId)) return "";
        lock (DmChannels) if (DmChannels.Any(x => x.Id == channelId)) return "@me";
        lock (Guilds)
            foreach (var g in Guilds)
                if (g.AllChannels.Any(c => c.Id == channelId) || g.Channels.Any(c => c.Id == channelId)) return g.Id;
        return "";
    }

    /// <summary>Highest coloured role colour (argb) of a guild member, 0 if none.</summary>
    public uint GetMemberColor(string guildId, string userId)
    {
        if (string.IsNullOrEmpty(guildId) || guildId == "@me" || !MemberRoles.TryGetValue(guildId + ":" + userId, out var roles) || roles.Length == 0) return 0;
        DiscordGuild? g;
        lock (Guilds) g = Guilds.FirstOrDefault(x => x.Id == guildId);
        if (g == null) return 0;
        GuildRole? best = null;
        foreach (var rid in roles)
            if (g.Roles.TryGetValue(rid, out var r) && r.Color != 0 && (best == null || r.Position > best.Position)) best = r;
        return best == null ? 0 : (0xFF000000u | best.Color);
    }

    public string GetMemberName(string guildId, string userId, string fallback)
    {
        if (!string.IsNullOrEmpty(guildId) && guildId != "@me" && GuildNicks.TryGetValue(guildId + ":" + userId, out var nick) && !string.IsNullOrEmpty(nick)) return nick;
        if (Users.TryGetValue(userId, out var u) && !string.IsNullOrEmpty(u.DisplayName) && u.DisplayName != "User") return u.DisplayName;
        return fallback;
    }

    public List<GuildRole> GetMemberRoleList(string guildId, string userId)
    {
        var res = new List<GuildRole>();
        if (!MemberRoles.TryGetValue(guildId + ":" + userId, out var roles)) return res;
        DiscordGuild? g;
        lock (Guilds) g = Guilds.FirstOrDefault(x => x.Id == guildId);
        if (g == null) return res;
        foreach (var rid in roles) if (g.Roles.TryGetValue(rid, out var r)) res.Add(r);
        res.Sort((a, b) => b.Position.CompareTo(a.Position));
        return res;
    }

    internal static void ParseRoleInto(DiscordGuild g, JsonElement rEl)
    {
        string rid = rEl.TryGetProperty("id", out var rie) ? rie.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(rid)) return;
        uint color = 0;
        if (rEl.TryGetProperty("color", out var ce) && ce.ValueKind == JsonValueKind.Number) color = (uint)ce.GetInt64() & 0xFFFFFF;
        if (color == 0 && rEl.TryGetProperty("colors", out var cs) && cs.ValueKind == JsonValueKind.Object &&
            cs.TryGetProperty("primary_color", out var pc) && pc.ValueKind == JsonValueKind.Number) color = (uint)pc.GetInt64() & 0xFFFFFF;
        g.Roles[rid] = new GuildRole
        {
            Id = rid,
            Name = rEl.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            Color = color,
            Position = rEl.TryGetProperty("position", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0,
            Hoist = rEl.TryGetProperty("hoist", out var h) && h.ValueKind == JsonValueKind.True,
        };
        g.RolePerms[rid] = rEl.TryGetProperty("permissions", out var pe) ? ParsePermBits(pe) : 0UL;
        if (rid == g.Id) g.EveryonePerms = g.RolePerms[rid];
    }

    internal static void ParseEmojisInto(DiscordGuild g, JsonElement arr)
    {
        var list = new List<GuildEmoji>();
        foreach (var e in arr.EnumerateArray())
        {
            string id = e.TryGetProperty("id", out var ie) ? ie.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(id)) continue;
            if (e.TryGetProperty("available", out var av) && av.ValueKind == JsonValueKind.False) continue;
            list.Add(new GuildEmoji
            {
                Id = id,
                Name = e.TryGetProperty("name", out var ne) ? ne.GetString() ?? "" : "",
                Animated = e.TryGetProperty("animated", out var an) && an.ValueKind == JsonValueKind.True,
                GuildId = g.Id,
            });
        }
        g.Emojis = list;
    }

    /// <summary>Stores nick + roles from a guild member object (message.member, GUILD_MEMBER_UPDATE, chunks...).</summary>
    internal void IngestMember(string guildId, string userId, JsonElement mm)
    {
        if (string.IsNullOrEmpty(guildId) || string.IsNullOrEmpty(userId) || mm.ValueKind != JsonValueKind.Object) return;
        if (mm.TryGetProperty("nick", out var nk))
        {
            if (nk.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(nk.GetString())) GuildNicks[guildId + ":" + userId] = nk.GetString()!;
            else if (nk.ValueKind == JsonValueKind.Null) GuildNicks.TryRemove(guildId + ":" + userId, out _);
        }
        if (mm.TryGetProperty("roles", out var rl) && rl.ValueKind == JsonValueKind.Array)
        {
            var arr = new List<string>(rl.GetArrayLength());
            foreach (var r in rl.EnumerateArray()) if (r.ValueKind == JsonValueKind.String) arr.Add(r.GetString()!);
            MemberRoles[guildId + ":" + userId] = [.. arr];
        }
        var mset = GuildMemberIds.GetOrAdd(guildId, _ => new HashSet<string>());
        lock (mset) mset.Add(userId);
        if (mm.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object) IngestUser(u);
    }

    internal void IngestUser(JsonElement u)
    {
        string id = u.TryGetProperty("id", out var ie) ? ie.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(id)) return;
        string un = u.TryGetProperty("username", out var une) && une.ValueKind == JsonValueKind.String ? une.GetString() ?? "" : "";
        string gn = u.TryGetProperty("global_name", out var gne) && gne.ValueKind == JsonValueKind.String ? gne.GetString() ?? "" : "";
        string av = u.TryGetProperty("avatar", out var ave) && ave.ValueKind == JsonValueKind.String ? ave.GetString() ?? "" : "";
        if (Users.TryGetValue(id, out var ex))
        {
            if (!string.IsNullOrEmpty(un)) ex.Username = un;
            if (!string.IsNullOrEmpty(gn) || !string.IsNullOrEmpty(un)) ex.DisplayName = string.IsNullOrEmpty(gn) ? un : gn;
            if (!string.IsNullOrEmpty(av)) ex.Avatar = av;
        }
        else if (!string.IsNullOrEmpty(un))
            Users[id] = new DiscordUser { Id = id, Username = un, DisplayName = string.IsNullOrEmpty(gn) ? un : gn, Avatar = av };
    }

    /// <summary>Called from ParseMessage: author member, mentioned users, reply target, mention-of-me flag.</summary>
    internal void IngestMessageMeta(JsonElement d, DiscordMessage msg)
    {
        string gid = d.TryGetProperty("guild_id", out var ge) && ge.ValueKind == JsonValueKind.String ? ge.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(gid)) gid = GuildIdOfChannel(msg.ChannelId);
        msg.GuildId = gid;
        if (d.TryGetProperty("author", out var au) && au.ValueKind == JsonValueKind.Object) IngestUser(au);
        if (gid != "@me" && d.TryGetProperty("member", out var mem)) IngestMember(gid, msg.AuthorId, mem);
        bool mentionsMe = false;
        if (d.TryGetProperty("mentions", out var ments) && ments.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in ments.EnumerateArray())
            {
                IngestUser(m);
                string mid = m.TryGetProperty("id", out var mie) ? mie.GetString() ?? "" : "";
                if (mid == Me.Id) mentionsMe = true;
                if (gid != "@me" && m.TryGetProperty("member", out var mm)) IngestMember(gid, mid, mm);
            }
        }
        bool everyone = d.TryGetProperty("mention_everyone", out var me) && me.ValueKind == JsonValueKind.True;
        bool roleHit = false;
        if (gid != "@me" && d.TryGetProperty("mention_roles", out var mr) && mr.ValueKind == JsonValueKind.Array && mr.GetArrayLength() > 0)
        {
            DiscordGuild? g;
            lock (Guilds) g = Guilds.FirstOrDefault(x => x.Id == gid);
            if (g != null) foreach (var r in mr.EnumerateArray()) if (r.ValueKind == JsonValueKind.String && g.MyRoleIds.Contains(r.GetString()!)) roleHit = true;
        }
        var ns = NotifySettings.TryGetValue(gid, out var nsv) ? nsv : null;
        msg.MentionsMe = msg.AuthorId != Me.Id && (mentionsMe || (everyone && !(ns?.SuppressEveryone ?? false)) || (roleHit && !(ns?.SuppressRoles ?? false)));
        if (d.TryGetProperty("referenced_message", out var refm) && refm.ValueKind == JsonValueKind.Object)
        {
            msg.ReplyToId = refm.TryGetProperty("id", out var rid) ? rid.GetString() ?? "" : "";
            if (refm.TryGetProperty("author", out var rau) && rau.ValueKind == JsonValueKind.Object)
            {
                IngestUser(rau);
                msg.ReplyAuthorId = rau.TryGetProperty("id", out var raid) ? raid.GetString() ?? "" : "";
                msg.ReplyAuthorAvatar = rau.TryGetProperty("avatar", out var rav) && rav.ValueKind == JsonValueKind.String ? rav.GetString() ?? "" : "";
                string rgn = rau.TryGetProperty("global_name", out var rg) && rg.ValueKind == JsonValueKind.String ? rg.GetString() ?? "" : "";
                msg.ReplyAuthorName = !string.IsNullOrEmpty(rgn) ? rgn : (rau.TryGetProperty("username", out var run) ? run.GetString() ?? "" : "");
                if (msg.ReplyAuthorId == Me.Id && msg.AuthorId != Me.Id)
                {
                    // Replies ping unless the author turned the ping off (it then is not in mentions)
                    if (mentionsMe) msg.MentionsMe = true;
                }
            }
            string rc = refm.TryGetProperty("content", out var rcnt) ? rcnt.GetString() ?? "" : "";
            msg.ReplyContent = rc;
        }
        else if (d.TryGetProperty("message_reference", out var mref) && mref.ValueKind == JsonValueKind.Object && msg.MsgType == 19)
        {
            msg.ReplyToId = mref.TryGetProperty("message_id", out var rmid) ? rmid.GetString() ?? "" : "";
            msg.ReplyContent = "Исходное сообщение удалено";
        }
    }

    /// <summary>Plain text for notifications and previews: mentions, channels, roles and emoji resolved.</summary>
    public string ToPlainText(string s)
    {
        if (string.IsNullOrEmpty(s) || s.IndexOf('<') < 0) return s;
        var sb = new StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            if (s[i] == '<')
            {
                int close = s.IndexOf('>', i + 1);
                if (close > i + 1 && close - i < 100)
                {
                    string body = s[(i + 1)..close];
                    string? rep = null;
                    if (body.StartsWith("@&")) rep = "@" + (Gfx.MdResolveRole?.Invoke(body[2..])?.Name ?? "роль");
                    else if (body.StartsWith("@!")) rep = "@" + (Gfx.MdResolveUser?.Invoke(body[2..]) ?? "user");
                    else if (body.StartsWith('@')) rep = "@" + (Gfx.MdResolveUser?.Invoke(body[1..]) ?? "user");
                    else if (body.StartsWith('#')) rep = "#" + (Gfx.MdResolveChannel?.Invoke(body[1..]) ?? "канал");
                    else if (body.StartsWith(':') || body.StartsWith("a:")) { int c1 = body.IndexOf(':'); int c2 = body.IndexOf(':', c1 + 1); if (c2 > c1) rep = ":" + body[(c1 + 1)..c2] + ":"; }
                    else if (body.StartsWith("t:")) rep = "🕒";
                    if (rep != null) { sb.Append(rep); i = close + 1; continue; }
                }
            }
            sb.Append(s[i++]);
        }
        return sb.ToString();
    }

    /// <summary>One-line preview like Discord's reply bar: mentions resolved, markdown markers and block prefixes dropped.</summary>
    public string ToSnippet(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = ToPlainText(s);
        var sb = new StringBuilder(s.Length);
        bool inFence = false;
        foreach (var raw in s.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.TrimStart().StartsWith("```")) { inFence = !inFence; continue; }
            if (!inFence)
            {
                string t = line.TrimStart();
                if (t.StartsWith(">>> ")) t = t[4..];
                else if (t.StartsWith("> ")) t = t[2..];
                if (t.StartsWith("-# ")) t = t[3..];
                else if (t.StartsWith("### ")) t = t[4..];
                else if (t.StartsWith("## ")) t = t[3..];
                else if (t.StartsWith("# ")) t = t[2..];
                line = t;
            }
            if (line.Length == 0) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(line);
        }
        string r = sb.ToString().Replace("**", "").Replace("__", "").Replace("~~", "").Replace("`", "");
        if (r.Contains("||")) r = System.Text.RegularExpressions.Regex.Replace(r, @"\|\|.+?\|\|", "▮▮▮▮");
        return r;
    }

    // ───────────────────────────── Notification policy ─────────────────────────────

    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public bool IsChannelMuted(string guildId, string channelId)
    {
        if (string.IsNullOrEmpty(guildId) || !NotifySettings.TryGetValue(guildId, out var ns)) return false;
        if (ns.Channels.TryGetValue(channelId, out var co) && co.Muted && (co.Until == 0 || co.Until > NowMs)) return true;
        // Muted category mutes its children
        string parent = "";
        lock (Guilds) { var g = Guilds.FirstOrDefault(x => x.Id == guildId); parent = g?.AllChannels.FirstOrDefault(c => c.Id == channelId)?.ParentId ?? ""; }
        if (!string.IsNullOrEmpty(parent) && ns.Channels.TryGetValue(parent, out var po) && po.Muted && (po.Until == 0 || po.Until > NowMs)) return true;
        return false;
    }

    public bool IsGuildMuted(string guildId) =>
        !string.IsNullOrEmpty(guildId) && NotifySettings.TryGetValue(guildId, out var ns) && ns.Muted && (ns.MuteUntilMs == 0 || ns.MuteUntilMs > NowMs);

    /// <summary>0 = all messages, 1 = only mentions, 2 = nothing</summary>
    public int EffectiveNotifyLevel(string guildId, string channelId)
    {
        if (guildId == "@me")
        {
            if (NotifySettings.TryGetValue("@me", out var dmns) && dmns.Channels.TryGetValue(channelId, out var dco) && dco.Muted && (dco.Until == 0 || dco.Until > NowMs)) return 1;
            return 0;
        }
        int level = 3;
        if (NotifySettings.TryGetValue(guildId, out var ns))
        {
            if (ns.Channels.TryGetValue(channelId, out var co) && co.Level != 3) level = co.Level;
            if (level == 3) level = ns.Level;
        }
        if (level == 3) level = GuildDefaultNotify.TryGetValue(guildId, out var gd) ? gd : 0;
        if (level == 0 && (IsGuildMuted(guildId) || IsChannelMuted(guildId, channelId))) level = 1;
        return level;
    }

    public bool ShouldNotify(DiscordMessage msg)
    {
        if (msg.AuthorId == Me.Id) return false;
        int lvl = EffectiveNotifyLevel(msg.GuildId, msg.ChannelId);
        if (lvl == 2) return false;
        if (lvl == 1) return msg.MentionsMe;
        return true;
    }

    private void ParseUserGuildSettingsEntry(JsonElement e)
    {
        string gid = e.TryGetProperty("guild_id", out var ge) && ge.ValueKind == JsonValueKind.String ? ge.GetString() ?? "@me" : "@me";
        var ns = new GuildNotifySettings
        {
            Muted = e.TryGetProperty("muted", out var mu) && mu.ValueKind == JsonValueKind.True,
            MuteUntilMs = ParseMuteUntil(e),
            Level = e.TryGetProperty("message_notifications", out var mn) && mn.ValueKind == JsonValueKind.Number ? mn.GetInt32() : 3,
            SuppressEveryone = e.TryGetProperty("suppress_everyone", out var se) && se.ValueKind == JsonValueKind.True,
            SuppressRoles = e.TryGetProperty("suppress_roles", out var sr) && sr.ValueKind == JsonValueKind.True,
        };
        if (e.TryGetProperty("channel_overrides", out var cos) && cos.ValueKind == JsonValueKind.Array)
        {
            foreach (var co in cos.EnumerateArray())
            {
                string cid = co.TryGetProperty("channel_id", out var ce) ? ce.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(cid)) continue;
                ns.Channels[cid] = (co.TryGetProperty("muted", out var cm) && cm.ValueKind == JsonValueKind.True, ParseMuteUntil(co),
                                    co.TryGetProperty("message_notifications", out var cmn) && cmn.ValueKind == JsonValueKind.Number ? cmn.GetInt32() : 3);
            }
        }
        NotifySettings[gid] = ns;
    }

    private static long ParseMuteUntil(JsonElement e)
    {
        if (e.TryGetProperty("mute_config", out var mc) && mc.ValueKind == JsonValueKind.Object &&
            mc.TryGetProperty("end_time", out var et) && et.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(et.GetString(), out var dto))
            return dto.ToUnixTimeMilliseconds();
        return 0;
    }

    internal void ParseUserGuildSettings(JsonElement d)
    {
        JsonElement entries = d.ValueKind == JsonValueKind.Array ? d
            : (d.ValueKind == JsonValueKind.Object && d.TryGetProperty("entries", out var en) && en.ValueKind == JsonValueKind.Array ? en : default);
        if (entries.ValueKind == JsonValueKind.Array)
            foreach (var e in entries.EnumerateArray()) ParseUserGuildSettingsEntry(e);
        else if (d.ValueKind == JsonValueKind.Object && d.TryGetProperty("guild_id", out _))
            ParseUserGuildSettingsEntry(d);
    }

    /// <summary>PATCH guild / channel notification settings (mute, level). channelId null = whole guild.</summary>
    public async Task SetMuteAsync(string guildId, string? channelId, bool muted, int minutes = 0)
    {
        if (string.IsNullOrEmpty(guildId)) return;
        var ns = NotifySettings.GetOrAdd(guildId, _ => new GuildNotifySettings());
        long until = muted && minutes > 0 ? NowMs + minutes * 60_000L : 0;
        if (channelId == null) { ns.Muted = muted; ns.MuteUntilMs = until; }
        else
        {
            var prev = ns.Channels.TryGetValue(channelId, out var p) ? p : (false, 0L, 3);
            ns.Channels[channelId] = (muted, until, prev.Item3);
        }
        Notify();
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            void MuteFields()
            {
                w.WriteBoolean("muted", muted);
                if (muted)
                {
                    w.WriteStartObject("mute_config");
                    if (until > 0) w.WriteString("end_time", DateTimeOffset.FromUnixTimeMilliseconds(until).ToString("o")); else w.WriteNull("end_time");
                    w.WriteNumber("selected_time_window", minutes > 0 ? minutes * 60 : -1);
                    w.WriteEndObject();
                }
            }
            if (channelId == null) MuteFields();
            else
            {
                w.WriteStartObject("channel_overrides");
                w.WriteStartObject(channelId);
                MuteFields();
                w.WriteEndObject();
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        var body = ms.ToArray();
        string url = guildId == "@me" ? "https://discord.com/api/v9/users/@me/guilds/%40me/settings" : $"https://discord.com/api/v9/users/@me/guilds/{guildId}/settings";
        try
        {
            using var resp = await SendRestAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Patch, url) { Content = new ByteArrayContent(body) };
                r.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return r;
            }, "SetMute");
        }
        catch { }
    }

    public async Task SetNotifyLevelAsync(string guildId, string? channelId, int level)
    {
        if (string.IsNullOrEmpty(guildId) || guildId == "@me") return;
        var ns = NotifySettings.GetOrAdd(guildId, _ => new GuildNotifySettings());
        if (channelId == null) ns.Level = level;
        else { var prev = ns.Channels.TryGetValue(channelId, out var p) ? p : (false, 0L, 3); ns.Channels[channelId] = (prev.Item1, prev.Item2, level); }
        Notify();
        string json = channelId == null
            ? $"{{\"message_notifications\":{level}}}"
            : $"{{\"channel_overrides\":{{\"{channelId}\":{{\"message_notifications\":{level}}}}}}}";
        var body = Encoding.UTF8.GetBytes(json);
        try
        {
            using var resp = await SendRestAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Patch, $"https://discord.com/api/v9/users/@me/guilds/{guildId}/settings") { Content = new ByteArrayContent(body) };
                r.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return r;
            }, "SetNotifyLevel");
        }
        catch { }
    }

    // ───────────────────────────── Read states ─────────────────────────────

    /// <summary>Marks the channel read up to messageId on Discord (syncs phone and other clients).</summary>
    public async Task AckMessageAsync(string channelId, string messageId, bool force = false)
    {
        if (IsDemoMode || string.IsNullOrEmpty(_token) || string.IsNullOrEmpty(channelId) || string.IsNullOrEmpty(messageId)) return;
        if (!ulong.TryParse(messageId, out var mid)) return;
        ulong prev = LastReadIds.TryGetValue(channelId, out var pv) ? pv : 0UL;
        if (!force && prev >= mid) return;
        long now = Environment.TickCount64;
        if (!force && _lastAckTick.TryGetValue(channelId, out var t) && now - t < 1500)
        {
            LastReadIds[channelId] = Math.Max(mid, prev);
            _ = Task.Delay(1600).ContinueWith(_ => AckMessageAsync(channelId, messageId, force: true));
            return;
        }
        _lastAckTick[channelId] = now;
        LastReadIds[channelId] = mid;
        var body = Encoding.UTF8.GetBytes("{\"token\":null}");
        try
        {
            using var resp = await SendRestAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Post, $"https://discord.com/api/v9/channels/{channelId}/messages/{messageId}/ack") { Content = new ByteArrayContent(body) };
                r.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return r;
            }, "Ack");
        }
        catch { }
    }

    public void AckChannelLatest(string channelId)
    {
        if (!Messages.TryGetValue(channelId, out var list)) return;
        string last;
        lock (list) last = list.Count > 0 ? list[^1].Id : "";
        if (!string.IsNullOrEmpty(last) && !last.Contains('-') && ulong.TryParse(last, out _)) _ = AckMessageAsync(channelId, last);
    }

    /// <summary>Marks a channel unread from the given message (context menu "mark unread").</summary>
    public async Task MarkUnreadAsync(string channelId, string messageId)
    {
        if (!ulong.TryParse(messageId, out var mid) || mid == 0) return;
        string prevId = (mid - 1).ToString();
        UnreadChannels[channelId] = 1;
        LastReadIds[channelId] = mid - 1;
        Notify();
        var body = Encoding.UTF8.GetBytes("{\"manual\":true,\"mention_count\":0}");
        try
        {
            using var resp = await SendRestAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Post, $"https://discord.com/api/v9/channels/{channelId}/messages/{prevId}/ack") { Content = new ByteArrayContent(body) };
                r.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return r;
            }, "MarkUnread");
        }
        catch { }
    }

    public async Task MarkGuildReadAsync(string guildId)
    {
        DiscordGuild? g;
        lock (Guilds) g = Guilds.FirstOrDefault(x => x.Id == guildId);
        if (g == null) return;
        var items = new List<(string Cid, string Mid)>();
        foreach (var c in g.AllChannels)
        {
            if (UnreadChannels.TryRemove(c.Id, out _) || c.MentionCount > 0)
                if (!string.IsNullOrEmpty(c.LastMessageId)) items.Add((c.Id, c.LastMessageId));
            c.MentionCount = 0;
        }
        g.MentionCount = 0;
        Notify();
        if (items.Count == 0) return;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteStartArray("read_states");
            foreach (var (cid, mid) in items)
            {
                w.WriteStartObject();
                w.WriteString("channel_id", cid);
                w.WriteString("message_id", mid);
                w.WriteNumber("read_state_type", 0);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        var body = ms.ToArray();
        try
        {
            using var resp = await SendRestAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Post, "https://discord.com/api/v9/read-states/ack-bulk") { Content = new ByteArrayContent(body) };
                r.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return r;
            }, "AckBulk");
        }
        catch { }
    }

    private void ParseMessageAck(JsonElement d)
    {
        string cid = d.TryGetProperty("channel_id", out var ce) ? ce.GetString() ?? "" : "";
        string mid = d.TryGetProperty("message_id", out var me) && me.ValueKind == JsonValueKind.String ? me.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(cid)) return;
        bool manual = d.TryGetProperty("manual", out var ma) && ma.ValueKind == JsonValueKind.True;
        if (ulong.TryParse(mid, out var u)) LastReadIds[cid] = u;
        if (manual) { UnreadChannels[cid] = 1; Notify(); return; }
        int mentions = d.TryGetProperty("mention_count", out var mc) && mc.ValueKind == JsonValueKind.Number ? mc.GetInt32() : 0;
        ClearChannelUnreadLocal(cid, mentions);
        Notify();
    }

    private void ClearChannelUnreadLocal(string cid, int remainingMentions = 0)
    {
        UnreadChannels.TryRemove(cid, out _);
        lock (DmChannels) { var dm = DmChannels.FirstOrDefault(x => x.Id == cid); if (dm != null) { dm.MentionCount = remainingMentions; return; } }
        lock (Guilds)
            foreach (var g in Guilds)
            {
                var gc = g.AllChannels.FirstOrDefault(x => x.Id == cid);
                if (gc == null) continue;
                g.MentionCount = Math.Max(0, g.MentionCount - gc.MentionCount + remainingMentions);
                gc.MentionCount = remainingMentions;
                if (remainingMentions > 0) UnreadChannels[cid] = remainingMentions;
                break;
            }
    }

    // ───────────────────────────── Extra gateway events ─────────────────────────────

    /// <summary>Returns true if handled.</summary>
    private bool HandleExtraDispatch(string type, JsonElement d)
    {
        switch (type)
        {
            case "MESSAGE_ACK": ParseMessageAck(d); return true;
            case "GUILD_MEMBER_LIST_UPDATE": ParseMemberListUpdate(d); return true;
            case "CHANNEL_UNREAD_UPDATE": return true;
            case "USER_GUILD_SETTINGS_UPDATE": ParseUserGuildSettings(d); Notify(); return true;
            case "GUILD_MEMBER_UPDATE":
            case "GUILD_MEMBER_ADD":
            {
                string gid = d.TryGetProperty("guild_id", out var ge) ? ge.GetString() ?? "" : "";
                string uid = d.TryGetProperty("user", out var ue) && ue.TryGetProperty("id", out var uie) ? uie.GetString() ?? "" : "";
                IngestMember(gid, uid, d);
                if (uid == Me.Id) RefreshMyRoles(gid);
                NotifyThrottled(250);
                return true;
            }
            case "GUILD_MEMBER_REMOVE":
            {
                string gid = d.TryGetProperty("guild_id", out var ge) ? ge.GetString() ?? "" : "";
                string uid = d.TryGetProperty("user", out var ue) && ue.TryGetProperty("id", out var uie) ? uie.GetString() ?? "" : "";
                if (GuildMemberIds.TryGetValue(gid, out var set)) lock (set) set.Remove(uid);
                MemberRoles.TryRemove(gid + ":" + uid, out _);
                NotifyThrottled(250);
                return true;
            }
            case "GUILD_MEMBERS_CHUNK":
            {
                string gid = d.TryGetProperty("guild_id", out var ge) ? ge.GetString() ?? "" : "";
                if (d.TryGetProperty("members", out var ms) && ms.ValueKind == JsonValueKind.Array)
                    foreach (var m in ms.EnumerateArray())
                    {
                        string uid = m.TryGetProperty("user", out var ue) && ue.TryGetProperty("id", out var uie) ? uie.GetString() ?? "" : "";
                        IngestMember(gid, uid, m);
                    }
                Gfx.InvalidateMarkdown();
                Notify();
                return true;
            }
            case "GUILD_ROLE_CREATE":
            case "GUILD_ROLE_UPDATE":
            {
                string gid = d.TryGetProperty("guild_id", out var ge) ? ge.GetString() ?? "" : "";
                if (!d.TryGetProperty("role", out var re)) return true;
                DiscordGuild? g;
                lock (Guilds) g = Guilds.FirstOrDefault(x => x.Id == gid);
                if (g == null) return true;
                ParseRoleInto(g, re);
                lock (Guilds) RebuildGuildVisibleChannels(g);
                Gfx.InvalidateMarkdown();
                Notify();
                return true;
            }
            case "GUILD_ROLE_DELETE":
            {
                string gid = d.TryGetProperty("guild_id", out var ge) ? ge.GetString() ?? "" : "";
                string rid = d.TryGetProperty("role_id", out var re) ? re.GetString() ?? "" : "";
                DiscordGuild? g;
                lock (Guilds) g = Guilds.FirstOrDefault(x => x.Id == gid);
                if (g == null) return true;
                g.Roles.Remove(rid);
                g.RolePerms.Remove(rid);
                g.MyRoleIds.Remove(rid);
                lock (Guilds) RebuildGuildVisibleChannels(g);
                Notify();
                return true;
            }
            case "GUILD_EMOJIS_UPDATE":
            {
                string gid = d.TryGetProperty("guild_id", out var ge) ? ge.GetString() ?? "" : "";
                DiscordGuild? g;
                lock (Guilds) g = Guilds.FirstOrDefault(x => x.Id == gid);
                if (g != null && d.TryGetProperty("emojis", out var em) && em.ValueKind == JsonValueKind.Array) ParseEmojisInto(g, em);
                return true;
            }
            case "GUILD_UPDATE":
            {
                string gid = d.TryGetProperty("id", out var ge) ? ge.GetString() ?? "" : "";
                DiscordGuild? g;
                lock (Guilds) g = Guilds.FirstOrDefault(x => x.Id == gid);
                if (g == null) return true;
                if (d.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) g.Name = n.GetString()!;
                if (d.TryGetProperty("icon", out var ic)) g.Icon = ic.ValueKind == JsonValueKind.String ? ic.GetString()! : "";
                if (d.TryGetProperty("default_message_notifications", out var dn) && dn.ValueKind == JsonValueKind.Number) GuildDefaultNotify[gid] = dn.GetInt32();
                if (d.TryGetProperty("roles", out var rl) && rl.ValueKind == JsonValueKind.Array) foreach (var r in rl.EnumerateArray()) ParseRoleInto(g, r);
                Notify();
                return true;
            }
            case "MESSAGE_REACTION_REMOVE_ALL":
            case "MESSAGE_REACTION_REMOVE_EMOJI":
            {
                string cid = d.TryGetProperty("channel_id", out var c) ? c.GetString() ?? "" : "";
                string mid = d.TryGetProperty("message_id", out var m) ? m.GetString() ?? "" : "";
                string key = "";
                if (type == "MESSAGE_REACTION_REMOVE_EMOJI" && d.TryGetProperty("emoji", out var em)) key = ParseEmojiKey(em).ApiKey;
                if (Messages.TryGetValue(cid, out var list))
                {
                    lock (list)
                    {
                        var msg = list.FirstOrDefault(x => x.Id == mid);
                        if (msg != null) msg.Reactions = type == "MESSAGE_REACTION_REMOVE_ALL" ? [] : msg.Reactions.Where(r => r.ApiKey != key).ToArray();
                    }
                    if (cid == ActiveChannelId) Notify();
                }
                return true;
            }
            case "CHANNEL_PINS_UPDATE":
            {
                string cid = d.TryGetProperty("channel_id", out var c) ? c.GetString() ?? "" : "";
                if (cid == ActiveChannelId && Shell.IsPinsOpen) _ = LoadPinnedMessagesAsync(cid);
                return true;
            }
            case "USER_UPDATE":
            {
                IngestUser(d);
                string id = d.TryGetProperty("id", out var ie) ? ie.GetString() ?? "" : "";
                if (id == Me.Id && Users.TryGetValue(id, out var u)) { Me.DisplayName = u.DisplayName; Me.Avatar = u.Avatar; }
                Notify();
                return true;
            }
        }
        return false;
    }

    private void RefreshMyRoles(string gid)
    {
        DiscordGuild? g;
        lock (Guilds) g = Guilds.FirstOrDefault(x => x.Id == gid);
        if (g == null) return;
        if (MemberRoles.TryGetValue(gid + ":" + Me.Id, out var roles))
        {
            g.MyRoleIds.Clear();
            foreach (var r in roles) g.MyRoleIds.Add(r);
        }
        lock (Guilds) RebuildGuildVisibleChannels(g);
    }

    /// <summary>OP 8: fetch nicks / roles for message authors we have no member data for.</summary>
    public void RequestMissingMembers(string guildId, IEnumerable<string> userIds)
    {
        if (string.IsNullOrEmpty(guildId) || guildId == "@me" || _gw?.State != WebSocketState.Open) return;
        var need = userIds.Where(u => !string.IsNullOrEmpty(u) && !MemberRoles.ContainsKey(guildId + ":" + u) && _requestedMembers.TryAdd(guildId + ":" + u, 0)).Distinct().Take(100).ToList();
        if (need.Count == 0) return;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("op", 8);
            w.WriteStartObject("d");
            w.WriteString("guild_id", guildId);
            w.WriteStartArray("user_ids");
            foreach (var u in need) w.WriteStringValue(u);
            w.WriteEndArray();
            w.WriteBoolean("presences", false);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        var gw = _gw;
        if (gw != null) _ = SendWsTextAsync(gw, Encoding.UTF8.GetString(ms.ToArray()), CancellationToken.None);
    }

    // ───────────────────────────── Status sync ─────────────────────────────

    /// <summary>Remembers our custom status activity (from SESSIONS_REPLACE) so op 3 keeps it.</summary>
    private void CaptureCustomStatus(JsonElement session)
    {
        if (!session.TryGetProperty("activities", out var acts) || acts.ValueKind != JsonValueKind.Array) return;
        foreach (var a in acts.EnumerateArray())
        {
            if (a.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.Number && t.GetInt32() == 4)
            {
                _myCustomStatusJson = a.GetRawText();
                Me.CustomStatus = a.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() ?? "" : "";
                return;
            }
        }
        _myCustomStatusJson = "";
        Me.CustomStatus = "";
    }

    /// <summary>Status lives in user settings: writing it there syncs every device (protobuf field 11.1.1).</summary>
    private async Task SyncStatusToSettingsAsync(string status)
    {
        var s = Encoding.UTF8.GetBytes(status);
        // StringValue{1: status}
        var sv = new List<byte> { 0x0A, (byte)s.Length }; sv.AddRange(s);
        // StatusSettings{1: StringValue}
        var ss = new List<byte> { 0x0A, (byte)sv.Count }; ss.AddRange(sv);
        // PreloadedUserSettings{11: StatusSettings}
        var root = new List<byte> { 0x5A, (byte)ss.Count }; root.AddRange(ss);
        string b64 = Convert.ToBase64String([.. root]);
        var body = Encoding.UTF8.GetBytes($"{{\"settings\":\"{b64}\"}}");
        try
        {
            using var resp = await SendRestAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Patch, "https://discord.com/api/v9/users/@me/settings-proto/1") { Content = new ByteArrayContent(body) };
                r.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return r;
            }, "StatusProto");
        }
        catch { }
    }

    /// <summary>Sets (or clears with empty text) the custom status, synced to all devices via settings-proto.</summary>
    public long CustomStatusExpiresMs;

    public async Task SetCustomStatusAsync(string text, string emoji = "", long expiresAtMs = 0)
    {
        text = text.Trim();
        Me.CustomStatus = text;
        CustomStatusEmoji = emoji;
        CustomStatusExpiresMs = text.Length > 0 || emoji.Length > 0 ? expiresAtMs : 0;
        // StatusSettings{2: CustomStatus{1: text, 3: emoji_name}} (empty CustomStatus clears)
        var cs = new List<byte>();
        if (text.Length > 0) { var tb = Encoding.UTF8.GetBytes(text); cs.Add(0x0A); WriteVarint(cs, tb.Length); cs.AddRange(tb); }
        if (emoji.Length > 0) { var eb = Encoding.UTF8.GetBytes(emoji); cs.Add(0x1A); WriteVarint(cs, eb.Length); cs.AddRange(eb); }
        if (cs.Count > 0 && expiresAtMs > 0) { cs.Add(0x21); cs.AddRange(BitConverter.GetBytes((ulong)expiresAtMs)); } // 4: expires_at_ms (fixed64)
        var ss = new List<byte> { 0x12 }; WriteVarint(ss, cs.Count); ss.AddRange(cs);
        var root = new List<byte> { 0x5A }; WriteVarint(root, ss.Count); root.AddRange(ss);
        var body = Encoding.UTF8.GetBytes($"{{\"settings\":\"{Convert.ToBase64String([.. root])}\"}}");
        _myCustomStatusJson = text.Length == 0 && emoji.Length == 0 ? "" :
            $"{{\"type\":4,\"name\":\"Custom Status\",\"state\":\"{JsonEncodedText.Encode(text)}\"{(emoji.Length > 0 ? $",\"emoji\":{{\"name\":\"{JsonEncodedText.Encode(emoji)}\"}}" : "")}}}";
        Notify();
        try
        {
            using var resp = await SendRestAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Patch, "https://discord.com/api/v9/users/@me/settings-proto/1") { Content = new ByteArrayContent(body) };
                r.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return r;
            }, "CustomStatus");
        }
        catch { }
        await SendPresenceOpAsync(Me.Status);
    }

    private static void WriteVarint(List<byte> b, int v)
    {
        uint u = (uint)v;
        while (u >= 0x80) { b.Add((byte)(u | 0x80)); u >>= 7; }
        b.Add((byte)u);
    }

    private async Task SendPresenceOpAsync(string status)
    {
        if (IsDemoMode || _gw?.State != WebSocketState.Open) return;
        string acts = string.IsNullOrEmpty(_myCustomStatusJson) ? "[]" : "[" + _myCustomStatusJson + "]";
        string json = $"{{\"op\":3,\"d\":{{\"since\":0,\"activities\":{acts},\"status\":\"{status}\",\"afk\":false}}}}";
        try { await SendWsTextAsync(_gw!, json, CancellationToken.None); } catch { }
    }

    // ───────────────────────────── Typing (multiple users) ─────────────────────────────

    public string? GetTypingLabel(string channelId)
    {
        if (!TypingMulti.TryGetValue(channelId, out var map)) return null;
        long now = Environment.TickCount64;
        var names = map.Where(kv => kv.Value.Until > now && kv.Key != Me.Id).Select(kv => kv.Value.Name).Take(4).ToList();
        foreach (var kv in map) if (kv.Value.Until <= now) map.TryRemove(kv.Key, out _);
        return names.Count switch
        {
            0 => null,
            1 => $"{names[0]} печатает…",
            2 => $"{names[0]} и {names[1]} печатают…",
            3 => $"{names[0]}, {names[1]} и {names[2]} печатают…",
            _ => "Несколько человек печатают…",
        };
    }
}

public sealed partial class DiscordClient
{
    private static bool HasOtherVoiceMember(DiscordCallState c)
    {
        lock (c) return c.VoiceStates.Keys.Any(k => k != Instance.Me.Id);
    }
}

public sealed partial class DiscordClient
{
    public bool IsPinned(string channelId, string messageId)
        => PinnedMessages.TryGetValue(channelId, out var l) && l.Any(x => x.Id == messageId);

    public async Task SetPinnedAsync(string channelId, string messageId, bool pin)
    {
        if (string.IsNullOrEmpty(channelId) || string.IsNullOrEmpty(messageId)) return;
        if (IsDemoMode)
        {
            var cur = PinnedMessages.TryGetValue(channelId, out var l) ? new List<DiscordMessage>(l) : new List<DiscordMessage>();
            cur.RemoveAll(x => x.Id == messageId);
            if (pin && Messages.TryGetValue(channelId, out var list))
            {
                DiscordMessage? m;
                lock (list) m = list.FirstOrDefault(x => x.Id == messageId);
                if (m != null) cur.Insert(0, m);
            }
            PinnedMessages[channelId] = cur;
            Shell.Toast(pin ? "Сообщение закреплено" : "Сообщение откреплено");
            Notify();
            return;
        }
        if (string.IsNullOrEmpty(_token)) return;
        try
        {
            using var resp = await SendRestAsync(
                () => new HttpRequestMessage(pin ? HttpMethod.Put : HttpMethod.Delete, $"https://discord.com/api/v10/channels/{channelId}/pins/{messageId}"),
                pin ? "Pin" : "Unpin");
            if (resp != null && resp.IsSuccessStatusCode)
            {
                Shell.Toast(pin ? "Сообщение закреплено" : "Сообщение откреплено");
                await LoadPinnedMessagesAsync(channelId);
            }
            else if (resp != null && (int)resp.StatusCode == 403) Shell.Toast("Нет прав на закрепление сообщений в этом канале");
            else Shell.Toast("Не удалось изменить закрепление");
        }
        catch { }
    }

    /// <summary>Page older history until a message shows up (for reply jumps), at most 8 pages.</summary>
    public async Task LoadUntilMessageAsync(string channelId, string messageId)
    {
        for (int i = 0; i < 8; i++)
        {
            await LoadOlderMessagesAsync(channelId);
            if (Messages.TryGetValue(channelId, out var l))
                lock (l) if (l.Any(x => x.Id == messageId)) break;
            await Task.Delay(350);
        }
        App.WakeUi();
    }
}
