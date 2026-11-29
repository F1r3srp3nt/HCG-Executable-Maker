using System.Text.Json;

namespace HCG.SigningStudio.Core;

/// <summary>Signing Studio's own settings (the chosen Maker). Never secrets: keys stay in the platform's keychain.</summary>
public sealed record StudioSettings
{
    public string? MakerPath { get; init; }
    public string? StoreOrigin { get; init; }
    public string? LastOutputDirectory { get; init; }

    public static string Folder => Path.Combine(
        OperatingSystem.IsMacOS() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support")
            : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HCG Signing Studio");

    public static string WorkFolder => Path.Combine(Folder, "work");

    public static StudioSettings Load(string? folder = null)
    {
        var file = Path.Combine(folder ?? Folder, "settings.json");
        try { return File.Exists(file) ? JsonSerializer.Deserialize<StudioSettings>(File.ReadAllText(file)) ?? new() : new(); }
        catch (Exception ex) when (ex is JsonException or IOException) { return new(); }
    }

    public void Save(string? folder = null)
    {
        var dir = folder ?? Folder;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.json"), JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
