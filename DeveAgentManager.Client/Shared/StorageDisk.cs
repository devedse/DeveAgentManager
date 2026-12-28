using DeveAgentManager.Contracts;

namespace DeveAgentManager.Client.Shared;

/// <summary>A part of a disk's bar: what fills it, in its own colour everywhere on the page.</summary>
public sealed record StoragePart(string Name, string Color, long Bytes, string About);

/// <summary>What fills a disk, for its card on the Storage page.</summary>
/// <param name="Parts">In the bar's order, the rest of what is used last. Empty while only its size is known.</param>
public sealed record StorageDisk(string Name, long Total, long Free, List<StoragePart> Parts)
{
    public long Used => Math.Max(0, Total - Free);
    public bool AlmostFull => Total > 0 && Used > Total * 0.85;
    public double Percent(long bytes) => Total <= 0 ? 0 : Math.Clamp(100.0 * bytes / Total, 0, 100);

    public static StorageDisk? Create(string name, bool manager, long? total, long? free, StoragePlaceDto? place)
    {
        if (total is not > 0 || free is null) return null;
        var disk = new StorageDisk(name, total.Value, free.Value, []);
        if (place is null) return disk;
        long Sum(StorageKind kind) => place.Items.Where(i => i.Kind == kind).Sum(i => i.Bytes);
        disk.Parts.Add(new("Conversations", "st-conversations", place.ConversationBytes, manager
            ? "The saved history of your conversations, with backups. Delete those you don't need on the Sessions page."
            : "What the harnesses keep of each conversation, to continue it. Not deleted here."));
        if (manager)
        {
            disk.Parts.Add(new("Shared files", "st-files", Sum(StorageKind.File), "Builds, reports and other files your agents shared."));
            disk.Parts.Add(new("Shared images", "st-images", Sum(StorageKind.Image), "Screenshots and charts your agents shared."));
        }
        else disk.Parts.Add(new("Your uploads", "st-uploads", Sum(StorageKind.Upload), "Images and files you pasted or dropped into terminals."));
        disk.Parts.Add(new("Everything else", "st-rest", Math.Max(0, disk.Used - disk.Parts.Sum(p => p.Bytes)), manager
            ? "The system, other programs and other people's files." : "The system, projects, build output and caches."));
        return disk;
    }
}
