using Slender.Engine;

namespace Slender.Tray;

/// <summary>What the tray does after a menu click, or after looking at the waiting ones again.</summary>
/// <param name="Waiting">Keep the timer running.</param>
/// <param name="NotSaved">Tell the user these clicks were not saved; None for nothing to tell.</param>
/// <param name="SyncStartup">Set the launch-at-login entry to what the settings say: only after a launch click was saved.</param>
internal readonly record struct EditResult(bool Waiting, ClickKind NotSaved = ClickKind.None, bool SyncStartup = false);

/// <summary>The menu clicks that change a setting.</summary>
[Flags]
public enum ClickKind { None = 0, Haptics = 1, Launch = 2 }

/// <summary>
/// Menu clicks made while config.json holds something newer than the tray runs on, or cannot be read. A save then would put older
/// settings over it, so each click is kept as an edit and put on top of the newest settings. UI thread only.
/// </summary>
internal sealed class WaitingEdits(Func<bool> runsOnFile, Func<SlenderConfig> current, Func<SlenderConfig, bool> save, Func<long> nowMs)
{
    internal const uint LookMs = 500;
    private const long GiveUpMs = 10_000;

    private readonly List<(ClickKind Kind, Func<SlenderConfig, SlenderConfig> Edit)> _edits = [];
    private long _since; // the first waiting click

    /// <summary><paramref name="edit"/> sets a value fixed at the click, so doing it on settings that already have it changes nothing.</summary>
    public EditResult Click(ClickKind kind, Func<SlenderConfig, SlenderConfig> edit)
    {
        if (_edits.Count == 0)
        {
            if (runsOnFile())
            {
                return save(edit(current())) ? new(false, SyncStartup: kind == ClickKind.Launch) : new(false, kind);
            }

            _since = nowMs();
        }

        _edits.Add((kind, edit)); // behind the ones that wait, or the older click would win
        return new(true);
    }

    public EditResult Look()
    {
        if (_edits.Count == 0) return default;

        ClickKind kinds = ClickKind.None;
        foreach (var (kind, _) in _edits) kinds |= kind;

        bool saved = false;
        if (runsOnFile())
        {
            var next = current();
            foreach (var (_, edit) in _edits) next = edit(next);
            saved = save(next); // can still fail for a moment: the store is on hold until the watcher has looked again
        }

        if (!saved && nowMs() - _since < GiveUpMs) return new(true);

        _edits.Clear();
        return saved ? new(false, SyncStartup: kinds.HasFlag(ClickKind.Launch)) : new(false, kinds);
    }
}

/// <summary>A Fn lock read from the keyboard while newer settings waited to be taken up.</summary>
internal static class FnLockWaiting
{
    private const long YoungMs = 5000;

    /// <summary>What to save now that the newer settings are taken up; null to leave them as they are.</summary>
    public static (bool On, int? Channel)? Decide(bool on, int? channel, long ageMs, KeyboardSettings before, KeyboardSettings after,
        bool connected, bool? now, int? currentChannel)
    {
        if (ageMs < YoungMs) return (on, channel); // pressed just before: it goes on top of the new settings

        bool changed = before.FnLock != after.FnLock
            || (channel is int c && c < after.FnLockChannels.Count && before.FnLockChannels[c] != after.FnLockChannels[c]);
        // Older: the read may be out of date, so only what the keyboard says now counts, and only for the same channel.
        return !changed && connected && now is bool value && currentChannel == channel ? (value, channel) : null;
    }
}
