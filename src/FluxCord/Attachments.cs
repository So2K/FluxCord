namespace FluxCord;

/// <summary>Discord-style attachment cards (video, voice message, audio, files, spoilers) and polls.</summary>
public static unsafe partial class Shell
{
    private static readonly HashSet<string> _busyAttachments = [];

    private static string FormatSize(long b) =>
        b >= 1024L * 1024 * 1024 ? $"{b / (1024f * 1024f * 1024f):F2} ГБ" :
        b >= 1024 * 1024 ? $"{b / (1024f * 1024f):F2} МБ" : b >= 1024 ? $"{b / 1024f:F0} КБ" : $"{b} Б";

    private static string FormatDuration(double secs)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, secs));
        return t.Hours > 0 ? $"{t.Hours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    private static (float W, float H) VideoBox(DiscordAttachment a, float maxW)
    {
        float w = a.Width > 0 ? a.Width : 400, h = a.Height > 0 ? a.Height : 225;
        float s = MathF.Min(1f, MathF.Min(MathF.Min(400, maxW) / w, 300 / h));
        return (MathF.Max(160, w * s), MathF.Max(90, h * s));
    }

    private static float MeasureAttachment(DiscordAttachment a, float maxW)
    {
        if (a.IsVideo) return VideoBox(a, maxW).H;
        if (a.IsVoiceMessage) return 48;
        return 62;
    }

    private static void OpenAttachmentLocal(DiscordAttachment a)
    {
        lock (_busyAttachments) if (!_busyAttachments.Add(a.Url)) return;
        Toast("Загрузка " + a.Filename + "…");
        DiscordClient.DownloadThen(a, true, path =>
        {
            lock (_busyAttachments) _busyAttachments.Remove(a.Url);
            if (path == null) { Toast("Не удалось загрузить файл"); return; }
            App.InvokeOnUiThread(() => W.ShellExecuteW(0, "open", path, null, Path.GetDirectoryName(path), 5));
        });
    }

    private static void SaveAttachment(DiscordAttachment a)
    {
        lock (_busyAttachments) if (!_busyAttachments.Add(a.Url)) return;
        Toast("Скачивание " + a.Filename + "…");
        DiscordClient.DownloadThen(a, false, path =>
        {
            lock (_busyAttachments) _busyAttachments.Remove(a.Url);
            Toast(path == null ? "Не удалось скачать файл" : "Сохранено: " + path, 4000);
        });
    }

    private static void DrawAttachment(DiscordMessage m, DiscordAttachment a, R r, int idx)
    {
        bool hov = UI.Hover(r);
        string spKey = "att:" + a.Url;
        bool hidden = a.IsSpoiler && !_revealedSpoilers.Contains(spKey);
        if (a.IsVideo)
        {
            var thumb = ImageCache.Get(a.ProxyUrl + (a.ProxyUrl.Contains('?') ? "&" : "?") + "format=jpeg", 480, ImgMask.None);
            Gfx.FillRect(r, 0xFF000000, 8);
            if (thumb != null && !hidden) Gfx.DrawBitmap(thumb, r);
            if (hidden) DrawSpoilerCover(r);
            else
            {
                string vname = a.Filename.StartsWith("SPOILER_", StringComparison.Ordinal) ? a.Filename[8..] : a.Filename;
                var pb = new R(r.X + r.W * 0.5f - 26, r.Y + r.H * 0.5f - 26, 52, 52);
                Gfx.FillRect(pb, hov ? 0xE0000000 : 0xB0000000, 26);
                Gfx.DrawText("▶", new R(pb.X + 3, pb.Y + 13, pb.W, 26), 20, 0xFFFFFFFF, 700, 1);
                Gfx.FillRect(new R(r.X + 8, r.Bottom - 26, MathF.Min(r.W - 16, Gfx.MeasureText(vname, 11, 500, 300).W + 16), 18), 0xA0000000, 4);
                Gfx.DrawText(vname, new R(r.X + 16, r.Bottom - 24, r.W - 32, 15), 11, 0xFFFFFFFF, 500);
            }
            if (UI.Click(UI.Id("att_" + m.Id, idx), r))
            {
                if (hidden) _revealedSpoilers.Add(spKey);
                else OpenAttachmentLocal(a);
            }
            return;
        }
        if (a.IsVoiceMessage)
        {
            Gfx.FillRect(r, 0xFF2B2D31, 24);
            var pb = new R(r.X + 8, r.Y + 8, 32, 32);
            bool ph = UI.Hover(pb);
            Gfx.FillRect(pb, ph ? 0xFF4752C4 : Th.Brand, 16);
            bool busy; lock (_busyAttachments) busy = _busyAttachments.Contains(a.Url);
            Gfx.DrawText(busy ? "…" : "▶", new R(pb.X + 2, pb.Y + 7, pb.W, 18), 13, 0xFFFFFFFF, 700, 1);
            // waveform: 256 uint8 samples → bars
            float wx = r.X + 50, ww = r.W - 110;
            int bars = Math.Max(8, (int)(ww / 4));
            for (int i = 0; i < bars; i++)
            {
                float v = 0.15f;
                if (a.Waveform.Length > 0)
                {
                    int s0 = i * a.Waveform.Length / bars, s1 = Math.Max(s0 + 1, (i + 1) * a.Waveform.Length / bars);
                    int mx = 0; for (int k = s0; k < s1 && k < a.Waveform.Length; k++) mx = Math.Max(mx, a.Waveform[k]);
                    v = MathF.Max(0.12f, mx / 255f);
                }
                float bh = 4 + v * 22;
                Gfx.FillRect(new R(wx + i * 4, r.Y + 24 - bh * 0.5f, 2.2f, bh), 0xFFB5BAC1, 1);
            }
            Gfx.DrawText(FormatDuration(a.DurationSecs), new R(r.Right - 56, r.Y + 16, 48, 16), 12, Th.Sub, 500, 2);
            if (UI.Click(UI.Id("att_" + m.Id, idx), r)) OpenAttachmentLocal(a);
            return;
        }
        // Generic file / audio card
        Gfx.FillRect(r, 0xFF2B2D31, 8);
        Gfx.StrokeRect(r, 0xFF1E1F22, 1, 8);
        string ext = Path.GetExtension(a.Filename).TrimStart('.').ToUpperInvariant();
        string icon = a.IsAudio ? "🎵" : ext switch
        {
            "ZIP" or "RAR" or "7Z" or "GZ" => "🗜",
            "TXT" or "MD" or "LOG" or "JSON" or "CS" or "PY" or "CPP" or "H" or "JS" => "📝",
            "PDF" or "DOC" or "DOCX" => "📕",
            "EXE" or "MSI" => "⚙",
            _ => "📄"
        };
        Gfx.DrawText(icon, new R(r.X + 12, r.Y + 14, 32, 32), 24, Th.Text, 400, 1);
        string shown = a.IsSpoiler ? a.Filename[8..] : a.Filename;
        var nameR = new R(r.X + 54, r.Y + 13, r.W - 110, 18);
        bool nh = UI.Hover(nameR);
        Gfx.DrawText(shown, nameR, 14, 0xFF00A8FC, 500);
        if (nh) Gfx.FillRect(new R(nameR.X, nameR.Bottom, MathF.Min(nameR.W, Gfx.MeasureText(shown, 14, 500, nameR.W).W), 1), 0xFF00A8FC);
        Gfx.DrawText(FormatSize(a.Size) + (a.IsAudio ? " • нажмите, чтобы прослушать" : ""), new R(r.X + 54, r.Y + 34, r.W - 110, 15), 11.5f, Th.Dim, 400);
        var dl = new R(r.Right - 44, r.Y + 15, 32, 32);
        bool dh = UI.Hover(dl);
        if (dh) { Gfx.FillRect(dl, Th.Hover, 6); _toolbarTip = "Скачать"; _toolbarTipRect = dl; }
        Gfx.DrawText("⭳", new R(dl.X, dl.Y + 5, dl.W, 22), 18, dh ? Th.Text : Th.Sub, 700, 1);
        if (UI.Click(UI.Id("attdl_" + m.Id, idx), dl)) SaveAttachment(a);
        else if (UI.Click(UI.Id("att_" + m.Id, idx), nameR) || (a.IsAudio && UI.Click(UI.Id("atta_" + m.Id, idx), new R(r.X, r.Y, r.W - 50, r.H))))
            OpenAttachmentLocal(a);
    }

    private static void DrawSpoilerCover(R r)
    {
        Gfx.FillRect(r, 0xFF1E1F22, 8);
        float tw = 84;
        var pill = new R(r.X + (r.W - tw) * 0.5f, r.Y + r.H * 0.5f - 14, tw, 28);
        Gfx.FillRect(pill, 0xC0000000, 14);
        Gfx.DrawText("СПОЙЛЕР", new R(pill.X, pill.Y + 7, pill.W, 16), 12, 0xFFFFFFFF, 700, 1);
    }

    // ───────────────────────────── Polls ─────────────────────────────
    private static readonly Dictionary<string, HashSet<int>> _pollPending = new();

    private static float MeasurePoll(DiscordPoll p, float w)
    {
        float qh = Gfx.MeasureText(p.Question, 16, 700, w - 32).H;
        return 16 + qh + 8 + 18 + 8 + p.Answers.Length * 50 + 52;
    }

    private static void DrawPoll(DiscordMessage m, R r)
    {
        var dc = DiscordClient.Instance;
        var p = m.Poll!;
        bool showResults = p.HasVoted || p.Ended;
        int total = p.TotalVotes;
        Gfx.FillRect(r, 0xFF2B2D31, 8);
        Gfx.StrokeRect(r, 0xFF1E1F22, 1, 8);
        float y = r.Y + 16;
        float qh = Gfx.MeasureText(p.Question, 16, 700, r.W - 32).H;
        Gfx.DrawText(p.Question, new R(r.X + 16, y, r.W - 32, qh + 2), 16, Th.Text, 700, 0, true);
        y += qh + 8;
        string sub = p.Ended ? "Опрос завершён" : (p.AllowMultiselect ? "Выберите один или несколько ответов" : "Выберите один ответ");
        Gfx.DrawText(sub, new R(r.X + 16, y, r.W - 32, 16), 12, Th.Sub, 400);
        y += 26;
        _pollPending.TryGetValue(m.Id, out var pending);
        int top = p.Answers.Length > 0 ? p.Answers.Max(a => a.Count) : 0;
        for (int i = 0; i < p.Answers.Length; i++)
        {
            var a = p.Answers[i];
            var ar = new R(r.X + 16, y, r.W - 32, 42);
            bool hov = UI.Hover(ar) && !p.Ended;
            bool sel = pending?.Contains(a.Id) ?? false;
            Gfx.FillRect(ar, hov ? 0xFF35373C : 0xFF313338, 8);
            if (showResults)
            {
                float pct = total > 0 ? a.Count / (float)total : 0;
                if (pct > 0) Gfx.FillRect(new R(ar.X, ar.Y, ar.W * pct, ar.H), a.MeVoted ? 0x665865F2u : (p.Ended && a.Count == top ? 0x4423A55Au : 0x33FFFFFFu), 8);
            }
            Gfx.StrokeRect(ar, a.MeVoted || sel ? Th.Brand : 0xFF3F4147, a.MeVoted || sel ? 2 : 1, 8);
            float tx = ar.X + 14;
            if (a.Emoji.Length > 0) { Gfx.DrawText(a.Emoji, new R(tx, ar.Y + 10, 24, 22), 17, Th.Text, 400); tx += 28; }
            Gfx.DrawText(a.Text, new R(tx, ar.Y + 12, ar.Right - tx - 110, 18), 14, Th.Text, 500);
            if (showResults)
            {
                int pctI = total > 0 ? (int)MathF.Round(a.Count * 100f / total) : 0;
                Gfx.DrawText($"{a.Count} гол.  {pctI}%", new R(ar.Right - 120, ar.Y + 12, 108, 18), 13, Th.Text, 600, 2);
            }
            else
            {
                var box = new R(ar.Right - 34, ar.Y + 11, 20, 20);
                Gfx.StrokeRect(box, sel ? Th.Brand : Th.Sub, 2, p.AllowMultiselect ? 4 : 10);
                if (sel) Gfx.FillRect(new R(box.X + 4, box.Y + 4, 12, 12), Th.Brand, p.AllowMultiselect ? 2 : 6);
            }
            if (!p.Ended && !showResults && UI.Click(UI.Id("poll_" + m.Id, i), ar))
            {
                pending ??= _pollPending[m.Id] = [];
                if (!p.AllowMultiselect) { bool had = pending.Contains(a.Id); pending.Clear(); if (!had) pending.Add(a.Id); }
                else if (!pending.Add(a.Id)) pending.Remove(a.Id);
            }
            y += 50;
        }
        string left = p.Ended ? "" : p.ExpiryUtc != default ? " • осталось " + FormatLeft(p.ExpiryUtc - DateTime.UtcNow) : "";
        Gfx.DrawText($"{Gfx.RuPlural(total, "голос", "голоса", "голосов")}{left}", new R(r.X + 16, y + 12, r.W - 260, 16), 12.5f, Th.Sub, 400);
        float bx = r.Right - 16;
        if (!p.Ended)
        {
            if (showResults)
            {
                if (UI.Button(UI.Id("poll_rm_" + m.Id), new R(bx - 140, y + 4, 140, 32), "Удалить голос", Th.Card, Th.Text, 4, 13f, 500))
                    _ = dc.VotePollAsync(m, []);
                bx -= 148;
            }
            else
            {
                bool can = pending is { Count: > 0 };
                if (UI.Button(UI.Id("poll_vote_" + m.Id), new R(bx - 120, y + 4, 120, 32), "Голосовать", can ? Th.Brand : 0xFF3F4147, can ? 0xFFFFFFFF : Th.Dim, 4, 13f, 600) && can)
                {
                    _ = dc.VotePollAsync(m, [.. pending!]);
                    _pollPending.Remove(m.Id);
                }
                bx -= 128;
            }
            if (m.AuthorId == dc.Me.Id && UI.Button(UI.Id("poll_end_" + m.Id), new R(bx - 150, y + 4, 150, 32), "Завершить опрос", Th.Card, Th.Text, 4, 13f, 500))
                Confirm("Завершить опрос", "Опрос закроется для всех, результаты станут окончательными.", "Завершить", () => _ = dc.EndPollAsync(m));
        }
    }

    private static string FormatLeft(TimeSpan t)
    {
        if (t.TotalSeconds <= 0) return "0 мин";
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays} д {t.Hours} ч";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} ч {t.Minutes} мин";
        return $"{Math.Max(1, t.Minutes)} мин";
    }
}
