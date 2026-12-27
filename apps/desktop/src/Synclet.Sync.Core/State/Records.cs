using Synclet.Sync.Core.Api;

namespace Synclet.Sync.Core.State;

/// <summary>A cached item as stored in the state database: the wire fields plus whether its children are listed.</summary>
public sealed record ItemRecord(
    string Id,
    string SpaceId,
    string? ParentId,
    string Name,
    bool IsFolder,
    long Size,
    long? Version,
    string Etag,
    string? ContentEtag,
    string? Sha256,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    SyncCapabilities Capabilities,
    bool Listed);

/// <summary>
/// A queued upload. <see cref="Key"/> identifies the target (one pending row per key), <see cref="SpaceId"/> the space it
/// was queued for (null: unknown).
/// </summary>
public sealed record UploadRow(
    long Id,
    string Key,
    string Kind,
    string? ItemId,
    string? ParentId,
    string? Name,
    string LocalPath,
    string? BaseEtag,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    string? LastError,
    string? SpaceId);
