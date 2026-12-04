using System.IO.Compression;
using Clc.Sip.Desktop.Services;
using Clc.Sip.Desktop.Tests.TestSupport;

namespace Clc.Sip.Desktop.Tests;

[TestClass]
public sealed class MacOSUpdateBundleTests
{
    private const string Contents = MacOSUpdateBundle.ArchiveBundleName + "/Contents/";

    [TestMethod]
    public void FindsARenamedInstalledBundleAndRequiresItsIdentity()
    {
        using var scratch = new ScratchDirectory();
        var app = Path.Combine(scratch.Path, "An installed app.app");
        var contents = Path.Combine(app, "Contents");
        foreach (var name in new[] { "MacOS", "Resources", "Frameworks" }) { Directory.CreateDirectory(Path.Combine(contents, name)); }
        var executable = Path.Combine(contents, "MacOS", MacOSUpdateBundle.Executable);
        File.WriteAllText(executable, "fixture");
        File.WriteAllText(Path.Combine(contents, "Resources", MacOSUpdateBundle.Executable + ".dll"), "fixture");
        var plist = Path.Combine(contents, "Info.plist");
        const string xml = """
            <plist><dict>
              <key>CFBundleExecutable</key>
              <string>sip-testing-tool</string>
              <key>CFBundleIdentifier</key>
              <string>org.clcohio.siptestingtool</string>
              <key>CFBundlePackageType</key>
              <string>APPL</string>
            </dict></plist>
            """;
        File.WriteAllText(plist, xml);
        Assert.AreEqual(app, MacOSUpdateBundle.FindInstalledBundle(executable));
        Assert.IsNull(MacOSUpdateBundle.FindInstalledBundle(Path.Combine(scratch.Path, MacOSUpdateBundle.Executable)));
        File.WriteAllText(plist, xml.Replace("org.clcohio.siptestingtool", "example.different-app", StringComparison.Ordinal));
        Assert.IsNull(MacOSUpdateBundle.FindInstalledBundle(executable));
    }

    [TestMethod]
    public void AcceptsThePackagedRelativeLinksAndAppleDoubleMetadata()
    {
        using var stream = Archive(
            (Contents + "Resources/de/sip-testing-tool.resources.dll", null),
            (Contents + "MacOS/de", "../Resources/de"),
            ("__MACOSX/._SIP Testing Tool.app", null),
            ("__MACOSX/" + Contents + "Resources/._app.icns", null));
        var links = MacOSUpdateBundle.InspectArchive(stream, CancellationToken.None);
        Assert.AreEqual(1, links.Count);
        Assert.AreEqual("../Resources/de", links["Contents/MacOS/de"]);
    }

    [TestMethod]
    [DataRow("Another.app/Contents/Info.plist")]
    [DataRow(Contents + "Resources/Another.app/Contents/Info.plist")]
    [DataRow(Contents + "../unexpected")]
    [DataRow(Contents + "Resources/../../unexpected")]
    [DataRow(Contents + "Resources/..\\unexpected")]
    [DataRow("/" + Contents + "Info.plist")]
    [DataRow("__MACOSX/" + Contents + "Resources/._..")]
    [DataRow(Contents + "INFO.PLIST")]
    public void RejectsUnexpectedAndConflictingEntries(string path)
    {
        using var stream = Archive((Contents + "Info.plist", null), (path, null));
        Assert.Throws<InvalidDataException>(() => MacOSUpdateBundle.InspectArchive(stream, CancellationToken.None));
    }

    [TestMethod]
    [DataRow("../../../unrelated")]
    [DataRow("/tmp/unrelated")]
    [DataRow("../Resources/missing")]
    [DataRow("../Frameworks/fixture")]
    public void RejectsLinksThatEscapeOrTargetAnotherLink(string target)
    {
        using var stream = Archive((Contents + "Resources/fixture", null),
            (Contents + "MacOS/fixture", target), (Contents + "Frameworks/fixture", "../Resources/fixture"));
        Assert.Throws<InvalidDataException>(() => MacOSUpdateBundle.InspectArchive(stream, CancellationToken.None));
    }

    [TestMethod]
    public void RejectsChildrenOfASymbolicLinkAndCorruptZips()
    {
        using var stream = Archive((Contents + "Resources/fixture/file", null),
            (Contents + "MacOS/fixture", "../Resources/fixture"), (Contents + "MacOS/fixture/unexpected", null));
        Assert.Throws<InvalidDataException>(() => MacOSUpdateBundle.InspectArchive(stream, CancellationToken.None));
        using var corrupt = new MemoryStream("invalid ZIP"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => MacOSUpdateBundle.InspectArchive(corrupt, CancellationToken.None));
    }

    private static MemoryStream Archive(params (string Name, string? Link)[] files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, link) in files)
            {
                var entry = zip.CreateEntry(name);
                entry.ExternalAttributes = unchecked((int)((link is null ? 0x81a4u : 0xa1ffu) << 16));
                using var writer = new StreamWriter(entry.Open());
                writer.Write(link ?? "fixture");
            }
        }
        stream.Position = 0;
        return stream;
    }
}
