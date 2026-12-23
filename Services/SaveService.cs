using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GaldrJson;
using Scum_Bag.DataAccess.Data;
using Scum_Bag.Models;

namespace Scum_Bag.Services;

internal sealed class SaveService
{
    #region Fields

    private readonly IConfig _config;
    private readonly BackupService _backupService;
    private readonly ScreenshotService _screenshotService;
    private readonly ILoggingService _loggingService;
    private readonly FileService _fileService;
    private readonly IGaldrJsonSerializer _jsonSerializer;
    private readonly ProfileStore _profileStore;

    #endregion

    #region Constructor

    public SaveService(IConfig config, BackupService backupService, ScreenshotService screenshotService,
        ILoggingService loggingService, FileService fileService, IGaldrJsonSerializer jsonSerializer,
        ProfileStore profileStore)
    {
        _config = config;
        _backupService = backupService;
        _screenshotService = screenshotService;
        _loggingService = loggingService;
        _fileService = fileService;
        _jsonSerializer = jsonSerializer;
        _profileStore = profileStore;
    }

    #endregion

    #region Public Methods

    public SaveGameNodes GetSaves()
    {
        List<TreeNode> saves = new();

        try
        {
            if (File.Exists(_config.SavesPath))
            {
                List<SaveGame> saveGames = DeserializeSaveGames();

                // Flat list: one entry per profile, so selecting it opens its backups directly.
                foreach (SaveGame saveGame in saveGames.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    saves.Add(new TreeNode()
                    {
                        key = saveGame.Id.ToString(),
                        label = saveGame.Name,
                    });
                }
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(GetSaves)} - {e}");
        }

        return new SaveGameNodes()
        {
            Nodes = saves.AsReadOnly()
        };
    }

    public SaveGame GetSave(Guid id)
    {
        SaveGame saveGame = null;

        try
        {
            List<SaveGame> saveGames = DeserializeSaveGames();

            foreach (SaveGame save in saveGames)
            {
                if (save.Id == id)
                {
                    saveGame = save;

                    save.BackupLocation = _profileStore.GetBackupLocation(save);

                    break;
                }
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(GetSave)} - {e}");
        }

        return saveGame;
    }

    public BackupsList GetBackups(Guid id)
    {
        List<Backup> backups = new();

        try
        {
            SaveGame saveGame = GetSave(id);

            if (saveGame != null)
            {
                string path = _profileStore.GetBackupLocation(saveGame);

                DirectoryInfo parent = new(path);

                if (parent.Exists)
                {
                    DirectoryInfo[] dirs = parent.GetDirectories();

                    foreach (DirectoryInfo dir in dirs)
                    {
                        string tag = null;
                        bool isFavorite = false;

                        if (TryGetMetadata(saveGame, dir, out BackupMetadata metadata))
                        {
                            tag = metadata.Tag;
                            isFavorite = metadata.IsFavorite;
                        }

                        if (Int64.TryParse(dir.Name, out long time))
                        {
                            backups.Add(new Backup()
                            {
                                SaveId = saveGame.Id,
                                Time = ((DateTimeOffset)new DateTime(time)).ToUnixTimeMilliseconds(),
                                Directory = dir.FullName,
                                Tag = tag,
                                IsFavorite = isFavorite
                            });
                        }
                    }
                }
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(GetBackups)} - {e}");
        }

        return new BackupsList()
        {
            Backups = backups.AsReadOnly()
        };
    }

    public string GetScreenshot(string directory)
    {
        string screenshot = String.Empty;

        try
        {
            if (!String.IsNullOrEmpty(directory))
            {
                string screenshotPath = Path.Combine(directory, _config.BackupScreenshotName);

                if (File.Exists(screenshotPath))
                {
                    screenshot = Convert.ToBase64String(File.ReadAllBytes(screenshotPath));
                }
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(GetScreenshot)} - {e}");
        }

        return screenshot;
    }

    public Guid CreateSave(SaveGame saveGame)
    {
        try
        {
            if (!File.Exists(_config.SavesPath))
            {
                File.WriteAllText(_config.SavesPath, "[]");
            }
            
            saveGame.Id = Guid.NewGuid();

            List<SaveGame> saveGames = DeserializeSaveGames();

            // One folder per game, named after the profile: <BackupsDirectory>\<Name>\_multisave
            saveGame.BackupLocation = _profileStore.GetNewBackupLocation(_config.BackupsDirectory, saveGame, saveGames);

            if (saveGame.Enabled)
            {
                DisableDuplicates(saveGame.Id, saveGame.SaveLocation, ref saveGames);
            }

            saveGames.Add(saveGame);
            WriteSaveGames(saveGames);

            _backupService.AddNewBackupTimer(saveGame);
            _profileStore.WriteManifest(saveGame);

            _screenshotService.StartWatching(saveGame.Id, saveGame.SaveLocation, saveGame.Game);
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(CreateSave)} - {e}");
        }

        return saveGame.Id;
    }

    public bool UpdateSave(SaveGame saveGame)
    {
        bool updated = false;

        try
        {
            List<SaveGame> saveGames = DeserializeSaveGames();

            if (saveGame.Enabled)
            {
                DisableDuplicates(saveGame.Id, saveGame.SaveLocation, ref saveGames);
            }

            for (int i = 0; i < saveGames.Count; ++i)
            {
                if (saveGames[i].Id == saveGame.Id)
                {
                    saveGames[i].Enabled = saveGame.Enabled;
                    saveGames[i].Name = saveGame.Name;
                    saveGames[i].SaveLocation = saveGame.SaveLocation;
                    saveGames[i].Game = saveGame.Game;
                    saveGames[i].Frequency = saveGame.Frequency;
                    saveGames[i].MaxBackups = saveGame.MaxBackups;
                    updated = true;
                    break;
                }
            }

            WriteSaveGames(saveGames);

            _backupService.UpdateSave(saveGame);

            _screenshotService.StartWatching(saveGame.Id, saveGame.SaveLocation, saveGame.Game);
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(UpdateSave)} - {e}");
        }

        return updated;
    }

    public bool DeleteSave(Guid id)
    {
        bool deleted = false;

        try
        {
            List<SaveGame> saveGames = DeserializeSaveGames();
            SaveGame removed = null;

            for (int i = 0; i < saveGames.Count; ++i)
            {
                if (saveGames[i].Id == id)
                {
                    removed = saveGames[i];
                    saveGames.RemoveAt(i);
                    deleted = true;
                    break;
                }
            }

            WriteSaveGames(saveGames);

            _backupService.StopTimer(id);

            if (removed != null)
            {
                string path = _profileStore.GetBackupLocation(removed);
                _profileStore.DeleteManifest(removed);

                DirectoryInfo parent = new(path);

                if (parent.Exists)
                {
                    parent.Delete(true);
                }

                // Named layout: remove the game folder only if nothing else is left in it
                // (saves copied there by hand are never deleted).
                if (ProfilePaths.IsNamedLayout(path))
                {
                    DirectoryInfo root = new(ProfilePaths.GetProfileRoot(path));

                    if (root.Exists && !root.EnumerateFileSystemInfos().Any())
                    {
                        root.Delete(false);
                    }
                }
            }

            _screenshotService.StopWatching(id);
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(DeleteSave)} - {e}");
        }

        return deleted;
    }

    public bool CreateManualBackup(Guid id)
    {
        return _backupService.CreateManualBackup(id);
    }

    public bool RestoreSave(Guid id, long time)
    {
        bool restored = false;

        try
        {
            SaveGame saveGame = GetSave(id);

            string path = _profileStore.GetBackupLocation(saveGame);

            DirectoryInfo parent = new(path);

            if (parent.Exists)
            {
                DirectoryInfo[] dirs = parent.GetDirectories();

                foreach (DirectoryInfo dir in dirs)
                {
                    if (Int64.TryParse(dir.Name, out long dirTime))
                    {
                        if (((DateTimeOffset)new DateTime(dirTime)).ToUnixTimeMilliseconds() == time)
                        {
                            // Keep what is about to be overwritten (only if it differs from the latest backup).
                            if (_backupService.CreateSafetyBackup(id))
                            {
                                _loggingService.LogInfo($"{nameof(SaveService)}>{nameof(RestoreSave)} - safety backup made before restoring {dir.Name}");
                            }

                            restored = RestoreFile(dir.FullName, saveGame.SaveLocation);

                            if (restored)
                            {
                                string screenShotPath = Path.Combine(dir.FullName, _config.BackupScreenshotName);
                                if (File.Exists(screenShotPath))
                                {
                                    string latestScreenshotPath = Path.Combine(saveGame.BackupLocation, _config.LatestScreenshotName);
                                    File.Copy(screenShotPath, latestScreenshotPath, true);
                                }
                            }

                            break;
                        }
                    }
                }
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(RestoreSave)} - {e}");
        }

        return restored;
    }

    public bool UpdateMetadata(Guid saveGameId, string directory, string tag, bool isFavorite)
    {
        bool updated = false;

        try
        {
            if (Directory.Exists(directory))
            {
                List<SaveGame> saveGames = DeserializeSaveGames();
                
                foreach (SaveGame saveGame in saveGames)
                {
                    if (saveGame.BackupMetadata == null)
                    {
                        saveGame.BackupMetadata = new Dictionary<string, BackupMetadata>();
                    }

                    if (saveGameId == saveGame.Id)
                    {
                        saveGame.BackupMetadata[directory] = new BackupMetadata()
                        {
                            Tag = tag,
                            IsFavorite = isFavorite
                        };
                        updated = true;
                        break;
                    }
                }

                if (updated)
                {
                    WriteSaveGames(saveGames);
                }
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(UpdateMetadata)} - {e}");
        }

        return updated;
    }

    public bool DeleteBackup(Guid saveGameId, string directory)
    {
        bool deleted = false;

        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
                DeleteMetadata(saveGameId, directory);
                deleted = true;
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(DeleteBackup)} - {e}");
        }

        return deleted;
    }

    public bool DeleteMetadata(Guid saveGameId, string directory)
    {
        bool deleted = false;

        try
        {
            List<SaveGame> saveGames = DeserializeSaveGames();
            
            foreach (SaveGame saveGame in saveGames)
            {
                if (saveGame.BackupMetadata == null)
                {
                    saveGame.BackupMetadata = new Dictionary<string, BackupMetadata>();
                }

                if (saveGameId == saveGame.Id)
                {
                    saveGame.BackupMetadata.Remove(directory);
                    deleted = true;
                    break;
                }
            }

            if (deleted)
            {
                WriteSaveGames(saveGames);
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(DeleteMetadata)} - {e}");
        }

        return deleted;
    }

    /// <summary>
    /// Moves every profile's backups to &lt;newDirectory&gt;\&lt;Name&gt;\_multisave (copy, verify, then
    /// delete the old folder) and rewrites saves.json. Folders that belong to no profile are
    /// left where they are. A profile that fails to move keeps its old location.
    /// </summary>
    public bool MoveProfilesTo(string newDirectory)
    {
        bool allMoved = true;

        if (!File.Exists(_config.SavesPath))
        {
            return allMoved;
        }

        List<SaveGame> saveGames = DeserializeSaveGames();
        string fullNewDirectory = Path.GetFullPath(newDirectory).TrimEnd('\\') + "\\";

        foreach (SaveGame saveGame in saveGames)
        {
            try
            {
                string current = _profileStore.GetBackupLocation(saveGame);

                if (!Directory.Exists(current))
                {
                    continue;
                }

                if (Path.GetFullPath(current).StartsWith(fullNewDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    saveGame.BackupLocation = current;
                    continue;
                }

                string target = _profileStore.GetNewBackupLocation(newDirectory, saveGame, saveGames);

                // the manifest is written again at the new place
                _profileStore.DeleteManifest(saveGame);

                _fileService.CopyDirectory(current, target, true, true);

                if (_fileService.GetHash(current) != _fileService.GetHash(target))
                {
                    _loggingService.LogError($"{nameof(SaveService)}>{nameof(MoveProfilesTo)} - verification failed for {saveGame.Name}, kept {current}");
                    allMoved = false;
                    continue;
                }

                Directory.Delete(current, true);

                if (ProfilePaths.IsNamedLayout(current))
                {
                    DirectoryInfo oldRoot = new(ProfilePaths.GetProfileRoot(current));

                    if (oldRoot.Exists && !oldRoot.EnumerateFileSystemInfos().Any())
                    {
                        oldRoot.Delete(false);
                    }
                }

                Dictionary<string, BackupMetadata> updatedMetadata = new();

                foreach (KeyValuePair<string, BackupMetadata> metadata in saveGame.BackupMetadata ?? new())
                {
                    string folderName = Path.GetFileName(metadata.Key.TrimEnd('\\', '/'));
                    updatedMetadata[Path.Combine(target, folderName)] = metadata.Value;
                }

                saveGame.BackupMetadata = updatedMetadata;
                saveGame.BackupLocation = target;
            }
            catch (Exception e)
            {
                allMoved = false;
                _loggingService.LogError($"{nameof(SaveService)}>{nameof(MoveProfilesTo)} - {saveGame.Name} - {e}");
            }
        }

        WriteSaveGames(saveGames);

        return allMoved;
    }

    /// <summary>
    /// Adds the profiles described by the scumbag.json files found in the backups directory
    /// (for example after reinstalling Windows or on another PC). Returns how many were added or repaired.
    /// </summary>
    public int ImportProfiles()
    {
        int imported = 0;

        try
        {
            List<SaveGame> saveGames = File.Exists(_config.SavesPath) ? DeserializeSaveGames() : new();

            imported = _profileStore.ImportProfiles(_config.BackupsDirectory, saveGames);

            if (imported > 0)
            {
                WriteSaveGames(saveGames);
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(ImportProfiles)} - {e}");
        }

        return imported;
    }

    #endregion

    #region Private Methods

    private bool RestoreFile(string source, string destination)
    {
        bool restored = false;

        if (Directory.Exists(source))
        {
            string fileName = Path.GetFileName(destination.TrimEnd('\\', '/'));
            string[] backupFiles = Directory.GetFiles(source, "*.*", SearchOption.AllDirectories)
                .Where(x => Path.GetFileName(x) != _config.BackupScreenshotName)
                .ToArray();

            // A single-file profile is backed up as <ticks>\<file name>.
            bool isSingleFile = !Directory.Exists(destination) &&
                (File.Exists(destination) ||
                 (backupFiles.Length == 1 && Path.GetDirectoryName(backupFiles[0]) == source.TrimEnd('\\', '/') &&
                  String.Equals(Path.GetFileName(backupFiles[0]), fileName, StringComparison.OrdinalIgnoreCase)));

            if (isSingleFile)
            {
                string[] files = backupFiles
                    .Where(x => String.Equals(Path.GetFileName(x), fileName, StringComparison.OrdinalIgnoreCase))
                    .ToArray();

                if (files.Length == 1)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    File.Copy(files[0], destination, true);
                    restored = true;
                }
            }
            else
            {
                // Creates the save folder if the game was reinstalled and it does not exist yet.
                Directory.CreateDirectory(destination);

                foreach (string file in backupFiles)
                {
                    string relativePath = Path.GetRelativePath(source, file);
                    string targetPath = Path.Combine(destination, relativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath));
                    File.Copy(file, targetPath, true);
                }

                restored = true;
            }
        }

        return restored;
    }

    private static bool TryGetMetadata(SaveGame saveGame, DirectoryInfo dir, out BackupMetadata metadata)
    {
        metadata = null;

        if (saveGame.BackupMetadata == null)
        {
            return false;
        }

        if (saveGame.BackupMetadata.TryGetValue(dir.FullName, out metadata))
        {
            return true;
        }

        // keys are absolute paths; fall back to the folder name if the backups were moved
        foreach (KeyValuePair<string, BackupMetadata> entry in saveGame.BackupMetadata)
        {
            if (String.Equals(Path.GetFileName(entry.Key.TrimEnd('\\', '/')), dir.Name, StringComparison.OrdinalIgnoreCase))
            {
                metadata = entry.Value;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Writes saves.json and keeps each game folder's scumbag.json in step.
    /// </summary>
    private void WriteSaveGames(List<SaveGame> saveGames)
    {
        string fileContent = SerializeSaveGames(saveGames);
        string tempPath = _config.SavesPath + ".tmp";
        File.WriteAllText(tempPath, fileContent);
        File.Move(tempPath, _config.SavesPath, true);

        _profileStore.WriteManifests(saveGames);
    }

    private void DisableDuplicates(Guid? currentId, string location, ref List<SaveGame> saveGames)
    {
        try
        {
            foreach (SaveGame saveGame in saveGames)
            {
                if (saveGame.Id != currentId.GetValueOrDefault() && saveGame.SaveLocation == location)
                {
                    saveGame.Enabled = false;
                }
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SaveService)}>{nameof(DisableDuplicates)} - {e}");
        }
    }

    private List<SaveGame> DeserializeSaveGames()
    {
        return _jsonSerializer.Deserialize<List<SaveGame>>(File.ReadAllText(_config.SavesPath));
    }

    private string SerializeSaveGames(List<SaveGame> saveGames)
    {
        return _jsonSerializer.Serialize(saveGames);
    }

    #endregion
}