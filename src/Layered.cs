using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using static EmuWarden.Native;

namespace EmuWarden;

/// <summary>点不中、不抢焦点、不进任务栏的逐像素透明窗口（按钮窗口可点击且不抢焦点）。</summary>
sealed class LayeredWindow : NativeWindow, IDisposable
{
    IntPtr _memDC, _bmp, _oldBmp, _bits;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int X { get; private set; } = int.MinValue;
    public int Y { get; private set; } = int.MinValue;
    public bool Visible { get; private set; }
    byte _alpha = 255;

    public Action Clicked;
    readonly bool _clickable;

    public LayeredWindow(bool topmost, bool clickable = false)
    {
        _clickable = clickable;
        CreateHandle(new CreateParams
        {
            Caption = "EmuWardenOverlay",
            Style = WS_POPUP,
            ExStyle = WS_EX_LAYERED | (clickable ? 0 : WS_EX_TRANSPARENT) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | (topmost ? WS_EX_TOPMOST : 0),
            X = 0, Y = 0, Width = 1, Height = 1,
        });
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3, WM_NCHITTEST = 0x84, HTTRANSPARENT = -1;
        if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
        if (m.Msg == WM_NCHITTEST) { m.Result = (IntPtr)(_clickable ? 1 /*HTCLIENT*/ : HTTRANSPARENT); return; }
        if (_clickable && m.Msg == 0x0020) { Cursor.Current = Cursors.Hand; m.Result = (IntPtr)1; return; }
        if (_clickable && m.Msg == 0x0202) { Clicked?.Invoke(); return; }
        base.WndProc(ref m);
    }

    public unsafe void Paint(int x, int y, int w, int h, Action<IntPtr, Graphics> draw)
    {
        w = Math.Max(1, w);
        h = Math.Max(1, h);
        if (w != Width || h != Height || _memDC == IntPtr.Zero)
        {
            FreeBitmap();
            var bi = new BITMAPINFOHEADER
            {
                biSize = System.Runtime.InteropServices.Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32,
            };
            IntPtr screen = GetDC(IntPtr.Zero);
            _memDC = CreateCompatibleDC(screen);
            _bmp = CreateDIBSection(screen, ref bi, 0, out _bits, IntPtr.Zero, 0);
            ReleaseDC(IntPtr.Zero, screen);
            _oldBmp = SelectObject(_memDC, _bmp);
            Width = w;
            Height = h;
        }
        new Span<byte>((void*)_bits, w * h * 4).Clear();
        using (var bmp = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, _bits))
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            draw(_bits, g);
        }
        IntPtr scr = GetDC(IntPtr.Zero);
        var pt = new POINT(x, y);
        var size = new SIZE(w, h);
        var src = new POINT(0, 0);
        var blend = Blend();
        UpdateLayeredWindow(Handle, scr, ref pt, ref size, _memDC, ref src, 0, ref blend, ULW_ALPHA);
        ReleaseDC(IntPtr.Zero, scr);
        X = x;
        Y = y;
    }

    BLENDFUNCTION Blend() => new() { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = _alpha, AlphaFormat = 1 };

    public void SetAlpha(byte a)
    {
        if (a == _alpha) return;
        _alpha = a;
        var blend = Blend();
        UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, ref blend, ULW_ALPHA);
    }

    public void Place(int x, int y, IntPtr? insertAfter)
    {
        uint flags = SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
        bool move = x != X || y != Y;
        if (!move && insertAfter == null && Visible) return;
        if (insertAfter == null) flags |= SWP_NOZORDER;
        if (!Visible) flags |= 0x40;
        SetWindowPos(Handle, insertAfter ?? IntPtr.Zero, x, y, 0, 0, flags);
        X = x;
        Y = y;
        Visible = true;
    }

    public void Hide()
    {
        if (!Visible) return;
        ShowWindow(Handle, SW_HIDE);
        Visible = false;
    }

    void FreeBitmap()
    {
        if (_memDC != IntPtr.Zero)
        {
            SelectObject(_memDC, _oldBmp);
            DeleteObject(_bmp);
            DeleteDC(_memDC);
            _memDC = _bmp = _bits = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        Hide();
        FreeBitmap();
        DestroyHandle();
    }
}

/// <summary>绘制光圈、实时状态药丸与极简交互胶囊按钮。</summary>
static class Painter
{
    public static unsafe void Ring(IntPtr bits, int W, int H, float l, float t, float r, float b,
        float radius, float glow, float line, float innerGlow, Color c, bool outer, bool inner, float dim = 1f)
    {
        uint* px = (uint*)bits;
        float cx = (l + r) / 2, cy = (t + b) / 2, hw = (r - l) / 2, hh = (b - t) / 2;
        radius = Math.Min(radius, Math.Min(hw, hh));
        float band = inner ? line + innerGlow + 1 : 1;
        float lr = c.R + (255 - c.R) * 0.45f, lg = c.G + (255 - c.G) * 0.45f, lb = c.B + (255 - c.B) * 0.45f;
        int skipStart = (int)(l + band + radius) + 1, skipEnd = (int)(r - band - radius) - 1;
        for (int y = 0; y < H; y++)
        {
            float py = y + 0.5f;
            float qy = Math.Abs(py - cy) - (hh - radius);
            bool deep = py > t + band + radius && py < b - band - radius;
            int x = 0;
            while (x < W)
            {
                if (deep && x >= skipStart && x < skipEnd) { x = skipEnd; continue; }
                float pxx = x + 0.5f;
                float qx = Math.Abs(pxx - cx) - (hw - radius);
                float ox = Math.Max(qx, 0), oy = Math.Max(qy, 0);
                float d = MathF.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - radius;

                float la = 0, ga = 0;
                if (d >= 0)
                {
                    if (outer)
                    {
                        la = Math.Clamp(line - d, 0, 1) * Math.Clamp(d + 1, 0, 1);
                        float e = d - line * 0.5f;
                        if (e < glow) { float k = 1 - Math.Max(e, 0) / glow; ga = 0.85f * k * k * k; }
                    }
                }
                else if (inner)
                {
                    float dep = -d;
                    la = Math.Clamp(line - dep, 0, 1);
                    float e = dep - line * 0.5f;
                    if (e < innerGlow) { float k = 1 - Math.Max(e, 0) / innerGlow; ga = 0.55f * k * k; }
                }
                if (la > 0 || ga > 0)
                {
                    float a = la + ga * (1 - la);
                    float rr = lr * la + c.R * ga * (1 - la);
                    float gg = lg * la + c.G * ga * (1 - la);
                    float bb = lb * la + c.B * ga * (1 - la);
                    a *= dim; rr *= dim; gg *= dim; bb *= dim;
                    px[y * W + x] = ((uint)(a * 255) << 24) | ((uint)rr << 16) | ((uint)gg << 8) | (uint)bb;
                }
                x++;
            }
        }
    }

    public static GraphicsPath Pill(RectangleF r, float? diameter = null)
    {
        float d = diameter ?? r.Height;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.CloseFigure();
        return p;
    }

    public static Color TextOn(Color bg) =>
        (bg.R * 0.299 + bg.G * 0.587 + bg.B * 0.114) > 170 ? Color.FromArgb(28, 28, 30) : Color.White;

    static readonly Bitmap Measure1 = new(1, 1);
    static readonly Graphics MeasureG = Graphics.FromImage(Measure1);

    public sealed class Label
    {
        public string Bold, Rest;
        public Color Color;
        public float Scale;
        public Font BoldFont, RestFont;
        public float Pad, H;
        public SizeF BoldSize, RestSize;
        public float FullWidth => Pad * 2 + 10 * Scale + BoldSize.Width + RestSize.Width;
    }

    public static Label MakeLabel(string bold, string rest, Color color, float scale)
    {
        var lb = new Label
        {
            Bold = bold ?? "", Rest = rest ?? "", Color = color, Scale = scale,
            BoldFont = new Font("Microsoft YaHei UI", 13.5f * scale, FontStyle.Bold, GraphicsUnit.Pixel),
            RestFont = new Font("Microsoft YaHei UI", 12.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel),
            Pad = 12f * scale, H = 28 * scale,
        };
        using var sf = StringFormat.GenericTypographic;
        lb.BoldSize = MeasureG.MeasureString(lb.Bold, lb.BoldFont, 4000, sf);
        lb.RestSize = lb.Rest.Length == 0 ? SizeF.Empty : MeasureG.MeasureString(" " + lb.Rest, lb.RestFont, 4000, sf);
        return lb;
    }

    public static void DrawLabel(Graphics g, Label lb, float x, float y, float w)
    {
        var rect = new RectangleF(x, y, w, lb.H);
        using (var path = Pill(rect, 28 * lb.Scale))
        {
            using var fill = new SolidBrush(Color.FromArgb(238, lb.Color));
            g.FillPath(fill, path);
            using var pen = new Pen(Color.FromArgb(95, 255, 255, 255), Math.Max(1f, lb.Scale));
            g.DrawPath(pen, path);
        }
        var fg = TextOn(lb.Color);
        using var brush = new SolidBrush(fg);
        using var dim = new SolidBrush(Color.FromArgb(230, fg));
        using var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
            LineAlignment = StringAlignment.Center,
        };
        float tx = x + lb.Pad;
        float avail = w - lb.Pad * 2;
        float line = 28 * lb.Scale;
        float bw = Math.Min(lb.BoldSize.Width + 3 * lb.Scale, avail);
        g.DrawString(lb.Bold, lb.BoldFont, brush, new RectangleF(tx, y, bw, line), sf);
        float restW = avail - bw;
        if (lb.Rest.Length > 0 && restW > 18 * lb.Scale)
            g.DrawString(" " + lb.Rest, lb.RestFont, dim, new RectangleF(tx + bw, y + 0.5f * lb.Scale, restW, line), sf);
    }

    public static Size MeasurePillButton(string text, float scale)
    {
        using var font = new Font("Microsoft YaHei UI", 12.5f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        var sz = MeasureG.MeasureString(text, font, 1000, StringFormat.GenericTypographic);
        return new Size((int)Math.Ceiling(sz.Width + 20 * scale) + 2, (int)Math.Ceiling(28f * scale) + 2);
    }

    public static void DrawPillButton(Graphics g, string text, Color bg, Color fg, int w, int h, float scale)
    {
        var rect = new RectangleF(1, 1, w - 2, h - 2);
        using (var path = Pill(rect))
        {
            using var fill = new SolidBrush(Color.FromArgb(242, bg));
            g.FillPath(fill, path);
            using var pen = new Pen(Color.FromArgb(140, 255, 255, 255), Math.Max(1f, scale));
            g.DrawPath(pen, path);
        }
        using var font = new Font("Microsoft YaHei UI", 12.5f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(fg);
        var sf = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        g.DrawString(text, font, brush, rect, sf);
    }
}
