using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
#if !CLICKONCE
using Octokit;
using StageKit.Runtime;
using StageKit.Updatum;
#endif

namespace Clc.Sip.Desktop.Services;

public sealed class UpdateService : IDisposable
{
    public const string DefaultRepositoryUrl = "https://github.com/clcdpc/sip-testing-tool";
    internal const string LegacyFeedUrl = "https://siptool.clcohio.org/updates/desktop";
#if !CLICKONCE
    private const string ReadyMessage = "Update downloaded. Restart when you are ready.";
    private const string DisabledMessage = "No update repository configured.";
    private const string UnavailableMessage = "Update check unavailable. Try again later.";
    private const string BusyMessage = "An update operation is already running.";
    private readonly Func<string, (UpdatumManager Manager, HttpClient Discovery)> createUpdater;
    private readonly Func<UpdatumManager, UpdatumDownloadedAsset, CancellationToken, Task<bool>> installUpdate;
    private readonly TimeProvider timeProvider;
    private readonly bool supportsUpdates;
    private readonly string runtimeFolder;
    private readonly ReleaseVersion currentVersion;
    private readonly object sync = new();
    // Applying preferences and handing off to the installer are mutually exclusive.
    private readonly SemaphoreSlim repositoryChanges = new(1);
    private readonly CancellationTokenSource shutdown = new();
    private string? repository = DefaultRepositoryUrl;
    // The token source also identifies the check across repository changes.
    private CancellationTokenSource? activeCheck;
    private StagedUpdate? staged;
    private volatile UpdateState state = new("");
    private bool disposed;

    private sealed record StagedUpdate(UpdatumManager Manager, UpdatumDownloadedAsset Asset);

    internal UpdateState State => state;
    internal event Action? StateChanged;
    internal bool IsClickOnce { get; }
    internal bool CanCheckOnStartup => !IsClickOnce && supportsUpdates && !IsDevelopment;
    private bool IsDevelopment => currentVersion.DisplayValue == "0.0.0-dev";
    public UpdateService() : this(url => (new UpdatumManager(url, typeof(UpdateService).Assembly.GetName().Version), GitHubReleaseDiscovery.Client)) { }

    internal UpdateService(Func<string, (UpdatumManager Manager, HttpClient Discovery)> createUpdater)
        : this(createUpdater,
            GetUpdatePackaging(RuntimeFolder) is { } packaging && EntryApplication.PackagingType == packaging,
            isClickOnce: IsClickOnceDeployment)
    {
    }

    internal static ApplicationPackagingType? GetUpdatePackaging(string runtimeFolder) => runtimeFolder switch
    {
        "win-x64" or "win-arm64" => ApplicationPackagingType.DotNetSingleFile,
        "linux-x64" or "linux-arm64" => ApplicationPackagingType.LinuxAppImage,
        _ => null
    };

    internal UpdateService(Func<string, (UpdatumManager Manager, HttpClient Discovery)> createUpdater, bool supportsUpdates, string? currentVersion = null,
        Func<UpdatumManager, UpdatumDownloadedAsset, CancellationToken, Task<bool>>? installUpdate = null, TimeProvider? timeProvider = null,
        bool isClickOnce = false, string? runtimeFolder = null)
    {
        this.createUpdater = createUpdater;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.runtimeFolder = runtimeFolder ?? RuntimeFolder;
        this.supportsUpdates = supportsUpdates && GetUpdatePackaging(this.runtimeFolder) is not null;
        IsClickOnce = isClickOnce;
        this.installUpdate = installUpdate ?? ((manager, asset, token) =>
            manager.InstallUpdateAsync(asset, forceTerminate: false, runArguments: null, token));
        // InformationalVersion retains beta identifiers and may include SDK-added commit metadata.
        this.currentVersion = currentVersion is null ? ReleaseVersion.Current : ReleaseVersion.Parse(currentVersion);
    }
#else
    internal UpdateState State { get; } = new("");
    internal event Action? StateChanged { add { } remove { } }
    internal bool IsClickOnce => true;
    internal bool CanCheckOnStartup => false;
    internal Task SetRepositoryAsync(string? repositoryUrl) => Task.CompletedTask;
    public Task<string> CheckAndDownloadAsync(CancellationToken cancellationToken = default) => Task.FromResult("");
    public Task PrepareRestartAsync() => PrepareRestartAsync(null);
    internal Task PrepareRestartAsync(UpdateState? expectedState) =>
        Task.FromException(new InvalidOperationException("ClickOnce manages updates for this installation."));
    public void Dispose() { }
#endif

    internal sealed record UpdateState(string Status, bool IsReady = false, bool IsBusy = false);
    public bool IsReady => State.IsReady;
    public static string RuntimeFolder => GetRuntimeFolder(
        OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsLinux() ? OSPlatform.Linux : default,
        RuntimeInformation.ProcessArchitecture);

    internal static string GetRuntimeFolder(OSPlatform platform, Architecture architecture)
        => (platform == OSPlatform.Windows ? "win" : platform == OSPlatform.Linux ? "linux" : "unsupported")
            + "-" + architecture.ToString().ToLowerInvariant();

    internal static bool IsClickOnceDeployment => DetectClickOnce(
        Environment.GetEnvironmentVariable("ClickOnce_IsNetworkDeployed"),
        typeof(UpdateService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(attribute => attribute.Key == "Distribution" && attribute.Value == "ClickOnce"));

    internal static bool DetectClickOnce(string? networkDeployed, bool builtForClickOnce)
        => builtForClickOnce || string.Equals(networkDeployed, "true", StringComparison.OrdinalIgnoreCase);

    public static string GetRepositoryUrl(string value)
    {
        var text = value.Trim().TrimEnd('/');
        if (text.Equals(LegacyFeedUrl, StringComparison.OrdinalIgnoreCase)) { return DefaultRepositoryUrl; }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || !Regex.IsMatch(uri.AbsolutePath, @"^/[a-zA-Z0-9-]+/[a-zA-Z0-9_.-]+$"))
        {
            throw new ArgumentException("Enter a GitHub repository URL, such as " + DefaultRepositoryUrl + ".");
        }
        var path = uri.AbsolutePath;
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
            if (path.Split('/')[^1] is "" or "." or "..") { throw new ArgumentException("Enter a GitHub repository URL."); }
        }
        return "https://github.com" + path;
    }

#if !CLICKONCE
    internal async Task SetRepositoryAsync(string? repositoryUrl)
    {
        if (IsClickOnce) { return; }
        string? next = null;
        var status = DisabledMessage;
        if (!string.IsNullOrWhiteSpace(repositoryUrl))
        {
            try { next = GetRepositoryUrl(repositoryUrl); }
            catch (ArgumentException) { status = UnavailableMessage; }
        }

        StagedUpdate? obsolete;
        await repositoryChanges.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (string.Equals(repository, next, StringComparison.OrdinalIgnoreCase)
                    && (next != null || State.Status == status)) { return; }

                repository = next;
                obsolete = staged;
                staged = null;
                state = new(next == null ? status : "");
                CancelCheck();
            }
        }
        finally { repositoryChanges.Release(); }

        StateChanged?.Invoke();
        Discard(obsolete);
    }

    public async Task<string> CheckAndDownloadAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? check = null;
        StagedUpdate? missing;
        string sourceRepository;
        string? unavailable;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (IsClickOnce) { return ""; }
            if (repository is null) { return State.Status; }
            if (State.IsBusy) { return BusyMessage; }
            if (staged?.Asset.FileExists == true) { return ReadyMessage; }

            missing = staged;
            staged = null;
            sourceRepository = repository;
            unavailable = GetUpdatePackaging(runtimeFolder) is null ? "Automatic updates are available for Windows and Linux on x64 and ARM64."
                : IsDevelopment ? "Updates are disabled for development builds."
                : !supportsUpdates ? "Updates require the portable Windows EXE or Linux AppImage."
                : null;
            if (unavailable != null)
            {
                state = new(unavailable);
            }
            else
            {
                check = new CancellationTokenSource(TimeSpan.FromMinutes(5), timeProvider);
                activeCheck = check;
                state = new("Checking for updates…", IsBusy: true);
            }
        }

        StateChanged?.Invoke();
        Discard(missing);
        if (check is null) { return unavailable!; }

        UpdatumManager? manager = null;
        UpdatumDownloadedAsset? downloaded = null;
        try
        {
            using var callerCancellation = cancellationToken.Register(check.Cancel);
            check.Token.ThrowIfCancellationRequested();
            HttpClient discovery;
            (manager, discovery) = createUpdater(sourceRepository);
            manager.EventSynchronizationContext = null;
            manager.RequireAssetChecksum = true;
            manager.AssetExtensionFilter = runtimeFolder.StartsWith("linux-", StringComparison.Ordinal) ? ".AppImage" : ".zip";
            manager.InstallUpdateWindowsExeType = UpdatumWindowsExeType.SingleFileApp;
            manager.InstallUpdateSingleFileExecutableNameStrategy = UpdatumSingleFileExecutableNameStrategy.CustomName;
            // Updatum appends the downloaded extension and treats braces as version placeholders.
            manager.InstallUpdateSingleFileExecutableName = Path.GetFileNameWithoutExtension(EntryApplication.ExecutablePath)
                ?.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);
            manager.InstallUpdateInjectCustomScript = CreateExitWaitScript(Environment.ProcessId, OperatingSystem.IsWindows());
            var releases = await GitHubReleaseDiscovery.GetAllAsync(discovery, sourceRepository, check.Token).ConfigureAwait(false);
            var (release, hasNewerRelease) = SelectRelease(manager, releases);
            if (release != null)
            {
                lock (sync)
                {
                    CheckIsCurrent(check);
                    state = new("Downloading update…", IsBusy: true);
                }
                StateChanged?.Invoke();
                // Updatum gives each download a unique workspace and cleans failed partial downloads.
                downloaded = await manager.DownloadUpdateAsync(release, check.Token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The release has no compatible download.");
                if (!downloaded.IsChecksumVerified)
                {
                    throw new InvalidDataException("The update download was not verified.");
                }
            }

            var result = release != null ? ReadyMessage : hasNewerRelease
                ? "A newer release has no compatible update for this installation."
                : "You have the latest version.";
            lock (sync)
            {
                CheckIsCurrent(check);
                if (downloaded != null)
                {
                    staged = new(manager, downloaded);
                    manager = null;
                    downloaded = null;
                }
                activeCheck = null;
                state = new(result, IsReady: staged != null);
            }
            StateChanged?.Invoke();
            return result;
        }
        catch
        {
            var changed = false;
            lock (sync)
            {
                if (activeCheck == check)
                {
                    activeCheck = null;
                    state = new(UnavailableMessage);
                    changed = true;
                }
            }
            if (changed) { StateChanged?.Invoke(); }
            throw;
        }
        finally
        {
            downloaded?.SafeDeleteFile();
            manager?.Dispose();
            check.Dispose();
        }
    }

    private void CheckIsCurrent(CancellationTokenSource check)
    {
        if (activeCheck != check) { throw new OperationCanceledException(check.Token); }
        check.Token.ThrowIfCancellationRequested();
    }

    private void CancelCheck()
    {
        var obsolete = activeCheck;
        activeCheck = null;
        obsolete?.Cancel();
    }

    private static void Discard(StagedUpdate? obsolete)
    {
        obsolete?.Asset.SafeDeleteFile();
        obsolete?.Manager.Dispose();
    }

    private (Release? Release, bool HasNewerRelease) SelectRelease(UpdatumManager updater, IEnumerable<Release> releases)
    {
        var candidates = new List<(Release Release, ReleaseVersion Version)>();
        foreach (var release in releases)
        {
            if (release.Draft || release.PublishedAt is null || release.TagName is not { Length: > 1 } tag
                || tag[0] != 'v' || !ReleaseVersion.TryParse(tag[1..], out var version)
                || version.CompareTo(currentVersion) <= 0
                || !currentVersion.IsPrerelease && (release.Prerelease || version.IsPrerelease))
            {
                continue;
            }
            candidates.Add((release, version));
        }
        foreach (var candidate in candidates.OrderByDescending(candidate => candidate.Version))
        {
            var name = $"SIP-Testing-Tool_{runtimeFolder}_v{candidate.Version.Value}{updater.AssetExtensionFilter}";
            updater.AssetRegexPattern = @"\A" + Regex.Escape(name) + @"\z";
            if (updater.GetCompatibleReleaseAsset(candidate.Release) is not null) { return (candidate.Release, true); }
        }
        return (null, candidates.Count != 0);
    }

    public Task PrepareRestartAsync() => PrepareRestartAsync(null);

    internal async Task PrepareRestartAsync(UpdateState? expectedState)
    {
        if (!await repositoryChanges.WaitAsync(0).ConfigureAwait(false))
        {
            throw new InvalidOperationException(BusyMessage);
        }
        try
        {
            StagedUpdate ready;
            CancellationToken token;
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (IsClickOnce) { throw new InvalidOperationException("ClickOnce manages updates for this installation."); }
                if (State.IsBusy) { throw new InvalidOperationException(BusyMessage); }
                ready = staged ?? throw new InvalidOperationException("No update is ready to install.");
                if (expectedState != null && !ReferenceEquals(expectedState, State))
                {
                    throw new InvalidOperationException("The update repository changed. Check for updates again.");
                }
                token = shutdown.Token;
                staged = null;
                state = new("Preparing to restart…", IsBusy: true);
            }

            var handedOff = false;
            var invalid = false;
            try
            {
                StateChanged?.Invoke();
                if (!ready.Asset.FileExists) { throw new FileNotFoundException("The staged update file is missing."); }
                // The generated helper waits for this PID. Avalonia owns normal shutdown and disposal.
                handedOff = await installUpdate(ready.Manager, ready.Asset, token).ConfigureAwait(false);
                if (!handedOff) { throw new IOException("The update helper could not be started."); }
            }
            catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException)
            {
                invalid = true;
                throw;
            }
            finally
            {
                var restored = false;
                lock (sync)
                {
                    if (!disposed)
                    {
                        restored = !handedOff && !invalid;
                        if (restored) { staged = ready; }
                        state = new(restored ? ReadyMessage : "", IsReady: restored);
                    }
                }
                if (!restored)
                {
                    if (!handedOff) { ready.Asset.SafeDeleteFile(); }
                    ready.Manager.Dispose();
                }
                StateChanged?.Invoke();
            }
        }
        finally { repositoryChanges.Release(); }
    }

    internal static string CreateExitWaitScript(int processId, bool windows) => windows
        ? $$"""
            powershell.exe -NoProfile -NonInteractive -Command "$ErrorActionPreference='Stop'; try { $p=[System.Diagnostics.Process]::GetProcessById({{processId}}); if (-not $p.WaitForExit(120000)) { exit 1 } } catch { if ($_.Exception.GetBaseException() -is [System.ArgumentException]) { exit 0 }; exit 1 }"
            if errorlevel 1 goto :ScriptFailed
            """
        : $$"""
            for ((attempt=0; attempt<120; attempt++)); do
              if ! kill -0 {{processId}} 2>/dev/null; then break; fi
              sleep 1
            done
            if kill -0 {{processId}} 2>/dev/null; then exit 1; fi
            """;

    public void Dispose()
    {
        StagedUpdate? obsolete;
        lock (sync)
        {
            if (disposed) { return; }
            disposed = true;
            obsolete = staged;
            staged = null;
            state = new("");
            CancelCheck();
            shutdown.Cancel();
        }
        Discard(obsolete);
        StateChanged?.Invoke();
    }
#endif
}
