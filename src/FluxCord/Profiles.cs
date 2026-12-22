using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace FluxCord;

public sealed class ProfileBadge
{
    public string Id = "";
    public string Description = "";
    public string Icon = "";
    public string IconUrl => string.IsNullOrEmpty(Icon) ? "" : $"https://cdn.discordapp.com/badge-icons/{Icon}.png";
}

public sealed class ProfileConnection
{
    public string Type = "";
    public string Name = "";
    public bool Verified;
}

/// <summary>Everything GET /users/{id}/profile returns that the profile popout and full profile show.</summary>
public sealed class UserProfileData
{
    public string UserId = "";
    public string GuildId = "";
    public string Username = "";
    public string GlobalName = "";
    public string Avatar = "";
    public string Banner = "";
    public string Bio = "";
    public string Pronouns = "";
    public string DecorationAsset = "";
    public int AccentColor = -1;
    public uint[]? ThemeColors;
    public bool IsBot;

    public string GuildNick = "";
    public string GuildAvatar = "";
    public string GuildBanner = "";
    public string GuildBio = "";
    public string GuildPronouns = "";
    public DateTime? GuildJoinedAt;
    public DateTime? PremiumSince;
    public DateTime? BoostingSince;
    public List<string> RoleIds = [];

    public List<(string Id, string Nick)> MutualGuilds = [];
    public List<DiscordUser> MutualFriends = [];
    public int MutualFriendsCount = -1;
    public List<ProfileConnection> Connections = [];
    public List<ProfileBadge> Badges = [];

    public string Note = "";
    public bool NoteLoaded;

    public volatile bool Loading;
    public volatile bool Loaded;
    public volatile bool Failed;
    public long FetchedTick;

    public DateTime CreatedAt => SnowflakeTime(UserId);

    public static DateTime SnowflakeTime(string id)
        => ulong.TryParse(id, out var v)
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(v >> 22) + 1420070400000L).LocalDateTime
            : DateTime.MinValue;

    public string BannerUrl(int size = 600)
    {
        if (!string.IsNullOrEmpty(GuildBanner) && !string.IsNullOrEmpty(GuildId) && GuildId != "@me")
            return $"https://cdn.discordapp.com/guilds/{GuildId}/users/{UserId}/banners/{GuildBanner}.png?size={size}";
        return string.IsNullOrEmpty(Banner) ? "" : $"https://cdn.discordapp.com/banners/{UserId}/{Banner}.png?size={size}";
    }

    public string AvatarUrl(int size = 128)
    {
        if (!string.IsNullOrEmpty(GuildAvatar) && !string.IsNullOrEmpty(GuildId) && GuildId != "@me")
            return $"https://cdn.discordapp.com/guilds/{GuildId}/users/{UserId}/avatars/{GuildAvatar}.png?size={size}";
        return string.IsNullOrEmpty(Avatar) ? "" : $"https://cdn.discordapp.com/avatars/{UserId}/{Avatar}.png?size={size}";
    }

    public string DecorationUrl => string.IsNullOrEmpty(DecorationAsset) ? "" : $"https://cdn.discordapp.com/avatar-decoration-presets/{DecorationAsset}.png?size=240&passthrough=false";
    public string EffectiveBio => !string.IsNullOrEmpty(GuildBio) ? GuildBio : Bio;
    public string EffectivePronouns => !string.IsNullOrEmpty(GuildPronouns) ? GuildPronouns : Pronouns;
}

public sealed partial class DiscordClient
{
    public ConcurrentDictionary<string, UserProfileData> Profiles { get; } = new();

    /// <summary>Cached profile for user in guild context; starts a background fetch when missing or older than 5 minutes.</summary>
    public UserProfileData GetProfile(string userId, string guildId)
    {
        string gid = string.IsNullOrEmpty(guildId) ? "@me" : guildId;
        string key = gid + ":" + userId;
        var p = Profiles.GetOrAdd(key, _ => new UserProfileData { UserId = userId, GuildId = gid });
        long now = Environment.TickCount64;
        if (!p.Loading && (!p.Loaded || now - p.FetchedTick > 300_000) && !(p.Failed && now - p.FetchedTick < 30_000))
        {
            p.Loading = true;
            p.FetchedTick = now;
            _ = FetchProfileAsync(p);
        }
        return p;
    }

    private static DateTime? ParseIsoDate(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && DateTime.TryParse(v.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d)
            ? d.ToLocalTime() : null;

    private static string Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private async Task FetchProfileAsync(UserProfileData p)
    {
        try
        {
            if (IsDemoMode) { FillDemoProfile(p); return; }
            string url = $"https://discord.com/api/v9/users/{p.UserId}/profile?with_mutual_guilds=true&with_mutual_friends=true&with_mutual_friends_count=true";
            if (p.GuildId != "@me") url += "&guild_id=" + p.GuildId;
            using var resp = await SendRestAsync(() => new HttpRequestMessage(HttpMethod.Get, url), "Profile");
            if (resp == null || !resp.IsSuccessStatusCode)
            {
                // Fallback: at least the cached gateway user so the card is not empty
                if (Users.TryGetValue(p.UserId, out var cu)) { p.Username = cu.Username; p.GlobalName = cu.DisplayName; p.Avatar = cu.Avatar; }
                p.Failed = true;
                return;
            }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;

            if (root.TryGetProperty("user", out var u))
            {
                p.Username = Str(u, "username");
                p.GlobalName = Str(u, "global_name");
                p.Avatar = Str(u, "avatar");
                p.Banner = Str(u, "banner");
                p.Bio = Str(u, "bio");
                p.IsBot = u.TryGetProperty("bot", out var bt) && bt.ValueKind == JsonValueKind.True;
                if (u.TryGetProperty("accent_color", out var ac) && ac.ValueKind == JsonValueKind.Number) p.AccentColor = ac.GetInt32();
                if (u.TryGetProperty("avatar_decoration_data", out var dd) && dd.ValueKind == JsonValueKind.Object) p.DecorationAsset = Str(dd, "asset");
            }
            if (root.TryGetProperty("user_profile", out var up) && up.ValueKind == JsonValueKind.Object)
            {
                string b = Str(up, "bio"); if (b.Length > 0) p.Bio = b;
                p.Pronouns = Str(up, "pronouns");
                string bn = Str(up, "banner"); if (bn.Length > 0) p.Banner = bn;
                if (up.TryGetProperty("accent_color", out var ac2) && ac2.ValueKind == JsonValueKind.Number) p.AccentColor = ac2.GetInt32();
                if (up.TryGetProperty("theme_colors", out var tc) && tc.ValueKind == JsonValueKind.Array && tc.GetArrayLength() >= 2)
                    p.ThemeColors = [0xFF000000u | (uint)tc[0].GetInt32(), 0xFF000000u | (uint)tc[1].GetInt32()];
            }
            if (root.TryGetProperty("guild_member_profile", out var gp) && gp.ValueKind == JsonValueKind.Object)
            {
                p.GuildBio = Str(gp, "bio");
                p.GuildPronouns = Str(gp, "pronouns");
                p.GuildBanner = Str(gp, "banner");
                if (gp.TryGetProperty("theme_colors", out var gtc) && gtc.ValueKind == JsonValueKind.Array && gtc.GetArrayLength() >= 2)
                    p.ThemeColors = [0xFF000000u | (uint)gtc[0].GetInt32(), 0xFF000000u | (uint)gtc[1].GetInt32()];
            }
            if (root.TryGetProperty("guild_member", out var gm) && gm.ValueKind == JsonValueKind.Object)
            {
                p.GuildNick = Str(gm, "nick");
                p.GuildAvatar = Str(gm, "avatar");
                p.GuildJoinedAt = ParseIsoDate(gm, "joined_at");
                p.BoostingSince = ParseIsoDate(gm, "premium_since");
                p.RoleIds.Clear();
                if (gm.TryGetProperty("roles", out var rl) && rl.ValueKind == JsonValueKind.Array)
                    foreach (var r in rl.EnumerateArray()) if (r.GetString() is { } rid) p.RoleIds.Add(rid);
                if (p.RoleIds.Count > 0 && p.GuildId != "@me") MemberRoles[p.GuildId + ":" + p.UserId] = [.. p.RoleIds];
                if (p.GuildNick.Length > 0 && p.GuildId != "@me") GuildNicks[p.GuildId + ":" + p.UserId] = p.GuildNick;
            }
            p.PremiumSince = ParseIsoDate(root, "premium_since");

            p.MutualGuilds.Clear();
            if (root.TryGetProperty("mutual_guilds", out var mg) && mg.ValueKind == JsonValueKind.Array)
                foreach (var x in mg.EnumerateArray()) p.MutualGuilds.Add((Str(x, "id"), Str(x, "nick")));
            p.MutualFriends.Clear();
            if (root.TryGetProperty("mutual_friends", out var mf) && mf.ValueKind == JsonValueKind.Array)
                foreach (var x in mf.EnumerateArray())
                    p.MutualFriends.Add(new DiscordUser { Id = Str(x, "id"), Username = Str(x, "username"), DisplayName = Str(x, "global_name") is { Length: > 0 } gn ? gn : Str(x, "username"), Avatar = Str(x, "avatar") });
            p.MutualFriendsCount = root.TryGetProperty("mutual_friends_count", out var mfc) && mfc.ValueKind == JsonValueKind.Number ? mfc.GetInt32() : p.MutualFriends.Count;
            p.Connections.Clear();
            if (root.TryGetProperty("connected_accounts", out var ca) && ca.ValueKind == JsonValueKind.Array)
                foreach (var x in ca.EnumerateArray())
                    p.Connections.Add(new ProfileConnection { Type = Str(x, "type"), Name = Str(x, "name"), Verified = x.TryGetProperty("verified", out var vf) && vf.ValueKind == JsonValueKind.True });
            p.Badges.Clear();
            void AddBadges(string prop)
            {
                if (root.TryGetProperty(prop, out var bs) && bs.ValueKind == JsonValueKind.Array)
                    foreach (var x in bs.EnumerateArray())
                        p.Badges.Add(new ProfileBadge { Id = Str(x, "id"), Description = Str(x, "description"), Icon = Str(x, "icon") });
            }
            AddBadges("badges");
            AddBadges("guild_badges");

            if (!p.NoteLoaded) await FetchNoteAsync(p);
            p.Failed = false;
            p.Loaded = true;
        }
        catch (Exception ex)
        {
            SettingsStore.Log("Profile fetch failed: " + ex.Message);
            p.Failed = true;
        }
        finally
        {
            p.Loading = false;
            p.FetchedTick = Environment.TickCount64;
            Notify();
        }
    }

    private async Task FetchNoteAsync(UserProfileData p)
    {
        try
        {
            using var resp = await SendRestAsync(() => new HttpRequestMessage(HttpMethod.Get, $"https://discord.com/api/v9/users/@me/notes/{p.UserId}"), "Note", allow404: true);
            if (resp != null && resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                p.Note = Str(doc.RootElement, "note");
            }
            p.NoteLoaded = true;
        }
        catch { }
    }

    /// <summary>Saves the private note for a user to every cached profile and to Discord.</summary>
    public async Task SetNoteAsync(string userId, string note)
    {
        foreach (var kv in Profiles) if (kv.Value.UserId == userId) { kv.Value.Note = note; kv.Value.NoteLoaded = true; }
        Notify();
        if (IsDemoMode) return;
        try
        {
            using var resp = await SendRestAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Put, $"https://discord.com/api/v9/users/@me/notes/{userId}");
                var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms)) { w.WriteStartObject(); w.WriteString("note", note); w.WriteEndObject(); }
                r.Content = new ByteArrayContent(ms.ToArray());
                r.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                return r;
            }, "SetNote");
        }
        catch { }
    }

    /// <summary>Relationship with user: 1 friend, 2 blocked, 3 incoming, 4 outgoing, 0 none.</summary>
    public int RelationshipType(string userId)
    {
        lock (Friends) return Friends.FirstOrDefault(f => f.UserId == userId)?.Type ?? 0;
    }

    public async Task SendFriendRequestAsync(string userId, string username)
    {
        if (IsDemoMode)
        {
            lock (Friends) if (!Friends.Any(f => f.UserId == userId)) Friends.Add(new DiscordFriend { UserId = userId, Username = username, DisplayName = username, Type = 4 });
            Notify();
            return;
        }
        try
        {
            using var resp = await SendRestAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Put, $"https://discord.com/api/v9/users/@me/relationships/{userId}");
                r.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                return r;
            }, "FriendRequest");
            if (resp != null && resp.IsSuccessStatusCode)
            {
                lock (Friends) if (!Friends.Any(f => f.UserId == userId)) Friends.Add(new DiscordFriend { UserId = userId, Username = username, DisplayName = username, Type = 4 });
                Notify();
            }
        }
        catch { }
    }

    public async Task BlockUserAsync(string userId)
    {
        lock (Friends)
        {
            Friends.RemoveAll(f => f.UserId == userId);
            Friends.Add(new DiscordFriend { UserId = userId, Type = 2 });
        }
        Notify();
        if (IsDemoMode) return;
        try
        {
            using var resp = await SendRestAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Put, $"https://discord.com/api/v9/users/@me/relationships/{userId}");
                r.Content = new StringContent("{\"type\":2}", Encoding.UTF8, "application/json");
                return r;
            }, "Block");
        }
        catch { }
    }

    /// <summary>Opens (or creates) the DM with user and sends text there.</summary>
    public async Task<string?> SendDirectMessageAsync(string userId, string text)
    {
        var cid = await OpenOrCreateDmAsync(userId);
        if (string.IsNullOrEmpty(cid)) return null;
        if (!string.IsNullOrWhiteSpace(text)) await SendMessageAsync(cid, text);
        return cid;
    }

    private void FillDemoProfile(UserProfileData p)
    {
        Users.TryGetValue(p.UserId, out var u);
        p.Username = u?.Username ?? (p.UserId == Me.Id ? Me.Username : "user" + p.UserId);
        p.GlobalName = u?.DisplayName ?? (p.UserId == Me.Id ? Me.DisplayName : "");
        p.Avatar = u?.Avatar ?? "";
        switch (p.UserId)
        {
            case "2001":
                p.Bio = "делаю **Granny Remake 2** 🎮\nпишу музыку по ночам, slowed+reverb навсегда\n> не пишите в лс про билды";
                p.Pronouns = "он/его";
                p.ThemeColors = [0xFF3B1F5C, 0xFF12202E];
                p.Badges.Add(new ProfileBadge { Id = "premium", Description = "Подписчик с 12 мар. 2021 г." });
                p.Connections.Add(new ProfileConnection { Type = "steam", Name = "draka_slowed", Verified = true });
                p.Connections.Add(new ProfileConnection { Type = "github", Name = "draka-dev", Verified = true });
                p.Note = "звать на тесты по пятницам";
                break;
            case "2002":
                p.Bio = ">_< рисую котиков и ломаю билды";
                p.Pronouns = "она/её";
                p.AccentColor = 0xE86FA8;
                break;
            default:
                p.AccentColor = p.UserId == Me.Id ? 0x5865F2 : -1;
                break;
        }
        if (p.GuildId != "@me")
        {
            p.GuildJoinedAt = new DateTime(2023, 4, 18);
            if (MemberRoles.TryGetValue(p.GuildId + ":" + p.UserId, out var rr)) p.RoleIds = [.. rr];
        }
        lock (Guilds) foreach (var g in Guilds) p.MutualGuilds.Add((g.Id, ""));
        lock (Friends) foreach (var f in Friends.Where(f => f.Type == 1 && f.UserId != p.UserId).Take(2))
                p.MutualFriends.Add(new DiscordUser { Id = f.UserId, Username = f.Username, DisplayName = f.DisplayName, Avatar = f.Avatar, Status = f.Status });
        p.MutualFriendsCount = p.MutualFriends.Count;
        p.NoteLoaded = true;
        p.Loaded = true;
    }
}
