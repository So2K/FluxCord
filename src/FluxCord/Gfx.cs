using System.Numerics;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2DAlpha = Vortice.DCommon.AlphaMode;

namespace FluxCord;

public readonly record struct R(float X, float Y, float W, float H)
{
    public float Right => X + W;
    public float Bottom => Y + H;
    public bool Contains(float px, float py) => px >= X && px < Right && py >= Y && py < Bottom;
    public R Inset(float dx, float dy) => new(X + dx, Y + dy, MathF.Max(0, W - 2 * dx), MathF.Max(0, H - 2 * dy));
    public R Inset(float d) => Inset(d, d);
}

/// <summary>
/// Direct2D 1.1 on a DXGI FlipDiscard swap chain.
/// Renders only when dirty or animating; steady idle = 0.0% CPU/GPU.
/// </summary>
public static unsafe class Gfx
{
    private static ID3D11Device _dev = null!;
    private static IDXGISwapChain1 _swap = null!;
    private static ID2D1Factory1 _d2dFactory = null!;
    private static ID2D1Device _d2dDev = null!;
    private static ID2D1Bitmap1? _target;
    private static IDWriteFactory _dw = null!;
    private static ID2D1SolidColorBrush _brush = null!;
    private static nint _hwnd;

    public static ID2D1DeviceContext DC { get; private set; } = null!;
    public static float Scale { get; private set; } = 1f;
    public static int PxW { get; private set; }
    public static int PxH { get; private set; }
    public static float W => PxW / Scale;
    public static float H => PxH / Scale;
    public static R Clip { get; private set; }
    public static double LastFlushMs { get; private set; }
    public static bool IsLiveResizing;

    private static readonly Stack<R> _clipStack = new();
    private static int _nativeClipDepth;
    private static bool _inBeginDraw;
    private static int _deferredResizeW, _deferredResizeH;
    private static bool _deferredRefreshDpi;
    private static readonly Dictionary<(float Size, int Weight, int Align, bool Wrap), IDWriteTextFormat> _formats = new();
    private static readonly Dictionary<(string Text, float Size, int Weight, float MaxW), (IDWriteTextLayout Layout, float W, float H)> _layouts = new();
    private static IDWriteFontCollection? _lucideFonts;
    private static readonly Dictionary<float, IDWriteTextFormat> _iconFormats = new();
    private static ID2D1Bitmap1? _stageCacheBmp;
    private static (string Cid, long Rev, int ScrollQ, int W, int H, uint Bg, bool Mem, bool Search, string Sq, string Edit, string Reply) _stageCacheKey;
    private static bool _stageCacheValid;

    public static void Init(nint hwnd)
    {
        _hwnd = hwnd;
        _dw = DWrite.DWriteCreateFactory<IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.SingleThreaded);
        try
        {
            var fontPath = Path.Combine(AppContext.BaseDirectory, "Assets", "fonts", "lucide.ttf");
            if (File.Exists(fontPath))
            {
                using var f5 = _dw.QueryInterface<IDWriteFactory5>();
                using var ff = _dw.CreateFontFileReference(fontPath);
                using var bld = f5.CreateFontSetBuilder();
                bld.AddFontFile(ff);
                using var set = bld.CreateFontSet();
                _lucideFonts = f5.CreateFontCollectionFromFontSet(set);
            }
        }
        catch { _lucideFonts = null; }
        CreateDevice();
    }

    private static void CreateDevice()
    {
        // 0x20 = BGRA_SUPPORT, 0x1 = SINGLETHREADED, 0x8 = PREVENT_INTERNAL_THREADING_OPTIMIZATIONS
        const DeviceCreationFlags hwFlags = DeviceCreationFlags.BgraSupport | (DeviceCreationFlags)0x9;
        var hr = D3D11.D3D11CreateDevice(null, DriverType.Hardware, hwFlags,
            [Vortice.Direct3D.FeatureLevel.Level_11_0, Vortice.Direct3D.FeatureLevel.Level_10_0], out var dev);
        if (hr.Failure || dev == null)
            D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport | (DeviceCreationFlags)0x1,
                [Vortice.Direct3D.FeatureLevel.Level_11_0], out dev).CheckError();

        _dev = dev!;
        using var dxgiDev = _dev.QueryInterface<IDXGIDevice1>();
        dxgiDev.MaximumFrameLatency = 1;
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();

        FluxCord.W.RECT rc;
        FluxCord.W.GetClientRect(_hwnd, &rc);
        PxW = Math.Max(1, rc.R - rc.L);
        PxH = Math.Max(1, rc.B - rc.T);

        var desc = new SwapChainDescription1
        {
            Width = (uint)PxW,
            Height = (uint)PxH,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.None,
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = Vortice.DXGI.AlphaMode.Ignore,
        };
        _swap = factory.CreateSwapChainForHwnd(_dev, _hwnd, desc);
        factory.MakeWindowAssociation(_hwnd, WindowAssociationFlags.IgnoreAll);

        _d2dDev = _d2dFactory.CreateDevice(dxgiDev);
        DC = _d2dDev.CreateDeviceContext(DeviceContextOptions.None);
        DC.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        _brush = DC.CreateSolidColorBrush(new Color4(1, 1, 1, 1));
        CreateTarget();
    }

    public static void RefreshDpi()
    {
        if (_swap == null || DC == null) return;
        if (_inBeginDraw) { _deferredRefreshDpi = true; return; }
        CreateTarget();
    }

    private static void CreateTarget()
    {
        _stageCacheValid = false;
        _stageCacheBmp?.Dispose();
        _stageCacheBmp = null;
        _target?.Dispose();
        var dpi = FluxCord.W.GetDpiForWindow(_hwnd);
        if (dpi == 0) dpi = 96;
        Scale = (dpi / 96f) * Math.Clamp(SettingsStore.Current.UiScale, 0.8f, 1.5f);
        using var surface = _swap.GetBuffer<IDXGISurface>(0);
        var props = new BitmapProperties1(
            new PixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied),
            96f * Scale, 96f * Scale,
            BitmapOptions.Target | BitmapOptions.CannotDraw);
        _target = DC.CreateBitmapFromDxgiSurface(surface, props);
        DC.Target = _target;
        DC.SetDpi(96f * Scale, 96f * Scale);
    }

    public static void Resize(int w, int h)
    {
        if (w <= 0 || h <= 0 || _swap == null || DC == null) return;
        if (_inBeginDraw)
        {
            _deferredResizeW = w;
            _deferredResizeH = h;
            return;
        }
        PxW = w;
        PxH = h;
        DC.Target = null;
        _target?.Dispose();
        _target = null;
        var rhr = _swap.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
        if (rhr.Failure)
        {
            RecoverDevice();
            return;
        }
        CreateTarget();
    }

    public static void BeginDraw(uint clearArgb)
    {
        _clipStack.Clear();
        _nativeClipDepth = 0;
        _inBeginDraw = true;
        DC.BeginDraw();
        DC.Clear(ToColor4(clearArgb));
        Clip = new R(0, 0, W, H);
    }

    public static void UnwindClips()
    {
        if (DC == null) { _nativeClipDepth = 0; _clipStack.Clear(); return; }
        while (_nativeClipDepth > 0)
        {
            try { DC.PopAxisAlignedClip(); } catch { }
            _nativeClipDepth--;
        }
        _clipStack.Clear();
        Clip = new R(0, 0, W, H);
    }

    private static void RecoverDevice()
    {
        try
        {
            DisposeDevice();
            CreateDevice();
        }
        catch (Exception ex)
        {
            SettingsStore.Log("Gfx RecoverDevice failed: " + ex.Message);
        }
    }

    public static void EndDraw()
    {
        if (DC == null || _swap == null) { _inBeginDraw = false; return; }
        UnwindClips();
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var hr = DC.EndDraw();
        _inBeginDraw = false;
        LastFlushMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (hr.Success)
        {
            var phr = _swap.Present(IsLiveResizing ? 0u : 1u, PresentFlags.None);
            if (phr.Code == unchecked((int)0x887A0005) || phr.Code == unchecked((int)0x887A0007)) // DXGI_ERROR_DEVICE_REMOVED / RESET
            {
                RecoverDevice();
            }
        }
        else
        {
            // Recover cleanly on ANY D2D EndDraw failure (D2DERR_RECREATE_TARGET, D2DERR_WRONG_STATE, etc.)
            SettingsStore.Log($"Gfx EndDraw hr=0x{hr.Code:X8} -> recreating device");
            RecoverDevice();
        }
        if (_deferredResizeW > 0 && _deferredResizeH > 0)
        {
            int rw = _deferredResizeW, rh = _deferredResizeH;
            _deferredResizeW = _deferredResizeH = 0;
            _deferredRefreshDpi = false;
            Resize(rw, rh);
        }
        else if (_deferredRefreshDpi)
        {
            _deferredRefreshDpi = false;
            RefreshDpi();
        }
        if (_layouts.Count > 192)
        {
            foreach (var v in _layouts.Values) v.Layout.Dispose();
            _layouts.Clear();
        }
    }

    public static void InvalidateStageCache() => _stageCacheValid = false;

    /// <summary>
    /// Renders `drawAction` into a VRAM offscreen bitmap once and blits it in 0.01ms on subsequent frames
    /// whenever the mouse is outside `r` and chat state hasn't changed (e.g. while voice rings animate in sidebar!).
    /// </summary>
    public static bool DrawCachedStage(
        R r,
        (string Cid, long Rev, int ScrollQ, int W, int H, uint Bg, bool Mem, bool Search, string Sq, string Edit, string Reply) key,
        bool canUseCache,
        Action drawAction)
    {
        if (!canUseCache || DC == null || _target == null || r.W < 64 || r.H < 64)
        {
            _stageCacheValid = false;
            drawAction();
            return false;
        }

        int pw = Math.Max(64, (int)MathF.Round(r.W * Scale));
        int ph = Math.Max(64, (int)MathF.Round(r.H * Scale));
        key.W = pw;
        key.H = ph;

        if (_stageCacheValid && _stageCacheBmp != null && _stageCacheKey == key)
        {
            DC.DrawBitmap(_stageCacheBmp, new System.Drawing.RectangleF(r.X, r.Y, r.W, r.H), 1f, Vortice.Direct2D1.BitmapInterpolationMode.NearestNeighbor, null);
            return true;
        }

        try
        {
            if (_stageCacheBmp == null || _stageCacheBmp.PixelSize.Width != pw || _stageCacheBmp.PixelSize.Height != ph)
            {
                _stageCacheBmp?.Dispose();
                var props = new BitmapProperties1(
                    new PixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied),
                    96f * Scale, 96f * Scale,
                    BitmapOptions.Target);
                _stageCacheBmp = DC.CreateBitmap(new SizeI(pw, ph), nint.Zero, 0, props);
            }

            UnwindClips();
            DC.Target = _stageCacheBmp;
            DC.Transform = Matrix3x2.CreateTranslation(-r.X, -r.Y);
            Clip = new R(r.X, r.Y, r.W, r.H);
            try
            {
                drawAction();
            }
            finally
            {
                UnwindClips();
                DC.Transform = Matrix3x2.Identity;
                DC.Target = _target;
                Clip = new R(0, 0, W, H);
            }

            _stageCacheKey = key;
            _stageCacheValid = true;
            DC.DrawBitmap(_stageCacheBmp, new System.Drawing.RectangleF(r.X, r.Y, r.W, r.H), 1f, Vortice.Direct2D1.BitmapInterpolationMode.NearestNeighbor, null);
            return true;
        }
        catch
        {
            _stageCacheValid = false;
            DC.Transform = Matrix3x2.Identity;
            if (_target != null) DC.Target = _target;
            drawAction();
            return false;
        }
    }

    public static void ShrinkForSleep()
    {
        if (_inBeginDraw || _swap == null || DC == null) return;
        try
        {
            _stageCacheValid = false;
            _stageCacheBmp?.Dispose();
            _stageCacheBmp = null;
            DC.Target = null;
            _target?.Dispose();
            _target = null;
            _swap.ResizeBuffers(2, 16, 16, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
            CreateTarget();
        }
        catch { }
    }

    public static void RestoreFromSleep()
    {
        if (_hwnd == 0 || _swap == null || DC == null) return;
        FluxCord.W.RECT rc;
        if (FluxCord.W.GetClientRect(_hwnd, &rc))
        {
            int rw = Math.Max(1, rc.R - rc.L);
            int rh = Math.Max(1, rc.B - rc.T);
            if (rw != PxW || rh != PxH || (_target != null && _target.PixelSize.Width <= 16))
                Resize(rw, rh);
        }
    }

    public static void TrimMemory(bool aggressive)
    {
        if (_inBeginDraw) return;
        try
        {
            _stageCacheValid = false;
            if (aggressive && _stageCacheBmp != null)
            {
                _stageCacheBmp.Dispose();
                _stageCacheBmp = null;
            }
            if (aggressive || _layouts.Count > 64)
            {
                foreach (var v in _layouts.Values) { try { v.Layout.Dispose(); } catch { } }
                _layouts.Clear();
            }
            if (aggressive || _mdCache.Count > 64)
            {
                foreach (var v in _mdCache.Values) { try { v.Layout.Dispose(); } catch { } }
                _mdCache.Clear();
            }
            ImageCache.TrimIdle(aggressive);
            if (_dev != null)
            {
                _dev.ImmediateContext?.Flush();
                using var d3 = _dev.QueryInterfaceOrNull<IDXGIDevice3>();
                d3?.Trim();
            }
        }
        catch { }
    }

    public static void PushClip(R r)
    {
        _clipStack.Push(Clip);
        DC.PushAxisAlignedClip(new Rect(r.X, r.Y, r.W, r.H), AntialiasMode.Aliased);
        _nativeClipDepth++;
        // Intersect logical hit-test clip with parent clip so nested clips never leak hover/clicks outside scroll panes!
        float x1 = MathF.Max(Clip.X, r.X);
        float y1 = MathF.Max(Clip.Y, r.Y);
        float x2 = MathF.Min(Clip.Right, r.Right);
        float y2 = MathF.Min(Clip.Bottom, r.Bottom);
        Clip = new R(x1, y1, MathF.Max(0, x2 - x1), MathF.Max(0, y2 - y1));
    }

    public static void PopClip()
    {
        if (_nativeClipDepth > 0)
        {
            DC.PopAxisAlignedClip();
            _nativeClipDepth--;
        }
        Clip = _clipStack.Count > 0 ? _clipStack.Pop() : new R(0, 0, W, H);
    }

    private static Color4 ToColor4(uint argb)
        => new(((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f, ((argb >> 24) & 0xFF) / 255f);

    public static void FillRect(R r, uint argb, float radius = 0)
    {
        if (r.W <= 0 || r.H <= 0) return;
        _brush.Color = ToColor4(argb);
        if (radius > 0.5f)
            DC.FillRoundedRectangle(new RoundedRectangle(new System.Drawing.RectangleF(r.X, r.Y, r.W, r.H), radius, radius), _brush);
        else
            DC.FillRectangle(new Rect(r.X, r.Y, r.W, r.H), _brush);
    }

    public static void StrokeRect(R r, uint argb, float stroke = 1f, float radius = 0)
    {
        if (r.W <= 0 || r.H <= 0) return;
        _brush.Color = ToColor4(argb);
        if (radius > 0.5f)
            DC.DrawRoundedRectangle(new RoundedRectangle(new System.Drawing.RectangleF(r.X, r.Y, r.W, r.H), radius, radius), _brush, stroke);
        else
            DC.DrawRectangle(new Rect(r.X, r.Y, r.W, r.H), _brush, stroke);
    }

    public static uint Fade(uint argb, float alpha)
    {
        uint a = (uint)Math.Clamp((int)(((argb >> 24) & 0xFF) * Math.Clamp(alpha, 0f, 1f)), 0, 255);
        return (a << 24) | (argb & 0x00FFFFFF);
    }

    public static void FillCircle(float cx, float cy, float rad, uint argb)
    {
        _brush.Color = ToColor4(argb);
        DC.FillEllipse(new Ellipse(new Vector2(cx, cy), rad, rad), _brush);
    }

    public static void StrokeCircle(float cx, float cy, float rad, uint argb, float stroke = 1.5f)
    {
        if (rad <= 0.1f || stroke <= 0.1f) return;
        _brush.Color = ToColor4(argb);
        DC.DrawEllipse(new Ellipse(new Vector2(cx, cy), rad, rad), _brush, stroke);
    }

    private static IDWriteTextFormat GetFormat(float size, int weight, int align, bool wrap)
    {
        var key = (size, weight, align, wrap);
        if (_formats.TryGetValue(key, out var f)) return f;
        var fw = weight >= 700 ? FontWeight.Bold : (weight >= 600 ? FontWeight.SemiBold : FontWeight.Normal);
        f = _dw.CreateTextFormat("Segoe UI", null, fw, FontStyle.Normal, FontStretch.Normal, size, "ru-RU");
        f.TextAlignment = align switch
        {
            1 => TextAlignment.Center,
            2 => TextAlignment.Trailing,
            _ => TextAlignment.Leading
        };
        f.ParagraphAlignment = ParagraphAlignment.Near;
        f.WordWrapping = wrap ? WordWrapping.Wrap : WordWrapping.NoWrap;
        _formats[key] = f;
        return f;
    }

    public static (float W, float H) MeasureText(string text, float size, int weight, float maxW)
    {
        if (string.IsNullOrEmpty(text)) return (0, size * 1.3f);
        var qW = MathF.Ceiling(maxW / 4f) * 4f;
        var key = (text, size, weight, qW);
        if (_layouts.TryGetValue(key, out var cached)) return (cached.W, cached.H);

        var fmt = GetFormat(size, weight, 0, wrap: true);
        var layout = _dw.CreateTextLayout(text, fmt, MathF.Max(16f, qW), 4096f);
        var m = layout.Metrics;
        _layouts[key] = (layout, m.Width, m.Height);
        return (m.Width, m.Height);
    }

    public static void DrawText(string text, R r, float size, uint argb, int weight = 400, int align = 0, bool wrap = false)
    {
        if (string.IsNullOrEmpty(text) || r.W <= 1 || r.H <= 1) return;
        _brush.Color = ToColor4(argb);
        if (!wrap && align == 0)
        {
            var fmt = GetFormat(size, weight, 0, wrap: false);
            DC.DrawText(text, fmt, new Rect(r.X, r.Y, r.W, r.H), _brush, DrawTextOptions.Clip | DrawTextOptions.EnableColorFont);
            return;
        }
        if (wrap && align == 0)
        {
            var qW = MathF.Ceiling(r.W / 4f) * 4f;
            var key = (text, size, weight, qW);
            if (!_layouts.TryGetValue(key, out var cached))
            {
                var fmt = GetFormat(size, weight, 0, wrap: true);
                var layout = _dw.CreateTextLayout(text, fmt, MathF.Max(16f, qW), 4096f);
                var m = layout.Metrics;
                cached = (layout, m.Width, m.Height);
                _layouts[key] = cached;
            }
            bool needClip = cached.H > r.H + 1f;
            if (needClip) PushClip(r);
            DC.DrawTextLayout(new Vector2(r.X, r.Y), cached.Layout, _brush, DrawTextOptions.Clip | DrawTextOptions.EnableColorFont);
            if (needClip) PopClip();
            return;
        }

        var f2 = GetFormat(size, weight, align, wrap);
        DC.DrawText(text, f2, new Rect(r.X, r.Y, r.W, r.H), _brush, DrawTextOptions.Clip | DrawTextOptions.EnableColorFont);
    }

    public readonly record struct MdSpan(int Start, int Length, byte Kind, string Meta); // 1=Bold, 2=Italic, 3=Strike, 4=Code, 5=Spoiler, 6=Link, 7=Mention

    private sealed class MdLayoutCache
    {
        public IDWriteTextLayout Layout = null!;
        public List<MdSpan> Spans = [];
        public float W, H;
    }

    private static readonly Dictionary<(string Raw, float Size, float MaxW), MdLayoutCache> _mdCache = new();

    private static (string Plain, List<MdSpan> Spans) ParseInlineMarkdown(string raw)
    {
        var sb = new System.Text.StringBuilder(raw.Length);
        var spans = new List<MdSpan>();
        int i = 0, n = raw.Length;

        while (i < n)
        {
            // [label](https://...)
            if (raw[i] == '[')
            {
                int closeBr = raw.IndexOf("](", i + 1, StringComparison.Ordinal);
                if (closeBr > i + 1)
                {
                    int closePar = raw.IndexOf(')', closeBr + 2);
                    if (closePar > closeBr + 2)
                    {
                        string lbl = raw[(i + 1)..closeBr];
                        string url = raw[(closeBr + 2)..closePar].Trim();
                        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            int st = sb.Length;
                            sb.Append(lbl);
                            spans.Add(new MdSpan(st, lbl.Length, 6, url));
                            i = closePar + 1;
                            continue;
                        }
                    }
                }
            }
            // Bare http:// or https://
            if ((raw[i] == 'h' || raw[i] == 'H') &&
                (raw.AsSpan(i).StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                 raw.AsSpan(i).StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            {
                int j = i;
                while (j < n && !char.IsWhiteSpace(raw[j]) && raw[j] != '<' && raw[j] != '>' && raw[j] != '"') j++;
                while (j > i && (raw[j - 1] is '.' or ',' or ')' or ']' or '!' or '?' or ';')) j--;
                string url = raw[i..j];
                int st = sb.Length;
                sb.Append(url);
                spans.Add(new MdSpan(st, url.Length, 6, url));
                i = j;
                continue;
            }
            // ||spoiler||
            if (i + 3 < n && raw[i] == '|' && raw[i + 1] == '|')
            {
                int end = raw.IndexOf("||", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    string inner = raw[(i + 2)..end];
                    int st = sb.Length;
                    sb.Append(inner);
                    spans.Add(new MdSpan(st, inner.Length, 5, $"{i}:{end}"));
                    i = end + 2;
                    continue;
                }
            }
            // **bold**
            if (i + 3 < n && raw[i] == '*' && raw[i + 1] == '*')
            {
                int end = raw.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    string inner = raw[(i + 2)..end];
                    int st = sb.Length;
                    sb.Append(inner);
                    spans.Add(new MdSpan(st, inner.Length, 1, ""));
                    i = end + 2;
                    continue;
                }
            }
            // ~~strike~~
            if (i + 3 < n && raw[i] == '~' && raw[i + 1] == '~')
            {
                int end = raw.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    string inner = raw[(i + 2)..end];
                    int st = sb.Length;
                    sb.Append(inner);
                    spans.Add(new MdSpan(st, inner.Length, 3, ""));
                    i = end + 2;
                    continue;
                }
            }
            // `inline code`
            if (raw[i] == '`')
            {
                int end = raw.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    string inner = raw[(i + 1)..end];
                    int st = sb.Length;
                    sb.Append(inner);
                    spans.Add(new MdSpan(st, inner.Length, 4, ""));
                    i = end + 1;
                    continue;
                }
            }
            // *italic*
            if (raw[i] == '*' && (i + 1 < n && raw[i + 1] != '*' && !char.IsWhiteSpace(raw[i + 1])))
            {
                int end = raw.IndexOf('*', i + 1);
                if (end > i + 1 && !char.IsWhiteSpace(raw[end - 1]))
                {
                    string inner = raw[(i + 1)..end];
                    int st = sb.Length;
                    sb.Append(inner);
                    spans.Add(new MdSpan(st, inner.Length, 2, ""));
                    i = end + 1;
                    continue;
                }
            }
            // @mention (e.g. @So2K, @everyone)
            if (raw[i] == '@' && (i == 0 || char.IsWhiteSpace(raw[i - 1])) && i + 1 < n && !char.IsWhiteSpace(raw[i + 1]))
            {
                int j = i + 1;
                while (j < n && !char.IsWhiteSpace(raw[j]) && raw[j] != ',' && raw[j] != ':' && raw[j] != '!') j++;
                if (j > i + 1)
                {
                    string mtxt = raw[i..j];
                    int st = sb.Length;
                    sb.Append(mtxt);
                    spans.Add(new MdSpan(st, mtxt.Length, 7, mtxt));
                    i = j;
                    continue;
                }
            }
            sb.Append(raw[i++]);
        }
        return (sb.ToString(), spans);
    }

    private static MdLayoutCache GetOrBuildMarkdown(string raw, float size, float maxW)
    {
        float qW = MathF.Ceiling(MathF.Max(32f, maxW) / 4f) * 4f;
        var key = (raw, size, qW);
        if (_mdCache.TryGetValue(key, out var cached)) return cached;

        if (_mdCache.Count > 192)
        {
            foreach (var v in _mdCache.Values) { try { v.Layout.Dispose(); } catch { } }
            _mdCache.Clear();
        }

        var (plain, spans) = ParseInlineMarkdown(raw);
        var fmt = GetFormat(size, 400, 0, wrap: true);
        var layout = _dw.CreateTextLayout(plain, fmt, qW, 4096f);
        foreach (var sp in spans)
        {
            if (sp.Length <= 0) continue;
            var tr = new TextRange((uint)sp.Start, (uint)sp.Length);
            switch (sp.Kind)
            {
                case 1: layout.SetFontWeight(FontWeight.Bold, tr); break;
                case 2: layout.SetFontStyle(FontStyle.Italic, tr); break;
                case 3: layout.SetStrikethrough(true, tr); break;
                case 4: layout.SetFontFamilyName("Consolas", tr); layout.SetFontSize(size * 0.92f, tr); break;
                case 6: layout.SetUnderline(true, tr); break;
                case 7: layout.SetFontWeight(FontWeight.SemiBold, tr); break;
            }
        }
        var m = layout.Metrics;
        cached = new MdLayoutCache { Layout = layout, Spans = spans, W = m.Width, H = m.Height };
        _mdCache[key] = cached;
        return cached;
    }

    public static (float W, float H) MeasureMarkdownText(string raw, float size, float maxW)
    {
        if (string.IsNullOrEmpty(raw)) return (0, size * 1.3f);
        var c = GetOrBuildMarkdown(raw, size, maxW);
        return (c.W, c.H);
    }

    public static void DrawMarkdownText(string raw, R r, float size, uint defaultColor, string msgId, HashSet<string> revealedSpoilers, out string? clickedUrl, out string? toggledSpoiler)
    {
        clickedUrl = null;
        toggledSpoiler = null;
        if (string.IsNullOrEmpty(raw) || r.W <= 1 || r.H <= 1) return;

        var c = GetOrBuildMarkdown(raw, size, r.W);
        // 1. Background pills for inline code, mentions, and hover highlights for links
        foreach (var sp in c.Spans)
        {
            if (sp.Kind is not (4 or 6 or 7)) continue;
            try
            {
                var metrics = c.Layout.HitTestTextRange((uint)sp.Start, (uint)sp.Length, r.X, r.Y);
                foreach (var hm in metrics)
                {
                    var br = new R(hm.Left - 2f, hm.Top, hm.Width + 4f, hm.Height);
                    if (sp.Kind == 4) FillRect(br, 0xFF1A1D28, 4f);
                    else if (sp.Kind == 7) FillRect(br, 0x335865F2, 4f);
                    else if (sp.Kind == 6)
                    {
                        if (UI.Hover(br)) FillRect(br, 0x2238BDF8, 4f);
                        if (UI.Click(UI.Id("mdlnk_" + msgId, sp.Start), br)) clickedUrl = sp.Meta;
                    }
                }
            }
            catch { }
        }

        // 2. Draw formatted DirectWrite layout
        _brush.Color = ToColor4(defaultColor);
        bool needClip = c.H > r.H + 1f;
        if (needClip) PushClip(r);
        DC.DrawTextLayout(new Vector2(r.X, r.Y), c.Layout, _brush, DrawTextOptions.Clip | DrawTextOptions.EnableColorFont);

        // 3. Draw cyan/mention colored overlay accents + interactive spoiler masks on top
        foreach (var sp in c.Spans)
        {
            if (sp.Kind != 5 && sp.Kind != 6) continue;
            try
            {
                var metrics = c.Layout.HitTestTextRange((uint)sp.Start, (uint)sp.Length, r.X, r.Y);
                if (sp.Kind == 6)
                {
                    // Subtle cyan underline glow for links
                    foreach (var hm in metrics)
                        FillRect(new R(hm.Left, hm.Top + hm.Height - 1.5f, hm.Width, 1.2f), Th.Cyan);
                }
                else if (sp.Kind == 5)
                {
                    string spKey = msgId + ":" + sp.Meta;
                    bool revealed = revealedSpoilers.Contains(spKey);
                    foreach (var hm in metrics)
                    {
                        var sr = new R(hm.Left - 2f, hm.Top, hm.Width + 4f, hm.Height);
                        if (!revealed)
                            FillRect(sr, UI.Hover(sr) ? 0xFF2B2F3D : 0xFF1B1E28, 4f);
                        else
                            FillRect(sr, 0x22FFFFFF, 4f);
                        if (UI.Click(UI.Id("mdsp_" + spKey), sr)) toggledSpoiler = spKey;
                    }
                }
            }
            catch { }
        }
        if (needClip) PopClip();
    }

    public static void DrawBitmap(ID2D1Bitmap1 bmp, R dst)
    {
        DC.DrawBitmap(bmp, new System.Drawing.RectangleF(dst.X, dst.Y, dst.W, dst.H), 1f, Vortice.Direct2D1.BitmapInterpolationMode.Linear, null);
    }

    public static void DrawIcon(string lucideGlyph, string fallback, R r, float size, uint argb)
    {
        _brush.Color = ToColor4(argb);
        if (_lucideFonts != null)
        {
            if (!_iconFormats.TryGetValue(size, out var fmt))
            {
                fmt = _dw.CreateTextFormat("lucide", _lucideFonts, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, size, "en-US");
                fmt.TextAlignment = TextAlignment.Center;
                fmt.ParagraphAlignment = ParagraphAlignment.Center;
                _iconFormats[size] = fmt;
            }
            DC.DrawText(lucideGlyph, fmt, new Rect(r.X, r.Y, r.W, r.H), _brush);
        }
        else
        {
            DrawText(fallback, r, size * 0.9f, argb, 600, 1);
        }
    }

    public static void DisposeDevice()
    {
        Shell.ClearShareBitmaps();
        ImageCache.ClearGpu();
        _nativeClipDepth = 0;
        _clipStack.Clear();
        foreach (var f in _iconFormats.Values) { try { f.Dispose(); } catch { } }
        _iconFormats.Clear();
        foreach (var v in _layouts.Values) { try { v.Layout.Dispose(); } catch { } }
        _layouts.Clear();
        foreach (var v in _mdCache.Values) { try { v.Layout.Dispose(); } catch { } }
        _mdCache.Clear();
        foreach (var f in _formats.Values) { try { f.Dispose(); } catch { } }
        _formats.Clear();
        _stageCacheValid = false;
        try { _stageCacheBmp?.Dispose(); } catch { }
        _stageCacheBmp = null;
        try { if (DC != null) DC.Target = null; } catch { }
        try { _brush?.Dispose(); } catch { }
        try { _target?.Dispose(); } catch { }
        try { DC?.Dispose(); } catch { }
        try { _d2dDev?.Dispose(); } catch { }
        try { _swap?.Dispose(); } catch { }
        try { _dev?.Dispose(); } catch { }
        _brush = null!;
        _target = null;
        DC = null!;
        _d2dDev = null!;
        _swap = null!;
        _dev = null!;
    }
}
