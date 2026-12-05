using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Clc.Sip.Desktop.Services;

internal static class MacOSUpdateBundle
{
    internal const string ArchiveBundleName = "SIP Testing Tool.app";
    internal const string Executable = "sip-testing-tool";
    internal const string AssemblyFile = Executable + ".dll";
    internal const string UpdateHelper = "sip-update-files";
    private const string Identifier = "org.clcohio.siptestingtool";
    private static readonly string[] BundleDirectories = ["MacOS", "Resources", "Frameworks"];
    private static readonly UTF8Encoding ZipEncoding = new(false, true);

    internal static string? FindInstalledBundle(string? executablePath)
    {
        if (string.IsNullOrEmpty(executablePath) || Path.GetFileName(executablePath) != Executable) { return null; }
        var directory = new FileInfo(executablePath).Directory!;
        var contents = directory.Parent;
        var app = contents?.Parent;
        try
        {
            if (contents?.Name != "Contents" || app is null || !app.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                || app.LinkTarget != null || contents.LinkTarget != null || !BundleDirectories.Contains(directory.Name)
                || !BundleDirectories.All(name => new DirectoryInfo(Path.Combine(contents.FullName, name)) is { Exists: true, LinkTarget: null })
                || !IsRegularFile(Path.Combine(contents.FullName, "MacOS", Executable))
                || !IsRegularFile(Path.Combine(contents.FullName, "Resources", AssemblyFile))
                || (directory.Name != "MacOS" && new FileInfo(executablePath).LinkTarget != "../MacOS/" + Executable))
            {
                return null;
            }
            var plist = ReadPlist(contents.FullName);
            return HasIdentity(plist) ? app.FullName : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    internal static Dictionary<string, string> InspectArchive(Stream stream, CancellationToken token)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: ZipEncoding);
        var entries = new Dictionary<string, (bool Directory, string? Link)>(StringComparer.OrdinalIgnoreCase);
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var directory = entry.FullName.EndsWith('/');
            var path = (directory ? entry.FullName[..^1] : entry.FullName).Normalize();
            var parts = path.Split('/');
            var type = (entry.ExternalAttributes >> 16) & 0xf000;
            if (parts.Any(part => part is "" or "." or ".." || part.IndexOfAny(['\\', ':', '\0']) >= 0)
                || type is not (0 or 0x4000 or 0x8000 or 0xa000)
                || (directory ? type is 0x8000 or 0xa000 || entry.Length != 0 : type == 0x4000)
                || (parts.Length == 1 && !directory)
                || parts[0] is not (ArchiveBundleName or "__MACOSX"))
            {
                throw new InvalidDataException("The macOS ZIP contains an unsafe or unexpected entry.");
            }

            string? target = null;
            if (parts[0] == "__MACOSX")
            {
                // ditto stores AppleDouble metadata for the bundle under this directory.
                if (type == 0xa000 || (parts.Length > 1 && parts[1] != ArchiveBundleName
                    && !(parts.Length == 2 && !directory && parts[1] == "._" + ArchiveBundleName))
                    || (!directory && (!parts[^1].StartsWith("._", StringComparison.Ordinal) || parts[^1][2..] is "" or "." or "..")))
                {
                    throw new InvalidDataException("The macOS ZIP contains unexpected archive metadata.");
                }
            }
            else if (parts.Skip(1).Any(part => part.EndsWith(".app", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("The macOS ZIP contains an unexpected nested application bundle.");
            }
            else if (type == 0xa000)
            {
                if (entry.Length is <= 0 or > 1024 || parts.Length != 4 || parts[1] != "Contents"
                    || !BundleDirectories.Contains(parts[2]))
                {
                    throw new InvalidDataException("The macOS ZIP contains an invalid symbolic link.");
                }
                using var content = entry.Open();
                var bytes = new byte[(int)entry.Length];
                content.ReadExactly(bytes);
                target = ZipEncoding.GetString(bytes).Normalize();
                if (!BundleDirectories.Any(name => name != parts[2] && target == $"../{name}/{parts[3]}"))
                {
                    throw new InvalidDataException("The macOS ZIP contains a symbolic link outside the published bundle layout.");
                }
                links.Add(path[(ArchiveBundleName.Length + 1)..], target);
            }

            if (!entries.TryAdd(path, (directory, target)))
            {
                throw new InvalidDataException("The macOS ZIP contains conflicting entries.");
            }
        }

        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in entries.Keys)
        {
            for (var slash = path.LastIndexOf('/'); slash >= 0; slash = path.LastIndexOf('/', slash - 1))
            {
                var parent = path[..slash];
                if (entries.TryGetValue(parent, out var entry) && !entry.Directory)
                {
                    throw new InvalidDataException("The macOS ZIP contains entries below a file or symbolic link.");
                }
                parents.Add(parent);
            }
        }
        if (!parents.Contains(ArchiveBundleName + "/Contents"))
        {
            throw new InvalidDataException("The macOS ZIP does not contain the expected application bundle.");
        }
        foreach (var target in links.Values)
        {
            var path = ArchiveBundleName + "/Contents/" + target[3..];
            if (entries.TryGetValue(path, out var entry) ? entry.Link != null : !parents.Contains(path))
            {
                throw new InvalidDataException("The macOS ZIP contains a missing or chained symbolic link target.");
            }
        }
        return links;
    }

    [SupportedOSPlatform("macos")]
    internal static void ValidateExtracted(string app, Dictionary<string, string> expectedLinks, ReleaseVersion version,
        Architecture architecture, CancellationToken token)
    {
        var root = new DirectoryInfo(app);
        if (!root.Exists || root.LinkTarget != null) { throw new InvalidDataException("The extracted macOS application bundle is missing."); }
        var directories = new Stack<DirectoryInfo>();
        directories.Push(root);
        while (directories.TryPop(out var directory))
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (entry.LinkTarget is { } link)
                {
                    var path = Path.GetRelativePath(app, entry.FullName).Normalize();
                    if (!expectedLinks.Remove(path, out var expected) || link.Normalize() != expected)
                    {
                        throw new InvalidDataException("The extracted macOS bundle contains an unexpected symbolic link.");
                    }
                    var target = Path.GetFullPath(link, directory.FullName);
                    if (!Directory.Exists(target) && !File.Exists(target))
                    {
                        throw new InvalidDataException("The extracted macOS bundle contains a broken symbolic link.");
                    }
                }
                else if (entry is DirectoryInfo subdirectory) { directories.Push(subdirectory); }
            }
        }
        if (expectedLinks.Count != 0) { throw new InvalidDataException("Extraction did not preserve the macOS bundle's symbolic links."); }

        var contents = Path.Combine(app, "Contents");
        var plist = ReadPlist(contents);
        if (!HasIdentity(plist)) { throw new InvalidDataException("The macOS bundle identifier or executable is incorrect."); }
        if (PlistValue(plist, "CFBundleVersion") != version.NumericValue || PlistValue(plist, "CFBundleShortVersionString") != version.NumericValue)
        {
            throw new InvalidDataException("The macOS bundle version does not match the selected release.");
        }

        foreach (var binary in new[] { Executable, "createdump", UpdateHelper })
        {
            var path = RequirePublishedFile(contents, "MacOS", binary);
            if ((File.GetUnixFileMode(path) & UnixFileMode.UserExecute) == 0)
            {
                throw new InvalidDataException($"The macOS file {binary} is missing its executable permission.");
            }
            VerifyArchitecture(path, architecture);
        }
        foreach (var binary in new[] { "libhostfxr.dylib", "libhostpolicy.dylib", "libcoreclr.dylib" })
        {
            VerifyArchitecture(RequirePublishedFile(contents, "Frameworks", binary), architecture);
        }
        foreach (var file in new[] { "sip-core.dll", "System.Private.CoreLib.dll", Executable + ".runtimeconfig.json", Executable + ".deps.json" })
        {
            RequirePublishedFile(contents, "Resources", file);
        }

        var assembly = RequirePublishedFile(contents, "Resources", AssemblyFile);
        var informationalVersion = FileVersionInfo.GetVersionInfo(assembly).ProductVersion;
        // The SDK can append SourceRevisionId to the tag's existing build metadata.
        var withRevision = Regex.Escape(version.Value + (version.Value.Contains('+') ? "." : "+")) + "[0-9a-f]{40}(?:[0-9a-f]{24})?";
        if (informationalVersion != version.Value && (informationalVersion is null || !Regex.IsMatch(informationalVersion, @"\A" + withRevision + @"\z")))
        {
            throw new InvalidDataException("The macOS application version does not match the selected release.");
        }
    }

    private static bool IsRegularFile(string path) => new FileInfo(path) is { Exists: true, LinkTarget: null };

    private static XElement ReadPlist(string contents)
    {
        var path = Path.Combine(contents, "Info.plist");
        if (!IsRegularFile(path)) { throw new InvalidDataException("The macOS bundle's Info.plist is missing."); }
        try
        {
            using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, MaxCharactersInDocument = 65536 });
            return XDocument.Load(reader).Element("plist")?.Element("dict")
                ?? throw new InvalidDataException("The macOS bundle's Info.plist is invalid.");
        }
        catch (XmlException ex) { throw new InvalidDataException("The macOS bundle's Info.plist is invalid.", ex); }
    }

    private static bool HasIdentity(XElement plist) => PlistValue(plist, "CFBundleIdentifier") == Identifier
        && PlistValue(plist, "CFBundleExecutable") == Executable && PlistValue(plist, "CFBundlePackageType") == "APPL";

    private static string? PlistValue(XElement plist, string key)
    {
        var matches = plist.Elements("key").Where(element => element.Value == key).Take(2).ToArray();
        return matches.Length == 1 && matches[0].ElementsAfterSelf().FirstOrDefault() is { Name.LocalName: "string" } value ? value.Value : null;
    }

    private static string RequirePublishedFile(string contents, string physicalDirectory, string file)
    {
        var path = Path.Combine(contents, physicalDirectory, file);
        // The update helper lives only in MacOS, outside the linked runtime layout.
        if (!IsRegularFile(path) || new FileInfo(path).Length == 0
            || (file != UpdateHelper && BundleDirectories.Any(name => name != physicalDirectory &&
                new FileInfo(Path.Combine(contents, name, file)).LinkTarget != $"../{physicalDirectory}/{file}")))
        {
            throw new InvalidDataException($"The macOS bundle is missing a required file or symbolic link for {file}.");
        }
        return path;
    }

    private static void VerifyArchitecture(string path, Architecture architecture)
    {
        // The publish profiles produce thin 64-bit Mach-O binaries.
        var cpu = architecture == Architecture.Arm64 ? 0x0100000cu : 0x01000007u;
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[8];
        if (architecture is not (Architecture.Arm64 or Architecture.X64) || stream.ReadAtLeast(header, header.Length, false) != header.Length
            || BinaryPrimitives.ReadUInt32LittleEndian(header) != 0xfeedfacf || BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != cpu)
        {
            throw new InvalidDataException($"The macOS file {Path.GetFileName(path)} has the wrong architecture for this installation.");
        }
    }
}
