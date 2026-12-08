// The app icon (green tile with a battery and lightning bolt) and the live tray icon
// (same tile in the status color, battery filled to the charge level). Drawn with GDI+,
// so every size is sharp; build.ps1 also writes them into a multi-size .ico for the exe.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace UpsMonitor
{
    internal static class AppIcon
    {
        public static readonly Color Green = Color.FromArgb(30, 150, 70);
        public static readonly int[] IcoSizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        /// <summary>Renders the tile. level = NaN draws the app icon (lightning bolt); 0-100 fills the battery.</summary>
        public static Bitmap Render(int s, Color color, double level)
        {
            var bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                float pad = s <= 20 ? 0 : s * 0.04f;
                var tile = new RectangleF(pad, pad, s - 2 * pad, s - 2 * pad);
                using (GraphicsPath p = Rounded(tile, s * 0.22f))
                using (var brush = new LinearGradientBrush(tile, Lighten(color, 0.22), Darken(color, 0.18), LinearGradientMode.Vertical))
                    g.FillPath(brush, p);

                // Battery, standing up.
                float stroke = Math.Max(1.25f, s * 0.07f);
                float bw = s * 0.42f, bh = s * 0.56f, bx = (s - bw) / 2f, by = s * 0.27f;
                float capW = bw * 0.44f, capH = Math.Max(1.5f, s * 0.08f);
                using (var white = new SolidBrush(Color.White))
                using (GraphicsPath cap = Rounded(new RectangleF((s - capW) / 2f, by - capH + stroke / 2f, capW, capH), capH * 0.35f))
                    g.FillPath(white, cap);
                var body = new RectangleF(bx, by, bw, bh);
                using (var pen = new Pen(Color.White, stroke) { LineJoin = LineJoin.Round })
                using (GraphicsPath bp = Rounded(body, s * 0.07f))
                    g.DrawPath(pen, bp);

                float gap = stroke * (s <= 24 ? 1.0f : 1.35f);
                var inner = RectangleF.FromLTRB(bx + gap, by + gap, bx + bw - gap, by + bh - gap);
                if (double.IsNaN(level))
                {
                    PointF[] bolt = Bolt(inner);
                    using (var y = new SolidBrush(Color.FromArgb(255, 214, 64)))
                        g.FillPolygon(y, bolt);
                    if (s >= 40)
                        using (var edge = new Pen(Color.FromArgb(150, 110, 70, 0), s * 0.012f) { LineJoin = LineJoin.Round })
                            g.DrawPolygon(edge, bolt);
                }
                else if (level > 0)
                {
                    float h = inner.Height * (float)Math.Max(0.12, Math.Min(1, level / 100.0));
                    using (var white = new SolidBrush(Color.White))
                        g.FillRectangle(white, inner.Left, inner.Bottom - h, inner.Width, h);
                }
            }
            return bmp;
        }

        private static PointF[] Bolt(RectangleF r)
        {
            float[] xy = { 0.64f, 0.00f, 0.08f, 0.57f, 0.44f, 0.57f, 0.30f, 1.00f, 0.92f, 0.39f, 0.55f, 0.39f, 0.80f, 0.00f };
            var pts = new PointF[xy.Length / 2];
            for (int i = 0; i < pts.Length; i++) pts[i] = new PointF(r.Left + xy[2 * i] * r.Width, r.Top + xy[2 * i + 1] * r.Height);
            return pts;
        }

        private static GraphicsPath Rounded(RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            if (d <= 0.5f) { p.AddRectangle(r); return p; }
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        private static Color Lighten(Color c, double f)
        {
            return Color.FromArgb(c.A, (int)(c.R + (255 - c.R) * f), (int)(c.G + (255 - c.G) * f), (int)(c.B + (255 - c.B) * f));
        }

        private static Color Darken(Color c, double f)
        {
            return Color.FromArgb(c.A, (int)(c.R * (1 - f)), (int)(c.G * (1 - f)), (int)(c.B * (1 - f)));
        }

        /// <summary>Writes a multi-size .ico (PNG-compressed entries, Windows Vista and later).</summary>
        public static void WriteIco(Stream output)
        {
            var images = new List<byte[]>();
            foreach (int size in IcoSizes)
                using (Bitmap b = Render(size, Green, double.NaN))
                using (var ms = new MemoryStream())
                {
                    b.Save(ms, ImageFormat.Png);
                    images.Add(ms.ToArray());
                }
            var w = new BinaryWriter(output);
            w.Write((short)0);
            w.Write((short)1);
            w.Write((short)IcoSizes.Length);
            int offset = 6 + 16 * IcoSizes.Length;
            for (int i = 0; i < IcoSizes.Length; i++)
            {
                int s = IcoSizes[i];
                w.Write((byte)(s >= 256 ? 0 : s));
                w.Write((byte)(s >= 256 ? 0 : s));
                w.Write((byte)0);
                w.Write((byte)0);
                w.Write((short)1);
                w.Write((short)32);
                w.Write(images[i].Length);
                w.Write(offset);
                offset += images[i].Length;
            }
            foreach (byte[] img in images) w.Write(img);
            w.Flush();
        }

        /// <summary>The app icon, from the .ico embedded by build.ps1 (all sizes), or drawn if it's missing.</summary>
        public static Icon Load()
        {
            Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico");
            if (s != null) using (s) return new Icon(s);
            var ms = new MemoryStream();
            WriteIco(ms);
            ms.Position = 0;
            return new Icon(ms);
        }

        /// <summary>Live tray icon. Dispose the previous one with <see cref="Free"/>.</summary>
        public static Icon Tray(Color status, double level, int size, out IntPtr handle)
        {
            using (Bitmap b = Render(size, status, double.IsNaN(level) ? 0 : level))
            {
                handle = b.GetHicon();
                return Icon.FromHandle(handle);
            }
        }

        public static void Free(IntPtr handle) { if (handle != IntPtr.Zero) DestroyIcon(handle); }
    }
}
