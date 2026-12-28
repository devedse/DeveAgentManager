using DeveAgentManager.Core.Data;

namespace DeveAgentManager.Contracts;

/// <summary>What can be deleted on the Storage page (docs/storage.md).</summary>
public enum StorageKind
{
    /// <summary>A file an agent shared (dam-tools share-file), on the Manager.</summary>
    File,

    /// <summary>An image an agent shared (dam-tools share-image), on the Manager.</summary>
    Image,

    /// <summary>A file someone pasted into or dropped on a terminal, on that terminal's Runner.</summary>
    Upload,
}

/// <param name="Key">Names it in <see cref="StorageDeleteRequest"/>; says where it is, never who may delete it.</param>
/// <param name="Bytes">What deleting it frees: every copy its project has (a copied conversation has its own).</param>
/// <param name="ProjectId">One of the place's <see cref="StoragePlaceDto.Projects"/>.</param>
/// <param name="File">A shared file as a conversation the user can open has it, to view it; null when none has it any more.</param>
/// <param name="Image">The same for a shared image.</param>
public sealed record StorageItemDto(string Key, StorageKind Kind, string Name, string Note, long Bytes, DateTime CreatedAt, string ProjectId,
    SessionFileDto? File = null, SessionImageDto? Image = null);

/// <param name="Deleted">The project is gone; what it shared or was sent stays.</param>
public sealed record StorageProjectDto(string Id, string Name, bool Deleted = false)
{
    /// <summary>Uploads that no conversation mentions, and attachments whose conversations are gone.</summary>
    public const string Unknown = "unknown";
}

/// <summary>A disk and what the user can see on it. What isn't listed (the system, other people's files) is the rest.</summary>
/// <param name="ConversationBytes">Conversations: the user's own on the Manager, every agent's on a Runner. Not deleted here.</param>
/// <param name="Finding">Projects of older uploads are being looked up in the conversations: the list will get better.</param>
public sealed record StoragePlaceDto(long? TotalBytes, long? FreeBytes, long ConversationBytes, List<StorageItemDto> Items, List<StorageProjectDto> Projects,
    bool Finding = false);

/// <summary>A Runner whose uploads are asked for separately, when it is ready. Its disk is as last measured.</summary>
public sealed record StorageRunnerDto(Guid Id, string Name, RunnerState State, long? TotalBytes, long? FreeBytes);

public sealed record StorageOverviewDto(StoragePlaceDto Manager, List<StorageRunnerDto> Runners);

/// <param name="Percent">How much of the conversations was read.</param>
public sealed record StorageFindingDto(bool Running, int Percent);

public sealed record StorageDeleteRequest(List<string> Keys)
{
    public const int MaxKeys = 500;
}

public sealed record StorageFailureDto(string Key, string Message);

/// <param name="Deleted">The keys that are gone now, also when something else deleted them before.</param>
public sealed record StorageDeleteResultDto(List<string> Deleted, long Bytes, List<StorageFailureDto> Failed);
