using System.Text;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using Clc.Sip.Desktop.Models;
using Clc.Sip.Desktop.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Clc.Sip.Desktop.ViewModels;

public partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly SipSession session;
    private readonly SettingsStore settingsStore;
    private readonly Func<AppPreferences, Task> savePreferences;
    private readonly SemaphoreSlim preferencesAccess = new(1);
    private readonly UpdateService updates;
    private CancellationTokenSource? connectionCancellation;
    private readonly Dictionary<SipCommand, CommandOptions> commandOptions = CommandChoice.All
        .ToDictionary(choice => choice.Command, choice => CommandOptions.Create(choice.Command));
    private readonly Dictionary<SipCommand, CommandOptions> defaultOptions;

    [ObservableProperty] private SessionFields fields = new();
    [ObservableProperty] private AppPreferences preferences = new();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPatronQuery), nameof(IsFeePaid), nameof(IsNotice), nameof(ExecuteLabel), nameof(Options))]
    private CommandChoice selectedCommand = CommandChoice.All[0];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesRange))]
    private SummaryChoice selectedSummary = SummaryChoice.All[0];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun), nameof(CanConnect), nameof(CanRestartUpdate))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(ExecuteCommand), nameof(LoginCommand), nameof(ResetOptionsCommand), nameof(RestartUpdateCommand), nameof(CheckUpdatesCommand))]
    private bool isBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun), nameof(CanConnect))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(ExecuteCommand), nameof(LoginCommand))]
    private bool isConnected;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelConnectCommand))]
    private bool isConnecting;
    [ObservableProperty] private string status = "Not connected";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? errorMessage;
    [ObservableProperty] private bool alwaysOnTop;
    [ObservableProperty] private string feeType = "";
    [ObservableProperty] private string paymentType = "";
    [ObservableProperty] private string amount = "";
    [ObservableProperty] private string feeIdentifier = "";
    [ObservableProperty] private string transactionId = "";
    [ObservableProperty] private NoticeStatus selectedNoticeStatus;
    [ObservableProperty] private NoticeMedium selectedNoticeMedium;
    [ObservableProperty] private NotificationType selectedNoticeType;
    [ObservableProperty] private string noticeComment = "";

    public IReadOnlyList<CommandChoice> Commands => CommandChoice.All;
    public IReadOnlyList<SummaryChoice> Summaries => SummaryChoice.All;
    public IReadOnlyList<string> VendorProfiles { get; } = ["SIP", "ENVISIONWARE", "COMPRISE", "3M", "ITG"];
    public CommandOptions Options => commandOptions[SelectedCommand.Command];
    public IReadOnlyList<NoticeStatus> NoticeStatuses { get; } = Enum.GetValues<NoticeStatus>();
    public IReadOnlyList<NoticeMedium> NoticeMedia { get; } = Enum.GetValues<NoticeMedium>();
    public IReadOnlyList<NotificationType> NoticeTypes { get; } = Enum.GetValues<NotificationType>();
    public TextDocument LogDocument { get; } = new();
    public bool IsPatronQuery => SelectedCommand.Command == SipCommand.PatronInformation;
    public bool IsFeePaid => SelectedCommand.Command == SipCommand.FeePaid;
    public bool IsNotice => SelectedCommand.Command == SipCommand.NoticeUpdate;
    public bool UsesRange => SelectedSummary.Key != "none";
    public bool CanRun => IsConnected && !IsBusy;
    public bool CanConnect => !IsBusy;
    public bool CanResetOptions => !IsBusy;
    public string UpdateStatus => updates.State.Status;
    public bool UpdateReady => updates.IsReady;
    public bool CanRestartUpdate => UpdateReady && !IsBusy;
    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
    public string ExecuteLabel => "Execute " + SelectedCommand.Name;
    public string WindowTitle => "SIP Testing Tool v" + ReleaseVersion.Current.DisplayValue;

    public event Action? TransactionAppended;
    public event Action? ThemeChanged;
    public event Action<string>? ValidationFailed;
    public event Action? RestartRequested;

    // Compare values at the point of reset, including fields outside CommandOptions.
    // Retain the original date default so an untouched renewal does not become dirty as time passes.
    public bool HasModifiedOptions => !Options.HasSameValues(defaultOptions[SelectedCommand.Command]) || SelectedCommand.Command switch
    {
        SipCommand.PatronInformation => SelectedSummary.Key != SummaryChoice.All[0].Key || Fields.Bp.Trim() != "1" || Fields.Bq.Trim() != "5",
        SipCommand.FeePaid => new[] { FeeType, PaymentType, Amount, FeeIdentifier, TransactionId }.Any(value => value.Length != 0),
        SipCommand.NoticeUpdate => SelectedNoticeStatus != default || SelectedNoticeMedium != default || SelectedNoticeType != default || NoticeComment.Length != 0,
        _ => false
    };

    [RelayCommand(CanExecute = nameof(CanResetOptions))]
    private void ResetOptions()
    {
        var command = SelectedCommand.Command;
        commandOptions[command] = CommandOptions.Create(command);
        defaultOptions[command] = commandOptions[command].Copy();
        if (command == SipCommand.PatronInformation)
        {
            SelectedSummary = SummaryChoice.All[0];
            Fields.Bp = "1";
            Fields.Bq = "5";
        }
        if (command == SipCommand.FeePaid)
        {
            FeeType = PaymentType = Amount = FeeIdentifier = TransactionId = "";
        }
        if (command == SipCommand.NoticeUpdate)
        {
            SelectedNoticeStatus = default;
            SelectedNoticeMedium = default;
            SelectedNoticeType = default;
            NoticeComment = "";
        }
        OnPropertyChanged(nameof(Options));
    }

    [RelayCommand]
    private Task ToggleThemeAsync() => WithPreferencesAsync(async () =>
    {
        Preferences.DarkTheme = !Preferences.DarkTheme;
        ThemeChanged?.Invoke();
        try { await savePreferences(Preferences); }
        catch (Exception ex) { ErrorMessage = "Theme changed, but the preference could not be saved: " + ex.Message; }
    });

    public MainWindowViewModel(SipSession? session = null, SettingsStore? settingsStore = null, UpdateService? updates = null)
        : this(session, settingsStore, updates, null) { }

    internal MainWindowViewModel(SipSession? session, SettingsStore? settingsStore, UpdateService? updates,
        Func<AppPreferences, Task>? savePreferences)
    {
        this.session = session ?? new SipSession();
        this.settingsStore = settingsStore ?? new SettingsStore();
        this.savePreferences = savePreferences ?? this.settingsStore.SaveAsync;
        this.updates = updates ?? new UpdateService();
        this.updates.StateChanged += OnUpdateStateChanged;
        defaultOptions = commandOptions.ToDictionary(pair => pair.Key, pair => pair.Value.Copy());
    }

    public async Task InitializeAsync()
    {
        await ReloadDefaultsAsync();
        if (Preferences.ConnectOnStartup)
        {
            await ConnectAsync();
        }

        if (Preferences.CheckUpdatesOnStartup)
        {
            await CheckUpdatesAsync();
        }
    }

    public Task ReloadDefaultsAsync() => WithPreferencesAsync(async () =>
    {
        try
        {
            var defaults = await settingsStore.LoadAsync();
            await ApplyPreferencesAsync(defaults, true);
        }
        catch (Exception ex) { ErrorMessage = "Could not load defaults: " + ex.Message; }
    });

    public Task SavePreferencesAsync(AppPreferences value) => WithPreferencesAsync(async () =>
    {
        _ = Encoding.GetEncoding(value.EncodingName);
        if (!string.IsNullOrWhiteSpace(value.UpdateFeedUrl))
        {
            _ = UpdateService.GetRepositoryUrl(value.UpdateFeedUrl);
        }

        await savePreferences(value);
        await ApplyPreferencesAsync(value, false);
    });

    private async Task WithPreferencesAsync(Func<Task> operation)
    {
        await preferencesAccess.WaitAsync();
        try { await operation(); }
        finally { preferencesAccess.Release(); }
    }

    private async Task ApplyPreferencesAsync(AppPreferences value, bool reloadFields)
    {
        await updates.SetRepositoryAsync(value.UpdateFeedUrl);
        Preferences = value;
        if (reloadFields)
        {
            Fields = value.Defaults.Copy();
        }

        ThemeChanged?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        await RunAsync(async () =>
        {
            using var cancellation = new CancellationTokenSource();
            connectionCancellation = cancellation;
            IsConnecting = true;
            Status = $"Connecting to {Fields.Server.Trim()}:{Fields.Port}…";
            try
            {
                await session.ConnectAsync(Fields.Copy(), Preferences.EncodingName, Preferences.ValidateChecksums, cancellation.Token);
                Status = "Connected to " + session.Endpoint;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                Status = "Connection cancelled";
            }
            finally
            {
                connectionCancellation = null;
                IsConnecting = false;
            }
        });
    }

    [RelayCommand(CanExecute = nameof(IsConnecting))]
    private void CancelConnect() => connectionCancellation?.Cancel();

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ExecuteAsync() => ExecuteSipAsync(SelectedCommand.Command);

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task LoginAsync() => ExecuteSipAsync(SipCommand.Login);

    private Task ExecuteSipAsync(SipCommand command) => RunAsync(async () =>
    {
        var inputs = new CommandFields
        {
            Options = commandOptions[command].Copy(),
            Summary = SelectedSummary.Key,
            FeeType = FeeType,
            PaymentType = PaymentType,
            Amount = Amount,
            FeeIdentifier = FeeIdentifier,
            TransactionId = TransactionId,
            NoticeStatus = SelectedNoticeStatus,
            NoticeMedium = SelectedNoticeMedium,
            NoticeType = SelectedNoticeType,
            NoticeComment = NoticeComment
        };
        var transaction = await session.ExecuteAsync(command, Fields.Copy(), inputs,
            Preferences.EncodingName, Preferences.ValidateChecksums);
        AppendTransaction(transaction);
        Status = transaction.ConnectionReset ? "Connection closed — reconnect to continue" : "Connected to " + session.Endpoint;
        if (transaction.ConnectionReset)
        {
            ErrorMessage = transaction.TransportError ?? "The connection was closed.";
        }
        else if (!transaction.ChecksumValid)
        {
            ErrorMessage = transaction.ChecksumStatus == SipChecksumStatus.Missing
                ? "The required response checksum is missing."
                : "The response checksum is invalid or malformed.";
        }
    });

    private async Task RunAsync(Func<Task> operation)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        string? invalidField = null;
        try
        {
            await operation();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            invalidField = (ex as CommandValidationException)?.FieldName;
            Status = session.IsConnected ? "Connected to " + session.Endpoint : "Not connected";
        }
        finally
        {
            IsConnected = session.IsConnected;
            IsBusy = false;
            if (invalidField != null) { ValidationFailed?.Invoke(invalidField); }
        }
    }

    public void AppendTransaction(SipTransaction transaction)
    {
        static string Line(string? value) => (value ?? "").Replace("\r", "").Replace("\n", "");
        var text = (LogDocument.TextLength > 0 ? "\n\n" : "")
            + "--> " + Line(transaction.Message) + "\n<-- " + Line(transaction.Response);
        LogDocument.Insert(LogDocument.TextLength, text);
        TransactionAppended?.Invoke();
    }

    [RelayCommand]
    private void ClearLog() => LogDocument.Text = "";

    [RelayCommand]
    private void DismissError() => ErrorMessage = null;

    private void OnUpdateStateChanged()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnUpdateStateChanged);
            return;
        }

        OnPropertyChanged(nameof(UpdateStatus));
        OnPropertyChanged(nameof(UpdateReady));
        OnPropertyChanged(nameof(CanRestartUpdate));
        RestartUpdateCommand.NotifyCanExecuteChanged();
        CheckUpdatesCommand.NotifyCanExecuteChanged();
    }

    private bool CanCheckUpdates() => !updates.State.IsBusy && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanCheckUpdates), AllowConcurrentExecutions = true)]
    private async Task CheckUpdatesAsync()
    {
        if (!CanCheckUpdates()) { return; }
        try { await updates.CheckAndDownloadAsync(); }
        catch { /* The service reports failures only for the current operation. */ }
    }

    [RelayCommand(CanExecute = nameof(CanRestartUpdate))]
    private async Task RestartUpdateAsync()
    {
        var ready = updates.State;
        if (!ready.IsReady || IsBusy) { return; }
        IsBusy = true;
        try
        {
            await WithPreferencesAsync(async () =>
            {
                if (!ReferenceEquals(ready, updates.State))
                {
                    throw new InvalidOperationException("The staged update is no longer ready to install.");
                }

                await savePreferences(Preferences);
                await updates.PrepareRestartAsync(ready);
                session.Disconnect();
                IsConnected = false;
                RestartRequested?.Invoke();
            });
        }
        catch (Exception ex)
        {
            ErrorMessage = "Could not install the update: " + ex.Message;
        }
        finally { IsBusy = false; }
    }

    public void Dispose()
    {
        connectionCancellation?.Cancel();
        updates.StateChanged -= OnUpdateStateChanged;
        updates.Dispose();
        session.Dispose();
    }
}
