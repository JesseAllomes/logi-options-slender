using System.Text.Json;
using Slender.Engine.Config;

namespace Slender.Engine.Firmware;

public enum FirmwareStep { Unknown, Installing, Updating, Checking, Removing, Undoing }

/// <summary>Which step of a firmware update was begun, and how things were before it (versions by device id).</summary>
public sealed record FirmwareUpdateRecord(FirmwareStep Step, DateTimeOffset StartedAt, DateTimeOffset StepAt, bool HadOptionsPlus, IReadOnlyDictionary<string, string> Before);

/// <summary>The file's shape, every field optional so that a missing one is noticed instead of read as false or zero.</summary>
internal sealed record FirmwareUpdateDto(
    FirmwareStep? Step, DateTimeOffset? StartedAt, DateTimeOffset? StepAt, bool? HadOptionsPlus, Dictionary<string, string?>? Before);

/// <summary>firmware-update.json in the state folder: there only while a firmware update is under way.</summary>
public sealed class FirmwareUpdateStore(string stateDirectory, ILog? log = null)
{
    public const string FileName = "firmware-update.json";

    public string Path => System.IO.Path.Combine(stateDirectory, FileName);
    private volatile bool _refused; // the last Load could not open the file: what it gave must not be saved over it

    /// <summary>
    /// Null only when there is no file. A file that cannot be opened or understood means an update may be under way with nothing
    /// known about it: step Unknown, Options+ taken to have been there (so undo only switches it off), and times of now, so that
    /// no version read earlier can pass for the result.
    /// </summary>
    public FirmwareUpdateRecord? Load()
    {
        try
        {
            string text = RetryingFile.Run(() => File.ReadAllText(Path));
            _refused = false;
            FirmwareUpdateDto? dto = JsonSerializer.Deserialize(text, FirmwareJsonContext.Default.FirmwareUpdateDto);
            if (dto is { Step: { } step, StartedAt: { } started, StepAt: { } at, HadOptionsPlus: { } had, Before: { } before }
                && Enum.IsDefined(step) && step != FirmwareStep.Unknown && before.Values.All(v => v is not null))
            {
                return new FirmwareUpdateRecord(step, started, at, had, before.ToDictionary(kv => kv.Key, kv => kv.Value!));
            }

            log?.Error("firmware update record not understood");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            _refused = false;
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            _refused = e is not JsonException;
            log?.Error("firmware update record unreadable", e);
        }

        var now = DateTimeOffset.UtcNow;
        return new FirmwareUpdateRecord(FirmwareStep.Unknown, now, now, true, new Dictionary<string, string>());
    }

    /// <summary>False when it could not be written; the old file is then unchanged and the caller must not go on.</summary>
    public bool Save(FirmwareUpdateRecord r)
    {
        try
        {
            if (_refused && File.Exists(Path))
            {
                log?.Error("firmware update record not saved: the old one could not be read");
                return false;
            }

            var dto = new FirmwareUpdateDto(r.Step, r.StartedAt, r.StepAt, r.HadOptionsPlus,
                r.Before.ToDictionary(kv => kv.Key, kv => (string?)kv.Value));
            string json = JsonSerializer.Serialize(dto, FirmwareJsonContext.Default.FirmwareUpdateDto);
            Directory.CreateDirectory(stateDirectory);
            RetryingFile.Replace(Path, temp => File.WriteAllText(temp, json));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Error("firmware update record not saved", e);
            return false;
        }
    }

    /// <summary>Removes the record; true when there is none afterwards.</summary>
    public bool Clear()
    {
        try
        {
            RetryingFile.Run(() => { File.Delete(Path); return true; });
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Error("firmware update record not removed", e);
            return false;
        }
    }
}
