using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Synth.VoicelineDock;

internal static class DockArtwork
{
    public const int Width = 246, Height = 61;
    public static readonly Color Accent = Color.FromArgb(241, 173, 121);
    static readonly Color Ink = Color.FromArgb(242, 238, 232);
    static readonly Color Muted = Color.FromArgb(186, 181, 175);
    static readonly Color Surface = Color.FromArgb(35, 39, 42);
    static readonly Color Edge = Color.FromArgb(79, 76, 73);
    static readonly Color Error = Color.FromArgb(255, 171, 176);

    public static void DrawBars(Graphics g, float x, float y, Color color)
    {
        using var brush = new SolidBrush(color);
        g.FillRectangle(brush, x, y - 3, 2, 6);
        g.FillRectangle(brush, x + 4, y - 6, 2, 12);
        g.FillRectangle(brush, x + 8, y - 4, 2, 8);
    }

    public static void DrawStatus(Bitmap bitmap, float scale, string label, string detail, bool active, bool failed)
    {
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.Transparent);
        g.ScaleTransform(scale, scale);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var outline = new GraphicsPath();
        outline.AddRoundedRectangle(new RectangleF(5, 5, Width - 10, Height - 11), new SizeF(7, 7));
        using var background = new SolidBrush(Surface);
        using var edge = new Pen(failed ? Error : Edge);
        g.FillPath(background, outline);
        g.DrawPath(edge, outline);
        DrawBars(g, 17, 23, failed ? Error : active ? Accent : Muted);

        using var primary = new Font("Segoe UI Semibold", 13, GraphicsUnit.Pixel);
        using var secondary = new Font("Segoe UI", 11, GraphicsUnit.Pixel);
        using var title = new SolidBrush(failed ? Error : Ink);
        using var supporting = new SolidBrush(Muted);
        using var format = new StringFormat
        {
            FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter
        };
        g.DrawString(label, primary, title, new RectangleF(35, 12, Width - 52, 20), format);
        g.DrawString(detail, secondary, supporting, new RectangleF(35, 32, Width - 52, 18), format);
    }
}
