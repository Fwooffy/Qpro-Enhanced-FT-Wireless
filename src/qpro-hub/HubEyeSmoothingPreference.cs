using System.Globalization;

namespace QproFaceTracking.Hub;

internal static class HubEyeSmoothingPreference
{
    private static string ConfigDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QproFaceTracking", "config");

    internal static int Load(string? directory = null)
    {
        try
        {
            string path = Path.Combine(directory ?? ConfigDirectory, "direct-eye-smoothing.txt");
            if (!File.Exists(path) || new FileInfo(path).Length > 64) return 0;
            return int.TryParse(File.ReadAllText(path).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                ? Math.Clamp(value, 0, 100) : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
    }

    internal static void Save(int value, string? directory = null)
    {
        string folder = directory ?? ConfigDirectory;
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "direct-eye-smoothing.txt");
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, Math.Clamp(value, 0, 100).ToString(CultureInfo.InvariantCulture));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
