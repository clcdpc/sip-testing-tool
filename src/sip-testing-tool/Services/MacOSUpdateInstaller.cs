using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using StageKit.Updatum;

namespace Clc.Sip.Desktop.Services;

internal static class MacOSUpdateInstaller
{
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const string LocationGuidance = "Move the app in Finder to an Applications folder you can write to, reopen it, and try again, or install the update manually.";

    internal static async Task<bool> InstallAsync(string app, UpdatumDownloadedAsset asset, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) { throw new PlatformNotSupportedException(); }
        if (!asset.IsChecksumVerified || !ReleaseVersion.TryParse(asset.TagVersionStr, out var version))
        {
            throw new InvalidDataException("The macOS update does not have a verified release version and checksum.");
        }
        var log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "SIP Testing Tool", "macOS-update.log");
        using var helper = await PrepareAsync(app, asset.FilePath, asset.Sha256, version, RuntimeInformation.ProcessArchitecture,
            Environment.ProcessId, log, token).ConfigureAwait(false);
        asset.SafeDeleteFile();
        return true;
    }

    [SupportedOSPlatform("macos")]
    internal static async Task<Process> PrepareAsync(string app, string archive, string sha256, ReleaseVersion version,
        Architecture architecture, int processId, string log, CancellationToken cancellationToken)
    {
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        preparation.CancelAfter(TimeSpan.FromMinutes(3));
        var token = preparation.Token;
        token.ThrowIfCancellationRequested();

        // Resolve parent symlinks before checking for App Translocation or staging beside the app.
        var parent = await RunAsync("/bin/pwd", Path.GetDirectoryName(app)!, "Could not locate the installed application.", token, "-P").ConfigureAwait(false);
        if (parent.EndsWith('\n')) { parent = parent[..^1]; }
        app = Path.Combine(parent, Path.GetFileName(app));
        if (app.Contains("/AppTranslocation/", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("macOS is running this app from a translocated location. " + LocationGuidance);
        }
        var executable = Path.Combine(app, "Contents", "MacOS", MacOSUpdateBundle.Executable);
        if (MacOSUpdateBundle.FindInstalledBundle(executable) is null)
        {
            throw new IOException("The installed macOS bundle could not be found. " + LocationGuidance);
        }
        var identity = (await RunAsync("/usr/bin/stat", parent, "Could not identify the installed application.", token,
            "-f", "%d:%i", app).ConfigureAwait(false)).Trim();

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
                var replacement = Directory.CreateDirectory(Path.Combine(workspace, "replacement"));
                Directory.Move(appInZip, Path.Combine(replacement.FullName, Path.GetFileName(app)));
            }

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
            var info = Command("/bin/bash", parent, script, workspace, app, identity, processId.ToString(CultureInfo.InvariantCulture), log);
            info.Environment.Remove("BASH_ENV");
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
