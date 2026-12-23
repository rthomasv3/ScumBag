using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GaldrJson;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Scum_Bag;
using Scum_Bag.DataAccess.Data;
using Scum_Bag.Services;
using ScumBag.Tests.Mock;

namespace ScumBag.Tests;

[TestClass]
[DoNotParallelize]
public class ProfileStoreTests
{
    private string _tempDir;
    private TempConfig _config;
    private ProfileStore _store;
    private IGaldrJsonSerializer _serializer;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ScumBagProfileTests_" + Guid.NewGuid());
        Directory.CreateDirectory(_tempDir);
        _config = new TempConfig(_tempDir);
        _serializer = new GaldrJsonSerializer();
        _store = new ProfileStore(_config, new MockLoggingService(), _serializer);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, true);
        }
    }

    #region ProfilePaths

    [TestMethod]
    public void ToPortable_UsesMostSpecificFolder()
    {
        List<KeyValuePair<string, string>> folders =
        [
            new("%LOCALAPPDATA%", @"C:\Users\Player\AppData\Local"),
            new("%APPDATA%", @"C:\Users\Player\AppData\Roaming"),
            new("%USERPROFILE%", @"C:\Users\Player"),
        ];

        Assert.AreEqual(@"%LOCALAPPDATA%\Game\Steam", ProfilePaths.ToPortable(@"C:\Users\Player\AppData\Local\Game\Steam", folders));
        Assert.AreEqual(@"%APPDATA%\Studio\Game\Saves", ProfilePaths.ToPortable(@"c:\users\player\appdata\roaming\Studio\Game\Saves", folders));
        Assert.AreEqual(@"%USERPROFILE%\Saved Games\X", ProfilePaths.ToPortable(@"C:\Users\Player\Saved Games\X", folders));
        Assert.AreEqual(@"D:\Games\Save", ProfilePaths.ToPortable(@"D:\Games\Save", folders));
        // a folder that only starts with the same letters must not match
        Assert.AreEqual(@"C:\Users\PlayerTwo\Save", ProfilePaths.ToPortable(@"C:\Users\PlayerTwo\Save", folders));
    }

    [TestMethod]
    public void ToPortable_ThenExpand_RoundTrips()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string path = Path.Combine(local, "Sample Studio_Sample Adventure", "Steam");

        string portable = ProfilePaths.ToPortable(path);

        Assert.IsTrue(portable.StartsWith("%LOCALAPPDATA%"), portable);
        Assert.AreEqual(path, ProfilePaths.Expand(portable));
    }

    [TestMethod]
    public void SanitizeFolderName_RemovesInvalidCharacters()
    {
        Assert.AreEqual("Sample Game's Saga (2.1)", ProfilePaths.SanitizeFolderName("Sample Game's Saga (2.1)"));
        Assert.AreEqual("Game_ Part 2", ProfilePaths.SanitizeFolderName("Game: Part 2"));
        Assert.AreEqual("Name", ProfilePaths.SanitizeFolderName("  Name. "));
        Assert.AreEqual("_CON", ProfilePaths.SanitizeFolderName("CON"));
        Assert.AreEqual("Profil", ProfilePaths.SanitizeFolderName("   "));
    }

    [TestMethod]
    public void GetProfileRoot_HandlesBothLayouts()
    {
        Assert.AreEqual(@"D:\Games\Saves\Adventure", ProfilePaths.GetProfileRoot(@"D:\Games\Saves\Adventure\_multisave"));
        Assert.AreEqual(@"C:\Data\0a1b2c3d", ProfilePaths.GetProfileRoot(@"C:\Data\0a1b2c3d"));
        Assert.IsTrue(ProfilePaths.IsNamedLayout(@"D:\Games\Saves\Adventure\_multisave\"));
        Assert.IsFalse(ProfilePaths.IsNamedLayout(@"C:\Data\0a1b2c3d"));
    }

    #endregion

    #region ProfileStore

    [TestMethod]
    public void GetBackupLocation_FallsBackToLegacyGuidFolder()
    {
        SaveGame legacy = new() { Id = Guid.NewGuid() };
        SaveGame named = new() { Id = Guid.NewGuid(), BackupLocation = @"D:\Games\Saves\X\_multisave" };

        Assert.AreEqual(Path.Combine(_config.BackupsDirectory, legacy.Id.ToString()), _store.GetBackupLocation(legacy));
        Assert.AreEqual(@"D:\Games\Saves\X\_multisave", _store.GetBackupLocation(named));
    }

    [TestMethod]
    public void GetNewBackupLocation_UsesNameAndAvoidsCollisions()
    {
        string baseDir = Path.Combine(_tempDir, "Saves");
        Directory.CreateDirectory(baseDir);

        SaveGame first = new() { Id = Guid.NewGuid(), Name = "Adventure" };
        first.BackupLocation = _store.GetNewBackupLocation(baseDir, first, []);
        Assert.AreEqual(Path.Combine(baseDir, "Adventure", "_multisave"), first.BackupLocation);

        SaveGame second = new() { Id = Guid.NewGuid(), Name = "Adventure" };
        string secondLocation = _store.GetNewBackupLocation(baseDir, second, [first]);
        Assert.AreEqual(Path.Combine(baseDir, "Adventure (2)", "_multisave"), secondLocation);
    }

    [TestMethod]
    public void GetNewBackupLocation_ReusesFolderCopiedByHand_ButNotOneOwnedByAnotherProfile()
    {
        string baseDir = Path.Combine(_tempDir, "Saves");
        string manual = Path.Combine(baseDir, "Hogwarts Legacy");
        Directory.CreateDirectory(Path.Combine(manual, "Local"));

        SaveGame hogwarts = new() { Id = Guid.NewGuid(), Name = "Hogwarts Legacy" };
        Assert.AreEqual(Path.Combine(manual, "_multisave"), _store.GetNewBackupLocation(baseDir, hogwarts, []));

        // a manifest of another profile already sits in that folder
        SaveGame other = new() { Id = Guid.NewGuid(), Name = "Hogwarts Legacy", BackupLocation = Path.Combine(manual, "_multisave") };
        _store.WriteManifest(other);
        Assert.AreEqual(Path.Combine(baseDir, "Hogwarts Legacy (2)", "_multisave"), _store.GetNewBackupLocation(baseDir, hogwarts, []));
    }

    [TestMethod]
    public void WriteManifest_ThenImport_RecreatesProfileWithMetadata()
    {
        string baseDir = Path.Combine(_tempDir, "Saves");
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string backupLocation = Path.Combine(baseDir, "Adventure", "_multisave");
        Directory.CreateDirectory(Path.Combine(backupLocation, "639334180163815116"));

        SaveGame original = new()
        {
            Id = Guid.NewGuid(),
            Enabled = true,
            Name = "Adventure",
            Game = "Sample Adventure",
            SaveLocation = Path.Combine(local, "Adventure", "Steam"),
            Frequency = 5,
            MaxBackups = 12,
            BackupLocation = backupLocation,
            BackupMetadata = new()
            {
                [Path.Combine(backupLocation, "639334180163815116")] = new BackupMetadata() { Tag = "Boss", IsFavorite = true }
            }
        };

        _store.WriteManifest(original);

        string manifestPath = Path.Combine(baseDir, "Adventure", ProfilePaths.ManifestFileName);
        Assert.IsTrue(File.Exists(manifestPath));
        string json = File.ReadAllText(manifestPath);
        Assert.IsTrue(json.Contains("%LOCALAPPDATA%"), json);
        Assert.IsFalse(json.Contains(backupLocation.Replace("\\", "\\\\")), "metadata keys must be relative: " + json);

        // "new PC": empty saves.json, then import
        List<SaveGame> saveGames = [];
        int count = _store.ImportProfiles(baseDir, saveGames);

        Assert.AreEqual(1, count);
        SaveGame imported = saveGames.Single();
        Assert.AreEqual(original.Id, imported.Id);
        Assert.AreEqual("Adventure", imported.Name);
        Assert.AreEqual(original.Game, imported.Game);
        Assert.AreEqual(original.SaveLocation, imported.SaveLocation);
        Assert.AreEqual(12, imported.MaxBackups);
        Assert.AreEqual(5, imported.Frequency);
        Assert.IsFalse(imported.Enabled, "imported profiles start disabled");
        Assert.AreEqual(backupLocation, imported.BackupLocation);
        Assert.IsTrue(imported.BackupMetadata[Path.Combine(backupLocation, "639334180163815116")].IsFavorite);

        // importing again adds nothing
        Assert.AreEqual(0, _store.ImportProfiles(baseDir, saveGames));
    }

    [TestMethod]
    public void Import_RepairsKnownProfileWhoseFolderMoved()
    {
        string baseDir = Path.Combine(_tempDir, "Saves");
        string backupLocation = Path.Combine(baseDir, "Adventure", "_multisave");
        Directory.CreateDirectory(backupLocation);

        SaveGame profile = new() { Id = Guid.NewGuid(), Name = "Adventure", BackupLocation = backupLocation, SaveLocation = @"C:\x" };
        _store.WriteManifest(profile);

        // same profile known with a location that no longer exists (other drive letter, etc.)
        List<SaveGame> saveGames = [new SaveGame() { Id = profile.Id, Name = "Adventure", BackupLocation = @"Z:\gone\_multisave", Enabled = true }];

        Assert.AreEqual(1, _store.ImportProfiles(baseDir, saveGames));
        Assert.AreEqual(backupLocation, saveGames[0].BackupLocation);
        Assert.IsTrue(saveGames[0].Enabled, "an existing profile keeps its own settings");
    }

    [TestMethod]
    public void Import_IgnoresFoldersWithoutManifest()
    {
        string baseDir = Path.Combine(_tempDir, "Saves");
        Directory.CreateDirectory(Path.Combine(baseDir, "Anno 1800", "Documents"));

        List<SaveGame> saveGames = [];
        Assert.AreEqual(0, _store.ImportProfiles(baseDir, saveGames));
        Assert.AreEqual(0, saveGames.Count);
    }

    #endregion
}
