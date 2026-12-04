using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Qlip
{
    /// <summary>
    /// Draws the tray icon: a stack of cards (one per queued item, up to three) with
    /// the queue count on the front card. Everything is laid out on a 32-unit grid
    /// and scaled, so it can be rendered at any size.
    /// </summary>
    public static class IconArt
    {
        public static Bitmap Render(Color color, string label, int cards, int size)
        {
            cards = Math.Max(1, Math.Min(3, cards));
            const float step = 3.5f, radius = 5.5f;
            float w = 30f - step * (cards - 1), h = 30f - step * (cards - 1);

            Bitmap bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                g.ScaleTransform(size / 32f, size / 32f);

                // Back to front. The front card sits bottom-left; the others peek out top-right.
                for (int i = cards - 1; i >= 0; i--)
                {
                    RectangleF r = new RectangleF(1f + step * i, 1f + step * (cards - 1 - i), w, h);

                    if (i < cards - 1)
                    {
                        // Punch a transparent gap around this card so the stack reads on any taskbar colour.
                        using (GraphicsPath gap = RoundedRect(RectangleF.Inflate(r, 1.6f, 1.6f), radius + 1.6f))
                        {
                            g.CompositingMode = CompositingMode.SourceCopy;
                            g.FillPath(Brushes.Transparent, gap);
                            g.CompositingMode = CompositingMode.SourceOver;
                        }
                    }

                    using (GraphicsPath card = RoundedRect(r, radius))
                    {
                        if (i == 0)
                        {
                            using (LinearGradientBrush fill = new LinearGradientBrush(
                                new PointF(r.Left, r.Top - 1), new PointF(r.Left, r.Bottom + 1),
                                Mix(color, Color.White, 0.22f), Mix(color, Color.Black, 0.18f)))
                                g.FillPath(fill, card);
                            DrawLabel(g, label, r);
                        }
                        else
                        {
                            using (SolidBrush fill = new SolidBrush(Mix(color, Color.White, 0.25f + 0.25f * i)))
                                g.FillPath(fill, card);
                        }
                    }
                }
            }
            return bmp;
        }

        // The count is drawn as a dot matrix, like a small LED display. Each digit is a
        // grid of dots, one string per row, '#' meaning lit.
        private static readonly string[][] Dots =   // 5 wide, 7 high
        {
            new[] { ".###.", "#...#", "#...#", "#...#", "#...#", "#...#", ".###." },   // 0
            new[] { "..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###." },   // 1
            new[] { ".###.", "#...#", "....#", "...#.", "..#..", ".#...", "#####" },   // 2
            new[] { "#####", "...#.", "..#..", "...#.", "....#", "#...#", ".###." },   // 3
            new[] { "...#.", "..##.", ".#.#.", "#..#.", "#####", "...#.", "...#." },   // 4
            new[] { "#####", "#....", "####.", "....#", "....#", "#...#", ".###." },   // 5
            new[] { "..##.", ".#...", "#....", "####.", "#...#", "#...#", ".###." },   // 6
            new[] { "#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#..." },   // 7
            new[] { ".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###." },   // 8
            new[] { ".###.", "#...#", "#...#", ".####", "....#", "...#.", ".##.." },   // 9
            new[] { ".....", ".....", ".....", "#####", ".....", ".....", "....." }    // dash
        };

        private static void DrawLabel(Graphics g, string label, RectangleF card)
        {
            if (string.IsNullOrEmpty(label)) return;
            string[][] font = Dots;
            int rows = font[0].Length, charCols = font[0][0].Length;

            System.Collections.Generic.List<string[]> glyphs = new System.Collections.Generic.List<string[]>();
            foreach (char c in label)
            {
                if (c >= '0' && c <= '9') glyphs.Add(font[c - '0']);
                else glyphs.Add(font[10]);   // anything else (the "off" dash) is a dash
            }
            int cols = glyphs.Count * charCols + (glyphs.Count - 1);   // one blank column between digits

            // The largest dot spacing at which the whole number fits inside the card with a margin.
            float pitch = Math.Min(card.Width * 0.78f / cols, card.Height * 0.74f / rows);
            float dot = pitch * 0.9f;
            float left = card.Left + (card.Width - pitch * cols) / 2f + (pitch - dot) / 2f;
            float top = card.Top + (card.Height - pitch * rows) / 2f + (pitch - dot) / 2f;

            using (SolidBrush lit = new SolidBrush(Color.White))
            {
                for (int n = 0; n < glyphs.Count; n++)
                    for (int r = 0; r < rows; r++)
                        for (int c = 0; c < charCols; c++)
                        {
                            if (glyphs[n][r][c] != '#') continue;
                            float x = left + (n * (charCols + 1) + c) * pitch, y = top + r * pitch;
                            g.FillEllipse(lit, x, y, dot, dot);
                        }
            }
        }

        private static GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            float d = radius * 2f;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        private static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb(
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }
    }
}
