using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Synth.VoicelineDock;

internal record ModeRow(string Title, string Subtitle, int? Mode, bool Active);

// Painting and pointer input share the same 96-DPI coordinates.
internal readonly record struct ModeLayout(bool Expertise, int Count)
{
    public int Width => Expertise ? 294 : 260;
    int RowHeight => Expertise ? 39 : 52;
    public int Height => 54 + Count * RowHeight + 18;
    public RectangleF Close => new(Width - 46, 18, 28, 28);
    public RectangleF Back => new(19, 18, 60, 28);
    public RectangleF Row(int i) => new(18, 54 + i * RowHeight, Width - 36, RowHeight - 2);
}

internal static class ModeArtwork
{
    static Color Gray(int value) => Color.FromArgb(value, value, value);

    public static void Draw(Bitmap bitmap, float scale, ModeLayout layout, ModeRow[] rows,
        bool enabled, int hover, bool backHot, bool closeHot, int focusedIndex = -1)
    {
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.Transparent);
        g.ScaleTransform(scale, scale);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var title = new Font("Segoe UI Semibold", 14, GraphicsUnit.Pixel);
        using var label = new Font("Segoe UI Semibold", 13, GraphicsUnit.Pixel);
        using var small = new Font("Segoe UI", 12, GraphicsUnit.Pixel);
        using var format = new StringFormat
        {
            LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter
        };
        void Text(string text, Font font, int tone, float x, float y, float width, bool center = false)
        {
            using var brush = new SolidBrush(Gray(tone));
            format.Alignment = center ? StringAlignment.Center : StringAlignment.Near;
            g.DrawString(text, font, brush, new RectangleF(x, y - 11, width, 22), format);
        }
        void Panel(RectangleF box, float radius, Color fill, int border = 0)
        {
            using var path = new GraphicsPath();
            path.AddRoundedRectangle(box, new SizeF(radius, radius));
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, path);
            if (border == 0) return;
            using var pen = new Pen(Gray(border));
            g.DrawPath(pen, path);
        }

        int w = layout.Width;
        var body = new RectangleF(10, 10, w - 20, layout.Height - 20);
        for (int i = 7; i > 0; i--)
        {
            var shadow = RectangleF.Inflate(body, i, i);
            shadow.Offset(0, 2);
            Panel(shadow, 7 + i, Color.FromArgb(4 * (8 - i), Color.Black));
        }
        Panel(body, 7, Color.FromArgb(35, 39, 42), 66);
        using var dot = new SolidBrush(DockArtwork.Accent);
        using var ink = new Pen(Gray(closeHot ? 255 : 170), 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        if (closeHot) Panel(layout.Close, 14, Gray(49));
        g.DrawLine(ink, w - 36, 28, w - 28, 36);
        g.DrawLine(ink, w - 36, 36, w - 28, 28);
        if (layout.Expertise)
        {
            if (backHot) Panel(layout.Back, 14, Gray(46));
            ink.Color = Gray(210);
            g.DrawLines(ink, new Point[] { new(33, 28), new(29, 32), new(33, 36) });
            Text("Back", small, 220, 39, 32, 40);
            Text("Expertise", title, 250, 0, 32, w, true);
        }
        else
        {
            DockArtwork.DrawBars(g, 28, 32, DockArtwork.Accent);
            Text("Voiceline modes", title, 245, 46, 32, w - 92);
        }

        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var box = layout.Row(i);
            float cy = box.Top + box.Height / 2;
            bool hot = i == hover && (row.Mode == null || enabled && !row.Active);
            if (row.Active || hot || i == focusedIndex)
                Panel(box, 5, row.Active ? Color.FromArgb(62, 48, 39) : Gray(46), i == focusedIndex ? 190 : row.Active ? 87 : 0);
            int tone = !enabled && !row.Active && row.Mode != null ? 134 : row.Active || hot || i == focusedIndex ? 255 : 222;
            if (layout.Expertise)
            {
                if (i < 9) Text($"{i + 1}", small, 145, 22, cy, 16, true);
                Text(row.Title, label, tone, 40, cy, w - 130);
                var button = new RectangleF(w - 82, cy - 12, 56, 24);
                if (!row.Active) Panel(button, 12, Gray(hot ? 240 : 39), hot ? 0 : 63);
                Text(row.Active ? "Active" : "Switch", small, hot ? 18 : tone, button.X, cy, button.Width, true);
                continue;
            }
            if (i == 0)
            {
                g.FillEllipse(Brushes.Black, 30, cy - 12, 24, 24);
                ink.Color = Gray(tone);
                g.DrawRoundedRectangle(ink, new RectangleF(39.5f, cy - 7, 5, 9), new SizeF(5, 5));
                g.DrawArc(ink, 36.5f, cy - 6, 11, 11, 0, 180);
                g.DrawLine(ink, 42, cy + 5, 42, cy + 7);
            }
            else if (i == 1) Orb(g, 42, cy, row.Active || hot);
            else
            {
                dot.Color = Gray(tone);
                for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                    g.FillEllipse(dot, 40.5f + x * 6, cy - 1.5f + y * 6, 3, 3);
            }
            Text(row.Title, label, tone, 62, cy - 9, 144);
            Text(row.Subtitle, small, row.Active ? 190 : 154, 62, cy + 9, 148);
            if (i < 9 && !row.Active && row.Mode != null)
                Text($"{i + 1}", small, 128, 223, cy, 16, true);
            if (row.Active)
            {
                ink.Color = Gray(247);
                float x = row.Mode == null ? 213 : 225;
                g.DrawLines(ink, new PointF[] { new(x, cy), new(x + 3, cy + 3), new(x + 9, cy - 4) });
            }
            if (row.Mode == null)
            {
                ink.Color = Gray(172);
                g.DrawLines(ink, new PointF[] { new(230, cy - 4), new(234, cy), new(230, cy + 4) });
            }
        }
    }

    static void Orb(Graphics g, float cx, float cy, bool lit)
    {
        g.FillEllipse(Brushes.Black, cx - 12, cy - 12, 24, 24);
        using var lamp = new SolidBrush(Color.White);
        for (int x = -5; x <= 5; x++)
        for (int y = -5; y <= 5; y++)
        {
            float z = 1 - (x * x + y * y) / 29f;
            if (z <= 0) continue;
            float light = Math.Clamp(MathF.Sqrt(z) - (x + y) * 0.1f, 0, 1);
            lamp.Color = Gray(50 + (int)(light * (lit ? 205 : 150)));
            g.FillEllipse(lamp, cx + 2 * x - 0.8f, cy + 2 * y - 0.8f, 1.6f, 1.6f);
        }
    }
}
