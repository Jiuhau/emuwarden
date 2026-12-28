using System.Drawing.Drawing2D;

namespace EmuWarden;

internal enum BarIcon { Monitor, Hand, Play, Check, Close, Ask, Update, Timer, Idle }

internal readonly record struct BarButton(
    string Id,
    string Text,
    BarIcon Icon,
    Color Accent,
    Color TextColor,
    Color Border,
    Color BgTop,
    Color BgBottom)
{
    public static BarButton HoldHuman() => new(
        "hold_human", "持续接管", BarIcon.Hand,
        Color.FromArgb(45, 212, 191),
        Color.FromArgb(204, 251, 241),
        Color.FromArgb(30, 124, 118),
        Color.FromArgb(27, 40, 51),
        Color.FromArgb(18, 28, 37));

    public static BarButton ReleaseHuman() => new(
        "release_human", "还给 AI", BarIcon.Play,
        Color.FromArgb(74, 222, 128),
        Color.FromArgb(220, 252, 231),
        Color.FromArgb(34, 133, 75),
        Color.FromArgb(24, 42, 36),
        Color.FromArgb(17, 30, 26));

    public static BarButton CancelClose() => new(
        "cancel_close", "取消关机", BarIcon.Close,
        Color.FromArgb(251, 113, 133),
        Color.FromArgb(255, 228, 230),
        Color.FromArgb(158, 53, 56),
        Color.FromArgb(46, 29, 33),
        Color.FromArgb(32, 20, 23));

    public static BarButton ConsentYes() => new(
        "consent_yes", "同意", BarIcon.Check,
        Color.FromArgb(74, 222, 128),
        Color.FromArgb(220, 252, 231),
        Color.FromArgb(34, 133, 75),
        Color.FromArgb(24, 42, 36),
        Color.FromArgb(17, 30, 26));

    public static BarButton ConsentNo() => new(
        "consent_no", "拒绝", BarIcon.Close,
        Color.FromArgb(148, 163, 184),
        Color.FromArgb(226, 232, 240),
        Color.FromArgb(71, 85, 105),
        Color.FromArgb(36, 41, 52),
        Color.FromArgb(24, 28, 36));
}

// 统一深色分栏大卡片。信息区与每个图标按钮仍是独立的分层窗口，只有按钮接收点击。
internal sealed record OccupancyBar(
    OperatorInfo Info,
    string State,
    string Action,
    string Detail,
    string Headline = null,
    string Subline = null,
    BarIcon Icon = BarIcon.Monitor,
    Color? Accent = null)
{
    internal readonly record struct Layout(int Width, int Height, int Gap, int ButtonWidth, int ButtonCount, float Scale)
    {
        public int ButtonsTotalWidth => ButtonCount <= 0 ? 0 : ButtonCount * (Gap + ButtonWidth);
        public int PanelWidth => Math.Max(1, Width - ButtonsTotalWidth);
        public bool Stacked => Width / Scale < 640;
        public bool Compact => Width / Scale < 480;
        public bool Dense => Width / Scale < 780;
    }

    internal static Layout Fit(int available, float dpi, int buttonCount = 1)
    {
        buttonCount = Math.Max(1, buttonCount);
        int width = Math.Min(available, (int)(900 * dpi));
        float minUnits = 340f + (buttonCount - 1) * 78f;
        // 处在缩放临界点的竖屏优先保留右栏。极窄或多按钮时保住按钮和文字各自的空间。
        float scale = Math.Min(width / minUnits, Math.Clamp(width / 780f, Math.Max(1, dpi * .88f), dpi));
        float units = width / scale;
        int Px(int n) => (int)Math.Round(n * scale);
        int gap = Math.Max(2, Px(8));
        int btnW = Px(units < 480 ? 70 : units < 780 ? 82 : 100);
        int height = Px(units < 480 ? 108 : units < 640 ? 90 : 70);
        return new(width, height, gap, btnW, buttonCount, scale);
    }

    static readonly Color Text = Color.FromArgb(248, 250, 252);
    static readonly Color Secondary = Color.FromArgb(203, 213, 225);
    static readonly Color Teal = Color.FromArgb(45, 212, 191);
    static readonly Color Cyan = Color.FromArgb(125, 211, 252);

    Color EffectiveAccent => Accent ?? Teal;

    static Color Mix(Color a, Color b, float t) => Color.FromArgb(
        (int)Math.Round(a.R + (b.R - a.R) * t),
        (int)Math.Round(a.G + (b.G - a.G) * t),
        (int)Math.Round(a.B + (b.B - a.B) * t));

    static void Box(Graphics g, RectangleF rect, float radius, Color fill, Color border, Color? bottom = null)
    {
        using var path = Painter.Pill(rect, Math.Min(2 * radius, Math.Min(rect.Width, rect.Height)));
        using Brush brush = bottom.HasValue
            ? new LinearGradientBrush(rect, fill, bottom.Value, 90f) : new SolidBrush(fill);
        using var pen = new Pen(border, 1);
        g.FillPath(brush, path);
        g.DrawPath(pen, path);
    }

    static void Card(Graphics g, float w, float h, Color top, Color bottom, Color border)
    {
        Box(g, new RectangleF(1, 1, w - 2, h - 2), 10, top, border, bottom);
    }

    static Font FontOf(float size, bool bold = false, string family = "Microsoft YaHei UI") =>
        new(family, size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);

    static float Measure(Graphics g, Font font, string value)
    {
        if (string.IsNullOrEmpty(value)) return 0;
        using var format = StringFormat.GenericTypographic;
        return (float)Math.Ceiling(g.MeasureString(value, font, 4096, format).Width) + 3;
    }

    static void Write(Graphics g, string value, Font font, Color color, float x, float centerY,
        float width, StringAlignment align = StringAlignment.Near)
    {
        if (width < 2 || string.IsNullOrEmpty(value)) return;
        using var brush = new SolidBrush(color);
        using var format = StringFormat.GenericTypographic;
        format.FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.FitBlackBox;
        format.Trimming = StringTrimming.EllipsisCharacter;
        format.LineAlignment = StringAlignment.Center;
        format.Alignment = align;
        g.DrawString(value, font, brush, new RectangleF(x, centerY - 12, width, 24), format);
    }

    static void DrawIconGlyph(Graphics g, BarIcon icon, float cx, float cy, Color color)
    {
        using var pen = new Pen(color, 1.5f)
        {
            LineJoin = LineJoin.Round,
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        using var brush = new SolidBrush(color);
        switch (icon)
        {
            case BarIcon.Hand:
            {
                var saved = g.Save();
                g.TranslateTransform(cx - 9.5f, cy - 11f);
                using var hand = new GraphicsPath();
                hand.AddLine(6, 12, 6, 5);
                hand.AddArc(6, 3.5f, 3, 3, 180, 180);
                hand.AddLine(9, 5, 9, 10);
                hand.AddLine(9, 10, 9, 3);
                hand.AddArc(9, 1.5f, 3, 3, 180, 180);
                hand.AddLine(12, 3, 12, 10);
                hand.AddLine(12, 10, 12, 4.5f);
                hand.AddArc(12, 3, 3, 3, 180, 180);
                hand.AddLine(15, 4.5f, 15, 10.5f);
                hand.AddLine(15, 10.5f, 15, 7);
                hand.AddArc(15, 5.5f, 3, 3, 180, 180);
                hand.AddLine(18, 7, 18, 12);
                hand.AddBezier(18, 12, 18, 20, 10, 21, 6, 17);
                hand.AddLine(6, 17, 1.8f, 11.5f);
                hand.AddBezier(1.8f, 11.5f, .6f, 10, 2.8f, 8.5f, 4, 10);
                hand.CloseFigure();
                g.DrawPath(pen, hand);
                g.Restore(saved);
                break;
            }
            case BarIcon.Play:
            {
                PointF[] tri = [new(cx - 4.5f, cy - 6f), new(cx + 6f, cy), new(cx - 4.5f, cy + 6f)];
                g.DrawPolygon(pen, tri);
                break;
            }
            case BarIcon.Check:
            {
                g.DrawLines(pen, [new PointF(cx - 6.5f, cy + 0.5f), new PointF(cx - 1.5f, cy + 5.5f), new PointF(cx + 7f, cy - 5f)]);
                break;
            }
            case BarIcon.Close:
            {
                g.DrawLine(pen, cx - 5.5f, cy - 5.5f, cx + 5.5f, cy + 5.5f);
                g.DrawLine(pen, cx + 5.5f, cy - 5.5f, cx - 5.5f, cy + 5.5f);
                break;
            }
            case BarIcon.Ask:
            {
                g.DrawEllipse(pen, cx - 7, cy - 7, 14, 14);
                using var qFont = FontOf(11f, true, "Segoe UI");
                Write(g, "?", qFont, color, cx - 7, cy, 14, StringAlignment.Center);
                break;
            }
            case BarIcon.Update:
            {
                g.DrawLine(pen, cx, cy - 6.5f, cx, cy + 6.5f);
                g.DrawLines(pen, [new PointF(cx - 5f, cy - 1.5f), new PointF(cx, cy - 6.5f), new PointF(cx + 5f, cy - 1.5f)]);
                break;
            }
            case BarIcon.Timer:
            {
                g.DrawEllipse(pen, cx - 6.5f, cy - 6.5f, 13, 13);
                g.DrawLine(pen, cx, cy, cx, cy - 3.8f);
                g.DrawLine(pen, cx, cy, cx + 3.2f, cy + 1.8f);
                break;
            }
            case BarIcon.Idle:
            {
                using var box = Painter.Pill(new RectangleF(cx - 7, cy - 5, 14, 10), 3);
                g.DrawPath(pen, box);
                g.DrawLine(pen, cx, cy + 5, cx, cy + 8);
                g.DrawLine(pen, cx - 3, cy + 8, cx + 3, cy + 8);
                g.DrawLine(pen, cx - 2.5f, cy, cx + 2.5f, cy);
                break;
            }
            default: // Monitor
            {
                using var box = Painter.Pill(new RectangleF(cx - 7, cy - 5, 14, 10), 3);
                g.DrawPath(pen, box);
                g.DrawLine(pen, cx, cy + 5, cx, cy + 8);
                g.DrawLine(pen, cx - 3, cy + 8, cx + 3, cy + 8);
                g.FillEllipse(brush, cx - 1.5f, cy - 1.5f, 3, 3);
                break;
            }
        }
    }

    // 保留旧签名供既有调用与测试直接复用
    public static void DrawButton(Graphics g, Layout size, string caption) =>
        DrawButton(g, size, BarButton.HoldHuman() with { Text = caption });

    public static void DrawButton(Graphics g, Layout size, BarButton button)
    {
        var saved = g.Save();
        g.ScaleTransform(size.Scale, size.Scale);
        float w = size.ButtonWidth / size.Scale, h = size.Height / size.Scale;
        Card(g, w, h, button.BgTop, button.BgBottom, button.Border);
        bool tight = size.Compact || button.Text.Length >= 4 && w < 74;
        using var font = FontOf(tight ? 11.5f : 13f, true);
        float iconY = h / 2 - (tight ? 11f : 10f);
        float textY = h / 2 + (tight ? 12f : 13f);
        DrawIconGlyph(g, button.Icon, w / 2, iconY, button.Accent);
        Write(g, button.Text, font, button.TextColor, 2, textY, w - 4, StringAlignment.Center);
        g.Restore(saved);
    }

    public void Draw(Graphics g, Layout size)
    {
        var saved = g.Save();
        g.ScaleTransform(size.Scale, size.Scale);
        float w = size.PanelWidth / size.Scale, h = size.Height / size.Scale;
        Card(g, w, h, Color.FromArgb(29, 34, 44), Color.FromArgb(20, 24, 32), Color.FromArgb(62, 69, 80));
        using var small = FontOf(12);
        using var normal = FontOf(size.Dense ? 12 : 13);
        using var badge = FontOf(size.Dense ? 12 : 13, true);
        using var model = FontOf(size.Dense ? 14 : 16, true, "Segoe UI");
        using var tier = FontOf(12, true, "Consolas");
        float left = size.Stacked ? 12 : size.Dense ? 62 : 71;
        float right = size.Stacked ? w - 12 : w - (size.Dense ? 146 : 166);
        float first = size.Stacked ? 20 : 22;
        if (!size.Stacked) DrawBadge(g, size.Dense ? 43 : 48, h);

        if (Info != null)
        {
            DrawPrimary(g, size, left, first, right - left, model, tier, badge);
            DrawRoute(g, normal, left, size.Compact ? 65 : size.Stacked ? 46 : 48, right - left);
        }
        else
        {
            string head = Headline ?? State;
            string sub = Subline ?? "";
            Write(g, head, model, Text, left, first, right - left);
            if (!string.IsNullOrEmpty(sub))
                Write(g, sub, normal, Secondary, left, size.Compact ? 50 : size.Stacked ? 46 : 48, right - left);
        }

        if (size.Stacked)
        {
            float cy = h - 19;
            float detailWidth = string.IsNullOrEmpty(Detail) ? 0 : Math.Min((w - 24) * .45f, Measure(g, small, Detail) + 29);
            string status = State == "占用中" ? Action : string.IsNullOrEmpty(Action) ? State : $"{State} · {Action}";
            DrawStatus(g, small, status, left, cy, Math.Max(0, right - left - detailWidth - (detailWidth > 0 ? 6 : 0)));
            if (detailWidth > 0) DrawDetail(g, small, Detail, right - detailWidth, cy, detailWidth);
        }
        else
        {
            float line = right + 10;
            using var divider = new Pen(Color.FromArgb(48, 54, 64), 1);
            g.DrawLine(divider, line, 12, line, h - 12);
            float end = w - 14, max = end - line - 10;
            string status = Action ?? "";
            if (Measure(g, small, status) + 13 > max)
                status = status.Replace("（", "  ").Replace("）", "").Replace(" 秒前", "秒前").Replace(" 分钟前", "分前")
                    .Replace(" 秒后", "秒后");
            float sw = Math.Min(Measure(g, small, status) + 13, max);
            bool hasDetail = !string.IsNullOrEmpty(Detail);
            DrawStatus(g, small, status, end - sw, hasDetail ? 22 : h / 2, sw);
            if (hasDetail)
            {
                float dw = Math.Min(Measure(g, small, Detail) + 29, max);
                DrawDetail(g, small, Detail, end - dw, 48, dw);
            }
        }
        g.Restore(saved);
    }

    void DrawBadge(Graphics g, float side, float height)
    {
        var accent = EffectiveAccent;
        bool isDefaultTeal = Accent == null && Icon == BarIcon.Monitor;
        Color fill = isDefaultTeal ? Color.FromArgb(16, 24, 40) : Mix(Color.FromArgb(18, 22, 30), accent, 0.14f);
        Color border = isDefaultTeal ? Color.FromArgb(25, 78, 78) : Mix(Color.FromArgb(42, 48, 58), accent, 0.42f);
        Color textColor = isDefaultTeal ? Color.FromArgb(153, 246, 228) : Mix(Color.White, accent, 0.35f);

        float top = (height - side) / 2;
        float x = 10 + side / 2;
        Box(g, new RectangleF(10, top, side, side), 8, fill, border);
        DrawIconGlyph(g, Icon, x, top + 16, accent);
        using var font = FontOf(10, true);
        Write(g, State, font, textColor, 10, top + side - 11, side, StringAlignment.Center);
    }

    void DrawPrimary(Graphics g, Layout size, float x, float cy, float width, Font modelFont, Font effortFont, Font roleFont)
    {
        if (Info.Actor is not { } actor)
        {
            Write(g, Info.Selection, modelFont, Secondary, x, cy, width);
            return;
        }
        int gap = size.Dense ? 6 : 8;
        string model = actor.Model;
        int level = actor.Effort.ToLowerInvariant() switch
        {
            "low" => 1, "medium" => 2, "high" or "xhigh" or "max" or "ultra" => 3, _ => 0
        };
        int inset = level == 0 ? 7 : 21;
        float effort = Measure(g, effortFont, actor.Effort) + inset + 7;
        float role = Math.Min(Measure(g, roleFont, Info.Role) + 29, size.Compact ? width : width * .36f);
        float available = width - effort - gap - (size.Compact ? 0 : role + gap);
        if (Measure(g, modelFont, model) > available) model = model[(model.LastIndexOf('/') + 1)..];
        float measured = Measure(g, modelFont, model);
        float name = Math.Min(available, measured);
        using var smaller = measured > available
            ? FontOf(Math.Max(12, modelFont.Size * Math.Max(0.1f, available) / Math.Max(1f, measured)), true, "Segoe UI") : null;
        Write(g, model, smaller ?? modelFont, Text, x, cy, name);
        float tx = x + name + gap;
        Box(g, new RectangleF(tx, cy - 10, effort, 20), 4, Color.FromArgb(32, 55, 73), Color.FromArgb(40, 104, 138));
        using var bars = new SolidBrush(Color.FromArgb(56, 189, 248));
        for (int i = 0; i < level; i++)
            g.FillRectangle(bars, tx + 7 + i * 3.6f, cy - i * 2.5f, 2, 4 + i * 2.5f);
        Write(g, actor.Effort, effortFont, Cyan, tx + inset, cy, effort - inset - 3);
        float rx = size.Compact ? x : tx + effort + gap;
        float ry = size.Compact ? 43 : cy;
        Box(g, new RectangleF(rx, ry - 10.5f, role, 21), 4, Color.FromArgb(40, 45, 56), Color.FromArgb(62, 67, 78));
        using var person = new Pen(Color.FromArgb(148, 163, 184), 1.35f);
        g.DrawEllipse(person, rx + 10, ry - 5, 5, 5);
        g.DrawArc(person, rx + 8, ry + 1, 9, 8, 180, 180);
        Write(g, Info.Role, roleFont, Color.FromArgb(226, 232, 240), rx + 23, ry, role - 26);
    }

    internal static float ParentSpace(float width, float parent, float child) =>
        Math.Min(parent, Math.Max(width * .43f, width - child));

    void DrawRoute(Graphics g, Font font, float x, float cy, float width)
    {
        string parent = $"主窗 {Info.Parent}";
        if (string.IsNullOrEmpty(Info.Child))
        {
            Write(g, parent, font, Secondary, x, cy, width);
            return;
        }
        string child = $"子任务 {Info.Child}";
        if (Measure(g, font, parent) + Measure(g, font, child) + 23 > width)
        {
            parent = $"主 {Info.Parent}";
            child = $"子 {Info.Child}";
        }
        float first = ParentSpace(width - 23, Measure(g, font, parent), Measure(g, font, child));
        Write(g, parent, font, Secondary, x, cy, first);
        float arrow = x + first + 5;
        using var pen = new Pen(EffectiveAccent, 1.4f);
        g.DrawLine(pen, arrow, cy, arrow + 10, cy);
        g.DrawLines(pen, new PointF[] { new(arrow + 7, cy - 3), new(arrow + 10, cy), new(arrow + 7, cy + 3) });
        Write(g, child, font, Color.FromArgb(226, 232, 240), x + first + 23, cy, width - first - 23);
    }

    void DrawStatus(Graphics g, Font font, string text, float x, float cy, float width)
    {
        var accent = EffectiveAccent;
        using var dot = new SolidBrush(accent);
        using var halo = new SolidBrush(Color.FromArgb(36, accent));
        g.FillEllipse(halo, x - 2, cy - 5, 10, 10);
        g.FillEllipse(dot, x, cy - 3, 6, 6);
        Write(g, text, font, Color.FromArgb(211, 221, 234), x + 11, cy, width - 11);
    }

    static void DrawDetail(Graphics g, Font font, string detail, float x, float cy, float width)
    {
        Box(g, new RectangleF(x, cy - 10, width, 20), 4, Color.FromArgb(37, 43, 54), Color.FromArgb(62, 71, 84));
        using var pen = new Pen(Color.FromArgb(158, 171, 190), 1.1f);
        using var icon = Painter.Pill(new RectangleF(x + 7, cy - 4, 10, 8), 3);
        g.DrawPath(pen, icon);
        g.DrawLine(pen, x + 9, cy, x + 15, cy);
        Write(g, detail, font, Secondary, x + 21, cy, width - 24);
    }
}
