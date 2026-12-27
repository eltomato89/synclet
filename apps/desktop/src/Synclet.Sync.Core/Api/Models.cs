using System.Text.Json;
using System.Text.Json.Serialization;

namespace Synclet.Sync.Core.Api;

// Wire models of docs/sync/SYNC_API.md (Sync API v1). camelCase JSON; unknown response fields are ignored.

/// <summary>Space ids, item types and change ops of the wire contract.</summary>
public static class SyncIds
{
    /// <summary>API id of the user's own space (§3); requests for it send no <c>space</c> parameter.</summary>
    public const string PersonalSpace = "personal";
    public const string PersonalRoot = "root";
    public const string Folder = "folder";
    public const string File = "file";
    public const string Upsert = "upsert";
    public const string Delete = "delete";
}

/// <summary><c>onConflict</c> values of uploads and folder creation (§6.4, §8.1).</summary>
public static class OnConflict
{
    public const string Fail = "fail";
    public const string Rename = "rename";
}

/// <summary>Stable error codes (§1). Branch on these and the HTTP status, never on the message.</summary>
public static class SyncErrorCodes
{
    public const string Unauthorized = "unauthorized";
    public const string DeviceRevoked = "device_revoked";
    public const string Forbidden = "forbidden";
    public const string NotFound = "not_found";
    public const string NameConflict = "name_conflict";
    public const string InvalidMove = "invalid_move";
    public const string InvalidName = "invalid_name";
    public const string InvalidRequest = "invalid_request";
    public const string CursorExpired = "cursor_expired";
    public const string Conflict = "conflict";
    public const string PreconditionRequired = "precondition_required";
    public const string TooLarge = "too_large";
    public const string RangeNotSatisfiable = "range_not_satisfiable";
    public const string InsufficientStorage = "insufficient_storage";
    public const string SpaceUnavailable = "space_unavailable";
    public const string RateLimited = "rate_limited";
    /// <summary>Client-side, status 200: a bounded range request was answered with the whole file (content changed).</summary>
    public const string RangeIgnored = "range_ignored";
    /// <summary>Client-side: a local file keeps being written while it is uploaded.</summary>
    public const string FileChanging = "file_changing";
}

/// <summary>Per-item permissions (§4.5).</summary>
public sealed record SyncCapabilities
{
    public bool Read { get; init; } = true;
    public bool Write { get; init; }
    public bool Rename { get; init; }
    public bool Move { get; init; }
    public bool Delete { get; init; }
    public bool AddChildren { get; init; }
}

/// <summary>A file, folder or space root (§4). Items carry no path; it follows from the parent chain.</summary>
public sealed record SyncItem
{
    public string Id { get; init; } = "";
    /// <summary>Null only for space roots.</summary>
    public string? ParentId { get; init; }
    /// <summary><c>"folder"</c> or <c>"file"</c>.</summary>
    public string Type { get; init; } = SyncIds.File;
    /// <summary><c>"root"</c>, <c>"folder"</c> or <c>"file"</c>.</summary>
    public string Kind { get; init; } = SyncIds.File;
    /// <summary>Display name, unique per parent (§4.3).</summary>
    public string Name { get; init; } = "";
    public long Size { get; init; }
    public string? Mime { get; init; }
    public long? Version { get; init; }
    public string? Sha256 { get; init; }
    /// <summary>For <c>If-Match</c> on PATCH/DELETE; compare only for equality.</summary>
    public string Etag { get; init; } = "";
    /// <summary><c>"v&lt;version&gt;"</c> for files (<c>If-Match</c> on PUT, <c>If-Range</c>); null for folders.</summary>
    public string? ContentEtag { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ModifiedAt { get; init; }
    public SyncCapabilities Capabilities { get; init; } = new();
    /// <summary>API id of the item's space; absent from older servers (= personal).</summary>
    public string? SpaceId { get; init; }

    [JsonIgnore] public bool IsFolder => Type == SyncIds.Folder;

    [JsonIgnore] public string SpaceOrPersonal => SpaceId ?? SyncIds.PersonalSpace;
}

/// <summary>A space of the signed-in account (<c>GET /account</c>). Kind is "personal" or a shared kind.</summary>
public sealed record SyncSpace(string Id, string Kind, string Name, string RootId, bool CanWrite, string? Status)
{
    /// <summary>False while the space's storage is not mounted on the server (<c>status: "missing"</c>).</summary>
    [JsonIgnore] public bool IsAvailable => Status != "missing";
}

/// <summary>The signed-in account (§3).</summary>
public sealed record SyncAccount
{
    private readonly IReadOnlyList<SyncSpace>? _spaces;

    public string UserId { get; init; } = "";
    public string? Email { get; init; }
    public string DisplayName { get; init; } = "";
    /// <summary><c>"&lt;serverId&gt;:&lt;userId&gt;"</c>, the stable sync-root identifier.</summary>
    public string OrganizationId { get; init; } = "";
    /// <summary>The username.</summary>
    public string Slug { get; init; } = "";
    /// <summary>Only used for the implied personal space of servers without <c>spaces</c>.</summary>
    public bool CanWrite { get; init; } = true;

    /// <summary>
    /// Every space the user can read, personal first. A server before Phase 4 sends no <c>spaces</c>; the
    /// personal space is implied then.
    /// </summary>
    public IReadOnlyList<SyncSpace> Spaces
    {
        get => _spaces ?? [new SyncSpace(SyncIds.PersonalSpace, SyncIds.PersonalSpace, "Meine Dateien", SyncIds.PersonalRoot, CanWrite, null)];
        init => _spaces = value;
    }

    /// <summary>0 = no quota.</summary>
    public long QuotaBytes { get; init; }
    public long UsedBytes { get; init; }
    public long MaxUploadBytes { get; init; }
    /// <summary>Change cursor of the personal space.</summary>
    public string Cursor { get; init; } = "";
}

/// <summary><c>GET /items/:id/children</c> (§4.6). <see cref="Cursor"/> of the first page is the space's cursor.</summary>
public sealed record ChildrenPage(IReadOnlyList<SyncItem> Items, string? NextPageToken, string Cursor);

/// <summary><c>GET /changes</c> (§5). Holds only <c>upsert</c> (with item) and <c>delete</c> (with id) entries.</summary>
public sealed record ChangesPage(IReadOnlyList<SyncChange> Changes, string Cursor, bool HasMore);

/// <summary><c>{op:"upsert", item}</c> or <c>{op:"delete", id}</c>.</summary>
public sealed record SyncChange(string Op, SyncItem? Item, string? Id);

/// <summary>A registered device (§2.2).</summary>
public sealed record SyncDevice
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Platform { get; init; } = "";
    public string AppVersion { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastSeenAt { get; init; }
    /// <summary>In <c>GET /devices</c>: true for the calling device token.</summary>
    public bool? Current { get; init; }
}

/// <summary><c>POST /devices</c> → <c>201 { device, token, account }</c> (§2.2). The token is shown only once.</summary>
public sealed record DeviceRegistration(SyncDevice Device, string Token, SyncAccount Account);

internal sealed record CursorResponse(string Cursor);

internal sealed record CreateFolderRequest(string ParentId, string Type, string Name, string OnConflict);

internal sealed record PatchItemRequest(string? Name, string? ParentId);

/// <summary>Error body <c>{ statusCode, message, code, item? }</c>; <c>message</c> may be a string array.</summary>
internal sealed record ErrorBody(JsonElement? Message, string? Code, SyncItem? Item)
{
    public string? MessageText => Message switch
    {
        { ValueKind: JsonValueKind.String } m => m.GetString(),
        { ValueKind: JsonValueKind.Array } m => string.Join("; ", m.EnumerateArray().Select(e => e.ToString())),
        _ => null,
    };
}

/// <summary>Source-generated JSON metadata of the wire models (camelCase, nulls not written).</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SyncItem))]
[JsonSerializable(typeof(SyncAccount))]
[JsonSerializable(typeof(ChildrenPage))]
[JsonSerializable(typeof(ChangesPage))]
[JsonSerializable(typeof(SyncDevice))]
[JsonSerializable(typeof(List<SyncDevice>))]
[JsonSerializable(typeof(DeviceRegistration))]
[JsonSerializable(typeof(CursorResponse))]
[JsonSerializable(typeof(CreateFolderRequest))]
[JsonSerializable(typeof(PatchItemRequest))]
[JsonSerializable(typeof(ErrorBody))]
internal sealed partial class SyncJsonContext : JsonSerializerContext;
