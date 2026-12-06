namespace FluxCord;

public sealed partial class DiscordClient
{
    public string CustomStatusEmoji = "";
}

/// <summary>Discord «Задать свой статус» dialog: emoji, text (native EDIT), clear-after, plus expiry watchdog.</summary>
public static unsafe partial class Shell
{
    private static bool _showCustomStatus;
    private static bool _customStatusWasOpen;
    private static string _csEmoji = "";
    private static int _csClearIdx = 0;
    private static readonly (string Label, int Minutes)[] CsClear =
        [("Сегодня", -1), ("4 часа", 240), ("1 час", 60), ("30 минут", 30), ("Не очищать", 0)];
    private static readonly string[] CsEmojiChoices = ["", "😀", "😎", "🎮", "🎧", "💤", "🔥", "💻", "🍕", "❤️", "🤒", "📚"];

    internal static void OpenCustomStatus()
    {
        var dc = DiscordClient.Instance;
        _showStatusMenu = false;
        _showCustomStatus = true;
        _customStatusWasOpen = false;
        _csEmoji = dc.CustomStatusEmoji;
        _csClearIdx = 0;
        App.WakeUi();
    }

    private static void CloseCustomStatus()
    {
        _showCustomStatus = false;
        _customStatusWasOpen = false;
        _searchQuery = "";
        App.SetSearchInputText("");
    }

    private static void SaveCustomStatus()
    {
        var dc = DiscordClient.Instance;
        string text = App.GetSearchInputText().Trim();
        if (text.Length > 128) text = text[..128];
        long exp = 0;
        int min = CsClear[_csClearIdx].Minutes;
        if (min == -1) exp = new DateTimeOffset(DateTime.Today.AddDays(1)).ToUnixTimeMilliseconds();
        else if (min > 0) exp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + min * 60_000L;
        _ = dc.SetCustomStatusAsync(text, _csEmoji, exp);
        CloseCustomStatus();
        Toast(text.Length == 0 && _csEmoji.Length == 0 ? "Статус очищен" : "Статус обновлён");
    }

    /// <summary>Called each frame: clears an expired custom status like the official client.</summary>
    private static void CheckCustomStatusExpiry()
    {
        var dc = DiscordClient.Instance;
        if (dc.CustomStatusExpiresMs > 0 && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > dc.CustomStatusExpiresMs)
        {
            dc.CustomStatusExpiresMs = 0;
            _ = dc.SetCustomStatusAsync("", "");
        }
    }

    private static void DrawCustomStatusModal(R r)
    {
        var dc = DiscordClient.Instance;
        if (!_customStatusWasOpen)
        {
            _customStatusWasOpen = true;
            App.SetSearchInputText(dc.Me.CustomStatus);
        }
        Gfx.FillRect(r, 0xB0000000);
        _overlayCutouts.Add(r);
        float w = 440, h = 330;
        var box = new R(r.X + (r.W - w) * 0.5f, r.Y + (r.H - h) * 0.5f - 20, w, h);
        if (UI.Pressed && !box.Contains(UI.MX, UI.MY)) { CloseCustomStatus(); return; }
        Gfx.FillRect(box, Th.Panel, 8);
        Gfx.DrawText("Задать свой статус", new R(box.X, box.Y + 22, w, 26), 20f, Th.Text, 700, 1);
        if (UI.Button(UI.Id("cs_x"), new R(box.Right - 40, box.Y + 12, 28, 28), "✕", 0x00000000, Th.Sub, 4, 14)) { CloseCustomStatus(); return; }

        Gfx.DrawText("КАК ДЕЛА, " + dc.Me.DisplayName.ToUpperInvariant() + "?", new R(box.X + 18, box.Y + 66, w - 36, 16), 11.5f, Th.Sub, 700);
        var field = new R(box.X + 18, box.Y + 88, w - 36, 40);
        Gfx.FillRect(field, 0xFF1E1F22, 4);
        var emoR = new R(field.X + 6, field.Y + 6, 28, 28);
        bool eh = UI.Hover(emoR);
        if (eh) Gfx.FillRect(emoR, Th.Hover, 4);
        Gfx.DrawText(_csEmoji.Length > 0 ? _csEmoji : "☺", new R(emoR.X, emoR.Y + 4, emoR.W, 20), 17f, _csEmoji.Length > 0 ? Th.Text : Th.Dim, 500, 1);
        if (UI.Click(UI.Id("cs_emo"), emoR))
        {
            int idx = Array.IndexOf(CsEmojiChoices, _csEmoji);
            _csEmoji = CsEmojiChoices[(idx + 1) % CsEmojiChoices.Length];
        }
        _searchInputRect = new R(field.X + 40, field.Y + 6, field.W - 80, 28);
        _wantSearchInput = true;
        var clr = new R(field.Right - 32, field.Y + 8, 24, 24);
        if (UI.Button(UI.Id("cs_clr"), clr, "✕", Th.Card, Th.Sub, 12, 10)) { App.SetSearchInputText(""); _csEmoji = ""; }

        // emoji quick row
        float ex = box.X + 18;
        for (int i = 1; i < CsEmojiChoices.Length; i++)
        {
            var er = new R(ex, box.Y + 136, 30, 30);
            bool sel = CsEmojiChoices[i] == _csEmoji;
            if (sel) Gfx.FillRect(er, Th.Active, 6); else if (UI.Hover(er)) Gfx.FillRect(er, Th.Hover, 6);
            Gfx.DrawText(CsEmojiChoices[i], new R(er.X, er.Y + 5, er.W, 20), 16f, Th.Text, 400, 1);
            if (UI.Click(UI.Id("cs_e", i), er)) _csEmoji = sel ? "" : CsEmojiChoices[i];
            ex += 34;
        }

        Gfx.DrawText("ОЧИСТИТЬ ЧЕРЕЗ", new R(box.X + 18, box.Y + 180, w - 36, 16), 11.5f, Th.Sub, 700);
        float cx = box.X + 18;
        for (int i = 0; i < CsClear.Length; i++)
        {
            float bw = Gfx.MeasureText(CsClear[i].Label, 12.5f, 500, 200).W + 22;
            var br = new R(cx, box.Y + 202, bw, 30);
            bool sel = i == _csClearIdx;
            Gfx.FillRect(br, sel ? Th.Brand : (UI.Hover(br) ? Th.Hover : Th.Card), 15);
            Gfx.DrawText(CsClear[i].Label, new R(br.X, br.Y + 7, br.W, 16), 12.5f, sel ? 0xFFFFFFFF : Th.Text, 500, 1);
            if (UI.Click(UI.Id("cs_c", i), br)) _csClearIdx = i;
            cx += bw + 6;
        }

        var bar = new R(box.X, box.Bottom - 64, w, 64);
        Gfx.FillRect(bar, Th.Sidebar, 8);
        if (UI.Button(UI.Id("cs_cancel"), new R(box.Right - 236, bar.Y + 14, 100, 36), "Отмена", 0x00000000, Th.Text, 4, 13f, 500)) { CloseCustomStatus(); return; }
        if (UI.Button(UI.Id("cs_save"), new R(box.Right - 126, bar.Y + 14, 110, 36), "Сохранить", Th.Brand, 0xFFFFFFFF, 4, 13f, 600)) SaveCustomStatus();
    }
}
