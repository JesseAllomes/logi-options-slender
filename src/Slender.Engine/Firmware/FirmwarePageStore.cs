using System.Text.Json;
using System.Text.Json.Serialization;
using Slender.Engine.Config;

namespace Slender.Engine.Firmware;

/// <summary>
/// What is kept about the weekly look: when the next one is due, when the page was last read and the newest release on it, the
/// last version the user was told about, and since when looks have failed.
/// </summary>
/// <param name="Owed">the due date a moved clock pushed aside: with the clock right again it still holds</param>
public sealed record FirmwarePageRecord(
    DateTimeOffset? NextDue, DateTimeOffset? LastRead, string? Version, DateOnly? ReleasedOn, string? Told, DateTimeOffset? FailingSince,
    DateTimeOffset? Owed = null);

/// <summary>Source-generated JSON metadata for firmware-page.json.</summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(FirmwarePageRecord))]
internal sealed partial class FirmwarePageJsonContext : JsonSerializerContext
{
}

/// <summary>"Missing", "damaged" and "cannot be read now" are different answers.</summary>
public enum FirmwarePageFile { Missing, Read, Damaged, Unreadable }

/// <summary>firmware-page.json in the state folder, replaced whole. Only the tray writes it.</summary>
public sealed class FirmwarePageStore(string stateDirectory, ILog? log = null)
{
    public const string FileName = "firmware-page.json";

    public string Path => System.IO.Path.Combine(stateDirectory, FileName);

    public (FirmwarePageFile State, FirmwarePageRecord? Record) Load()
    {
        try
        {
            string text = RetryingFile.Run(() => File.ReadAllText(Path));
            var record = JsonSerializer.Deserialize(text, FirmwarePageJsonContext.Default.FirmwarePageRecord);
            if (record?.NextDue is not null) return (FirmwarePageFile.Read, record);
            log?.Error("firmware page record not understood");
            return (FirmwarePageFile.Damaged, null);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return (FirmwarePageFile.Missing, null);
        }
        catch (JsonException e)
        {
            log?.Error("firmware page record damaged", e);
            return (FirmwarePageFile.Damaged, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Error("firmware page record unreadable", e);
            return (FirmwarePageFile.Unreadable, null);
        }
    }

    public bool Save(FirmwarePageRecord record)
    {
        try
        {
            string json = JsonSerializer.Serialize(record, FirmwarePageJsonContext.Default.FirmwarePageRecord);
            Directory.CreateDirectory(stateDirectory);
            RetryingFile.Replace(Path, temp => File.WriteAllText(temp, json));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Error("firmware page record not saved", e);
            return false;
        }
    }
}
