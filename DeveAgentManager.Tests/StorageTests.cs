using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeveAgentManager.Client.Shared;
using DeveAgentManager.Contracts;
using DeveAgentManager.Core.Configuration;
using DeveAgentManager.Core.Data;
using DeveAgentManager.Core.Events;
using DeveAgentManager.Core.Runners;
using DeveAgentManager.Core.Sessions;
using DeveAgentManager.Core.Storage;
using DeveAgentManager.Core.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeveAgentManager.Tests;

/// <summary>
/// The Storage page (docs/storage.md): everyone sees and deletes only what is theirs, a Runner's answers and the keys a
/// browser sends are not trusted, and an upload's project is recorded or found in the conversations.
/// </summary>
public sealed class StorageTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly byte[] Png = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3];
    private readonly string _root = Directory.CreateTempSubdirectory("dam-storage-tests-").FullName;
    private readonly ManagerEvents _events = new();
    private readonly ManagerOptions _options;
    private readonly Factory _db;
    private readonly SessionFileStore _files;
    private readonly SessionImageStore _images;
    private readonly AgentArtifacts _artifacts;
    private readonly SessionService _sessions;
    private readonly UploadIndex _uploads;
    private readonly Guid _owner = Guid.NewGuid(), _other = Guid.NewGuid();

    public StorageTests()
    {
        _options = new() { DataDirectory = _root };
        _db = new(_options.DatabasePath);
        _files = new(_options);
        _images = new(_options);
        _artifacts = new(_db, _options, _files, _images, new AccessControl(_db), _events);
        _sessions = new(_db, null!, [], [], _images, _files, _options, _events, NullLogger<SessionService>.Instance, _artifacts);
        _uploads = NewIndex();
    }

    private UploadIndex NewIndex() => new(_options, _db, _sessions, NullLogger<UploadIndex>.Instance);
    private StorageService Service(Core.Ssh.RunnerShell? shell = null) => new(_db, _options, _files, _images, _artifacts, _sessions, _uploads, shell!, new AccessControl(_db),
        new RunnerStatusCache(), _events, NullLogger<StorageService>.Instance);
    private CurrentUser Owner => TestUsers.Plain(_owner, "owner");
    private CurrentUser Other => TestUsers.Plain(_other, "other");

    private sealed record Seeded(Runner Runner, Project Project, Agent Agent, Guid Session);

    /// <summary>A project with one agent and its conversation, on a Runner the owner shares with the other user.</summary>
    private async Task<Seeded> SeedAsync(Runner? runner = null)
    {
        await using var db = _db.CreateDbContext();
        await db.Database.EnsureCreatedAsync(Ct);
        db.Users.AddRange(new User { Id = _owner, Username = "owner", DisplayName = "Owner" }, new User { Id = _other, Username = "other", DisplayName = "Other" });
        runner ??= new Runner { Id = Guid.NewGuid(), Name = "runner-01" };
        runner.OwnerId = _owner;
        runner.State = RunnerState.Ready;
        runner.Members.Add(new() { RunnerId = runner.Id, UserId = _other, Access = RunnerAccess.Use });
        var project = new Project { Id = Guid.NewGuid(), RunnerId = runner.Id, OwnerId = _owner, Name = "web-shop" };
        var agent = new Agent { Id = Guid.NewGuid(), Name = "web-shop", OwnerId = _owner, RunnerId = runner.Id, ProjectId = project.Id };
        var session = Guid.NewGuid();
        db.Runners.Add(runner);
        db.Projects.Add(project);
        db.Agents.Add(agent);
        db.Sessions.Add(new() { Id = session, OwnerId = _owner, AgentId = agent.Id, WorkspaceAgentId = agent.Id, ProjectId = project.Id, TotalSize = 5000 });
        await db.SaveChangesAsync(Ct);
        return new(runner, project, agent, session);
    }

    private async Task<Guid> AddSessionAsync(Guid owner, Action<StoredSession>? change = null)
    {
        await using var db = _db.CreateDbContext();
        var session = new StoredSession { Id = Guid.NewGuid(), OwnerId = owner };
        change?.Invoke(session);
        db.Sessions.Add(session);
        await db.SaveChangesAsync(Ct);
        return session.Id;
    }

    private async Task<SessionFileDto> ShareAsync(Guid session, string name, int bytes)
    {
        var data = RandomNumberGenerator.GetBytes(bytes);
        using var incoming = await _files.ReceiveAsync(bytes, Convert.ToHexStringLower(SHA256.HashData(data)), (s, ct) => s.WriteAsync(data, ct).AsTask(), Ct);
        return await _files.CommitAsync(session, Guid.NewGuid(), incoming, name, "Shared", Ct);
    }

    [Fact]
    public async Task EveryoneSeesAndDeletesOnlyTheirOwnSharedFiles()
    {
        var seeded = await SeedAsync();
        var file = await ShareAsync(seeded.Session, "build.zip", 4000);
        var image = await _images.SaveAsync(seeded.Session, Guid.NewGuid(), Png, "menu.png", "The menu", Ct);
        var theirs = await AddSessionAsync(_other, s => { s.WorkingDirectory = "/work/docs-site.workspaces/fix-menu"; s.TotalSize = 70; });
        var theirFile = await ShareAsync(theirs, "notes.md", 100);

        var mine = await Service().OverviewAsync(Owner, Ct);
        Assert.Equal([file.Id, image.Id], mine.Manager.Items.Select(i => i.File?.Id ?? i.Image!.Id));
        Assert.All(mine.Manager.Items, i => Assert.Equal(seeded.Project.Id.ToString("N"), i.ProjectId));
        Assert.Equal("web-shop", Assert.Single(mine.Manager.Projects).Name);
        Assert.Equal(5000, mine.Manager.ConversationBytes);
        Assert.InRange(mine.Manager.FreeBytes!.Value, 1, mine.Manager.TotalBytes!.Value);
        Assert.Equal("runner-01", Assert.Single(mine.Runners).Name);

        // The project is gone; its folder still says what it was.
        var other = await Service().OverviewAsync(Other, Ct);
        Assert.Equal(theirFile.Id, Assert.Single(other.Manager.Items).File!.Id);
        Assert.Equal(new("deleted:docs-site", "docs-site", true), Assert.Single(other.Manager.Projects));
        Assert.Equal(70, other.Manager.ConversationBytes);
        Assert.Equal(3, (await Service().OverviewAsync(new(Guid.NewGuid(), "manager", "Manager", UserRoles.ConversationManager), Ct)).Manager.Items.Count);

        // A key says where something is, not who may delete it. A share to read is not enough either.
        await using (var db = _db.CreateDbContext())
        {
            db.SessionShares.Add(new() { SessionId = seeded.Session, UserId = _other });
            db.AgentShares.Add(new() { AgentId = seeded.Agent.Id, UserId = _other, Access = AgentAccess.Write });
            await db.SaveChangesAsync(Ct);
        }
        var changed = new List<Guid?>();
        _events.Changed += e => changed.Add(e.SessionId);
        var keys = mine.Manager.Items.Select(i => i.Key).ToList();
        var refused = await Service().DeleteAsync(Other, [.. keys, "file:nonsense", "", $"image:{theirs:N}:../../x"], Ct);
        Assert.Empty(refused.Deleted);
        Assert.Equal(5, refused.Failed.Count);
        Assert.NotNull(await _files.GetAsync(seeded.Session, file.Id, Ct));
        Assert.Empty(changed);

        var deleted = await Service().DeleteAsync(Owner, keys, Ct);
        Assert.Equal(keys, deleted.Deleted);
        Assert.Equal(4000 + Png.Length, deleted.Bytes);
        Assert.Empty(deleted.Failed);
        Assert.Equal([seeded.Session], changed);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_options.SessionsDirectory, "files", seeded.Session.ToString("N"))));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_options.SessionsDirectory, "images", seeded.Session.ToString("N"))));
        Assert.NotNull(await _files.GetAsync(theirs, theirFile.Id, Ct));
        // Again, as from a page that was open elsewhere: it is gone, which is what was asked.
        Assert.Equal((2, 0L), ((await Service().DeleteAsync(Owner, keys, Ct)) is { } again ? (again.Deleted.Count, again.Bytes) : default));
        await Assert.ThrowsAsync<ArgumentException>(() => Service().DeleteAsync(Owner, Enumerable.Range(0, StorageDeleteRequest.MaxKeys + 1).Select(i => i.ToString()).ToList(), Ct));
    }

    [Fact]
    public async Task CopiesInAProjectAreOneRow_AndWhatADeletedConversationSharedStaysReachable()
    {
        var seeded = await SeedAsync();
        var file = await ShareAsync(seeded.Session, "build.zip", 3000);
        var copy = await AddSessionAsync(_owner, s => s.ProjectId = seeded.Project.Id);
        await _files.CopyAsync(seeded.Session, copy, Ct);
        var item = Assert.Single((await Service().OverviewAsync(Owner, Ct)).Manager.Items);
        Assert.Equal(6000, item.Bytes);

        // The conversation is deleted while its agent stays: the agent's owner still sees it, and can open it from another conversation.
        var early = await AddSessionAsync(_owner, s => { s.WorkspaceAgentId = seeded.Agent.Id; s.ProjectId = seeded.Project.Id; });
        var kept = await ShareAsync(early, "report.pdf", 500);
        await _artifacts.PreserveAsync(seeded.Agent.Id, Ct);
        await using (var db = _db.CreateDbContext()) await db.Sessions.Where(s => s.Id == early).ExecuteDeleteAsync(Ct);
        var items = (await Service().OverviewAsync(Owner, Ct)).Manager.Items;
        var report = items.Single(i => i.Name == "report.pdf");
        Assert.Equal(seeded.Session, report.File!.SessionId);
        Assert.Equal(seeded.Project.Id.ToString("N"), report.ProjectId);
        Assert.NotNull(await _artifacts.FileAsync(report.File.SessionId, kept.Id, Owner, Ct));
        Assert.Empty((await Service().OverviewAsync(Other, Ct)).Manager.Items);

        var result = await Service().DeleteAsync(Owner, items.Select(i => i.Key).ToList(), Ct);
        Assert.Equal(6500, result.Bytes);
        Assert.Null(await _files.GetAsync(seeded.Session, file.Id, Ct));
        Assert.Null(await _files.GetAsync(copy, file.Id, Ct));
        Assert.Empty((await Service().OverviewAsync(Owner, Ct)).Manager.Items);
    }

    private const string Known = "20261220-101112-0000000a", Sent = "20261221-101112-0000000b", Nobody = "20261222-101112-0000000c", Theirs = "20261223-101112-0000000d", Log = "20261224-101112-0000000e";

    [Fact(Timeout = 60_000)]
    public async Task UploadsOnARunnerAreListedAndDeletedForWhoTheyAre_NeverThroughLinksOrOtherNames()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists("/usr/sbin/sshd"), "Requires isolated OpenSSH fixture.");
        await using var fixture = await RunnerShellIntegrationTests.Fixture.StartAsync();
        var seeded = await SeedAsync(fixture.Runner);
        var home = fixture.Root + "/home/.deveagentmanager";
        var uploads = home + "/uploads";
        void Put(string name, int bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName($"{uploads}/{name}")!);
            File.WriteAllBytes($"{uploads}/{name}", [.. Png, .. new byte[bytes - Png.Length]]);
        }
        foreach (var name in new[] { Known + ".png", Sent + ".jpg", Nobody + ".png", Theirs + ".png", Log + "/server.log" }) Put(name, 1000);
        // Not uploads: other names, and links that lead elsewhere.
        Put("notes.txt", 100);
        Put(Log + "/.hidden/deeper.log", 100);
        File.WriteAllText(fixture.Root + "/home/secret.png", "keep me");
        File.CreateSymbolicLink($"{uploads}/20261225-101112-0000000f.png", fixture.Root + "/home/secret.png");
        Directory.CreateDirectory(fixture.Root + "/home/elsewhere");
        File.WriteAllText(fixture.Root + "/home/elsewhere/file.txt", "keep me");
        Directory.CreateSymbolicLink($"{uploads}/20261225-101112-00000010", fixture.Root + "/home/elsewhere");
        var agent = $"{home}/agent-runtime/{_owner:N}/{seeded.Agent.Id:N}";
        Directory.CreateDirectory(agent + "/claude/projects/-work");
        File.WriteAllBytes(agent + "/claude/projects/-work/a.jsonl", new byte[7000]);
        Directory.CreateDirectory(agent + "/codex/cache");
        File.WriteAllBytes(agent + "/codex/cache/other.bin", new byte[9000]);

        await _uploads.RecordAsync(Known + ".png", _owner, seeded.Agent.Id, Ct);
        await _uploads.RecordAsync(Sent + ".jpg", _other, seeded.Agent.Id, Ct);
        await _uploads.RecordAsync(Theirs + ".png", _other, null, Ct);
        await _uploads.RecordAsync(Log + "/server.log", _owner, seeded.Agent.Id, Ct);
        var service = Service(fixture.Shell);

        var mine = await service.RunnerAsync(Owner, seeded.Runner.Id, Ct);
        Assert.Equal([("20261220-101112.png", "You sent this to the agent"), ("20261221-101112.jpg", "Sent to the agent"), ("20261222-101112.png", "Looking for its conversation"), ("server.log", "You sent this to the agent")],
            mine.Items.Select(i => (i.Name, i.Note)).OrderBy(i => i.Name));
        Assert.Equal("Unknown project", mine.Projects.Single(p => p.Id == mine.Items.Single(i => i.Name.StartsWith("20261222")).ProjectId).Name);
        Assert.Equal(seeded.Project.Id.ToString("N"), mine.Items.Single(i => i.Name == "server.log").ProjectId);
        Assert.Equal(7000, mine.ConversationBytes);
        Assert.True(mine.TotalBytes > mine.FreeBytes);
        var other = await service.RunnerAsync(Other, seeded.Runner.Id, Ct);
        Assert.Equal([("20261221-101112.jpg", "You sent this to the agent"), ("20261223-101112.png", "You sent this to the Runner's shell")], other.Items.Select(i => (i.Name, i.Note)).OrderBy(i => i.Name));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.RunnerAsync(TestUsers.Plain(Guid.NewGuid()), seeded.Runner.Id, Ct));

        // Pictures: only of what is listed.
        Assert.Equal("image/png", (await service.ImageAsync(Owner, seeded.Runner.Id, Known + ".png", thumbnail: false, Ct))!.Value.ContentType);
        Assert.Equal("image/png", (await service.ImageAsync(Other, seeded.Runner.Id, Theirs + ".png", thumbnail: true, Ct))!.Value.ContentType);
        Assert.Null(await service.ImageAsync(Other, seeded.Runner.Id, Known + ".png", thumbnail: false, Ct));
        Assert.Null(await service.ImageAsync(Owner, seeded.Runner.Id, "../../secret.png", thumbnail: false, Ct));
        Assert.Null(await service.ImageAsync(Owner, seeded.Runner.Id, "20261225-101112-0000000f.png", thumbnail: true, Ct));

        string Key(string name) => $"upload:{seeded.Runner.Id:N}:{name}";
        var refused = await service.DeleteAsync(Other, [Key(Known + ".png"), Key(Nobody + ".png"), Key("../../secret.png"), Key("notes.txt"), Key(Log + "/../" + Known + ".png")], Ct);
        Assert.Equal(5, refused.Failed.Count);
        Assert.Empty(refused.Deleted);
        var linked = await service.DeleteAsync(Owner, [Key("20261225-101112-0000000f.png"), Key("20261225-101112-00000010/file.txt")], Ct);
        Assert.Equal(2, linked.Failed.Count);
        Assert.True(File.Exists(fixture.Root + "/home/secret.png") && File.Exists(fixture.Root + "/home/elsewhere/file.txt"));

        var deleted = await service.DeleteAsync(Owner, [Key(Known + ".png"), Key(Nobody + ".png"), Key(Log + "/server.log"), Key("20261201-101112-00000011.png")], Ct);
        Assert.Empty(deleted.Failed);
        Assert.Equal(4, deleted.Deleted.Count);
        Assert.Equal(3000, deleted.Bytes);
        Assert.False(File.Exists($"{uploads}/{Known}.png"));
        Assert.True(File.Exists($"{uploads}/{Log}/.hidden/deeper.log"), "what isn't an upload stays");
        Assert.True(File.Exists($"{uploads}/notes.txt"));
        Assert.DoesNotContain(Known, (await _uploads.EntriesAsync(Ct)).Keys);
        Assert.True(File.Exists($"{uploads}/{Theirs}.png"));

        // A paste into the agent's terminal is known at once, for who sent it and for whose agent it is.
        var terminals = new TerminalService(_db, fixture.Shell, null!, null!, _options, _uploads);
        var pasted = await terminals.UploadAsync(seeded.Agent.Id, null, "Screenshot.png", new MemoryStream(Png), Ct, _other);
        Assert.StartsWith(uploads, pasted);
        foreach (var (user, note) in new[] { (Owner, "Sent to the agent"), (Other, "You sent this to the agent") })
        {
            var item = (await service.RunnerAsync(user, seeded.Runner.Id, Ct)).Items.Single(i => i.Key == Key(Path.GetFileName(pasted)));
            Assert.Equal((note, seeded.Project.Id.ToString("N"), (long)Png.Length), (item.Note, item.ProjectId, item.Bytes));
        }

        // A Runner that can't be reached fails its own uploads only.
        await using (var db = _db.CreateDbContext()) await db.Runners.ExecuteUpdateAsync(s => s.SetProperty(r => r.State, RunnerState.Stopped), Ct);
        var file = await ShareAsync(seeded.Session, "build.zip", 10);
        var partly = await service.DeleteAsync(Owner, [Key(Sent + ".jpg"), $"file:{seeded.Session:N}:{file.Id:N}"], Ct);
        Assert.Single(partly.Deleted);
        Assert.Equal("'fixture' is not ready (Stopped).", Assert.Single(partly.Failed).Message);
    }

    [Fact]
    public async Task AnUploadsProjectIsFoundInTheConversationThatWasInUseWhenItWasSent()
    {
        var seeded = await SeedAsync();
        var sent = UploadIndex.SentAt(Known);
        static string Mention(string stamp, string rest = ".png") => $$"""{"type":"user","text":"See /home/dev/.deveagentmanager/uploads/{{stamp}}{{rest}} and fix it"}""" + "\n";
        async Task<Guid> SaveAsync(string history, DateTime from, DateTime to, Guid? project = null)
        {
            var id = await AddSessionAsync(_owner, s => { s.ProjectId = project; s.WorkingDirectory = "/work/app"; s.CreatedAt = from; s.UpdatedAt = to; });
            await WriteHistoryAsync(id, history);
            return id;
        }
        // Mentioned later in another project's conversation too, e.g. one that listed the folder.
        await SaveAsync(Mention(Known) + Mention(Sent), sent.AddDays(5), sent.AddDays(6));
        var right = await SaveAsync("{\"image\":\"" + new string('A', 3 << 20) + "\"}\n" + Mention(Known), sent.AddDays(-2), sent.AddDays(1), seeded.Project.Id);
        await SaveAsync(Mention(Nobody), sent.AddYears(-1), sent.AddMonths(-10));

        await _uploads.FindAsync(sent, Ct);
        var found = await _uploads.EntriesAsync(Ct);
        Assert.Equal(new(null, null, right, seeded.Project.Id, "web-shop"), found[Known]);
        Assert.Null(found[Sent].Project);
        Assert.DoesNotContain(Nobody, found.Keys); // Not used since that upload: not worth reading.

        // The next search reads only what was added, also after a restart, and never replaces what was recorded when it was sent.
        await _uploads.RecordAsync(Theirs + ".png", _other, seeded.Agent.Id, Ct);
        var cut = Mention(Log, "/server.log");
        await WriteHistoryAsync(right, cut[..70], append: true);
        await NewIndex().FindAsync(sent, Ct);
        await WriteHistoryAsync(right, cut[70..] + Mention(Theirs), append: true);
        var index = NewIndex();
        await index.FindAsync(sent, Ct);
        found = await index.EntriesAsync(Ct);
        Assert.Equal(right, found[Log].Session);
        Assert.Equal(_other, found[Theirs].User);
        Assert.Equal((seeded.Agent.Id, seeded.Session), (found[Theirs].Agent!.Value, found[Theirs].Session!.Value));

        // A damaged record starts over instead of breaking the page.
        await File.WriteAllTextAsync(Path.Combine(_root, "uploads.json"), "{\"Uploads\":", Ct);
        index = NewIndex();
        Assert.Empty(await index.EntriesAsync(Ct));
        await index.FindAsync(sent, Ct);
        Assert.Equal(right, (await index.EntriesAsync(Ct))[Known].Session);
    }

    /// <summary>A saved history as the Manager's syncs leave it: an append keeps the file.</summary>
    private async Task WriteHistoryAsync(Guid session, string text, bool append = false)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_options.SessionsDirectory, "native", session.ToString("N"))).FullName;
        var file = Path.Combine(folder, "one.jsonl");
        if (append) await File.AppendAllTextAsync(file, text, Ct);
        else await File.WriteAllTextAsync(file, text, Ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "state.json"), JsonSerializer.Serialize(new NativeHistoryStore.State { File = "one.jsonl", Harness = "claude", Bytes = new FileInfo(file).Length }, DeveSession.JsonOptions), Ct);
    }

    [Theory]
    [InlineData("/work/app", "app")]
    [InlineData("/work/app/", "app")]
    [InlineData("/work/app.workspaces/fix-menu", "app")]
    [InlineData("https://git.example.com/team/app.git", "app")]
    [InlineData("/", null)]
    [InlineData(null, null)]
    public void AProjectThatIsGoneIsNamedAfterItsFolder(string? path, string? name) => Assert.Equal(name, StorageService.FolderName(path));

    [Theory]
    [InlineData("20261228-105623-38cdaf52.png", "20261228-105623-38cdaf52")]
    [InlineData("20261228-105623-38cdaf52/report.pdf", "20261228-105623-38cdaf52")]
    [InlineData("20261228-105623-38CDAF52.png", null)]
    [InlineData("notes.txt", null)]
    public void UploadsAreKnownByThePartTheManagerMadeUp(string name, string? stamp) => Assert.Equal(stamp, UploadIndex.StampOf(name));

    private static StorageRow Row(long bytes, double days, StorageKind kind = StorageKind.File, string project = "a", string name = "a.zip", Guid place = default)
    {
        var now = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);
        return StorageRow.Create(new($"{bytes}-{days}-{name}", kind, name, "", bytes, now.AddDays(-days), project), place, "Manager", new(project, project), now);
    }

    [Fact]
    public void FiltersCombine_AndEachOnesNumbersLeaveItOut()
    {
        const long MiB = 1 << 20;
        var runner = Guid.NewGuid();
        StorageRow[] rows = [Row(5 * MiB, 40), Row(200 * MiB, 1, project: "b"), Row(2L << 30, 400, name: "LICENSE"), Row(10 * MiB, 30, StorageKind.Upload, "b", "shot.PNG", runner), Row(0, 0)];
        var filter = new StorageFilter();
        Assert.False(filter.Any);
        Assert.All(rows, r => Assert.True(filter.Matches(r)));
        filter.Size = (9, StorageFilter.SizeStops.Length - 1); // 10 MiB or larger: the step itself counts.
        Assert.Equal([rows[1], rows[2], rows[3]], rows.Where(r => filter.Matches(r)));
        filter.Age = (9, StorageFilter.AgeStops.Length - 1);
        Assert.Equal([rows[2], rows[3]], rows.Where(r => filter.Matches(r)));
        filter.Types.Add("png");
        Assert.Equal([rows[3]], rows.Where(r => filter.Matches(r)));
        Assert.Equal([rows[2], rows[3]], rows.Where(r => filter.Matches(r, StorageFilter.Part.Type)));
        filter.Places.Add(Guid.Empty);
        Assert.DoesNotContain(rows, r => filter.Matches(r));
        filter.Clear();
        filter.Kinds.Add(StorageKind.File);
        filter.Projects.UnionWith(["a", "b"]);
        Assert.Equal(4, rows.Count(r => filter.Matches(r)));
        Assert.True(filter.Any);

        // The histogram shows all sizes, whatever size is chosen: what is outside it is only grey.
        filter.Clear();
        filter.Size = (0, 1);
        var sizes = filter.SizeBuckets(rows);
        Assert.Equal(StorageFilter.SizeStops.Length - 1, sizes.Length);
        Assert.Equal((2L << 30, 200 * MiB, 10 * MiB, 5 * MiB), ((long)sizes[^1], (long)sizes[12], (long)sizes[9], (long)sizes[8]));
        Assert.Equal(0, filter.AgeBuckets(rows).Sum());
    }

    [Fact]
    public void WordsForSizesAndAges()
    {
        const long KiB = 1024, MiB = KiB * KiB;
        Assert.Equal(["0 KiB", "1 KiB", "900 KiB", "1 MiB", "1 MiB", "8.5 MiB", "208 MiB", "3.6 GiB"],
            new[] { 0, 12, 900 * KiB, MiB - 1, MiB, 17 * MiB / 2, 208 * MiB, 3686 * MiB }.Select(b => StorageText.Size(b)));
        Assert.Equal(["Today", "Yesterday", "2 days", "59 days", "3 months", "2 years"], new[] { .5, 1, 2.9, 59, 95, 740 }.Select(StorageText.Age));
        var (size, age) = (StorageFilter.SizeStops.Length - 1, StorageFilter.AgeStops.Length - 1);
        Assert.Equal(["Any size", "1 MiB or larger", "Smaller than 10 KiB", "1 MiB to 100 MiB"], new[] { (0, size), (6, size), (0, 1), (6, 12) }.Select(StorageText.SizeRange));
        Assert.Equal(["Any age", "Older than 1 day", "Newer than 30 days", "14 to 90 days old"], new[] { (0, age), (1, age), (0, 9), (7, 12) }.Select(StorageText.AgeRange));
        Assert.Equal(("Largest", "Oldest", "Now", "1 item", "1,486 items"), (StorageText.SizeStop(size), StorageText.AgeStop(age), StorageText.AgeStop(0), StorageText.Items(1), StorageText.Items(1486)));
    }

    [Fact]
    public void ADisksPartsAddUpToWhatIsUsed()
    {
        const long GiB = 1L << 30;
        var place = new StoragePlaceDto(100 * GiB, 10 * GiB, 20 * GiB, [Row(5 * GiB, 1).Item, Row(GiB, 1, StorageKind.Image).Item], []);
        var disk = StorageDisk.Create("Manager", manager: true, place.TotalBytes, place.FreeBytes, place)!;
        Assert.True(disk.AlmostFull);
        Assert.Equal([("Conversations", 20 * GiB), ("Shared files", 5 * GiB), ("Shared images", GiB), ("Everything else", 64 * GiB)], disk.Parts.Select(p => (p.Name, p.Bytes)));
        // Files counted since the disk was measured: never a negative rest.
        Assert.Equal(0, StorageDisk.Create("Manager", manager: true, 100 * GiB, 90 * GiB, place)!.Parts[^1].Bytes);
        Assert.Null(StorageDisk.Create("runner-01", manager: false, null, null, null));
        Assert.Empty(StorageDisk.Create("runner-01", manager: false, 100, 50, null)!.Parts);
    }

    private sealed class Factory(string path) : IDbContextFactory<ManagerDbContext>
    {
        public ManagerDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ManagerDbContext>().UseSqlite($"Data Source={path}").Options);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
