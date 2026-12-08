// Build helper: writes the multi-size app icon (build.ps1 embeds it in UpsMonitor.exe and Setup.exe).
// Usage: IconGen.exe <out.ico> [preview.png]
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace UpsMonitor
{
    internal static class IconGen
    {
        private static int Main(string[] args)
        {
            using (FileStream f = File.Create(args[0])) AppIcon.WriteIco(f);
            if (args.Length > 1)
            {
                // Preview sheet: every icon size, plus tray icons at a few charge levels and states.
                using (var sheet = new Bitmap(720, 300))
                using (Graphics g = Graphics.FromImage(sheet))
                {
                    g.Clear(Color.FromArgb(240, 240, 240));
                    int x = 10;
                    foreach (int s in AppIcon.IcoSizes)
                    {
                        if (s > 128) continue;
                        using (Bitmap b = AppIcon.Render(s, AppIcon.Green, double.NaN)) g.DrawImageUnscaled(b, x, 10);
                        x += s + 10;
                    }
                    using (Bitmap b = AppIcon.Render(256, AppIcon.Green, double.NaN)) g.DrawImage(b, 460, 10, 256, 256);
                    Color[] cs = { AppIcon.Green, Color.FromArgb(220, 130, 0), Color.FromArgb(200, 40, 40), Color.FromArgb(120, 120, 120) };
                    double[] lv = { 100, 45, 12, 0 };
                    for (int i = 0; i < 4; i++)
                        foreach (int s in new[] { 16, 24, 32, 48 })
                            using (Bitmap b = AppIcon.Render(s, cs[i], lv[i]))
                                g.DrawImageUnscaled(b, 10 + i * 110 + (s == 16 ? 0 : s == 24 ? 20 : s == 32 ? 48 : 0), s == 48 ? 220 : 160);
                    sheet.Save(args[1], ImageFormat.Png);
                }
            }
            return 0;
        }
    }
}
