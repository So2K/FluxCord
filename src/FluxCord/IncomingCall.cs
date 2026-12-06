using System.Runtime.InteropServices;
using System.Text;

namespace FluxCord;

internal static unsafe partial class W
{
    [StructLayout(LayoutKind.Sequential)]
    public struct FLASHWINFO { public uint cbSize; public nint hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }
    [LibraryImport("user32.dll")] public static partial int FlashWindowEx(FLASHWINFO* pfwi);
}

public sealed partial class DiscordClient
{
    private readonly HashSet<string> _declinedCalls = [];

    /// <summary>DM/group channel that is ringing us right now (and we are not in it), or null.</summary>
    public string? IncomingCallChannelId()
    {
        if (string.IsNullOrEmpty(Me.Id)) return null;
        foreach (var kv in DmCalls)
        {
            var c = kv.Value;
            bool ringingMe;
            lock (c) ringingMe = c.Ringing.Contains(Me.Id);
            if (!ringingMe)
            {
                lock (_declinedCalls) _declinedCalls.Remove(kv.Key);
                continue;
            }
            if (VoiceConnected && _voiceChannelId == kv.Key) continue;
            lock (_declinedCalls) if (_declinedCalls.Contains(kv.Key)) continue;
            return kv.Key;
        }
        return null;
    }

    public void AcceptCall(string channelId, bool muted, bool deafened)
    {
        lock (_declinedCalls) _declinedCalls.Remove(channelId);
        if (DmCalls.TryGetValue(channelId, out var c)) lock (c) c.Ringing.Remove(Me.Id);
        _ = JoinVoiceAsync("@me", channelId, muted, deafened);
    }

    public async Task DeclineCallAsync(string channelId)
    {
        lock (_declinedCalls) _declinedCalls.Add(channelId);
        Notify();
        if (IsDemoMode)
        {
            if (DmCalls.TryGetValue(channelId, out var c)) lock (c) c.Ringing.Remove(Me.Id);
            return;
        }
        if (string.IsNullOrEmpty(_token)) return;
        try
        {
            using var resp = await SendRestAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Post, $"https://discord.com/api/v9/channels/{channelId}/call/stop-ringing");
                r.Content = new StringContent("{\"recipients\":[\"" + Me.Id + "\"]}", Encoding.UTF8, "application/json");
                return r;
            }, "StopRinging");
        }
        catch { }
    }

    /// <summary>Demo only: simulate a friend calling us.</summary>
    public void DemoSimulateIncomingCall()
    {
        DiscordChannel? dm;
        lock (DmChannels) dm = DmChannels.FirstOrDefault(x => x.Type == 1);
        if (dm == null) return;
        var call = DmCalls.GetOrAdd(dm.Id, _ => new DiscordCallState { ChannelId = dm.Id });
        lock (call)
        {
            call.Ringing.Add(Me.Id);
            if (!string.IsNullOrEmpty(dm.RecipientId))
                call.VoiceStates[dm.RecipientId] = new VoiceMember { UserId = dm.RecipientId, ChannelId = dm.Id, Username = dm.Name };
        }
        Notify();
    }
}

public static unsafe partial class Shell
{
    private static string _ringChannel = "";
    private static bool _demoRingDone;

    private static void MaybeDemoRing()
    {
        if (_demoRingDone || !DiscordClient.Instance.IsDemoMode || Environment.TickCount64 - _startTick < 2500) return;
        _demoRingDone = true;
        if (Environment.GetCommandLineArgs().Contains("--demo-ring")) DiscordClient.Instance.DemoSimulateIncomingCall();
    }
    private static readonly long _startTick = Environment.TickCount64;
    private static long _ringStart, _lastRingSound;

    /// <summary>Discord-style incoming call card: pulsing avatar, caller name, decline / accept. Loops the ringtone.</summary>
    private static void DrawIncomingCall()
    {
        var dc = DiscordClient.Instance;
        string? cid = dc.IncomingCallChannelId();
        long now = Environment.TickCount64;
        if (cid == null)
        {
            if (_ringChannel.Length > 0) { _ringChannel = ""; SoundFx.Stop(); }
            return;
        }
        DiscordChannel? ch;
        lock (dc.DmChannels) ch = dc.DmChannels.FirstOrDefault(x => x.Id == cid);
        string name = ch?.Name ?? "Звонок";
        if (_ringChannel != cid)
        {
            _ringChannel = cid;
            _ringStart = now;
            _lastRingSound = 0;
            if (App.IsHiddenToTray || W.GetForegroundWindow() != App.Hwnd)
            {
                App.ShowTrayBalloon("Входящий звонок", name + " звонит вам");
                var fi = new W.FLASHWINFO { cbSize = (uint)sizeof(W.FLASHWINFO), hwnd = App.Hwnd, dwFlags = 3 | 0x0C, uCount = 0, dwTimeout = 0 };
                W.FlashWindowEx(&fi);
            }
            Shell.SetPendingNotificationTarget("@me", cid);
        }
        if (now - _lastRingSound > 2600 && now - _ringStart < 60_000)
        {
            _lastRingSound = now;
            SoundFx.Play(UiSound.Ring);
        }

        float w = 252, h = 318;
        var card = new R((Gfx.W - w) * 0.5f, TopH + 70, w, h);
        _overlayCutouts.Add(card);
        Gfx.FillRect(new R(card.X - 1, card.Y - 1, card.W + 2, card.H + 2), 0x66000000, 12);
        Gfx.FillRect(card, 0xFF111214, 10);
        // pulsing rings around avatar
        float cx = card.X + w * 0.5f, cy = card.Y + 104;
        float t = ((now - _ringStart) % 1600) / 1600f;
        for (int k = 0; k < 2; k++)
        {
            float p = (t + k * 0.5f) % 1f;
            float rad = 48 + p * 26;
            uint a = (uint)((1 - p) * 0x55) << 24;
            Gfx.FillRect(new R(cx - rad, cy - rad, rad * 2, rad * 2), a | 0x23A55A, rad);
        }
        var av = ImageCache.Get(ch?.DmAvatarUrl, 128, ImgMask.Circle);
        if (av != null) Gfx.DrawBitmap(av, new R(cx - 46, cy - 46, 92, 92));
        else
        {
            Gfx.FillRect(new R(cx - 46, cy - 46, 92, 92), Th.Brand, 46);
            Gfx.DrawText(name.Length > 0 ? name[..1].ToUpperInvariant() : "?", new R(cx - 46, cy - 18, 92, 36), 30, 0xFFFFFFFF, 700, 1);
        }
        Gfx.DrawText(name, new R(card.X + 12, card.Y + 178, w - 24, 24), 18f, Th.Text, 700, 1);
        Gfx.DrawText(ch?.Type == 3 ? "Входящий групповой звонок…" : "Входящий звонок…", new R(card.X + 12, card.Y + 206, w - 24, 18), 13f, Th.Sub, 400, 1);

        var dec = new R(cx - 72, card.Bottom - 74, 56, 56);
        var acc = new R(cx + 16, card.Bottom - 74, 56, 56);
        bool dh = UI.Hover(dec), ah = UI.Hover(acc);
        Gfx.FillRect(dec, dh ? 0xFFA12828 : 0xFFDA373C, 28);
        Gfx.DrawText("✕", new R(dec.X, dec.Y + 16, dec.W, 26), 20, 0xFFFFFFFF, 700, 1);
        Gfx.FillRect(acc, ah ? 0xFF1A7F45 : 0xFF23A55A, 28);
        Gfx.DrawText("📞", new R(acc.X, acc.Y + 15, acc.W, 26), 19, 0xFFFFFFFF, 700, 1);
        if (dh) { _toolbarTip = "Отклонить"; _toolbarTipRect = dec; }
        if (ah) { _toolbarTip = "Принять"; _toolbarTipRect = acc; }
        if (UI.Click(UI.Id("call_dec"), dec))
        {
            SoundFx.Stop();
            _ = dc.DeclineCallAsync(cid);
            _ringChannel = "";
        }
        if (UI.Click(UI.Id("call_acc"), acc))
        {
            SoundFx.Stop();
            dc.AcceptCall(cid, _muted, _deafened);
            SwitchToChannel("@me", cid);
            _ringChannel = "";
        }
        UI.Animate();
    }
}
