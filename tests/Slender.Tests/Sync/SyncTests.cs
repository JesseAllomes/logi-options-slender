using System.Text;
using System.Threading.Channels;
using Slender.Engine;
using Slender.Engine.Config;
using Slender.Sync;
using Slender.Tray;

namespace Slender.Tests.Sync;

public sealed class FakeAuth : ISyncAuth
{
    public SyncAccount? Account { get; set; } = new("acct-1", "me@outlook.com");

    public Task<SyncAccount?> GetAccountAsync(CancellationToken ct) => Task.FromResult(Account);

    public Task<SyncAccount> SignInAsync(CancellationToken ct) => Task.FromResult(Account ??= new SyncAccount("acct-1", "me@outlook.com"));

    public Task SignOutAsync(CancellationToken ct)
    {
        Account = null;
        return Task.CompletedTask;
    }

    public Task<string> GetTokenAsync(CancellationToken ct) => Task.FromResult("token");
}

public sealed class FakeGraph : ISyncGraph
{
    private int _version;

    public RemoteFile? Remote { get; private set; }

    public Dictionary<string, byte[]> Backups { get; } = [];

    public bool Offline { get; set; }

    public int Puts { get; private set; }

    public Action? OnBackup { get; set; }

    public void Reset() => Remote = null;

    public void SetRemote(string text)
    {
        Remote = new RemoteFile("etag-" + ++_version, Encoding.UTF8.GetBytes(text));
    }

    public Task<RemoteFile?> GetConfigAsync(CancellationToken ct)
    {
        if (Offline)
        {
            throw new SyncOfflineException(new HttpRequestException("down"));
        }

        return Task.FromResult(Remote);
    }

    public Task<string> PutConfigAsync(byte[] content, string? ifMatchETag, CancellationToken ct)
    {
        if (Offline)
        {
            throw new SyncOfflineException(new HttpRequestException("down"));
        }

        if (ifMatchETag is not null && Remote?.ETag != ifMatchETag)
        {
            throw new SyncPreconditionFailedException();
        }

        Puts++;
        Remote = new RemoteFile("etag-" + ++_version, content);
        return Task.FromResult(Remote.ETag);
    }

    public Task PutBackupAsync(string fileName, byte[] content, CancellationToken ct)
    {
        Backups[fileName] = content;
        OnBackup?.Invoke();
        return Task.CompletedTask;
    }
}

public sealed class FakeFile : IConfigFile
{
    public byte[]? Content { get; set; }

    public byte[]? Read() => Content;

    public void Write(byte[] content) => Content = content;

    public void Set(string text) => Content = Encoding.UTF8.GetBytes(text);

    public string? Text => Content is null ? null : Encoding.UTF8.GetString(Content);
}

public sealed class FakeMark : IRestoredMark
{
    public string? Value { get; set; }

    public string? Read() => Value;

    public void Clear(string seen)
    {
        if (Value == seen) Value = null;
    }
}

public sealed class SyncDecisionTests
{
    private static SyncManifest Synced(string hash = "H1", string etag = "E1") => new() { LastSyncedHash = hash, RemoteETag = etag };

    [Fact]
    public void Neither_changed_does_nothing() =>
        Assert.Equal(SyncAction.None, SyncDecision.Decide("H1", "E1", Synced()));

    [Fact]
    public void Remote_newer_and_local_unchanged_pulls() =>
        Assert.Equal(SyncAction.Pull, SyncDecision.Decide("H1", "E2", Synced()));

    [Fact]
    public void Local_changed_and_remote_unchanged_pushes() =>
        Assert.Equal(SyncAction.Push, SyncDecision.Decide("H2", "E1", Synced()));

    [Fact]
    public void Both_changed_is_a_conflict() =>
        Assert.Equal(SyncAction.Conflict, SyncDecision.Decide("H2", "E2", Synced()));

    [Fact]
    public void No_remote_pushes_local() =>
        Assert.Equal(SyncAction.Push, SyncDecision.Decide("H1", null, new SyncManifest()));

    [Fact]
    public void No_local_file_pulls() =>
        Assert.Equal(SyncAction.Pull, SyncDecision.Decide(null, "E1", new SyncManifest()));

    [Fact]
    public void First_sync_with_both_sides_is_a_conflict() =>
        Assert.Equal(SyncAction.Conflict, SyncDecision.Decide("H1", "E1", new SyncManifest()));
}

public sealed class SyncManifestTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "slender-sync-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void Manifest_round_trips()
    {
        string path = Path.Combine(_dir, "sync.json");
        var m = new SyncManifest
        {
            AccountId = "a",
            RemoteETag = "e",
            LastSyncedHash = "h",
            LastSyncedUtc = new DateTimeOffset(2026, 10, 15, 1, 2, 3, TimeSpan.Zero),
            ConflictNotice = "n",
        };
        m.Save(path);

        SyncManifest back = SyncManifest.Load(path);
        Assert.Equal("a", back.AccountId);
        Assert.Equal("e", back.RemoteETag);
        Assert.Equal("h", back.LastSyncedHash);
        Assert.Equal(m.LastSyncedUtc, back.LastSyncedUtc);
        Assert.Equal("n", back.ConflictNotice);
    }

    [Fact]
    public void Missing_or_corrupt_manifest_is_empty()
    {
        string path = Path.Combine(_dir, "sync.json");
        Assert.Null(SyncManifest.Load(path).LastSyncedHash);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(path, "{ not json");
        Assert.Null(SyncManifest.Load(path).LastSyncedHash);
    }

    [Fact]
    public void Missing_client_id_means_not_configured()
    {
        Directory.CreateDirectory(_dir);
        Assert.False(SyncSettings.Load(_dir).IsConfigured);

        File.WriteAllText(Path.Combine(_dir, SyncSettings.FileName), "{ \"clientId\": \"\" }");
        Assert.False(SyncSettings.Load(_dir).IsConfigured);

        File.WriteAllText(Path.Combine(_dir, SyncSettings.FileName), "{ \"clientId\": \"not-a-guid\" }");
        Assert.False(SyncSettings.Load(_dir).IsConfigured);

        File.WriteAllText(Path.Combine(_dir, SyncSettings.FileName), "{ \"clientId\": \"11111111-2222-3333-4444-555555555555\", \"updateSource\": \"C:\\\\feed\" }");
        SyncSettings ok = SyncSettings.Load(_dir);
        Assert.True(ok.IsConfigured);
        Assert.Equal("C:\\feed", ok.UpdateSource);
    }

    [Fact]
    public async Task Unconfigured_service_reports_not_configured_and_never_touches_anything()
    {
        var file = new FileConfigFile(Path.Combine(_dir, "config.json"));
        var svc = new SyncService(new SyncSettings(null, null), null, null, file, Path.Combine(_dir, "sync.json"), JsonConfigStore.CanUse);

        Assert.False(svc.IsConfigured);
        Assert.Null(await svc.GetAccountAsync());
        Assert.Equal(SyncOutcome.NotConfigured, (await svc.SyncNowAsync()).Outcome);
        Assert.Equal(SyncOutcome.NotConfigured, (await svc.SignInAsync()).Outcome);
        Assert.False(File.Exists(Path.Combine(_dir, "sync.json")));
    }

    [Fact]
    public void A_held_settings_file_is_not_taken_for_a_missing_one()
    {
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "config.json");
        var file = new FileConfigFile(path);
        Assert.Null(file.Read());
        File.WriteAllText(path, "{}");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.Throws<IOException>(() => file.Read());
        Assert.Equal(2, file.Read()!.Length);
    }

    [Fact]
    public void Manifest_save_retries_while_the_file_is_briefly_locked()
    {
        string dir = Path.Combine(Path.GetTempPath(), "slender-sync-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(dir, "sync.json");
            new SyncManifest { RemoteETag = "old" }.Save(path);

            var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            int waits = 0;

            // Let go inside the wait step, so no clock decides whether the lock outlives the tries.
            new SyncManifest { RemoteETag = "new" }.Save(path, _ => { waits++; held.Dispose(); });

            Assert.True(waits >= 1, "the first try was refused");
            Assert.Equal("new", SyncManifest.Load(path).RemoteETag);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Manifest_save_gives_up_when_the_file_stays_locked()
    {
        string dir = Path.Combine(Path.GetTempPath(), "slender-sync-test-" + Guid.NewGuid().ToString("N"));
        FileStream? held = null;
        try
        {
            string path = Path.Combine(dir, "sync.json");
            new SyncManifest { RemoteETag = "old" }.Save(path);
            held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            Exception? error = Record.Exception(() => new SyncManifest { RemoteETag = "new" }.Save(path));

            Assert.True(error is IOException or UnauthorizedAccessException, "expected IOException or UnauthorizedAccessException but got " + (error?.GetType().Name ?? "no exception"));
        }
        finally
        {
            held?.Dispose();
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}

public sealed class SyncServiceTests : IDisposable
{
    private const string Mine = "{\"version\":2,\"profiles\":[],\"who\":\"mine\"}";
    private const string Theirs = "{\"version\":2,\"profiles\":[],\"who\":\"theirs\"}";
    private const string UnknownAction = "{\"version\":2,\"profiles\":[{\"bindings\":{\"0x00C3\":{\"type\":\"fromANewerSlender\"}}}]}";

    private static readonly string NewerVersion = $"{{\"version\":{SlenderConfig.CurrentVersion + 1},\"profiles\":[]}}";

    public static TheoryData<string> NotUsable => new() { UnknownAction, NewerVersion };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "slender-sync-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAuth _auth = new();
    private readonly FakeGraph _graph = new();
    private readonly FakeFile _file = new();
    private readonly DateTimeOffset _now = new(2026, 10, 15, 10, 15, 0, TimeSpan.Zero);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private string ManifestPath => Path.Combine(_dir, "sync.json");

    private SyncService Create() => new(
        new SyncSettings("11111111-2222-3333-4444-555555555555", null), _auth, _graph, _file, ManifestPath, JsonConfigStore.CanUse, () => _now);

    [Fact]
    public async Task Signed_out_does_nothing()
    {
        _auth.Account = null;
        _file.Set(Mine);
        Assert.Equal(SyncOutcome.NotSignedIn, (await Create().SyncNowAsync()).Outcome);
        Assert.Null(_graph.Remote);
    }

    [Fact]
    public async Task First_sync_with_empty_cloud_pushes()
    {
        _file.Set(Mine);
        SyncResult r = await Create().SyncNowAsync();
        Assert.Equal(SyncOutcome.Pushed, r.Outcome);
        Assert.Equal(Mine, Encoding.UTF8.GetString(_graph.Remote!.Content));
        Assert.Equal(_now, SyncManifest.Load(ManifestPath).LastSyncedUtc);
    }

    [Fact]
    public async Task Fresh_pc_takes_the_cloud_copy()
    {
        _graph.SetRemote(Theirs);
        SyncResult r = await Create().SyncNowAsync();
        Assert.Equal(SyncOutcome.Pulled, r.Outcome);
        Assert.Equal(Theirs, _file.Text);
    }

    [Fact]
    public async Task Remote_newer_and_local_unchanged_pulls()
    {
        _file.Set(Mine);
        SyncService svc = Create();
        await svc.SyncNowAsync();
        _graph.SetRemote(Theirs);

        SyncResult r = await svc.SyncNowAsync();
        Assert.Equal(SyncOutcome.Pulled, r.Outcome);
        Assert.Equal(Theirs, _file.Text);

        Assert.Equal(SyncOutcome.UpToDate, (await svc.SyncNowAsync()).Outcome);
    }

    [Fact]
    public async Task Local_changed_and_remote_unchanged_pushes()
    {
        _file.Set(Mine);
        SyncService svc = Create();
        await svc.SyncNowAsync();
        _file.Set(Mine.Replace("mine", "edited"));

        Assert.Equal(SyncOutcome.Pushed, (await svc.SyncNowAsync()).Outcome);
        Assert.Contains("edited", Encoding.UTF8.GetString(_graph.Remote!.Content));
        Assert.Empty(_graph.Backups);
    }

    [Fact]
    public async Task Both_changed_keeps_local_backs_up_remote_and_leaves_a_notice()
    {
        _file.Set(Mine);
        SyncService svc = Create();
        await svc.SyncNowAsync();
        _graph.SetRemote(Theirs);
        _file.Set(Mine.Replace("mine", "local-edit"));

        SyncResult r = await svc.SyncNowAsync();
        Assert.Equal(SyncOutcome.ConflictKeptLocal, r.Outcome);
        Assert.Equal("Settings were changed on another PC; kept this PC's version.", r.Message);
        Assert.Contains("local-edit", _file.Text);
        Assert.Contains("local-edit", Encoding.UTF8.GetString(_graph.Remote!.Content));

        KeyValuePair<string, byte[]> backup = Assert.Single(_graph.Backups);
        Assert.Equal("config.conflict-20261015T101500Z.json", backup.Key);
        Assert.Equal(Theirs, Encoding.UTF8.GetString(backup.Value));
        Assert.Equal(SyncService.ConflictMessage, svc.Manifest.ConflictNotice);

        svc.DismissConflictNotice();
        Assert.Null(svc.Manifest.ConflictNotice);
    }

    [Fact]
    public async Task Identical_content_on_both_sides_is_adopted_without_a_conflict()
    {
        _file.Set(Mine);
        _graph.SetRemote(Mine);
        SyncResult r = await Create().SyncNowAsync();
        Assert.Equal(SyncOutcome.UpToDate, r.Outcome);
        Assert.Empty(_graph.Backups);
        Assert.Equal(0, _graph.Puts);
    }

    [Fact]
    public async Task Offline_is_reported_and_changes_nothing()
    {
        _file.Set(Mine);
        _graph.Offline = true;
        SyncResult r = await Create().SyncNowAsync();
        Assert.Equal(SyncOutcome.Offline, r.Outcome);
        Assert.Equal(Mine, _file.Text);
        Assert.False(File.Exists(ManifestPath));
    }

    [Fact]
    public async Task Unreadable_remote_is_not_pulled_over_local()
    {
        _graph.SetRemote("not json at all");
        _file.Content = null;
        SyncResult r = await Create().SyncNowAsync();
        Assert.Equal(SyncOutcome.Failed, r.Outcome);
        Assert.Null(_file.Content);
    }

    [Fact]
    public async Task Unreadable_remote_is_backed_up_and_replaced_as_before()
    {
        _graph.SetRemote("not json at all");
        _file.Set(Mine);
        Assert.Equal(SyncOutcome.ConflictKeptLocal, (await Create().SyncNowAsync()).Outcome);
        Assert.Equal("not json at all", Encoding.UTF8.GetString(Assert.Single(_graph.Backups).Value));
        Assert.Equal(Mine, Encoding.UTF8.GetString(_graph.Remote!.Content));
    }

    [Theory]
    [MemberData(nameof(NotUsable))]
    public async Task Settings_this_build_cannot_use_are_not_pulled_and_never_pushed_over(string newer)
    {
        _file.Set(Mine);
        SyncService svc = Create();
        await svc.SyncNowAsync();
        string manifest = File.ReadAllText(ManifestPath);
        _graph.SetRemote(newer);

        await RefusedAsync(Mine);
        await RefusedAsync(Mine);
        string edited = Mine.Replace("mine", "edited");
        _file.Set(edited);
        await RefusedAsync(edited);
        await RefusedAsync(edited);

        async Task RefusedAsync(string local)
        {
            SyncResult r = await svc.SyncNowAsync();
            Assert.Equal(SyncOutcome.Failed, r.Outcome);
            Assert.Equal(SyncService.RemoteNotUsableMessage, r.Message);
            Assert.Equal(local, _file.Text);
            Assert.Equal(newer, Encoding.UTF8.GetString(_graph.Remote!.Content));
            Assert.Equal(1, _graph.Puts); // the first sync
            Assert.Empty(_graph.Backups);
            Assert.Equal(manifest, File.ReadAllText(ManifestPath));
        }
    }

    [Theory]
    [MemberData(nameof(NotUsable))]
    public async Task A_fresh_pc_does_not_take_settings_it_cannot_use(string newer)
    {
        _graph.SetRemote(newer);
        SyncService svc = Create();
        Assert.Equal(SyncOutcome.Failed, (await svc.SyncNowAsync()).Outcome);
        Assert.Null(_file.Content);

        _file.Set(Mine); // the first settings saved here do not go over them either
        Assert.Equal(SyncOutcome.Failed, (await svc.SyncNowAsync()).Outcome);
        Assert.Equal(newer, Encoding.UTF8.GetString(_graph.Remote!.Content));
        Assert.Equal(0, _graph.Puts);
        Assert.Empty(_graph.Backups);
    }

    [Theory]
    [MemberData(nameof(NotUsable))]
    public async Task The_same_unusable_file_on_both_sides_is_not_pushed_over_later(string newer)
    {
        _file.Set(newer);
        _graph.SetRemote(newer);
        SyncService svc = Create();
        Assert.Equal(SyncOutcome.Failed, (await svc.SyncNowAsync()).Outcome);
        Assert.False(File.Exists(ManifestPath));

        _file.Set(Mine); // moved aside at the start, and defaults saved
        Assert.Equal(SyncOutcome.Failed, (await svc.SyncNowAsync()).Outcome);
        Assert.Equal(newer, Encoding.UTF8.GetString(_graph.Remote!.Content));
        Assert.Equal(0, _graph.Puts);
    }

    [Fact]
    public async Task Settings_with_a_BOM_are_pulled_and_a_BOM_does_not_hide_unusable_ones()
    {
        _file.Set(Mine);
        SyncService svc = Create();
        await svc.SyncNowAsync();

        _graph.SetRemote("\uFEFF" + NewerVersion);
        Assert.Equal(SyncService.RemoteNotUsableMessage, (await svc.SyncNowAsync()).Message);
        Assert.Equal(Mine, _file.Text);

        _graph.SetRemote("\uFEFF" + Theirs);
        Assert.Equal(SyncOutcome.Pulled, (await svc.SyncNowAsync()).Outcome);
        Assert.Equal(_graph.Remote!.Content, _file.Content);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("")]
    [InlineData(UnknownAction)]
    public async Task A_local_file_that_cannot_be_used_is_not_pushed(string broken)
    {
        _file.Set(broken);
        SyncService svc = Create();
        SyncResult first = await svc.SyncNowAsync(); // nothing in the cloud yet
        Assert.Equal(SyncOutcome.Failed, first.Outcome);
        Assert.Equal(SyncService.LocalNotUsableMessage, first.Message);
        Assert.Null(_graph.Remote);

        _graph.SetRemote(Theirs); // both sides
        Assert.Equal(SyncOutcome.Failed, (await svc.SyncNowAsync()).Outcome);
        Assert.Equal(Theirs, Encoding.UTF8.GetString(_graph.Remote!.Content));
        Assert.Equal(broken, _file.Text);
        Assert.Equal(0, _graph.Puts);
        Assert.Empty(_graph.Backups);
        Assert.False(File.Exists(ManifestPath));
    }

    [Fact]
    public async Task Sign_out_clears_the_baseline_but_not_the_files()
    {
        _file.Set(Mine);
        SyncService svc = Create();
        await svc.SyncNowAsync();
        await svc.SignOutAsync();

        Assert.Null(await svc.GetAccountAsync());
        Assert.Null(svc.Manifest.LastSyncedHash);
        Assert.Equal(Mine, _file.Text);
        Assert.NotNull(_graph.Remote);
    }

    [Fact]
    public async Task A_different_account_starts_from_scratch()
    {
        _file.Set(Mine);
        SyncService svc = Create();
        await svc.SyncNowAsync();

        _auth.Account = new SyncAccount("acct-2", "other@outlook.com");
        // New account, empty cloud: pushes rather than treating the old eTag as a baseline.
        _graph.Reset();
        Assert.Equal(SyncOutcome.Pushed, (await svc.SyncNowAsync()).Outcome);
        Assert.Equal("acct-2", svc.Manifest.AccountId);
    }
}

/// <summary>Sync while config.restored is there: the file was put back (or started from defaults) and has not been compared yet.</summary>
public sealed class SyncRestoredTests : IDisposable
{
    private const string Old = "{\"version\":2,\"profiles\":[],\"who\":\"old\"}";
    private const string Edited = "{\"version\":2,\"profiles\":[],\"who\":\"edited\"}";
    private const string Theirs = "{\"version\":2,\"profiles\":[],\"who\":\"theirs\"}";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "slender-sync-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAuth _auth = new();
    private readonly FakeGraph _graph = new();
    private readonly FakeFile _file = new();
    private readonly FakeMark _mark = new();
    private readonly DateTimeOffset _now = new(2026, 10, 15, 10, 15, 0, TimeSpan.Zero);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private string ManifestPath => Path.Combine(_dir, "sync.json");

    private SyncService Create(IConfigFile? file = null, IRestoredMark? mark = null) => new(
        new SyncSettings("11111111-2222-3333-4444-555555555555", null), _auth, _graph, file ?? _file, ManifestPath, JsonConfigStore.CanUse, () => _now, mark ?? _mark);

    private static string HashOf(string text) => SyncManifest.Hash(Encoding.UTF8.GetBytes(text));

    private string Cloud => Encoding.UTF8.GetString(_graph.Remote!.Content);

    private string[] Backed => _graph.Backups.Values.Select(Encoding.UTF8.GetString).ToArray();

    private void PutBack(string text)
    {
        _file.Set(text);
        _mark.Value = HashOf(text);
    }

    [Fact]
    public async Task Cloud_missing_is_pushed_and_the_mark_goes()
    {
        PutBack(Old);

        Assert.Equal(SyncOutcome.Pushed, (await Create().SyncNowAsync()).Outcome);
        Assert.Equal(Old, Cloud);
        Assert.Null(_mark.Value);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"version\":99,\"profiles\":[]}")]
    public async Task A_cloud_copy_that_cannot_be_used_keeps_the_mark_and_moves_nothing(string cloud)
    {
        _graph.SetRemote(cloud);
        PutBack(Old);

        SyncResult r = await Create().SyncNowAsync();

        Assert.Equal(SyncOutcome.Failed, r.Outcome);
        Assert.Equal(cloud, Cloud);
        Assert.Equal(Old, _file.Text);
        Assert.NotNull(_mark.Value);
    }

    [Fact]
    public async Task Same_content_is_in_sync_and_the_mark_goes()
    {
        _graph.SetRemote(Old);
        PutBack(Old);

        Assert.Equal(SyncOutcome.UpToDate, (await Create().SyncNowAsync()).Outcome);
        Assert.Equal(0, _graph.Puts);
        Assert.Null(_mark.Value);
    }

    [Theory]
    [InlineData(false)] // no baseline
    [InlineData(true)] // the manifest says only this side changed
    public async Task A_file_unchanged_since_it_was_put_back_takes_the_cloud_copy(bool synced)
    {
        _graph.SetRemote(Theirs);
        if (synced)
        {
            new SyncManifest { AccountId = "acct-1", RemoteETag = _graph.Remote!.ETag, LastSyncedHash = HashOf(Theirs) }.Save(ManifestPath);
        }

        PutBack(Old);

        Assert.Equal(SyncOutcome.Pulled, (await Create().SyncNowAsync()).Outcome);
        Assert.Equal(Theirs, _file.Text);
        Assert.Equal(Theirs, Cloud);
        Assert.Equal(Old, Assert.Single(Backed)); // nothing is lost either way
        Assert.Null(_mark.Value);
    }

    [Fact]
    public async Task An_edit_saved_while_the_backup_goes_up_is_not_written_over()
    {
        _graph.SetRemote(Theirs);
        PutBack(Old);
        _graph.OnBackup = () => _file.Set(Edited);

        Assert.Equal(SyncOutcome.Failed, (await Create().SyncNowAsync()).Outcome);
        Assert.Equal(Edited, _file.Text);
        Assert.Equal(Theirs, Cloud);
        Assert.NotNull(_mark.Value);

        _graph.OnBackup = null;
        Assert.Equal(SyncOutcome.ConflictKeptLocal, (await Create().SyncNowAsync()).Outcome);
        Assert.Equal(Edited, Cloud);
        Assert.Contains(Theirs, Backed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_changed_since_it_was_put_back_keeps_both(bool synced)
    {
        _graph.SetRemote(Theirs);
        if (synced)
        {
            new SyncManifest { AccountId = "acct-1", RemoteETag = _graph.Remote!.ETag, LastSyncedHash = HashOf(Theirs) }.Save(ManifestPath);
        }

        PutBack(Old);
        _file.Set(Edited);

        Assert.Equal(SyncOutcome.ConflictKeptLocal, (await Create().SyncNowAsync()).Outcome);
        Assert.Equal(Edited, Cloud);
        Assert.Equal(Theirs, Assert.Single(Backed));
        Assert.Null(_mark.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("changed")]
    public async Task An_unknown_mark_keeps_both(string mark)
    {
        _graph.SetRemote(Theirs);
        _file.Set(Old);
        _mark.Value = mark;

        Assert.Equal(SyncOutcome.ConflictKeptLocal, (await Create().SyncNowAsync()).Outcome);
        Assert.Equal(Theirs, Assert.Single(Backed));
    }

    [Fact]
    public async Task No_local_file_takes_the_cloud_copy()
    {
        _graph.SetRemote(Theirs);
        _mark.Value = HashOf(Old);

        Assert.Equal(SyncOutcome.Pulled, (await Create().SyncNowAsync()).Outcome);
        Assert.Equal(Theirs, _file.Text);
        Assert.Null(_mark.Value);
    }

    [Fact]
    public async Task Offline_signed_out_or_failed_keeps_the_mark()
    {
        _graph.SetRemote(Theirs);
        PutBack(Old);

        _graph.Offline = true;
        Assert.Equal(SyncOutcome.Offline, (await Create().SyncNowAsync()).Outcome);
        _graph.Offline = false;
        _auth.Account = null;
        Assert.Equal(SyncOutcome.NotSignedIn, (await Create().SyncNowAsync()).Outcome);
        _auth.Account = new("acct-1", "me@example.com");
        _file.Set("not json"); // damaged again, not yet moved aside: a change that cannot be sent
        Assert.Equal(SyncOutcome.Failed, (await Create().SyncNowAsync()).Outcome);

        Assert.Equal(HashOf(Old), _mark.Value);
        Assert.Equal(Theirs, Cloud);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)] // the cloud changed too
    [InlineData(true, false)] // the waiting copy is held by another program
    // No restored mark here and the second round is called by hand; Sync_starts_again_by_itself_... has the real sequence.
    public async Task A_waiting_restore_stops_sync_until_it_is_finished(bool held, bool cloudChanged)
    {
        JsonConfigStore store = Store();
        store.Save(With(3));
        await Real().SyncNowAsync();
        store.Save(With(5)); // never reached the cloud
        byte[] own = File.ReadAllBytes(store.FilePath);
        string waiting = store.FilePath + ".4242.restore.tmp";
        File.Move(store.FilePath, waiting);
        if (cloudChanged) _graph.SetRemote(Theirs);
        byte[] manifest = File.ReadAllBytes(ManifestPath);
        string etag = _graph.Remote!.ETag;
        int puts = _graph.Puts;

        using (held ? new FileStream(waiting, FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            Assert.Equal(SyncOutcome.Failed, (await Real().SyncNowAsync()).Outcome);
        }

        Assert.False(File.Exists(store.FilePath));
        Assert.Equal(own, File.ReadAllBytes(waiting));
        Assert.Equal(puts, _graph.Puts);
        Assert.Equal(etag, _graph.Remote!.ETag);
        Assert.Empty(_graph.Backups);
        Assert.Equal(manifest, File.ReadAllBytes(ManifestPath));

        File.Move(waiting, store.FilePath); // the restore finished

        Assert.Equal(cloudChanged ? SyncOutcome.ConflictKeptLocal : SyncOutcome.Pushed, (await Real().SyncNowAsync()).Outcome);
        Assert.Equal(own, File.ReadAllBytes(store.FilePath));
        Assert.Equal(own, _graph.Remote!.Content);
        string[] backed = cloudChanged ? [Theirs] : [];
        Assert.Equal(backed, Backed);
    }

    private sealed class AllLines : ILog
    {
        public List<string> Lines { get; } = [];
        public void Info(string message) { lock (Lines) Lines.Add(message); }
        public void Error(string message, Exception? ex = null) { lock (Lines) Lines.Add(message); }
    }

    [Fact]
    public async Task Sync_starts_again_by_itself_once_the_waiting_restore_is_finished()
    {
        // A real restore, so the mark is the one it writes; then as if it had been cut off before the last move.
        JsonConfigStore damaged = await DamagedAfterTheCopyFailed();
        damaged.Load();
        string waiting = damaged.FilePath + ".4242.restore.tmp";
        File.Move(damaged.FilePath, waiting);
        byte[] own = File.ReadAllBytes(waiting);
        byte[] cloud = _graph.Remote!.Content;
        string etag = _graph.Remote.ETag;
        byte[] manifest = File.ReadAllBytes(ManifestPath);
        int puts = _graph.Puts;
        using var held = new FileStream(Path.Combine(_dir, "config.restore.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        JsonConfigStore store = Store();
        store.Load();
        Assert.True(store.Unread);
        Assert.True(File.Exists(store.RestoredMarkPath));

        var log = new AllLines();
        var rounds = Channel.CreateUnbounded<SyncResult>();
        using var sync = new BackgroundSync(Real(), log, TimeSpan.FromMilliseconds(50));
        sync.Completed += r => rounds.Writer.TryWrite(r);
        using var watcher = new ConfigFileWatcher(store);
        watcher.Changed += (_, _) =>
        {
            watcher.Taken(); // as TrayApplication does, then Program on ConfigChanged
            sync.NotifyConfigChanged();
        };
        async Task<SyncResult> Next() => await rounds.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        await sync.StartAsync();

        SyncResult first = await Next();
        Assert.Equal(SyncOutcome.Failed, first.Outcome);
        Assert.Contains("still being put back", first.Message);
        Assert.False(File.Exists(store.FilePath));
        Assert.Equal(puts, _graph.Puts);
        Assert.Equal(etag, _graph.Remote!.ETag);
        Assert.Empty(_graph.Backups);
        Assert.Equal(manifest, File.ReadAllBytes(ManifestPath));
        lock (log.Lines) Assert.Single(log.Lines);

        held.Dispose(); // from here the test only waits

        SyncResult second = await Next();
        Assert.Equal(SyncOutcome.Pulled, second.Outcome);
        KeyValuePair<string, byte[]> backup = Assert.Single(_graph.Backups);
        Assert.Equal("config.restored-20261015T101500Z.json", backup.Key);
        Assert.Equal(own, backup.Value);
        Assert.Equal(cloud, File.ReadAllBytes(store.FilePath));
        Assert.Equal(puts, _graph.Puts);
        Assert.False(File.Exists(store.RestoredMarkPath));

        // The pulled file is a change too, so one more round follows. Waited for, so none is running when the folder goes.
        Assert.Equal(SyncOutcome.UpToDate, (await Next()).Outcome);
        Assert.Single(_graph.Backups);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ half")] // a waiting copy that cannot be used does not count
    public async Task No_settings_file_and_no_usable_waiting_copy_takes_the_cloud_copy(string? waiting)
    {
        Directory.CreateDirectory(_dir);
        if (waiting is not null) File.WriteAllText(Path.Combine(_dir, "config.json.4242.restore.tmp"), waiting);
        _graph.SetRemote(Theirs);

        Assert.Equal(SyncOutcome.Pulled, (await Real().SyncNowAsync()).Outcome);
        Assert.Equal(Theirs, File.ReadAllText(Path.Combine(_dir, "config.json")));
    }

    // The next three run the real settings store, file and mark together, as the programs do.

    private JsonConfigStore Store() => new(_dir) { Wait = _ => { } };

    private SyncService Real() => Create(new FileConfigFile(Path.Combine(_dir, "config.json"), JsonConfigStore.CanUse), new FileRestoredMark(Path.Combine(_dir, "config.restored")));

    private static SlenderConfig With(int columns) => SlenderConfig.Default with { Excel = new ExcelSettings(true, columns) };

    /// <summary>The copy was last written before the settings were changed to 3 columns and synced; then the file is damaged.</summary>
    private async Task<JsonConfigStore> DamagedAfterTheCopyFailed()
    {
        JsonConfigStore store = Store();
        store.Save(With(2));
        string stale = File.ReadAllText(store.LastGoodPath);
        store.Save(With(3));
        File.WriteAllText(store.LastGoodPath, stale);
        await Real().SyncNowAsync();
        File.WriteAllText(store.FilePath, "{ half");
        return Store();
    }

    [Fact]
    public async Task An_older_file_put_back_never_replaces_the_newer_cloud_settings()
    {
        JsonConfigStore store = await DamagedAfterTheCopyFailed();
        Assert.Equal(2, store.Load().Excel.ColumnsPerNotch);

        SyncResult r = await Real().SyncNowAsync();

        Assert.Equal(SyncOutcome.Pulled, r.Outcome);
        Assert.Equal(3, store.Load().Excel.ColumnsPerNotch);
        Assert.Equal(3, JsonConfigStoreColumns(_graph.Remote!.Content));
        Assert.False(File.Exists(store.RestoredMarkPath));
    }

    [Fact]
    public async Task An_edit_made_offline_after_the_restore_keeps_both()
    {
        JsonConfigStore store = await DamagedAfterTheCopyFailed();
        store.Load();
        _graph.Offline = true;
        store.Save(With(5));
        Assert.Equal(SyncOutcome.Offline, (await Real().SyncNowAsync()).Outcome);
        _graph.Offline = false;

        Assert.Equal(SyncOutcome.ConflictKeptLocal, (await Real().SyncNowAsync()).Outcome);
        Assert.Equal(5, JsonConfigStoreColumns(_graph.Remote!.Content));
        Assert.Equal(3, JsonConfigStoreColumns(Assert.Single(_graph.Backups.Values)));
    }

    private static SlenderConfig WithBaseline(int baseline) =>
        SlenderConfig.Default with { Pointer = SlenderConfig.Default.Pointer with { SensePanelBaseline = baseline } };

    /// <summary>3 columns synced, then the file is damaged with no copy to go back to: the program starts from the defaults.</summary>
    private async Task<JsonConfigStore> DefaultsAfterDamage()
    {
        JsonConfigStore store = Store();
        store.Save(With(3));
        await Real().SyncNowAsync();
        File.Delete(store.LastGoodPath);
        File.WriteAllText(store.FilePath, "{ half");
        store = Store();
        store.Load();
        return store;
    }

    [Fact]
    public async Task A_save_Slender_makes_by_itself_after_the_restore_still_takes_the_cloud_copy()
    {
        JsonConfigStore store = await DefaultsAfterDamage();
        store.SaveOwn(WithBaseline(7));
        store.SaveOwn(WithBaseline(8));

        SyncResult r = await Real().SyncNowAsync();

        Assert.Equal(SyncOutcome.Pulled, r.Outcome);
        Assert.Equal(3, store.Load().Excel.ColumnsPerNotch);
        Assert.Equal(3, JsonConfigStoreColumns(_graph.Remote!.Content));
        Assert.False(File.Exists(store.RestoredMarkPath));
    }

    [Fact]
    public async Task An_edit_after_Slenders_own_save_still_keeps_both()
    {
        JsonConfigStore store = await DefaultsAfterDamage();
        store.SaveOwn(WithBaseline(7));
        store.Save(With(5));

        Assert.Equal(SyncOutcome.ConflictKeptLocal, (await Real().SyncNowAsync()).Outcome);
        Assert.Equal(5, JsonConfigStoreColumns(_graph.Remote!.Content));
        Assert.Equal(3, JsonConfigStoreColumns(Assert.Single(_graph.Backups.Values)));
    }

    [Fact]
    public async Task A_mark_that_cannot_be_written_means_nothing_is_replaced()
    {
        JsonConfigStore store = await DamagedAfterTheCopyFailed();
        Directory.CreateDirectory(store.RestoredMarkPath);
        byte[] cloud = _graph.Remote!.Content;

        store.Load();
        await Real().SyncNowAsync();

        Assert.Equal("{ half", File.ReadAllText(store.FilePath));
        Assert.Equal(cloud, _graph.Remote!.Content);
    }

    [Fact]
    public void A_mark_that_is_held_reads_as_unknown_and_stays()
    {
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "config.restored");
        File.WriteAllText(path, "H");
        var mark = new FileRestoredMark(path);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(string.Empty, mark.Read());
            mark.Clear(string.Empty);
        }

        Assert.Equal("H", mark.Read());
    }

    private static int JsonConfigStoreColumns(byte[] content)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(content);
        return doc.RootElement.GetProperty("excel").GetProperty("columnsPerNotch").GetInt32();
    }
}
