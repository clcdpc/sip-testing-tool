using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Clc.Sip.Desktop.Models;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Clc.Sip.Desktop.Services;
using Clc.Sip.Desktop.ViewModels;

namespace Clc.Sip.Desktop.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? model;
    private DispatcherOperation? pendingLogScroll;
    private readonly SipLogColorizer colorizer = new();
    private readonly HashSet<Key> shortcutKeysDown = [];
    private readonly List<IRelayCommand> actionCommands = [];
    private readonly AsyncRelayCommand exportLogCommand;
    private bool filePickerOpen;
    private readonly FieldValidationAccessibility fieldValidation;
    private Control? focusBeforeValidation;
    public SipLogInspector LogInspection { get; }
    private MainWindowViewModel Model => (MainWindowViewModel)DataContext!;

    public MainWindow() : this(new DesktopShortcuts(OperatingSystem.IsMacOS())) { }

    internal MainWindow(DesktopShortcuts shortcuts)
    {
        InitializeComponent();
        fieldValidation = new FieldValidationAccessibility(() => { if (model != null) { model.ErrorMessage = null; } });
        // Create the peer before the first message so its Text/Name change notifications
        // are available even when the banner was initially hidden.
        ControlAutomationPeer.CreatePeerForElement(OperationMessageText);
        AccessibilityAnnouncement.IsVisible = OperatingSystem.IsWindows();
        ControlAutomationPeer.CreatePeerForElement(AccessibilityAnnouncement);
        MessageLog.TextArea.Bind(AutomationProperties.NameProperty, MessageLog.GetObservable(AutomationProperties.NameProperty));
        NoticeStatusField.ItemTemplate = NoticeMediumField.ItemTemplate = NoticeTypeField.ItemTemplate =
            new FuncDataTemplate<Enum>((value, _) => new TextBlock { Text = Regex.Replace(value.ToString(), "(?<!^)([A-Z][a-z])", " $1") });
        AddHandler(KeyDownEvent, SessionKeyDown, RoutingStrategies.Tunnel);
        LogInspection = new SipLogInspector(MessageLog, MessageFields);
        // Let menus, dropdowns and editors handle Escape before dismissing unrelated hover help.
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && args.KeyModifiers == KeyModifiers.None && WindowActionsAvailable && !MainMenu.IsOpen)
            {
                LogInspection.DismissHelp();
            }
        };
        LogInspection.FocusFallbackRequested += () => ClearLogButton.Focus(NavigationMethod.Tab);
        exportLogCommand = new AsyncRelayCommand(() => ExportLogAsync(), () => WindowActionsAvailable);
        ConfigureShortcuts(shortcuts);
        Opened += (_, _) => { ConfigureLogSearch(); RefreshActionCommands(); };
        AddHandler(KeyUpEvent, (_, args) => shortcutKeysDown.Remove(args.Key), RoutingStrategies.Tunnel, handledEventsToo: true);
        // A key released in another window will not send KeyUp to this one.
        Deactivated += (_, _) =>
        {
            LogInspection.DismissHelp();
            if (!confirmationOpen) { shortcutKeysDown.Clear(); }
        };
        PropertyChanged += (_, args) =>
        {
            if (args.Property == ActualThemeVariantProperty) { RefreshLogTheme(); }
        };
        LogContent.RowDefinitions[0].MinHeight = 100;
        // Thumb starts a drag on right press too. Leave release to the native context menu.
        InspectorDivider.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (args.GetCurrentPoint(InspectorDivider).Properties.IsRightButtonPressed) { args.Handled = true; }
        }, RoutingStrategies.Tunnel);
        DetailsHeightMenu.Opening += (_, args) => args.Cancel = !WindowActionsAvailable;
        IncreaseDetailsHeightItem.Click += (_, _) => AdjustDetailsHeight(true);
        DecreaseDetailsHeightItem.Click += (_, _) => AdjustDetailsHeight(false);
        ResetDetailsHeightItem.Click += (_, _) => ResetDetailsHeight();
        // A grid row can reach its limit without changing the panel's pixel-rounded bounds.
        LogContent.LayoutUpdated += (_, _) => UpdateDetailsLimits();
        LogInspection.ExpansionChanged += expanded =>
        {
            LogContent.RowDefinitions[2].MinHeight = expanded ? 100 : 0;
            if (expanded && !MessageFields.IsVisible)
            {
                LogContent.RowDefinitions[1].Height = new GridLength(6);
                ResetDetailsHeight();
            }
            if (!expanded)
            {
                DetailsHeightMenu.Close();
                LogContent.RowDefinitions[1].Height = new GridLength(0);
                LogContent.RowDefinitions[2].Height = new GridLength(0);
            }
            InspectorDivider.IsVisible = MessageFields.IsVisible = expanded;
        };
        MessageLog.Options.AllowScrollBelowDocument = false;
        MessageLog.Options.EnableEmailHyperlinks = false;
        MessageLog.TextArea.TextView.LineTransformers.Add(colorizer);
        DataContextChanged += (_, _) =>
        {
            fieldValidation.Clear();
            focusBeforeValidation = null;
            if (model != null)
            {
                model.PropertyChanging -= ModelAccessibilityChanging;
                model.PropertyChanged -= ModelAccessibilityChanged;
                model.TransactionAppended -= QueueLogScroll;
                CancelLogScroll();
                model.ThemeChanged -= ApplyTheme;
                model.ValidationFailed -= FocusInvalidField;
                model.ExecuteCommand.CanExecuteChanged -= ExecuteAvailabilityChanged;
                model.ConnectCommand.CanExecuteChanged -= ExecuteAvailabilityChanged;
                model.LoginCommand.CanExecuteChanged -= ExecuteAvailabilityChanged;
                model.ResetOptionsCommand.CanExecuteChanged -= ExecuteAvailabilityChanged;
                model.LogDocument.TextChanged -= LogTextChanged;
            }
            model = DataContext as MainWindowViewModel;
            if (model != null)
            {
                model.PropertyChanging += ModelAccessibilityChanging;
                model.PropertyChanged += ModelAccessibilityChanged;
                model.TransactionAppended += QueueLogScroll;
                model.ThemeChanged += ApplyTheme;
                model.ValidationFailed += FocusInvalidField;
                model.ExecuteCommand.CanExecuteChanged += ExecuteAvailabilityChanged;
                model.ConnectCommand.CanExecuteChanged += ExecuteAvailabilityChanged;
                model.LoginCommand.CanExecuteChanged += ExecuteAvailabilityChanged;
                model.ResetOptionsCommand.CanExecuteChanged += ExecuteAvailabilityChanged;
                model.LogDocument.TextChanged += LogTextChanged;
                ApplyTheme();
            }
            RefreshActionCommands();
        };
        Closed += (_, _) =>
        {
            fieldValidation.Clear();
            focusBeforeValidation = null;
            LogInspection.Dispose();
            if (model != null)
            {
                model.PropertyChanging -= ModelAccessibilityChanging;
                model.PropertyChanged -= ModelAccessibilityChanged;
                model.TransactionAppended -= QueueLogScroll;
                CancelLogScroll();
                model.ThemeChanged -= ApplyTheme;
                model.ValidationFailed -= FocusInvalidField;
                model.ExecuteCommand.CanExecuteChanged -= ExecuteAvailabilityChanged;
                model.ConnectCommand.CanExecuteChanged -= ExecuteAvailabilityChanged;
                model.LoginCommand.CanExecuteChanged -= ExecuteAvailabilityChanged;
                model.ResetOptionsCommand.CanExecuteChanged -= ExecuteAvailabilityChanged;
                model.LogDocument.TextChanged -= LogTextChanged;
                model.Dispose();
            }
        };
    }

    private void QueueLogScroll()
    {
        if (MessageLog.SearchPanel?.IsOpened == true) { return; }

        // A burst only needs the final viewport measured before rendering.
        pendingLogScroll ??= Dispatcher.UIThread.InvokeAsync(ScrollLog, DispatcherPriority.Render);
    }

    private void CancelLogScroll()
    {
        pendingLogScroll?.Abort();
        pendingLogScroll = null;
    }

    private void ScrollLog()
    {
        pendingLogScroll = null;
        if (MessageLog.SearchPanel?.IsOpened == true) { return; }

        // ScrollTo measures the wrapped lines that fill the last viewport.
        // ScrollToEnd alone uses estimated heights for offscreen messages.
        var last = MessageLog.Document.GetLineByNumber(MessageLog.Document.LineCount);
        MessageLog.ScrollTo(last.LineNumber, last.Length + 1, AvaloniaEdit.Rendering.VisualYPosition.LineBottom,
            MessageLog.TextArea.TextView.Bounds.Height, 0);
        MessageLog.ScrollToEnd();
    }

    private void ResetDetailsHeight()
    {
        var details = LogContent.RowDefinitions[2];
        var height = Math.Clamp(LogContent.Bounds.Height * 0.45, 150, 260);
        details.Height = new GridLength(Math.Clamp(height, details.MinHeight, MaximumDetailsHeight()));
    }

    private double MaximumDetailsHeight()
    {
        var rows = LogContent.RowDefinitions;
        var details = rows[2];
        // The grid can distribute a fractional pixel differently as the split moves.
        // Compute the constraint from the fixed divider size, independent of that split.
        var divider = LayoutHelper.RoundLayoutValue(rows[1].Height.Value, RenderScaling);
        return Math.Max(details.MinHeight, LogContent.Bounds.Height - divider - rows[0].MinHeight);
    }

    private void UpdateDetailsLimits()
    {
        if (!MessageFields.IsVisible) { return; }
        var details = LogContent.RowDefinitions[2];
        details.MaxHeight = MaximumDetailsHeight();
        var scale = RenderScaling;
        // Round each position as the grid does. Subtracting logical heights first can
        // turn a half-pixel tie into apparent movement at an exhausted limit.
        var height = Math.Round(details.ActualHeight * scale);
        IncreaseDetailsHeightItem.IsEnabled = height < Math.Round(details.MaxHeight * scale);
        DecreaseDetailsHeightItem.IsEnabled = height > Math.Round(details.MinHeight * scale);
    }

    private void AdjustDetailsHeight(bool increase)
    {
        var details = LogContent.RowDefinitions[2];
        var step = 4 * InspectorDivider.KeyboardIncrement;
        details.Height = new GridLength(Math.Clamp(details.ActualHeight + (increase ? step : -step), details.MinHeight, details.MaxHeight));
    }

    private bool WindowActionsAvailable => !filePickerOpen && CanShowConfirmation;

    private bool CanShowConfirmation => IsEffectivelyEnabled && IsEffectivelyVisible && !confirmationOpen
        && !OwnedWindows.Any(window => window.IsVisible && window.IsDialog);

    private void RefreshActionCommands()
    {
        foreach (var command in actionCommands) { command.NotifyCanExecuteChanged(); }
    }

    private void ExecuteAvailabilityChanged(object? sender, EventArgs args) => RefreshActionCommands();

    private void SetFilePickerOpen(bool open)
    {
        filePickerOpen = open;
        RefreshActionCommands();
    }

    private void ConfigureShortcuts(DesktopShortcuts shortcuts)
    {
        var execute = new AsyncRelayCommand(() => RunSessionCommandAsync(current => current.ExecuteCommand),
            () => WindowActionsAvailable && model?.ExecuteCommand.CanExecute(null) == true);
        actionCommands.Add(execute);
        actionCommands.Add(exportLogCommand);
        BindFileAction(ExportRawLogMenuItem, () => ExportLogAsync(includeCredentials: true));
        BindFileAction(ImportSettingsMenuItem, ImportSettingsAsync);
        BindFileAction(ExportSettingsMenuItem, () => ExportSettingsAsync());
        BindFileAction(ExportCredentialsMenuItem, () => ExportSettingsAsync(includeCredentials: true));
        ExecuteButton.Command = ExecuteMenuItem.Command = execute;
        ExecuteMenuItem.InputGesture = shortcuts.Execute;
        AddShortcut(shortcuts.Execute, () => execute);
        AddFocusShortcut(shortcuts.FocusCommand, CommandPicker, FocusCommandMenuItem);
        AddFocusShortcut(shortcuts.FocusPatron, PatronField, FocusPatronMenuItem);
        AddFocusShortcut(shortcuts.FocusItem, ItemField, FocusItemMenuItem);
        AddFocusShortcut(shortcuts.FocusServer, ServerField, FocusServerMenuItem);
        var theme = new AsyncRelayCommand(async () =>
        {
            if (WindowActionsAvailable && model?.ToggleThemeCommand.CanExecute(null) == true)
            {
                await model.ToggleThemeCommand.ExecuteAsync(null);
            }
        }, () => WindowActionsAvailable && model?.ToggleThemeCommand.CanExecute(null) == true);
        actionCommands.Add(theme);
        DarkModeMenuItem.Command = theme;
        AddShortcut(shortcuts.ToggleTheme, () => theme);
        AddShortcut(shortcuts.ExportLog, () => exportLogCommand);
        ConfigureAdditionalActions(shortcuts);

        var focusMessages = new RelayCommand(() =>
        {
            if (WindowActionsAvailable && CanFocusInput(MessageLog)) { LogInspection.FocusMessages(); }
        }, () => WindowActionsAvailable && CanFocusInput(MessageLog));
        actionCommands.Add(focusMessages);
        FocusMessagesMenuItem.Command = focusMessages;
        AddShortcut(shortcuts.FocusMessages, () => FocusMessagesMenuItem.Command, suppressRepeat: false);
        FocusMessagesMenuItem.InputGesture = shortcuts.FocusMessages;
        DarkModeMenuItem.InputGesture = shortcuts.ToggleTheme;
        SetActionTip(DarkModeMenuItem, "Toggle dark mode", shortcuts.ToggleTheme);
        ExportLogButton.Command = ExportLogMenuItem.Command = exportLogCommand;
        ExportLogMenuItem.InputGesture = shortcuts.ExportLog;
        FocusMessagesHint.Text = DesktopShortcuts.Label(shortcuts.FocusMessages) + " to focus";
        FocusCommandHint.Text = DesktopShortcuts.Label(shortcuts.FocusCommand);
        ExecuteButton.Bind(ContentControl.ContentProperty, new Binding(nameof(MainWindowViewModel.ExecuteLabel))
        {
            StringFormat = "{0} (" + DesktopShortcuts.Label(shortcuts.Execute) + ")"
        });

        SetActionTip(ExecuteButton, "Execute selected SIP command", shortcuts.Execute);
        SetActionTip(CommandPicker, "Focus SIP command dropdown", shortcuts.FocusCommand);
        SetFieldTip(PatronField, PatronLabel, "patron barcode", shortcuts.FocusPatron);
        SetFieldTip(ItemField, ItemLabel, "item barcode", shortcuts.FocusItem);
        SetFieldTip(ServerField, ServerLabel, "server address", shortcuts.FocusServer);
        SetActionTip(ExportLogButton, "Export message log", shortcuts.ExportLog);
        // Effective enabled state propagates to each input. Visibility also depends on
        // its ancestors, so refresh availability when any of those are shown or hidden.
        foreach (var visual in new Control[] { CommandPicker, ServerField, UsernameField, PatronField, ItemField, MessageLog }
            .SelectMany(control => control.GetVisualAncestors().Prepend(control)).Distinct())
        {
            visual.PropertyChanged += (_, args) =>
            {
                if (args.Property == IsEffectivelyEnabledProperty || args.Property == IsVisibleProperty)
                {
                    RefreshActionCommands();
                    // Visibility and modal ownership finish propagating after the property event.
                    Avalonia.Threading.Dispatcher.UIThread.Post(RefreshActionCommands);
                }
            };
        }
    }

    private static void SetFieldTip(Control field, Control label, string name, KeyGesture gesture)
    {
        var tip = "Focus and select " + name + " (" + DesktopShortcuts.Label(gesture) + ")";
        ToolTip.SetTip(field, tip);
        AutomationProperties.SetHelpText(field, "Shortcut: " + DesktopShortcuts.Label(gesture));
        ToolTip.SetTip(label, tip);
    }

    private void AddFocusShortcut(KeyGesture gesture, Control control, MenuItem menu)
    {
        var command = new RelayCommand(() => FocusInput(control), () => WindowActionsAvailable && CanFocusInput(control));
        actionCommands.Add(command);
        menu.Command = command;
        menu.InputGesture = gesture;
        AddShortcut(gesture, () => command, suppressRepeat: false);
    }

    private void AddShortcut(KeyGesture gesture, Func<ICommand?> command, bool suppressRepeat = true, Func<bool>? canHandle = null)
    {
        KeyBindings.Add(new KeyBinding
        {
            Gesture = gesture,
            Command = new RelayCommand(() =>
            {
                // KeyBinding handles KeyDown before routed handlers. Latch here, even if the
                // underlying command is disabled, so a held key cannot run it when it becomes enabled.
                if (!WindowActionsAvailable || (suppressRepeat && !shortcutKeysDown.Add(gesture.Key))) { return; }
                var action = command();
                if (action?.CanExecute(null) == true) { action.Execute(null); }
            }, () => !DetailsHeightMenu.IsOpen && (canHandle?.Invoke() ?? true))
        });
    }

    private async Task RunSessionCommandAsync(Func<MainWindowViewModel, IAsyncRelayCommand> selectCommand)
    {
        var current = model;
        if (!WindowActionsAvailable || current == null) { return; }
        var command = selectCommand(current);
        if (!command.CanExecute(null)) { return; }
        var focused = FocusManager.GetFocusedElement() as Control;
        await command.ExecuteAsync(null);
        // Busy state disables inputs and clears their focus. Restore it only if neither
        // validation nor the user has focused something else while the request was running.
        if (ReferenceEquals(current, model) && !current.HasErrorOtherThanRecovery && WindowActionsAvailable && IsActive
            && FocusManager.GetFocusedElement() == null && focused?.IsEffectivelyEnabled == true && focused.IsEffectivelyVisible)
        {
            focused.Focus();
        }
    }

    private static bool CanFocusInput(Control control) => control.IsEffectivelyEnabled && control.IsEffectivelyVisible;

    private void FocusInput(Control control)
    {
        if (!WindowActionsAvailable || !CanFocusInput(control) || !control.Focus()) { return; }
        if (control is TextBox text) { text.SelectAll(); }
    }

    private void VendorProfiles_Click(object? sender, RoutedEventArgs args)
    {
        var open = !VendorProfileField.IsDropDownOpen;
        VendorProfileField.Focus();
        VendorProfileField.IsDropDownOpen = open;
    }

    private async void SessionKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && args.KeyModifiers == KeyModifiers.None)
        {
            if (!WindowActionsAvailable) { args.Handled = true; return; }
            if (MainMenu.IsOpen || MessageLog.ContextMenu?.IsOpen == true || DetailsHeightMenu.IsOpen) { return; }
            // A closed menu header consumes Escape before it bubbles to the window.
            if (MainMenu.IsKeyboardFocusWithin || MessageFields.IsKeyboardFocusWithin || MessageLog.IsKeyboardFocusWithin)
            {
                LogInspection.DismissHelp();
            }
            if (MessageLog.IsKeyboardFocusWithin)
            {
                if (MessageLog.SearchPanel?.IsOpened == true)
                {
                    args.Handled = true;
                    CloseLogSearch();
                }
                else { LogInspection.ClearPin(); }
            }
        }
        if (!WindowActionsAvailable) { return; }
        if (args.Key != Key.Enter || args.KeyModifiers != KeyModifiers.None || args.Source is not Control source || source is Button) { return; }
        var ancestors = source.GetVisualAncestors().Prepend(source).ToArray();
        Button? button = ancestors.Contains(ConnectionGroup) ? ConnectButton :
            ancestors.Contains(LoginGroup) || source.Name is "UidAlgorithmField" or "PwdAlgorithmField" ? LoginButton : null;
        if (button == null || (ancestors.Contains(VendorProfileField) && VendorProfileField.IsDropDownOpen)) { return; }
        args.Handled = true;
        if (button.Command is not IAsyncRelayCommand command || !command.CanExecute(null)) { return; }
        button.Focus();
        await command.ExecuteAsync(null);
        if (!Model.HasErrorOtherThanRecovery) { button.Focus(); }
    }

    private void FocusInvalidField(string property)
    {
        var control = property == nameof(Models.CommandOptions.DateText) && Model.IsNotice ? NoticeDateField :
            this.GetVisualDescendants().OfType<Control>().FirstOrDefault(field => field.Name == property + "Field");
        if (control == null || !control.IsEffectivelyVisible)
        {
            // Login can run independently of the picker. Keep its selection when an
            // algorithm option is hidden, and direct the user to the relevant credentials.
            control = property switch
            {
                nameof(Models.CommandOptions.UidAlgorithm) => UsernameField,
                nameof(Models.CommandOptions.PwdAlgorithm) => PasswordField,
                _ => control
            };
        }
        if (control != null && !string.IsNullOrEmpty(Model.ErrorMessage)) { fieldValidation.Show(control, Model.ErrorMessage, focusBeforeValidation); }
        focusBeforeValidation = null;
        control?.BringIntoView();
        if (control is OptionalDateTimeInput date) { date.FocusEditor(); }
        else if (control != null)
        {
            control.Focus();
            if (control is TextBox text) { text.SelectAll(); }
        }
    }

    private void ModelAccessibilityChanging(object? sender, PropertyChangingEventArgs args)
    {
        // Busy bindings briefly disable inputs before validation restores focus.
        // Remember the user's editor before that transient loss so an identical
        // error still announces when native focus remains on the same element.
        if (args.PropertyName == nameof(MainWindowViewModel.IsBusy) && model?.IsBusy == false)
        {
            focusBeforeValidation = FocusManager.GetFocusedElement() as Control;
        }
    }

    private void ModelAccessibilityChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainWindowViewModel.ErrorMessage)) { fieldValidation.Clear(); }
    }

    private void ApplyTheme()
    {
        if (Application.Current != null)
        {
            Application.Current.RequestedThemeVariant = Model.Preferences.DarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
        }

        RefreshLogTheme();
    }

    private void RefreshLogTheme()
    {
        MessageLog.TextArea.TextView.Redraw();
        LogInspection.RefreshTheme();
    }

    private async void Settings_Click(object? sender, RoutedEventArgs args)
    {
        if (Model.IsBusy)
        {
            return;
        }

        // The submenu item is hidden once its menu closes. Return keyboard users
        // to the visible Settings menu that opened the dialog.
        var focused = sender is MenuItem ? SettingsMenuItem : FocusManager.GetFocusedElement() as Control;
        var dialog = new SettingsWindow(Model.Preferences, Model.ShowUpdateControls);
        var preferences = await dialog.ShowDialog<Models.AppPreferences?>(this);
        // Modal teardown and owner activation finish after the dialog task completes.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (WindowActionsAvailable && focused != null && CanFocusInput(focused)) { focused.Focus(NavigationMethod.Tab); }
        }, Avalonia.Threading.DispatcherPriority.Input);
        if (preferences == null)
        {
            return;
        }

        try
        {
            await Model.SavePreferencesAsync(preferences);
        }
        catch (Exception ex) { Model.ErrorMessage = "Could not save defaults: " + ex.Message; ApplyTheme(); }
    }

    private async void ReloadDefaults_Click(object? sender, RoutedEventArgs args) => await Model.ReloadDefaultsAsync();

    private async Task ImportSettingsAsync()
    {
        if (!WindowActionsAvailable) { return; }
        SetFilePickerOpen(true);
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import SIP settings",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("SIP settings") { Patterns = ["*.sipc"] }]
            });
            if (files.Count == 0)
            {
                return;
            }

            SessionFields fields;
            await using (var stream = await files[0].OpenReadAsync())
            {
                fields = await SettingsStore.ImportAsync(stream);
            }
            Model.Fields = fields;
        }
        catch (Exception ex) { Model.ErrorMessage = "Could not import settings: " + ex.Message; }
        finally { SetFilePickerOpen(false); }
    }

    private void BindFileAction(MenuItem menuItem, Func<Task> action)
    {
        var command = new AsyncRelayCommand(action, () => WindowActionsAvailable);
        menuItem.Command = command;
        actionCommands.Add(command);
    }

    private async Task ExportSettingsAsync(bool includeCredentials = false)
    {
        if (includeCredentials && !await ConfirmAsync("Export settings with credentials?",
            "This settings file may contain a reusable login password and patron PIN. Continue only if you intend to share or store them.", "Export with credentials"))
        {
            return;
        }
        await SaveExportAsync(new FilePickerSaveOptions
        {
            Title = "Export SIP settings",
            SuggestedFileName = "sip-settings.sipc",
            DefaultExtension = "sipc",
            FileTypeChoices = [new FilePickerFileType("SIP settings") { Patterns = ["*.sipc"] }]
        }, stream => SettingsStore.ExportAsync(stream, Model.Fields, includeCredentials),
            "Could not export settings. Check the settings and selected destination.", "Settings exported.");
    }

    private async Task ExportLogAsync(bool includeCredentials = false)
    {
        if (includeCredentials && !await ConfirmAsync("Export unredacted message log?",
            "The unredacted log may contain reusable terminal and login passwords and patron PINs. Continue only if you intend to share or store them.", "Export unredacted"))
        {
            return;
        }
        await SaveExportAsync(new FilePickerSaveOptions
        {
            Title = "Export message log",
            SuggestedFileName = "sip-messages.txt",
            DefaultExtension = "txt",
            FileTypeChoices = [new FilePickerFileType("Text files") { Patterns = ["*.txt"] }]
        }, stream => TranscriptExport.WriteAsync(stream, Model.LogDocument.Text, includeCredentials),
            "Could not export the message log. Check the selected destination.", "Message log exported.");
    }

    private async Task SaveExportAsync(FilePickerSaveOptions options, Func<Stream, Task> write, string error, string success)
    {
        if (!WindowActionsAvailable) { return; }
        SetFilePickerOpen(true);
        try
        {
            options.ShowOverwritePrompt = true;
            var file = await StorageProvider.SaveFilePickerAsync(options);
            if (file == null) { return; }

            if (file.TryGetLocalPath() is { } path)
            {
                // The Linux portal can append the extension after the native overwrite check.
                if (OperatingSystem.IsLinux() && File.Exists(path) && !await ConfirmAsync("Replace existing file?",
                    "Replace the existing file at " + path + "?", "Replace", duringFileExport: true))
                {
                    return;
                }
                await AtomicFile.WriteAsync(path, write);
            }
            else
            {
                using var contents = new MemoryStream();
                await write(contents);
                contents.Position = 0;
                await using var destination = await file.OpenWriteAsync();
                if (destination.CanSeek) { destination.SetLength(0); }
                await contents.CopyToAsync(destination);
                await destination.FlushAsync();
            }
            AccessibilityAnnouncements.Announce(this, success);
        }
        catch (Exception) { Model.ErrorMessage = error; }
        finally { SetFilePickerOpen(false); }
    }

    private void CopyLog_Click(object? sender, RoutedEventArgs args) => MessageLog.Copy();
    private void SelectLog_Click(object? sender, RoutedEventArgs args) => MessageLog.SelectAll();
}
