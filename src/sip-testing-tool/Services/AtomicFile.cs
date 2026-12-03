using System.Runtime.InteropServices;

namespace Clc.Sip.Desktop.Services;

internal static class AtomicFile
{
    public static async Task WriteAsync(string path, Func<Stream, Task> write, bool overwrite = true)
    {
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        var temporary = Path.Combine(directory, ".sip-testing-tool-" + Guid.NewGuid().ToString("N") + ".tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var created = false;
        try
        {
            await using (var stream = new FileStream(temporary, options))
            {
                created = true;
                await write(stream).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            if (!overwrite && !OperatingSystem.IsWindows())
            {
                // Unix File.Move can check for absence and then rename over a newly restored file.
                if (Link(temporary, path) != 0) { throw new IOException(Marshal.GetLastPInvokeErrorMessage()); }
                return; // The destination owns the completed file. Finally removes its temporary name.
            }
            File.Move(temporary, path, overwrite);
            created = false;
        }
        finally
        {
            if (created)
            {
                // Keep the original failure if cleanup is also denied.
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    [DllImport("libc", EntryPoint = "link", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern int Link(string existingPath, string newPath);
}
