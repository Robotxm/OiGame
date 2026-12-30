using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace OiGame.App;

public sealed partial class MainWindow
{
    private AppearancePreferences _appearance = new();

    private void InitializeAppearance()
    {
        try { _appearance = AppearancePreferences.Load(_store.DataDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("外观设置", ex.Message);
        }
        ApplyTheme();
        if (MicaController.IsSupported())
        {
            SystemBackdrop = new MicaBackdrop();
            Root.ClearValue(Panel.BackgroundProperty);
            Toast.SizeChanged += (_, _) => UpdateToastBackdrop();
            WindowContent.SizeChanged += (_, _) => UpdateToastBackdrop();
        }
        Toast.Translation = new Vector3(0, 0, 16);

        Root.ActualThemeChanged += (_, _) => UpdateCaptionButtons();
        UpdateCaptionButtons();
    }

    // Reveal the window's Mica through the page, without showing text or controls beneath the toast.
    private void UpdateToastBackdrop()
    {
        if (SystemBackdrop is not MicaBackdrop) return;
        var visual = ElementCompositionPreview.GetElementVisual(WindowContent);
        if (Toast.Visibility != Visibility.Visible || Toast.ActualWidth <= 0 || Toast.ActualHeight <= 0)
        {
            visual.Clip = null;
            return;
        }
        try
        {
            var x = (float)(WindowContent.ActualWidth - Toast.Margin.Right - Toast.ActualWidth);
            var y = (float)(WindowContent.ActualHeight - Toast.Margin.Bottom - Toast.ActualHeight);
            var radius = (float)Toast.CornerRadius.TopLeft;
            using var page = CanvasGeometry.CreateRectangle(null, 0, 0,
                (float)WindowContent.ActualWidth, (float)WindowContent.ActualHeight);
            using var toast = CanvasGeometry.CreateRoundedRectangle(null, x, y,
                (float)Toast.ActualWidth, (float)Toast.ActualHeight, radius, radius);
            using var outline = page.CombineWith(toast, Matrix3x2.Identity, CanvasGeometryCombine.Exclude);
            var path = new CompositionPath(outline);
            if (visual.Clip is CompositionGeometricClip { Geometry: CompositionPathGeometry geometry })
                geometry.Path = path;
            else
            {
                var compositor = visual.Compositor;
                visual.Clip = compositor.CreateGeometricClip(compositor.CreatePathGeometry(path));
                Toast.Background = new SolidColorBrush(Colors.Transparent);
            }
        }
        catch (COMException ex)
        {
            visual.Clip = null;
            Toast.ClearValue(Border.BackgroundProperty);
            Log("通知背景", ex.Message);
        }
    }

    private void ApplyTheme()
    {
        Root.RequestedTheme = _appearance.Theme switch
        {
            AppTheme.Light => ElementTheme.Light,
            AppTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
    }

    private void UpdateCaptionButtons()
    {
        var bar = AppWindow.TitleBar;
        var foreground = Root.ActualTheme == ElementTheme.Dark ? Colors.White : Colors.Black;
        Color Tint(byte alpha) => Color.FromArgb(alpha, foreground.R, foreground.G, foreground.B);
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = foreground;
        bar.ButtonPressedForegroundColor = Tint(180);
        bar.ButtonInactiveForegroundColor = Tint(128);
        bar.ButtonHoverBackgroundColor = Tint(24);
        bar.ButtonPressedBackgroundColor = Tint(14);
    }

    private SettingsRow ThemeRow()
    {
        const string label = "应用主题";
        const string description = "选择浅色、深色或跟随系统设置。";
        var selector = new ComboBox { MinWidth = 112 };
        AutomationProperties.SetName(selector, label);
        AutomationProperties.SetHelpText(selector, description);
        selector.Items.Add(new ComboBoxItem { Content = "跟随系统", Tag = AppTheme.System });
        selector.Items.Add(new ComboBoxItem { Content = "浅色", Tag = AppTheme.Light });
        selector.Items.Add(new ComboBoxItem { Content = "深色", Tag = AppTheme.Dark });
        selector.SelectedItem = selector.Items.Cast<ComboBoxItem>().Single(item => (AppTheme)item.Tag == _appearance.Theme);
        selector.SelectionChanged += (_, _) =>
        {
            if (selector.SelectedItem is not ComboBoxItem { Tag: AppTheme theme } || theme == _appearance.Theme) return;
            _appearance = _appearance with { Theme = theme };
            ApplyTheme();
            SaveAppearance(label);
        };
        return new SettingsRow("\uE790", label, description, selector);
    }

    private SettingsRow MinimizeToTrayRow()
    {
        const string label = "关闭时最小化到托盘";
        var toggle = new ToggleSwitch { IsOn = _appearance.MinimizeToTrayOnClose, OnContent = "开", OffContent = "关", MinWidth = 0 };
        AutomationProperties.SetName(toggle, label);
        toggle.Toggled += (_, _) =>
        {
            _appearance = _appearance with { MinimizeToTrayOnClose = toggle.IsOn };
            SaveAppearance(label);
        };
        return new SettingsRow("\uE921", label, null, toggle);
    }

    private void SaveAppearance(string label)
    {
        try { _appearance.Save(_store.DataDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("外观设置", ex.Message);
            Show($"未能保存{label}", "本次更改仅在当前运行期间有效。", InfoBarSeverity.Warning);
        }
    }
}
