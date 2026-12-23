using System.Text;

namespace Slender.Sync;

/// <summary>config.json on disk, written atomically (temp file then move), as JsonConfigStore does.</summary>
public sealed class FileConfigFile : IConfigFile
{
    private readonly string _path;
    private readonly Func<byte[], bool>? _usable;

    public FileConfigFile(string path, Func<byte[], bool>? usable = null)
    {
        _path = path;
        _usable = usable;
    }

    /// <summary>
    /// Null only when there is no file and no settings restore waits. A held or refused one throws, so a sync ends there instead of
    /// taking this PC for a new one. A waiting restore throws too: a cloud copy pulled into its place would drop this PC's edits
    /// that never reached the cloud.
    /// </summary>
    public byte[]? Read()
    {
        if (ReadFile() is { } content)
        {
            return content;
        }

        ThrowIfRestoreWaits();
        return ReadFile(); // the restore may have finished in between
    }

    private byte[]? ReadFile()
    {
        try
        {
            return File.Exists(_path) ? File.ReadAllBytes(_path) : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Throws while a copy beside the missing file waits to be put back: one that can be used, or that cannot be read now.</summary>
    private void ThrowIfRestoreWaits()
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(_path))!;
        string[] copies;
        try
        {
            copies = Directory.Exists(folder) ? Directory.GetFiles(folder, Path.GetFileName(_path) + ".*.restore.tmp") : [];
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }

        foreach (string copy in copies)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(copy);
                if (_usable is not null && !_usable(bytes))
                {
                    continue;
                }
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                continue; // gone since it was listed
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // There and cannot be read: it waits.
            }

            throw new IOException("Your last good settings are still being put back; nothing was synced.");
        }
    }

    public void Write(byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = _path + ".sync.tmp";
        File.WriteAllBytes(temp, content);
        File.Move(temp, _path, overwrite: true);
    }
}

/// <summary>config.restored, written by JsonConfigStore beside config.json.</summary>
public sealed class FileRestoredMark : IRestoredMark
{
    private readonly string _path;

    public FileRestoredMark(string path)
    {
        _path = path;
    }

    /// <summary>A mark that is there and cannot be read is there all the same, with a hash nobody knows.</summary>
    public string? Read()
    {
        try
        {
            return File.Exists(_path) ? File.ReadAllText(_path).Trim() : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    public void Clear(string seen)
    {
        try
        {
            if (Read() == seen)
            {
                File.Delete(_path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Still there: the next pass compares again.
        }
    }
}

public static class SyncServiceFactory
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>The real service for this PC. Without a client ID it is created unconfigured (IsConfigured is false).</summary>
    /// <param name="usable">Can this build run on a config.json with these bytes: JsonConfigStore.CanUse.</param>
    public static SyncService Create(Func<byte[], bool> usable)
    {
        SyncSettings settings = SyncSettings.LoadDefault();
        var file = new FileConfigFile(SyncPaths.ConfigFile, usable);
        var restored = new FileRestoredMark(Path.Combine(Path.GetDirectoryName(SyncPaths.ConfigFile)!, "config.restored"));
        if (!settings.IsConfigured)
        {
            return new SyncService(settings, null, null, file, SyncPaths.ManifestFile, usable);
        }

        var auth = new MsalSyncAuth(settings.ClientId!, SyncPaths.StateDirectory);
        var graph = new GraphSyncClient(Http, auth.GetTokenAsync);
        return new SyncService(settings, auth, graph, file, SyncPaths.ManifestFile, usable, restored: restored);
    }

    /// <summary>docs/sync.md, copied next to the exe by scripts/Build-Setup.ps1. Null when it is not there (a dev build).</summary>
    public static string? SetupDocsPath()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "docs", "sync.md");
        return File.Exists(path) ? path : null;
    }
}
