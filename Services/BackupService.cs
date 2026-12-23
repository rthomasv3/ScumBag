using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Timers;
using Galdr.Native;
using GaldrJson;
using Scum_Bag.DataAccess.Data;

namespace Scum_Bag.Services;

internal sealed class BackupService
{
    #region Fields

    private readonly IConfig _config;
    private readonly EventService _eventService;
    private readonly ILoggingService _loggingService;
    private readonly FileService _fileService;
    private readonly ScreenshotService _screenshotService;
    private readonly Dictionary<Guid, Timer> _backupTimers = new();
    private readonly Dictionary<Guid, ElapsedEventHandler> _backupTimerEvents = new();
    private readonly IGaldrJsonSerializer _jsonSerializer;
    private readonly ProfileStore _profileStore;

    #endregion

    #region Constructor

    public BackupService(IConfig config, EventService eventService, ILoggingService loggingService,
        FileService fileService, ScreenshotService screenshotService,
        IGaldrJsonSerializer jsonSerializer, ProfileStore profileStore)
    {
        _config = config;
        _eventService = eventService;
        _loggingService = loggingService;
        _fileService = fileService;
        _screenshotService = screenshotService;
        _jsonSerializer = jsonSerializer;
        _profileStore = profileStore;

        Initialize();
    }

    #endregion

    #region Public Methods

    public void AddNewBackupTimer(SaveGame saveGame)
    {
        CreateInitialBackup(saveGame);
        AddTimer(saveGame);
        DisableDuplicates(saveGame.Id, saveGame.SaveLocation);
    }

    public void UpdateSave(SaveGame saveGame)
    {
        RemoveTimer(saveGame.Id);

        if (saveGame.Enabled)
        {
            AddTimer(saveGame);
        }

        DisableDuplicates(saveGame.Id, saveGame.SaveLocation);
    }

    public void StopTimer(Guid id)
    {
        RemoveTimer(id);
    }

    public bool CreateManualBackup(Guid id)
    {
        return CreateBackup(id);
    }

    /// <summary>
    /// Backs up the current save (if it changed) before a restore overwrites it.
    /// No pruning, so the backup being restored can never be deleted by this call.
    /// </summary>
    public bool CreateSafetyBackup(Guid id)
    {
        return CreateBackup(id, prune: false);
    }

    #endregion

    #region Private Methods

    private void Initialize()
    {
        if (File.Exists(_config.SavesPath))
        {
            List<SaveGame> saveGames = GetSaveGames();

            foreach(SaveGame saveGame in saveGames)
            {
                if (saveGame.Enabled)
                {
                    AddTimer(saveGame);
                }
            }
        }
    }

    private void AddTimer(SaveGame saveGame)
    {
        Timer timer = new Timer(TimeSpan.FromMinutes(saveGame.Frequency));
        ElapsedEventHandler eventHandler = (s, e) => HandleTimer(saveGame.Id);
        lock (_backupTimerEvents)
        {
            _backupTimerEvents[saveGame.Id] = eventHandler;
        }
        timer.Elapsed += eventHandler;
        timer.AutoReset = true;
        timer.Enabled = true;

        lock (_backupTimers)
        {
            _backupTimers.Add(saveGame.Id, timer);
        }
    }

    private void RemoveTimer(Guid id)
    {
        lock(_backupTimers)
        {
            if (_backupTimers.ContainsKey(id))
            {
                lock (_backupTimerEvents)
                {
                    if (_backupTimerEvents.ContainsKey(id))
                    {
                        _backupTimers[id].Elapsed -= _backupTimerEvents[id];
                        _backupTimerEvents.Remove(id);
                    }
                }

                _backupTimers[id].Enabled = false;
                _backupTimers[id].Dispose();
                _backupTimers.Remove(id);
            }
        }
    }

    private void DisableDuplicates(Guid id, string location)
    {
        List<SaveGame> saveGames = GetSaveGames();

        foreach (SaveGame saveGame in saveGames)
        {
            if (saveGame.Id != id && saveGame.SaveLocation == location)
            {
                RemoveTimer(saveGame.Id);
            }
        }
    }

    private void CreateInitialBackup(SaveGame saveGame)
    {
        try
        {
            string parentDirectory = _profileStore.GetBackupLocation(saveGame);

            if (!Directory.Exists(parentDirectory))
            {
                Directory.CreateDirectory(parentDirectory);
            }

            string backupPath = Path.Combine(parentDirectory, DateTime.Now.Ticks.ToString());

            if (!Directory.Exists(saveGame.SaveLocation) && !File.Exists(saveGame.SaveLocation))
            {
                // Nothing to back up yet (for example a profile imported on a new PC).
                return;
            }

            if (Directory.Exists(saveGame.SaveLocation))
            {
                _fileService.CopyDirectory(saveGame.SaveLocation, backupPath);
            }
            else
            {
                Directory.CreateDirectory(backupPath);
                FileInfo fileInfo = new(saveGame.SaveLocation);
                string filePath = Path.Combine(backupPath, fileInfo.Name);
                File.Copy(saveGame.SaveLocation, filePath);
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(BackupService)}>{nameof(CreateInitialBackup)} - {e}");
        }
    }

    private void HandleTimer(Guid id)
    {
        lock (_backupTimerEvents[id])
        {
            CreateBackup(id);
        }
    }

    private bool CreateBackup(Guid id, bool prune = true)
    {
        bool backedUp = false;

        try
        {
            SaveGame saveGame = GetSaveGame(id);

            if (saveGame != null &&
                (Directory.Exists(saveGame.SaveLocation) || File.Exists(saveGame.SaveLocation)))
            {
                string parentDirectory = _profileStore.GetBackupLocation(saveGame);

                if (!Directory.Exists(parentDirectory))
                {
                    Directory.CreateDirectory(parentDirectory);
                }

                DirectoryInfo parentDir = new(parentDirectory);
                DirectoryInfo newestDir = null;
                long newestDirTime = 0;
                // Only folders named with ticks are backups; anything else in the folder is ignored.
                DirectoryInfo[] dirs = parentDir.GetDirectories()
                    .Where(x => Int64.TryParse(x.Name, out _))
                    .ToArray();

                // find the latest backup
                foreach (DirectoryInfo dir in dirs)
                {
                    if (Int64.TryParse(dir.Name, out long dirTime))
                    {
                        if (newestDir == null || dirTime > newestDirTime)
                        {
                            newestDir = dir;
                            newestDirTime = dirTime;
                        }
                    }
                }

                bool hasChanges = true;

                if (newestDir != null)
                {
                    string lastBackupLocation = newestDir.FullName;

                    if (File.Exists(saveGame.SaveLocation))
                    {
                        FileInfo fileInfo = new(saveGame.SaveLocation);
                        lastBackupLocation = Path.Combine(newestDir.FullName, fileInfo.Name);
                    }

                    hasChanges = _fileService.HasChanges(lastBackupLocation, saveGame.SaveLocation);
                }

                {
                    if (hasChanges)
                    {
                        string backupPath = Path.Combine(parentDirectory, DateTime.Now.Ticks.ToString());

                        if (Directory.Exists(saveGame.SaveLocation))
                        {
                            _fileService.CopyDirectory(saveGame.SaveLocation, backupPath);
                        }
                        else
                        {
                            Directory.CreateDirectory(backupPath);
                            FileInfo fileInfo = new(saveGame.SaveLocation);
                            string filePath = Path.Combine(backupPath, fileInfo.Name);
                            File.Copy(saveGame.SaveLocation, filePath);
                        }

                        if (_screenshotService.TryGetLatestScreenshot(saveGame.SaveLocation, out byte[] screenshotData))
                        {
                            string newScreenshotPath = Path.Combine(backupPath, _config.BackupScreenshotName);
                            File.WriteAllBytes(newScreenshotPath, screenshotData);
                        }

                        if (prune)
                        {
                            // actual count is dirs length + 1 because a new backup was just made,
                            // and don't count any favorites toward the max backups
                            int totalBackups = dirs.Count(x => !IsFavorite(saveGame, x)) + 1;

                            while (totalBackups > saveGame.MaxBackups)
                            {
                                if (!DeleteOldestBackup(saveGame, parentDirectory, backupPath))
                                {
                                    break;
                                }

                                totalBackups--;
                            }
                        }

                        backedUp = true;
                        _eventService.PublishEvent("saveUpdated", $"{{ id: \"{id}\" }}");
                    }
                }
            }
        }
        catch(Exception e)
        {
            _loggingService.LogError($"{nameof(BackupService)}>{nameof(CreateBackup)} - {e}");
        }

        return backedUp;
    }

    private bool DeleteOldestBackup(SaveGame saveGame, string parentDirectoryPath, string newestBackupPath)
    {
        bool deleted = false;

        try
        {
            long oldestDirTime = 0;
            DirectoryInfo oldestDir = null;
            DirectoryInfo parentDirectory = new(parentDirectoryPath);

            foreach (DirectoryInfo dir in parentDirectory.GetDirectories())
            {
                // never delete the backup that was just made
                if (String.Equals(dir.FullName.TrimEnd('\\'), newestBackupPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!IsFavorite(saveGame, dir))
                {
                    if (Int64.TryParse(dir.Name, out long dirTime))
                    {
                        if (oldestDir == null || dirTime < oldestDirTime)
                        {
                            oldestDir = dir;
                            oldestDirTime = dirTime;
                        }
                    }
                }
            }

            if (oldestDir != null)
            {
                oldestDir.Delete(true);
                deleted = true;
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(BackupService)}>{nameof(DeleteOldestBackup)} - {e}");
        }

        return deleted;
    }

    /// <summary>
    /// Favorites are matched by backup folder name, so they survive a move of the backups folder.
    /// </summary>
    private static bool IsFavorite(SaveGame saveGame, DirectoryInfo dir)
    {
        if (saveGame.BackupMetadata == null)
        {
            return false;
        }

        if (saveGame.BackupMetadata.TryGetValue(dir.FullName, out BackupMetadata exact))
        {
            return exact.IsFavorite;
        }

        return saveGame.BackupMetadata.Any(x =>
            x.Value.IsFavorite &&
            String.Equals(Path.GetFileName(x.Key.TrimEnd('\\', '/')), dir.Name, StringComparison.OrdinalIgnoreCase));
    }

    private List<SaveGame> GetSaveGames()
    {
        List<SaveGame> saveGames = new();

        try
        {
            saveGames = _jsonSerializer.Deserialize<List<SaveGame>>(File.ReadAllText(_config.SavesPath));
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(BackupService)}>{nameof(GetSaveGames)} - {e}");
        }

        return saveGames;
    }

    private SaveGame GetSaveGame(Guid id)
    {
        SaveGame save = null;

        try
        {
            List<SaveGame> saveGames = GetSaveGames();

            foreach (SaveGame saveGame in saveGames)
            {
                if (saveGame.Id == id)
                {
                    save = saveGame;
                    break;
                }
            }
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(BackupService)}>{nameof(GetSaveGame)} - {e}");
        }

        return save;
    }

    #endregion
}