using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StageKit.Updatum;

namespace Clc.Sip.Desktop.Services;

internal static class MacOSUpdateInstaller
{
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const string LocationGuidance = "Move the app in Finder to an Applications folder you can write to, reopen it, and try again, or install the update manually.";
    internal const string BundleGuidance = "The installed macOS app is missing, has changed, or could not be identified. Reopen the intended installed app in Finder and check for updates again.";

    internal sealed record InstalledBundle(string Path, string Identity);

    [SupportedOSPlatform("macos")]
    internal static InstalledBundle? CaptureInstalledBundle(string? executable)
    {
        var app = MacOSUpdateBundle.FindInstalledBundle(executable);
        if (app is null) { return null; }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var parent = PhysicalDirectoryAsync(Path.GetDirectoryName(app)!, timeout.Token).GetAwaiter().GetResult();
            app = Path.Combine(parent, Path.GetFileName(app));
            var identity = ReadIdentityAsync(app, timeout.Token).GetAwaiter().GetResult();
            return Regex.IsMatch(identity, @"\A-?[0-9]+:[1-9][0-9]*\z") ? new(app, identity) : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or OperationCanceledException)
        {
            Trace.WriteLine(ex.Message);
            return null;
        }
    }

    internal static async Task<bool> InstallAsync(InstalledBundle bundle, UpdatumDownloadedAsset asset, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) { throw new PlatformNotSupportedException(); }
        if (!asset.IsChecksumVerified || !ReleaseVersion.TryParse(asset.TagVersionStr, out var version))
        {
            throw new InvalidDataException("The macOS update does not have a verified release version and checksum.");
        }
        var log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "SIP Testing Tool", "macOS-update.log");
        using var helper = await PrepareAsync(bundle, asset.FilePath, asset.Sha256, version, RuntimeInformation.ProcessArchitecture,
            Environment.ProcessId, log, token).ConfigureAwait(false);
        asset.SafeDeleteFile();
        return true;
    }

    [SupportedOSPlatform("macos")]
    internal static async Task<Process> PrepareAsync(InstalledBundle bundle, string archive, string sha256, ReleaseVersion version,
        Architecture architecture, int processId, string log, CancellationToken cancellationToken)
    {
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        preparation.CancelAfter(TimeSpan.FromMinutes(3));
        var token = preparation.Token;
        token.ThrowIfCancellationRequested();

        var app = bundle.Path;
        var parent = Path.GetDirectoryName(app)!;
        await RequireOriginalBundleAsync(bundle, token).ConfigureAwait(false);
        if (app.Contains("/AppTranslocation/", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("macOS is running this app from a translocated location. " + LocationGuidance);
        }
        var executable = Path.Combine(app, "Contents", "MacOS", MacOSUpdateBundle.Executable);
        if (MacOSUpdateBundle.FindInstalledBundle(executable) is null)
        {
            throw new InvalidDataException(BundleGuidance);
        }

        var workspace = Path.Combine(parent, ".sip-update-" + Guid.NewGuid().ToString("N"));
        try { Directory.CreateDirectory(workspace, PrivateDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("Could not stage an update beside the installed app. " + LocationGuidance, ex);
        }

        var handedOff = false;
        try
        {
            var extraction = Path.Combine(workspace, "extracted");
            var replacement = Path.Combine(workspace, "replacement", Path.GetFileName(app));
            Directory.CreateDirectory(extraction);
            using (var stream = File.OpenRead(archive))
            {
                var actualHash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
                if (!string.Equals(Convert.ToHexString(actualHash), sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The downloaded archive no longer matches the verified checksum.");
                }
                stream.Position = 0;
                var links = MacOSUpdateBundle.InspectArchive(stream, token);
                await RunAsync("/usr/bin/ditto", workspace, "Could not extract the macOS update ZIP.", token,
                    "-x", "-k", archive, extraction).ConfigureAwait(false);
                if (Directory.EnumerateFileSystemEntries(extraction).Any(path => Path.GetFileName(path) is not (MacOSUpdateBundle.ArchiveBundleName or "__MACOSX")))
                {
                    throw new InvalidDataException("The macOS ZIP extracted unexpected files beside the bundle.");
                }
                var appInZip = Path.Combine(extraction, MacOSUpdateBundle.ArchiveBundleName);
                MacOSUpdateBundle.ValidateExtracted(appInZip, links, version, architecture, token);
                await RunAsync("/usr/bin/codesign", workspace, "The extracted macOS bundle signature is invalid.", token,
                    "--verify", "--deep", "--strict", appInZip).ConfigureAwait(false);
                Directory.CreateDirectory(Path.GetDirectoryName(replacement)!);
                Directory.Move(appInZip, replacement);
            }

            var replacementIdentity = await ReadIdentityAsync(replacement, token).ConfigureAwait(false);
            Directory.CreateDirectory(Path.Combine(workspace, "previous"));
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            using (new FileStream(log, new FileStreamOptions
            {
                Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            })) { }
            var script = Path.Combine(workspace, "install.sh");
            using (var source = typeof(MacOSUpdateInstaller).Assembly.GetManifestResourceStream("InstallMacUpdate.sh")!)
            await using (var output = File.Create(script))
            {
                await source.CopyToAsync(output, token).ConfigureAwait(false);
            }
            var info = Command("/bin/bash", parent, script, workspace, app, bundle.Identity, processId.ToString(CultureInfo.InvariantCulture),
                log, replacementIdentity);
            info.Environment.Remove("BASH_ENV");
            await RequireOriginalBundleAsync(bundle, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var helper = Process.Start(info) ?? throw new IOException("Could not start the macOS update helper.");
            handedOff = true;
            return helper;
        }
        catch (Exception ex) when (ex is DecoderFallbackException or EndOfStreamException or BadImageFormatException)
        {
            throw new InvalidDataException("The macOS update contains invalid ZIP or application data.", ex);
        }
        finally
        {
            if (!handedOff)
            {
                try { Directory.Delete(workspace, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine(ex.Message); }
            }
        }
    }

    private static async Task RequireOriginalBundleAsync(InstalledBundle bundle, CancellationToken token)
    {
        try
        {
            var parent = Path.GetDirectoryName(bundle.Path)!;
            if (await PhysicalDirectoryAsync(parent, token).ConfigureAwait(false) == parent
                && await ReadIdentityAsync(bundle.Path, token).ConfigureAwait(false) == bundle.Identity) { return; }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            throw new InvalidDataException(BundleGuidance, ex);
        }
        throw new InvalidDataException(BundleGuidance);
    }

    private static async Task<string> PhysicalDirectoryAsync(string directory, CancellationToken token)
    {
        var path = await RunAsync("/bin/pwd", directory, BundleGuidance, token, "-P").ConfigureAwait(false);
        return path.EndsWith('\n') ? path[..^1] : path;
    }

    private static async Task<string> ReadIdentityAsync(string app, CancellationToken token) =>
        (await RunAsync("/usr/bin/stat", "/", BundleGuidance, token, "-f", "%d:%i", app).ConfigureAwait(false)).Trim();

    private static ProcessStartInfo Command(string executable, string directory, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = directory };
        foreach (var argument in arguments) { info.ArgumentList.Add(argument); }
        return info;
    }

    private static async Task<string> RunAsync(string executable, string directory, string failure, CancellationToken token, params string[] arguments)
    {
        token.ThrowIfCancellationRequested();
        var info = Command(executable, directory, arguments);
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        using var process = Process.Start(info) ?? throw new IOException(failure);
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        if (process.ExitCode != 0)
        {
            throw new InvalidDataException(failure + " " + (await errors.ConfigureAwait(false)).Trim());
        }
        return await output.ConfigureAwait(false);
    }
}
