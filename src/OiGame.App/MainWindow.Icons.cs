using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace OiGame.App;

public sealed partial class MainWindow
{
    private static readonly int[] IconScales = [100, 125, 150, 175, 200, 250, 300, 400];
    private uint _iconDpi;
    private nint _largeIcon, _smallIcon;

    private void OnTitleBarIconLoaded(object sender, RoutedEventArgs args)
    {
        TitleBarIcon.Loaded -= OnTitleBarIconLoaded;
        var root = TitleBarIcon.XamlRoot;
        root.Changed += OnRootChanged;
        Closed += (_, _) =>
        {
            root.Changed -= OnRootChanged;
            ReleaseWindowIcons();
        };
        UpdateIcons(root.RasterizationScale);

        void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateIcons(sender.RasterizationScale);
    }

    private void UpdateIcons(double scale)
    {
        var dpi = (uint)Math.Round(96 * scale);
        if (dpi == _iconDpi) return;
        _iconDpi = dpi;

        // At custom scales prefer downsampling the next larger PNG.
        var percent = IconScales.FirstOrDefault(value => value >= scale * 100, IconScales[^1]);
        using var png = typeof(MainWindow).Assembly.GetManifestResourceStream($"OiGame.scale-{percent}.png");
        if (png != null)
        {
            using var stream = png.AsRandomAccessStream();
            var bitmap = new BitmapImage();
            bitmap.SetSource(stream);
            TitleBarIcon.Source = bitmap;
        }

        if (Environment.ProcessPath is not { } exe) return;
        const int SM_CXICON = 11, SM_CXSMICON = 49;
        // SHDefExtractIcon packs the large size in the low word and the small size in the high word.
        var sizes = GetSystemMetricsForDpi(SM_CXICON, dpi) | (GetSystemMetricsForDpi(SM_CXSMICON, dpi) << 16);
        if (SHDefExtractIconW(exe, 0, 0, out var large, out var small, sizes) != 0) return;

        const uint WM_SETICON = 0x80;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        SendMessageW(hwnd, WM_SETICON, 1, large);
        SendMessageW(hwnd, WM_SETICON, 0, small);
        ReleaseWindowIcons();
        (_largeIcon, _smallIcon) = (large, small);
    }

    private void ReleaseWindowIcons()
    {
        if (_largeIcon != 0) DestroyIcon(_largeIcon);
        if (_smallIcon != 0) DestroyIcon(_smallIcon);
        _largeIcon = _smallIcon = 0;
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHDefExtractIconW(
        string file, int index, uint flags, out nint large, out nint small, int sizes);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
}
