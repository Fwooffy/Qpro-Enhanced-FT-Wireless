using System.Text.Json;

namespace QproFaceTracking.Hub;

internal static class HubTrackingFiltersPreference
{
    private const string FileName = "direct-tracking-filters.json";
    private static string ConfigDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QproFaceTracking", "config");

    internal static VrchatTrackingFilterSettings Load(string? directory = null)
    {
        try
        {
            string path = Path.Combine(directory ?? ConfigDirectory, FileName);
            if (!File.Exists(path) || new FileInfo(path).Length > 32768)
                return VrchatTrackingFilterSettings.Empty;
            var rules = JsonSerializer.Deserialize<Dictionary<string, VrchatTrackingFilterRule>>(File.ReadAllText(path));
            return rules is null ? VrchatTrackingFilterSettings.Empty : new(rules);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return VrchatTrackingFilterSettings.Empty;
        }
    }

    internal static void Save(VrchatTrackingFilterSettings settings, string? directory = null)
    {
        string folder = directory ?? ConfigDirectory;
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, FileName);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings.Rules));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
