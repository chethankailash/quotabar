using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using QuotaBar.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace QuotaBar;

/// <summary>The notification-area icon: a ring showing the least allowance left across all
/// providers, with the number inside. The tooltip lists every provider.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon icon;
    private IntPtr currentHandle;
    private string lastKey = "";

    public TrayIcon(Action toggle, Forms.ContextMenuStrip menu)
    {
        icon = new Forms.NotifyIcon { ContextMenuStrip = menu, Text = "QuotaBar", Visible = false };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) toggle();
        };
    }

    public void Show() => icon.Visible = true;

    public void Update(IReadOnlyList<DerivedProvider> providers, string? error)
    {
        icon.Text = Derive.TrayTooltip(providers, error);

        var size = Math.Max(16, Forms.SystemInformation.SmallIconSize.Width);
        var p = Derive.TrayProvider(providers);
        var tight = p?.Tightest;
        var dark = Theme.TaskbarDark;
        var quiet = p is null || Derive.IsQuiet(p);
        var text = tight is null
            ? (p?.State is "unauthorized" or "error" || (p is null && error is not null) ? "!" : "–")
            : tight.Remaining >= 99.5 ? "" : ((int)Math.Floor(tight.Remaining)).ToString();
        var color = tight is null
            ? null
            : Derive.LevelGradient(Derive.LevelFor(tight.Remaining))?.Item2 ?? p!.Info?.Gradient.Dark;
        var key = $"{size}|{dark}|{quiet}|{text}|{color}|{(int)Math.Floor(tight?.Remaining ?? -1)}";
        if (key == lastKey) return; // avoid re-creating icons every second
        lastKey = key;

        using var bmp = Render(size, tight?.Remaining ?? 0, color, text, dark, quiet);
        var handle = bmp.GetHicon();
        var newIcon = Drawing.Icon.FromHandle(handle);
        var old = icon.Icon;
        icon.Icon = newIcon;
        old?.Dispose();
        if (currentHandle != IntPtr.Zero) DestroyIcon(currentHandle);
        currentHandle = handle;
    }

    private static Drawing.Bitmap Render(int size, double remaining, string? hex, string text, bool dark, bool quiet)
    {
        var bmp = new Drawing.Bitmap(size, size, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Drawing.Color.Transparent);

        var fg = dark ? Drawing.Color.White : Drawing.Color.FromArgb(0x1B, 0x1B, 0x1B);
        var alpha = quiet ? 140 : 255;
        var stroke = Math.Max(2f, size * 0.13f);
        var inset = stroke / 2 + 0.5f;
        var rect = new Drawing.RectangleF(inset, inset, size - 2 * inset, size - 2 * inset);

        using (var track = new Drawing.Pen(Drawing.Color.FromArgb(dark ? 70 : 60, fg), stroke))
            g.DrawEllipse(track, rect);
        if (hex is not null && remaining > 0)
        {
            var c = Theme.Hex(hex);
            using var pen = new Drawing.Pen(Drawing.Color.FromArgb(alpha, c.R, c.G, c.B), stroke)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            var sweep = (float)(360 * Math.Clamp(remaining / 100, 0, 1));
            if (sweep >= 359.5f) g.DrawEllipse(pen, rect);
            else g.DrawArc(pen, rect, -90, sweep);
        }

        if (text.Length > 0)
        {
            // Largest bold font whose text fits inside the ring.
            var inner = size - 2 * stroke - 1;
            var em = size * (text.Length > 1 ? 0.5f : 0.62f);
            using var format = new Drawing.StringFormat(Drawing.StringFormat.GenericTypographic)
            {
                Alignment = Drawing.StringAlignment.Center,
                LineAlignment = Drawing.StringAlignment.Center,
            };
            Drawing.Font font;
            while (true)
            {
                font = new Drawing.Font("Segoe UI", em, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
                var measured = g.MeasureString(text, font, Drawing.PointF.Empty, format);
                if (measured.Width <= inner + 1 || em <= 6) break;
                font.Dispose();
                em -= 0.5f;
            }
            using (font)
            using (var brush = new Drawing.SolidBrush(Drawing.Color.FromArgb(alpha, fg)))
                g.DrawString(text, font, brush, new Drawing.RectangleF(0, 0.5f, size, size), format);
        }
        return bmp;
    }

    public void Dispose()
    {
        icon.Visible = false;
        icon.Icon?.Dispose();
        icon.Dispose();
        if (currentHandle != IntPtr.Zero) DestroyIcon(currentHandle);
        currentHandle = IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
