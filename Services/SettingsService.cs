using System;
using System.IO;
using Galdr.Native;
using Scum_Bag.DataAccess.Data;
using Shutter.Abstractions;

namespace Scum_Bag.Services;

internal sealed class SettingsService
{
    #region Fields

    private readonly IConfig _config;
    private readonly ILoggingService _loggingService;
    private readonly SaveService _saveService;
    private readonly EventService _eventService;
    private readonly FileService _fileService;
    private readonly GameService _gameService;
    private readonly IShutterService _shutterService;

    #endregion

    #region Constructor

    public SettingsService(IConfig config, ILoggingService loggingService, SaveService saveService, 
        EventService eventService, FileService fileService, GameService gameService,
        IShutterService shutterService)
    {
        _config = config;
        _loggingService = loggingService;
        _saveService = saveService;
        _eventService = eventService;
        _fileService = fileService;
        _gameService = gameService;
        _shutterService = shutterService;
    }

    #endregion

    #region Public Methods

    public Settings GetSettings()
    {
        Settings settings = null;

        try
        {
            settings = _config.GetSettings();
            settings.SupportsScreenCast = GetSupportsScreenCast();
        }
        catch (Exception e)
        {
            _loggingService.LogError($"{nameof(SettingsService)}>{nameof(GetSettings)} - {e}");
        }

        return settings;
    }

    public bool SaveSettings(Settings settings)
    {
        bool saved = false;

        if (!String.IsNullOrWhiteSpace(settings.BackupsDirectory) && Directory.Exists(settings.BackupsDirectory))
        {
            saved = true;
            bool notifyLocationChanged = false;

            try
            {
                bool directoryChanged = _config.BackupsDirectory != settings.BackupsDirectory;

                if (directoryChanged)
                {
                    // Each profile goes to <new directory>\<Name>\_multisave. A profile that fails
                    // to move keeps its old (absolute) location, so nothing is lost either way.
                    saved = _saveService.MoveProfilesTo(settings.BackupsDirectory);
                    notifyLocationChanged = true;
                }

                {
                    _config.SaveSettings(settings);

                    if (directoryChanged)
                    {
                        int imported = _saveService.ImportProfiles();
                        _loggingService.LogInfo($"{nameof(SettingsService)}>{nameof(SaveSettings)} - {imported} profile(s) imported from {settings.BackupsDirectory}");
                    }

                    if (_config.SteamExePath != settings.SteamExePath)
                    {
                        _gameService.InitializeSteamLibrary();
                    }

                    if (notifyLocationChanged)
                    {
                        _eventService.PublishEvent("backupLocationChanged", settings.BackupsDirectory);
                    }
                }
            }
            catch (Exception e)
            {
                _loggingService.LogError($"{nameof(SettingsService)}>{nameof(SaveSettings)} - {e}");
            }
        }

        return saved;
    }

    #endregion

    #region Private Methods
    
    private bool GetSupportsScreenCast()
    {
        return _shutterService.GetCapabilities().SupportsScreenCast;
    }

    #endregion
}
