using System.Net;
using Slender.Engine;
using Slender.Engine.Firmware;
using Slender.Settings.Logic;
using Slender.Tests.Engine;

namespace Slender.Tests.Firmware;

/// <summary>The weekly look at Logitech's firmware page. All page text here is made up; no test talks to any server.</summary>
public sealed class FirmwarePageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "slender-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset T = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private string RecordPath => Path.Combine(_dir, FirmwarePageStore.FileName);

    private static string Page(string version = "27.4.1", string date = "November 3, 2026") =>
        $"<html><head><title>Notes</title><script>var x = 'Version 9.9.9';</script></head><body><h2>Version&nbsp;<b>{version}</b></h2>"
        + $"<p><strong>Released on:</strong> {date}</p><p>Better.</p><h2>Version 27.3.19</h2><p>Released on: May 1, 2026</p></body></html>";

    // ---- reading and comparing ----

    [Theory]
    [InlineData("November 3, 2026")]
    [InlineData("Nov 3, 2026")]
    [InlineData("3 November 2026")]
    [InlineData("3rd Nov 2026.")]
    [InlineData("2026-11-03")]
    public void The_first_version_and_its_date_are_read(string date) =>
        Assert.Equal(new FirmwareRelease("27.4.1", new DateOnly(2026, 11, 3)), FirmwarePage.Parse(Page(date: date)));

    [Theory]
    [InlineData("")]
    [InlineData("<p>Nothing here</p>")]
    [InlineData("<h2>Version 27.4</h2><p>Released on: May 1, 2026</p>")]
    [InlineData("<h2>Version 27.4.1</h2><p>Soon.</p><h2>Version 27.3.19</h2><p>Released on: May 1, 2026</p>")] // no date: the older one is not taken
    [InlineData("<h2>Version 27.4.1</h2><p>Released on: 11/03/2026</p>")]
    [InlineData("<h2>Version 27.4.1</h2><p>Released on:</p>")]
    public void A_page_without_a_version_and_date_reads_as_nothing(string text) => Assert.Null(FirmwarePage.Parse(text));

    [Theory]
    [InlineData("27.3.19", "27.3.9", true)]
    [InlineData("27.3.9", "27.3.19", false)]
    [InlineData("27.3.19", "RBM 27.03.0019", false)]
    [InlineData("28.0.0", "RBM 27.03.0019", true)]
    [InlineData("27.3.19", "RBM 27.0A.0019", null)]
    [InlineData("27.3", "27.3.19", null)]
    [InlineData("27.3.19", null, null)]
    public void Versions_compare_number_by_number(string page, string? installed, bool? newer) =>
        Assert.Equal(newer, FirmwarePage.IsNewer(page, installed));

    // ---- the record ----

    [Fact]
    public void The_record_tells_missing_damaged_held_and_read_apart()
    {
        var store = new FirmwarePageStore(_dir);
        Assert.Equal(FirmwarePageFile.Missing, store.Load().State);
        var record = new FirmwarePageRecord(T, T, "27.4.1", new DateOnly(2026, 11, 3), "27.4.1", T);
        Assert.True(store.Save(record));
        Assert.Equal((FirmwarePageFile.Read, record), store.Load());
        using (File.Open(RecordPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(FirmwarePageFile.Unreadable, store.Load().State);
            Assert.False(store.Save(record));
        }

        foreach (string bad in new[] { "{", "null", "{}" })
        {
            File.WriteAllText(RecordPath, bad);
            Assert.Equal(FirmwarePageFile.Damaged, store.Load().State);
        }
    }

    // ---- due dates, back-off and telling ----

    private sealed class Fake : IFirmwarePageClient
    {
        public Func<CancellationToken, Task<FirmwarePageReply>> Answer = _ => Task.FromResult(new FirmwarePageReply(200, Page()));
        public int Requests, Disposed;

        public Task<FirmwarePageReply> GetAsync(CancellationToken ct)
        {
            Requests++;
            return Answer(ct);
        }

        public void Dispose() => Disposed++;
    }

    private sealed class Rig
    {
        public bool On = true, Eligible = true, CanTell = true;
        public int Asked;
        public string? Installed = "RBM 27.03.0019";
        public DateTimeOffset Now = T;
        public double Random = 0.5;
        public readonly Fake Client = new();
        public readonly List<FirmwarePageNews> Told = [];
        public readonly FirmwarePageLook Look;
        private readonly Queue<Action> _posted = new();
        public readonly CancellationTokenSource Exit = new();

        public Action? OnRandom;

        public Rig(string dir, ILog? log = null) => Look = new FirmwarePageLook(new FirmwarePageStore(dir), () => Client,
            a => { lock (_posted) _posted.Enqueue(a); }, () => { }, Told.Add, () => On, () => { Asked++; return Eligible; }, () => Installed, () => CanTell,
            log: log, now: () => Now, random: max => { OnRandom?.Invoke(); return max * Random; });

        /// <summary>One tick and its work off the UI thread; what that posts is left waiting.</summary>
        public void TickWithoutPosts()
        {
            Look.Tick(Exit.Token);
            Assert.True(Look.Running.Wait(TimeSpan.FromSeconds(10)));
        }

        /// <summary>One timer tick, and everything it starts.</summary>
        public void Tick()
        {
            Look.Tick(Exit.Token);
            Settle();
        }

        public void Settle()
        {
            while (true)
            {
                Assert.True(Look.Running.Wait(TimeSpan.FromSeconds(10)));
                Action next;
                lock (_posted)
                {
                    if (!_posted.TryDequeue(out next!)) return;
                }

                next();
            }
        }

        public void TickAt(DateTimeOffset at)
        {
            Now = at;
            Tick();
        }
    }

    private FirmwarePageRecord Saved() => new FirmwarePageStore(_dir).Load().Record!;

    private void Seed(FirmwarePageRecord r) => Assert.True(new FirmwarePageStore(_dir).Save(r));

    private static FirmwarePageRecord Due(DateTimeOffset at) => new(at, null, null, null, null, null);

    [Fact]
    public void Off_means_no_request_and_no_file()
    {
        var rig = new Rig(_dir) { On = false };
        rig.Tick();
        rig.TickAt(T.AddDays(30));
        Assert.Equal(0, rig.Client.Requests);
        Assert.False(File.Exists(RecordPath));
        Assert.Null(rig.Look.Status);
    }

    [Fact]
    public void The_first_look_is_at_a_random_moment_within_the_hour_then_weekly_across_restarts()
    {
        var rig = new Rig(_dir);
        rig.Tick();
        Assert.Equal(T.AddMinutes(30), Saved().NextDue);
        rig.TickAt(T.AddMinutes(29));
        Assert.Equal(0, rig.Client.Requests);
        rig.TickAt(T.AddMinutes(30));
        Assert.Equal((1, 1), (rig.Client.Requests, rig.Client.Disposed));
        var looked = T.AddMinutes(30);
        Assert.Equal(looked.AddDays(7).AddHours(12), Saved().NextDue);
        Assert.Equal(new FirmwarePageStatus(looked, "27.4.1", new DateOnly(2026, 11, 3), null), rig.Look.Status);

        var restarted = new Rig(_dir);
        restarted.TickAt(looked.AddDays(7));
        Assert.Equal(0, restarted.Client.Requests);
        restarted.TickAt(looked.AddDays(7).AddHours(12));
        Assert.Equal(1, restarted.Client.Requests);
    }

    [Fact]
    public void Off_and_on_again_never_brings_a_look_forward()
    {
        Seed(Due(T.AddDays(3)));
        var rig = new Rig(_dir);
        rig.Tick();
        rig.On = false;
        rig.Tick();
        rig.On = true;
        rig.Tick();
        Assert.Equal(T.AddDays(3), Saved().NextDue);
        Assert.Equal(0, rig.Client.Requests);
    }

    [Fact]
    public void Switched_on_after_a_long_time_off_waits_a_random_moment_again()
    {
        Seed(Due(T.AddDays(-30)));
        var rig = new Rig(_dir) { On = false };
        rig.Tick();
        rig.On = true;
        rig.Tick();
        Assert.Equal(0, rig.Client.Requests);
        Assert.Equal(T.AddMinutes(30), Saved().NextDue);
    }

    [Theory]
    [InlineData(403, null, 30)]
    [InlineData(429, null, 30)]
    [InlineData(429, 35, 35)]
    [InlineData(429, 90, 40)] // capped: a date more than 40 days ahead reads as a moved clock
    [InlineData(503, 20, 20)]
    public void A_refusal_waits_a_month_or_longer_when_asked(int status, int? retryDays, int days)
    {
        Seed(Due(T));
        var rig = new Rig(_dir);
        rig.Client.Answer = _ => Task.FromResult(new FirmwarePageReply(status, "no", retryDays is { } d ? TimeSpan.FromDays(d) : null));
        rig.Tick();
        Assert.Equal(T.AddDays(days), Saved().NextDue);
        Assert.Equal(T, Saved().FailingSince);
        rig.TickAt(T.AddDays(days).AddMinutes(-1));
        Assert.Equal(1, rig.Client.Requests);
    }

    [Theory]
    [InlineData(200, "<html><title>Just a moment...</title><script>window._cf_chl_opt={}</script></html>", false, 30)]
    [InlineData(200, "anything", true, 30)]
    [InlineData(200, "<p>moved around</p>", false, 7)]
    [InlineData(200, null, false, 7)] // too large
    [InlineData(500, "", false, 7)]
    public void A_challenge_waits_a_month_and_an_unreadable_page_a_week(int status, string? body, bool challenge, int days)
    {
        Seed(Due(T));
        var rig = new Rig(_dir) { Random = 0 };
        rig.Client.Answer = _ => Task.FromResult(new FirmwarePageReply(status, body, Challenge: challenge));
        rig.Tick();
        Assert.Equal(T.AddDays(days), Saved().NextDue);
        Assert.Equal(T, Saved().FailingSince);
        Assert.Empty(rig.Told);
    }

    [Fact]
    public void Failing_keeps_its_first_date_and_a_good_look_ends_it()
    {
        Seed(Due(T));
        var rig = new Rig(_dir) { Random = 0 };
        rig.Client.Answer = _ => throw new HttpRequestException("made up");
        rig.Tick();
        rig.TickAt(T.AddDays(7));
        Assert.Equal(T, Saved().FailingSince);
        rig.Client.Answer = _ => Task.FromResult(new FirmwarePageReply(200, Page()));
        rig.TickAt(T.AddDays(14));
        Assert.Null(Saved().FailingSince);
        Assert.Equal(T.AddDays(14), Saved().LastRead);
    }

    [Fact]
    public void Too_slow_is_a_failed_look_and_waits_a_week()
    {
        Seed(Due(T));
        var rig = new Rig(_dir) { Random = 0 };
        rig.Client.Answer = _ => throw new TaskCanceledException(); // the client's own time limit, not exit or switch off
        rig.Tick();
        Assert.Equal((T.AddDays(7), T), (Saved().NextDue!.Value, Saved().FailingSince!.Value));
    }

    [Fact]
    public void Nothing_is_asked_of_the_eligibility_check_while_the_installed_version_is_current()
    {
        Seed(new(T.AddDays(3), T, "27.3.19", new DateOnly(2026, 11, 3), null, null));
        var rig = new Rig(_dir);
        rig.Tick(); // reads the record
        int asked = rig.Asked;
        rig.Tick();
        Assert.Equal(asked, rig.Asked);
    }

    [Fact]
    public void The_balloon_click_reaches_a_running_Settings_window()
    {
        Assert.Equal("firmware", DeviceRequest.Parse(["--device", FirmwarePage.SettingsTarget]));
        Assert.Equal(new DeviceTarget(null, false, Firmware: true), DeviceRequest.Target(FirmwarePage.SettingsTarget));
        string path = Path.Combine(_dir, "device-request.txt");
        Assert.True(DeviceRequest.Hand(path, FirmwarePage.SettingsTarget));
        Assert.Equal(FirmwarePage.SettingsTarget, DeviceRequest.Take(path));
    }

    [Fact]
    public void A_newest_release_over_a_year_old_counts_as_failing_and_is_not_told()
    {
        Seed(Due(T));
        var rig = new Rig(_dir);
        rig.Client.Answer = _ => Task.FromResult(new FirmwarePageReply(200, Page("28.0.0", "December 1, 2025")));
        rig.Tick();
        Assert.Equal(T, Saved().FailingSince);
        Assert.Empty(rig.Told);
    }

    [Fact]
    public void A_clock_that_moved_far_means_a_week_from_now()
    {
        Seed(Due(T.AddDays(41)));
        var rig = new Rig(_dir);
        rig.Tick();
        Assert.Equal(T.AddDays(7), Saved().NextDue);
        Assert.Equal(0, rig.Client.Requests);
    }

    [Fact]
    public void A_clock_put_right_again_still_owes_the_date()
    {
        Seed(Due(T.AddDays(29)));
        var rig = new Rig(_dir);
        rig.TickAt(T.AddDays(-60));
        rig.TickAt(T);
        Assert.Equal(0, rig.Client.Requests);
        Assert.Equal(T.AddDays(29), Saved().NextDue);
        rig.TickAt(T.AddDays(29));
        Assert.Equal(1, rig.Client.Requests);
    }

    [Fact]
    public void A_date_from_a_clock_that_was_far_ahead_does_not_hold_forever()
    {
        Seed(Due(T.AddDays(400)));
        var rig = new Rig(_dir);
        rig.TickAt(T);
        rig.TickAt(T.AddDays(8));
        Assert.Equal(1, rig.Client.Requests);
        Assert.Null(Saved().Owed);
    }

    [Fact]
    public void A_damaged_record_counts_as_just_looked()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(RecordPath, "{");
        var rig = new Rig(_dir);
        rig.Tick();
        Assert.Equal(T.AddDays(7), Saved().NextDue);
        Assert.Equal(0, rig.Client.Requests);
    }

    [Fact]
    public void A_held_record_means_no_request_until_it_can_be_read()
    {
        Seed(Due(T));
        var rig = new Rig(_dir);
        using (File.Open(RecordPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            rig.Tick();
            Assert.Equal(0, rig.Client.Requests);
        }

        rig.Tick();
        Assert.Equal(1, rig.Client.Requests);
    }

    [Fact]
    public void A_record_that_cannot_be_written_means_no_request()
    {
        Seed(Due(T));
        var rig = new Rig(_dir);
        using (File.Open(RecordPath, FileMode.Open, FileAccess.Read, FileShare.Read)) // readable, not replaceable
        {
            rig.Tick();
            rig.Tick();
            Assert.Equal(0, rig.Client.Requests);
        }

        rig.Tick();
        Assert.Equal(1, rig.Client.Requests);
    }

    [Fact]
    public void An_answer_that_cannot_be_saved_is_saved_on_a_later_tick()
    {
        Seed(Due(T));
        var rig = new Rig(_dir);
        FileStream? held = null;
        rig.Client.Answer = _ =>
        {
            held = File.Open(RecordPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Task.FromResult(new FirmwarePageReply(403, null));
        };
        rig.Tick();
        held!.Dispose();
        rig.Tick();
        Assert.Equal(1, rig.Client.Requests);
        Assert.Equal(T.AddDays(30), Saved().NextDue);
    }

    [Fact]
    public void A_newer_version_is_told_once_and_marked_first()
    {
        Seed(Due(T));
        var rig = new Rig(_dir);
        rig.Tick();
        Assert.Equal(new FirmwarePageNews("27.4.1", "27.3.19"), Assert.Single(rig.Told));
        Assert.Equal("27.4.1", Saved().Told);
        rig.TickAt(T.AddDays(8));
        var restarted = new Rig(_dir) { Now = T.AddDays(9) };
        restarted.Tick(); // reads the record
        restarted.Tick(); // and would tell here
        Assert.Equal(2, rig.Client.Requests);
        Assert.Single(rig.Told);
        Assert.Empty(restarted.Told);
    }

    [Fact]
    public void A_version_that_cannot_be_marked_is_not_told_yet()
    {
        Seed(new FirmwarePageRecord(T.AddDays(5), T, "27.4.1", DateOnly.FromDateTime(T.AddDays(-30).UtcDateTime), null, null));
        var rig = new Rig(_dir);
        using (File.Open(RecordPath, FileMode.Open, FileAccess.Read, FileShare.Read)) // readable, not replaceable
        {
            rig.Tick();
            rig.Tick();
            Assert.Empty(rig.Told);
        }

        rig.Tick();
        Assert.Single(rig.Told);
        Assert.Equal(0, rig.Client.Requests);
    }

    [Theory]
    [InlineData("RBM 27.04.0001")]
    [InlineData("RBM 28.00.0000")]
    [InlineData(null)]
    public void Nothing_is_told_unless_newer_than_the_installed_version(string? installed)
    {
        Seed(Due(T));
        var rig = new Rig(_dir) { Installed = installed };
        rig.Tick();
        Assert.Empty(rig.Told);
        Assert.Null(Saved().Told);
    }

    [Fact]
    public void With_no_icon_the_version_is_not_marked_and_is_told_later()
    {
        Seed(Due(T));
        var rig = new Rig(_dir) { CanTell = false };
        rig.Tick();
        Assert.Null(Saved().Told);
        rig.CanTell = true;
        rig.Tick();
        Assert.Single(rig.Told);
    }

    [Fact]
    public void Held_or_unknown_mouse_means_no_look_and_no_balloon_until_later()
    {
        Seed(Due(T));
        var rig = new Rig(_dir) { Eligible = false };
        rig.Tick();
        rig.Tick();
        Assert.Equal((0, T), (rig.Client.Requests, Saved().NextDue!.Value));
        Assert.Empty(rig.Told);
        rig.Eligible = true;
        rig.Tick();
        Assert.Single(rig.Told);
    }

    [Fact]
    public void Let_go_while_the_request_runs_means_no_balloon_until_taken_back()
    {
        Seed(Due(T));
        var rig = new Rig(_dir);
        rig.Client.Answer = _ => { rig.Eligible = false; return Task.FromResult(new FirmwarePageReply(200, Page())); };
        rig.Tick();
        Assert.Empty(rig.Told);
        rig.Eligible = true;
        rig.Tick();
        Assert.Single(rig.Told);
    }

    [Fact]
    public void Never_two_looks_at_once_and_switching_off_cancels_without_a_balloon()
    {
        Seed(Due(T));
        var rig = new Rig(_dir);
        var started = new ManualResetEventSlim();
        rig.Client.Answer = async ct =>
        {
            started.Set();
            await Task.Delay(Timeout.Infinite, ct);
            return new FirmwarePageReply(200, Page());
        };
        rig.Look.Tick(rig.Exit.Token);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        rig.Now = T.AddDays(60);
        rig.Look.Tick(rig.Exit.Token);
        rig.On = false;
        rig.Look.Tick(rig.Exit.Token);
        rig.Settle();
        Assert.Equal(1, rig.Client.Requests);
        Assert.Empty(rig.Told);
        Assert.Null(Saved().FailingSince);
    }

    [Fact]
    public void Exit_cancels_a_running_request_and_records_no_failure()
    {
        Seed(Due(T));
        var rig = new Rig(_dir);
        var started = new ManualResetEventSlim();
        rig.Client.Answer = async ct =>
        {
            started.Set();
            await Task.Delay(Timeout.Infinite, ct);
            return new FirmwarePageReply(200, Page());
        };
        rig.Look.Tick(rig.Exit.Token);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        rig.Exit.Cancel();
        rig.Settle();
        Assert.Null(Saved().FailingSince);
        Assert.Equal(1, rig.Client.Disposed);
    }

    // ---- the HTTP client, against an in-process handler: nothing leaves the test ----

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public readonly List<(Uri Uri, List<string> Headers)> Seen = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.RequestUri!, request.Headers.Select(h => $"{h.Key}: {string.Join(" ", h.Value)}").ToList()));
            return answer(request, ct);
        }
    }

    private static Stub Answers(params HttpResponseMessage[] replies)
    {
        var queue = new Queue<HttpResponseMessage>(replies);
        return new Stub((_, _) => Task.FromResult(queue.Dequeue()));
    }

    private static HttpResponseMessage Redirect(string to, HttpStatusCode code = HttpStatusCode.Found)
    {
        var r = new HttpResponseMessage(code);
        r.Headers.Location = new Uri(to, UriKind.RelativeOrAbsolute);
        return r;
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static async Task<FirmwarePageReply> Get(Stub stub, TimeSpan? limit = null, CancellationToken ct = default)
    {
        using var client = new FirmwarePageClient("1.1.63", stub, limit);
        return await client.GetAsync(ct);
    }

    [Fact]
    public async Task The_request_is_the_one_page_with_only_the_name_and_version()
    {
        var stub = Answers(Redirect("/hc/en-us/other"), Redirect("https://support.logi.com/last", HttpStatusCode.PermanentRedirect), Ok("hello"));
        var reply = await Get(stub);
        Assert.Equal((200, "hello"), (reply.Status, reply.Body));
        Assert.Equal(
            [FirmwarePage.Url, "https://support.logi.com/hc/en-us/other", "https://support.logi.com/last"],
            stub.Seen.Select(s => s.Uri.AbsoluteUri));
        Assert.All(stub.Seen, s => Assert.Equal("User-Agent: Slender/1.1.63", Assert.Single(s.Headers)));
        Assert.Equal("https://support.logi.com/hc/en-sg/articles/34173840299031-MX-Master-4-Firmware-Release-Notes", FirmwarePage.Url);
    }

    [Theory]
    [InlineData("https://example.com/x")]
    [InlineData("https://support.logi.com.example.com/x")]
    [InlineData("http://support.logi.com/x")]
    [InlineData("https://support.logi.com:8443/x")]
    public async Task A_redirect_elsewhere_is_not_followed(string to)
    {
        var stub = Answers(Redirect(to), Ok("never"));
        var reply = await Get(stub);
        Assert.Equal((302, (string?)null), (reply.Status, reply.Body));
        Assert.Single(stub.Seen);
    }

    [Fact]
    public Task A_redirect_with_a_user_name_in_it_is_not_followed() =>
        A_redirect_elsewhere_is_not_followed(new UriBuilder("https", "support.logi.com") { UserName = "u", Path = "x" }.Uri.AbsoluteUri);

    [Fact]
    public async Task A_fourth_redirect_is_refused()
    {
        var stub = Answers(Redirect("/1"), Redirect("/2"), Redirect("/3"), Redirect("/4"), Ok("never"));
        Assert.Null((await Get(stub)).Body);
        Assert.Equal(4, stub.Seen.Count);
    }

    /// <summary>A body of the given length that does not say how long it is.</summary>
    private sealed class Endless(long length) : Stream
    {
        public long Given;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Given; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = (int)Math.Min(count, length - Given);
            buffer.AsSpan(offset, n).Fill((byte)'a');
            Given += n;
            return n;
        }
    }

    [Theory]
    [InlineData(FirmwarePageClient.MaxBytes, true)]
    [InlineData(FirmwarePageClient.MaxBytes + 1, false)]
    [InlineData(50L * 1024 * 1024, false)]
    public async Task The_body_is_cut_off_at_two_megabytes(long length, bool read)
    {
        var body = new Endless(length);
        var content = new StreamContent(body);
        var stub = Answers(new HttpResponseMessage { Content = content });
        Assert.Null(content.Headers.ContentLength); // the reply does not say how long it is
        var reply = await Get(stub);
        Assert.Equal(read, reply.Body is not null);
        Assert.True(body.Given <= FirmwarePageClient.MaxBytes + 81920);
        Assert.Equal(2 * 1024 * 1024, FirmwarePageClient.MaxBytes);
    }

    private sealed class Stalled : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    [Fact]
    public async Task One_time_limit_covers_headers_and_body()
    {
        var limit = TimeSpan.FromMilliseconds(200);
        var noHeaders = new Stub(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return Ok(""); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Get(noHeaders, limit).WaitAsync(TimeSpan.FromSeconds(10)));
        var noBody = Answers(new HttpResponseMessage { Content = new StreamContent(new Stalled()) });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Get(noBody, limit).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(TimeSpan.FromSeconds(15), FirmwarePageClient.Limit);
    }

    [Fact]
    public async Task Refusals_and_retry_after_are_passed_on()
    {
        var soon = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("slow down") };
        soon.Headers.RetryAfter = new(TimeSpan.FromHours(5));
        var reply = await Get(Answers(soon));
        Assert.Equal((429, (TimeSpan?)TimeSpan.FromHours(5)), (reply.Status, reply.RetryAfter));

        var dated = new HttpResponseMessage(HttpStatusCode.Forbidden);
        dated.Headers.RetryAfter = new(DateTimeOffset.UtcNow.AddDays(3));
        dated.Headers.Add("cf-mitigated", "challenge");
        reply = await Get(Answers(dated));
        Assert.Equal((403, true), (reply.Status, reply.Challenge));
        Assert.InRange(reply.RetryAfter!.Value.TotalDays, 2.9, 3.0);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    public async Task A_refusal_is_passed_on_without_waiting_for_its_body(int status)
    {
        var stub = Answers(new HttpResponseMessage((HttpStatusCode)status) { Content = new StreamContent(new Stalled()) });
        var reply = await Get(stub, TimeSpan.FromSeconds(5));
        Assert.Equal((status, (string?)null), (reply.Status, reply.Body));
    }

    [Fact]
    public void The_real_handler_keeps_no_cookies_sends_no_credentials_and_follows_nothing()
    {
        using var handler = FirmwarePageClient.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Null(handler.Credentials);
        Assert.Null(handler.DefaultProxyCredentials);
        Assert.False(handler.PreAuthenticate);
        Assert.Null(handler.ActivityHeadersPropagator); // no trace header
    }

    // ---- unlikely branches ----

    // Each would read as a release if the unclosed part were taken as text.
    [Theory]
    [InlineData("Version 27.4.1 < Released on: May 1, 2026")]
    [InlineData("Version 27.4.1 <script> Released on: May 1, 2026")]
    [InlineData("Version 27.4.1 <style> Released on: May 1, 2026")]
    public void Nothing_after_an_unclosed_tag_is_read(string html) => Assert.Null(FirmwarePage.Parse(html));

    [Fact]
    public void Text_inside_a_style_does_not_count() =>
        Assert.Equal("27.4.1", FirmwarePage.Parse("<style>Version 9.9.9 Released on: May 2, 2026</style>" + Page())?.Version);

    [Fact]
    public void An_unexpected_failure_is_logged_and_a_later_tick_looks_again()
    {
        var log = new ListLog();
        var rig = new Rig(_dir, log) { OnRandom = () => throw new InvalidOperationException("boom") };
        rig.Tick();
        Assert.Equal("firmware page look failed", Assert.Single(log.Errors));

        rig.OnRandom = null;
        rig.Tick();
        Assert.Equal(T.AddMinutes(30), Saved().NextDue);
    }

    [Fact]
    public void A_tick_after_exit_starts_nothing()
    {
        var rig = new Rig(_dir);
        rig.Exit.Cancel();
        rig.Tick();
        Assert.Equal(0, rig.Asked);
        Assert.Same(Task.CompletedTask, rig.Look.Running);
    }

    [Fact]
    public void Switched_off_before_the_balloon_is_shown_means_no_balloon()
    {
        Seed(new FirmwarePageRecord(T.AddDays(3), T, "27.4.1", new DateOnly(2026, 11, 3), null, null));
        var rig = new Rig(_dir);
        rig.Tick(); // reads the record
        rig.TickWithoutPosts();
        Assert.Equal("27.4.1", Saved().Told); // marked, the balloon still only posted
        rig.On = false;
        rig.Settle();
        Assert.Empty(rig.Told);
    }
}
