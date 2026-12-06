namespace FluxCord;

/// <summary>Member sidebar like Discord: hoisted role groups, «В сети», «Не в сети», role colours, activity line.</summary>
public static unsafe partial class Shell
{
    private readonly record struct MemberRow(bool Header, bool First, string Text, string UserId, string Name, string? AvUrl, string Status, string Activity, uint Color);

    private static List<MemberRow> BuildMemberRows(DiscordGuild guild, HashSet<string> skipIds)
    {
        var dc = DiscordClient.Instance;
        var rows = new List<MemberRow>();
        MemberRow Member(string uid, string status, string activity)
        {
            dc.Users.TryGetValue(uid, out var uo);
            string name = dc.GetMemberName(guild.Id, uid, uo?.DisplayName ?? "");
            if (uid == dc.Me.Id) { status = dc.Me.Status; if (string.IsNullOrEmpty(name)) name = dc.Me.DisplayName; uo ??= dc.Me; }
            string act = !string.IsNullOrEmpty(activity) ? activity : (uo?.ActivityText ?? "");
            uint col = dc.GetMemberColor(guild.Id, uid);
            return new MemberRow(false, false, "", uid, name, uo?.AvatarUrl, status, act, col);
        }
        string GroupTitle(string gid, int count)
        {
            string n = gid switch { "online" => "В сети", "offline" => "Не в сети", _ => guild.Roles.TryGetValue(gid, out var gr) ? gr.Name : "Роль" };
            return $"{n.ToUpperInvariant()} — {count}";
        }

        if (dc.MemberLists.TryGetValue(guild.Id, out var server))
        {
            List<MemberListRow> snap;
            lock (server) snap = [.. server];
            if (snap.Count > 0)
            {
                foreach (var it in snap)
                {
                    if (it.IsGroup) { if (it.GroupCount > 0) rows.Add(new MemberRow(true, rows.Count == 0, GroupTitle(it.GroupId, it.GroupCount), "", "", null, "", "", 0)); }
                    else rows.Add(Member(it.UserId, it.Status, it.Activity));
                }
                return rows;
            }
        }

        // Fallback (no op 14 data yet, demo): group what we know locally the same way Discord does.
        var ids = new List<string>();
        if (dc.GuildMemberIds.TryGetValue(guild.Id, out var idSet)) lock (idSet) ids.AddRange(idSet);
        foreach (var k in dc.MemberRoles.Keys) if (k.StartsWith(guild.Id + ":", StringComparison.Ordinal)) ids.Add(k[(guild.Id.Length + 1)..]);
        if (!string.IsNullOrEmpty(dc.Me.Id)) ids.Add(dc.Me.Id);
        var hoisted = guild.Roles.Values.Where(x => x.Hoist).OrderByDescending(x => x.Position).ToList();
        var groups = new Dictionary<string, List<MemberRow>>();
        foreach (var uid in ids.Distinct())
        {
            if (skipIds.Contains(uid)) continue;
            dc.Users.TryGetValue(uid, out var uo);
            string st = uid == dc.Me.Id ? dc.Me.Status : (uo?.Status ?? "offline");
            var row = Member(uid, st, "");
            if (string.IsNullOrEmpty(row.Name)) continue;
            string gkey = "offline";
            if (st is not ("offline" or "invisible"))
            {
                gkey = "online";
                var mine = dc.MemberRoles.TryGetValue(guild.Id + ":" + uid, out var rl) ? rl : [];
                var top = hoisted.FirstOrDefault(h => mine.Contains(h.Id));
                if (top != null) gkey = top.Id;
            }
            (groups.TryGetValue(gkey, out var gl) ? gl : groups[gkey] = []).Add(row);
        }
        foreach (var key in hoisted.Select(h => h.Id).Append("online").Append("offline"))
        {
            if (!groups.TryGetValue(key, out var gl) || gl.Count == 0) continue;
            rows.Add(new MemberRow(true, rows.Count == 0, GroupTitle(key, gl.Count), "", "", null, "", "", 0));
            rows.AddRange(gl.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Take(100));
        }
        return rows;
    }

    private static void DrawMemberRows(R r, DiscordGuild guild, List<MemberRow> rows, ref float y)
    {
        foreach (var m in rows)
        {
            if (m.Header)
            {
                if (!m.First) y += 14;
                if (y + 20 >= r.Y && y <= r.Bottom)
                    Gfx.DrawText(m.Text, new R(r.X + 16, y + 2, r.W - 24, 18), 11f, Th.Dim, 700);
                y += 26;
                continue;
            }
            if (y + 44 >= r.Y && y <= r.Bottom)
            {
                bool online = m.Status is not ("offline" or "invisible" or "");
                uint dotCol = m.Status switch { "online" => Th.Green, "idle" => Th.Amber, "dnd" => Th.Red, _ => Th.Dim };
                var row = new R(r.X + 8, y, r.W - 16, 42);
                bool hov = UI.Hover(row);
                if (hov) Gfx.FillRect(row, Th.Hover, 4);
                var avr = new R(row.X + 8, row.Y + 5, 32, 32);
                var av = ImageCache.Get(m.AvUrl, 64, ImgMask.Circle);
                if (av != null) Gfx.DrawBitmap(av, avr, online || hov ? 1f : 0.35f);
                else { Gfx.FillCircle(avr.X + 16, avr.Y + 16, 16, online ? Th.Brand : Th.Card); Gfx.DrawText(FirstGrapheme(m.Name), new R(avr.X, avr.Y + 7, 32, 18), 12, Th.Text, 700, 1); }
                if (online)
                {
                    Gfx.FillCircle(avr.Right - 4, avr.Bottom - 4, 6f, hov ? Th.Hover : Th.Sidebar);
                    Gfx.FillCircle(avr.Right - 4, avr.Bottom - 4, 4.2f, dotCol);
                }
                uint nameCol = m.Color != 0 ? m.Color : Th.Text;
                if (!online && !hov) nameCol = (nameCol & 0x00FFFFFF) | 0x66000000;
                bool hasAct = online && !string.IsNullOrEmpty(m.Activity);
                Gfx.DrawText(m.Name, new R(row.X + 50, row.Y + (hasAct ? 4 : 12), row.W - 56, 18), 14f, nameCol, 500);
                if (hasAct) Gfx.DrawText(m.Activity, new R(row.X + 50, row.Y + 22, row.W - 56, 16), 11.5f, Th.Sub, 400);
                if (UI.Click(UI.Id("mem_" + m.UserId), row))
                    OpenUserProfile(m.UserId, guild.Id, row.X - 324, row.Y);
                else if (UI.RightClick(row))
                    OpenUserContextMenu(m.UserId, m.Name, guild.Id, UI.MX, UI.MY);
            }
            y += 44;
        }
    }
}
