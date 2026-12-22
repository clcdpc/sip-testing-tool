using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using Clc.Sip.Desktop.Models;
using Clc.Sip.Desktop.ViewModels;
using Clc.Sip.Desktop.Views;

namespace Clc.Sip.Desktop.Tests;

public sealed partial class DesktopParityTests
{
    private const string ChecksumMessage = "--> 9300CNtest|AY1AZ1234";

    private static Point ChecksumPoint(MainWindow window, TextEditor log)
    {
        var view = log.TextArea.TextView;
        var position = new AvaloniaEdit.TextViewPosition(1, ChecksumMessage.IndexOf("AZ", StringComparison.Ordinal) + 1);
        var bottom = view.GetVisualPosition(position, VisualYPosition.LineBottom) - view.ScrollOffset;
        Assert.IsTrue(bottom.Y > 0);
        return view.TranslatePoint(new Point(bottom.X + 2, bottom.Y / 2), window)!.Value;
    }

    [TestMethod]
    [DataRow(0.0, 1.0)]
    [DataRow(1.5, 1.0)]
    [DataRow(6.0, 1.0)]
    [DataRow(12.25, 1.0)]
    [DataRow(6.0, 1.25)]
    [DataRow(6.0, 1.5)]
    public Task FieldHelpTouchesTheVisibleChecksumInBothDirections(double offset, double scale) => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel();
        model.LogDocument.Text = string.Join("\n", Enumerable.Repeat(ChecksumMessage, 80));
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            window.SetRenderScaling(scale);
            Layout(window);
            var log = window.FindControl<TextEditor>("MessageLog")!;
            var view = log.TextArea.TextView;
            var scroll = log.TextArea.GetVisualAncestors().OfType<ScrollViewer>().First();
            scroll.Offset = new Vector(0, offset);
            Layout(window);
            Assert.AreEqual(offset, view.VerticalOffset, 0.01);
            var trigger = ChecksumPoint(window, log);
            window.MouseMove(trigger);
            Layout(window);
            var help = FieldHelp(window);
            Assert.IsNotNull(help);
            Assert.AreEqual("AZ", window.LogInspection.HoveredField?.Identifier);
            var center = help.TranslatePoint(new Rect(help.Bounds.Size).Center, window)!.Value;
            var steps = (int)Math.Ceiling(Math.Abs(center.Y - trigger.Y) * 4);
            for (var i = 0; i <= 2 * steps; i++)
            {
                var fraction = 1 - Math.Abs(steps - i) / (double)steps;
                var point = new Point(trigger.X, trigger.Y + (center.Y - trigger.Y) * fraction);
                window.MouseMove(point);
                Assert.AreSame(help, FieldHelp(window), $"Lost help at {point} on step {i}.");
                if (i == steps) { Assert.IsTrue(help.IsPointerOver); }
            }
            Assert.IsTrue(view.IsPointerOver);
            window.MouseMove(trigger + new Vector(100, 0));
            Assert.IsNull(FieldHelp(window));
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [DataRow("collapse")]
    [DataRow("expand")]
    [DataRow("resize")]
    [DataRow("scroll")]
    [DataRow("divider")]
    public Task FieldHelpStaysDismissedWhileLayoutKeepsTheSameTrigger(string change) => CheckFieldHelpLayout(change, true);

    [TestMethod]
    [DataRow("collapse")]
    [DataRow("expand")]
    [DataRow("resize")]
    [DataRow("scroll")]
    [DataRow("divider")]
    public Task FieldHelpStaysOpenWhileLayoutKeepsTheSameTrigger(string change) => CheckFieldHelpLayout(change, false);

    private static Task CheckFieldHelpLayout(string change, bool dismiss) => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel();
        model.LogDocument.Text = string.Join("\n", Enumerable.Repeat(ChecksumMessage, 80));
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Layout(window);
            var log = window.FindControl<TextEditor>("MessageLog")!;
            var details = window.FindControl<MessageFieldsPanel>("MessageFields")!;
            var scroll = log.TextArea.GetVisualAncestors().OfType<ScrollViewer>().First();
            var divider = window.FindControl<GridSplitter>("InspectorDivider")!;
            if (change is "collapse" or "divider")
            {
                window.LogInspection.ExpandMessageAtOffset(0);
                Layout(window);
                Assert.IsTrue(details.IsKeyboardFocusWithin);
                if (change == "divider") { Assert.IsTrue(divider.Focus(NavigationMethod.Tab)); }
            }
            else { Assert.IsTrue(window.FindControl<TextBox>("ServerField")!.Focus()); }
            var trigger = ChecksumPoint(window, log);
            var height = log.Bounds.Height;
            window.MouseMove(trigger);
            Layout(window);
            var help = FieldHelp(window);
            Assert.IsNotNull(help);
            if (dismiss)
            {
                Press(window, Key.Escape);
                Layout(window);
                Assert.IsNull(FieldHelp(window));
                if (change == "collapse") { Assert.IsFalse(details.IsVisible); }
            }
            else if (change == "collapse") { window.LogInspection.Collapse(); }
            if (change == "expand") { window.LogInspection.ExpandMessageAtOffset(0); }
            if (change == "resize") { window.Height += 60; }
            if (change == "scroll") { scroll.Offset = new Vector(0, 2); }
            if (change == "divider")
            {
                Press(window, Key.Up);
                Layout(window);
                Assert.IsTrue(divider.IsFocused && log.Bounds.Height < height);
                Assert.AreSame(dismiss ? null : help, FieldHelp(window));
                Press(window, Key.Down);
            }
            Layout(window);
            if (change == "scroll") { Assert.AreEqual(2, log.VerticalOffset, 0.01); }
            else if (change == "expand") { Assert.IsTrue(details.IsVisible && log.Bounds.Height < height); }
            else if (change == "divider")
            {
                Assert.IsTrue(divider.IsFocused);
                Assert.AreEqual(height, log.Bounds.Height, 1);
            }
            else { Assert.IsTrue(log.Bounds.Height > height); }
            Assert.AreSame(dismiss ? null : help, FieldHelp(window));
            window.MouseMove(trigger + new Vector(2, 0));
            Layout(window);
            Assert.AreSame(dismiss ? null : help, FieldHelp(window));
            window.MouseMove(trigger + new Vector(100, 0));
            Assert.IsNull(FieldHelp(window));
            window.MouseMove(trigger);
            Assert.AreEqual("AZ", window.LogInspection.HoveredField?.Identifier);
            Assert.IsNotNull(FieldHelp(window));
            Press(window, Key.Escape);
            window.MouseMove(trigger - new Vector(12, 0));
            Assert.AreEqual("AY", window.LogInspection.HoveredField?.Identifier);
            window.MouseMove(trigger);
            Assert.IsNotNull(FieldHelp(window));
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task FieldHelpFollowsTheSameRowUntilItsFieldIsReplaced() => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel();
        model.LogDocument.Text = string.Join("\n", Enumerable.Repeat(ChecksumMessage, 80));
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            window.SetRenderScaling(1.5);
            Layout(window);
            var log = window.FindControl<TextEditor>("MessageLog")!;
            var scroll = log.TextArea.GetVisualAncestors().OfType<ScrollViewer>().First();
            var trigger = ChecksumPoint(window, log) + new Vector(0, log.TextArea.TextView.DefaultLineHeight);
            window.MouseMove(trigger);
            Layout(window);
            var help = FieldHelp(window);
            Assert.IsNotNull(help);
            var field = window.LogInspection.HoveredField;
            Assert.IsNotNull(field);
            Assert.AreEqual("AZ", field.Identifier);
            var top = help.Bounds.Top;
            scroll.Offset = new Vector(0, 4);
            Layout(window);
            Assert.AreSame(help, FieldHelp(window));
            Assert.AreEqual(top - 4, help.Bounds.Top, 0.01);
            Assert.AreEqual(field, window.LogInspection.HoveredField);
            window.MouseMove(help.TranslatePoint(new Rect(help.Bounds.Size).Center, window)!.Value);
            window.Height += 60;
            Layout(window);
            Assert.IsTrue(help.IsPointerOver);
            Assert.AreSame(help, FieldHelp(window));
            model.LogDocument.Replace(field.Offset, 2, "AA");
            Layout(window);
            Assert.IsNull(FieldHelp(window));
            Assert.IsNull(window.LogInspection.HoveredField);
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task FieldHelpCanReopenAfterTheTriggerLeavesTheViewport(bool dismiss) => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel();
        model.LogDocument.Text = string.Join("\n", Enumerable.Repeat(ChecksumMessage, 80));
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Layout(window);
            var log = window.FindControl<TextEditor>("MessageLog")!;
            var scroll = log.TextArea.GetVisualAncestors().OfType<ScrollViewer>().First();
            var trigger = ChecksumPoint(window, log);
            window.MouseMove(trigger);
            Layout(window);
            Assert.IsNotNull(FieldHelp(window));
            if (dismiss)
            {
                Press(window, Key.Escape);
                Assert.IsNull(FieldHelp(window));
            }
            scroll.Offset = new Vector(0, 100);
            Layout(window);
            Assert.IsTrue(log.VerticalOffset > log.TextArea.TextView.DefaultLineHeight);
            Assert.IsNull(FieldHelp(window));
            log.ScrollToHome();
            Layout(window);
            window.MouseMove(trigger + new Vector(2, 0));
            Assert.IsNotNull(FieldHelp(window));
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task FieldHelpDismissesWithoutMovingFocusFromClosedSettingsHeader() => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel();
        model.LogDocument.Text = ChecksumMessage;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Layout(window);
            var settings = window.FindControl<MenuItem>("SettingsMenuItem")!;
            Assert.IsTrue(window.FindControl<TextBox>("ServerField")!.Focus());
            Press(window, Key.Tab, RawInputModifiers.Shift);
            Layout(window);
            Assert.IsTrue(settings.IsFocused);
            Assert.IsFalse(window.FindControl<Menu>("MainMenu")!.IsOpen);
            window.MouseMove(ChecksumPoint(window, window.FindControl<TextEditor>("MessageLog")!));
            Layout(window);
            Assert.IsNotNull(FieldHelp(window));
            Press(window, Key.Escape);
            Layout(window);
            Assert.IsNull(FieldHelp(window));
            Assert.IsTrue(settings.IsFocused);
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [DataRow(SipCommand.NoticeUpdate)]
    [DataRow(SipCommand.Checkout)]
    [DataRow(SipCommand.Checkin)]
    [DataRow(SipCommand.Renew)]
    public Task FieldHelpDismissesFromDateEditorWithoutLosingFocusOrRollback(SipCommand command) => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel { SelectedCommand = Choice(command) };
        model.LogDocument.Text = ChecksumMessage;
        const string valid = "2026-11-04 09:15:30";
        model.Options.DateText = valid;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Layout(window);
            var date = Field<OptionalDateTimeInput>(window, command == SipCommand.NoticeUpdate ? "NoticeDateField" : "DateTextField");
            Assert.IsTrue(date.Editor.Focus());
            var trigger = ChecksumPoint(window, window.FindControl<TextEditor>("MessageLog")!);
            foreach (var entry in new[] { valid, "2026-11-", "2026-11-31 09:15:30" })
            {
                date.Editor.Text = entry;
                window.MouseMove(trigger);
                Layout(window);
                Assert.AreEqual(entry, model.Options.DateText);
                Assert.AreEqual("AZ", window.LogInspection.HoveredField?.Identifier);
                Assert.IsNotNull(FieldHelp(window));
                Press(window, Key.Escape);
                Layout(window);
                Assert.AreEqual(valid, model.Options.DateText);
                Assert.AreEqual(valid, date.Editor.Text);
                Assert.IsTrue(date.Editor.IsFocused);
                Assert.IsNull(FieldHelp(window));
                window.MouseMove(trigger + new Vector(2, 0));
                Assert.IsNull(FieldHelp(window));
                window.MouseMove(trigger + new Vector(100, 0));
            }
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task FieldHelpLeavesEscapeAndPartialEntryToDatePicker(bool calendar) => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel { SelectedCommand = Choice(SipCommand.NoticeUpdate) };
        model.LogDocument.Text = ChecksumMessage;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Layout(window);
            var date = Field<OptionalDateTimeInput>(window, "NoticeDateField");
            Assert.IsTrue(date.Editor.Focus());
            date.Editor.Text = "2026-11-";
            if (calendar) { Press(window, Key.F4); }
            else { OpenTimePicker(date); }
            Layout(window);
            var picker = calendar ? CalendarFlyout(date) : TimeFlyout(date);
            Assert.IsTrue(picker.IsOpen);
            window.LogInspection.InspectOffset(ChecksumMessage.IndexOf("AZ", StringComparison.Ordinal));
            Layout(window);
            var help = FieldHelp(window);
            Assert.IsNotNull(help);
            var root = TopLevel.GetTopLevel((Control)picker.Content!)!;
            root.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            root.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Layout(window);
            Assert.IsFalse(picker.IsOpen);
            Assert.AreEqual("2026-11-", model.Options.DateText);
            Assert.AreSame(help, FieldHelp(window));
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [DataRow("menu")]
    [DataRow("dropdown")]
    [DataRow("context")]
    public Task FieldHelpLeavesEscapeToOpenControls(string owner) => ui.Dispatch(() =>
    {
        using var model = new MainWindowViewModel();
        model.LogDocument.Text = ChecksumMessage;
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Layout(window);
            var log = window.FindControl<TextEditor>("MessageLog")!;
            var settings = window.FindControl<MenuItem>("SettingsMenuItem")!;
            var picker = window.FindControl<ComboBox>("CommandPicker")!;
            if (owner == "menu")
            {
                Assert.IsTrue(settings.Focus(NavigationMethod.Tab));
                Press(window, Key.Down);
            }
            else if (owner == "dropdown")
            {
                Assert.IsTrue(picker.Focus());
                Press(window, Key.Down, RawInputModifiers.Alt);
            }
            else
            {
                log.ContextMenu!.Open(log);
                Layout(window);
                Assert.IsTrue(log.ContextMenu.Items.OfType<MenuItem>().Single(item => item.Name == "InspectLogMenuItem").Focus());
            }
            Layout(window);
            bool IsOpen() => owner == "menu" ? settings.IsSubMenuOpen :
                owner == "dropdown" ? picker.IsDropDownOpen : log.ContextMenu!.IsOpen;
            Assert.IsTrue(IsOpen());
            // The popup's light-dismiss layer intercepts pointer input. Show help
            // through the inspector, then route Escape through the focused control.
            window.LogInspection.InspectOffset(ChecksumMessage.IndexOf("AZ", StringComparison.Ordinal));
            Layout(window);
            var help = FieldHelp(window);
            Assert.IsNotNull(help);
            Assert.IsTrue(IsOpen());
            Press(window, Key.Escape);
            Layout(window);
            Assert.IsFalse(IsOpen());
            Assert.AreSame(help, FieldHelp(window));
        }
        finally { window.Close(); }
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
}
