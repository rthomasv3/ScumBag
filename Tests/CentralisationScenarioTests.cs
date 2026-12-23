using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Galdr.Native;
using GaldrJson;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scum_Bag.DataAccess.Data;
using Scum_Bag.Models;
using Scum_Bag.Services;
using ScumBag.Tests.Mock;
using Shutter;

namespace ScumBag.Tests;

/// <summary>
/// End-to-end scenario with the real services, on temporary folders only:
/// legacy GUID profile -> moved to "one folder per game" -> restore (also into a missing
/// folder, as after a reinstall) -> import on a "new PC" -> pruning -> delete.
/// </summary>
[TestClass]
[DoNotParallelize]
public class CentralisationScenarioTests
{
    private string _root;
    private string _dataDir;
    private string _savesDir;
    private string _gameSave;
    private TempConfig _config;
    private IGaldrJsonSerializer _serializer;
    private SaveService _saveService;
    private ProfileStore _store;

    private const string ProfileName = "Sample Game's Saga (2.1)";

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "ScumBagScenario_" + Guid.NewGuid());
        _dataDir = Path.Combine(_root, "AppData", "Scum Bag");
        _savesDir = Path.Combine(_root, "Games", "Saves");
        _gameSave = Path.Combine(_root, "Game", "win64_save");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_savesDir);
        Directory.CreateDirectory(_gameSave);

        _config = new TempConfig(_dataDir);
        _serializer = new GaldrJsonSerializer();
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private void BuildServices()
    {
        MockLoggingService log = new();
        FileService fileService = new(_config, log);
        _store = new ProfileStore(_config, log, _serializer);
        GameService gameService = new(log, _config);
        ShutterService shutter = (ShutterService)RuntimeHelpers.GetUninitializedObject(typeof(ShutterService));
        ScreenshotService screenshotService = new(_config, gameService, log, shutter, _serializer, _store);
        // no web view in tests: publishing UI events just fails silently (caught by the services)
        EventService eventService = (EventService)RuntimeHelpers.GetUninitializedObject(typeof(EventService));
        BackupService backupService = new(_config, eventService, log, fileService, screenshotService, _serializer, _store);
        _saveService = new SaveService(_config, backupService, screenshotService, log, fileService, _serializer, _store);
    }

    private static string NewTicks(int minutesAgo) => DateTime.Now.AddMinutes(-minutesAgo).Ticks.ToString();

    private List<SaveGame> ReadSaves() => _serializer.Deserialize<List<SaveGame>>(File.ReadAllText(_config.SavesPath));

    private void WriteSaves(List<SaveGame> saves) => File.WriteAllText(_config.SavesPath, _serializer.Serialize(saves));

    [TestMethod]
    public void FullScenario()
    {
        // ---------- legacy state, like today's %APPDATA%\Scum Bag ----------
        Guid id = Guid.NewGuid();
        string legacy = Path.Combine(_dataDir, id.ToString());
        string t1 = NewTicks(60), t2 = NewTicks(30);
        Directory.CreateDirectory(Path.Combine(legacy, t1));
        Directory.CreateDirectory(Path.Combine(legacy, t2));
        File.WriteAllText(Path.Combine(legacy, t1, "data000.bin"), "v0");
        File.WriteAllText(Path.Combine(legacy, t1, "Scum_Bag_Screenshot.jpg"), "img");
        File.WriteAllText(Path.Combine(legacy, t2, "data000.bin"), "v1");
        File.WriteAllText(Path.Combine(_gameSave, "data000.bin"), "v1");

        string orphan = Path.Combine(_dataDir, "com.example.orphan");
        Directory.CreateDirectory(orphan);
        File.WriteAllText(Path.Combine(orphan, "Option"), "x");

        // a game folder copied by hand earlier, with the same name
        string manualRoot = Path.Combine(_savesDir, ProfileName);
        Directory.CreateDirectory(manualRoot);
        File.WriteAllText(Path.Combine(manualRoot, "manual.txt"), "keep me");

        WriteSaves([new SaveGame()
        {
            Id = id,
            Enabled = false,
            Name = ProfileName,
            Game = "Sample Game's Saga",
            SaveLocation = _gameSave,
            BackupLocation = legacy,
            Frequency = 5,
            MaxBackups = 3,
            BackupMetadata = new() { [Path.Combine(legacy, t1)] = new BackupMetadata() { Tag = "Before the boss", IsFavorite = true } }
        }]);

        BuildServices();

        // ---------- 1. move to D:\Games\Saves-like folder ----------
        Assert.IsTrue(_saveService.MoveProfilesTo(_savesDir));
        _config.BackupsDirectory = _savesDir;

        string multisave = Path.Combine(manualRoot, "_multisave");
        Assert.IsTrue(Directory.Exists(Path.Combine(multisave, t1)));
        Assert.IsTrue(Directory.Exists(Path.Combine(multisave, t2)));
        Assert.IsFalse(Directory.Exists(legacy), "old GUID folder removed after verified copy");
        Assert.IsTrue(File.Exists(Path.Combine(orphan, "Option")), "folders of no profile stay where they are");
        Assert.AreEqual("keep me", File.ReadAllText(Path.Combine(manualRoot, "manual.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(manualRoot, "scumbag.json")));
        Assert.IsFalse(File.Exists(Path.Combine(multisave, "scumbag.json")));

        SaveGame moved = ReadSaves().Single();
        Assert.AreEqual(multisave, moved.BackupLocation);
        Assert.IsTrue(moved.BackupMetadata.ContainsKey(Path.Combine(multisave, t1)));

        BackupsList list = _saveService.GetBackups(id);
        Assert.AreEqual(2, list.Backups.Count());
        Backup fav = list.Backups.Single(x => x.Directory.EndsWith(t1));
        Assert.IsTrue(fav.IsFavorite);
        Assert.AreEqual("Before the boss", fav.Tag);

        // ---------- 2. restore with a safety backup ----------
        File.WriteAllText(Path.Combine(_gameSave, "data000.bin"), "v2-unsaved-progress");
        Assert.IsTrue(_saveService.RestoreSave(id, fav.Time));
        Assert.AreEqual("v0", File.ReadAllText(Path.Combine(_gameSave, "data000.bin")));
        Assert.IsFalse(File.Exists(Path.Combine(_gameSave, "Scum_Bag_Screenshot.jpg")), "screenshot not copied into the game folder");

        list = _saveService.GetBackups(id);
        Assert.AreEqual(3, list.Backups.Count(), "safety backup added");
        string safety = list.Backups.OrderBy(x => x.Time).Last().Directory;
        Assert.AreEqual("v2-unsaved-progress", File.ReadAllText(Path.Combine(safety, "data000.bin")));

        // ---------- 3. reinstall: the save folder no longer exists ----------
        Directory.Delete(Path.Combine(_root, "Game"), true);
        Backup second = list.Backups.Single(x => x.Directory.EndsWith(t2));
        Assert.IsTrue(_saveService.RestoreSave(id, second.Time));
        Assert.AreEqual("v1", File.ReadAllText(Path.Combine(_gameSave, "data000.bin")));

        // ---------- 4. "new PC": no saves.json, import from the folder ----------
        File.Delete(_config.SavesPath);
        BuildServices();
        Assert.AreEqual(1, _saveService.ImportProfiles());
        SaveGame imported = ReadSaves().Single();
        Assert.AreEqual(id, imported.Id);
        Assert.AreEqual(ProfileName, imported.Name);
        Assert.AreEqual(_gameSave, imported.SaveLocation);
        Assert.AreEqual(multisave, imported.BackupLocation);
        Assert.IsFalse(imported.Enabled);
        Assert.AreEqual(3, imported.MaxBackups);
        Assert.IsTrue(_saveService.GetBackups(id).Backups.Single(x => x.Directory.EndsWith(t1)).IsFavorite, "favorite survives import");
        Assert.AreEqual(0, _saveService.ImportProfiles(), "second import adds nothing");

        // ---------- 5. pruning keeps the favorite and the max count ----------
        for (int i = 0; i < 4; ++i)
        {
            File.WriteAllText(Path.Combine(_gameSave, "data000.bin"), "change " + i);
            System.Threading.Thread.Sleep(20);
            Assert.IsTrue(_saveService.CreateManualBackup(id));
        }

        List<Backup> after = _saveService.GetBackups(id).Backups.ToList();
        Assert.IsTrue(after.Any(x => x.Directory.EndsWith(t1)), "favorite never pruned");
        Assert.AreEqual(3, after.Count(x => !x.IsFavorite), "MaxBackups non-favorite backups kept");
        Assert.AreEqual("change 3", File.ReadAllText(Path.Combine(after.OrderBy(x => x.Time).Last().Directory, "data000.bin")));
        Assert.AreEqual("keep me", File.ReadAllText(Path.Combine(manualRoot, "manual.txt")));

        // ---------- 6. delete the profile: hand-copied files stay ----------
        Assert.IsTrue(_saveService.DeleteSave(id));
        Assert.IsFalse(Directory.Exists(multisave));
        Assert.IsFalse(File.Exists(Path.Combine(manualRoot, "scumbag.json")));
        Assert.AreEqual("keep me", File.ReadAllText(Path.Combine(manualRoot, "manual.txt")));
    }

    [TestMethod]
    public void NewProfile_GetsFolderNamedAfterGame()
    {
        _config.BackupsDirectory = _savesDir;
        File.WriteAllText(Path.Combine(_gameSave, "Game0.sav"), "data");
        BuildServices();

        Guid id = _saveService.CreateSave(new SaveGame()
        {
            Name = "Sample Adventure",
            Game = "Sample Adventure",
            SaveLocation = _gameSave,
            Enabled = false,
            Frequency = 5,
            MaxBackups = 12,
        });

        string root = Path.Combine(_savesDir, "Sample Adventure");
        Assert.IsTrue(File.Exists(Path.Combine(root, "scumbag.json")));
        Assert.AreEqual(1, Directory.GetDirectories(Path.Combine(root, "_multisave")).Length, "initial backup");
        Assert.AreEqual(Path.Combine(root, "_multisave"), _saveService.GetSave(id).BackupLocation);
    }

    [TestMethod]
    public void SingleFileProfile_RestoresIntoMissingFolder()
    {
        _config.BackupsDirectory = _savesDir;
        string saveFile = Path.Combine(_gameSave, "profile.sav");
        File.WriteAllText(saveFile, "one");
        BuildServices();

        Guid id = _saveService.CreateSave(new SaveGame()
        {
            Name = "Single", Game = "Single", SaveLocation = saveFile, Enabled = false, Frequency = 5, MaxBackups = 5,
        });

        Backup backup = _saveService.GetBackups(id).Backups.Single();
        Directory.Delete(_gameSave, true);

        Assert.IsTrue(_saveService.RestoreSave(id, backup.Time));
        Assert.AreEqual("one", File.ReadAllText(saveFile));
        Assert.IsFalse(Directory.Exists(Path.Combine(_gameSave, "profile.sav")), "restored as a file, not a folder");
    }
}
