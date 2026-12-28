using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DeveAgentManager.Contracts;
using DeveAgentManager.Core.Configuration;
using DeveAgentManager.Core.Data;
using DeveAgentManager.Core.Sessions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DeveAgentManager.Core.Storage;

/// <summary>
/// Whose the uploads on the Runners are, and for which project (docs/storage.md). New ones are recorded as they arrive.
/// Older ones are looked up in the Manager's saved conversations, which mention an upload by its path; each part of a
/// conversation is read once. What Runners say about their uploads is never used for this.
/// </summary>
public sealed partial class UploadIndex(ManagerOptions options, IDbContextFactory<ManagerDbContext> factory, SessionService sessions, ILogger<UploadIndex> logger)
{
    /// <param name="User">Who sent it; null for one found in a conversation.</param>
    /// <param name="Agent">The agent it was sent to; null for a Runner's shell.</param>
    /// <param name="Session">The conversation that mentions it, or that was active when it was sent.</param>
    /// <param name="ProjectName">Kept for when the project is gone.</param>
    internal sealed record Entry(Guid? User = null, Guid? Agent = null, Guid? Session = null, Guid? Project = null, string? ProjectName = null);

    /// <summary>How far a conversation was read: up to these bytes of this generation of its saved history.</summary>
    internal sealed record Scanned(string File, long Bytes);

    private sealed class Data
    {
        public Dictionary<string, Entry> Uploads { get; set; } = [];
        public Dictionary<Guid, Scanned> Scanned { get; set; } = [];
    }

    internal const int StampLength = 24; // 20261228-105623-38cdaf52
    private const int BlockBytes = 1 << 20;
    /// <summary>Conversations grow all the time, and what they say about older uploads hardly changes.</summary>
    private static readonly TimeSpan Between = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(10);
    private static readonly byte[] Marker = ".deveagentmanager/uploads/"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _finding = new();
    private Data? _data;
    private Task _search = Task.CompletedTask;
    private DateTime _searchedAt = DateTime.MinValue;
    private volatile int _percent;

    private string FilePath => Path.Combine(options.DataDirectory, "uploads.json");

    [GeneratedRegex(@"\A\d{8}-\d{6}-[0-9a-f]{8}\z")]
    private static partial Regex Stamp();

    /// <summary>What tells an upload apart on every Runner: the part of its name the Manager made up.</summary>
    internal static string? StampOf(string name) => name.Length >= StampLength && Stamp().IsMatch(name[..StampLength]) ? name[..StampLength] : null;

    // Called under _gate.
    private async Task<Data> ReadAsync(CancellationToken ct)
    {
        if (_data is not null) return _data;
        if (!File.Exists(FilePath)) return _data = new();
        try
        {
            await using var stream = File.OpenRead(FilePath);
            return _data = await JsonSerializer.DeserializeAsync<Data>(stream, Json, ct) ?? new();
        }
        catch (JsonException ex)
        {
            // Nothing is lost for good: conversations are read again.
            logger.LogWarning(ex, "The record of uploads is damaged; starting a new one");
            return _data = new();
        }
    }

    // Called under _gate.
    private async Task WriteAsync(CancellationToken ct)
    {
        var temporary = FilePath + ".tmp";
        await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(_data, Json), ct);
        File.Move(temporary, FilePath, overwrite: true);
    }

    internal async Task<Dictionary<string, Entry>> EntriesAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return new((await ReadAsync(ct)).Uploads); }
        finally { _gate.Release(); }
    }

    /// <summary>Records a new upload with the agent's project and conversation. Never fails the upload itself.</summary>
    public async Task RecordAsync(string name, Guid? user, Guid? agent, CancellationToken ct = default)
    {
        try
        {
            if (StampOf(name) is not { } stamp) return;
            var entry = new Entry(user, agent);
            if (agent is not null)
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                var found = await db.Agents.AsNoTracking().Where(a => a.Id == agent)
                    .Select(a => new { a.ProjectId, Name = a.Project == null ? a.Name : a.Project.Name }).SingleOrDefaultAsync(ct);
                var session = await db.Sessions.AsNoTracking().Where(s => s.AgentId == agent).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
                entry = entry with { Session = session, Project = found?.ProjectId, ProjectName = found?.Name };
            }

            await _gate.WaitAsync(ct);
            try
            {
                (await ReadAsync(ct)).Uploads[stamp] = entry;
                await WriteAsync(ct);
            }
            finally { _gate.Release(); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not record which project an upload is for");
        }
    }

    /// <summary>Forgets uploads that were deleted.</summary>
    internal async Task ForgetAsync(IEnumerable<string> names, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var data = await ReadAsync(ct);
            var removed = false;
            foreach (var name in names) removed |= StampOf(name) is { } stamp && data.Uploads.Remove(stamp);
            if (removed) await WriteAsync(ct);
        }
        finally { _gate.Release(); }
    }

    public StorageFindingDto Finding
    {
        get { lock (_finding) return new(!_search.IsCompleted, _percent); }
    }

    /// <summary>
    /// Looks for uploads in what wasn't read yet of the conversations used since <paramref name="since"/>, in the
    /// background: the first time that can be many gigabytes. True while it runs.
    /// </summary>
    internal bool StartFinding(DateTime since)
    {
        lock (_finding)
        {
            if (!_search.IsCompleted) return true;
            if (DateTime.UtcNow - _searchedAt < Between) return false;
            _percent = 0;
            _search = Task.Run(async () =>
            {
                try { await FindAsync(since, CancellationToken.None); }
                catch (Exception ex) { logger.LogWarning(ex, "Could not look up the projects of uploads"); }
                finally { lock (_finding) _searchedAt = DateTime.UtcNow; }
            });
            return true;
        }
    }

    private sealed record Candidate(Guid Id, Guid? Agent, Guid? Project, string? ProjectName, DateTime CreatedAt, DateTime UpdatedAt)
    {
        /// <summary>Of several conversations that mention an upload, the oldest that was in use when it was sent has it.</summary>
        public (bool, DateTime) Rank(DateTime sent) => (CreatedAt.AddDays(-1) > sent || UpdatedAt.AddDays(1) < sent, CreatedAt);
    }

    internal async Task FindAsync(DateTime since, CancellationToken ct)
    {
        List<Candidate> candidates;
        await using (var db = await factory.CreateDbContextAsync(ct))
            candidates = await db.Sessions.AsNoTracking().Select(s => new Candidate(s.Id, s.WorkspaceAgentId ?? s.AgentId,
                s.ProjectId ?? (s.WorkspaceAgent == null ? null : s.WorkspaceAgent.ProjectId),
                s.Project != null ? s.Project.Name : s.WorkspaceAgent == null ? null : s.WorkspaceAgent.Name, s.CreatedAt, s.UpdatedAt)).ToListAsync(ct);
        var byId = candidates.ToDictionary(c => c.Id);

        Dictionary<Guid, Scanned> scanned;
        await _gate.WaitAsync(ct);
        try
        {
            var data = await ReadAsync(ct);
            foreach (var gone in data.Scanned.Keys.Where(id => !byId.ContainsKey(id)).ToList()) data.Scanned.Remove(gone);
            scanned = new(data.Scanned);
        }
        finally { _gate.Release(); }

        var work = new List<(Candidate Session, string File, long From, long To)>();
        foreach (var session in candidates.Where(c => c.UpdatedAt >= since.AddDays(-1)).OrderByDescending(c => c.UpdatedAt))
        {
            if (await sessions.HistoryVersionAsync(session.Id, ct) is not { } version) continue;
            var from = scanned.TryGetValue(session.Id, out var before) && before.File == version.File ? before.Bytes : 0;
            if (from < version.Bytes) work.Add((session, version.File, from, version.Bytes));
        }

        long total = Math.Max(1, work.Sum(w => w.To - w.From)), read = 0;
        var pending = new List<(Candidate Session, Scanned Scanned, HashSet<string> Found)>();
        var saved = DateTime.UtcNow;
        foreach (var (session, file, from, _) in work)
        {
            try
            {
                using var history = await sessions.OpenHistoryAsync(session.Id, ct);
                // Replaced since: the next search reads the new one.
                if (history is null || (await sessions.HistoryVersionAsync(session.Id, ct))?.File != file || history.Bytes < from) continue;
                var found = new HashSet<string>();
                await using (var stream = history.Read(Math.Max(0, from - Overlap)))
                    await MentionsAsync(stream, found, bytes => _percent = (int)Math.Min(99, 100 * (read += bytes) / total), ct);
                pending.Add((session, new(file, history.Bytes), found));
            }
            catch (IOException ex) { logger.LogDebug(ex, "Could not search conversation {Session} for uploads", session.Id); }

            if (DateTime.UtcNow - saved >= SaveEvery)
            {
                await SaveAsync(pending, byId, ct);
                saved = DateTime.UtcNow;
            }
        }
        await SaveAsync(pending, byId, ct);
        if (work.Count > 0) logger.LogInformation("Looked for uploads in {Bytes:0} MB of {Count} conversations", read / 1e6, work.Count);
    }

    private async Task SaveAsync(List<(Candidate Session, Scanned Scanned, HashSet<string> Found)> pending, Dictionary<Guid, Candidate> sessions, CancellationToken ct)
    {
        if (pending.Count == 0) return;
        await _gate.WaitAsync(ct);
        try
        {
            var data = await ReadAsync(ct);
            foreach (var (session, scanned, found) in pending)
            {
                data.Scanned[session.Id] = scanned;
                foreach (var stamp in found)
                {
                    if (data.Uploads.TryGetValue(stamp, out var known))
                    {
                        // Recorded when it was sent, or a better match already.
                        if (known.User is not null) continue;
                        var sent = SentAt(stamp);
                        if (known.Session is { } id && sessions.TryGetValue(id, out var other) && other.Rank(sent).CompareTo(session.Rank(sent)) <= 0) continue;
                    }
                    data.Uploads[stamp] = new(null, session.Agent, session.Id, session.Project, session.ProjectName);
                }
            }
            await WriteAsync(ct);
            pending.Clear();
        }
        finally { _gate.Release(); }
    }

    /// <summary>When it was sent, by the Manager's clock, from its name.</summary>
    internal static DateTime SentAt(string stamp) => DateTime.TryParseExact(stamp[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal,
        out var at) ? at : DateTime.MinValue;

    /// <summary>A mention that was cut off by the end of what was read before.</summary>
    internal static readonly int Overlap = Marker.Length + StampLength;

    /// <summary>The uploads whose path is in the stream. Reads block by block: one record can hold many images.</summary>
    internal static async Task MentionsAsync(Stream stream, HashSet<string> found, Action<long>? progress, CancellationToken ct)
    {
        var buffer = new byte[Overlap + BlockBytes];
        var kept = 0;
        while (await stream.ReadAsync(buffer.AsMemory(kept), ct) is > 0 and var count)
        {
            Collect(buffer.AsSpan(0, kept + count), found);
            var tail = Math.Min(Overlap, kept + count);
            buffer.AsSpan(kept + count - tail, tail).CopyTo(buffer);
            kept = tail;
            progress?.Invoke(count);
        }
    }

    private static void Collect(ReadOnlySpan<byte> data, HashSet<string> found)
    {
        while (data.IndexOf(Marker) is >= 0 and var at)
        {
            data = data[(at + Marker.Length)..];
            if (data.Length < StampLength) return;
            var stamp = System.Text.Encoding.Latin1.GetString(data[..StampLength]);
            if (Stamp().IsMatch(stamp)) found.Add(stamp);
        }
    }
}
