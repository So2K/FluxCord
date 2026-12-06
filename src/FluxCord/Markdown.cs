using System.Globalization;
using System.Numerics;
using System.Text;
using Vortice.Direct2D1;
using Vortice.DirectWrite;

namespace FluxCord;

/// <summary>
/// Discord-flavoured markdown: block layer (code fences, quotes, headers, subtext, lists)
/// + inline layer (bold/italic/underline/strike/code/spoiler/links/mentions/custom emoji/timestamps).
/// One cached DirectWrite layout per block; colours via per-range drawing-effect brushes.
/// </summary>
public static unsafe partial class Gfx
{
    // Kinds: 1=Bold 2=Italic 3=Strike 4=Code 5=Spoiler 6=Link 7=UserMention 8=Underline 9=CustomEmoji
    //        10=Timestamp 11=ChannelMention 12=RoleMention 13=Everyone 14=SlashCommand 15=UnicodeEmoji(jumbo)
    public readonly record struct MdSpan(int Start, int Length, byte Kind, string Meta);

    /// <summary>id -> display name</summary>
    public static Func<string, string?>? MdResolveUser;
    /// <summary>role id -> (name, colour argb or 0)</summary>
    public static Func<string, (string Name, uint Color)?>? MdResolveRole;
    /// <summary>channel id -> name</summary>
    public static Func<string, string?>? MdResolveChannel;
    /// <summary>Raised when a user/role/channel mention is clicked: (kind 7/11/12, id, x, y)</summary>
    public static Action<byte, string, float, float>? MdMentionClicked;
    /// <summary>My user id, so mentions of me can be highlighted stronger.</summary>
    public static string MdMyId = "";

    private sealed class MdBlock
    {
        public byte Type;            // 0 = paragraph, 1 = code block, 2 = header, 3 = subtext
        public IDWriteTextLayout Layout = null!;
        public List<MdSpan> Spans = [];
        public float X, Y, W, H;     // relative to doc origin; for code blocks = card rect
        public int Quote;            // 1 = draw quote bar
        public string? Bullet;
        public float BulletX;
        public float FontSize;
    }

    private sealed class MdDoc
    {
        public List<MdBlock> Blocks = [];
        public float W, H;
        public void Dispose() { foreach (var b in Blocks) { try { b.Layout.Dispose(); } catch { } } }
    }

    private static readonly Dictionary<(string Raw, float Size, float MaxW), MdDoc> _mdCache = new();
    private static readonly Dictionary<uint, ID2D1SolidColorBrush> _mdBrushes = new();

    private const uint MdLinkColor = 0xFF00A8FC;
    private const uint MdMentionFg = 0xFFC9CDFB;
    private const uint MdMentionBg = 0x4D5865F2;
    private const uint MdMentionBgHover = 0xFF5865F2;

    private static volatile bool _mdInvalidate;
    /// <summary>Thread-safe: rebuild markdown layouts next frame (names / roles changed).</summary>
    public static void InvalidateMarkdown() => _mdInvalidate = true;

    private static void MdClearCache()
    {
        foreach (var v in _mdCache.Values) v.Dispose();
        _mdCache.Clear();
    }

    private static void MdDisposeBrushes()
    {
        foreach (var b in _mdBrushes.Values) { try { b.Dispose(); } catch { } }
        _mdBrushes.Clear();
    }

    private static ID2D1SolidColorBrush MdBrush(uint argb)
    {
        if (!_mdBrushes.TryGetValue(argb, out var b))
        {
            b = DC.CreateSolidColorBrush(ToColor4(argb));
            _mdBrushes[argb] = b;
        }
        return b;
    }

    // ───────────────────────────── Inline parser ─────────────────────────────

    private static bool IsMdEscapable(char c) => c is '\\' or '*' or '_' or '~' or '`' or '|' or '>' or '<' or '#' or '-' or '[' or ']' or '(' or ')' or ':' or '@';

    private static int FindCloser(string s, string delim, int from, int end)
    {
        while (from < end)
        {
            int j = s.IndexOf(delim, from, end - from, StringComparison.Ordinal);
            if (j < 0) return -1;
            if (j > 0 && s[j - 1] == '\\') { from = j + 1; continue; }
            // "***x***": slide the closer right so the inner keeps its italic marker
            if (delim.Length == 2) while (j + 2 < end && s[j + 2] == delim[0]) j++;
            return j;
        }
        return -1;
    }

    private static bool AllDigits(string s, int a, int b)
    {
        if (b <= a) return false;
        for (int k = a; k < b; k++) if (s[k] < '0' || s[k] > '9') return false;
        return true;
    }

    private static string FormatDiscordTimestamp(long unix, char style)
    {
        DateTime dt;
        try { dt = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().DateTime; }
        catch { return unix.ToString(CultureInfo.InvariantCulture); }
        var ru = CultureInfo.GetCultureInfo("ru-RU");
        switch (style)
        {
            case 't': return dt.ToString("HH:mm", ru);
            case 'T': return dt.ToString("HH:mm:ss", ru);
            case 'd': return dt.ToString("dd.MM.yyyy", ru);
            case 'D': return DiscordMessage.FormatRussianDate(dt);
            case 'F': return $"{ru.DateTimeFormat.GetDayName(dt.DayOfWeek)}, {DiscordMessage.FormatRussianDate(dt)} {dt:HH:mm}";
            case 'R':
            {
                var diff = dt - DateTime.Now;
                bool future = diff.TotalSeconds > 0;
                double a = Math.Abs(diff.TotalSeconds);
                string body;
                if (a < 60) body = RuPlural((int)a, "секунду", "секунды", "секунд");
                else if (a < 3600) body = RuPlural((int)(a / 60), "минуту", "минуты", "минут");
                else if (a < 86400) body = RuPlural((int)(a / 3600), "час", "часа", "часов");
                else if (a < 86400 * 30) body = RuPlural((int)(a / 86400), "день", "дня", "дней");
                else if (a < 86400 * 365) body = RuPlural((int)(a / (86400 * 30)), "месяц", "месяца", "месяцев");
                else body = RuPlural((int)(a / (86400 * 365)), "год", "года", "лет");
                return future ? "через " + body : body + " назад";
            }
            default: return $"{DiscordMessage.FormatRussianDate(dt)} {dt:HH:mm}";
        }
    }

    internal static string RuPlural(int n, string one, string few, string many)
    {
        int m10 = n % 10, m100 = n % 100;
        string w = (m10 == 1 && m100 != 11) ? one : (m10 is >= 2 and <= 4 && (m100 < 10 || m100 >= 20) ? few : many);
        return $"{n} {w}";
    }

    /// <summary>Parses s[start..end) appending visible text to sb and styled ranges to spans.</summary>
    private static void MdInline(string s, int start, int end, StringBuilder sb, List<MdSpan> spans, int depth)
    {
        int i = start;
        while (i < end)
        {
            char c = s[i];

            // Escapes
            if (c == '\\' && i + 1 < end && IsMdEscapable(s[i + 1])) { sb.Append(s[i + 1]); i += 2; continue; }

            // Angle-bracket entities
            if (c == '<' && depth < 8)
            {
                int close = s.IndexOf('>', i + 1, end - i - 1);
                if (close > i + 1 && close - i < 120)
                {
                    string body = s[(i + 1)..close];
                    if (TryMdAngle(body, sb, spans)) { i = close + 1; continue; }
                }
            }

            // Inline code: `x` or ``x``
            if (c == '`')
            {
                string d = (i + 1 < end && s[i + 1] == '`') ? "``" : "`";
                int j = s.IndexOf(d, i + d.Length, end - i - d.Length, StringComparison.Ordinal);
                if (j > i + d.Length - 1 && j >= i + d.Length)
                {
                    string inner = s[(i + d.Length)..j];
                    if (d == "``") inner = inner.Trim();
                    if (inner.Length > 0)
                    {
                        int st = sb.Length;
                        sb.Append(inner);
                        spans.Add(new MdSpan(st, inner.Length, 4, ""));
                        i = j + d.Length;
                        continue;
                    }
                }
            }

            if (depth < 8)
            {
                // ||spoiler||
                if (c == '|' && i + 1 < end && s[i + 1] == '|')
                {
                    int j = FindCloser(s, "||", i + 2, end);
                    if (j > i + 2) { MdWrap(s, i + 2, j, sb, spans, depth, 5, $"{i}:{j}"); i = j + 2; continue; }
                }
                // **bold**
                if (c == '*' && i + 1 < end && s[i + 1] == '*')
                {
                    int j = FindCloser(s, "**", i + 2, end);
                    if (j > i + 2) { MdWrap(s, i + 2, j, sb, spans, depth, 1, ""); i = j + 2; continue; }
                }
                // __underline__
                if (c == '_' && i + 1 < end && s[i + 1] == '_')
                {
                    int j = FindCloser(s, "__", i + 2, end);
                    if (j > i + 2) { MdWrap(s, i + 2, j, sb, spans, depth, 8, ""); i = j + 2; continue; }
                }
                // ~~strike~~
                if (c == '~' && i + 1 < end && s[i + 1] == '~')
                {
                    int j = FindCloser(s, "~~", i + 2, end);
                    if (j > i + 2) { MdWrap(s, i + 2, j, sb, spans, depth, 3, ""); i = j + 2; continue; }
                }
                // *italic*
                if (c == '*' && i + 1 < end && s[i + 1] != '*' && !char.IsWhiteSpace(s[i + 1]))
                {
                    int j = FindCloser(s, "*", i + 1, end);
                    if (j > i + 1 && !char.IsWhiteSpace(s[j - 1])) { MdWrap(s, i + 1, j, sb, spans, depth, 2, ""); i = j + 1; continue; }
                }
                // _italic_ (word boundaries)
                if (c == '_' && (i == start || !char.IsLetterOrDigit(s[i - 1])) && i + 1 < end && s[i + 1] != '_' && !char.IsWhiteSpace(s[i + 1]))
                {
                    int j = i + 1;
                    while (true)
                    {
                        j = s.IndexOf('_', j, end - j);
                        if (j < 0) break;
                        if (j + 1 >= end || !char.IsLetterOrDigit(s[j + 1])) break;
                        j++;
                    }
                    if (j > i + 1) { MdWrap(s, i + 1, j, sb, spans, depth, 2, ""); i = j + 1; continue; }
                }
                // [label](https://url)
                if (c == '[')
                {
                    int closeBr = s.IndexOf("](", i + 1, end - i - 1, StringComparison.Ordinal);
                    if (closeBr > i + 1)
                    {
                        int closePar = s.IndexOf(')', closeBr + 2, end - closeBr - 2);
                        if (closePar > closeBr + 2)
                        {
                            string url = s[(closeBr + 2)..closePar].Trim().Trim('<', '>');
                            int sp = url.IndexOf(' ');
                            if (sp > 0) url = url[..sp];
                            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                            {
                                MdWrap(s, i + 1, closeBr, sb, spans, depth, 6, url);
                                i = closePar + 1;
                                continue;
                            }
                        }
                    }
                }
            }

            // Bare URL
            if ((c == 'h' || c == 'H') && (i == start || !char.IsLetterOrDigit(s[i - 1])) &&
                (s.AsSpan(i, end - i).StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                 s.AsSpan(i, end - i).StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            {
                int j = i;
                int paren = 0;
                while (j < end && !char.IsWhiteSpace(s[j]) && s[j] != '<' && s[j] != '>' && s[j] != '"')
                {
                    if (s[j] == '(') paren++;
                    else if (s[j] == ')') { if (paren == 0) break; paren--; }
                    j++;
                }
                while (j > i && (s[j - 1] is '.' or ',' or '!' or '?' or ';' or ':' or '\'' or '*' or '_' or '~' or '|')) j--;
                string url = s[i..j];
                int st = sb.Length;
                sb.Append(url);
                spans.Add(new MdSpan(st, url.Length, 6, url));
                i = j;
                continue;
            }

            // @everyone / @here
            if (c == '@' && (s.AsSpan(i, end - i).StartsWith("@everyone", StringComparison.Ordinal) || s.AsSpan(i, end - i).StartsWith("@here", StringComparison.Ordinal)))
            {
                int len = s.AsSpan(i, end - i).StartsWith("@everyone", StringComparison.Ordinal) ? 9 : 5;
                int st = sb.Length;
                sb.Append(s, i, len);
                spans.Add(new MdSpan(st, len, 13, ""));
                i += len;
                continue;
            }

            sb.Append(c);
            i++;
        }
    }

    private static void MdWrap(string s, int a, int b, StringBuilder sb, List<MdSpan> spans, int depth, byte kind, string meta)
    {
        int st = sb.Length;
        MdInline(s, a, b, sb, spans, depth + 1);
        if (sb.Length > st) spans.Add(new MdSpan(st, sb.Length - st, kind, meta));
    }

    private static bool TryMdAngle(string body, StringBuilder sb, List<MdSpan> spans)
    {
        if (body.Length < 2) return false;
        // <@id> <@!id> <@&id>
        if (body[0] == '@')
        {
            bool role = body.Length > 1 && body[1] == '&';
            int a = role || body[1] == '!' ? 2 : 1;
            if (!AllDigits(body, a, body.Length)) return false;
            string id = body[a..];
            int st = sb.Length;
            if (role)
            {
                var ro = MdResolveRole?.Invoke(id);
                string nm = "@" + (ro?.Name ?? "неизвестная-роль");
                sb.Append(nm);
                spans.Add(new MdSpan(st, nm.Length, 12, id + ":" + (ro?.Color ?? 0u).ToString(CultureInfo.InvariantCulture)));
            }
            else
            {
                string nm = "@" + (MdResolveUser?.Invoke(id) ?? "неизвестный-пользователь");
                sb.Append(nm);
                spans.Add(new MdSpan(st, nm.Length, 7, id));
            }
            return true;
        }
        // <#channel>
        if (body[0] == '#')
        {
            if (!AllDigits(body, 1, body.Length)) return false;
            string id = body[1..];
            string nm = "#" + (MdResolveChannel?.Invoke(id) ?? "неизвестный-канал");
            int st = sb.Length;
            sb.Append(nm);
            spans.Add(new MdSpan(st, nm.Length, 11, id));
            return true;
        }
        // <:name:id> <a:name:id>
        if (body[0] == ':' || (body[0] == 'a' && body.Length > 2 && body[1] == ':'))
        {
            bool anim = body[0] == 'a';
            int nameStart = anim ? 2 : 1;
            int colon = body.IndexOf(':', nameStart);
            if (colon <= nameStart || !AllDigits(body, colon + 1, body.Length)) return false;
            string id = body[(colon + 1)..];
            int st = sb.Length;
            sb.Append(' ');
            spans.Add(new MdSpan(st, 1, 9, $"https://cdn.discordapp.com/emojis/{id}.{(anim ? "gif" : "png")}?size=96"));
            return true;
        }
        // <t:unix> <t:unix:S>
        if (body.StartsWith("t:", StringComparison.Ordinal))
        {
            string rest = body[2..];
            char style = 'f';
            int c2 = rest.IndexOf(':');
            if (c2 >= 0) { if (c2 + 1 < rest.Length) style = rest[c2 + 1]; rest = rest[..c2]; }
            if (!long.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out long unix)) return false;
            string txt = FormatDiscordTimestamp(unix, style);
            int st = sb.Length;
            sb.Append(txt);
            spans.Add(new MdSpan(st, txt.Length, 10, ""));
            return true;
        }
        // </command:id>
        if (body[0] == '/')
        {
            int colon = body.LastIndexOf(':');
            if (colon <= 1 || !AllDigits(body, colon + 1, body.Length)) return false;
            string nm = body[..colon];
            int st = sb.Length;
            sb.Append(nm);
            spans.Add(new MdSpan(st, nm.Length, 14, ""));
            return true;
        }
        // <https://url> (link without embed)
        if (body.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || body.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (body.Contains(' ')) return false;
            int st = sb.Length;
            sb.Append(body);
            spans.Add(new MdSpan(st, body.Length, 6, body));
            return true;
        }
        return false;
    }

    // ───────────────────────────── Emoji-only detection (jumbo) ─────────────────────────────

    private static bool IsEmojiRune(int cp) =>
        cp is >= 0x1F000 and <= 0x1FAFF || cp is >= 0x2600 and <= 0x27BF || cp is >= 0x2B00 and <= 0x2BFF ||
        cp is 0x200D or 0xFE0F or 0x20E3 or 0x00A9 or 0x00AE or 0x203C or 0x2049 or 0x2122 or 0x2139 ||
        cp is >= 0x2190 and <= 0x21FF || cp is >= 0x2300 and <= 0x23FF || cp is >= 0xE0020 and <= 0xE007F || cp is >= 0x3030 and <= 0x303D;

    /// <summary>True if the message is only emoji (unicode or custom), Discord shows them jumbo.</summary>
    private static bool IsJumboEmojiOnly(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 400) return false;
        int count = 0;
        int i = 0;
        while (i < raw.Length)
        {
            char c = raw[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '<')
            {
                int close = raw.IndexOf('>', i);
                if (close < 0) return false;
                string body = raw[(i + 1)..close];
                if (!(body.StartsWith(':') || body.StartsWith("a:"))) return false;
                int lc = body.LastIndexOf(':');
                if (lc <= 0 || !AllDigits(body, lc + 1, body.Length)) return false;
                count++;
                i = close + 1;
                continue;
            }
            var rr = Rune.GetRuneAt(raw, i);
            if (!IsEmojiRune(rr.Value) && !(rr.Value is >= '0' and <= '9' && i + 1 < raw.Length && (raw[i + 1] == '️' || raw[i + 1] == '⃣')) && rr.Value != '#' && rr.Value != '*')
                return false;
            if (rr.Value is not (0x200D or 0xFE0F) && !(rr.Value is >= 0x1F3FB and <= 0x1F3FF)) count++;
            i += rr.Utf16SequenceLength;
        }
        return count is > 0 and <= 30;
    }

    // ───────────────────────────── Block parser + layout ─────────────────────────────

    private readonly record struct MdLine(string Text, int Quote, byte Type, string? Bullet, int Indent);

    private static MdDoc GetOrBuildMd(string raw, float size, float maxW)
    {
        if (_mdInvalidate) { _mdInvalidate = false; MdClearCache(); }
        float qW = MathF.Ceiling(MathF.Max(32f, maxW) / 4f) * 4f;
        var key = (raw, size, qW);
        if (_mdCache.TryGetValue(key, out var cached)) return cached;
        if (_mdCache.Count > 256) MdClearCache();

        var doc = new MdDoc();
        bool jumbo = IsJumboEmojiOnly(raw);
        float y = 0f;
        float maxRight = 0f;
        bool first = true;

        // 1. Split by code fences anywhere in the text
        int pos = 0;
        var textRuns = new List<(bool Code, string Text, string Lang)>();
        while (pos < raw.Length)
        {
            int f = raw.IndexOf("```", pos, StringComparison.Ordinal);
            if (f < 0) { textRuns.Add((false, raw[pos..], "")); break; }
            int g = raw.IndexOf("```", f + 3, StringComparison.Ordinal);
            if (g < 0) { textRuns.Add((false, raw[pos..], "")); break; }
            if (f > pos) textRuns.Add((false, raw[pos..f], ""));
            string code = raw[(f + 3)..g];
            string lang = "";
            int nl = code.IndexOf('\n');
            if (nl > 0)
            {
                string head = code[..nl].Trim();
                if (head.Length is > 0 and <= 20 && head.All(ch => char.IsLetterOrDigit(ch) || ch is '+' or '#' or '-' or '_' or '.'))
                { lang = head.ToLowerInvariant(); code = code[(nl + 1)..]; }
            }
            if (code.StartsWith('\n')) code = code[1..];
            if (code.EndsWith('\n')) code = code[..^1];
            textRuns.Add((true, code, lang));
            pos = g + 3;
            if (pos < raw.Length && raw[pos] == '\n') pos++;
        }

        foreach (var run in textRuns)
        {
            if (run.Code)
            {
                var b = BuildCodeBlock(run.Text, run.Lang, size, qW);
                if (!first) y += 4f;
                b.Y = y;
                doc.Blocks.Add(b);
                y += b.H + 4f;
                maxRight = MathF.Max(maxRight, b.X + b.W);
                first = false;
                continue;
            }

            // 2. Line classification
            string text = run.Text;
            if (text.EndsWith('\n') && textRuns.Count > 1) text = text[..^1];
            var lines = text.Split('\n');
            var cls = new List<MdLine>(lines.Length);
            bool blockQuoteRest = false;
            foreach (var l0 in lines)
            {
                string l = l0;
                int quote = 0;
                if (blockQuoteRest) quote = 1;
                else if (l.StartsWith(">>> ", StringComparison.Ordinal) || l == ">>>") { blockQuoteRest = true; quote = 1; l = l.Length > 4 ? l[4..] : ""; }
                else if (l.StartsWith("> ", StringComparison.Ordinal)) { quote = 1; l = l[2..]; }
                else if (l == ">") { quote = 1; l = ""; }

                byte type = 0;
                string? bullet = null;
                int indent = 0;
                if (l.StartsWith("# ", StringComparison.Ordinal)) { type = 21; l = l[2..]; }
                else if (l.StartsWith("## ", StringComparison.Ordinal)) { type = 22; l = l[3..]; }
                else if (l.StartsWith("### ", StringComparison.Ordinal)) { type = 23; l = l[4..]; }
                else if (l.StartsWith("-# ", StringComparison.Ordinal)) { type = 3; l = l[3..]; }
                else
                {
                    int sp = 0;
                    while (sp < l.Length && l[sp] == ' ') sp++;
                    if (sp + 1 < l.Length && (l[sp] == '-' || l[sp] == '*') && l[sp + 1] == ' ')
                    { indent = Math.Min(3, sp / 2); bullet = indent == 0 ? "•" : (indent == 1 ? "◦" : "▪"); l = l[(sp + 2)..]; type = 4; }
                    else
                    {
                        int d = sp;
                        while (d < l.Length && d - sp < 9 && char.IsDigit(l[d])) d++;
                        if (d > sp && d + 1 < l.Length && l[d] == '.' && l[d + 1] == ' ')
                        { indent = Math.Min(3, sp / 2); bullet = l[sp..(d + 1)]; l = l[(d + 2)..]; type = 4; }
                    }
                }
                cls.Add(new MdLine(l, quote, type, bullet, indent));
            }

            // 3. Group consecutive plain lines with the same quote state into one paragraph
            int li = 0;
            while (li < cls.Count)
            {
                var ln = cls[li];
                string blockText;
                if (ln.Type == 0)
                {
                    var sbp = new StringBuilder(ln.Text);
                    int lj = li + 1;
                    while (lj < cls.Count && cls[lj].Type == 0 && cls[lj].Quote == ln.Quote) { sbp.Append('\n').Append(cls[lj].Text); lj++; }
                    blockText = sbp.ToString();
                    li = lj;
                }
                else { blockText = ln.Text; li++; }

                float fsz = ln.Type switch { 21 => size * 1.714f, 22 => size * 1.43f, 23 => size * 1.143f, 3 => size * 0.857f, _ => size };
                if (jumbo && ln.Type == 0) fsz = size;
                float indentX = (ln.Quote > 0 ? 14f : 0f) + (ln.Bullet != null ? 22f + ln.Indent * 20f : 0f);
                float bw = MathF.Max(32f, qW - indentX);
                var blk = BuildInlineBlock(blockText, fsz, bw, ln.Type is 21 or 22 or 23 ? 700 : 400, ln.Type == 3 ? Th.Sub : 0u, jumbo, size);
                blk.Type = ln.Type is 21 or 22 or 23 ? (byte)2 : (ln.Type == 3 ? (byte)3 : (byte)0);
                blk.Quote = ln.Quote;
                blk.X = indentX;
                blk.Bullet = ln.Bullet;
                blk.BulletX = (ln.Quote > 0 ? 14f : 0f) + ln.Indent * 20f;
                if (blk.Type == 2 && !first) y += 6f;
                blk.Y = y;
                doc.Blocks.Add(blk);
                y += blk.H + (blk.Type == 2 ? 2f : 0f);
                maxRight = MathF.Max(maxRight, blk.X + blk.W);
                first = false;
            }
        }

        doc.W = MathF.Min(qW, maxRight);
        doc.H = MathF.Max(size * 1.3f, y);
        _mdCache[key] = doc;
        return doc;
    }

    private static MdBlock BuildInlineBlock(string text, float size, float maxW, int weight, uint wholeColor, bool jumbo, float baseSize)
    {
        var sb = new StringBuilder(text.Length);
        var spans = new List<MdSpan>();
        MdInline(text, 0, text.Length, sb, spans, 0);
        string plain = sb.ToString();
        if (plain.Length == 0) plain = " ";
        var fmt = GetFormat(size, weight, 0, wrap: true);
        var layout = _dw.CreateTextLayout(plain, fmt, maxW, 8192f);
        var whole = new TextRange(0, (uint)plain.Length);
        if (wholeColor != 0) layout.SetDrawingEffect(MdBrush(wholeColor), whole);
        float emojiPx = jumbo ? 48f : MathF.Round(baseSize * 1.5f);
        if (jumbo)
        {
            // Unicode emoji jumbo: enlarge everything except custom placeholders (sized below)
            layout.SetFontSize(baseSize * 2.75f, whole);
        }
        foreach (var sp in spans)
        {
            if (sp.Length <= 0 || sp.Start + sp.Length > plain.Length) continue;
            var tr = new TextRange((uint)sp.Start, (uint)sp.Length);
            switch (sp.Kind)
            {
                case 1: layout.SetFontWeight(FontWeight.Bold, tr); break;
                case 2: layout.SetFontStyle(FontStyle.Italic, tr); break;
                case 3: layout.SetStrikethrough(true, tr); break;
                case 4:
                    layout.SetFontFamilyName("Consolas", tr);
                    layout.SetFontSize(size * 0.875f, tr);
                    break;
                case 6: layout.SetDrawingEffect(MdBrush(MdLinkColor), tr); break;
                case 7:
                case 11:
                case 13:
                case 14:
                    layout.SetFontWeight(FontWeight.Medium, tr);
                    layout.SetDrawingEffect(MdBrush(MdMentionFg), tr);
                    break;
                case 12:
                {
                    uint col = 0;
                    int c = sp.Meta.IndexOf(':');
                    if (c > 0) uint.TryParse(sp.Meta[(c + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out col);
                    layout.SetFontWeight(FontWeight.Medium, tr);
                    layout.SetDrawingEffect(MdBrush(col != 0 ? (0xFF000000u | col) : MdMentionFg), tr);
                    break;
                }
                case 8: layout.SetUnderline(true, tr); break;
                case 9:
                    layout.SetFontFamilyName("Segoe UI", tr);
                    layout.SetFontSize(emojiPx, tr);
                    break;
            }
        }
        var m = layout.Metrics;
        return new MdBlock { Layout = layout, Spans = spans, W = m.WidthIncludingTrailingWhitespace > 0 ? MathF.Min(maxW, m.Width) : m.Width, H = m.Height, FontSize = size };
    }

    // ───────────────────────────── Code blocks with light syntax highlight ─────────────────────────────

    private static readonly HashSet<string> MdKeywords = new(StringComparer.Ordinal)
    {
        "abstract","as","async","await","base","bool","break","byte","case","catch","char","class","const","continue","def","default","delegate",
        "do","double","elif","else","enum","except","export","extends","false","final","finally","float","fn","for","foreach","from","func",
        "function","go","if","impl","import","in","int","interface","is","lambda","let","long","match","mod","mut","namespace","new","nil",
        "none","None","not","null","object","or","and","override","package","pass","private","protected","pub","public","raise","readonly",
        "ref","return","self","short","static","string","struct","super","switch","this","throw","trait","true","True","False","try","type",
        "typeof","uint","ulong","unsafe","use","using","var","virtual","void","volatile","where","while","with","yield","local","then","end",
        "elseif","echo","fi","done","esac","auto","template","typename","include","define","select","insert","update","delete","create","table",
    };

    private static MdBlock BuildCodeBlock(string code, string lang, float size, float maxW)
    {
        if (code.Length == 0) code = " ";
        float fs = size * 0.875f;
        float pad = 8f;
        var fmt = GetFormat(fs, 400, 0, wrap: true);
        var layout = _dw.CreateTextLayout(code, fmt, MathF.Max(32f, maxW - pad * 2), 8192f);
        var all = new TextRange(0, (uint)code.Length);
        layout.SetFontFamilyName("Consolas", all);
        layout.SetDrawingEffect(MdBrush(0xFFDBDEE1), all);
        if (code.Length < 20000)
        {
            bool hashComments = lang is "py" or "python" or "sh" or "bash" or "rb" or "ruby" or "yaml" or "yml" or "toml" or "ps1" or "powershell" or "r" or "nim" or "ini";
            bool dashComments = lang is "lua" or "sql" or "hs" or "haskell";
            int i = 0, n = code.Length;
            while (i < n)
            {
                char c = code[i];
                // comments
                if ((c == '/' && i + 1 < n && code[i + 1] == '/') || (hashComments && c == '#') || (dashComments && c == '-' && i + 1 < n && code[i + 1] == '-'))
                {
                    int j = code.IndexOf('\n', i); if (j < 0) j = n;
                    var tr = new TextRange((uint)i, (uint)(j - i));
                    layout.SetDrawingEffect(MdBrush(0xFF7F8796), tr); layout.SetFontStyle(FontStyle.Italic, tr);
                    i = j; continue;
                }
                if (c == '/' && i + 1 < n && code[i + 1] == '*')
                {
                    int j = code.IndexOf("*/", i + 2, StringComparison.Ordinal); j = j < 0 ? n : j + 2;
                    var tr = new TextRange((uint)i, (uint)(j - i));
                    layout.SetDrawingEffect(MdBrush(0xFF7F8796), tr); layout.SetFontStyle(FontStyle.Italic, tr);
                    i = j; continue;
                }
                // strings
                if (c is '"' or '\'' or '`')
                {
                    int j = i + 1;
                    while (j < n && code[j] != c && code[j] != '\n') { if (code[j] == '\\') j++; j++; }
                    j = Math.Min(n, j + 1);
                    layout.SetDrawingEffect(MdBrush(0xFF98C379), new TextRange((uint)i, (uint)(j - i)));
                    i = j; continue;
                }
                // numbers
                if (char.IsDigit(c) && (i == 0 || !char.IsLetterOrDigit(code[i - 1]) && code[i - 1] != '_'))
                {
                    int j = i;
                    while (j < n && (char.IsLetterOrDigit(code[j]) || code[j] == '.' || code[j] == '_')) j++;
                    layout.SetDrawingEffect(MdBrush(0xFFD19A66), new TextRange((uint)i, (uint)(j - i)));
                    i = j; continue;
                }
                // identifiers / keywords / calls
                if (char.IsLetter(c) || c == '_')
                {
                    int j = i;
                    while (j < n && (char.IsLetterOrDigit(code[j]) || code[j] == '_')) j++;
                    string w = code[i..j];
                    if (MdKeywords.Contains(w))
                        layout.SetDrawingEffect(MdBrush(0xFFC678DD), new TextRange((uint)i, (uint)(j - i)));
                    else if (j < n && code[j] == '(')
                        layout.SetDrawingEffect(MdBrush(0xFF61AFEF), new TextRange((uint)i, (uint)(j - i)));
                    else if (char.IsUpper(c) && w.Length > 1)
                        layout.SetDrawingEffect(MdBrush(0xFFE5C07B), new TextRange((uint)i, (uint)(j - i)));
                    i = j; continue;
                }
                i++;
            }
        }
        var m = layout.Metrics;
        return new MdBlock { Type = 1, Layout = layout, X = 0, W = maxW, H = m.Height + pad * 2, FontSize = fs };
    }

    // ───────────────────────────── Public API ─────────────────────────────

    public static (float W, float H) MeasureMarkdownText(string raw, float size, float maxW)
    {
        if (string.IsNullOrEmpty(raw)) return (0, size * 1.3f);
        var d = GetOrBuildMd(raw, size, maxW);
        return (d.W, d.H);
    }

    /// <summary>True if raw mentions the given user (or @everyone/@here, or one of the given roles).</summary>
    public static bool MdMentions(string raw, string userId, IReadOnlyCollection<string>? myRoleIds = null)
    {
        if (string.IsNullOrEmpty(raw) || string.IsNullOrEmpty(userId)) return false;
        if (raw.Contains("<@" + userId + ">", StringComparison.Ordinal) || raw.Contains("<@!" + userId + ">", StringComparison.Ordinal)) return true;
        if (myRoleIds != null) foreach (var r in myRoleIds) if (raw.Contains("<@&" + r + ">", StringComparison.Ordinal)) return true;
        return false;
    }

    public static void DrawMarkdownText(string raw, R r, float size, uint defaultColor, string msgId, HashSet<string> revealedSpoilers, out string? clickedUrl, out string? toggledSpoiler)
    {
        clickedUrl = null;
        toggledSpoiler = null;
        if (string.IsNullOrEmpty(raw) || r.W <= 1 || r.H <= 1) return;
        var doc = GetOrBuildMd(raw, size, r.W);
        bool needClip = doc.H > r.H + 1f;
        if (needClip) PushClip(r);
        int bi = 0;
        foreach (var b in doc.Blocks)
        {
            bi++;
            float bx = r.X + b.X, by = r.Y + b.Y;
            if (by > Clip.Bottom + 4 || by + b.H < Clip.Y - 4) continue;

            if (b.Type == 1)
            {
                var card = new R(bx, by, b.W, b.H);
                FillRect(card, 0x59000000, 4f);
                StrokeRect(card, 0x26000000, 1f, 4f);
                _brush.Color = ToColor4(0xFFDBDEE1);
                DC.DrawTextLayout(new Vector2(bx + 8f, by + 8f), b.Layout, _brush, DrawTextOptions.EnableColorFont);
                continue;
            }

            if (b.Quote > 0)
                FillRect(new R(r.X, by, 4f, b.H), 0xFF4E5058, 2f);
            if (b.Bullet != null)
            {
                _brush.Color = ToColor4(defaultColor);
                DrawText(b.Bullet, new R(r.X + b.BulletX, by, 22f, b.FontSize * 1.4f), b.FontSize, b.Type == 3 ? Th.Sub : defaultColor, 400, 0);
            }

            // Pills behind code / mentions / timestamps; link hover
            foreach (var sp in b.Spans)
            {
                if (sp.Kind is not (4 or 6 or 7 or 10 or 11 or 12 or 13 or 14)) continue;
                HitTestMetrics[] metrics;
                try { metrics = b.Layout.HitTestTextRange((uint)sp.Start, (uint)sp.Length, bx, by); } catch { continue; }
                bool anyHover = false;
                foreach (var hm in metrics) if (UI.Hover(new R(hm.Left - 2f, hm.Top, hm.Width + 4f, hm.Height))) anyHover = true;
                foreach (var hm in metrics)
                {
                    var br = new R(hm.Left - 2f, hm.Top, hm.Width + 4f, hm.Height);
                    switch (sp.Kind)
                    {
                        case 4: FillRect(br, 0x59000000, 4f); break;
                        case 10: FillRect(br, 0x1AFFFFFF, 4f); break;
                        case 7:
                            FillRect(br, sp.Meta == MdMyId ? (anyHover ? 0xFF5865F2 : 0x805865F2) : (anyHover ? MdMentionBgHover : MdMentionBg), 3f);
                            break;
                        case 11: case 13: case 14:
                            FillRect(br, anyHover && sp.Kind == 11 ? MdMentionBgHover : MdMentionBg, 3f);
                            break;
                        case 12:
                        {
                            uint col = 0;
                            int c = sp.Meta.IndexOf(':');
                            if (c > 0) uint.TryParse(sp.Meta[(c + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out col);
                            FillRect(br, col != 0 ? (0x1A000000u | col) : MdMentionBg, 3f);
                            break;
                        }
                        case 6:
                            if (anyHover) FillRect(new R(hm.Left, hm.Top + hm.Height - 2f, hm.Width, 1f), MdLinkColor);
                            break;
                    }
                    if (UI.Click(UI.Id("md_" + msgId + "_" + bi, sp.Start), br))
                    {
                        if (sp.Kind == 6) clickedUrl = sp.Meta;
                        else if (sp.Kind is 7 or 11) MdMentionClicked?.Invoke(sp.Kind, sp.Meta, hm.Left, hm.Top + hm.Height);
                        else if (sp.Kind == 12) MdMentionClicked?.Invoke(12, sp.Meta.Split(':')[0], hm.Left, hm.Top + hm.Height);
                    }
                }
            }

            _brush.Color = ToColor4(defaultColor);
            DC.DrawTextLayout(new Vector2(bx, by), b.Layout, _brush, DrawTextOptions.EnableColorFont);

            // Custom emoji images + spoiler masks on top
            foreach (var sp in b.Spans)
            {
                if (sp.Kind == 9)
                {
                    try
                    {
                        b.Layout.HitTestTextPosition((uint)sp.Start, false, out float px, out float py, out var hm);
                        float em = hm.Width;
                        var er = new R(bx + px, by + py + (hm.Height - em) * 0.5f, em, em);
                        var bmp = ImageCache.Get(sp.Meta, (int)MathF.Max(24, em), ImgMask.None);
                        if (bmp != null)
                        {
                            float sc = MathF.Min(em / MathF.Max(1, bmp.PixelSize.Width), em / MathF.Max(1, bmp.PixelSize.Height));
                            float dw = bmp.PixelSize.Width * sc, dh = bmp.PixelSize.Height * sc;
                            DrawBitmap(bmp, new R(er.X + (em - dw) * 0.5f, er.Y + (em - dh) * 0.5f, dw, dh));
                        }
                    }
                    catch { }
                }
                else if (sp.Kind == 5)
                {
                    string spKey = msgId + ":" + bi + ":" + sp.Meta;
                    bool revealed = revealedSpoilers.Contains(spKey);
                    HitTestMetrics[] metrics;
                    try { metrics = b.Layout.HitTestTextRange((uint)sp.Start, (uint)sp.Length, bx, by); } catch { continue; }
                    foreach (var hm in metrics)
                    {
                        var sr = new R(hm.Left - 2f, hm.Top, hm.Width + 4f, hm.Height);
                        if (!revealed) FillRect(sr, UI.Hover(sr) ? 0xFF2E3035 : 0xFF1E1F22, 3f);
                        else FillRect(sr, 0x1AFFFFFF, 3f);
                        if (UI.Click(UI.Id("mdsp_" + spKey), sr)) toggledSpoiler = spKey;
                    }
                }
            }
        }
        if (needClip) PopClip();
    }
}
