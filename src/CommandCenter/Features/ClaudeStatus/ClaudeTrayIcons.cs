using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using WinForms = System.Windows.Forms;

namespace CommandCenter.Features.ClaudeStatus;

/// <summary>The app icon plus status variants, drawn once at the tray icon size.</summary>
public sealed class ClaudeTrayIcons : IDisposable
{
    private static readonly Color Blue = Color.FromArgb(59, 130, 246);
    private static readonly Color Green = Color.FromArgb(34, 197, 94);
    private static readonly Color Orange = Color.FromArgb(249, 115, 22);

    private readonly List<IntPtr> _handles = [];

    public ClaudeTrayIcons()
    {
        var size = WinForms.SystemInformation.SmallIconSize.Width;
        using var baseBitmap = LoadAppIcon(size);

        Idle = Make(baseBitmap, null);
        Working = Make(baseBitmap, Blue);
        Done = Make(baseBitmap, Green);
        NeedsYou = Make(baseBitmap, Orange);
        Alert = MakeAlert(size);
    }

    public Icon Idle { get; }
    public Icon Working { get; }
    public Icon Done { get; }

    /// <summary>App icon with an orange dot: the "off" frame of the flashing, and the state after a click.</summary>
    public Icon NeedsYou { get; }

    /// <summary>Full orange square with "!": the "on" frame of the flashing.</summary>
    public Icon Alert { get; }

    public Icon For(ClaudeState state) => state switch
    {
        ClaudeState.Working => Working,
        ClaudeState.Done => Done,
        ClaudeState.NeedsYou => NeedsYou,
        _ => Idle,
    };

    private static Bitmap LoadAppIcon(int size)
    {
        var resource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
        using var stream = resource.Stream;
        using var icon = new Icon(stream, new Size(size, size));
        return icon.ToBitmap();
    }

    private Icon Make(Bitmap baseBitmap, Color? dot)
    {
        var size = baseBitmap.Width;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawImage(baseBitmap, 0, 0, size, size);
            if (dot is { } color)
            {
                // Bottom-right dot with a dark ring, so it shows on light and dark taskbars.
                var d = size * 0.6f;
                var rect = new RectangleF(size - d - 0.5f, size - d - 0.5f, d, d);
                using var ring = new SolidBrush(Color.FromArgb(20, 20, 20));
                g.FillEllipse(ring, rect);
                var inset = Math.Max(1f, size / 16f);
                rect.Inflate(-inset, -inset);
                using var fill = new SolidBrush(color);
                g.FillEllipse(fill, rect);
            }
        }
        return ToIcon(bmp);
    }

    private Icon MakeAlert(int size)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var radius = size / 4f;
            using var path = RoundedRect(new RectangleF(0, 0, size - 1, size - 1), radius);
            using var fill = new SolidBrush(Orange);
            g.FillPath(fill, path);

            using var font = new Font("Segoe UI", size * 0.62f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("!", font, Brushes.White, new RectangleF(0, 0, size, size), format);
        }
        return ToIcon(bmp);
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // Icon.FromHandle does not own the handle, so keep it and destroy it in Dispose.
    private Icon ToIcon(Bitmap bmp)
    {
        var handle = bmp.GetHicon();
        _handles.Add(handle);
        return Icon.FromHandle(handle);
    }

    public void Dispose()
    {
        foreach (var icon in new[] { Idle, Working, Done, NeedsYou, Alert })
            icon.Dispose();
        foreach (var handle in _handles)
            DestroyIcon(handle);
        _handles.Clear();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
