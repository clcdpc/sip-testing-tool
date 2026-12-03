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

    public async Task<AppPreferences> LoadAsync()
    {
        if (!File.Exists(FilePath))
        {
            return new AppPreferences();
        }

        await using var stream = File.OpenRead(FilePath);
        var preferences = await JsonSerializer.DeserializeAsync<AppPreferences>(stream, SessionFields.JsonOptions)
            ?? throw new InvalidDataException("The defaults file is empty.");
        preferences.Defaults = Normalize(preferences.Defaults ?? new SessionFields());
        if (string.IsNullOrWhiteSpace(preferences.EncodingName))
        {
            throw new InvalidDataException("A text encoding is required.");
        }
        _ = Encoding.GetEncoding(preferences.EncodingName);
        preferences.UpdateFeedUrl ??= "";
        if (string.Equals(preferences.UpdateFeedUrl.Trim().TrimEnd('/'), UpdateService.LegacyFeedUrl, StringComparison.OrdinalIgnoreCase))
        {
            preferences.UpdateFeedUrl = UpdateService.DefaultRepositoryUrl;
        }
        return preferences;
    }

    public Task SaveAsync(AppPreferences preferences)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        return AtomicFile.WriteAsync(FilePath, stream => JsonSerializer.SerializeAsync(stream, preferences, SessionFields.JsonOptions));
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
        if (!string.IsNullOrWhiteSpace(fields.Port))
        {
            SipSession.ValidatePort(fields.Port);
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
        SipSession.ValidatePatronRange(fields);
        return fields;
    }
}
