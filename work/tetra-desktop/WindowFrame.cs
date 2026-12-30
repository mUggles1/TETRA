using System.Runtime.InteropServices;

internal static class WindowFrame
{
    private const int UseImmersiveDarkMode = 20;
    private const int BorderColor = 34;
    private const int CaptionColor = 35;
    private const int TextColor = 36;
    private static readonly int Header = ColorTranslator.ToWin32(Color.FromArgb(8, 11, 21));
    private static readonly int Border = ColorTranslator.ToWin32(Color.FromArgb(25, 31, 48));
    private static readonly int Text = ColorTranslator.ToWin32(Color.FromArgb(240, 243, 252));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

    // Only used by the local verification entry point.
    public static int? ReadCaption(IntPtr window)
    {
        return DwmGetWindowAttribute(window, CaptionColor, out int color, sizeof(int)) >= 0 ? color : null;
    }

    public static void CaptureForVerification(Form form, string path)
    {
        if (form.Width <= 0 || form.Height <= 0) return;
        using var bitmap = new Bitmap(form.Width, form.Height);
        using var graphics = Graphics.FromImage(bitmap);
        IntPtr dc = graphics.GetHdc();
        bool rendered;
        try { rendered = PrintWindow(form.Handle, dc, 2); }
        finally { graphics.ReleaseHdc(dc); }
        if (rendered) bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    public static bool Apply(IntPtr window)
    {
        Set(window, UseImmersiveDarkMode, 1);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return false;

        bool caption = Set(window, CaptionColor, Header);
        bool text = Set(window, TextColor, Text);
        bool border = Set(window, BorderColor, Border);
        return caption && text && border;
    }

    private static bool Set(IntPtr window, int attribute, int value) =>
        DwmSetWindowAttribute(window, attribute, in value, sizeof(int)) >= 0;
}


