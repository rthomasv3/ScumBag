using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GaldrJson;
using Scum_Bag.DataAccess.Data;

namespace Scum_Bag.Services;

/// <summary>
/// Knows where each profile keeps its backups, and reads/writes the portable
/// scumbag.json manifest that sits in each game folder.
/// </summary>
internal sealed class ProfileStore
{
    #region Fields

    private readonly IConfig _config;
    private readonly ILoggingService _loggingService;
    private readonly IGaldrJsonSerializer _jsonSerializer;

    #endregion

    #region Constructor

    public ProfileStore(IConfig config, ILoggingService loggingService, IGaldrJsonSerializer jsonSerializer)
    {
        _config = config;
        _loggingService = loggingService;
        _jsonSerializer = jsonSerializer;
    }

    #endregion

    #region Public Methods

    /// <summary>
    /// The folder that holds the timestamped backups of a profile.
    /// Uses the stored BackupLocation; falls back to the legacy &lt;BackupsDirectory&gt;\&lt;GUID&gt;.
    /// </summary>
    public string GetBackupLocation(SaveGame saveGame)
    {
        if (saveGame == null)
        {
            return null;
        }

        return String.IsNullOrWhiteSpace(saveGame.BackupLocation)
            ? Path.Combine(_config.BackupsDirectory, saveGame.Id.ToString())
            : saveGame.BackupLocation;
    }

    public string GetBackupLocation(Guid id)
    {
        SaveGame saveGame = ReadSaveGames().FirstOrDefault(x => x.Id == id);

        return saveGame != null
            ? GetBackupLocation(saveGame)
            : Path.Combine(_config.BackupsDirectory, id.ToString());
    }

    /// <summary>
    /// Picks &lt;baseDirectory&gt;\&lt;Name&gt;\_multisave for a profile. If that game folder already
    /// belongs to another profile, adds " (2)", " (3)"... An existing folder without a
    /// manifest (for example saves copied by hand) is reused: its files are left untouched.
    /// </summary>
    public string GetNewBackupLocation(string baseDirectory, SaveGame saveGame, IEnumerable<SaveGame> otherSaveGames)
    {
        string folderName = ProfilePaths.SanitizeFolderName(saveGame.Name);
        HashSet<string> usedRoots = new(
            otherSaveGames
                .Where(x => x.Id != saveGame.Id)
                .Select(x => ProfilePaths.GetProfileRoot(GetBackupLocation(x)))
                .Where(x => !String.IsNullOrWhiteSpace(x))
                .Select(x => Path.GetFullPath(x).TrimEnd('\\')),
            StringComparer.OrdinalIgnoreCase);

        for (int i = 1; ; ++i)
        {
            string candidateName = i == 1 ? folderName : $"{folderName} ({i})";
            string root = Path.Combine(baseDirectory, candidateName);
            string fullRoot = Path.GetFullPath(root).TrimEnd('\\');

            if (usedRoots.Contains(fullRoot))
            {
                continue;
            }

            ProfileManifest existing = ReadManifest(Path.Combine(root, ProfilePaths.ManifestFileName));

            if (existing != null && existing.Id != saveGame.Id)
            {
                continue;
            }

            return Path.Combine(root, ProfilePaths.MultisaveFolderName);
        }
    }

    public void WriteManifest(SaveGame saveGame)
    {
        try
        {
            string backupLocation = GetBackupLocation(saveGame);
            string manifestPath = ProfilePaths.GetManifestPath(backupLocation);
            string root = Path.GetDirectoryName(manifestPath);

            // Only write where the profile's backups actually live.
            if (!Directory.Exists(root))
            {
                return;
            }

            Dictionary<string, BackupMetadata> metadata = new();

            foreach (KeyValuePair<string, BackupMetadata> entry in saveGame.BackupMetadata ?? new())
            {
                string key = Path.GetFileName(entry.Key.TrimEnd('\\', '/'));

                if (!String.IsNullOrWhiteSpace(key))
                {
                    metadata[key] = entry.Value;
                }
            }

            ProfileManifest manifest = new()
            {
                Id = saveGame.Id,
                Name = saveGame.Name,
                Game = saveGame.Game,
                SaveLocation = ProfilePaths.ToPortable(saveGame.SaveLocation),
                OriginalSaveLocation = saveGame.SaveLocation,
                Enabled = saveGame.Enabled,
                Frequency = saveGame.Frequency,
                MaxBackups = saveGame.MaxBackups,
                BackupMetadata = metadata,
            };

            string content = _jsonSerializer.Serialize(manifest);
            string tempPath = manifestPath + ".tmp";
            File.WriteAllText(tempPath, content);
            File.Move(tempPath, manifestPath, true);
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(ProfileStore)}>{nameof(WriteManifest)} - {e}");
        }
    }

    public void WriteManifests(IEnumerable<SaveGame> saveGames)
    {
        foreach (SaveGame saveGame in saveGames)
        {
            WriteManifest(saveGame);
        }
    }

    public void DeleteManifest(SaveGame saveGame)
    {
        try
        {
            string manifestPath = ProfilePaths.GetManifestPath(GetBackupLocation(saveGame));

            if (File.Exists(manifestPath))
            {
                File.Delete(manifestPath);
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(ProfileStore)}>{nameof(DeleteManifest)} - {e}");
        }
    }

    /// <summary>
    /// Builds profiles from the manifests found in &lt;baseDirectory&gt;\*\scumbag.json.
    /// Profiles already known (same Id) are skipped, unless their backup folder no longer
    /// exists, in which case they are pointed at the folder that was found.
    /// Imported profiles start disabled: restore first, then enable automatic backups.
    /// </summary>
    public int ImportProfiles(string baseDirectory, List<SaveGame> saveGames)
    {
        int changed = 0;

        if (String.IsNullOrWhiteSpace(baseDirectory) || !Directory.Exists(baseDirectory))
        {
            return changed;
        }

        foreach (DirectoryInfo directory in new DirectoryInfo(baseDirectory).GetDirectories())
        {
            try
            {
                string manifestPath = Path.Combine(directory.FullName, ProfilePaths.ManifestFileName);
                ProfileManifest manifest = ReadManifest(manifestPath);

                if (manifest == null || manifest.Id == Guid.Empty)
                {
                    continue;
                }

                string multisave = Path.Combine(directory.FullName, ProfilePaths.MultisaveFolderName);
                string backupLocation = Directory.Exists(multisave) ? multisave : directory.FullName;

                SaveGame existing = saveGames.FirstOrDefault(x => x.Id == manifest.Id);

                if (existing != null)
                {
                    string currentLocation = GetBackupLocation(existing);

                    if (!Directory.Exists(currentLocation))
                    {
                        existing.BackupMetadata = ToAbsoluteMetadata(manifest.BackupMetadata, backupLocation);
                        existing.BackupLocation = backupLocation;
                        changed++;
                    }

                    continue;
                }

                saveGames.Add(new SaveGame()
                {
                    Id = manifest.Id,
                    Enabled = false,
                    BackupLocation = backupLocation,
                    Name = manifest.Name,
                    Game = manifest.Game,
                    SaveLocation = ProfilePaths.Expand(manifest.SaveLocation),
                    Frequency = manifest.Frequency > 0 ? manifest.Frequency : 5,
                    MaxBackups = manifest.MaxBackups > 0 ? manifest.MaxBackups : 24,
                    BackupMetadata = ToAbsoluteMetadata(manifest.BackupMetadata, backupLocation),
                });
                changed++;
            }
            catch (Exception e)
            {
                _loggingService.LogError($"{nameof(ProfileStore)}>{nameof(ImportProfiles)} - {directory.FullName} - {e}");
            }
        }

        return changed;
    }

    #endregion

    #region Private Methods

    private ProfileManifest ReadManifest(string path)
    {
        ProfileManifest manifest = null;

        try
        {
            if (File.Exists(path))
            {
                manifest = _jsonSerializer.Deserialize<ProfileManifest>(File.ReadAllText(path));
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(ProfileStore)}>{nameof(ReadManifest)} - {path} - {e}");
        }

        return manifest;
    }

    private static Dictionary<string, BackupMetadata> ToAbsoluteMetadata(Dictionary<string, BackupMetadata> metadata, string backupLocation)
    {
        Dictionary<string, BackupMetadata> result = new();

        foreach (KeyValuePair<string, BackupMetadata> entry in metadata ?? new())
        {
            result[Path.Combine(backupLocation, entry.Key)] = entry.Value;
        }

        return result;
    }

    private List<SaveGame> ReadSaveGames()
    {
        List<SaveGame> saveGames = new();

        try
        {
            if (File.Exists(_config.SavesPath))
            {
                saveGames = _jsonSerializer.Deserialize<List<SaveGame>>(File.ReadAllText(_config.SavesPath)) ?? new();
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(ProfileStore)}>{nameof(ReadSaveGames)} - {e}");
        }

        return saveGames;
    }

    #endregion
}
