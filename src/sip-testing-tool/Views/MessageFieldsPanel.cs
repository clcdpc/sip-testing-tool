using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Clc.Sip.Helpers;

namespace Clc.Sip.Desktop.Views;

public sealed record MessageFieldRow(SipLogDetail Field, int Depth)
{
    public string Name => new string(' ', Depth * 2) + (Depth > 0 ? "↳ " : "") + Field.Name;
    public bool IsFlagGroup => Field.Children is { Count: > 0 } children && children[0].IsFlag;
    public bool Expanded { get; init; }

    internal (string Description, string Value) Cells()
    {
        if (IsFlagGroup && !Expanded) { return (FlagSummary(), Field.Meaning); }
        if (Field.Name == "Message ID" && Field.Meaning != null) { return (Field.Meaning, Field.Value); }
        return (Field.Description, Field.DisplayValue);
    }

    internal string AccessibleName()
    {
        var (description, value) = Cells();
        var name = Field.Name;
        if (IsFlagGroup) { name += Expanded ? ", expanded" : ", collapsed"; }
        if (!string.IsNullOrWhiteSpace(description) && !string.Equals(description.TrimEnd('.'), Field.Name, StringComparison.OrdinalIgnoreCase))
        {
            name += ". " + description.TrimEnd('.');
        }
        return name + ". Value: " + value.Replace("\n", ". ");
    }

    private string FlagSummary()
    {
        if (Field.Children is not { } flags) { return Field.Description; }
        var invalid = Enumerable.Range(1, flags.Count).Where(i => flags[i - 1].State == SipLogValueState.Invalid).ToArray();
        var names = flags.Where(flag => flag.State == SipLogValueState.Set).Select(flag => flag.Description).ToArray();
        var parts = new List<string>();
        if (invalid.Length > 0) { parts.Add((invalid.Length == 1 ? "Invalid flag " : "Invalid flags ") + string.Join(", ", invalid)); }
        parts.AddRange(names.Take(2));
        if (parts.Count == 0) { return Field.Description; }
        var remaining = names.Length > 2 ? $"  +{names.Length - 2}\u00A0more" : "";
        return string.Join(" · ", parts) + remaining;
    }
}

public sealed class MessageFieldsPanel : UserControl
{
    private const string Columns = "28*,41*,31*";
    private readonly TextBlock title = new() { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock context = new() { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.75, Margin = new Thickness(10, 0, 0, 0) };
    private readonly Border metadata;
    private readonly Button increase = HeightButton("Increase details height", true);
    private readonly Button decrease = HeightButton("Decrease details height", false);
    private readonly ListBox table = new() { Classes = { "messageFields" }, Padding = new Thickness(0), BorderThickness = new Thickness(0), Focusable = true, IsTabStop = true };
    private AvaloniaList<MessageFieldRow> visibleRows = [];
    private Border? hoveredRow;
    public IReadOnlyList<MessageFieldRow> Rows { get; private set; } = [];
    internal event Action<bool>? HeightAdjustmentRequested;
    public event Action? CollapseRequested;
    internal event Action<SipLogDetail?>? DetailHovered;

    public MessageFieldsPanel()
    {
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto"), Margin = new Thickness(10, 5, 6, 5) };
        var caption = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        metadata = new Border { Child = context, BorderThickness = new Thickness(1, 0, 0, 0), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        metadata.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("LineBrush"));
        caption.Children.Add(title);
        caption.Children.Add(metadata);
        increase.Click += (_, _) => HeightAdjustmentRequested?.Invoke(true);
        decrease.Click += (_, _) => HeightAdjustmentRequested?.Invoke(false);
        var copy = new Button { Content = "Copy table", Margin = new Thickness(6, 0), MinHeight = 26, Padding = new Thickness(7, 2) };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) { await clipboard.SetTextAsync(CopyText()); }
        };
        var collapse = new Button { Content = "Collapse", MinHeight = 26, Padding = new Thickness(7, 2), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        ToolTip.SetTip(collapse, "Collapse message details (Esc)");
        collapse.Click += (_, _) => CollapseRequested?.Invoke();
        Grid.SetColumn(increase, 1);
        Grid.SetColumn(decrease, 2);
        Grid.SetColumn(copy, 3);
        Grid.SetColumn(collapse, 4);
        header.Children.Add(caption);
        header.Children.Add(increase);
        header.Children.Add(decrease);
        header.Children.Add(copy);
        header.Children.Add(collapse);
        layout.Children.Add(header);
        var labels = new Grid { ColumnDefinitions = new ColumnDefinitions(Columns), Margin = new Thickness(2, 5), HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var (name, column) in new[] { ("Field", 0), ("Description", 1), ("Value", 2) })
        {
            var label = new TextBlock { Text = name, FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(8, 0, 8, 0) };
            Grid.SetColumn(label, column);
            labels.Children.Add(label);
        }
        var headings = new Border { Child = labels, BorderThickness = new Thickness(0, 1) };
        headings.Bind(Border.BackgroundProperty, new DynamicResourceExtension("InspectorHeadingBrush"));
        headings.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("LineBrush"));
        Grid.SetRow(headings, 1);
        layout.Children.Add(headings);
        table.Bind(BackgroundProperty, new DynamicResourceExtension("LogBrush"));
        AutomationProperties.SetName(table, "Expanded message properties");
        AutomationProperties.SetHelpText(table, "Use Up and Down to select a row. Press Enter to expand or collapse a flag group.");
        table.TemplateApplied += (_, args) =>
        {
            if (args.NameScope.Find<ScrollViewer>("PART_ScrollViewer") is not { } scroll) { return; }
            void AlignHeader() => labels.Width = Math.Max(0, scroll.Viewport.Width - 4);
            scroll.PropertyChanged += (_, change) =>
            {
                if (change.Property == ScrollViewer.ViewportProperty) { AlignHeader(); }
            };
            AlignHeader();
        };
        // ListBoxItem otherwise exposes the record representation. Name each
        // realization, including recycled containers and replaced flag groups.
        table.ContainerPrepared += (_, args) =>
        {
            var row = (MessageFieldRow)table.Items[args.Index]!;
            AutomationProperties.SetName(args.Container, row.AccessibleName());
        };
        table.ItemTemplate = new FuncDataTemplate<MessageFieldRow>((row, _) => row == null ? new TextBlock() : BuildRow(row));
        table.AddHandler(InputElement.KeyDownEvent, TableKeyDown, RoutingStrategies.Tunnel);
        ScrollViewer.SetHorizontalScrollBarVisibility(table, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        Grid.SetRow(table, 2);
        layout.Children.Add(table);
        Content = layout;
        AddHandler(InputElement.KeyDownEvent, (_, args) =>
        {
            if (args.Key == Key.Escape) { CollapseRequested?.Invoke(); args.Handled = true; }
        }, RoutingStrategies.Tunnel);
    }

    private static Button HeightButton(string name, bool taller)
    {
        var icon = new PathIcon { Width = 12, Height = 7, RenderTransform = new RotateTransform(taller ? 180 : 0) };
        icon.Bind(PathIcon.DataProperty, new DynamicResourceExtension("DropDownChevron"));
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        var button = new Button
        {
            Content = icon,
            Width = 28,
            MinHeight = 26,
            Padding = new Thickness(0),
            Margin = new Thickness(4, 0, 0, 0)
        };
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, new TextBlock { Text = name });
        return button;
    }

    internal void SetHeightActions(bool canIncrease, bool canDecrease)
    {
        var moveToDecrease = increase.IsFocused && !canIncrease;
        var moveToIncrease = decrease.IsFocused && !canDecrease;
        increase.IsEnabled = canIncrease;
        decrease.IsEnabled = canDecrease;
        if (moveToDecrease) { decrease.Focus(NavigationMethod.Tab); }
        if (moveToIncrease) { increase.Focus(NavigationMethod.Tab); }
    }

    private Control BuildRow(MessageFieldRow row)
    {
        var field = row.Field;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(Columns), Margin = new Thickness(2, 0) };
        var (description, value) = row.Cells();
        foreach (var (text, column) in new[] { (row.Name, 0), (description, 1), (value, 2) })
        {
            var cell = new SelectableTextBlock
            {
                Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAccessibilityView(cell, AccessibilityView.Raw);
            if (column == 0 && field.Children != null) { cell.FontWeight = FontWeight.SemiBold; }
            if (column == 2 && field.State != SipLogValueState.Normal)
            {
                cell.FontWeight = FontWeight.SemiBold;
                cell.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(field.State == SipLogValueState.Set ? "InspectorSetBrush" : "InspectorInvalidBrush"));
            }
            Control content = column == 0 && row.IsFlagGroup ? GroupLabel(row, cell) : cell;
            Grid.SetColumn(content, column);
            grid.Children.Add(content);
        }
        var border = new Border { Child = grid, BorderThickness = new Thickness(0, 0, 0, 1) };
        border.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("LineBrush"));
        if (field.Children != null) { border.Bind(Border.BackgroundProperty, new DynamicResourceExtension("InspectorGroupBrush")); }
        else { border.Background = Brushes.Transparent; }
        border.PointerEntered += (_, _) =>
        {
            hoveredRow = border;
            DetailHovered?.Invoke(field);
        };
        border.PointerExited += ClearRowHover;
        border.DetachedFromVisualTree += ClearRowHover;
        return border;
    }

    private void ClearRowHover(object? sender, EventArgs args)
    {
        if (sender != hoveredRow) { return; }
        hoveredRow = null;
        DetailHovered?.Invoke(null);
    }

    private Control GroupLabel(MessageFieldRow row, SelectableTextBlock label)
    {
        var icon = new PathIcon { Width = 10, Height = 6, RenderTransform = new RotateTransform(row.Expanded ? 0 : -90) };
        icon.Bind(PathIcon.DataProperty, new DynamicResourceExtension("DropDownChevron"));
        var button = new Button
        {
            Content = icon, Width = 26, MinHeight = 26, Padding = new Thickness(0), IsTabStop = false,
            BorderThickness = new Thickness(0), Background = Brushes.Transparent
        };
        var action = (row.Expanded ? "Collapse " : "Expand ") + row.Field.Name;
        AutomationProperties.SetName(button, action);
        ToolTip.SetTip(button, action + " (Enter)");
        button.Click += (_, _) => ToggleGroup(row);
        label.Margin = new Thickness(0, 4, 8, 4);
        return new DockPanel { Children = { button, label } };
    }

    private void ToggleGroup(MessageFieldRow row)
    {
        var index = visibleRows.IndexOf(row);
        if (index < 0) { return; }
        var flags = row.Field.Children!;
        if (row.Expanded) { visibleRows.RemoveRange(index + 1, flags.Count); }
        else { visibleRows.InsertRange(index + 1, flags.Select(flag => new MessageFieldRow(flag, row.Depth + 1))); }
        visibleRows[index] = row with { Expanded = !row.Expanded };
        table.SelectedIndex = index;
        table.Focus(NavigationMethod.Tab);
    }

    private void TableKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.KeyModifiers != KeyModifiers.None || table.SelectedItem is not MessageFieldRow row) { return; }
        if (row.IsFlagGroup && (args.Key is Key.Enter or Key.Space || args.Key == (row.Expanded ? Key.Left : Key.Right)))
        {
            args.Handled = true;
            ToggleGroup(row);
        }
        else if (row.Field.IsFlag && args.Key == Key.Left)
        {
            args.Handled = true;
            var index = table.SelectedIndex;
            while (index > 0 && visibleRows[index].Field.IsFlag) { index--; }
            table.SelectedIndex = index;
            table.ScrollIntoView(visibleRows[index]);
        }
    }

    public void ShowMessage(SipLogMessageDetails details, string? messageLabel = null)
    {
        var rows = new List<MessageFieldRow>();
        void Add(IEnumerable<SipLogDetail> fields, int depth)
        {
            foreach (var field in fields)
            {
                rows.Add(new(field, depth));
                if (field.Children != null) { Add(field.Children, depth + 1); }
            }
        }
        Add(details.Fields, 0);
        title.Text = details.Name;
        context.Text = messageLabel;
        metadata.IsVisible = messageLabel != null;
        Rows = rows;
        // Copy table includes every flag even when its group is collapsed.
        visibleRows = new AvaloniaList<MessageFieldRow>(rows.Where(row => !row.Field.IsFlag));
        table.ItemsSource = visibleRows;
        table.SelectedIndex = -1;
        if (rows.Count > 0) { table.ScrollIntoView(rows[0]); }
    }

    internal void FocusProperties()
    {
        // A previously hidden panel needs its template attached before it can receive focus.
        UpdateLayout();
        if (Rows.Count > 0)
        {
            if (table.SelectedIndex < 0) { table.SelectedIndex = 0; }
            if (table.SelectedItem is { } selected) { table.ScrollIntoView(selected); }
        }
        table.Focus(NavigationMethod.Tab);
    }

    public string CopyText()
    {
        var result = new StringBuilder("Field\tDescription\tValue\n");
        foreach (var row in Rows)
        {
            static string Cell(string value) => value.Replace("\t", " ").Replace("\r", "").Replace("\n", " / ");
            result.Append(Cell(row.Name)).Append('\t').Append(Cell(row.Field.Description)).Append('\t').Append(Cell(row.Field.DisplayValue)).AppendLine();
        }
        return result.ToString();
    }
}
