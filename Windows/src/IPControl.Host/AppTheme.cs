using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace IPControl.Host;

internal static class AppTheme
{
    public static bool Dark { get; private set; } = SystemDark();
    public static bool Contrast => SystemInformation.HighContrast;
    public static Color Background => Contrast ? SystemColors.Window : Tone(0xF4F6F9, 0x191B21);
    public static Color Surface => Contrast ? SystemColors.Window : Tone(0xFFFFFF, 0x252830);
    public static Color Rail => Contrast ? SystemColors.Window : Tone(0xEBEFF5, 0x1F222A);
    public static Color Canvas => Contrast ? SystemColors.Window : Tone(0xF9FAFC, 0x1E2128);
    public static Color Ink => Contrast ? SystemColors.WindowText : Tone(0x192230, 0xF2F5FC);
    public static Color Muted => Contrast ? SystemColors.WindowText : Tone(0x596879, 0xB0BDCE);
    public static Color Stroke => Contrast ? SystemColors.WindowText : Tone(0xD8DFE9, 0x41454F);
    public static Color Accent => Contrast ? SystemColors.Highlight : Tone(0x125FC5, 0x87BDFF);
    public static Color AccentInk => Contrast ? SystemColors.HighlightText : Tone(0xFFFFFF, 0x08264A);
    public static Color Selected => Contrast ? SystemColors.Highlight : Tone(0xD9E7FC, 0x293F5C);
    public static Color Positive => Contrast ? SystemColors.WindowText : Tone(0x108663, 0x51D5A6);
    public static Color Tone(int light, int dark) => Color.FromArgb((Dark ? dark : light) | unchecked((int)0xFF000000));

    public static readonly Font Body = new("Microsoft YaHei UI", 9.5f);
    public static readonly Font Small = new("Microsoft YaHei UI", 8.5f);
    public static readonly Font Strong = new("Microsoft YaHei UI", 10f, FontStyle.Bold);
    public static readonly Font Title = new("Microsoft YaHei UI", 17f, FontStyle.Bold);
    public static readonly Font Brand = new("Segoe UI", 15f, FontStyle.Bold);
    public static readonly Font Icons = new("Segoe MDL2 Assets", 12f);
    public static readonly Font LargeIcon = new("Segoe MDL2 Assets", 16f);
    public static int Scale(Control control, int value) => (int)Math.Round(value * control.DeviceDpi / 96d);

    private static bool SystemDark()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is 0;
        }
        catch { return false; }
    }

    public static void Refresh() => Dark = SystemDark();

    public static void Apply(Form form)
    {
        form.BackColor = Background;
        form.ForeColor = Ink;
        foreach (Control control in form.Controls)
        {
            if (control is TextBox or NumericUpDown or ComboBox or ListBox)
            {
                control.BackColor = Surface;
                control.ForeColor = Ink;
            }
            if (control is Label label) label.ForeColor = label.Tag as string == "muted" ? Muted : Ink;
        }
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) && form.IsHandleCreated)
        {
            int enabled = Dark && !Contrast ? 1 : 0;
            DwmSetWindowAttribute(form.Handle, OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18985) ? 20 : 19,
                ref enabled, sizeof(int));
        }
        form.Invalidate(true);
    }

    public static void Text(Graphics graphics, string text, Font font, Rectangle rect, Color color, bool center = false)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        TextRenderer.DrawText(graphics, text, font, rect, color, TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPadding | (center ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}

internal sealed class CommandButton : Button
{
    public string Symbol { get; set; }
    public bool Primary { get; set; }
    public bool Quiet { get; set; }
    private bool _hover;
    private bool _pressed;

    public CommandButton(string text, string symbol = "", bool primary = false, bool quiet = false)
    {
        Text = text;
        Symbol = symbol;
        Primary = primary;
        Quiet = quiet;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = Color.Transparent;
        Font = AppTheme.Body;
        Cursor = Cursors.Hand;
        DoubleBuffered = true;
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = _pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); _pressed = true; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent is SurfacePanel ? AppTheme.Surface : Parent?.BackColor ?? AppTheme.Background);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        int Px(int size) => AppTheme.Scale(this, size);
        Color ink = Primary && Enabled ? AppTheme.AccentInk : AppTheme.Ink;
        Color fill = Primary && Enabled ? AppTheme.Accent : AppTheme.Surface;
        if (!Enabled) ink = AppTheme.Muted;
        if (Enabled && _hover && !Primary) fill = AppTheme.Selected;
        Rectangle bounds = new(1, 1, Width - 2, Height - 2);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        if (!Quiet || _hover && Enabled)
        {
            using SolidBrush background = new(fill);
            graphics.FillRoundedRectangle(background, bounds, Px(6));
            if (!Primary && !Quiet || !Enabled)
            {
                using Pen pen = new(AppTheme.Stroke);
                graphics.DrawRoundedRectangle(pen, bounds, Px(6));
            }
            if (Enabled && _hover && Primary || _pressed)
            {
                using SolidBrush overlay = new(Color.FromArgb(_pressed ? 38 : 18, Color.Black));
                graphics.FillRoundedRectangle(overlay, bounds, Px(6));
            }
        }
        int icon = string.IsNullOrEmpty(Symbol) ? 0 : Px(19);
        int gap = Text.Length > 0 && icon > 0 ? Px(7) : 0;
        int label = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
        int left = Math.Max(0, (Width - icon - gap - label) / 2);
        if (icon > 0) AppTheme.Text(graphics, Symbol, AppTheme.Icons, new Rectangle(left, 0, icon, Height), ink, true);
        if (Text.Length > 0) AppTheme.Text(graphics, Text, Font, new Rectangle(left + icon + gap, 0,
            Width - 2 * left - icon - gap, Height), ink, true);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(graphics, Rectangle.Inflate(bounds, -3, -3), ink, fill);
    }
}

internal sealed class SurfacePanel : Panel
{
    public SurfacePanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
        int radius = AppTheme.Scale(this, 11);
        using SolidBrush surface = new(AppTheme.Surface);
        using Pen border = new(AppTheme.Stroke);
        e.Graphics.FillRoundedRectangle(surface, bounds, radius);
        e.Graphics.DrawRoundedRectangle(border, bounds, radius);
        base.OnPaint(e);
    }
}
