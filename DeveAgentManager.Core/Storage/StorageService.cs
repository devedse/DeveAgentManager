using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeveAgentManager.Contracts;
using DeveAgentManager.Core.Configuration;
using DeveAgentManager.Core.Data;
using DeveAgentManager.Core.Events;
using DeveAgentManager.Core.Runners;
using DeveAgentManager.Core.Sessions;
using DeveAgentManager.Core.Ssh;
using DeveAgentManager.Core.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DeveAgentManager.Core.Storage;

/// <summary>
/// The Storage page (docs/storage.md): what agents shared, on the Manager, and what people sent to terminals, on the
/// Runners, with the disks they fill. A user sees and deletes only what is theirs: attachments of conversations they own,
/// and uploads they sent or that belong to their projects. Uploads nobody is known for are for who manages the Runner.
/// </summary>
public sealed partial class StorageService(IDbContextFactory<ManagerDbContext> factory, ManagerOptions options, SessionFileStore files,
    SessionImageStore images, AgentArtifacts artifacts, SessionService sessions, UploadIndex uploads, RunnerShell shell, AccessControl access,
    RunnerStatusCache status, ManagerEvents events, ILogger<StorageService> logger)
{
    private const int MaxImageBytes = 25 * 1024 * 1024;
    private static readonly string Script = ReadScript();
    private readonly SemaphoreSlim _thumbnails = new(4, 4);

    [GeneratedRegex(@"\A\d{8}-\d{6}-[0-9a-f]{8}(?:\.(?:png|jpg|gif|webp)|/(?!\.{1,2}\z)[A-Za-z0-9._-]{1,120})\z")]
    private static partial Regex UploadName();

    private static string ReadScript()
    {
        using var reader = new StreamReader(typeof(StorageService).Assembly.GetManifestResourceStream("DeveAgentManager.Core.Scripts.storage.py")!);
        return reader.ReadToEnd();
    }

    private sealed record SessionRow(Guid Id, Guid OwnerId, Guid? ProjectId, Guid? AgentId, string? WorkingDirectory, string? RepositoryUrl, long TotalSize);
    private sealed record AgentRow(Guid Id, Guid OwnerId, Guid? ProjectId, string Name);
    private sealed record ProjectRow(Guid Id, Guid OwnerId, string Name);

    /// <summary>Who owns what now, and which project it is: read once for a whole list.</summary>
    private sealed class Owners(CurrentUser user, Dictionary<Guid, SessionRow> sessions, Dictionary<Guid, AgentRow> agents, Dictionary<Guid, ProjectRow> projects,
        Dictionary<Guid, Guid> scopes)
    {
        private readonly ILookup<Guid, SessionRow> _byAgent = sessions.Values
            .Select(s => (Session: s, Agent: s.AgentId ?? (scopes.TryGetValue(s.Id, out var agent) ? agent : null)))
            .Where(x => x.Agent is not null).ToLookup(x => x.Agent!.Value, x => x.Session);

        public Dictionary<string, StorageProjectDto> Projects { get; } = [];
        public IEnumerable<SessionRow> Sessions => sessions.Values;
        public bool All => user.Has(UserRoles.ConversationManager);
        private bool Mine(Guid? owner) => owner == user.Id || All;
        public bool Mine(SessionRow session) => Mine(session.OwnerId);

        /// <summary>A conversation's attachments; when it was deleted, those of its agent or of that agent's other conversations.</summary>
        public bool OwnsSource(Guid source)
        {
            if (All) return true;
            if (sessions.TryGetValue(source, out var session)) return Mine(session.OwnerId);
            if (!scopes.TryGetValue(source, out var agent)) return false;
            return agents.TryGetValue(agent, out var row) ? Mine(row.OwnerId) : _byAgent[agent].Any(s => Mine(s.OwnerId));
        }

        /// <summary>A conversation that still exists and shows this one's attachments.</summary>
        public Guid? OpenedFrom(Guid source) => sessions.ContainsKey(source) ? source
            : scopes.TryGetValue(source, out var agent) ? _byAgent[agent].Where(s => Mine(s.OwnerId)).Select(s => (Guid?)s.Id).FirstOrDefault() : null;

        public string ProjectOf(Guid source) => Project(sessions.GetValueOrDefault(source), scopes.TryGetValue(source, out var agent) ? agent : null, null, null);

        /// <summary>The upload's owner now; null when nobody is known for it.</summary>
        public (Guid? Owner, string Project) Upload(UploadIndex.Entry? entry)
        {
            if (entry is null) return (null, Unknown());
            var session = entry.Session is { } s ? sessions.GetValueOrDefault(s) : null;
            var agent = entry.Agent is { } a ? agents.GetValueOrDefault(a) : null;
            var project = entry.Project is { } p ? projects.GetValueOrDefault(p) : null;
            return (session?.OwnerId ?? agent?.OwnerId ?? project?.OwnerId ?? entry.User, Project(session, entry.Agent, entry.Project, entry.ProjectName));
        }

        private string Unknown() => Add(new(StorageProjectDto.Unknown, "Unknown project"));

        private string Project(SessionRow? session, Guid? agentId, Guid? projectId, string? name)
        {
            var agent = (session?.AgentId ?? agentId) is { } id ? agents.GetValueOrDefault(id) : null;
            if ((session?.ProjectId ?? agent?.ProjectId ?? projectId) is { } known && projects.TryGetValue(known, out var project)) return Add(new(project.Id.ToString("N"), project.Name));
            if (agent is not null) return Add(new(agent.Id.ToString("N"), agent.Name));
            name ??= FolderName(session?.WorkingDirectory) ?? FolderName(session?.RepositoryUrl);
            return name is null ? Unknown() : Add(new("deleted:" + name, name, Deleted: true));
        }

        private string Add(StorageProjectDto project)
        {
            Projects.TryAdd(project.Id, project);
            return project.Id;
        }
    }

    /// <summary>"app" for /work/app and for its workspace /work/app.workspaces/fix-menu.</summary>
    internal static string? FolderName(string? path)
    {
        var parts = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        const string workspaces = ".workspaces", git = ".git";
        if (parts.Length > 1 && parts[^2].EndsWith(workspaces, StringComparison.Ordinal) && parts[^2].Length > workspaces.Length) return parts[^2][..^workspaces.Length];
        return parts[^1].EndsWith(git, StringComparison.Ordinal) && parts[^1].Length > git.Length ? parts[^1][..^git.Length] : parts[^1];
    }

    private async Task<Owners> OwnersAsync(CurrentUser user, CancellationToken ct)
    {
        var scopes = await artifacts.ScopesAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        return new(user,
            await db.Sessions.AsNoTracking().Select(s => new SessionRow(s.Id, s.OwnerId, s.ProjectId, s.WorkspaceAgentId ?? s.AgentId, s.WorkingDirectory, s.RepositoryUrl, s.TotalSize))
                .ToDictionaryAsync(s => s.Id, ct),
            await db.Agents.AsNoTracking().Select(a => new AgentRow(a.Id, a.OwnerId, a.ProjectId, a.Name)).ToDictionaryAsync(a => a.Id, ct),
            await db.Projects.AsNoTracking().Select(p => new ProjectRow(p.Id, p.OwnerId, p.Name)).ToDictionaryAsync(p => p.Id, ct), scopes);
    }

    private string Folder(StorageKind kind) => Path.Combine(options.SessionsDirectory, kind == StorageKind.File ? "files" : "images");

    private List<Guid> Sources(StorageKind kind) => !Directory.Exists(Folder(kind)) ? []
        : Directory.EnumerateDirectories(Folder(kind)).Select(p => Guid.TryParseExact(Path.GetFileName(p), "N", out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToList();

    public async Task<StorageOverviewDto> OverviewAsync(CurrentUser user, CancellationToken ct)
    {
        var owners = await OwnersAsync(user, ct);
        var items = new List<StorageItemDto>();
        foreach (var source in Sources(StorageKind.File).Where(owners.OwnsSource))
        {
            var (project, session) = (owners.ProjectOf(source), owners.OpenedFrom(source));
            items.AddRange((await files.ListAsync(source, ct)).Select(f => new StorageItemDto(Key(StorageKind.File, source, f.Id), StorageKind.File, f.FileName, f.Caption,
                f.Bytes, f.CreatedAt, project, File: session is { } from ? f with { SessionId = from } : null)));
        }
        foreach (var source in Sources(StorageKind.Image).Where(owners.OwnsSource))
        {
            var (project, session) = (owners.ProjectOf(source), owners.OpenedFrom(source));
            items.AddRange((await images.ListAsync(source, ct)).Select(i => new StorageItemDto(Key(StorageKind.Image, source, i.Id), StorageKind.Image, i.FileName, i.Caption,
                i.Bytes, i.CreatedAt, project, Image: session is { } from ? i with { SessionId = from } : null)));
        }

        // A copied conversation has its own copy of each attachment: one row for a project, with what all of them take.
        items = items.GroupBy(i => (i.Kind, Id: i.Key[^32..], i.ProjectId)).Select(g => g.OrderByDescending(i => i.File is not null || i.Image is not null).First() with { Bytes = g.Sum(i => i.Bytes) }).ToList();

        var disk = ManagerDisk();
        await using var db = await factory.CreateDbContextAsync(ct);
        var runners = await AccessControl.VisibleRunners(db, user).AsNoTracking().OrderBy(r => r.Name).Select(r => new { r.Id, r.Name, r.State }).ToListAsync(ct);
        return new(new(disk?.Total, disk?.Free, owners.Sessions.Where(owners.Mine).Sum(s => s.TotalSize), items, [.. owners.Projects.Values]),
            runners.Select(r =>
            {
                var machine = status.Get(r.Id);
                return new StorageRunnerDto(r.Id, r.Name, r.State, machine?.DiskTotalBytes, machine is { DiskTotalBytes: { } total, DiskUsedBytes: { } used } ? total - used : null);
            }).ToList());
    }

    private (long Total, long Free)? ManagerDisk()
    {
        try
        {
            var drive = new DriveInfo(options.DataDirectory);
            return (drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogDebug(ex, "Could not measure the Manager's disk");
            return null;
        }
    }

    private static string Key(StorageKind kind, Guid source, Guid id) => $"{(kind == StorageKind.File ? "file" : "image")}:{source:N}:{id:N}";

    private sealed record Upload(string Name, long Bytes, DateTime At);

    private async Task<Runner> ReadyRunnerAsync(Guid runnerId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var runner = await db.Runners.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runnerId, ct) ?? throw new KeyNotFoundException("Runner not found.");
        return runner.State == RunnerState.Ready ? runner : throw new InvalidOperationException($"'{runner.Name}' is not ready ({runner.State}).");
    }

    private async Task<JsonDocument> RunAsync(Runner runner, string command, object? argument, TimeSpan timeout, CancellationToken ct)
    {
        var encoded = argument is null ? "" : " " + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(argument));
        var result = await shell.RunAsync(runner, $"python3 - {command}{encoded} <<'DAM_STORAGE'\n{Script}\nDAM_STORAGE", timeout, ct);
        try { return JsonDocument.Parse(result.EnsureSuccess("Reading the uploads").Output); }
        catch (JsonException) { throw new InvalidOperationException($"'{runner.Name}' gave no usable answer about its uploads."); }
    }

    /// <summary>A Runner's uploads the user may see. Its answer is not trusted: only names the Manager gives uploads count.</summary>
    public async Task<StoragePlaceDto> RunnerAsync(CurrentUser user, Guid runnerId, CancellationToken ct)
    {
        var level = await access.RunnerAsync(user, runnerId, ct);
        if (level < RunnerAccess.Use) throw new KeyNotFoundException("Runner not found.");
        var runner = await ReadyRunnerAsync(runnerId, ct);
        using var answer = await RunAsync(runner, "list", null, TimeSpan.FromMinutes(2), ct);
        var root = answer.RootElement;
        var found = new List<Upload>();
        foreach (var row in root.GetProperty("uploads").EnumerateArray())
            if (row[0].GetString() is { } name && UploadName().IsMatch(name))
                found.Add(new(name, Math.Max(0, row[1].GetInt64()), DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(row[2].GetInt64(), 0, 253402300799)).UtcDateTime));

        var entries = await uploads.EntriesAsync(ct);
        UploadIndex.Entry? EntryOf(Upload upload) => entries.GetValueOrDefault(upload.Name[..UploadIndex.StampLength]);
        var unknown = found.Where(u => EntryOf(u) is null).ToList();
        var finding = unknown.Count > 0 && uploads.StartFinding(unknown.Min(u => u.At));

        var owners = await OwnersAsync(user, ct);
        var items = new List<StorageItemDto>();
        foreach (var upload in found)
        {
            var entry = EntryOf(upload);
            if (!MaySee(user, level, owners, entry, out var project)) continue;
            var mine = entry?.User == user.Id || entry is { User: null } && owners.Upload(entry).Owner == user.Id;
            var note = entry is null ? finding ? "Looking for its conversation" : "No conversation mentions this file"
                : (mine ? "You sent this to " : "Sent to ") + (entry.Agent is null && entry.Session is null ? "the Runner's shell" : "the agent");
            items.Add(new($"upload:{runnerId:N}:{upload.Name}", StorageKind.Upload, ShownName(upload.Name), note, upload.Bytes, upload.At, project));
        }

        return new(root.GetProperty("total").GetInt64(), root.GetProperty("free").GetInt64(), Math.Max(0, root.GetProperty("conversations").GetInt64()), items,
            [.. owners.Projects.Values], finding);
    }

    private static bool MaySee(CurrentUser user, RunnerAccess level, Owners owners, UploadIndex.Entry? entry, out string project)
    {
        (var owner, project) = owners.Upload(entry);
        return owner is null && entry?.User is null ? level >= RunnerAccess.Manage : owner == user.Id || entry?.User == user.Id || owners.All;
    }

    /// <summary>An image was named by when it was sent; the part that makes it unique says nothing. Others keep their own name.</summary>
    internal static string ShownName(string name) => name.IndexOf('/') is >= 0 and var slash ? name[(slash + 1)..] : name[..15] + name[UploadIndex.StampLength..];

    /// <summary>An uploaded image, whole or as a small picture; null when there is none to show.</summary>
    public async Task<(byte[] Data, string ContentType)?> ImageAsync(CurrentUser user, Guid runnerId, string name, bool thumbnail, CancellationToken ct)
    {
        if (!UploadName().IsMatch(name) || name.Contains('/')) return null;
        var level = await access.RunnerAsync(user, runnerId, ct);
        var entry = (await uploads.EntriesAsync(ct)).GetValueOrDefault(name[..UploadIndex.StampLength]);
        if (level < RunnerAccess.Use || !MaySee(user, level, await OwnersAsync(user, ct), entry, out _)) return null;
        var runner = await ReadyRunnerAsync(runnerId, ct);
        byte[]? data;
        if (thumbnail)
        {
            await _thumbnails.WaitAsync(ct);
            try
            {
                using var answer = await RunAsync(runner, "thumbnail", name, TimeSpan.FromSeconds(30), ct);
                data = answer.RootElement.TryGetProperty("image", out var image) ? image.GetBytesFromBase64() : null;
            }
            finally { _thumbnails.Release(); }
        }
        else data = await shell.DownloadBytesAsync(runner, $"{TerminalService.UploadFolder}/{name}", MaxImageBytes, ct);

        try { return data is null ? null : (data, SessionImageStore.ContentType(data)); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Deletes what the user may delete, each on its own: one that can't be deleted doesn't stop the others.</summary>
    public async Task<StorageDeleteResultDto> DeleteAsync(CurrentUser user, IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        if (keys.Count > StorageDeleteRequest.MaxKeys) throw new ArgumentException($"Delete at most {StorageDeleteRequest.MaxKeys} items at a time.");
        var result = new StorageDeleteResultDto([], 0, []);
        var owners = await OwnersAsync(user, ct);
        var attachments = new List<(string Key, StorageKind Kind, Guid Source, Guid Id)>();
        var sent = new List<(string Key, Guid Runner, string Name)>();
        foreach (var key in keys.Distinct())
        {
            var parts = key.Split(':', 3);
            if (parts.Length == 3 && Guid.TryParseExact(parts[1], "N", out var place))
            {
                if (parts[0] is "file" or "image" && Guid.TryParseExact(parts[2], "N", out var id))
                {
                    attachments.Add((key, parts[0] == "file" ? StorageKind.File : StorageKind.Image, place, id));
                    continue;
                }
                if (parts[0] == "upload" && UploadName().IsMatch(parts[2]))
                {
                    sent.Add((key, place, parts[2]));
                    continue;
                }
            }
            result.Failed.Add(new(key, "Not found."));
        }

        var bytes = await DeleteAttachmentsAsync(owners, attachments, result, ct);
        foreach (var group in sent.GroupBy(s => s.Runner))
            bytes += await DeleteUploadsAsync(user, owners, group.Key, group.Select(g => (g.Key, g.Name)).ToList(), result, ct);
        logger.LogInformation("{User} deleted {Count} items on the Storage page, {Bytes:0.0} MB; {Failed} failed", user.Username, result.Deleted.Count, bytes / 1e6, result.Failed.Count);
        return result with { Bytes = bytes };
    }

    private async Task<long> DeleteAttachmentsAsync(Owners owners, List<(string Key, StorageKind Kind, Guid Source, Guid Id)> wanted, StorageDeleteResultDto result, CancellationToken ct)
    {
        if (wanted.Count == 0) return 0;
        // By project: the copies in its other conversations go too, as deleting it in a conversation does.
        var sources = new[] { StorageKind.File, StorageKind.Image }.ToDictionary(k => k, k => Sources(k).Where(owners.OwnsSource).ToLookup(owners.ProjectOf));
        var changed = new HashSet<string>();
        long bytes = 0;
        foreach (var batch in wanted.Chunk(25))
        {
            // Not for longer than a few files: status checks and syncs of every Runner wait for this lock.
            using var held = await sessions.LockAsync(ct);
            foreach (var (key, kind, source, id) in batch)
            {
                if (!owners.OwnsSource(source))
                {
                    result.Failed.Add(new(key, "Not found, or not yours."));
                    continue;
                }
                try
                {
                    var project = owners.ProjectOf(source);
                    foreach (var copy in sources[kind][project])
                    {
                        if (kind == StorageKind.File && await files.GetAsync(copy, id, ct) is { } file && await files.DeleteAsync(copy, id, ct)) bytes += file.Bytes;
                        else if (kind == StorageKind.Image && await images.GetAsync(copy, id, ct) is { } image && await images.DeleteAsync(copy, id, ct)) bytes += image.Bytes;
                    }
                    changed.Add(project);
                    result.Deleted.Add(key);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Could not delete {Key}", key);
                    result.Failed.Add(new(key, "The Manager could not delete it."));
                }
            }
        }
        // Open conversations and projects show what they still have.
        foreach (var session in owners.Sessions.Where(s => changed.Contains(owners.ProjectOf(s.Id)))) events.SessionChanged(session.Id, session.AgentId);
        return bytes;
    }

    private async Task<long> DeleteUploadsAsync(CurrentUser user, Owners owners, Guid runnerId, List<(string Key, string Name)> wanted, StorageDeleteResultDto result, CancellationToken ct)
    {
        var level = await access.RunnerAsync(user, runnerId, ct);
        var entries = await uploads.EntriesAsync(ct);
        var allowed = new Dictionary<string, string>();
        foreach (var (key, name) in wanted)
        {
            if (level >= RunnerAccess.Use && MaySee(user, level, owners, entries.GetValueOrDefault(name[..UploadIndex.StampLength]), out _)) allowed[name] = key;
            else result.Failed.Add(new(key, "Not found, or not yours."));
        }
        if (allowed.Count == 0) return 0;
        long bytes = 0;
        try
        {
            var runner = await ReadyRunnerAsync(runnerId, ct);
            using var answer = await RunAsync(runner, "delete", allowed.Keys, TimeSpan.FromMinutes(2), ct);
            var gone = new List<string>();
            foreach (var deleted in answer.RootElement.GetProperty("deleted").EnumerateObject())
                if (allowed.Remove(deleted.Name, out var key))
                {
                    bytes += Math.Max(0, deleted.Value.GetInt64());
                    result.Deleted.Add(key);
                    gone.Add(deleted.Name);
                }
            foreach (var failed in answer.RootElement.GetProperty("failed").EnumerateObject())
                if (allowed.Remove(failed.Name, out var key)) result.Failed.Add(new(key, $"The Runner could not delete it: {failed.Value.GetString()}"));
            await uploads.ForgetAsync(gone, ct);
            foreach (var key in allowed.Values) result.Failed.Add(new(key, "The Runner did not say whether it was deleted."));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not delete uploads on Runner {Runner}", runnerId);
            foreach (var key in allowed.Values) result.Failed.Add(new(key, ex is InvalidOperationException ? ex.Message : "The Runner could not be reached."));
        }
        return bytes;
    }
}
