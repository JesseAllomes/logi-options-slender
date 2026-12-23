namespace Slender.Engine.Firmware;

/// <summary>A version on the page that is newer than the one installed, to be told once.</summary>
public sealed record FirmwarePageNews(string Version, string Installed);

/// <summary>
/// The weekly look: when to ask, and when to tell. <see cref="Tick"/> and <see cref="Status"/> are for the UI thread; the record
/// and the request are used off it, and the answer comes back through post. Never two at once. The next due date is saved before
/// the request, so restarts never add requests.
/// </summary>
/// <param name="on">The switch.</param>
/// <param name="eligible">An MX Master 4 is known, and Slender has not let go of it for Options+ or a firmware update.</param>
/// <param name="installed">The mouse's last known firmware.</param>
/// <param name="canTell">A balloon can be shown now (the tray icon is there).</param>
public sealed class FirmwarePageLook(
    FirmwarePageStore store, Func<IFirmwarePageClient> client, Action<Action> post, Action changed, Action<FirmwarePageNews> tell,
    Func<bool> on, Func<bool> eligible, Func<string?> installed, Func<bool> canTell, ILog? log = null,
    Func<DateTimeOffset>? now = null, Func<TimeSpan, TimeSpan>? random = null)
{
    private static readonly TimeSpan FirstWithin = TimeSpan.FromHours(1), Week = TimeSpan.FromDays(7), Spread = TimeSpan.FromDays(1),
        Month = TimeSpan.FromDays(30),
        Furthest = TimeSpan.FromDays(40); // a due date further ahead means the clock moved; a longer Retry-After is cut to this

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);
    private readonly Func<TimeSpan, TimeSpan> _random = random ?? (max => max * Random.Shared.NextDouble());
    private volatile FirmwarePageRecord? _record; // null until read
    private volatile bool _damaged, _unsaved;
    private bool _busy, _switchedOn;
    private bool? _wasOn;
    private CancellationTokenSource? _cancel;

    /// <summary>The latest work off the UI thread; it ends once its answer has been posted.</summary>
    internal Task Running { get; private set; } = Task.CompletedTask;

    /// <summary>What Settings shows; null while the switch is off or nothing has been read.</summary>
    public FirmwarePageStatus? Status =>
        on() && _record is { } r ? new FirmwarePageStatus(r.LastRead, r.Version, r.ReleasedOn, r.FailingSince) : null;

    /// <summary>The once-a-minute tick, and any change of the switch. Cheap when nothing is due.</summary>
    public void Tick(CancellationToken exit)
    {
        if (!on())
        {
            _cancel?.Cancel();
            _switchedOn = false;
            if (_wasOn == true) changed();
            _wasOn = false;
            return;
        }

        if (_wasOn == false) _switchedOn = true;
        _wasOn = true;
        if (_busy || exit.IsCancellationRequested) return;

        var r = _record;
        DateTimeOffset at = _now();
        if (r is null || _damaged || _unsaved || _switchedOn || r.NextDue is not { } due || at >= due || due > at + Furthest)
        {
            bool may = eligible();
            if (!may && r is not null) return;
            bool switchedOn = may && _switchedOn;
            if (may) _switchedOn = false;
            Start(exit, ct => StepAsync(may, switchedOn, ct));
        }
        else if (r is { Version: { } version, ReleasedOn: { } released, FailingSince: null } && version != r.Told
            && !FirmwarePage.IsStale(released, at)
            && FirmwareText.Friendly(installed()) is { } mine && FirmwarePage.IsNewer(version, mine) == true // in memory first
            && canTell() && eligible()) // eligible looks for the update record on disk
        {
            Start(exit, _ =>
            {
                var told = r with { Told = version };
                if (store.Save(told)) // marked before it is shown: never twice
                {
                    _record = told;
                    post(() => { if (on()) tell(new FirmwarePageNews(version, mine)); });
                }

                return Task.FromResult(false);
            });
        }
    }

    private void Start(CancellationToken exit, Func<CancellationToken, Task<bool>> work)
    {
        _busy = true;
        var source = CancellationTokenSource.CreateLinkedTokenSource(exit);
        _cancel = source;
        CancellationToken ct = source.Token;
        Running = Task.Run(async () =>
        {
            bool looked = false;
            try
            {
                looked = await work(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                log?.Error("firmware page look failed", e);
            }

            post(() =>
            {
                if (ReferenceEquals(_cancel, source)) _cancel = null; // UI thread, as every use of it
                source.Dispose();
                _busy = false;
                changed();
                if (looked) Tick(exit); // tell, if it found something
            });
        });
    }

    /// <summary>One step off the UI thread; true when a request was made and its answer noted.</summary>
    private async Task<bool> StepAsync(bool may, bool switchedOn, CancellationToken ct)
    {
        var record = _record;
        if (record is null)
        {
            var (state, read) = store.Load();
            if (state == FirmwarePageFile.Unreadable) return false; // again on the next tick
            _damaged = state == FirmwarePageFile.Damaged;
            _record = record = read ?? new FirmwarePageRecord(null, null, null, null, null, null);
        }

        if (!may || ct.IsCancellationRequested) return false;
        DateTimeOffset at = _now();
        if (_unsaved) _unsaved = !store.Save(record);

        if (_damaged)
        {
            if (Put(record with { NextDue = at + Week })) _damaged = false; // as if it had just looked
            return false;
        }

        if (record is { Owed: { } owed, NextDue: { } set } && set <= at && owed > at && owed <= at + Furthest)
        {
            Put(record with { NextDue = owed, Owed = null }); // the clock is right again
            return false;
        }

        if (record.NextDue is not { } due || (switchedOn && due <= at))
        {
            Put(record with { NextDue = at + _random(FirstWithin) });
            return false;
        }

        if (due > at + Furthest)
        {
            Put(record with { NextDue = at + Week, Owed = record.Owed ?? due });
            return false;
        }

        if (due > at) return false;

        TimeSpan weekly = Week + _random(Spread);
        record = record with { NextDue = at + weekly, Owed = null };
        if (!Put(record)) return false; // can't be noted: no request

        FirmwarePageReply? reply = null;
        try
        {
            using var page = client();
            reply = await page.GetAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log?.Info("firmware page: " + e.GetType().Name);
        }

        ct.ThrowIfCancellationRequested(); // exit or switched off: nothing is noted

        at = _now();
        var release = reply is { Status: 200, Challenge: false } ? FirmwarePage.Parse(reply.Body) : null;
        bool refused = reply is not null && (reply.Status is 403 or 429 || reply.Challenge
            || (release is null && reply.Body is { } body && FirmwarePage.LooksLikeChallenge(body)));
        DateTimeOffset failing = record.FailingSince ?? at;
        record = release is null
            ? record with { FailingSince = failing }
            : record with
            {
                LastRead = at,
                Version = release.Version,
                ReleasedOn = release.ReleasedOn,
                FailingSince = FirmwarePage.IsStale(release.ReleasedOn, at) ? failing : null,
            };

        TimeSpan wait = refused ? Month : weekly;
        if (reply?.RetryAfter is { } retry && retry > wait) wait = retry < Furthest ? retry : Furthest;
        _record = record with { NextDue = at + wait };
        _unsaved = !store.Save(_record);
        if (release is null) log?.Info($"firmware page: couldn't check (status {reply?.Status.ToString() ?? "none"})");
        return true;
    }

    private bool Put(FirmwarePageRecord record)
    {
        if (!store.Save(record)) return false;
        _record = record;
        return true;
    }
}
