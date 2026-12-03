using Avalonia.Styling;
using Clc.Sip.Desktop.Models;
using Clc.Sip.Desktop.Services;
using Clc.Sip.Desktop.Tests.TestSupport;
using Clc.Sip.Desktop.ViewModels;
using Clc.Sip.Desktop.Views;
using static Clc.Sip.Desktop.Tests.TestSupport.SessionTestData;

namespace Clc.Sip.Desktop.Tests;

public sealed partial class DesktopParityTests
{
    [TestMethod]
    public Task FirstPreferenceSavePreservesSettingsRestoredSinceStartup() => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var store = new SettingsStore(Path.Combine(directory.Path, "settings.json"));
        using var model = new MainWindowViewModel(settingsStore: store);
        Assert.IsTrue(await model.ReloadDefaultsAsync());
        var restored = """{"defaults":{"server":"restored.example.test","port":"5002"}}"""u8.ToArray();
        await File.WriteAllBytesAsync(store.FilePath, restored);
        await model.ToggleThemeCommand.ExecuteAsync(null);
        CollectionAssert.AreEqual(restored, await File.ReadAllBytesAsync(store.FilePath));
        Assert.IsTrue(model.Preferences.DarkTheme && model.HasError);
        Assert.IsTrue(await model.ReloadDefaultsAsync());
        Assert.IsFalse(model.HasError);
        await model.ToggleThemeCommand.ExecuteAsync(null);
        var saved = await store.LoadAsync();
        Assert.IsTrue(saved.DarkTheme);
        Assert.AreEqual("restored.example.test", saved.Defaults.Server);
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task PartiallyRepairedDefaultsRemainProtectedUntilTheyPassSaveValidation() => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var store = new SettingsStore(Path.Combine(directory.Path, "settings.json"));
        using var model = new MainWindowViewModel(settingsStore: store);
        await File.WriteAllBytesAsync(store.FilePath, RecoverableDefaults());
        Assert.IsFalse(await model.ReloadDefaultsAsync());
        var partial = """{"defaults":{"server":"training.example.test"},"encodingName":"UTF-8","updateFeedUrl":"invalid"}"""u8.ToArray();
        await File.WriteAllBytesAsync(store.FilePath, partial);
        Assert.IsFalse(await model.ReloadDefaultsAsync());
        StringAssert.Contains(model.ErrorMessage!, "GitHub repository URL");
        await model.ToggleThemeCommand.ExecuteAsync(null);
        CollectionAssert.AreEqual(partial, await File.ReadAllBytesAsync(store.FilePath));
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task ThemeRestoresRecoveryWarningAfterManualConnection() => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var store = new SettingsStore(Path.Combine(directory.Path, "settings.json"));
        var original = RecoverableDefaults();
        await File.WriteAllBytesAsync(store.FilePath, original);
        await using var server = new SipServer(async (stream, token) =>
            Assert.AreEqual(0, await stream.ReadAsync(new byte[1], token)));
        using var model = new MainWindowViewModel(settingsStore: store);
        Assert.IsFalse(await model.ReloadDefaultsAsync());
        model.Fields.Server = "127.0.0.1";
        model.Fields.Port = server.Port.ToString();
        await model.ConnectCommand.ExecuteAsync(null);
        Assert.IsTrue(model.IsConnected);
        StringAssert.Contains(model.ErrorMessage!, "Could not load defaults");
        model.DismissOperationMessageCommand.Execute(null);
        Assert.IsFalse(model.HasError);
        await model.ToggleThemeCommand.ExecuteAsync(null);
        Assert.IsTrue(model.Preferences.DarkTheme);
        StringAssert.Contains(model.ErrorMessage!, "Could not load defaults");
        StringAssert.Contains(model.ErrorMessage!, "in memory");
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(store.FilePath));
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    private static byte[] RecoverableDefaults() => """
        {"defaults":{"server":"training.example.test","port":"5002","username":"test-user","password":"synthetic"},
         "encodingName":"unsupported-test-encoding","connectOnStartup":true,"checkUpdatesOnStartup":true}
        """u8.ToArray();

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task FailedDefaultsLoadPreservesFileAndThemeUntilRepair(bool explicitSave) => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var store = new SettingsStore(Path.Combine(directory.Path, "settings.json"));
        var original = RecoverableDefaults();
        await File.WriteAllBytesAsync(store.FilePath, original);
        using var fixture = new UpdateServiceTests.UpdateFixture();
        var connects = 0;
        using var session = new SipSession((_, _) => { connects++; return Task.CompletedTask; });
        using var model = new MainWindowViewModel(session, store, fixture.CreateService());
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            // Neither a startup flag in memory nor the flags in the unreadable file should run startup actions.
            model.Preferences.ConnectOnStartup = true;
            await model.InitializeAsync();
            var error = model.ErrorMessage;
            await model.ToggleThemeCommand.ExecuteAsync(null);
            CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(store.FilePath));
            Assert.IsTrue(model.Preferences.DarkTheme);
            Assert.AreEqual(ThemeVariant.Dark, window.ActualThemeVariant);
            Assert.AreEqual(0, connects);
            Assert.IsNull(fixture.RequestedRepository);
            StringAssert.Contains(error!, "Could not load defaults");
            Assert.AreEqual(error, model.ErrorMessage);

            var repaired = new AppPreferences { Defaults = SampleFields(), DarkTheme = true };
            if (explicitSave) { await model.SavePreferencesAsync(repaired); }
            else
            {
                await store.SaveAsync(repaired);
                await model.ReloadDefaultsAsync();
            }
            Assert.IsFalse(model.HasError);
            await model.ToggleThemeCommand.ExecuteAsync(null);
            var saved = await store.LoadAsync();
            Assert.IsFalse(saved.DarkTheme);
            Assert.AreEqual(repaired.Defaults.Server, saved.Defaults.Server);
            Assert.AreEqual(repaired.Defaults.Password, saved.Defaults.Password);
        }
        finally { window.Close(); }
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task FailedReloadKeepsLastGoodFieldsAndRestartPreservesTheFailedFile() => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var store = new SettingsStore(Path.Combine(directory.Path, "settings.json"));
        await store.SaveAsync(new() { Defaults = SampleFields() });
        using var fixture = new UpdateServiceTests.UpdateFixture();
        using var model = new MainWindowViewModel(settingsStore: store,
            updates: fixture.CreateService((_, _, _) => Task.FromResult(true)));
        await model.ReloadDefaultsAsync();
        var preferences = model.Preferences;
        var fields = model.Fields;
        fields.ItemBarcode = "current-item";
        await model.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.IsTrue(model.UpdateReady);

        var original = RecoverableDefaults();
        await File.WriteAllBytesAsync(store.FilePath, original);
        await model.ReloadDefaultsAsync();
        Assert.AreSame(preferences, model.Preferences);
        Assert.AreSame(fields, model.Fields);
        Assert.AreEqual("current-item", model.Fields.ItemBarcode);
        var error = model.ErrorMessage;
        StringAssert.Contains(error!, "Could not load defaults");
        await model.ToggleThemeCommand.ExecuteAsync(null);
        var restarting = false;
        model.RestartRequested += () => restarting = true;
        await model.RestartUpdateCommand.ExecuteAsync(null);
        Assert.IsTrue(restarting);
        Assert.AreEqual(error, model.ErrorMessage);
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(store.FilePath));
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task QueuedPreferenceChangesRespectRecoveryAfterAFailedExplicitSave() => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var store = new SettingsStore(Path.Combine(directory.Path, "settings.json"));
        var original = RecoverableDefaults();
        await File.WriteAllBytesAsync(store.FilePath, original);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repaired = new AppPreferences { Defaults = SampleFields() };
        var writes = 0;
        using var model = new MainWindowViewModel(null, store, null, async value =>
        {
            writes++;
            if (value == repaired)
            {
                entered.SetResult();
                await release.Task;
                throw new IOException("Simulated settings write failure.");
            }
            await store.SaveAsync(value);
        });
        await model.ReloadDefaultsAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => model.SavePreferencesAsync(new() { EncodingName = "invalid-encoding" }));
        var save = model.SavePreferencesAsync(repaired);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var toggle = model.ToggleThemeCommand.ExecuteAsync(null);
        var reload = model.ReloadDefaultsAsync();
        try { Assert.IsFalse(toggle.IsCompleted || reload.IsCompleted); }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<IOException>(() => save);
        await Task.WhenAll(toggle, reload);
        Assert.IsTrue(model.Preferences.DarkTheme);
        Assert.AreEqual(1, writes);
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(store.FilePath));
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task EarlyThemeChangeChecksUnreadDefaultsAndOnlyARepairEndsRecovery() => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var store = new SettingsStore(Path.Combine(directory.Path, "settings.json"));
        var original = RecoverableDefaults();
        await File.WriteAllBytesAsync(store.FilePath, original);
        using var model = new MainWindowViewModel(settingsStore: store);
        await model.ToggleThemeCommand.ExecuteAsync(null);
        Assert.IsTrue(model.Preferences.DarkTheme);
        StringAssert.Contains(model.ErrorMessage!, "Could not load defaults");
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(store.FilePath));

        File.Move(store.FilePath, Path.Combine(directory.Path, "settings-under-repair.json"));
        await model.ReloadDefaultsAsync();
        await model.ToggleThemeCommand.ExecuteAsync(null);
        Assert.IsFalse(File.Exists(store.FilePath));
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task MissingDefaultsKeepFirstRunStartupAndPreferencePersistence() => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var store = new SettingsStore(Path.Combine(directory.Path, "first-run", "settings.json"));
        using var fixture = new UpdateServiceTests.UpdateFixture();
        using var model = new MainWindowViewModel(settingsStore: store, updates: fixture.CreateService());
        await model.InitializeAsync();
        Assert.IsFalse(model.HasError || model.IsConnected || File.Exists(store.FilePath));
        Assert.AreEqual("", model.Fields.Server);
        Assert.AreEqual(UpdateService.DefaultRepositoryUrl, fixture.RequestedRepository);
        await model.ToggleThemeCommand.ExecuteAsync(null);
        Assert.IsTrue((await store.LoadAsync()).DarkTheme);
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
}
