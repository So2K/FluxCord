using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FluxCord;

/// <summary>
/// Discord Remote Auth Gateway v2 (QR Code Login).
/// Full WebSocket EndOfMessage reassembly + serialized sends + automatic rotation before expiry +
/// session cookie warm-up for /users/@me/remote-auth/login + clear error reporting.
/// </summary>
public sealed class RemoteAuthQr
{
    public static readonly RemoteAuthQr Instance = new();

    private readonly CookieContainer _cookies = new();
    private readonly HttpClient _http;
    private readonly object _lifeLock = new();
    private CancellationTokenSource? _cts;
    private long _lastAutoRestartTick;
    private bool _cookiesWarmed;

    public bool[,]? Matrix { get; private set; }
    public string Status { get; private set; } = "Генерация QR-кода...";
    public string ScannedUser { get; private set; } = "";
    public bool IsExpired { get; private set; }
    public bool HasFatalError { get; private set; }
    public bool IsRunning { get; private set; }
    public long ExpiresAtTick { get; private set; }

    public event Action? Changed;

    private RemoteAuthQr()
    {
        var handler = new SocketsHttpHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://discord.com");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://discord.com/login");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9,en-US;q=0.8,en;q=0.7");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("X-Discord-Locale", "ru");
    }

    private void Notify() => Changed?.Invoke();

    public void Start(bool manual = false)
    {
        if (!manual)
        {
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastAutoRestartTick) < 3500) return;
            Interlocked.Exchange(ref _lastAutoRestartTick, now);
        }

        CancellationToken ct;
        lock (_lifeLock)
        {
            StopLocked();
            IsRunning = true;
            IsExpired = false;
            HasFatalError = false;
            ScannedUser = "";
            Matrix = null;
            Status = "Подключение к Discord...";
            ExpiresAtTick = 0;
            _cts = new CancellationTokenSource();
            ct = _cts.Token;
        }
        Notify();
        _ = Task.Run(() => RunAsync(ct), ct);
    }

    public void Stop()
    {
        lock (_lifeLock) StopLocked();
    }

    private void StopLocked()
    {
        IsRunning = false;
        var old = _cts;
        _cts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
    }

    private async Task WarmSessionCookiesAsync(CancellationToken ct)
    {
        if (_cookiesWarmed) return;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://discord.com/login");
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            _cookiesWarmed = true;
        }
        catch { }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var rsa = RSA.Create(2048);
        using var ws = new ClientWebSocket();
        using var sendLock = new SemaphoreSlim(1, 1);

        // Warm standard Discord session cookies (__dcfduid/__sdcfduid) in background for /remote-auth/login exchange
        _ = WarmSessionCookiesAsync(ct);

        async Task SendJsonAsync(string json)
        {
            if (ws.State != WebSocketState.Open || ct.IsCancellationRequested) return;
            await sendLock.WaitAsync(ct);
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);
            }
            finally { sendLock.Release(); }
        }

        try
        {
            string pubKeyB64 = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
            ws.Options.SetRequestHeader("Origin", "https://discord.com");
            ws.Options.SetRequestHeader("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            await ws.ConnectAsync(new Uri("wss://remote-auth-gateway.discord.gg/?v=2"), ct);

            var buf = new byte[16384];
            using var msgStream = new MemoryStream();
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                msgStream.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(buf, ct);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        var dc = DiscordClient.Instance;
                        if (!ct.IsCancellationRequested && !dc.IsConnected && !dc.IsConnecting)
                        {
                            SettingsStore.Log($"QR gateway closed: {(int?)res.CloseStatus ?? 0} {res.CloseStatusDescription}");
                            IsRunning = false;
                            IsExpired = true;
                            Matrix = null;
                            Status = "Обновление QR-кода...";
                            Notify();
                            // Auto-refresh seamlessly if login window is visible!
                            if (!App.IsHiddenToTray && !W.IsIconic(App.Hwnd))
                            {
                                _ = Task.Delay(1200).ContinueWith(_ =>
                                {
                                    if (!dc.IsConnected && !dc.IsConnecting && !dc.HasActiveSession && !IsRunning && !HasFatalError)
                                        Start(manual: false);
                                });
                            }
                        }
                        return;
                    }
                    msgStream.Write(buf, 0, res.Count);
                } while (!res.EndOfMessage);

                if (msgStream.Length == 0) continue;
                using var doc = JsonDocument.Parse(msgStream.GetBuffer().AsMemory(0, (int)msgStream.Length));
                var root = doc.RootElement;
                string op = root.TryGetProperty("op", out var opEl) ? opEl.GetString() ?? "" : "";

                switch (op)
                {
                    case "hello":
                    {
                        int hbMs = root.TryGetProperty("heartbeat_interval", out var hb) ? hb.GetInt32() : 41250;
                        int timeoutMs = root.TryGetProperty("timeout_ms", out var tm) ? tm.GetInt32() : 120000;
                        ExpiresAtTick = Environment.TickCount64 + timeoutMs;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                                {
                                    await Task.Delay(hbMs, ct);
                                    await SendJsonAsync("{\"op\":\"heartbeat\"}");
                                }
                            }
                            catch { }
                        }, ct);
                        _ = CountdownTickAsync(ct);
                        await SendJsonAsync(BuildJsonObj("op", "init", "encoded_public_key", pubKeyB64));
                        break;
                    }
                    case "nonce_proof":
                    {
                        string encNonce = root.GetProperty("encrypted_nonce").GetString() ?? "";
                        byte[] dec = rsa.Decrypt(Convert.FromBase64String(encNonce), RSAEncryptionPadding.OaepSHA256);
                        string proof = Base64Url(SHA256.HashData(dec));
                        await SendJsonAsync(BuildJsonObj("op", "nonce_proof", "proof", proof));
                        break;
                    }
                    case "pending_remote_init":
                    {
                        string fp = root.GetProperty("fingerprint").GetString() ?? "";
                        Matrix = QrCode.Encode("https://discord.com/ra/" + fp);
                        Status = "Отсканируй в Discord на телефоне";
                        SettingsStore.Log("QR ready: fingerprint=" + fp);
                        Notify();
                        break;
                    }
                    case "pending_ticket":
                    case "pending_finish":
                    {
                        if (root.TryGetProperty("encrypted_user_payload", out var eup) && eup.ValueKind == JsonValueKind.String)
                        {
                            byte[] dec = rsa.Decrypt(Convert.FromBase64String(eup.GetString()!), RSAEncryptionPadding.OaepSHA256);
                            var parts = Encoding.UTF8.GetString(dec).Split(':');
                            ScannedUser = parts.Length >= 4 ? string.Join(':', parts[3..]) : "аккаунт";
                        }
                        // Extend local countdown while user confirms on phone so we NEVER auto-rotate mid-approval!
                        ExpiresAtTick = Environment.TickCount64 + 60_000;
                        Status = $"Отсканировано: {ScannedUser} — подтверди на телефоне!";
                        SettingsStore.Log("QR scanned by user: " + ScannedUser);
                        Notify();
                        break;
                    }
                    case "pending_login":
                    {
                        string ticket = root.GetProperty("ticket").GetString() ?? "";
                        Status = "Получение токена...";
                        Notify();
                        var (token, errMsg, isCaptcha) = await ExchangeTicketAsync(rsa, ticket, ct);
                        if (!string.IsNullOrEmpty(token))
                        {
                            Status = "Успешно! Подключаемся...";
                            Notify();
                            Stop();
                            _ = DiscordClient.Instance.ConnectAsync(token);
                            return;
                        }
                        IsRunning = false;
                        IsExpired = true;
                        HasFatalError = isCaptcha;
                        Matrix = null;
                        Status = string.IsNullOrEmpty(errMsg) ? "Не удалось завершить вход — обнови QR" : errMsg;
                        Notify();
                        return;
                    }
                    case "finish":
                    {
                        string encTok = root.GetProperty("encrypted_token").GetString() ?? "";
                        byte[] dec = rsa.Decrypt(Convert.FromBase64String(encTok), RSAEncryptionPadding.OaepSHA256);
                        string token = Encoding.UTF8.GetString(dec);
                        Status = "Успешно! Подключаемся...";
                        Notify();
                        Stop();
                        _ = DiscordClient.Instance.ConnectAsync(token);
                        return;
                    }
                    case "cancel":
                    {
                        IsRunning = false;
                        IsExpired = true;
                        ScannedUser = "";
                        Matrix = null;
                        Status = "Вход отменён на телефоне — нажми «Обновить»";
                        HasFatalError = true;
                        Notify();
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                IsRunning = false;
                IsExpired = true;
                Matrix = null;
                Status = "Ошибка QR: " + ex.Message;
                SettingsStore.Log("QR error: " + ex);
                Notify();
            }
        }
    }

    private async Task<(string Token, string Error, bool IsCaptcha)> ExchangeTicketAsync(RSA rsa, string ticket, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(ticket)) return ("", "Пустой билет от Discord — обнови QR", false);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://discord.com/api/v9/users/@me/remote-auth/login");
                req.Content = new StringContent(BuildJsonObj("ticket", ticket), Encoding.UTF8, "application/json");
                using var resp = await _http.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);

                if (!resp.IsSuccessStatusCode)
                {
                    int code = (int)resp.StatusCode;
                    string safeSnippet = body.Length > 240 ? body[..240] : body;
                    SettingsStore.Log($"QR ticket exchange HTTP {code}: {safeSnippet}");

                    if (body.Contains("captcha_key", StringComparison.OrdinalIgnoreCase) ||
                        body.Contains("captcha_sitekey", StringComparison.OrdinalIgnoreCase))
                    {
                        return ("", "Discord запросил капчу при QR-входе — войди по токену слева", true);
                    }
                    if (code >= 500 && attempt == 0)
                    {
                        await Task.Delay(350, ct);
                        continue;
                    }
                    return ("", $"Discord отклонил QR-билет (HTTP {code}) — обнови QR или войди по токену", false);
                }

                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("encrypted_token", out var et) && et.ValueKind == JsonValueKind.String)
                {
                    byte[] dec = rsa.Decrypt(Convert.FromBase64String(et.GetString()!), RSAEncryptionPadding.OaepSHA256);
                    return (Encoding.UTF8.GetString(dec), "", false);
                }
                if (doc.RootElement.TryGetProperty("token", out var rawTok) && rawTok.ValueKind == JsonValueKind.String)
                {
                    return (rawTok.GetString() ?? "", "", false);
                }
                SettingsStore.Log("QR ticket exchange missing encrypted_token in 200 OK body");
                return ("", "Discord не вернул токен — обнови QR", false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                SettingsStore.Log("QR ticket exchange exception: " + ex.Message);
                if (attempt == 0)
                {
                    await Task.Delay(300, ct);
                    continue;
                }
                return ("", "Сетевая ошибка при обмене QR-билета: " + ex.Message, false);
            }
        }
        return ("", "Не удалось завершить вход — обнови QR", false);
    }

    private static string BuildJsonObj(params string[] kv)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            for (int i = 0; i + 1 < kv.Length; i += 2) w.WriteString(kv[i], kv[i + 1]);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private async Task CountdownTickAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && IsRunning && !IsExpired)
            {
                await Task.Delay(1000, ct);
                if (ct.IsCancellationRequested || !IsRunning || IsExpired) break;

                // Proactively rotate QR 3 seconds BEFORE Discord's 120s TTL expires (only if user hasn't scanned yet!)
                if (ExpiresAtTick > 0 && string.IsNullOrEmpty(ScannedUser) &&
                    Environment.TickCount64 >= ExpiresAtTick - 3000)
                {
                    if (!App.IsHiddenToTray && !W.IsIconic(App.Hwnd))
                    {
                        Start(manual: false);
                        return;
                    }
                }
                Notify();
            }
        }
        catch { }
    }

    private static string Base64Url(byte[] data)
        => Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
