using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Clc.Sip.Desktop.Models;
using Clc.Sip.Desktop.Services;
using Clc.Sip.Desktop.Tests.TestSupport;
using Clc.Sip.Desktop.ViewModels;
using Clc.Sip.Desktop.Views;
using static Clc.Sip.Desktop.Tests.TestSupport.SessionTestData;
using static Clc.Sip.Desktop.Tests.TestSupport.SipServer;

namespace Clc.Sip.Desktop.Tests;

public sealed partial class DesktopParityTests
{
    private const string EndpointChangeMessage = "Disconnected because the server or port changed. Reconnect to continue.";

    [TestMethod]
    public Task InternationalizedEndpointUsesItsAsciiDnsNameForDialingAndComparison() => ui.Dispatch(async () =>
    {
        await using var server = new SipServer(async (stream, token) =>
            Assert.AreEqual(0, await stream.ReadAsync(new byte[1], token)));
        string? dialed = null;
        using var session = new SipSession((connection, token) =>
        {
            dialed = connection.hostname;
            connection.hostname = "127.0.0.1"; // Stand in for DNS without resolving the fixture names.
            return connection.ConnectAsync(token).AsTask();
        });
        using var model = new MainWindowViewModel(session);
        model.Fields.Server = "οσ.example.test";
        model.Fields.Port = server.Port.ToString();
        await model.ConnectCommand.ExecuteAsync(null);
        Assert.IsTrue(model.IsConnected);
        Assert.AreEqual("xn--0xai.example.test", dialed);
        model.Fields.Server = "XN--0XAI.example.test";
        Assert.IsTrue(model.IsConnected);
        var other = model.Fields.Copy();
        other.Server = "ος.example.test";
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync(SipCommand.Login, other, new(), "UTF-8", true));
        model.Fields = other;
        Assert.IsFalse(model.IsConnected || model.LoginCommand.CanExecute(null) || model.ExecuteCommand.CanExecute(null));
        await server.Completion;
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [DataRow("[::1]:")]
    [DataRow("［：：１］：")]
    public Task EmbeddedIpv6PortIsRejectedForConnectingAndSending(string endpointPrefix) => ui.Dispatch(async () =>
    {
        var received = 0;
        await using var server = new SipServer(async (stream, token) => { received = await stream.ReadAsync(new byte[1], token); });
        var attempts = 0;
        using var session = new SipSession((connection, token) =>
        {
            attempts++;
            Assert.AreEqual("::1", connection.hostname);
            connection.hostname = "127.0.0.1"; // Use the IPv4 loopback fixture for the transport.
            return connection.ConnectAsync(token).AsTask();
        });
        using var model = new MainWindowViewModel(session);
        model.Fields.Server = "::1";
        model.Fields.Port = server.Port.ToString();
        await model.ConnectCommand.ExecuteAsync(null);
        model.Fields.Server = "[::1]";
        Assert.IsTrue(model.IsConnected, "A bracketed address without a port is equivalent.");

        var embeddedPort = server.Port == 5002 ? 5003 : 5002;
        var invalid = model.Fields.Copy();
        invalid.Server = endpointPrefix + embeddedPort;
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteAsync(SipCommand.Login, invalid, new(), "UTF-8", true));

        model.Fields.Server = invalid.Server;
        Assert.IsFalse(model.IsConnected || model.LoginCommand.CanExecute(null) || model.ExecuteCommand.CanExecute(null));
        await server.Completion;
        Assert.AreEqual(0, received);
        await model.ConnectCommand.ExecuteAsync(null);
        Assert.AreEqual(1, attempts);
        Assert.IsFalse(model.IsConnected);
        StringAssert.Contains(model.ErrorMessage!, "Port field");
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [DataRow("reload")]
    [DataRow("import")]
    [DataRow("server")]
    [DataRow("port")]
    public Task EndpointChangeRequiresExplicitReconnect(string change) => ui.Dispatch(async () =>
    {
        using var directory = new ScratchDirectory();
        var store = new SettingsStore(Path.Combine(directory.Path, "settings.json"));
        await using var first = new SipServer(async (stream, token) =>
            Assert.AreEqual(0, await stream.ReadAsync(new byte[1], token), "The previous server received request bytes."));
        await using var next = new SipServer(async (stream, token) =>
        {
            StringAssert.StartsWith(await ReadMessage(stream, token), "93");
            await WriteMessage(stream, "941", token);
            StringAssert.StartsWith(await ReadMessage(stream, token), "11");
            await WriteMessage(stream, "12", token);
        });
        var attempts = 0;
        using var session = new SipSession((connection, token) =>
        {
            attempts++;
            return connection.ConnectAsync(token).AsTask();
        });
        using var model = new MainWindowViewModel(session, store);
        model.Fields.Server = "127.0.0.1";
        model.Fields.Port = first.Port.ToString();
        var selected = SampleFields();
        selected.Server = "127.0.0.1";
        selected.Port = next.Port.ToString();
        var path = Path.Combine(directory.Path, "training.sipc");
        var window = new MainWindow { DataContext = model };
        TestStorageProviderFactory.Windows.Add(window, new ExportStorageProvider { OpenFiles = [StorageProxy.File(path)] });
        window.Show();
        try
        {
            var message = window.FindControl<TextBlock>("OperationMessageText")!;
            var oldPort = model.Fields.Port;
            Assert.IsFalse(model.HasOperationMessage || message.IsEffectivelyVisible);
            await model.ConnectCommand.ExecuteAsync(null);
            Assert.IsTrue(model.IsConnected);
            switch (change)
            {
                case "reload":
                    await File.WriteAllTextAsync(store.FilePath, "{");
                    Assert.IsFalse(await model.ReloadDefaultsAsync());
                    Assert.IsTrue(model.HasError);
                    await store.SaveAsync(new() { Defaults = selected, ConnectOnStartup = true });
                    Assert.IsTrue(await model.ReloadDefaultsAsync());
                    break;
                case "import":
                    await using (var file = File.Create(path)) { await SettingsStore.ExportAsync(file, selected); }
                    await FileAction(window, "ImportSettingsMenuItem").ExecuteAsync(null);
                    break;
                case "server":
                    window.FindControl<TextBox>("ServerField")!.Text = "localhost";
                    break;
                case "port":
                    window.FindControl<TextBox>("PortField")!.Text = selected.Port;
                    break;
            }
            Layout(window);
            Assert.IsFalse(model.IsConnected || session.IsConnected);
            Assert.AreEqual("Not connected", model.Status);
            Assert.IsFalse(model.HasError);
            Assert.IsTrue(message.IsEffectivelyVisible);
            Assert.AreEqual(EndpointChangeMessage, message.Text);
            Assert.IsFalse(window.FindControl<Button>("LoginButton")!.IsEffectivelyEnabled);
            Assert.IsFalse(window.FindControl<Button>("ExecuteButton")!.IsEffectivelyEnabled);
            Assert.IsTrue(window.FindControl<Button>("ConnectButton")!.IsEffectivelyEnabled);
            await first.Completion;

            window.FindControl<TextBox>("ServerField")!.Text = "127.0.0.1";
            Assert.AreEqual(EndpointChangeMessage, message.Text);
            window.FindControl<TextBox>("PortField")!.Text = oldPort;
            Assert.IsFalse(model.IsConnected || session.IsConnected);
            Assert.AreEqual(EndpointChangeMessage, message.Text);
            Assert.AreEqual(1, attempts);

            model.Fields.Port = selected.Port;
            await model.ConnectCommand.ExecuteAsync(null);
            Layout(window);
            Assert.IsFalse(model.HasOperationMessage || message.IsEffectivelyVisible);
            Assert.IsTrue(model.LoginCommand.CanExecute(null) && model.ExecuteCommand.CanExecute(null));
            await model.LoginCommand.ExecuteAsync(null);
            await model.ExecuteCommand.ExecuteAsync(null);
            await next.Completion;
            StringAssert.Contains(model.LogDocument.Text, "<-- 12");
            Assert.IsFalse(model.HasError);
        }
        finally { window.Close(); }
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task EndpointNoticeAndConnectionFailureShareTheMessageRow(bool dark) => ui.Dispatch(async () =>
    {
        const string failure = "Connection timed out.";
        var reconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new SipServer(async (stream, token) =>
            Assert.AreEqual(0, await stream.ReadAsync(new byte[1], token)));
        using var session = new SipSession((connection, token) => connection.hostname == "127.0.0.1"
            ? connection.ConnectAsync(token).AsTask() : reconnect.Task);
        using var model = new MainWindowViewModel(session);
        model.Preferences.DarkTheme = dark;
        var window = new MainWindow { DataContext = model, Width = 1060, Height = 720 };
        window.Show();
        try
        {
            var serverField = window.FindControl<TextBox>("ServerField")!;
            var portField = window.FindControl<TextBox>("PortField")!;
            var area = window.FindControl<Border>("OperationMessageArea")!;
            var icon = window.FindControl<PathIcon>("EndpointNoticeIcon")!;
            var message = window.FindControl<TextBlock>("OperationMessageText")!;
            var dismiss = window.FindControl<Button>("DismissOperationMessageButton")!;
            serverField.Text = "127.0.0.1";
            portField.Text = server.Port.ToString();
            Layout(window);
            Assert.IsFalse(area.IsVisible);
            Assert.IsNull(model.OperationMessage);

            await model.ConnectCommand.ExecuteAsync(null);
            serverField.Text = "another.example.test";
            Layout(window);
            Assert.AreEqual(EndpointChangeMessage, message.Text);
            Assert.IsTrue(area.IsVisible);
            Assert.AreEqual(AutomationLiveSetting.Polite, Peer(message).GetLiveSetting());
            AssertNamed(dismiss, "Dismiss message");
            Assert.IsTrue(icon.IsEffectivelyVisible);
            Assert.IsFalse(Peer(icon).IsControlElement());
            Assert.AreEqual(Color.Parse(dark ? "#3A3020" : "#FFF8E6"), ((ISolidColorBrush)area.Background!).Color);
            Assert.AreEqual(Color.Parse(dark ? "#E9BD68" : "#795400"), ((ISolidColorBrush)message.Foreground!).Color);
            Assert.AreEqual(Color.Parse(dark ? "#E9BD68" : "#946200"), ((ISolidColorBrush)icon.Foreground!).Color);
            var noticeBounds = area.Bounds.Inflate(area.Margin);
            SaveFrame(window, dark ? "endpoint-change-dark" : "endpoint-change-light");

            window.SetRenderScaling(1.5);
            area.MaxWidth = 360;
            Layout(window);
            Assert.IsTrue(message.TextLayout.TextLines.Count > 1);
            Assert.IsFalse(message.TextLayout.TextLines.Any(line => line.HasOverflowed || line.HasCollapsed));
            Assert.IsTrue(icon.Bounds.Right < message.Bounds.Left);
            Assert.AreEqual(message.Bounds.Center.Y, icon.Bounds.Center.Y, 1);
            SaveFrame(window, dark ? "endpoint-change-narrow-dark" : "endpoint-change-narrow-light");
            area.ClearValue(Border.MaxWidthProperty);
            window.SetRenderScaling(1);

            var attempt = model.ConnectCommand.ExecuteAsync(null);
            try
            {
                Layout(window);
                Assert.IsTrue(model.IsConnecting);
                Assert.IsFalse(area.IsVisible);
                Assert.IsNull(model.OperationMessage);
            }
            finally { reconnect.TrySetException(new TimeoutException(failure)); }
            await attempt;
            Layout(window);
            Assert.IsTrue(area.IsVisible);
            Assert.AreEqual(failure, model.ErrorMessage);
            Assert.AreEqual(failure, message.Text);
            Assert.IsFalse(icon.IsEffectivelyVisible);
            Assert.AreEqual(AutomationLiveSetting.Assertive, Peer(message).GetLiveSetting());
            AssertNamed(dismiss, "Dismiss error");
            Assert.AreEqual(Color.Parse(dark ? "#452C2C" : "#FFF0F0"), ((ISolidColorBrush)area.Background!).Color);
            Assert.AreEqual(Color.Parse(dark ? "#FFB5B5" : "#A62929"), ((ISolidColorBrush)message.Foreground!).Color);
            Assert.AreEqual(noticeBounds, area.Bounds);
            SaveFrame(window, dark ? "endpoint-reconnect-error-dark" : "endpoint-reconnect-error-light");

            model.DismissOperationMessageCommand.Execute(null);
            Assert.IsFalse(area.IsVisible);
            Assert.IsNull(model.OperationMessage);
        }
        finally { window.Close(); }
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task EquivalentEndpointAndUnrelatedEditsPreserveTheConnectionAfterFieldsReplacement() => ui.Dispatch(async () =>
    {
        await using var server = new SipServer(async (stream, token) =>
        {
            StringAssert.Contains(await ReadMessage(stream, token), "ABnew-item|");
            await WriteMessage(stream, "18", token);
            Assert.AreEqual(0, await stream.ReadAsync(new byte[1], token));
        });
        using var model = new MainWindowViewModel { Fields = SampleFields(), SelectedCommand = Choice(SipCommand.ItemInformation) };
        var old = model.Fields;
        old.Server = "localhost";
        old.Port = server.Port.ToString();
        await model.ConnectCommand.ExecuteAsync(null);
        var copy = old.Copy();
        copy.Server = " LOCALHOST ";
        copy.Port = " 0" + old.Port + " ";
        model.Fields = copy;
        old.Port = "";
        copy.PatronBarcode = "new-patron";
        copy.ItemBarcode = "new-item";
        copy.Ao = "new-institution";
        Assert.IsTrue(model.LoginCommand.CanExecute(null) && model.ExecuteCommand.CanExecute(null));
        Assert.IsNull(model.OperationMessage);
        await model.ExecuteCommand.ExecuteAsync(null);
        Assert.IsTrue(model.IsConnected && !model.HasError);
        copy.Server = "127.0.0.1";
        Assert.IsFalse(model.IsConnected, "A distinct configured hostname requires reconnection even on loopback.");
        await server.Completion;
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task EndpointChangeDuringConnectRetiresTheAttemptEvenAfterSwitchingBack(bool switchBack) => ui.Dispatch(async () =>
    {
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new SipServer(async (stream, token) =>
            Assert.AreEqual(0, await stream.ReadAsync(new byte[1], token)));
        using var session = new SipSession(async (connection, token) =>
        {
            await connection.ConnectAsync(token);
            opened.SetResult();
            await finish.Task;
        });
        using var model = new MainWindowViewModel(session);
        model.Fields.Server = "127.0.0.1";
        model.Fields.Port = server.Port.ToString();
        var attempt = model.ConnectCommand.ExecuteAsync(null);
        try
        {
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(session.IsConnected, "The connector has not finished.");
            model.Fields.Server = "another.example.test";
            if (switchBack) { model.Fields.Server = "127.0.0.1"; }
        }
        finally { finish.TrySetResult(); }
        await attempt;
        Assert.IsFalse(model.IsConnected || model.IsConnecting || session.IsConnected);
        Assert.AreEqual("Not connected", model.Status);
        Assert.IsNull(model.OperationMessage);
        Assert.IsFalse(model.LoginCommand.CanExecute(null) || model.ExecuteCommand.CanExecute(null));
        Assert.IsTrue(model.ConnectCommand.CanExecute(null));
        await server.Completion;
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

    [TestMethod]
    public Task EndpointChangePreservesSentResponseAndRejectsQueuedCommand() => ui.Dispatch(async () =>
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new SipServer(async (stream, token) =>
        {
            StringAssert.StartsWith(await ReadMessage(stream, token), "93");
            received.SetResult();
            await reply.Task.WaitAsync(token);
            await WriteMessage(stream, "941", token);
            Assert.AreEqual(0, await stream.ReadAsync(new byte[1], token), "A queued command reached the old socket.");
        });
        using var session = new SipSession();
        using var model = new MainWindowViewModel(session);
        model.Fields.Server = "127.0.0.1";
        model.Fields.Port = server.Port.ToString();
        await model.ConnectCommand.ExecuteAsync(null);
        var login = model.LoginCommand.ExecuteAsync(null);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = session.ExecuteAsync(SipCommand.Checkout, model.Fields, new(), "UTF-8", true);
        try
        {
            Assert.IsFalse(queued.IsCompleted);
            model.Fields.Server = "training.example.test";
            model.Fields.Server = "127.0.0.1";
            Assert.IsFalse(session.IsConnected || model.IsConnected);
        }
        finally { reply.TrySetResult(); }
        await login;
        await Assert.ThrowsAsync<InvalidOperationException>(() => queued);
        await server.Completion;
        StringAssert.Contains(model.LogDocument.Text, "<-- 941");
        Assert.IsFalse(model.HasError || model.IsConnected);
        Assert.AreEqual("Not connected", model.Status);
        Assert.AreEqual(EndpointChangeMessage, model.OperationMessage);
        return true;
    }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
}
