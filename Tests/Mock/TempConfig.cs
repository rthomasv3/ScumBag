namespace ScumBag.Tests.Mock;

using System.IO;
using Scum_Bag;
using Scum_Bag.DataAccess.Data;

/// <summary>
/// Config rooted in a temporary folder, for tests that read and write real files.
/// </summary>
internal sealed class TempConfig : IConfig
{
    public TempConfig(string dataDirectory, string backupsDirectory = null)
    {
        DataDirectory = dataDirectory;
        BackupsDirectory = backupsDirectory ?? dataDirectory;
        SavesPath = Path.Combine(dataDirectory, "saves.json");
        SettingsPath = Path.Combine(dataDirectory, "settings.json");
    }

    public string DataDirectory { get; }
    public string SavesPath { get; }
    public string LatestScreenshotName => "latest_screenshot.jpg";
    public string BackupScreenshotName => "Scum_Bag_Screenshot.jpg";
    public string BackupsDirectory { get; set; }
    public string SettingsPath { get; }
    // a path that does not exist: GameService finds no Steam library, which is fine for tests
    public string SteamExePath => Path.Combine(DataDirectory, "no-steam", "steam.exe");
    public Settings GetSettings() => new() { BackupsDirectory = BackupsDirectory };
    public void SaveSettings(Settings settings) { BackupsDirectory = settings.BackupsDirectory; }
}
