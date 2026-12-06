using System.Text;
using System.Text.Json;

namespace FluxCord;

public sealed partial class DiscordClient
{
    private static DiscordPoll ParsePoll(JsonElement p)
    {
        var poll = new DiscordPoll();
        if (p.TryGetProperty("question", out var q) && q.ValueKind == JsonValueKind.Object && q.TryGetProperty("text", out var qt))
            poll.Question = qt.GetString() ?? "";
        poll.AllowMultiselect = p.TryGetProperty("allow_multiselect", out var am) && am.ValueKind == JsonValueKind.True;
        if (p.TryGetProperty("expiry", out var ex) && ex.ValueKind == JsonValueKind.String && DateTime.TryParse(ex.GetString(), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var exp))
            poll.ExpiryUtc = exp;
        var answers = new List<PollAnswer>();
        if (p.TryGetProperty("answers", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var a in arr.EnumerateArray())
            {
                var pa = new PollAnswer { Id = a.TryGetProperty("answer_id", out var ai) && ai.ValueKind == JsonValueKind.Number ? ai.GetInt32() : answers.Count + 1 };
                if (a.TryGetProperty("poll_media", out var pm) && pm.ValueKind == JsonValueKind.Object)
                {
                    pa.Text = pm.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                    if (pm.TryGetProperty("emoji", out var em) && em.ValueKind == JsonValueKind.Object)
                        pa.Emoji = em.TryGetProperty("name", out var en) && en.ValueKind == JsonValueKind.String ? en.GetString() ?? "" : "";
                }
                answers.Add(pa);
            }
        if (p.TryGetProperty("results", out var res) && res.ValueKind == JsonValueKind.Object)
        {
            poll.Finalized = res.TryGetProperty("is_finalized", out var fz) && fz.ValueKind == JsonValueKind.True;
            if (res.TryGetProperty("answer_counts", out var ac) && ac.ValueKind == JsonValueKind.Array)
                foreach (var c in ac.EnumerateArray())
                {
                    int id = c.TryGetProperty("id", out var ci) ? ci.GetInt32() : -1;
                    var pa = answers.FirstOrDefault(x => x.Id == id);
                    if (pa == null) continue;
                    pa.Count = c.TryGetProperty("count", out var cc) ? cc.GetInt32() : 0;
                    pa.MeVoted = c.TryGetProperty("me_voted", out var mv) && mv.ValueKind == JsonValueKind.True;
                }
        }
        poll.Answers = [.. answers];
        return poll;
    }

    private void ParsePollVote(JsonElement d, bool add)
    {
        string cid = d.TryGetProperty("channel_id", out var c) ? c.GetString() ?? "" : "";
        string mid = d.TryGetProperty("message_id", out var m) ? m.GetString() ?? "" : "";
        string uid = d.TryGetProperty("user_id", out var u) ? u.GetString() ?? "" : "";
        int aid = d.TryGetProperty("answer_id", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetInt32() : -1;
        if (!Messages.TryGetValue(cid, out var list)) return;
        lock (list)
        {
            var msg = list.FirstOrDefault(x => x.Id == mid);
            var pa = msg?.Poll?.Answers.FirstOrDefault(x => x.Id == aid);
            if (pa == null) return;
            if (uid == Me.Id)
            {
                // our own vote was already applied optimistically
                if (pa.MeVoted == add) { if (cid == ActiveChannelId) Notify(); return; }
                pa.MeVoted = add;
            }
            pa.Count = Math.Max(0, pa.Count + (add ? 1 : -1));
        }
        if (cid == ActiveChannelId) Notify();
    }

    /// <summary>Vote (answerIds empty = remove vote). Optimistic, then PUT /polls/{m}/answers/@me.</summary>
    public async Task VotePollAsync(DiscordMessage msg, int[] answerIds)
    {
        var poll = msg.Poll;
        if (poll == null) return;
        foreach (var pa in poll.Answers)
        {
            bool want = answerIds.Contains(pa.Id);
            if (pa.MeVoted && !want) pa.Count = Math.Max(0, pa.Count - 1);
            if (!pa.MeVoted && want) pa.Count++;
            pa.MeVoted = want;
        }
        Notify();
        if (IsDemoMode || string.IsNullOrEmpty(_token)) return;
        string body = "{\"answer_ids\":[" + string.Join(",", answerIds.Select(i => "\"" + i + "\"")) + "]}";
        try
        {
            using var resp = await SendRestAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Put, $"https://discord.com/api/v9/channels/{msg.ChannelId}/polls/{msg.Id}/answers/@me");
                r.Content = new StringContent(body, Encoding.UTF8, "application/json");
                return r;
            }, "PollVote");
            if (resp != null && !resp.IsSuccessStatusCode) Shell.Toast("Не удалось проголосовать");
        }
        catch { }
    }

    public async Task EndPollAsync(DiscordMessage msg)
    {
        if (msg.Poll == null) return;
        msg.Poll.Finalized = true;
        Notify();
        if (IsDemoMode || string.IsNullOrEmpty(_token)) return;
        try
        {
            using var resp = await SendRestAsync(() =>
                new HttpRequestMessage(HttpMethod.Post, $"https://discord.com/api/v9/channels/{msg.ChannelId}/polls/{msg.Id}/expire"), "PollEnd");
        }
        catch { }
    }

    public static void DownloadThen(DiscordAttachment a, bool toTemp, Action<string?> done)
        => _ = Task.Run(async () => done(await DownloadAttachmentAsync(a, toTemp)));

    public void CreateInviteThen(string channelId, Action<string?> done)
        => _ = Task.Run(async () => done(await CreateInviteUrlAsync(channelId)));

    private static readonly HttpClient _dlHttp = new() { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>Download an attachment to the user's Downloads folder (or temp for playback) and return the path.</summary>
    public static async Task<string?> DownloadAttachmentAsync(DiscordAttachment a, bool toTemp)
    {
        try
        {
            string dir = toTemp ? Path.Combine(Path.GetTempPath(), "FluxCord") :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(dir);
            string name = a.Filename.StartsWith("SPOILER_", StringComparison.Ordinal) ? a.Filename[8..] : a.Filename;
            foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_');
            string path = Path.Combine(dir, name);
            if (!toTemp)
            {
                string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
                for (int i = 1; File.Exists(path); i++) path = Path.Combine(dir, $"{stem} ({i}){ext}");
            }
            else if (File.Exists(path) && new FileInfo(path).Length == a.Size && a.Size > 0) return path;
            using var resp = await _dlHttp.GetAsync(a.Url, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode) return null;
            await using (var fs = File.Create(path))
                await resp.Content.CopyToAsync(fs);
            return path;
        }
        catch { return null; }
    }
}
