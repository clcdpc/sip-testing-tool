using System.Text;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Clc.Sip.Desktop.Models;
using Clc.Sip.Desktop.Services;
using Clc.Sip.Desktop.Tests.TestSupport;
using Clc.Sip.Desktop.ViewModels;
using Clc.Sip.Desktop.Views;
using CommunityToolkit.Mvvm.Input;
using static Clc.Sip.Desktop.Tests.TestSupport.SessionTestData;
using static Clc.Sip.Desktop.Tests.TestSupport.SipServer;

namespace Clc.Sip.Desktop.Tests;

public sealed partial class DesktopParityTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ExportsDefaultToSafeContentAndRequireConfirmationForCredentials(bool settings) => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var path = Path.Combine(directory.Path, settings ? "settings.sipc" : "messages.txt");
        var store = new SettingsStore(Path.Combine(directory.Path, "defaults.json"));
        await store.SaveAsync(new AppPreferences { Defaults = SampleFields() });
        var savedDefaults = await File.ReadAllBytesAsync(store.FilePath);
        var provider = new ExportStorageProvider();
        using var model = new MainWindowViewModel(settingsStore: store) { Fields = SampleFields() };
        model.Fields.Ao = "Bibliothèque";
        model.AppendTransaction(new() { Message = "9300CNoperator|COtest-secret|CPmain|", Response = "941ACterm-secret|AD2468|CQY|AFcafé|" });
        model.AppendTransaction(new() { Message = "9300CNoperatorcOjoined-secret|CPmain|", Response = "unknown COomitted-secret" });
        var raw = model.LogDocument.Text;
        var window = new MainWindow { DataContext = model };
        TestStorageProviderFactory.Windows.Add(window, provider);
        window.Show();
        try
        {
            Layout(window);
            var standard = FileAction(window, settings ? "ExportSettingsMenuItem" : "ExportLogMenuItem");
            var withCredentials = FileAction(window, settings ? "ExportCredentialsMenuItem" : "ExportRawLogMenuItem");
            var export = standard.ExecuteAsync(null);
            provider.Result.SetResult(null);
            await export;
            Assert.IsFalse(File.Exists(path));
            Assert.IsFalse(model.HasError);

            provider.Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            export = standard.ExecuteAsync(null);
            Assert.IsTrue(provider.Saves.Last().ShowOverwritePrompt);
            provider.Result.SetResult(StorageProxy.File(path));
            await export;
            var exported = await File.ReadAllBytesAsync(path);
            Assert.IsFalse(exported.AsSpan().StartsWith(Encoding.UTF8.Preamble));
            var text = Encoding.UTF8.GetString(exported);
            foreach (var secret in new[] { "test-secret", "term-secret", "2468", "joined-secret", "omitted-secret" })
            {
                Assert.IsFalse(text.Contains(secret, StringComparison.Ordinal), secret);
            }
            if (settings)
            {
                using var source = new MemoryStream(exported);
                var imported = await SettingsStore.ImportAsync(source);
                Assert.AreEqual("", imported.Password);
                Assert.AreEqual("", imported.PatronPin);
                Assert.AreEqual("Bibliothèque", imported.Ao);
                Assert.AreEqual(model.Fields.Username, imported.Username);
                Assert.AreEqual(model.Fields.Bq, imported.Bq);
            }
            else
            {
                StringAssert.Contains(text, "CO[redacted]|CPmain|");
                StringAssert.Contains(text, "<-- 941AC[redacted]|AD[redacted]|CQY|AFcafé|");
                StringAssert.Contains(text, "CN[omitted: ambiguous field]|CPmain|");
                StringAssert.Contains(text, "<-- [message omitted: unrecognized SIP structure]");
            }

            provider.Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            export = withCredentials.ExecuteAsync(null);
            var dialog = window.OwnedWindows.Single();
            Layout(dialog);
            StringAssert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>().First(block => block.Text?.Contains("reusable") == true).Text!, "patron PIN");
            RespondToConfirmation(window, false);
            await export;
            Assert.HasCount(2, provider.Saves);
            CollectionAssert.AreEqual(exported, await File.ReadAllBytesAsync(path));

            export = withCredentials.ExecuteAsync(null);
            RespondToConfirmation(window, true);
            provider.Result.SetResult(StorageProxy.File(path));
            ConfirmLinuxExportOverwrite(window);
            await export;
            var fullExport = await File.ReadAllBytesAsync(path);
            if (settings)
            {
                using var source = new MemoryStream(fullExport);
                var imported = await SettingsStore.ImportAsync(source);
                Assert.AreEqual("test-secret", imported.Password);
                Assert.AreEqual("2468", imported.PatronPin);
            }
            else
            {
                CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(raw.Replace("\n", Environment.NewLine)), fullExport);
            }
            Assert.AreEqual(raw, model.LogDocument.Text);
            Assert.AreEqual("test-secret", model.Fields.Password);
            Assert.AreEqual("2468", model.Fields.PatronPin);
            CollectionAssert.AreEqual(savedDefaults, await File.ReadAllBytesAsync(store.FilePath));
            Assert.HasCount(2, Directory.GetFiles(directory.Path));
        }
        finally
        {
            provider.Result.TrySetResult(null);
            foreach (var dialog in window.OwnedWindows.ToArray()) { dialog.Close(); }
            window.Close();
        }
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow("ExportLogMenuItem", "txt")]
    [DataRow("ExportSettingsMenuItem", "sipc")]
    public Task CancellingFinalExportPathConfirmationPreservesExistingFile(string menuItem, string extension) => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var path = Path.Combine(directory.Path, "draft." + extension);
        await File.WriteAllTextAsync(path, "original export");
        var provider = new ExportStorageProvider();
        // The portal returned an extensionless name and Avalonia added the suffix.
        provider.Result.SetResult(StorageProxy.File(path));
        using var model = new MainWindowViewModel { Fields = SampleFields() };
        model.LogDocument.Text = "--> 96";
        var window = new MainWindow { DataContext = model };
        TestStorageProviderFactory.Windows.Add(window, provider);
        window.Show();
        try
        {
            var action = FileAction(window, menuItem);
            var export = action.ExecuteAsync(null);
            var dialog = window.OwnedWindows.Single();
            Layout(dialog);
            Assert.IsTrue(dialog.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text?.Contains(path, StringComparison.Ordinal) == true));
            Assert.IsFalse(action.CanExecute(null));
            RespondToConfirmation(window, false);
            await export;

            Assert.AreEqual("original export", await File.ReadAllTextAsync(path));
            CollectionAssert.AreEqual(new[] { path }, Directory.GetFileSystemEntries(directory.Path));
            Assert.IsFalse(model.HasError);
            Assert.IsTrue(string.IsNullOrEmpty(window.FindControl<TextBlock>("AccessibilityAnnouncement")!.Text));
            Assert.IsTrue(action.CanExecute(null));
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.ToArray()) { dialog.Close(); }
            window.Close();
        }
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task ReplacementFailurePreservesDestinationAndDoesNotAnnounceSuccess(bool settings) => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var path = Path.Combine(directory.Path, settings ? "settings.sipc" : "messages.txt");
        // An exclusive Windows handle blocks the destination snapshot. On Unix a directory forces rename to fail.
        if (!OperatingSystem.IsWindows()) { Directory.CreateDirectory(path); }
        var original = OperatingSystem.IsWindows() ? path : Path.Combine(path, "original");
        await File.WriteAllTextAsync(original, "preserve");
        using var lockFile = OperatingSystem.IsWindows()
            ? File.Open(original, FileMode.Open, FileAccess.Read, FileShare.None)
            : null;
        var provider = new ExportStorageProvider();
        provider.Result.SetResult(StorageProxy.File(path));
        using var model = new MainWindowViewModel { Fields = SampleFields() };
        var window = new MainWindow { DataContext = model };
        TestStorageProviderFactory.Windows.Add(window, provider);
        window.Show();
        try
        {
            var action = FileAction(window, settings ? "ExportSettingsMenuItem" : "ExportLogMenuItem");
            await action.ExecuteAsync(null);
            lockFile?.Dispose();
            StringAssert.StartsWith(model.ErrorMessage!, "Could not export");
            Assert.IsTrue(string.IsNullOrEmpty(window.FindControl<TextBlock>("AccessibilityAnnouncement")!.Text));
            Assert.AreEqual("preserve", await File.ReadAllTextAsync(original));
            CollectionAssert.AreEqual(new[] { path }, Directory.GetFileSystemEntries(directory.Path));
        }
        finally { window.Close(); }
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task StreamOnlyProviderPreservesExportBehaviorAndReceivesOnlyPreparedContent() => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var path = Path.Combine(directory.Path, "export");
        var opens = 0;
        var file = StorageProxy.Create<IStorageFile>((name, _) => name switch
        {
            "get_Path" => new Uri("content://test/export"),
            nameof(IStorageFile.OpenWriteAsync) => OpenDestination(),
            _ => throw new NotSupportedException(name)
        });
        Task<Stream> OpenDestination()
        {
            opens++;
            return Task.FromResult<Stream>(File.OpenWrite(path));
        }
        var provider = new ExportStorageProvider();
        provider.Result.SetResult(file);
        await File.WriteAllTextAsync(path, new string('x', 1000));
        using var model = new MainWindowViewModel { Fields = SampleFields() };
        model.Fields.Port = null!;
        model.LogDocument.Text = "--> 9300COlogin-secret|";
        var window = new MainWindow { DataContext = model };
        TestStorageProviderFactory.Windows.Add(window, provider);
        window.Show();
        try
        {
            await FileAction(window, "ExportSettingsMenuItem").ExecuteAsync(null);
            Assert.AreEqual(0, opens);
            Assert.AreEqual(new string('x', 1000), await File.ReadAllTextAsync(path));
            await FileAction(window, "ExportLogMenuItem").ExecuteAsync(null);
            Assert.AreEqual(1, opens);
            Assert.AreEqual("--> 9300CO[redacted]|", await File.ReadAllTextAsync(path));
        }
        finally { window.Close(); }
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task ImportKeepsPreviousSettingsOnFailureAndNormalizesRangesForExecutionAndReset() => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var path = Path.Combine(directory.Path, "settings.sipc");
        var provider = new ExportStorageProvider { OpenFiles = [StorageProxy.File(path)] };
        using var model = new MainWindowViewModel { Fields = SampleFields(), SelectedCommand = Choice(SipCommand.PatronInformation) };
        var original = model.Fields;
        var window = new MainWindow { DataContext = model };
        TestStorageProviderFactory.Windows.Add(window, provider);
        window.Show();
        try
        {
            var import = FileAction(window, "ImportSettingsMenuItem");
            await File.WriteAllTextAsync(path, """{"server":"different","port":null}""");
            await import.ExecuteAsync(null);
            StringAssert.Contains(model.ErrorMessage!, "Server and port must be text");
            Assert.AreSame(original, model.Fields);

            string? request = null;
            await using var server = new SipServer(async (stream, token) =>
            {
                request = await ReadMessage(stream, token);
                await WriteMessage(stream, "941", token);
            });
            await File.WriteAllTextAsync(path, $$"""{"server":"127.0.0.1","port":"{{server.Port}}","bp":null,"bq":null,"patronBarcode":"P123","patronPIN":null}""");
            await import.ExecuteAsync(null);
            Assert.AreNotSame(original, model.Fields);
            Assert.AreEqual("", model.Fields.Bp);
            Assert.AreEqual("", model.Fields.Bq);
            await model.ConnectCommand.ExecuteAsync(null);
            await model.ExecuteCommand.ExecuteAsync(null);
            await server.Completion;
            Assert.IsFalse(model.HasError);
            StringAssert.Contains(request!, "AAP123|");
            Assert.IsFalse(request!.Contains("|BP", StringComparison.Ordinal) || request.Contains("|BQ", StringComparison.Ordinal));

            var reset = FileAction(window, "ResetOptionsMenuItem").ExecuteAsync(null);
            RespondToConfirmation(window, true);
            await reset;
            Assert.AreEqual("1", model.Fields.Bp);
            Assert.AreEqual("5", model.Fields.Bq);
        }
        finally { window.Close(); }
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    private static IAsyncRelayCommand FileAction(MainWindow window, string name)
        => (IAsyncRelayCommand)window.FindControl<MenuItem>(name)!.Command!;

    private static void ConfirmLinuxExportOverwrite(MainWindow window)
    {
        if (!OperatingSystem.IsLinux()) { return; }
        Layout(window);
        RespondToConfirmation(window, true);
    }
}
