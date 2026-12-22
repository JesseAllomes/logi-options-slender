using Slender.Engine.Firmware;

namespace Slender.Settings.Logic;

/// <summary>The PC as it is now, as far as a firmware update cares. <paramref name="ServiceDisabled"/> is true with no service at all.</summary>
public sealed record OptionsPlusFacts(bool Installed, bool Running, bool InstallerRunning, bool ServiceDisabled,
    bool PluginServiceInstalled, bool DownloadAssistantInstalled, bool WingetAvailable);

/// <summary>Reads <see cref="OptionsPlusFacts"/> without admin rights. Never throws.</summary>
public interface IOptionsPlusPc
{
    OptionsPlusFacts Read();
}

/// <summary>Declined = the admin prompt was refused.</summary>
public enum ActionOutcome { Ok, Declined, Failed }

public sealed record ActionResult(ActionOutcome Outcome, int? Code = null);

/// <summary>The things that change the PC. None of them ever ends the installer or uninstaller it started.</summary>
public interface IOptionsPlusActions
{
    Task<ActionResult> InstallAsync();
    Task<ActionResult> SwitchOnAsync();
    Task<ActionResult> OpenAsync();
    Task<ActionResult> SwitchOffAsync();
    Task<ActionResult> UninstallAsync();
    Task<ActionResult> RemovePluginServiceAsync();
}

/// <summary>The update record file, as the flow uses it (see <see cref="FirmwareUpdateStore"/>).</summary>
public interface IFirmwareRecords
{
    FirmwareUpdateRecord? Load();
    bool Save(FirmwareUpdateRecord record);
    bool Clear();
}

public sealed class FirmwareRecords(FirmwareUpdateStore store) : IFirmwareRecords
{
    public FirmwareUpdateRecord? Load() => store.Load();
    public bool Save(FirmwareUpdateRecord record) => store.Save(record);
    public bool Clear() => store.Clear();
}

public enum FirmwareAction { Start, CarryOn, OpenAgain, Finished, Remove, RemovePluginService, Keep, Done, Undo, DownloadFromLogitech, StopFollowing }

/// <summary>A button. <paramref name="ConfirmQuestion"/> is asked (yes or no) before the click counts.</summary>
public sealed record FirmwareButton(string Label, FirmwareAction Action, string? ConfirmQuestion = null, bool BringsAdminPrompt = false)
{
    public bool NeedsConfirm => ConfirmQuestion is not null;
}

public enum FirmwareStepState { Done, Now, Waiting }

public sealed record FirmwareStepRow(string Name, FirmwareStepState State);

/// <summary>Everything the screen shows.</summary>
public sealed record FirmwareView(string Title, string Text, IReadOnlyList<FirmwareStepRow> Steps)
{
    public FirmwareButton? Main { get; init; }
    public FirmwareButton? Second { get; init; }
    public FirmwareButton? Undo { get; init; }
    /// <summary>The way out of a screen whose other buttons all need an admin prompt.</summary>
    public FirmwareButton? Leave { get; init; }
    /// <summary>Battery levels before the update, or versions after it.</summary>
    public IReadOnlyList<string> Lines { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>What went wrong with the last click; null when nothing did.</summary>
    public string? Message { get; init; }
    /// <summary>What is happening while an action runs; there are no buttons then.</summary>
    public string? Running { get; init; }
    /// <summary>A record exists: an update is being followed.</summary>
    public bool UnderWay { get; init; }

    public IEnumerable<FirmwareButton> Buttons => new[] { Main, Second, Undo, Leave }.OfType<FirmwareButton>();
}
