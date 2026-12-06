using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace FluxCord;

/// <summary>One row of Discord's lazy member list (op 14 / GUILD_MEMBER_LIST_UPDATE): a group header or a member.</summary>
public sealed class MemberListRow
{
    public string GroupId = "";   // role id, "online" or "offline" for headers
    public int GroupCount;
    public string UserId = "";
    public string Status = "offline";
    public string Activity = "";
    public bool IsGroup => UserId.Length == 0;
}

public sealed partial class DiscordClient
{
    /// <summary>guildId → rows of the subscribed range (first 100), exactly as Discord groups them.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, List<MemberListRow>> MemberLists { get; } = new();
    public System.Collections.Concurrent.ConcurrentDictionary<string, int> MemberListOnline { get; } = new();
    private string _memberListSub = "";

    /// <summary>Subscribe to the sidebar member list for the channel (op 14). Cheap to call every frame.</summary>
    public void SubscribeMemberList(string guildId, string channelId)
    {
        if (IsDemoMode || string.IsNullOrEmpty(guildId) || guildId == "@me" || string.IsNullOrEmpty(channelId)) return;
        string key = guildId + "/" + channelId;
        if (_memberListSub == key) return;
        var gw = _gw;
        if (gw?.State != WebSocketState.Open) return;
        _memberListSub = key;
        string json = "{\"op\":14,\"d\":{\"guild_id\":\"" + guildId + "\",\"typing\":true,\"activities\":true,\"threads\":true,\"channels\":{\"" + channelId + "\":[[0,99]]}}}";
        _ = SendWsTextAsync(gw, json, CancellationToken.None);
    }

    private MemberListRow ParseMemberListItem(string guildId, JsonElement item)
    {
        var row = new MemberListRow();
        if (item.TryGetProperty("group", out var g))
        {
            row.GroupId = g.TryGetProperty("id", out var gi) ? gi.GetString() ?? "" : "";
            row.GroupCount = g.TryGetProperty("count", out var gc) && gc.ValueKind == JsonValueKind.Number ? gc.GetInt32() : 0;
            return row;
        }
        if (!item.TryGetProperty("member", out var m)) return row;
        if (m.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            IngestUser(u);
            row.UserId = u.TryGetProperty("id", out var ui) ? ui.GetString() ?? "" : "";
        }
        if (string.IsNullOrEmpty(row.UserId)) return row;
        IngestMember(guildId, row.UserId, m);
        Lk(GuildMemberIds.GetOrAdd(guildId, _ => new HashSet<string>()), row.UserId);
        if (m.TryGetProperty("presence", out var pr) && pr.ValueKind == JsonValueKind.Object)
        {
            var (_, st, act) = ExtractPresenceTuple(pr);
            row.Status = string.IsNullOrEmpty(st) ? "offline" : st;
            row.Activity = act;
            ApplyPresenceTuple(row.UserId, row.Status, act, allowInsert: true);
        }
        return row;
    }

    private static bool Lk(HashSet<string> s, string v) { lock (s) s.Add(v); return true; }

    private void ParseMemberListUpdate(JsonElement d)
    {
        string gid = d.TryGetProperty("guild_id", out var ge) ? ge.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(gid)) return;
        if (d.TryGetProperty("online_count", out var oc) && oc.ValueKind == JsonValueKind.Number) MemberListOnline[gid] = oc.GetInt32();
        var list = MemberLists.GetOrAdd(gid, _ => new List<MemberListRow>());
        if (!d.TryGetProperty("ops", out var ops) || ops.ValueKind != JsonValueKind.Array) return;
        lock (list)
        {
            foreach (var op in ops.EnumerateArray())
            {
                string kind = op.TryGetProperty("op", out var ok) ? ok.GetString() ?? "" : "";
                int index = op.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number ? ix.GetInt32() : -1;
                switch (kind)
                {
                    case "SYNC":
                    {
                        int start = 0, end = 99;
                        if (op.TryGetProperty("range", out var rg) && rg.ValueKind == JsonValueKind.Array && rg.GetArrayLength() == 2)
                        { start = rg[0].GetInt32(); end = rg[1].GetInt32(); }
                        if (start != 0) break; // only the first page is shown
                        list.Clear();
                        if (op.TryGetProperty("items", out var items))
                            foreach (var it in items.EnumerateArray()) list.Add(ParseMemberListItem(gid, it));
                        break;
                    }
                    case "INSERT":
                        if (index >= 0 && index <= list.Count && op.TryGetProperty("item", out var ii)) list.Insert(index, ParseMemberListItem(gid, ii));
                        break;
                    case "UPDATE":
                        if (index >= 0 && index < list.Count && op.TryGetProperty("item", out var ui)) list[index] = ParseMemberListItem(gid, ui);
                        break;
                    case "DELETE":
                        if (index >= 0 && index < list.Count) list.RemoveAt(index);
                        break;
                    case "INVALIDATE":
                        break;
                }
            }
            if (list.Count > 140) list.RemoveRange(140, list.Count - 140);
        }
        if (gid == ActiveGuildId) NotifyThrottled(250);
    }

    public void ResetMemberListSubscription() => _memberListSub = "";
}
