using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Clc.Sip.Desktop.Services;
using Clc.Sip.Desktop.ViewModels;
using Octokit;
using Octokit.Internal;
using StageKit.Updatum;

namespace Clc.Sip.Desktop.Tests;

// Compiled into the old native test fixture only.
internal static class MacOSUpdateFixture
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length != 2)
        {
            Program.Main(args);
            return;
        }

        var (archive, report) = (args[0], args[1]);
        using var stream = File.OpenRead(archive);
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(stream));
        var transport = new ReleaseTransport(archive, digest);
        using var http = new HttpClient(transport, disposeHandler: false);
        using var metadata = new HttpClientAdapter(() => transport);
        using var updates = new UpdateService(repository =>
        {
            var client = new GitHubClient(new Connection(new ProductHeaderValue("SipMacUpdateFixture"), metadata));
            var parts = new Uri(repository).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var constructor = typeof(UpdatumManager).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
                null, [typeof(string), typeof(string), typeof(GitHubClient)], null)!;
            var manager = (UpdatumManager)constructor.Invoke([parts[0], parts[1], client]);
            typeof(UpdatumManager).GetProperty(nameof(UpdatumManager.AssetHttpClient))!.SetValue(manager, http);
            return (manager, http);
        });

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var exit = Program.BuildAvaloniaApp(() => new App(updates)).StartWithClassicDesktopLifetime([], desktop =>
        {
            desktop.Startup += (_, _) => desktop.MainWindow!.Opened += async (_, _) =>
            {
                try
                {
                    var model = (MainWindowViewModel)desktop.MainWindow.DataContext!;
                    await model.CheckUpdatesCommand.ExecuteAsync(null);
                    if (!model.CanRestartUpdate) { throw new InvalidOperationException(model.UpdateStatus); }
                    await model.RestartUpdateCommand.ExecuteAsync(null);
                    if (model.ErrorMessage is { } error) { throw new InvalidOperationException(error); }
                }
                catch (Exception ex) { File.WriteAllText(report, "Update failed: " + ex); }
            };
        });
        if (!File.Exists(report)) { File.WriteAllText(report, FormattableString.Invariant($"{Environment.ProcessId}:{exit}")); }
    }

    private sealed class ReleaseTransport(string archive, string digest) : HttpMessageHandler
    {
        private static readonly string Releases = "https://api.github.com/repos"
            + new Uri(UpdateService.DefaultRepositoryUrl).AbsolutePath + "/releases";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(archive);
            var asset = Releases + "/assets/1";
            var download = "https://update-fixture.invalid/" + Uri.EscapeDataString(name);
            var content = request.RequestUri!.AbsoluteUri switch
            {
                var url when url == Releases => JsonContent.Create(new[]
                {
                    new
                    {
                        id = 1, tag_name = "v" + Path.GetFileNameWithoutExtension(name).Split("_v", 2)[1],
                        draft = false, prerelease = true, published_at = DateTimeOffset.UnixEpoch,
                        assets = new[] { new { id = 1, name, url = asset, size = new FileInfo(archive).Length, browser_download_url = download } }
                    }
                }),
                var url when url == asset => JsonContent.Create(new { digest }),
                var url when url == download => (HttpContent)new StreamContent(File.OpenRead(archive)),
                _ => throw new InvalidOperationException("Unexpected update request: " + request.RequestUri)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
