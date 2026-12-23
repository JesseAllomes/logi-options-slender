using Slender.Engine;
using Slender.Engine.Firmware;

namespace Slender.Tray;

/// <summary>What is published about one device's firmware; ReadAt is null until this run of the tray has read the device, and again once Slender has let go of it.</summary>
public sealed record FirmwareInfo(string Version, DateTimeOffset? ReadAt, DateTimeOffset? Since, string? Previous);

/// <summary>
/// One device's firmware version: read once per connect, tried again on the caller's timer until a read works. Members are for
/// the UI thread only; the device read and the history file are used off it, and the answer comes back through post. Reads never
/// overlap, so an older one cannot land on a newer one.
/// </summary>
internal sealed class FirmwareTracker(string deviceId, Func<CancellationToken, Task<string?>> read, FirmwareHistoryStore? history,
    Action<Action> post, Action changed, ILog log, Func<DateTimeOffset>? now = null)
{
    private bool _connected, _wanted, _reading, _held;
    private int _connects, _letGos;

    public FirmwareInfo? Info { get; private set; }

    /// <summary>The latest work off the UI thread; it ends once its answer has been posted.</summary>
    internal Task Running { get; private set; } = Task.CompletedTask;

    /// <summary>The last known version from the history, unless a real read got there first.</summary>
    public void LoadHistory()
    {
        if (history is null) return;
        Running = Task.Run(() =>
        {
            if (history.Find(deviceId) is not { } seen) return;
            post(() =>
            {
                if (Info?.ReadAt is not null) return;
                Info = new FirmwareInfo(seen.Version, null, seen.Since, seen.Previous);
                changed();
            });
        });
    }

    public void Connected(CancellationToken ct)
    {
        _connected = _wanted = true;
        _connects++;
        Read(ct);
    }

    public void Disconnected() => _connected = false;

    /// <summary>
    /// Slender has let go of the device for Options+, or takes it back. What was read before says nothing about what Options+ does
    /// to the device, so it loses its read time; the version stays. Taking back connects anew, and that reads again.
    /// </summary>
    public void LetGo(bool held)
    {
        _held = held;
        if (!held) return;
        _letGos++;
        if (Info is not { ReadAt: not null } info) return;
        Info = info with { ReadAt = null };
        changed();
    }

    /// <summary>A timer tick: reads again only when this connection has had no answer yet.</summary>
    public void Retry(CancellationToken ct) => Read(ct);

    private void Read(CancellationToken ct)
    {
        if (!_connected || !_wanted || _reading) return;
        _reading = true;
        int connect = _connects, letGo = _letGos;
        Running = Task.Run(async () =>
        {
            FirmwareInfo? info = null;
            try
            {
                DateTimeOffset at = now?.Invoke() ?? DateTimeOffset.UtcNow; // before the read: a slow one must not look newer
                if (await read(ct).ConfigureAwait(false) is { } version)
                {
                    info = new FirmwareInfo(version, at, null, null);
                    // Its own pool task: the answer may arrive on the device's reader thread, which a held file must not stall.
                    if (history is not null && await Task.Run(() => history.Record(deviceId, version, at)).ConfigureAwait(false) is { } seen)
                    {
                        info = info with { Since = seen.Since, Previous = seen.Previous };
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                log.Error("firmware version read failed", e);
            }

            post(() => Finished(info, connect, letGo, ct));
        });
    }

    private void Finished(FirmwareInfo? info, int connect, int letGo, CancellationToken ct)
    {
        _reading = false;
        if (info is not null)
        {
            Info = _held || letGo != _letGos ? info with { ReadAt = null } : info;
            changed();
        }

        if (connect != _connects)
        {
            Read(ct); // connected again while this one was under way
        }
        else if (info is not null)
        {
            _wanted = false;
        }
    }
}
