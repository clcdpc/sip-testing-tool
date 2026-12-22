using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Clc.Sip.Desktop.Models;
using Clc.Sip.Desktop.Tests.TestSupport;
using Clc.Sip.Desktop.ViewModels;
using Clc.Sip.Desktop.Views;

namespace Clc.Sip.Desktop.Tests;

public sealed partial class DesktopParityTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task CommandOptionsFitTheMinimumWindowWithoutScrolling(bool dark) => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel { Fields = SessionTestData.SampleFields() };
        model.Preferences.DarkTheme = dark;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            foreach (var size in new[] { new Size(1280, 820), new Size(1060, 720) })
            {
                window.Width = size.Width;
                window.Height = size.Height;
                foreach (var command in CommandChoice.All)
                {
                    model.SelectedCommand = command;
                    Layout(window);
                    var options = window.GetVisualDescendants().OfType<ScrollViewer>()
                        .Single(scroll => scroll.GetVisualDescendants().OfType<CommandOptionsView>().Any());
                    Save(window, $"{(dark ? "dark" : "light")}-{command.Command}-{size.Width}");
                    Assert.IsTrue(options.Extent.Height <= options.Viewport.Height + 1,
                        $"{command.Name} at {size}: options require {options.Extent.Height:0} px but only {options.Viewport.Height:0} px are visible.");
                }
            }
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task DetailsHeightControlsFitWithLongTitlesAtNarrowAndWideSizes(bool dark) => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel();
        model.Preferences.DarkTheme = dark;
        var window = new MainWindow { DataContext = model, Width = 1060, Height = 720 };
        window.Show();
        try
        {
            model.LogDocument.Text = "<-- 42YAA123|";
            Layout(window);
            var columns = ((Grid)window.FindControl<GridSplitter>("CommandMessageDivider")!.Parent!).ColumnDefinitions;
            columns[0].Width = new GridLength(columns[0].MaxWidth);
            window.LogInspection.ExpandMessageAtOffset(0);
            var panel = window.FindControl<MessageFieldsPanel>("MessageFields")!;
            foreach (var size in new[] { new Size(1060, 720), new Size(1280, 820) })
            {
                window.Width = size.Width;
                window.Height = size.Height;
                Layout(window);
                var text = panel.GetVisualDescendants().OfType<TextBlock>().Where(b => b is not SelectableTextBlock);
                var title = text.Single(b => b.Text == "Deposit-account activity response (Polaris)");
                var number = text.Single(b => b.Text == "Received message 1");
                var heading = text.Single(b => b.Text == "Field");
                var buttons = panel.GetVisualDescendants().OfType<Button>().Where(b => Peer(b).GetName() is
                    "Increase details height" or "Decrease details height" or "Copy table" or "Collapse").ToArray();
                Assert.HasCount(4, buttons);
                var top = heading.TranslatePoint(default, panel)!.Value.Y;
                var left = buttons[0].TranslatePoint(default, panel)!.Value.X;
                foreach (var label in new[] { title, number })
                {
                    var end = label.TranslatePoint(new Point(label.Bounds.Width, label.Bounds.Height), panel)!.Value;
                    Assert.IsTrue(end.X <= left && end.Y < top && label.Bounds.Width > 0);
                    Assert.IsFalse(label.TextLayout.TextLines.Any(line => line.HasCollapsed));
                }
                foreach (var button in buttons)
                {
                    var start = button.TranslatePoint(default, panel)!.Value;
                    Assert.IsTrue(start.X >= left && start.Y + button.Bounds.Height < top);
                    left = start.X + button.Bounds.Width;
                    Assert.IsTrue(left <= panel.Bounds.Width && button.Bounds.Width >= 24);
                }
                SaveFrame(window, $"details-height-{dark}-{size.Width}");
                var details = window.FindControl<Grid>("LogContent")!.RowDefinitions[2];
                details.Height = new GridLength(100);
                Layout(window);
                Assert.IsTrue(panel.GetVisualDescendants().OfType<ListBox>().Single().Bounds.Height >= 24);
                details.Height = new GridLength(200);
            }
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task FieldTableHeadersAlignWithTheirCells() => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel();
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            model.AppendTransaction(new() { Message = "2300020261022    083815AOCLC|AAP123|", Response = "24YYYY          00120261022    083815AOCLC|AAP123|" });
            model.AppendTransaction(new() { Message = "9300CNtest|", Response = response });
            foreach (var width in new[] { 1060, 1280, 1600 })
            {
                window.Width = width;
                foreach (var (line, caption) in new[] { (1, "Sent message 1"), (5, "Received message 4") })
                {
                    window.LogInspection.ExpandMessageAtOffset(model.LogDocument.GetLineByNumber(line).Offset);
                    Layout(window);
                    var panel = window.FindControl<MessageFieldsPanel>("MessageFields")!;
                    Assert.IsTrue(panel.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text == caption));
                    var title = line == 1 ? "Patron status request" : "Patron information response";
                    Assert.IsTrue(panel.GetVisualDescendants().OfType<TextBlock>().Any(block => block is not SelectableTextBlock && block.Text == title));
                    var headers = panel.GetVisualDescendants().OfType<TextBlock>()
                        .Where(text => text.Text is "Field" or "Description" or "Value").ToArray();
                    var cells = panel.GetVisualDescendants().OfType<SelectableTextBlock>().Take(3).ToArray();
                    Assert.AreEqual(3, headers.Length);
                    Assert.AreEqual(3, cells.Length);
                    Save(window, $"field-table-alignment-{width}-{line}");
                    for (var i = 0; i < 3; i++)
                    {
                        var headingX = headers[i].TranslatePoint(default, panel)!.Value.X;
                        var cellX = cells[i].TranslatePoint(default, panel)!.Value.X;
                        Assert.AreEqual(cellX, headingX, 1, headers[i].Text + " header is not aligned with its cells.");
                    }
                }
            }
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task NoticeChoiceLabelsAreReadableAndFitTheirEditors() => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel { SelectedCommand = Choice(SipCommand.NoticeUpdate) };
        var window = new MainWindow { DataContext = model, Width = 1060, Height = 720 };
        window.Show();
        try
        {
            foreach (var name in new[] { "NoticeStatusField", "NoticeMediumField", "NoticeTypeField" })
            {
                var field = window.FindControl<ComboBox>(name)!;
                foreach (var item in field.Items)
                {
                    field.SelectedItem = item;
                    Layout(window);
                    var text = field.GetVisualDescendants().OfType<TextBlock>().First(block => !string.IsNullOrEmpty(block.Text));
                    Assert.IsFalse(text.Text!.Contains("OrUnknown", StringComparison.Ordinal) || text.Text.Contains("Delivery", StringComparison.Ordinal) && !text.Text.Contains(' '));
                    Assert.IsTrue(TextWidth(text.Text, text.FontFamily, text.FontSize) <= text.Bounds.Width + 0.5, name + " clips " + text.Text);
                }
            }
            Save(window, "notice-choice-labels");
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task DateEditorTextAndDropDownFitAtNarrowAndWideWorkbenchSizes() => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel { SelectedCommand = Choice(SipCommand.Renew) };
        model.Options.DateText = "2026-11-30 14:23:45";
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            var columns = window.FindControl<ComboBox>("CommandPicker")!.GetVisualAncestors().OfType<Grid>().Last(grid => grid.ColumnDefinitions.Count == 3);
            foreach (var width in new[] { 280, 312, 500 })
            {
                columns.ColumnDefinitions[0].Width = new GridLength(width);
                Layout(window);
                var date = Field<OptionalDateTimeInput>(window, "DateTextField");
                var editor = Field<TextBox>(date, "DateTimeEditor");
                var calendar = Field<Button>(date, "CalendarButton");
                var button = Field<Button>(date, "TimeButton");
                Assert.IsTrue(TextWidth(editor.Text!, editor.FontFamily, editor.FontSize) <= editor.Bounds.Width - editor.Padding.Left - editor.Padding.Right);
                var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), date)!.Value.X;
                Assert.AreEqual(date.Bounds.Width - 1, right, 0.5, "The time button should fill the right edge of the editor.");
                Assert.AreEqual(calendar.Bounds.Size, button.Bounds.Size);
                Assert.AreEqual(calendar.TranslatePoint(new Point(calendar.Bounds.Width, 0), date)!.Value.X,
                    button.TranslatePoint(default, date)!.Value.X, 0.5);
                Assert.AreEqual(editor.Bounds.Height, button.Bounds.Height, 0.5);
            }
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    private static double TextWidth(string text, FontFamily font, double size) =>
        new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(font), size, Brushes.Black).Width;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task CompactEditorsAndActionsCenterTheirContent(bool dark) => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel { Fields = SessionTestData.SampleFields(), SelectedCommand = Choice(SipCommand.Renew) };
        model.Preferences.DarkTheme = dark;
        model.Options.DateText = "2026-11-05 22:31:33";
        var window = new MainWindow { DataContext = model, Width = 1060, Height = 720 };
        window.Show();
        try
        {
            Layout(window);
            foreach (var editor in window.GetVisualDescendants().OfType<TextBox>().Where(editor => editor.IsEffectivelyVisible && !string.IsNullOrEmpty(editor.Text)))
            {
                AssertEditorTextCentered(editor);
            }
            foreach (var choice in window.GetVisualDescendants().OfType<ComboBox>().Where(choice => choice.IsEffectivelyVisible))
            {
                var text = choice.GetVisualDescendants().OfType<TextBlock>().First(block => !string.IsNullOrEmpty(block.Text));
                var center = text.TranslatePoint(new Point(0, text.Bounds.Height / 2), choice)!.Value.Y;
                Assert.AreEqual(choice.Bounds.Height / 2, center, 1, choice.Name + " selection is not vertically centered.");
            }
            foreach (var name in new[] { "ConnectButton", "LoginButton", "ExecuteButton" })
            {
                var button = window.FindControl<Button>(name)!;
                var text = button.GetVisualDescendants().OfType<TextBlock>().Single();
                AssertCentered(text, button);
            }
            var date = Field<OptionalDateTimeInput>(window, "DateTextField");
            foreach (var button in date.GetVisualDescendants().OfType<Button>().Where(button => button.Content is PathIcon))
            {
                AssertCentered((PathIcon)button.Content!, button);
            }
            Save(window, "centered-controls-" + (dark ? "dark" : "light"));
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task EditableDropDownsUseOneFrameWithCenteredContent(bool dark) => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel { Fields = SessionTestData.SampleFields() };
        model.Preferences.DarkTheme = dark;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Layout(window);
            AssertJoinedDropDown(window, "VendorProfileField", "VendorProfileDropDownButton");
            Save(window, "vendor-focused-" + (dark ? "dark" : "light"));
        }
        finally { window.Close(); }

        var settings = new SettingsWindow(new AppPreferences { Defaults = SessionTestData.SampleFields() })
        { RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
        settings.Show();
        try
        {
            Layout(settings);
            AssertJoinedDropDown(settings, "EncodingField", "EncodingDropDownButton");
            Save(settings, "encoding-focused-" + (dark ? "dark" : "light"));
        }
        finally { settings.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    private static void AssertJoinedDropDown(Window window, string fieldName, string buttonName)
    {
        var field = window.FindControl<AutoCompleteBox>(fieldName)!;
        var editor = field.GetVisualDescendants().OfType<TextBox>().Single();
        var background = editor.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_BorderElement");
        var arrow = window.FindControl<Button>(buttonName)!;
        foreach (var focus in new[] { false, true })
        {
            if (focus) { editor.Focus(); }
            foreach (var target in new Control[] { editor, arrow })
            {
                window.MouseMove(target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value);
                Layout(window);
                Assert.AreEqual(field.Bounds.Size, editor.Bounds.Size, fieldName + " editor does not fill the field.");
                Assert.AreEqual(editor.Bounds.Size, background.Bounds.Size, fieldName + " background does not fill the field.");
                var right = arrow.TranslatePoint(new Point(arrow.Bounds.Width, 0), editor)!.Value.X;
                Assert.AreEqual(editor.Bounds.Width - editor.BorderThickness.Right, right, 0.5, fieldName + " arrow is outside the field frame.");
                AssertEditorTextCentered(editor);
                AssertCentered((PathIcon)arrow.Content!, arrow);
            }
        }
    }

    private static void AssertEditorTextCentered(TextBox editor)
    {
        var text = editor.GetVisualDescendants().OfType<TextPresenter>().Single();
        var center = text.TranslatePoint(new Point(0, text.TextLayout.Height / 2), editor)!.Value.Y;
        Assert.AreEqual(editor.Bounds.Height / 2, center, 1, editor.Name + " text is not vertically centered.");
    }

    private static void AssertCentered(Control content, Control field)
    {
        var center = content.TranslatePoint(new Point(content.Bounds.Width / 2, content.Bounds.Height / 2), field)!.Value;
        Assert.AreEqual(field.Bounds.Width / 2, center.X, 1, field.Name + " content is not horizontally centered.");
        Assert.AreEqual(field.Bounds.Height / 2, center.Y, 1, field.Name + " content is not vertically centered.");
    }

    [TestMethod]
    [DataRow(1060)]
    [DataRow(1280)]
    public Task RibbonEditorsAndActionButtonsAlign(int width) => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel { Fields = SessionTestData.SampleFields() };
        var window = new MainWindow { DataContext = model, Width = width };
        window.Show();
        try
        {
            Layout(window);
            var first = window.FindControl<TextBox>("ServerField")!;
            var firstY = first.TranslatePoint(default, window)!.Value.Y;
            foreach (var name in new[] { "PortField", "UsernameField", "PasswordField", "PatronField", "ItemField" })
            {
                var field = window.FindControl<TextBox>(name)!;
                Assert.AreEqual(firstY, field.TranslatePoint(default, window)!.Value.Y, 0.5, name + " is not aligned.");
                Assert.AreEqual(first.Bounds.Height, field.Bounds.Height, 0.5, name + " has a different height.");
            }
            var profile = window.FindControl<AutoCompleteBox>("VendorProfileField")!;
            var location = window.FindControl<TextBox>("LocationCodeField")!;
            Assert.AreEqual(location.TranslatePoint(default, window)!.Value.Y, profile.TranslatePoint(default, window)!.Value.Y, 0.5);
            Assert.AreEqual(location.Bounds.Height, profile.Bounds.Height, 0.5);
            var connect = window.FindControl<Button>("ConnectButton")!;
            var login = window.FindControl<Button>("LoginButton")!;
            Assert.AreEqual(connect.TranslatePoint(default, window)!.Value.Y, login.TranslatePoint(default, window)!.Value.Y, 0.5);
            Assert.AreEqual(connect.Bounds.Size, login.Bounds.Size);
            Save(window, "ribbon-" + width);
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task VendorProfileHasAnEditableDropDownWithoutSubmittingLogin() => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel { Fields = SessionTestData.SampleFields() };
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Layout(window);
            var profile = window.FindControl<AutoCompleteBox>("VendorProfileField")!;
            profile.Text = "CUSTOM";
            window.FindControl<Button>("VendorProfileDropDownButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            Assert.IsTrue(profile.IsDropDownOpen);
            Assert.AreEqual("CUSTOM", profile.Text);
            Assert.AreEqual(0, model.LogDocument.TextLength);
            profile.SelectedItem = "ENVISIONWARE";
            Assert.AreEqual("ENVISIONWARE", model.Fields.VendorProfile);
            profile.IsDropDownOpen = false;
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task DefaultSettingsUseAlignedLabelsAndFitWithoutScrolling(bool dark) => ui.Dispatch(() =>
    {
        var window = new SettingsWindow(new AppPreferences { Defaults = SessionTestData.SampleFields() })
        { RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
        window.Show();
        try
        {
            var encoding = window.FindControl<AutoCompleteBox>("EncodingField")!;
            encoding.Text = "windows-1252";
            Assert.AreEqual("windows-1252", ((AppPreferences)window.DataContext!).EncodingName);
            window.FindControl<Button>("EncodingDropDownButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Layout(window);
            Assert.IsTrue(encoding.IsDropDownOpen);
            encoding.SelectedItem = "ISO-8859-1";
            Assert.AreEqual("ISO-8859-1", ((AppPreferences)window.DataContext!).EncodingName);
            encoding.IsDropDownOpen = false;
            encoding.Text = "UTF-8";
            foreach (var size in new[] { new Size(900, 600), new Size(800, 560) })
            {
                window.Width = size.Width;
                window.Height = size.Height;
                Layout(window);
                var scroll = window.GetVisualDescendants().OfType<ScrollViewer>().Single(viewer => viewer.Content is Grid);
                Save(window, $"settings-{(dark ? "dark" : "light")}-{size.Width}");
                Assert.IsTrue(scroll.Extent.Height <= scroll.Viewport.Height + 1, "Default settings require scrolling.");
                foreach (var row in window.GetVisualDescendants().OfType<OptionalFieldRow>())
                {
                    Assert.IsTrue(row.Field!.Bounds.X > 0, row.Label + " should fit beside its value.");
                    Assert.IsTrue(row.Field.Bounds.Right <= row.Bounds.Width + 0.5);
                }
            }
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    private static void Save(Window window, string name)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, ".git")) && !File.Exists(Path.Combine(root.FullName, ".git"))) { root = root.Parent; }
        var directory = Path.Combine(root?.FullName ?? AppContext.BaseDirectory, "artifacts", "layout-comparison", "avalonia");
        Directory.CreateDirectory(directory);
        using var frame = window.CaptureRenderedFrame();
        Assert.IsNotNull(frame);
        frame.Save(Path.Combine(directory, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }
}
