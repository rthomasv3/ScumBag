using System;
using System.Collections.Generic;
using GaldrJson;

namespace Scum_Bag.DataAccess.Data;

/// <summary>
/// Written as scumbag.json in each game folder, so the folder describes itself and
/// can be imported again on another PC (or after reinstalling).
/// </summary>
[GaldrJsonSerializable]
internal sealed class ProfileManifest
{
    public int Version { get; set; } = 1;
    public Guid Id { get; set; }
    public string Name { get; set; }
    public string Game { get; set; }

    /// <summary>Save location with placeholders such as %APPDATA% or %LOCALAPPDATA%.</summary>
    public string SaveLocation { get; set; }

    /// <summary>Save location as it was on the PC that wrote the manifest (for information).</summary>
    public string OriginalSaveLocation { get; set; }

    public bool Enabled { get; set; }
    public int Frequency { get; set; }
    public int MaxBackups { get; set; }

    /// <summary>Tags and favorites, keyed by backup folder name (the ticks), not by absolute path.</summary>
    public Dictionary<string, BackupMetadata> BackupMetadata { get; set; } = new Dictionary<string, BackupMetadata>();
}
