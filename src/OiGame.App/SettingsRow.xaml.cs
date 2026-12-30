using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace OiGame.App;

public sealed partial class SettingsRow : UserControl
{
    public SettingsRow() => InitializeComponent();

    internal SettingsRow(string glyph, string? label, string? description, FrameworkElement? value = null,
        bool selectable = false, FrameworkElement? body = null) : this()
    {
        Glyph = glyph;
        Title = label;
        Subtitle = description;
        Description.IsTextSelectionEnabled = selectable;
        Editor = value;
        BodyContent = body;
    }

    public string Glyph { get => Icon.Glyph; set => Icon.Glyph = value; }
    public string? Title
    {
        get => Label.Text;
        set => SetText(Label, value);
    }
    public string? Subtitle
    {
        get => Description.Text;
        set => SetText(Description, value);
    }
    public double EditorWidth { get; set; } = double.NaN;
    public FrameworkElement? Editor
    {
        get => Value.Content as FrameworkElement;
        set
        {
            if (Value.Content is ToggleSwitch previous) previous.Loaded -= OnToggleLoaded;
            if (value is ToggleSwitch toggle) toggle.Loaded += OnToggleLoaded;
            if (value is TextBlock text) text.TextWrapping = TextWrapping.NoWrap;
            Value.Content = value;
            Value.Visibility = value == null ? Visibility.Collapsed : Visibility.Visible;
        }
    }
    public FrameworkElement? BodyContent
    {
        get => Body.Content as FrameworkElement;
        set
        {
            Body.Content = value;
            Body.Visibility = value == null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public FrameworkElement? SubItemContent
    {
        get;
        set
        {
            field = value;
            SubItems.Children.Clear();
            // A standalone editor can span the full child row without an empty icon column.
            if (value != null)
                SubItems.Children.Add(new Grid { Style = (Style)Resources["SubItemStyle"], Children = { value } });
            ShowSubItems(value != null);
        }
    }

    private static void SetText(TextBlock block, string? text)
    {
        block.Text = text ?? "";
        block.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    internal static SettingsRow Field(string label, FrameworkElement editor, double width = double.NaN)
    {
        AutomationProperties.SetName(editor, label);
        return new SettingsRow("", label, null, editor) { EditorWidth = width };
    }

    internal static Expander Expandable(string glyph, string title, string? subtitle, FrameworkElement content,
        FrameworkElement? headerEditor = null)
    {
        // The native expander supplies the card surface, chevron and focus visuals.
        var header = new SettingsRow(glyph, title, subtitle, headerEditor);
        // Keep the icon aligned with the subitems unless the header needs space for an editor.
        if (headerEditor == null) header.Card.SizeChanged -= header.OnRowSizeChanged;
        header.Card.Style = null;
        // Keep the header at 68 including its border without imposing that height on a single child.
        header.Card.MinHeight = 66;
        header.Card.Padding = new Thickness(0, 12, 0, 12);
        var expander = new Expander
        {
            Header = header, Content = content, CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(expander, title);
        if (!string.IsNullOrEmpty(subtitle))
            AutomationProperties.SetHelpText(expander, subtitle);
        return expander;
    }

    internal static Expander Expandable(string glyph, string title, string? subtitle, IReadOnlyList<SettingsRow> rows,
        FrameworkElement? headerEditor = null)
    {
        // The expander supplies the outer border and background. Only separate adjacent rows.
        var items = new StackPanel();
        foreach (var row in rows)
        {
            row.Card.Style = (Style)Application.Current.Resources["SettingsSubItemStyle"];
            row.Card.BorderThickness = new Thickness(0, items.Children.Count == 0 ? 0 : 1, 0, 0);
            items.Children.Add(row);
        }
        var expander = Expandable(glyph, title, subtitle, items, headerEditor);
        expander.Padding = new Thickness(0);
        return expander;
    }

    internal void AddDetail(FrameworkElement detail) => Details.Children.Add(detail);

    internal SettingsRow AddSubItem(string? label = null, FrameworkElement? value = null) =>
        AddSubItem(new SettingsRow("", label, null, value));

    internal SettingsRow AddSubItem(SettingsRow row)
    {
        // Reserve the parent's icon column and round only the last child.
        if (SubItems.Children.LastOrDefault() is SettingsRow previous)
            previous.Card.CornerRadius = new CornerRadius(0);
        row.Card.Style = (Style)Resources["SubItemStyle"];
        SubItems.Children.Add(row);
        return row;
    }

    internal void ShowSubItems(bool visible)
    {
        Card.CornerRadius = visible ? new CornerRadius(6, 6, 0, 0) : new CornerRadius(6);
        SubItems.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void OnToggleLoaded(object sender, RoutedEventArgs args)
    {
        var toggle = (ToggleSwitch)sender;
        if (VisualTreeHelper.GetChildrenCount(toggle) == 0 ||
            VisualTreeHelper.GetChild(toggle, 0) is not FrameworkElement root ||
            root.FindName("OnContentPresenter") is not ContentPresenter { Parent: Grid layout } ||
            layout.ColumnDefinitions.Count != 3) return;

        // Swap the label and switch columns without mirroring the knob or moving the full-width hit target.
        foreach (var part in layout.Children.OfType<FrameworkElement>())
        {
            if (Grid.GetColumnSpan(part) == 1)
                Grid.SetColumn(part, part is ContentPresenter ? 0 : 2);
        }
    }

    private void OnRowSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var width = args.NewSize.Width;
        Icon.Visibility = width < 304 ? Visibility.Collapsed : Visibility.Visible;
        if (double.IsNaN(EditorWidth)) return;

        // Give flexible editors two thirds of the available space, respecting their minimum size.
        var inset = 2 * (Card.Padding.Left + Card.BorderThickness.Left) + Value.Margin.Left +
            (Icon.Visibility == Visibility.Visible ? Icon.Width + Icon.Margin.Right : 0);
        Value.Width = Math.Min(EditorWidth, Math.Max(Editor?.MinWidth ?? 0, (width - inset) * 2 / 3));
    }
}
