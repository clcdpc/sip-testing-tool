using System.Text;
using System.Text.Json;
using Clc.Sip.Desktop.Models;

namespace Clc.Sip.Desktop.Services;

public sealed class SettingsStore
{
    public string FilePath { get; }

    public SettingsStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Clc", "SipTestingTool", "settings.json");
    }

    public async Task<AppPreferences> LoadAsync() => await LoadIfPresentAsync() ?? new AppPreferences();

    internal async Task<AppPreferences?> LoadIfPresentAsync(bool useUpdatePreferences = true)
    {
        FileStream stream;
        try { stream = File.OpenRead(FilePath); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        await using (stream)
        {
            var preferences = await JsonSerializer.DeserializeAsync<AppPreferences>(stream, SessionFields.JsonOptions)
                ?? throw new InvalidDataException("The defaults file is empty.");
            NormalizePreferences(preferences, useUpdatePreferences);
            return preferences;
        }
    }

    internal static void NormalizePreferences(AppPreferences preferences, bool useUpdatePreferences)
    {
        preferences.Defaults = Normalize(preferences.Defaults ?? new SessionFields());
        if (string.IsNullOrWhiteSpace(preferences.EncodingName))
        {
            throw new InvalidDataException("A text encoding is required.");
        }
        _ = Encoding.GetEncoding(preferences.EncodingName);
        if (!useUpdatePreferences) { return; }
        preferences.UpdateFeedUrl ??= "";
        if (string.Equals(preferences.UpdateFeedUrl.Trim().TrimEnd('/'), UpdateService.LegacyFeedUrl, StringComparison.OrdinalIgnoreCase))
        {
            preferences.UpdateFeedUrl = UpdateService.DefaultRepositoryUrl;
        }
        if (!string.IsNullOrWhiteSpace(preferences.UpdateFeedUrl))
        {
            _ = UpdateService.GetRepositoryUrl(preferences.UpdateFeedUrl);
        }
    }

    public Task SaveAsync(AppPreferences preferences) => SaveAsync(preferences, overwrite: true);

    internal async Task SaveAsync(AppPreferences preferences, bool overwrite)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        await AtomicFile.WriteAsync(FilePath, stream => JsonSerializer.SerializeAsync(stream, preferences, SessionFields.JsonOptions), overwrite);
    }

    public static async Task<SessionFields> ImportAsync(Stream source)
        => Normalize(await JsonSerializer.DeserializeAsync<SessionFields>(source, SessionFields.JsonOptions)
            ?? throw new InvalidDataException("The settings file is empty."));

    public static Task ExportAsync(Stream destination, SessionFields fields, bool includeCredentials = false)
    {
        fields = Normalize(fields.Copy());
        if (!includeCredentials)
        {
            fields.Password = "";
            fields.PatronPin = "";
        }
        return JsonSerializer.SerializeAsync(destination, fields, SessionFields.JsonOptions);
    }

    private static SessionFields Normalize(SessionFields fields)
    {
        if (fields.Server is null || fields.Port is null)
        {
            throw new InvalidDataException("Server and port must be text. Leave them blank in a configuration without a connection.");
        }
        fields.Ao ??= "";
        fields.Ap ??= "";
        fields.Username ??= "";
        fields.Password ??= "";
        fields.LocationCode ??= "";
        fields.VendorProfile ??= "";
        fields.PatronBarcode ??= "";
        fields.PatronPin ??= "";
        fields.ItemBarcode ??= "";
        fields.Bp ??= "";
        fields.Bq ??= "";
        return fields;
    }
}
