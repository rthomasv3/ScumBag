using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Scum_Bag.Services;

/// <summary>
/// Path helpers for the "one folder per game" layout:
///   &lt;BackupsDirectory&gt;\&lt;Game name&gt;\scumbag.json   (portable manifest)
///   &lt;BackupsDirectory&gt;\&lt;Game name&gt;\_multisave\&lt;ticks&gt;\...   (snapshots)
/// Legacy profiles keep &lt;BackupsDirectory&gt;\&lt;GUID&gt;\&lt;ticks&gt;\... and work unchanged.
/// </summary>
internal static class ProfilePaths
{
    public const string ManifestFileName = "scumbag.json";
    public const string MultisaveFolderName = "_multisave";
    public const string DocumentsToken = "%DOCUMENTS%";

    /// <summary>
    /// Turns a profile name into a valid, readable folder name.
    /// </summary>
    public static string SanitizeFolderName(string name)
    {
        string value = name ?? String.Empty;
        HashSet<char> invalid = new(Path.GetInvalidFileNameChars());

        char[] chars = value.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        value = new string(chars).Trim().TrimEnd('.', ' ');

        if (String.IsNullOrWhiteSpace(value))
        {
            value = "Profil";
        }

        // Windows reserved device names
        string upper = value.ToUpperInvariant();
        string[] reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6",
            "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];
        if (reserved.Contains(upper))
        {
            value = "_" + value;
        }

        return value;
    }

    /// <summary>
    /// The folder that holds the manifest for a given backup location.
    /// Named layout: parent of "_multisave". Legacy layout: the GUID folder itself.
    /// </summary>
    public static string GetProfileRoot(string backupLocation)
    {
        if (String.IsNullOrWhiteSpace(backupLocation))
        {
            return backupLocation;
        }

        string trimmed = backupLocation.TrimEnd('\\', '/');

        if (String.Equals(Path.GetFileName(trimmed), MultisaveFolderName, StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetDirectoryName(trimmed);
        }

        return trimmed;
    }

    public static string GetManifestPath(string backupLocation)
    {
        return Path.Combine(GetProfileRoot(backupLocation), ManifestFileName);
    }

    public static bool IsNamedLayout(string backupLocation)
    {
        return !String.IsNullOrWhiteSpace(backupLocation) &&
            String.Equals(Path.GetFileName(backupLocation.TrimEnd('\\', '/')), MultisaveFolderName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Replaces the user-specific start of a path with a placeholder, so it can be
    /// expanded on another PC or for another Windows user.
    /// </summary>
    public static string ToPortable(string path)
    {
        return ToPortable(path, GetKnownFolders());
    }

    internal static string ToPortable(string path, IReadOnlyList<KeyValuePair<string, string>> knownFolders)
    {
        if (String.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        foreach (KeyValuePair<string, string> folder in knownFolders)
        {
            string root = folder.Value?.TrimEnd('\\', '/');

            if (String.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            if (String.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            {
                return folder.Key;
            }

            if (path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            {
                return folder.Key + path.Substring(root.Length);
            }
        }

        return path;
    }

    /// <summary>
    /// Expands placeholders written by <see cref="ToPortable(string)"/> (and any %ENV% variable).
    /// </summary>
    public static string Expand(string portablePath)
    {
        if (String.IsNullOrWhiteSpace(portablePath))
        {
            return portablePath;
        }

        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string value = portablePath.Replace(DocumentsToken, documents, StringComparison.OrdinalIgnoreCase);

        return Environment.ExpandEnvironmentVariables(value);
    }

    /// <summary>
    /// Most specific folders first, so %LOCALAPPDATA% wins over %USERPROFILE%.
    /// </summary>
    private static IReadOnlyList<KeyValuePair<string, string>> GetKnownFolders()
    {
        List<KeyValuePair<string, string>> folders =
        [
            new("%LOCALAPPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
            new("%APPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)),
            new(DocumentsToken, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            new("%PUBLIC%", Environment.GetEnvironmentVariable("PUBLIC")),
            new("%PROGRAMDATA%", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)),
            new("%USERPROFILE%", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
        ];

        // Longest path first, whatever the order above, so nested folders win.
        return folders
            .Where(x => !String.IsNullOrWhiteSpace(x.Value))
            .OrderByDescending(x => x.Value.TrimEnd('\\', '/').Length)
            .ToList();
    }
}
