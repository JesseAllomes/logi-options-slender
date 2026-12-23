using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;


namespace Slender.Engine.Config;

/// <summary>
/// config.json under %APPDATA%\Slender. Missing file gives the default config. A corrupt or
/// unknown-version file is renamed to config.json.bad-&lt;timestamp&gt; and the last good copy (<see cref="LastGoodPath"/>) is put
/// in its place; without one the default is returned. A file that cannot be read stays as it is: see <see cref="Unread"/>.
/// </summary>
public sealed class JsonConfigStore : IConfigStore
{
    /// <summary>Schema version written and accepted. Matches SlenderConfig.Default.Version.</summary>
    public const int CurrentVersion = SlenderConfig.CurrentVersion;

    private const string FileName = "config.json";

    private readonly string _directory;

    public JsonConfigStore()
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Slender"))
    {
    }

    public JsonConfigStore(string directory)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
    }

    public string FilePath => Path.Combine(_directory, FileName);

    /// <summary>The settings as last read or saved well; a damaged config.json goes back to these.</summary>
    public string LastGoodPath => Path.Combine(_directory, "config.last-good.json");

    /// <summary>There while a file that was put back (or the defaults) has not been compared with the cloud by sync.</summary>
    public string RestoredMarkPath => Path.Combine(_directory, "config.restored");

    /// <summary>Told when the good copy was put back or could not be kept.</summary>
    public Action<string, Exception?>? Log { get; set; }

    /// <summary>What to tell the user, given once; null when this store moved no file aside.</summary>
    public ConfigNotice? TakeNotice() => Interlocked.Exchange(ref _notice, null);

    internal bool HasNotice => Volatile.Read(ref _notice) is not null;

    /// <summary>The program runs on good settings of its own and saves those again, so the user did not lose them.</summary>
    internal void NoteRunningKept()
    {
        if (Volatile.Read(ref _notice) is { } notice)
        {
            Volatile.Write(ref _notice, notice with { PutBack = true });
        }
    }

    private ConfigNotice? _notice;
    private readonly object _copying = new();
    private string? _copied; // the text of the last good copy as this store last wrote it

    /// <summary>How a pause between two tries is waited out; tests replace it.</summary>
    internal Action<int> Wait { get; init; } = Thread.Sleep;

    private volatile bool _onDefaults; // Load could not read the file, and the program runs on what it gave instead
    private volatile bool _held; // the file changed into something not read yet

    /// <summary>True once this store has loaded or saved; <see cref="KnownText"/> is then the file's text the program runs on, null for none.</summary>
    internal bool Known { get; private set; }

    internal string? KnownText { get; private set; }

    internal bool OnDefaults => _onDefaults;

    /// <summary>
    /// True from the moment config.json is there but cannot be read (or, when broken, moved aside), or is missing while its good copy
    /// cannot be put back yet, until the program runs on what the file says: <see cref="Adopted"/>. What Load gave then are only defaults to run on, and <see cref="Save"/> refuses, so they never
    /// replace the user's file. ConfigFileWatcher tries again. Reading the file well is not enough: the defaults may still be in use.
    /// </summary>
    public bool Unread => _onDefaults || _held;

    /// <summary>For the start of a program, which then runs on the answer. To look at the file later use <see cref="Peek"/>.</summary>
    public SlenderConfig Load()
    {
        SlenderConfig config = SlenderConfig.Default;
        ConfigRead result = ReadFile(ref config, out string? text, putAside: true);
        _onDefaults = result == ConfigRead.Unread;
        _held = false;
        KnownText = result == ConfigRead.Unread ? null : text;
        Known = true;
        return config;
    }

    /// <summary>The newest saved settings, or null when they cannot be had now. Moves nothing and changes nothing about what may be saved.</summary>
    public SlenderConfig? Peek()
    {
        SlenderConfig config = SlenderConfig.Default;
        return ReadFile(ref config, out _, putAside: false) == ConfigRead.Read ? config : null;
    }

    /// <summary>The program now runs on what the file says, so it may save again.</summary>
    internal void Adopted()
    {
        _onDefaults = false;
        _held = false;
    }

    /// <summary>The file changed into something that could not be read, or was broken and could not be moved aside: not to be written over.</summary>
    internal void Hold() => _held = true;

    /// <summary>
    /// One look at the file. <paramref name="config"/> is the user's when the answer is Read, the last good copy's when that was (or
    /// could not yet be) put in the place of a broken file, otherwise the defaults. <paramref name="text"/> is what the file now says,
    /// null when that is not known or there is no file.
    /// </summary>
    internal ConfigRead Read(out SlenderConfig config, out string? text)
    {
        config = SlenderConfig.Default;
        return ReadFile(ref config, out text, putAside: true);
    }

    private ConfigRead ReadFile(ref SlenderConfig config, out string? text, bool putAside)
    {
        for (int look = 0; look < 3; look++)
        {
            text = null;
            string? found;
            try
            {
                found = ReadText(FilePath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Locked or no access: do not move a file we could not inspect.
                return ConfigRead.Unread;
            }

            if (found is null)
            {
                Restore restore = putAside ? FinishRestore() : Restore.Nothing;
                if (restore == Restore.LookAgain)
                {
                    continue;
                }

                return restore == Restore.Waiting ? ConfigRead.Unread : ConfigRead.Missing;
            }

            try
            {
                config = Parse(found);
            }
            catch (Exception e) when (IsUnusable(e))
            {
                if (!putAside)
                {
                    return ConfigRead.Unread;
                }

                if (PutAsideBroken(found, ref config, out text) is { } answer)
                {
                    return answer;
                }

                continue; // another program changed the file meanwhile: read what is there
            }

            text = found;
            if (putAside)
            {
                _waitingTold = false;
                KeepCopy(found);
            }

            return ConfigRead.Read;
        }

        text = null;
        return ConfigRead.Unread;
    }

    private static bool IsUnusable(Exception e) => e is JsonException or FormatException or InvalidOperationException or ArgumentException;

    /// <summary>Null when there is no file; throws when it stays held or refused.</summary>
    private string? ReadText(string path)
    {
        try
        {
            return File.Exists(path) ? RetryingFile.Run(() => File.ReadAllText(path, Encoding.UTF8), Wait) : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// The broken file's way out, in this order: the mark for sync, the broken file aside, the good copy in its place. Unread = it
    /// is still there, to be tried again; null = the file is no longer the one that was read.
    /// </summary>
    private ConfigRead? PutAsideBroken(string broken, ref SlenderConfig config, out string? text)
    {
        text = null;
        FileStream only;
        try
        {
            // The tray and Settings can see the same broken file at the same moment: one of them deals with it, until the good copy is in place.
            only = LockRestore();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                (_, config) = ReadLastGood();
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
            }

            return ConfigRead.Unread;
        }

        using (only)
        {
            return PutAsideLocked(broken, ref config, out text);
        }
    }

    private ConfigRead? PutAsideLocked(string broken, ref SlenderConfig config, out string? text)
    {
        text = null;
        string path = FilePath;
        string temp = $"{path}.{Environment.ProcessId}{RestoreSuffix}";
        SlenderConfig goodConfig = SlenderConfig.Default;
        string? good = null;
        try
        {
            if (ReadText(path) != broken)
            {
                return null;
            }

            foreach (string old in RestoreLeftovers())
            {
                Forget(old); // from a restore that never got as far as moving the broken file
            }

            (good, goodConfig) = ReadLastGood();
            WriteMark(good ?? Serialize(SlenderConfig.Default));
            if (good is not null)
            {
                File.WriteAllText(temp, good, Utf8); // before the move, so a full disk leaves the broken file where it is
            }

            if (!Quarantine(path))
            {
                Forget(temp);
                config = goodConfig;
                return ConfigRead.Unread;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Forget(temp);
            config = goodConfig;
            return ConfigRead.Unread;
        }

        var notice = new ConfigNotice(good is not null, IsNewer(broken));
        if (good is not null)
        {
            try
            {
                RetryingFile.Run(() => { File.Move(temp, path, overwrite: false); return true; }, Wait);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Forget(temp);
                if (File.Exists(path))
                {
                    Volatile.Write(ref _notice, notice);
                    return null; // never written over: read what is there
                }

                config = goodConfig;
                return ConfigRead.Unread;
            }

            text = good;
            config = goodConfig;
            lock (_copying)
            {
                _copied = good;
            }
        }

        _held = false; // what is there now is known
        Volatile.Write(ref _notice, notice);
        Log?.Invoke(good is not null ? "config.json could not be used: kept it aside and put the last good copy back" : "config.json could not be used: kept it aside, no good copy, using the defaults", null);
        return ConfigRead.Broken;
    }

    private const string RestoreSuffix = ".restore.tmp";

    private FileStream LockRestore() => RetryingFile.Run(
        () => new FileStream(Path.Combine(_directory, "config.restore.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose),
        Wait);

    private string[] RestoreLeftovers() => Directory.Exists(_directory) ? Directory.GetFiles(_directory, FileName + ".*" + RestoreSuffix) : [];

    private enum Restore { Nothing, LookAgain, Waiting }

    private volatile bool _waitingTold; // the log and the user have been told about the wait that is on

    /// <summary>
    /// No config.json, but the good copy that was about to take its place is still there: the restore was cut off (a crash, the
    /// power) after the broken file was moved aside. Puts it there now. Waiting = it cannot be done yet, so nothing may be saved.
    /// </summary>
    private Restore FinishRestore()
    {
        try
        {
            if (RestoreLeftovers().Length == 0)
            {
                return Restore.Nothing;
            }

            using FileStream only = LockRestore();
            if (File.Exists(FilePath))
            {
                _waitingTold = false;
                return Restore.LookAgain; // the other program was in the middle of it
            }

            foreach (string left in RestoreLeftovers())
            {
                if (ReadText(left) is not { } text || !CanUse(Utf8.GetBytes(text)))
                {
                    continue;
                }

                File.Move(left, FilePath, overwrite: false);
                string? aside = Directory.GetFiles(_directory, FileName + ".bad-*").Max(StringComparer.Ordinal);
                Volatile.Write(ref _notice, new ConfigNotice(true, aside is not null && ReadText(aside) is { } broken && IsNewer(broken)));
                Log?.Invoke("config.json: finished putting the last good copy back", null);
                _waitingTold = false;
                return Restore.LookAgain;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            bool there = File.Exists(FilePath);
            bool waits = !there && RestoreWaits();
            if (!waits || !_waitingTold)
            {
                Log?.Invoke("config.json: the last good copy could not be put back", e);
            }

            if (!waits)
            {
                _waitingTold = false;
                return there ? Restore.LookAgain : Restore.Nothing;
            }

            if (!_waitingTold)
            {
                _waitingTold = true;
                Volatile.Write(ref _notice, new ConfigNotice(PutBack: false, Newer: false, Waiting: true));
            }

            return Restore.Waiting;
        }

        return Restore.Nothing;
    }

    /// <summary>
    /// True while a copy waits to be put back that this build can use, or that cannot be read now: not known = not written over.
    /// One try each, as this can be on the UI thread.
    /// </summary>
    internal bool RestoreWaits()
    {
        try
        {
            foreach (string left in RestoreLeftovers())
            {
                try
                {
                    if (CanUse(File.ReadAllBytes(left)))
                    {
                        return true;
                    }
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Gone since it was listed: nothing waits there.
                }
            }

            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>The last good copy this build can use, or none. Throws when it is there and cannot be read.</summary>
    private (string? Text, SlenderConfig Config) ReadLastGood()
    {
        if (ReadText(LastGoodPath) is { } text)
        {
            try
            {
                return (text, Parse(text));
            }
            catch (Exception e) when (IsUnusable(e))
            {
            }
        }

        return (null, SlenderConfig.Default);
    }

    /// <summary>
    /// The hash of what is put back, so sync can tell "unchanged since" (SyncManifest.Hash of the same bytes). A mark still there that
    /// holds it stays as it is; one that does not means the file was changed in between and sync has not looked: then it says so instead.
    /// </summary>
    private void WriteMark(string putBack)
    {
        string mark = HashOf(putBack);
        try
        {
            if (ReadText(RestoredMarkPath) is { } before && before != mark)
            {
                mark = before.Contains(mark, StringComparison.Ordinal) ? before : "changed";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            mark = "changed";
        }

        RetryingFile.Replace(RestoredMarkPath, temp => File.WriteAllText(temp, mark, Utf8), Wait);
    }

    /// <summary>One try and no wait, as this can be on the UI thread. Only for text that parsed.</summary>
    private void KeepCopy(string text)
    {
        lock (_copying)
        {
            if (text == _copied)
            {
                return;
            }

            string temp = $"{LastGoodPath}.{Environment.ProcessId}.tmp";
            try
            {
                using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    file.Write(Utf8.GetBytes(text));
                    file.Flush(flushToDisk: true); // a power cut can take config.json; this copy is there for that
                }

                File.Move(temp, LastGoodPath, overwrite: true);
                _copied = text;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _copied = null; // it no longer says what the program ran on
                Forget(temp);
                Log?.Invoke("the last good copy of config.json could not be written", e);
            }
        }
    }

    private static void Forget(string temp)
    {
        try
        {
            File.Delete(temp);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A newer Slender's file, whatever else in it this build does not know.</summary>
    private static bool IsNewer(string text)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("version", out JsonElement version)
                && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int v) && v > CurrentVersion;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static UTF8Encoding Utf8 => new(encoderShouldEmitUTF8Identifier: false);

    private static string Serialize(SlenderConfig config) => JsonSerializer.Serialize(ToDto(config), ConfigJsonContext.Default.ConfigDto);

    public void Save(SlenderConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        // With no file, only a program on defaults is held back: one on good settings of its own must still be able to save them.
        // The waiting copy is asked for first: another program may be moving it to config.json, and then the file is there for the second question.
        if ((_onDefaults && RestoreWaits()) || (Unread && File.Exists(FilePath)))
        {
            throw new IOException("config.json could not be read yet, so it is not written over.");
        }

        Directory.CreateDirectory(_directory);
        string json = Serialize(config);
        RetryingFile.Replace(FilePath, temp => File.WriteAllText(temp, json, Utf8), Wait);
        Adopted();
        KnownText = json;
        Known = true;
        KeepCopy(json);
    }

    /// <summary>
    /// A save the program makes by itself (a value read from a device), not an edit by the user. While the restored mark is there the
    /// new text joins it first, so sync still sees a file nobody changed. No mark, or a file changed since: an ordinary save.
    /// </summary>
    public void SaveOwn(SlenderConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        try
        {
            string next = HashOf(Serialize(config));
            if (ReadText(RestoredMarkPath) is { } mark
                && NobodyChangedSince(mark)
                && !mark.Contains(next, StringComparison.Ordinal))
            {
                RetryingFile.Replace(RestoredMarkPath, temp => File.WriteAllText(temp, mark + "\n" + next, Utf8), Wait);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log?.Invoke("the restored mark could not be brought up to date", e); // sync then keeps both copies
        }

        Save(config);
    }

    private bool NobodyChangedSince(string mark)
    {
        string? now = ReadText(FilePath);
        if (now is not null)
        {
            return mark.Contains(HashOf(now), StringComparison.Ordinal);
        }

        // No file: it is being put back, or was deleted. Then what counts is what the program ran on.
        string? last;
        lock (_copying)
        {
            last = _copied;
        }

        return mark.Contains(HashOf(Serialize(SlenderConfig.Default)), StringComparison.Ordinal)
            || (last is not null && mark.Contains(HashOf(last), StringComparison.Ordinal));
    }

    private static string HashOf(string text) => Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(text)));

    /// <summary>True when this build can run on a config.json with these bytes. Text is decoded as File.ReadAllText does it, so a leading BOM is dropped.</summary>
    public static bool CanUse(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        try
        {
            using var reader = new StreamReader(new MemoryStream(content, writable: false), Encoding.UTF8);
            _ = Parse(reader.ReadToEnd());
            return true;
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Parses the file text. Throws FormatException (or JsonException) on anything unusable.</summary>
    internal static SlenderConfig Parse(string text)
    {
        ConfigDto dto = JsonSerializer.Deserialize(text, ConfigJsonContext.Default.ConfigDto)
            ?? throw new FormatException("Config file is empty.");
        if (dto.Version is < 1 or > CurrentVersion)
        {
            throw new FormatException($"Unsupported config version {dto.Version}.");
        }

        List<ProfileDto> profileDtos = dto.Profiles ?? throw new FormatException("Missing profiles.");
        var profiles = new List<Profile>(profileDtos.Count);
        foreach (ProfileDto p in profileDtos)
        {
            profiles.Add(new Profile(p.AppProcess, ParseBindings(p.Bindings))
            {
                // Version 1 files have none of these; missing means empty/null.
                KeyBindings = p.KeyBindings is null ? new Dictionary<ushort, ActionSpec>() : ParseBindings(p.KeyBindings),
                DisplayName = string.IsNullOrWhiteSpace(p.DisplayName) ? null : p.DisplayName,
                ExePath = string.IsNullOrWhiteSpace(p.ExePath) ? null : p.ExePath,
                GestureSwipes = ParseSwipes(p.GestureSwipes),
                RingSlots = p.RingSlots is null ? null : ToRing(p.RingSlots, allowFolders: true),
                ThumbWheelAlt = p.ThumbWheelAlt is { } tw
                    ? new ThumbWheelSecond(tw.Enabled, tw.Forward ?? new ActionSpec.None(), tw.Back ?? new ActionSpec.None()) { Speed = ClampSpeed(tw.Speed) }
                    : null,
                SideScrollSpeed = ClampSpeed(p.SideScrollSpeed),
                WheelSpeed = ClampSpeed(p.WheelSpeed),
                Dpi = p.Dpi is { } pd ? Math.Clamp(pd, 200, 8000) : null,
                ThumbFlick = p.ThumbFlick is { } f ? new ThumbWheelFlick(f.Enabled, f.Right ?? new ActionSpec.None(), f.Left ?? new ActionSpec.None()) : null,
            });
        }

        ExcelDto excel = dto.Excel ?? new ExcelDto();
        HapticsDto haptics = dto.Haptics ?? new HapticsDto();
        return new SlenderConfig(
            CurrentVersion,
            profiles,
            new ExcelSettings(excel.ThumbWheelScrollsColumns, Math.Clamp(excel.ColumnsPerNotch, 1, 10)),
            new HapticSettings(haptics.Enabled, Math.Clamp(haptics.Level, 0, 3), haptics.OnButtonPress, haptics.OnActionsRing,
                haptics.Strength is { } strength ? Math.Clamp(strength, 0, 100) : null)
            {
                Cues = ToCues(haptics.Cues),
                Alerts = ToAlerts(haptics.Alerts),
                Patterns = ToPatterns(haptics.Patterns),
                Notify = ToNotify(haptics.Notify),
                Ringer = haptics.Ringer is { } ringer ? ToCue(ringer) : HapticCues.DefaultRinger,
                RingerOrigin = Slender.Engine.Ringer.RingerOrigin.Normalize(haptics.RingerOrigin),
                RingSource = Enum.TryParse(haptics.RingSource, ignoreCase: true, out CallRingSource ringSource) && Enum.IsDefined(ringSource) ? ringSource : CallRingSource.Either,
                RingSound = Slender.Engine.Ringer.RingSounds.Find(haptics.RingSound)?.Id,
                RingSoundDevice = string.IsNullOrWhiteSpace(haptics.RingSoundDevice) ? null : haptics.RingSoundDevice,
                RingSoundVolume = Math.Clamp(haptics.RingSoundVolume ?? Slender.Engine.Ringer.RingSounds.DefaultVolume, 0, 100),
                RingAnswerButton = Slender.Engine.Ringer.RingButtons.Normalize(haptics.RingAnswerButton ?? 0),
                RingRejectButton = Slender.Engine.Ringer.RingButtons.Normalize(haptics.RingRejectButton ?? 0),
            },
            dto.LaunchAtLogin)
        {
            CheckFirmwarePage = dto.CheckFirmwarePage == true,
            Pointer = ToPointer(dto.Pointer),
            Keyboard = dto.Keyboard is { } k
                ? new KeyboardSettings(k.FnLock, (byte)(k.DisabledKeys & 0x1F), k.ShowLockKeyChanges, k.FnLockChannel1, k.FnLockChannel2, k.FnLockChannel3, k.IdentifySpareKeys)
                : new KeyboardSettings(),
            BatteryAlerts = ToBatteryAlerts(dto.BatteryAlerts),
            Yealink = dto.Yealink is { } y
                ? new YealinkSettings(y.Hook ?? new ActionSpec.None(), y.Reject ?? new ActionSpec.None(), y.TeamsButton ?? new ActionSpec.None(), y.MuteSync, y.LedWrites, y.VendorReads)
                : new YealinkSettings(),
            Ring = ToRingAppearance(dto.Ring),
            MyShortcuts = ToMyShortcuts(dto.MyShortcuts),
            OnboardRemaps = OnboardRemapKeys.Sanitize(dto.OnboardRemaps?.Where(r => r is { Cid: > 0 and <= ushort.MaxValue, Chord: not null }).Select(r => new OnboardRemap((ushort)r.Cid, r.Chord!))),
            Macros = MacroDtos.ToMacros(dto.Macros),
        };
    }

    /// <summary>Keeps entries with a name and a chord ChordParser accepts; a bad entry is dropped, never the whole file.</summary>
    private static List<CustomShortcut> ToMyShortcuts(List<CustomShortcutDto>? list) =>
        list is null ? [] : list
            .Where(s => !string.IsNullOrWhiteSpace(s.Name) && ChordParser.TryParse(s.Chord, out _))
            .Select(s => new CustomShortcut(s.Name!.Trim(), s.Chord!.Trim(), string.IsNullOrWhiteSpace(s.App) ? null : s.App.Trim()))
            .ToList();

    private static BatteryAlertSettings ToBatteryAlerts(BatteryAlertsDto? b)
    {
        if (b is null)
        {
            return new BatteryAlertSettings();
        }

        return new BatteryAlertSettings(
            b.Enabled,
            Math.Clamp(b.MouseThresholdPercent, 1, 99),
            Math.Clamp(b.KeyboardThresholdPercent, 1, 99));
    }

    private static PointerSettings ToPointer(PointerDto? p)
    {
        if (p is null)
        {
            return new PointerSettings();
        }

        return new PointerSettings(
            p.Dpi is { } dpi ? Math.Clamp(dpi, 200, 8000) : null,
            p.SmartShiftEnabled,
            Math.Clamp(p.SmartShiftThreshold, 1, 255),
            p.InvertWheel,
            p.InvertThumbWheel,
            p.SmoothScroll,
            p.WheelResistance is { } wr ? Math.Clamp(wr, 0, 100) : null,
            p.SensePanelForce is { } spf ? Math.Clamp(spf, 1, 0xFFFF) : null,
            p.SensePanelBaseline is { } spb ? Math.Clamp(spb, 1, 0xFFFF) : null,
            Math.Clamp(p.SideScrollSpeed, PointerSettings.SpeedMin, PointerSettings.SpeedMax),
            Math.Clamp(p.SecondActionSpeed, PointerSettings.SpeedMin, PointerSettings.SpeedMax),
            Math.Clamp(p.TouchRestMs, PointerSettings.RestMinMs, PointerSettings.RestMaxMs),
            Math.Clamp(p.DoubleTapMs, PointerSettings.DoubleTapMinMs, PointerSettings.DoubleTapMaxMs),
            // Touch calibration values load exactly as the calibration saved them (user 2026-10-21): its limits are applied when it
            // computes them, so a later change to those limits never rewrites a calibrated value. Only nonsense falls back.
            p.GrabBeforePx is > 0 and <= PointerSettings.GrabSanityMax ? p.GrabBeforePx : new PointerSettings().GrabBeforePx,
            p.GrabMovePx is > 0 and <= PointerSettings.GrabSanityMax ? p.GrabMovePx : new PointerSettings().GrabMovePx);
    }

    private static Dictionary<GestureDirection, ActionSpec> ParseSwipes(Dictionary<string, ActionSpec>? raw)
    {
        var swipes = new Dictionary<GestureDirection, ActionSpec>();
        if (raw is null)
        {
            return swipes;
        }

        foreach (KeyValuePair<string, ActionSpec> pair in raw)
        {
            if (!Enum.TryParse(pair.Key, ignoreCase: true, out GestureDirection direction))
            {
                throw new FormatException($"Unknown gesture direction '{pair.Key}'.");
            }

            swipes[direction] = pair.Value;
        }

        return swipes;
    }

    /// <summary>Pads or trims to Profile.RingSlotCount so the ring always has a fixed layout. Folders are one level deep.</summary>
    private static List<RingSlot> ToRing(List<RingSlotDto> slots, bool allowFolders)
    {
        var ring = new List<RingSlot>(Profile.RingSlotCount);
        foreach (RingSlotDto d in slots.Take(Profile.RingSlotCount))
        {
            ring.Add(new RingSlot(d.Action ?? new ActionSpec.None())
            {
                Name = string.IsNullOrWhiteSpace(d.Name) ? null : d.Name,
                Icon = string.IsNullOrWhiteSpace(d.Icon) ? null : d.Icon,
                Folder = allowFolders && d.Folder is not null ? ToRing(d.Folder, allowFolders: false) : null,
            });
        }

        while (ring.Count < Profile.RingSlotCount)
        {
            ring.Add(RingSlot.Empty);
        }

        return ring;
    }

    private static List<RingSlotDto> FromRing(IReadOnlyList<RingSlot> slots) =>
        slots.Select(r => new RingSlotDto
        {
            Action = r.IsFolder ? null : r.Action,
            Name = r.Name,
            Icon = r.Icon,
            Folder = r.Folder is null ? null : FromRing(r.Folder),
        }).ToList();

    private static int? ClampSpeed(int? speed) => speed is { } s ? Math.Clamp(s, PointerSettings.SpeedMin, PointerSettings.SpeedMax) : null;

    private static RingAppearance ToRingAppearance(RingDto? r)
    {
        var d = new RingAppearance();
        if (r is null)
        {
            return d;
        }

        return new RingAppearance(
            Enum.TryParse(r.Style, ignoreCase: true, out RingStyle style) ? style : d.Style,
            Enum.TryParse(r.Size, ignoreCase: true, out RingSize size) ? size : d.Size,
            IsHexColour(r.Accent) ? r.Accent! : d.Accent,
            Math.Clamp(r.OpacityPercent, 40, 100),
            Enum.TryParse(r.Labels, ignoreCase: true, out RingLabels labels) ? labels : d.Labels,
            Enum.TryParse(r.Position, ignoreCase: true, out RingPosition position) ? position : d.Position,
            Enum.TryParse(r.Opening, ignoreCase: true, out RingOpening opening) ? opening : d.Opening,
            Enum.TryParse(r.AnimationSpeed, ignoreCase: true, out RingAnimationSpeed speed) ? speed : d.AnimationSpeed);
    }

    private static bool IsHexColour(string? s) =>
        s is { Length: 7 } && s[0] == '#' && s.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    private static Dictionary<ushort, ActionSpec> ParseBindings(Dictionary<string, ActionSpec>? raw)
    {
        if (raw is null)
        {
            throw new FormatException("Missing bindings.");
        }

        var result = new Dictionary<ushort, ActionSpec>(raw.Count);
        foreach (KeyValuePair<string, ActionSpec> pair in raw)
        {
            result[ParseControlId(pair.Key)] = pair.Value ?? throw new FormatException("Null action.");
        }

        return result;
    }

    private static ConfigDto ToDto(SlenderConfig config)
    {
        var dto = new ConfigDto
        {
            Version = CurrentVersion,
            LaunchAtLogin = config.LaunchAtLogin,
            CheckFirmwarePage = config.CheckFirmwarePage ? true : null,
            Excel = new ExcelDto
            {
                ThumbWheelScrollsColumns = config.Excel.ThumbWheelScrollsColumns,
                ColumnsPerNotch = config.Excel.ColumnsPerNotch,
            },
            Haptics = new HapticsDto
            {
                Enabled = config.Haptics.Enabled,
                Level = config.Haptics.Level,
                OnButtonPress = config.Haptics.OnButtonPress,
                OnActionsRing = config.Haptics.OnActionsRing,
                Strength = config.Haptics.Strength,
                Cues = config.Haptics.Cues.Count == 0 ? null : config.Haptics.Cues.ToDictionary(kv => kv.Key.ToString(), kv => FromCue(kv.Value)),
                Alerts = config.Haptics.Alerts.Count == 0 ? null : config.Haptics.Alerts.ToDictionary(kv => kv.Key, kv => FromCue(kv.Value)),
                Patterns = config.Haptics.Patterns.Count == 0 ? null : config.Haptics.Patterns.ToDictionary(kv => kv.Key, kv => FromPattern(kv.Value)),
                Notify = FromNotify(config.Haptics.Notify),
                Ringer = config.Haptics.Ringer == HapticCues.DefaultRinger ? null : FromCue(config.Haptics.Ringer),
                RingerOrigin = config.Haptics.RingerOrigin,
                RingSource = config.Haptics.RingSource == CallRingSource.Either ? null : config.Haptics.RingSource.ToString(),
                RingSound = config.Haptics.RingSound,
                RingSoundDevice = config.Haptics.RingSoundDevice,
                RingSoundVolume = config.Haptics.RingSoundVolume == Slender.Engine.Ringer.RingSounds.DefaultVolume ? null : config.Haptics.RingSoundVolume,
                RingAnswerButton = config.Haptics.RingAnswerButton == 0 ? null : config.Haptics.RingAnswerButton,
                RingRejectButton = config.Haptics.RingRejectButton == 0 ? null : config.Haptics.RingRejectButton,
            },
            Pointer = new PointerDto
            {
                Dpi = config.Pointer.Dpi,
                SmartShiftEnabled = config.Pointer.SmartShiftEnabled,
                SmartShiftThreshold = config.Pointer.SmartShiftThreshold,
                InvertWheel = config.Pointer.InvertWheel,
                InvertThumbWheel = config.Pointer.InvertThumbWheel,
                SmoothScroll = config.Pointer.SmoothScroll,
                WheelResistance = config.Pointer.WheelResistance,
                SensePanelForce = config.Pointer.SensePanelForce,
                SensePanelBaseline = config.Pointer.SensePanelBaseline,
                SideScrollSpeed = config.Pointer.SideScrollSpeed,
                SecondActionSpeed = config.Pointer.SecondActionSpeed,
                TouchRestMs = config.Pointer.TouchRestMs,
                DoubleTapMs = config.Pointer.DoubleTapMs,
                GrabBeforePx = config.Pointer.GrabBeforePx,
                GrabMovePx = config.Pointer.GrabMovePx,
            },
            Keyboard = new KeyboardDto
            {
                FnLock = config.Keyboard.FnLock,
                DisabledKeys = config.Keyboard.DisabledKeys,
                ShowLockKeyChanges = config.Keyboard.ShowLockKeyChanges,
                FnLockChannel1 = config.Keyboard.FnLockChannel1,
                FnLockChannel2 = config.Keyboard.FnLockChannel2,
                FnLockChannel3 = config.Keyboard.FnLockChannel3,
                IdentifySpareKeys = config.Keyboard.IdentifySpareKeys,
            },
            BatteryAlerts = new BatteryAlertsDto
            {
                Enabled = config.BatteryAlerts.Enabled,
                MouseThresholdPercent = config.BatteryAlerts.MouseThresholdPercent,
                KeyboardThresholdPercent = config.BatteryAlerts.KeyboardThresholdPercent,
            },
            Yealink = new YealinkDto
            {
                Hook = config.Yealink.Hook,
                Reject = config.Yealink.Reject,
                TeamsButton = config.Yealink.TeamsButton,
                MuteSync = config.Yealink.MuteSync,
                LedWrites = config.Yealink.LedWrites,
                VendorReads = config.Yealink.VendorReads,
            },
            OnboardRemaps = config.OnboardRemaps.Count == 0 ? null : config.OnboardRemaps.Select(r => new OnboardRemapDto { Cid = r.Cid, Chord = r.Chord }).ToList(),
            MyShortcuts = config.MyShortcuts.Count == 0
                ? null
                : config.MyShortcuts.Select(s => new CustomShortcutDto { Name = s.Name, Chord = s.Chord, App = s.App }).ToList(),
            Macros = config.Macros.Count == 0 ? null : MacroDtos.FromMacros(config.Macros),
            Ring = new RingDto
            {
                Style = config.Ring.Style.ToString(),
                Size = config.Ring.Size.ToString(),
                Accent = config.Ring.Accent,
                OpacityPercent = config.Ring.OpacityPercent,
                Labels = config.Ring.Labels.ToString(),
                Position = config.Ring.Position.ToString(),
                Opening = config.Ring.Opening.ToString(),
                AnimationSpeed = config.Ring.AnimationSpeed.ToString(),
            },
            Profiles = new List<ProfileDto>(config.Profiles.Count),
        };

        foreach (Profile profile in config.Profiles)
        {
            var bindings = new Dictionary<string, ActionSpec>(profile.Bindings.Count);
            foreach (KeyValuePair<ushort, ActionSpec> pair in profile.Bindings)
            {
                bindings[FormatControlId(pair.Key)] = pair.Value;
            }

            var keyBindings = new Dictionary<string, ActionSpec>(profile.KeyBindings.Count);
            foreach (KeyValuePair<ushort, ActionSpec> pair in profile.KeyBindings)
            {
                keyBindings[FormatControlId(pair.Key)] = pair.Value;
            }

            dto.Profiles.Add(new ProfileDto
            {
                AppProcess = profile.AppProcess,
                DisplayName = profile.DisplayName,
                ExePath = profile.ExePath,
                Bindings = bindings,
                KeyBindings = keyBindings,
                GestureSwipes = profile.GestureSwipes.Count == 0
                    ? null
                    : profile.GestureSwipes.ToDictionary(kv => kv.Key.ToString().ToLowerInvariant(), kv => kv.Value),
                RingSlots = profile.RingSlots is null ? null : FromRing(profile.RingSlots),
                ThumbWheelAlt = profile.ThumbWheelAlt is { } tw
                    ? new ThumbWheelSecondDto { Enabled = tw.Enabled, Forward = tw.Forward, Back = tw.Back, Speed = tw.Speed }
                    : null,
                SideScrollSpeed = profile.SideScrollSpeed,
                WheelSpeed = profile.WheelSpeed,
                Dpi = profile.Dpi,
                ThumbFlick = profile.ThumbFlick is { } fl ? new ThumbFlickDto { Enabled = fl.Enabled, Right = fl.Right, Left = fl.Left } : null,
            });
        }

        return dto;
    }

    /// <summary>Control IDs are written as "0x00C3".</summary>
    internal static string FormatControlId(ushort id) => $"0x{id:X4}";

    internal static ushort ParseControlId(string text)
    {
        string digits = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
        if (digits.Length is < 1 or > 4
            || !ushort.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort id))
        {
            throw new FormatException($"Bad control id '{text}'.");
        }

        return id;
    }

    private bool Quarantine(string path)
    {
        string backup = path + ".bad-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        try
        {
            RetryingFile.Run(() => { File.Move(path, backup, overwrite: false); return true; }, Wait);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return File.Exists(path) == false; // still there: Save must not write over the only copy
        }
    }

    // Mutable DTOs: STJ needs settable members, and the engine records stay immutable.
    internal sealed class ConfigDto
    {
        public int Version { get; set; }
        public bool LaunchAtLogin { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? CheckFirmwarePage { get; set; }
        public List<ProfileDto>? Profiles { get; set; }
        public ExcelDto? Excel { get; set; }
        public HapticsDto? Haptics { get; set; }
        public PointerDto? Pointer { get; set; }
        public KeyboardDto? Keyboard { get; set; }
        public BatteryAlertsDto? BatteryAlerts { get; set; }
        public YealinkDto? Yealink { get; set; }
        public RingDto? Ring { get; set; }
        public List<CustomShortcutDto>? MyShortcuts { get; set; }
        public List<OnboardRemapDto>? OnboardRemaps { get; set; }
        public List<MacroDto>? Macros { get; set; }
    }

    internal sealed class OnboardRemapDto
    {
        public int Cid { get; set; }
        public string? Chord { get; set; }
    }

    internal sealed class CustomShortcutDto
    {
        public string? Name { get; set; }
        public string? Chord { get; set; }
        public string? App { get; set; }
    }

    internal sealed class ThumbWheelSecondDto
    {
        public bool Enabled { get; set; }
        public ActionSpec? Forward { get; set; }
        public ActionSpec? Back { get; set; }
        public int? Speed { get; set; }
    }

    internal sealed class RingSlotDto
    {
        public ActionSpec? Action { get; set; }
        public string? Name { get; set; }
        public string? Icon { get; set; }
        public List<RingSlotDto>? Folder { get; set; }
    }

    internal sealed class RingDto
    {
        public string? Style { get; set; }
        public string? Size { get; set; }
        public string? Accent { get; set; }
        public int OpacityPercent { get; set; } = 92;
        public string? Labels { get; set; }
        public string? Position { get; set; }
        public string? Opening { get; set; }
        public string? AnimationSpeed { get; set; }
    }

    internal sealed class BatteryAlertsDto
    {
        public bool Enabled { get; set; } = true;
        public int MouseThresholdPercent { get; set; } = 15;
        public int KeyboardThresholdPercent { get; set; } = 10;
    }

    internal sealed class YealinkDto
    {
        public ActionSpec? Hook { get; set; }
        public ActionSpec? Reject { get; set; }
        public ActionSpec? TeamsButton { get; set; }
        public bool MuteSync { get; set; } = true;
        public bool LedWrites { get; set; }
        public bool VendorReads { get; set; } = true;
    }

    internal sealed class PointerDto
    {
        public int? Dpi { get; set; }
        public bool SmartShiftEnabled { get; set; } = true;
        public int SmartShiftThreshold { get; set; } = 12;
        public bool InvertWheel { get; set; }
        public bool InvertThumbWheel { get; set; }
        public bool SmoothScroll { get; set; }
        public int? WheelResistance { get; set; }
        public int? SensePanelForce { get; set; }
        public int? SensePanelBaseline { get; set; }
        public int SideScrollSpeed { get; set; } = 100;
        [System.Text.Json.Serialization.JsonPropertyName("tabScrollSpeed")] // its name before the top button took over (kept so the value survives)
        public int SecondActionSpeed { get; set; } = 100;
        public int TouchRestMs { get; set; } = 250;
        public int DoubleTapMs { get; set; } = 300;
        public int GrabBeforePx { get; set; } = 150;
        public int GrabMovePx { get; set; } = 24;
    }

    internal sealed class KeyboardDto
    {
        public bool FnLock { get; set; }
        public byte DisabledKeys { get; set; }
        public bool ShowLockKeyChanges { get; set; } = true;
        public bool? FnLockChannel1 { get; set; }
        public bool? FnLockChannel2 { get; set; }
        public bool? FnLockChannel3 { get; set; }
        public bool IdentifySpareKeys { get; set; }
    }

    internal sealed class ProfileDto
    {
        public string? AppProcess { get; set; }
        public string? DisplayName { get; set; }
        public string? ExePath { get; set; }
        public Dictionary<string, ActionSpec>? Bindings { get; set; }
        public Dictionary<string, ActionSpec>? KeyBindings { get; set; }
        public Dictionary<string, ActionSpec>? GestureSwipes { get; set; }
        public List<RingSlotDto>? RingSlots { get; set; }
        public ThumbWheelSecondDto? ThumbWheelAlt { get; set; }
        public int? SideScrollSpeed { get; set; }
        public int? WheelSpeed { get; set; }
        public int? Dpi { get; set; }
        public ThumbFlickDto? ThumbFlick { get; set; }
    }

    internal sealed class ExcelDto
    {
        public bool ThumbWheelScrollsColumns { get; set; } = true;
        public int ColumnsPerNotch { get; set; } = 1;
    }

    internal sealed class HapticsDto
    {
        public bool Enabled { get; set; } = true;
        public int Level { get; set; } = 2;
        public bool OnButtonPress { get; set; }
        public bool OnActionsRing { get; set; } = true;
        public int? Strength { get; set; }
        public Dictionary<string, HapticCueDto>? Cues { get; set; }
        public Dictionary<string, HapticCueDto>? Alerts { get; set; }
        public Dictionary<string, HapticPatternDto>? Patterns { get; set; }
        public NotifyHapticsDto? Notify { get; set; }
        public HapticCueDto? Ringer { get; set; }
        public string? RingerOrigin { get; set; }
        public string? RingSource { get; set; }
        public string? RingSound { get; set; }
        public string? RingSoundDevice { get; set; }
        public int? RingSoundVolume { get; set; }
        public int? RingAnswerButton { get; set; }
        public int? RingRejectButton { get; set; }
    }

    internal sealed class HapticCueDto
    {
        public bool Enabled { get; set; } = true;
        public int Pattern { get; set; } = 1;
        public int Pulses { get; set; } = 1;
        public int SpacingMs { get; set; } = 150;
        public int? Strength { get; set; }
        public int Repeats { get; set; } = 1;
        public int RepeatGapMs { get; set; } = 1000;
        public string? Custom { get; set; }
    }

    internal sealed class HapticPatternDto
    {
        public int Pattern { get; set; } = 1;
        public int Pulses { get; set; } = 1;
        public int SpacingMs { get; set; } = 150;
        public int Repeats { get; set; } = 1;
        public int RepeatGapMs { get; set; } = 1000;
    }

    internal sealed class ThumbFlickDto
    {
        public bool Enabled { get; set; }
        public ActionSpec? Right { get; set; }
        public ActionSpec? Left { get; set; }
    }

    private static HapticCue ToCue(HapticCueDto d) => new HapticCue(d.Enabled, d.Pattern, d.Pulses, d.SpacingMs, d.Strength, d.Repeats, d.RepeatGapMs, HapticCues.IsPatternName(d.Custom) ? d.Custom : null).Clamped();

    private static HapticCueDto FromCue(HapticCue c) => new() { Enabled = c.Enabled, Pattern = c.Pattern, Pulses = c.Pulses, SpacingMs = c.SpacingMs, Strength = c.Strength, Repeats = c.Repeats, RepeatGapMs = c.RepeatGapMs, Custom = c.Custom };

    private static HapticPatternDto FromPattern(HapticPattern p) => new() { Pattern = p.Pattern, Pulses = p.Pulses, SpacingMs = p.SpacingMs, Repeats = p.Repeats, RepeatGapMs = p.RepeatGapMs };

    /// <summary>Pattern names must pass HapticCues.IsPatternName (so never a built-in waveform name); duplicates ignoring case keep the first, and only 50 are kept. Values are clamped.</summary>
    private static Dictionary<string, HapticPattern> ToPatterns(Dictionary<string, HapticPatternDto>? raw)
    {
        var result = new Dictionary<string, HapticPattern>(StringComparer.OrdinalIgnoreCase);
        if (raw is null) return result;
        foreach (var (name, p) in raw)
            if (p is not null && HapticCues.IsPatternName(name) && result.Count < HapticCues.MaxPatterns)
                result.TryAdd(name, new HapticPattern(p.Pattern, p.Pulses, p.SpacingMs, p.Repeats, p.RepeatGapMs).Clamped());
        return result;
    }

    /// <summary>Unknown event names are dropped (a newer file read by an older Slender).</summary>
    private static Dictionary<HapticEvent, HapticCue> ToCues(Dictionary<string, HapticCueDto>? raw)
    {
        var result = new Dictionary<HapticEvent, HapticCue>();
        if (raw is null) return result;
        foreach (var (name, cue) in raw)
            if (cue is not null && Enum.TryParse(name, ignoreCase: true, out HapticEvent e)) result[e] = ToCue(cue);
        return result;
    }

    /// <summary>Alert names keep letters, digits, '-' and '_' only (up to 32); anything else is dropped.</summary>
    private static Dictionary<string, HapticCue> ToAlerts(Dictionary<string, HapticCueDto>? raw)
    {
        var result = new Dictionary<string, HapticCue>(StringComparer.OrdinalIgnoreCase);
        if (raw is null) return result;
        foreach (var (name, cue) in raw)
            if (cue is not null && IsAlertName(name)) result[name] = ToCue(cue);
        return result;
    }

    public static bool IsAlertName(string? name) =>
        name is { Length: > 0 and <= 32 } && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    internal sealed class NotifyHapticsDto
    {
        public bool Enabled { get; set; }
        public HapticCueDto? Default { get; set; }
        public Dictionary<string, HapticCueDto>? Apps { get; set; }
    }

    /// <summary>App names are trimmed and kept up to 64 characters; empty names and anything past 200 apps are dropped.</summary>
    private static NotifyHapticSettings ToNotify(NotifyHapticsDto? raw)
    {
        var apps = new Dictionary<string, HapticCue>(StringComparer.OrdinalIgnoreCase);
        if (raw?.Apps is not null)
            foreach (var (name, cue) in raw.Apps)
            {
                string key = (name ?? string.Empty).Trim();
                if (cue is null || key.Length is 0 or > NotifyHapticSettings.MaxAppNameLength || apps.Count >= NotifyHapticSettings.MaxApps) continue;
                apps[key] = ToCue(cue);
            }

        var result = new NotifyHapticSettings { Enabled = raw?.Enabled ?? false, Apps = apps };
        return raw?.Default is { } d ? result with { Default = ToCue(d) } : result;
    }

    private static NotifyHapticsDto? FromNotify(NotifyHapticSettings n) =>
        n.Equals(new NotifyHapticSettings()) ? null : new NotifyHapticsDto
        {
            Enabled = n.Enabled,
            Default = FromCue(n.Default),
            Apps = n.Apps.Count == 0 ? null : n.Apps.ToDictionary(kv => kv.Key, kv => FromCue(kv.Value)),
        };
}

/// <summary>
/// A broken config.json was moved aside: were settings put back (or defaults used), and was the file from a newer version.
/// Waiting = the good copy cannot be put there yet, and nothing is saved until it is.
/// </summary>
public sealed record ConfigNotice(bool PutBack, bool Newer, bool Waiting = false)
{
    /// <summary>For the tray's balloon (255 characters at most) and the settings app's message bar.</summary>
    public string Message => Waiting ? "Slender can't open your settings yet, probably because another program is holding the file. It runs on default settings and can't save changes for now. Your settings are safe; nothing was changed. Slender keeps trying. If this stays, restart the PC."
        : (PutBack, Newer) switch
    {
        (true, false) => "Your settings file was damaged, so Slender put back your last good settings. A copy was kept.",
        (false, false) => "Your settings file was damaged and there was no good copy, so Slender is using the default settings. A copy was kept.",
        (true, true) => "Your settings file is from a newer version of Slender, so Slender put back the last settings this one can use. A copy was kept.",
        (false, true) => "Your settings file is from a newer version of Slender, so Slender is using the default settings. A copy was kept.",
    };
}

/// <summary>What a look at config.json found. Broken = it was not usable and has been moved aside; Unread = it is there, untouched, or a restore is waiting.</summary>
internal enum ConfigRead { Read, Missing, Broken, Unread }
