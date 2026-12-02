// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// API DTOs. Explicit records (no dictionaries of object) so the whole surface stays
// source-generation/AOT clean; every type here is registered in FlintJsonContext, except
// the multipart-form request records, which never bind JSON.

using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Migration;
using FlintLauncher.Core.Minecraft;
using FlintLauncher.Core.ModPlatform;
using FlintLauncher.Core.ModPlatform.Flame;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Services;
using Microsoft.Extensions.Validation;

namespace FlintLauncher.Web.Models;

// ------------------------------------------------------------------ meta

public sealed record HealthResponse(string Status);

public sealed record InfoResponse(
    string Name,
    string Version,
    string UserAgent,
    string MetaUrl,
    bool JavaDownloaderEnabled);

/// <summary>Uniform error body. The optional <c>errors</c> member carries the failures
/// behind an <c>invalid_request</c> — camelCase member paths, each mapping to the messages
/// reported for that member — and is omitted on every other error code.</summary>
public sealed record ErrorResponse(
    string Code,
    string Message,
    string? Detail = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, string[]>? Errors = null);

/// <summary>Uniform error envelope: {"error":{"code":"...","message":"...","errors":{...}}} —
/// the errors member appears only when the failures carry member paths.</summary>
public sealed record ApiErrorEnvelope(ErrorResponse Error);

// ------------------------------------------------------------------ instances

/// <summary>One entry of GET /instances (the wire shape): every handle of the
/// addressing chain is exposed — uuid (the only persistent reference form), inode (0 on
/// platforms without stat inode support, e.g. Windows) and dirName (compat/display; the
/// "id" field keeps serving the same dirname so existing clients do not break the
/// chain).</summary>
public sealed record InstanceSummary(
    string Id,
    string Uuid,
    long Inode,
    string DirName,
    string Name,
    string IconKey,
    string Group,
    long LastLaunchTime,
    long TotalTimePlayed,
    bool Running,
    string InstanceType);

public sealed record InstanceDetail(
    string Id,
    string Uuid,
    long Inode,
    string DirName,
    string Name,
    string IconKey,
    string Group,
    long LastLaunchTime,
    long TotalTimePlayed,
    bool Running,
    string InstanceType,
    string Notes,
    string GameRoot);

/// <summary>POST /instances/vanilla body: both name members are display strings that must
/// not be blank. The blankness rule is <c>IValidatableObject</c> because the stock
/// <c>RegularExpression</c> cannot express it: it passes empty strings and full-matches its
/// pattern, so <c>\S</c> reads "exactly one non-whitespace character".</summary>
public sealed record VanillaCreateRequest(
    string Name,
    string McVersion,
    string? IconKey = null,
    string? Group = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return new ValidationResult(
                "The field Name must not be blank.", [nameof(Name)]);
        }

        if (string.IsNullOrWhiteSpace(McVersion))
        {
            yield return new ValidationResult(
                "The field McVersion must not be blank.", [nameof(McVersion)]);
        }
    }
}

public sealed record InstanceCreatedResponse(string Id, string Name);

public sealed record ImportRequest(
    string Url,
    string? Name = null,
    Dictionary<string, bool>? OptionalMods = null) : IValidatableObject
{
    /// <summary>The pack source is an absolute URL of a scheme the import task fetches:
    /// http, https or file.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "file"))
        {
            yield return new ValidationResult(
                "The field Url must be an absolute http(s)/file URL.", [nameof(Url)]);
        }
    }
}

public sealed record TaskAcceptedResponse(string TaskId);

public sealed record PatchInstanceRequest(
    string? Name = null,
    string? IconKey = null,
    string? Notes = null,
    string? Group = null);

// ------------------------------------------------------------------ settings

public sealed record SettingsPutRequest(
    [property: JsonPropertyName("overrides")]
    JsonElement Overrides) : IValidatableObject
{
    /// <summary>The overrides member carries the {setting: value} map, so it must be a
    /// JSON object.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Overrides.ValueKind != JsonValueKind.Object)
        {
            yield return new ValidationResult(
                "The field Overrides must be a JSON object.", [nameof(Overrides)]);
        }
    }
}

// ------------------------------------------------------------------ launch / tasks

/// <summary>POST /instances/{ref}/launch body: the launch mode (normal/offline/demo,
/// matched case-insensitively), the offline player name, the account to launch with and
/// the optional direct join target ("server" or "world" — at most one of the two).</summary>
public sealed record LaunchRequest(
    string Mode = "normal",
    string? OfflineName = null,
    string? AccountProfileId = null,
    LaunchJoinServer? Server = null,
    string? World = null) : IValidatableObject
{
    /// <summary>The body's rules: the mode parses (the rule stays case-insensitive, which
    /// the ordinal <c>OneOf</c> cannot express, and the handler's LaunchMode switch mirrors
    /// it), and the two join targets are mutually exclusive — a whitespace-only world
    /// counts as unset, exactly like the handler's world branch.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Mode.ToLowerInvariant() is not ("normal" or "offline" or "demo"))
        {
            yield return new ValidationResult(
                "The field Mode must be one of: 'normal', 'offline', 'demo'.", [nameof(Mode)]);
        }

        if (Server is not null && !string.IsNullOrWhiteSpace(World))
        {
            yield return new ValidationResult(
                "'server' and 'world' are mutually exclusive join targets.",
                [nameof(Server), nameof(World)]);
        }
    }
}

/// <summary>POST /instances/{id}/launch optional direct join target ("server": {address,
/// port?}): bypasses the instance JoinServerOnLaunch setting (LaunchController.setTargetToJoin).
/// port omitted = Minecraft's address parsing default (25565, with SRV lookup). The address
/// must not be blank — an <c>IValidatableObject</c> rule because the stock
/// <c>RegularExpression</c> passes empty strings and full-matches its pattern.</summary>
public sealed record LaunchJoinServer(
    string Address,
    [property: Range(0, 65535)] int? Port = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Address))
        {
            yield return new ValidationResult(
                "The field Address must not be blank.", [nameof(Address)]);
        }
    }
}

public sealed record TaskProgressDto(long Current, long Total);

/// <summary>One applied/found mod update, exposed through TaskView.Result (mods-update).</summary>
public sealed record ModUpdateEntryView(string File, string From, string To, string Provider);

public sealed record ModInstallEntryView(
    string File,
    string Provider,
    string ProjectId,
    string Version,
    bool IsDependency,
    string? RequiredBy);

/// <summary>Optional terminal payload of a task (mods-update sets Updates, mods-install sets
/// Installed, the export tasks set OutputPath).</summary>
public sealed record TaskResultView(
    IReadOnlyList<ModUpdateEntryView>? Updates,
    IReadOnlyList<ModInstallEntryView>? Installed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? OutputPath = null);

public sealed record TaskView(
    string Id,
    string Kind,
    string State,
    string Status,
    TaskProgressDto Progress,
    string? FailReason,
    string? InstanceId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    TaskResultView? Result = null);

public sealed record LogLineDto(int Index, string Level, string Line);

public sealed record TaskLogResponse(IReadOnlyList<LogLineDto> Lines);

// ------------------------------------------------------------------ accounts

public sealed record AccountView(string ProfileId, string Name, string Type, bool IsDefault);

/// <summary>POST /accounts/offline body: the user name of the offline account to
/// create (a blank value is refused). The blankness rule is <c>IValidatableObject</c>
/// because the stock <c>RegularExpression</c> cannot express it: it passes empty strings
/// and full-matches its pattern, so <c>\S</c> reads "exactly one non-whitespace character".
/// JSON null and an absent member stay declaration binding failures (section 5.1), so the
/// rule only sees real strings.</summary>
public sealed record OfflineAccountRequest(string Name) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return new ValidationResult(
                "The field Name must not be blank.", [nameof(Name)]);
        }
    }
}

public sealed record DeviceCodeStartResponse(
    string UserCode,
    string VerificationUri,
    int ExpiresInSeconds,
    string DeviceId);

public sealed record DeviceCodePollResponse(string State, AccountView? Account);

// ------------------------------------------------------------------ java / modplatform

public sealed record JavaView(string Path, string Version, string Architecture);

public sealed record ModrinthSearchResultView(
    string Id,
    string Slug,
    string Title,
    string IconUrl,
    string Author,
    long Downloads);

// ------------------------------------------------------------------ modplatform

/// <summary>A CurseForge search hit mapped through FlameMod.LoadIndexedPack.</summary>
public sealed record FlameSearchResult(
    string Id,
    string Slug,
    string Name,
    string IconUrl,
    string? Author,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? Downloads);

/// <summary>An indexed project version (Modrinth /project/{id}/version or Flame /mods/{id}/files).</summary>
public sealed record ProviderVersionView(
    string Id,
    string VersionNumber,
    string Date,
    string Filename,
    string DownloadUrl,
    IReadOnlyList<string> Loaders,
    IReadOnlyList<string> McVersions);

/// <summary>A mod installed in an instance's mods folder.</summary>
public sealed record InstalledModView(
    string FileName,
    string? Name,
    string? Version,
    string? Provider,
    bool Enabled);

/// <summary>One entry of the POST /instances/{id}/mods/install body: the provider the
/// selection installs from ("modrinth"/"flame", trimmed and matched case-insensitively),
/// the provider's project id (never blank), and the pinned version (omitted = the
/// project's latest).</summary>
public sealed record ModInstallSelection(
    string Provider,
    string ProjectId,
    string? VersionId = null) : IValidatableObject
{
    /// <summary>The provider names one of the two integrated mod platforms (the rule keeps
    /// the TryParseProvider matching so an unknown name is refused before the task starts),
    /// and the project id is not blank — a rule the stock <c>RegularExpression</c> cannot
    /// express (it passes empty strings and full-matches its pattern).</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(ProjectId))
        {
            yield return new ValidationResult(
                "The field ProjectId must not be blank.", [nameof(ProjectId)]);
        }

        if (!ModPlatformTasks.TryParseProvider(Provider, out _))
        {
            yield return new ValidationResult(
                "The field Provider must be 'modrinth' or 'flame'.", [nameof(Provider)]);
        }
    }
}

/// <summary>POST /instances/{id}/mods/update optional body (filter by installed file names).
/// ReleaseTypes are the channels allowed for this run ("Release"/"Beta"/"Alpha",
/// case-insensitive); when omitted the global ModUpdateReleaseTypes setting applies.</summary>
public sealed record ModsUpdateRequest(
    IReadOnlyList<string>? Mods = null,
    IReadOnlyList<string>? ReleaseTypes = null) : IValidatableObject
{
    /// <summary>The update pass filters on the parsed channels, so every entry the body
    /// names must read as one — the FromString matching stays case-insensitive.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ReleaseTypes is { } types && types.Any(type => !IndexedVersionType.FromString(type).IsValid))
        {
            yield return new ValidationResult(
                "Each ReleaseTypes entry must be 'Release', 'Beta' or 'Alpha'.", [nameof(ReleaseTypes)]);
        }
    }
}

/// <summary>A provider category (Flame /categories or Modrinth /tag/category; Modrinth has
/// no numeric ids, so the id is the category name like the core LoadCategories mapping).</summary>
public sealed record ProviderCategoryView(string Id, string Name, string Icon);

/// <summary>The plain-text body of a project description / file changelog.</summary>
public sealed record ProviderBodyView(string Body);

// ------------------------------------------- provider route and query parameters

/// <summary>The vocabularies of the mod-platform provider parameters and the parses their
/// rules assert: a rule passes only where the handler's parse of the same value succeeds.</summary>
internal static class ProviderQueries
{
    /// <summary>The search <c>type</c> values, trimmed and lowercase, and the resource type
    /// each names (the value set of the C++ resource-type search surfaces).</summary>
    private static readonly Dictionary<string, ResourceType> SearchTypes = new(StringComparer.Ordinal)
    {
        ["mods"] = ResourceType.Mod,
        ["resourcepacks"] = ResourceType.ResourcePack,
        ["texturepacks"] = ResourceType.TexturePack,
        ["shaderpacks"] = ResourceType.ShaderPack,
        ["datapacks"] = ResourceType.DataPack,
        ["modpacks"] = ResourceType.Modpack,
        ["worlds"] = ResourceType.World,
    };

    /// <summary>The loaders Modrinth search can facet (the C++ ModrinthAPI
    /// getModLoaderStrings set — DataPack facets exist, Cauldron is not a search loader).</summary>
    public static readonly ModLoaderType[] ModrinthSearchLoaders =
    [
        ModLoaderType.NeoForge, ModLoaderType.Forge, ModLoaderType.Fabric,
        ModLoaderType.Quilt, ModLoaderType.LiteLoader, ModLoaderType.DataPack,
        ModLoaderType.Babric, ModLoaderType.Bta, ModLoaderType.LegacyFabric,
        ModLoaderType.Ornithe, ModLoaderType.Rift,
    ];

    /// <summary>The provider a {provider} route value names; null when it names neither
    /// integrated mod platform.</summary>
    public static ResourceProvider? ProviderOf(string provider) =>
        ModPlatformTasks.TryParseProvider(provider, out var parsed) ? parsed : null;

    /// <summary>The {provider} route value names neither integrated mod platform.</summary>
    public static ValidationResult? UnknownProvider(string provider) =>
        ProviderOf(provider) is { }
            ? null
            : new ValidationResult("The field Provider must be 'modrinth' or 'flame'.", ["Provider"]);

    /// <summary>A search <c>type</c> that names no resource type, or that names worlds for
    /// Modrinth, which has no world project type.</summary>
    public static ValidationResult? UnsupportedType(string provider, string type) =>
        SearchTypeOf(type) switch
        {
            null => new ValidationResult(
                $"The field Type must be one of: {string.Join(", ", SearchTypes.Keys.Select(name => $"'{name}'"))}.",
                ["Type"]),
            ResourceType.World when ProviderOf(provider) == ResourceProvider.Modrinth => new ValidationResult(
                "The field Type must not be 'worlds' for modrinth.", ["Type"]),
            _ => null,
        };

    /// <summary>A <c>loader</c> the provider's search does not take, parsed the way the search
    /// passes parse it: CurseForge filters NeoForge/Forge/Fabric/Quilt only, and Modrinth
    /// facets the loaders of <see cref="ModrinthSearchLoaders"/>.</summary>
    public static ValidationResult? UnsupportedLoader(string provider, string loader)
    {
        if (string.IsNullOrWhiteSpace(loader) || ProviderOf(provider) is not { } parsed)
        {
            return null;
        }

        var flags = ModIndex.GetModLoaderFromString(loader.Trim().ToLowerInvariant());
        var searched = parsed == ResourceProvider.Flame
            ? FlameMod.ValidateModLoaders(flags)
            : ModrinthSearchLoaders.Any(known => (flags & known) != 0);
        return searched
            ? null
            : new ValidationResult(
                $"The field Loader must name a mod loader that {(parsed == ResourceProvider.Flame ? "CurseForge" : "Modrinth")} searches.",
                ["Loader"]);
    }

    /// <summary>The resource type a search <c>type</c> value names: the mod search when the
    /// value is absent (like the C++ mod search pages), null when it names none.</summary>
    public static ResourceType? SearchTypeOf(string type)
    {
        var name = type.Trim().ToLowerInvariant();
        return name.Length == 0 ? ResourceType.Mod
            : SearchTypes.TryGetValue(name, out var resourceType) ? resourceType : null;
    }

    /// <summary>The resource type a handler searches for: the mod search for any value the
    /// rule refused as well, so the parse never fails.</summary>
    public static ResourceType ParseSearchType(string type) => SearchTypeOf(type) ?? ResourceType.Mod;

    /// <summary>The provider-side resource type of a search type: texture packs share the
    /// resource-pack class/type on both providers (the C++ texture-pack models derive from the
    /// resource-pack ones).</summary>
    public static ResourceType NormalizeSearchType(ResourceType type) =>
        type == ResourceType.TexturePack ? ResourceType.ResourcePack : type;

    /// <summary>Whether a value reads as the Int32 id the CurseForge operations take, so
    /// <see cref="ParseCurseForgeId"/> of a value the rule accepted cannot fail.</summary>
    public static bool IsCurseForgeId(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    public static int ParseCurseForgeId(string value) =>
        int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
}

/// <summary>GET /modplatform/{provider}/search parameters: the provider route value, the
/// resource <c>type</c> searched (default mods) and the pass-through filters. The provider,
/// type and loader keep the matching they always had — trimmed and case-insensitive.</summary>
public sealed record ProviderSearchQuery(
    string Provider,
    string Type = "",
    string Query = "",
    string Version = "",
    string Loader = "",
    string Index = "",
    int Offset = 0) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ProviderQueries.UnknownProvider(Provider) is { } unknownProvider)
        {
            yield return unknownProvider;
        }

        if (ProviderQueries.UnsupportedType(Provider, Type) is { } unsupportedType)
        {
            yield return unsupportedType;
        }

        if (ProviderQueries.UnsupportedLoader(Provider, Loader) is { } unsupportedLoader)
        {
            yield return unsupportedLoader;
        }
    }
}

/// <summary>GET /modplatform/{provider}/categories parameters: the <c>type</c> selects the
/// category family; on CurseForge an explicit <c>classId</c> wins over it (search hits carry
/// the raw CurseForge class id), and Modrinth has no class ids to ignore it for.</summary>
public sealed record ProviderCategoriesQuery(
    string Provider,
    string Type = "",
    string ClassId = "") : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ProviderQueries.UnknownProvider(Provider) is { } unknownProvider)
        {
            yield return unknownProvider;
        }

        if (ProviderQueries.UnsupportedType(Provider, Type) is { } unsupportedType)
        {
            yield return unsupportedType;
        }

        if (ProviderQueries.ProviderOf(Provider) == ResourceProvider.Flame &&
            !string.IsNullOrWhiteSpace(ClassId) &&
            !ProviderQueries.IsCurseForgeId(ClassId))
        {
            yield return new ValidationResult("The field ClassId must be a number.", [nameof(ClassId)]);
        }
    }
}

/// <summary>GET /modplatform/{provider}/mods/{projectId}/description route parameters: on
/// CurseForge the project id is the numeric one.</summary>
public sealed record ProviderProjectQuery(string Provider, string ProjectId) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ProviderQueries.UnknownProvider(Provider) is { } unknownProvider)
        {
            yield return unknownProvider;
        }

        if (ProviderQueries.ProviderOf(Provider) == ResourceProvider.Flame &&
            !ProviderQueries.IsCurseForgeId(ProjectId))
        {
            yield return new ValidationResult(
                "The field ProjectId must be a CurseForge project id.", [nameof(ProjectId)]);
        }
    }
}

/// <summary>GET /modplatform/{provider}/mods/{projectId}/changelog parameters: CurseForge
/// only (Modrinth has no per-file changelog endpoint — changelogs ride on versions), so the
/// project and file ids are the numeric ones.</summary>
public sealed record ProviderChangelogQuery(
    string Provider,
    string ProjectId,
    string FileId = "") : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ProviderQueries.UnknownProvider(Provider) is { } unknownProvider)
        {
            yield return unknownProvider;
        }

        if (ProviderQueries.ProviderOf(Provider) is { } parsed && parsed != ResourceProvider.Flame)
        {
            yield return new ValidationResult(
                "The field Provider must be 'flame': Modrinth has no per-file changelog endpoint.",
                [nameof(Provider)]);
            yield break;
        }

        if (!ProviderQueries.IsCurseForgeId(ProjectId))
        {
            yield return new ValidationResult(
                "The field ProjectId must be a CurseForge project id.", [nameof(ProjectId)]);
        }

        if (!ProviderQueries.IsCurseForgeId(FileId))
        {
            yield return new ValidationResult(
                "The field FileId must be a CurseForge file id.", [nameof(FileId)]);
        }
    }
}

/// <summary>GET /modplatform/{provider}/versions parameters: the provider's project id
/// (Modrinth id or slug, CurseForge numeric id).</summary>
public sealed record ProviderVersionsQuery(string Provider, string ProjectId = "") : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ProviderQueries.UnknownProvider(Provider) is { } unknownProvider)
        {
            yield return unknownProvider;
        }

        if (string.IsNullOrWhiteSpace(ProjectId))
        {
            yield return new ValidationResult(
                "The field ProjectId must not be blank.", [nameof(ProjectId)]);
        }
    }
}

// ------------------------------------------------------------------ instance content

/// <summary>One named group of the instance list (GET /instances/groups).</summary>
public sealed record InstanceGroupView(string Name, IReadOnlyList<string> InstanceIds);

/// <summary>POST /instances/{id}/copy body: the display name (never blank — an
/// <c>IValidatableObject</c> rule because the stock <c>RegularExpression</c> passes empty
/// strings and full-matches its pattern) plus the CopyInstanceDialog checkbox set
/// (null = keep the InstanceCopyPrefs default).</summary>
public sealed record CopyInstanceRequest(
    string Name,
    string? Group = null,
    string? IconKey = null,
    bool? CopySaves = null,
    bool? KeepPlaytime = null,
    bool? CopyGameOptions = null,
    bool? CopyResourcePacks = null,
    bool? CopyShaderPacks = null,
    bool? CopyServers = null,
    bool? CopyMods = null,
    bool? CopyScreenshots = null,
    bool? UseSymLinks = null,
    bool? LinkRecursively = null,
    bool? UseHardLinks = null,
    bool? DontLinkSaves = null,
    bool? UseClone = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return new ValidationResult(
                "The field Name must not be blank.", [nameof(Name)]);
        }
    }
}

/// <summary>One world of an instance's saves folder (GET /instances/{id}/worlds).</summary>
public sealed record WorldView(
    string Name,
    string FolderName,
    long LastPlayed,
    string GameType,
    string ContainerPath,
    long SizeBytes);

/// <summary>POST /instances/{id}/worlds/{folderName}/rename body: the new folder name,
/// never blank (an <c>IValidatableObject</c> rule because the stock
/// <c>RegularExpression</c> passes empty strings and full-matches its pattern).</summary>
public sealed record WorldRenameRequest(string NewName) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(NewName))
        {
            yield return new ValidationResult(
                "The field NewName must not be blank.", [nameof(NewName)]);
        }
    }
}

/// <summary>POST /instances/{id}/worlds/{folderName}/copy body (the WorldPage "copy" dialog
/// name): the copy is placed inside the same saves folder and renamed on disk. The name is
/// never blank — an <c>IValidatableObject</c> rule because the stock
/// <c>RegularExpression</c> passes empty strings and full-matches its pattern.</summary>
public sealed record WorldCopyRequest(string Name) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return new ValidationResult(
                "The field Name must not be blank.", [nameof(Name)]);
        }
    }
}

/// <summary>GET /instances/{id}/worlds/{folderName}: the WorldView fields plus the parsed
/// level.dat seed (WorldGenSettings.seed / RandomSeed, 0 when absent) and the icon.png path
/// (null when the world has no icon).</summary>
public sealed record WorldDetailView(
    string Name,
    string FolderName,
    long LastPlayed,
    string GameType,
    string ContainerPath,
    long SizeBytes,
    long Seed,
    string? IconPath);

/// <summary>One entry of the instance's servers.dat (GET /instances/{id}/servers).</summary>
public sealed record ServerEntryView(
    int Index,
    string Name,
    string Address,
    string AcceptsTextures,
    bool HasIcon);

/// <summary>POST /instances/{id}/servers body: the address is never blank — an
/// <c>IValidatableObject</c> rule because the stock <c>RegularExpression</c> passes empty
/// strings and full-matches its pattern. name stays a fallback value (the handler applies
/// "Minecraft Server" when it is blank), not a rule.</summary>
public sealed record ServerAddRequest(string Name, string Address) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Address))
        {
            yield return new ValidationResult(
                "The field Address must not be blank.", [nameof(Address)]);
        }
    }
}

/// <summary>POST /instances/{id}/servers/{index}/ping response: the SRV/A resolution outcome
/// plus the fields the status handshake extracts from the server's JSON.</summary>
public sealed record ServerPingView(
    string Host,
    int Port,
    string ResolvedIp,
    int ResolvedPort,
    int OnlinePlayers,
    int MaxPlayers,
    string? Version,
    string? Motd,
    long LatencyMs);

/// <summary>One resource of an instance resource folder (GET /instances/{id}/resources/{type}).</summary>
public sealed record ResourceView(
    string FileName,
    string Name,
    bool Enabled,
    string Type,
    long SizeBytes,
    long ModifiedAt);

/// <summary>One screenshot file of an instance's screenshots folder.</summary>
public sealed record ScreenshotView(string Name, long SizeBytes, long ModifiedAt);

/// <summary>POST /instances/{id}/screenshots/upload body (file names of the listing); at
/// least one name.</summary>
public sealed record ScreenshotUploadRequest(
    [property: NotNullElements] IReadOnlyList<string> Names) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Names.Count == 0)
        {
            yield return new ValidationResult(
                "The field Names must contain at least one file name.", [nameof(Names)]);
        }
    }
}

/// <summary>One options.txt entry (GET /instances/{id}/gameoptions).</summary>
public sealed record GameOptionView(string Key, string Value);

/// <summary>PUT /instances/{id}/gameoptions body: key/values to set (add-or-replace); at
/// least one entry.</summary>
public sealed record GameOptionsPutRequest(
    [property: NotNullElements] IReadOnlyList<GameOptionView> Options) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Options.Count == 0)
        {
            yield return new ValidationResult(
                "The field Options must contain at least one key/value pair.", [nameof(Options)]);
        }
    }
}

// ------------------------------------------------------------------ components / export / settings

/// <summary>One problem of a component (GET /instances/{id}/components, the VersionPage
/// problem column).</summary>
public sealed record ComponentProblemView(string Severity, string Description);

/// <summary>One row of an instance's component stack (the VersionPage list).</summary>
public sealed record ComponentView(
    string Uid,
    string? Version,
    string? Name,
    bool Important,
    bool Customized,
    bool Enabled,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ComponentProblemView[]? Problems);

/// <summary>PATCH /instances/{id}/components/{uid} body: change the pinned version and/or
/// the important flag. The body must set at least one of the two, and a version it carries
/// is never an empty string.</summary>
public sealed record ComponentPatchRequest(
    [property: StringLength(int.MaxValue, MinimumLength = 1)]
    string? Version = null,
    bool? Important = null) : IValidatableObject
{
    /// <summary>An empty body would leave the component untouched, so the unset pair fails
    /// under both members.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Version is null && Important is null)
        {
            yield return new ValidationResult(
                "'version' and/or 'important' must be set.", [nameof(Version), nameof(Important)]);
        }
    }
}

/// <summary>POST /instances/{id}/components body: install a loader component
/// (SetComponentVersion with important=true unless the body says otherwise). The uid must
/// not be blank (an <c>IValidatableObject</c> rule because the stock
/// <c>RegularExpression</c> passes empty strings and full-matches its pattern), and a
/// version the body carries is never an empty string.</summary>
public sealed record ComponentInstallRequest(
    string Uid,
    [property: StringLength(int.MaxValue, MinimumLength = 1)]
    string? Version = null,
    bool? Important = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Uid))
        {
            yield return new ValidationResult(
                "The field Uid must not be blank.", [nameof(Uid)]);
        }
    }
}

/// <summary>POST /instances/{id}/components/{uid}/move body: -1 moves up, 1 moves down —
/// no other delta is accepted.</summary>
public sealed record ComponentMoveRequest([property: AllowedValues(-1, 1)] int Delta);

/// <summary>POST /instances/{id}/export body (ExportInstanceDialog/ExportPackDialog/
/// ExportToModListDialog inputs). format selects the export leg — "modrinth" (mrpack),
/// "flame" (CurseForge zip) or "modlist" — matched trimmed and case-insensitively.
/// format2 names the mod-list rendering ("html"|"markdown"|"plain"|"json"|"csv", matched
/// the same way, html when omitted) and is ruled on the modlist leg only.</summary>
public sealed record ExportRequest(
    string Format,
    string? Name = null,
    string? VersionId = null,
    string? Summary = null,
    string? Author = null,
    string? Format2 = null) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var format = Format.Trim().ToLowerInvariant();
        if (format is not ("modrinth" or "flame" or "modlist"))
        {
            yield return new ValidationResult(
                "The field Format must be one of: 'modrinth', 'flame', 'modlist'.", [nameof(Format)]);
        }

        if (format == "modlist" && Format2 is not null &&
            !ModListExportTask.TryParseFormat(Format2, out _, out _))
        {
            yield return new ValidationResult(
                "The field Format2 must be one of: 'html', 'markdown', 'plain', 'json', 'csv'.",
                [nameof(Format2)]);
        }
    }
}

/// <summary>One log/crash-report file of an instance (GET /instances/{id}/logs).</summary>
public sealed record LogFileView(string Name, string Dir, long SizeBytes, long ModifiedAt);

/// <summary>GET /instances/{id}/managedpack response (ManagedPackPage fields).</summary>
public sealed record ManagedPackView(
    bool Managed,
    string Type,
    string Id,
    string Name,
    string VersionId,
    string VersionName);

/// <summary>POST /instances/{id}/managedpack/update-check response.</summary>
public sealed record ManagedPackUpdateResponse(
    string CurrentVersion,
    string LatestVersion,
    bool UpdateAvailable);

/// <summary>One icon of the global icon library (GET /api/v1/icons).</summary>
public sealed record IconView(string Key, string Name);

/// <summary>POST /api/v1/icons response.</summary>
public sealed record IconInstalledResponse(string Key);

/// <summary>PUT /api/v1/settings body: the settings page group plus the typed key/value
/// map to write. group names one of the launcher/minecraft/java/dirs/language/meta/proxy/
/// api/tools pages (the wire keys of the group table); values carries that group's
/// {setting: value} map, so it must be a JSON object.</summary>
public sealed record GlobalSettingsPutRequest(
    [property: AllowedValues("launcher", "minecraft", "java", "dirs", "language", "meta",
        "proxy", "api", "tools")]
    string Group,
    JsonElement Values) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Values.ValueKind != JsonValueKind.Object)
        {
            yield return new ValidationResult(
                "The field Values must be a JSON object.", [nameof(Values)]);
        }
    }
}

public sealed record SettingsGroupsResponse(IReadOnlyDictionary<string, object> Groups);

// ------------------------------------------------------------------ paste / about / meta cache

/// <summary>POST /api/v1/paste body: either the raw "content" or a "taskId" whose buffered
/// task log becomes the paste body (the GuiUtil "upload log" flow). The body names exactly
/// one paste source — a blank taskId counts as absent — and content the body carries is
/// never empty.</summary>
public sealed record PasteRequest(
    [property: StringLength(int.MaxValue, MinimumLength = 1)]
    string? Content = null,
    string? TaskId = null) : IValidatableObject
{
    /// <summary>A both-set and a neither-set body name no single paste source, so both fail
    /// under the two members.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrWhiteSpace(TaskId) == (Content is not null))
        {
            yield return new ValidationResult(
                "exactly one of 'content' or 'taskId' must be set.",
                [nameof(Content), nameof(TaskId)]);
        }
    }
}

/// <summary>POST /api/v1/paste response.</summary>
public sealed record PasteCreatedResponse(string Url);

/// <summary>GET /api/v1/about: the static launcher identity (BuildConfig port).</summary>
public sealed record AboutResponse(
    string Name,
    string Version,
    string Copyright,
    string MatrixUrl,
    string DiscordUrl,
    string SubredditUrl,
    string BugTrackerUrl);

/// <summary>One registered external profiler: its registry key, display name, whether the
/// configured path passes the factory's check, and the reason when it does not.</summary>
public sealed record ProfilerView(
    string Key,
    string Name,
    bool Available,
    string Error);

/// <summary>GET /api/v1/tools/profilers: the registered profilers and, for the one an instance
/// selects, the command the host would run. Nothing is started — the argv is the deliverable.</summary>
public sealed record ProfilerListView(
    ProfilerView[] Profilers,
    string Selected,
    ProfilerCommandView? Command);

/// <summary>The program and arguments a profiler would be started with for one pid.</summary>
public sealed record ProfilerCommandView(string Program, string[] Arguments);

// ----------------------------------------------------------------- ATLauncher

/// <summary>One packsnew.json index version (GET /modplatform/atlauncher/packs[/versions]).</summary>
public sealed record AtLauncherPackVersionView(string Version, string Minecraft);

/// <summary>One packsnew.json index pack, decoded through AtLauncherJson.LoadPackIndex
/// (safeName is the normalized pack *image* name, "&lt;safe&gt;.png").</summary>
public sealed record AtLauncherPackView(
    string Name,
    string SafeName,
    string Description,
    string Type,
    IReadOnlyList<AtLauncherPackVersionView> Versions);

/// <summary>POST /modplatform/atlauncher/install body: the pack to install (name+version,
/// neither blank), the new instance's metadata and the pre-set dialog answers (optional-mod
/// selection and the loader "choose" mode's version). serverUrl overrides the ATL
/// download-server static for the duration of the call (tests / mirrors).</summary>
public sealed record AtLauncherInstallRequest(
    string Name,
    string Version,
    string? Group = null,
    string? IconKey = null,
    Dictionary<string, bool>? OptionalMods = null,
    string? ChooseLoaderVersion = null,
    string? ServerUrl = null) : IValidatableObject
{
    /// <summary>The pack name and version are display strings that must not be blank (a
    /// rule the stock <c>RegularExpression</c> cannot express: it passes empty strings and
    /// full-matches its pattern); a blank serverUrl means "no override", a set one must be
    /// an absolute http/https URL — the shape the derived client the endpoint builds
    /// relies on.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            yield return new ValidationResult(
                "The field Name must not be blank.", [nameof(Name)]);
        }

        if (string.IsNullOrWhiteSpace(Version))
        {
            yield return new ValidationResult(
                "The field Version must not be blank.", [nameof(Version)]);
        }

        var serverUrl = ServerUrl?.Trim();
        if (string.IsNullOrEmpty(serverUrl) || IsHttpUrl(serverUrl))
        {
            yield break;
        }

        yield return new ValidationResult("'serverUrl' must be an absolute http(s) URL.",
            [nameof(ServerUrl)]);
    }

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}

// ----------------------------------------------------------------- FTB

/// <summary>One /modpack/all index entry — the index payload only carries pack ids.</summary>
public sealed record FtbPackIndexEntry(int Id);

/// <summary>GET /modplatform/ftb/packs response: the id list of the /modpack/all index.</summary>
public sealed record FtbPackIndexResponse(IReadOnlyList<FtbPackIndexEntry> Packs);

/// <summary>One pack version (GET /modplatform/ftb/packs/{id}[/versions]).</summary>
public sealed record FtbPackVersionView(int Id, string Name, string Type, long Updated);

/// <summary>One pack art entry (the square/square-2x logo entries of the description).</summary>
public sealed record FtbPackArtView(string Url, string Type, int Width, int Height);

/// <summary>One pack author (GET /modplatform/ftb/packs/{id}).</summary>
public sealed record FtbPackAuthorView(string Name, string Type, string Website);

/// <summary>The /modpack/{id} description decoded through FtbJson.LoadModpack
/// (safeName is the normalized pack *image* name, "&lt;safe&gt;.png"; tags are flattened to
/// their names).</summary>
public sealed record FtbPackView(
    int Id,
    string Name,
    string Synopsis,
    string Description,
    string Type,
    bool Featured,
    int Installs,
    int Plays,
    long Updated,
    string SafeName,
    IReadOnlyList<FtbPackArtView> Art,
    IReadOnlyList<FtbPackAuthorView> Authors,
    IReadOnlyList<FtbPackVersionView> Versions,
    IReadOnlyList<string> Tags);

/// <summary>POST /modplatform/ftb/install body: the pack/version to install plus the new
/// instance's metadata. versionId omitted = the pack's latest (first-listed) version;
/// serverUrl overrides the FTB API base static for the duration of the call (tests /
/// mirrors).</summary>
public sealed record FtbInstallRequest(
    [property: Range(1, int.MaxValue)] int PackId,
    int? VersionId = null,
    string? Name = null,
    string? IconKey = null,
    string? Group = null,
    string? ServerUrl = null) : IValidatableObject
{
    /// <summary>A blank serverUrl means "no override"; a set one must be an absolute
    /// http/https URL — the shape the derived client the endpoint builds relies on.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var serverUrl = ServerUrl?.Trim();
        if (string.IsNullOrEmpty(serverUrl) || IsHttpUrl(serverUrl))
        {
            yield break;
        }

        yield return new ValidationResult("'serverUrl' must be an absolute http/https URL.",
            [nameof(ServerUrl)]);
    }

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}

// ----------------------------------------------------------------- Technic

/// <summary>One search/trending hit mapped through TechnicPackIndex.LoadSearchResults (id is the
/// slug; displayName is only set by the single-pack mode, where the API distinguishes the
/// slug "name" from the "displayName"; iconUrl is null for the "null" logo placeholder).</summary>
public sealed record TechnicSearchResultView(
    string Id,
    string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? DisplayName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? IconUrl);

/// <summary>GET /modplatform/technic/modpack/{slug}: the Platform metadata merged with the
/// Solder build listing. isSolder marks the Solder detection (the "solder" field presence);
/// url is the zip download URL for zip packs and the stripped Solder base for Solder packs;
/// versions/recommended/latest come from the Solder listing (zip packs only have the
/// platform's "version" field).</summary>
public sealed record TechnicPackView(
    string Slug,
    string Name,
    bool IsSolder,
    string Url,
    string MinecraftVersion,
    string WebsiteUrl,
    string Author,
    string Description,
    string CurrentVersion,
    IReadOnlyList<string> Versions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Recommended,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Latest);

/// <summary>POST /modplatform/technic/install body — two shapes: {url, minecraftVersion?}
/// (zip pack download) or {solder, slug, build?} (Solder instance; build omitted = the
/// listing's recommended/latest build). name/iconKey/group follow the other install
/// endpoints; serverUrl overrides the Technic API base static for the duration of the
/// call (tests / mirrors).</summary>
public sealed record TechnicInstallRequest(
    string? Url = null,
    string? Solder = null,
    string? Slug = null,
    string? Build = null,
    string? MinecraftVersion = null,
    string? Name = null,
    string? IconKey = null,
    string? Group = null,
    string? ServerUrl = null) : IValidatableObject
{
    /// <summary>The body's rules: exactly one of the two shapes (the values are compared
    /// trimmed, and a blank member counts as unset), the selected shape's URL must be an
    /// absolute http/https URL, and a Solder install names its slug. A blank serverUrl
    /// passes as "no override"; a set one must be an absolute http/https URL — the shape
    /// the derived client the endpoint builds relies on.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var url = Url?.Trim() ?? "";
        var solder = Solder?.Trim() ?? "";
        var slug = Slug?.Trim() ?? "";

        if ((url.Length == 0) == (solder.Length == 0))
        {
            yield return new ValidationResult(
                "either 'url' (zip pack) or 'solder' + 'slug' (Solder pack) is required.",
                [nameof(Url), nameof(Solder)]);
        }

        if (url.Length != 0 && !IsHttpUrl(url))
        {
            yield return new ValidationResult(
                "'url' must be an absolute http/https URL.", [nameof(Url)]);
        }

        if (solder.Length != 0 && !IsHttpUrl(solder))
        {
            yield return new ValidationResult(
                "'solder' must be an absolute http/https URL.", [nameof(Solder)]);
        }

        if (solder.Length != 0 && slug.Length == 0)
        {
            yield return new ValidationResult(
                "'slug' is required with 'solder'.", [nameof(Slug)]);
        }

        if (UnsupportedServerUrl(ServerUrl) is { } unsupportedServerUrl)
        {
            yield return unsupportedServerUrl;
        }
    }

    /// <summary>The serverUrl override rule the Technic query records share with the body:
    /// blank passes as "no override"; a set value must be an absolute http/https URL.</summary>
    internal static ValidationResult? UnsupportedServerUrl(string? serverUrl) =>
        string.IsNullOrWhiteSpace(serverUrl) || IsHttpUrl(serverUrl.Trim())
            ? null
            : new ValidationResult(
                "'serverUrl' must be an absolute http/https URL.", [nameof(ServerUrl)]);

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}

/// <summary>GET /modplatform/technic/search parameters (and /trending, which ignores the
/// term): the search term and the install body's serverUrl override.</summary>
public sealed record TechnicQuery(
    string Query = "",
    string ServerUrl = "") : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (TechnicInstallRequest.UnsupportedServerUrl(ServerUrl) is { } unsupportedServerUrl)
        {
            yield return unsupportedServerUrl;
        }
    }
}

/// <summary>GET /modplatform/technic/modpack/{slug} parameters: the pack's slug, never
/// blank, and the install body's serverUrl override.</summary>
public sealed record TechnicPackQuery(
    string Slug,
    string ServerUrl = "") : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Slug))
        {
            yield return new ValidationResult("The field Slug must not be blank.", [nameof(Slug)]);
        }

        if (TechnicInstallRequest.UnsupportedServerUrl(ServerUrl) is { } unsupportedServerUrl)
        {
            yield return unsupportedServerUrl;
        }
    }
}

// ----------------------------------------------------------------- skins

/// <summary>GET /accounts/{profileId}/skin: the profile skin data the login flow stored on
/// the account (variant is the API's CLASSIC/SLIM spelling; empty when unknown).</summary>
public sealed record AccountSkinView(string Url, string Variant);

/// <summary>PUT /accounts/{profileId}/skin body: the multipart form the handler reads —
/// the skin image file and the SkinManageDialog model choice. A form-derived record (no
/// FlintJsonContext root, never JSON-bound): the handler constructs one and runs it
/// through the validation engine, so the rules live here.</summary>
[ValidatableType]
public sealed record SkinUploadRequest(IFormFile? File, string? Model = null) : IValidatableObject
{
    /// <summary>The body's rules: the upload needs a file part with content, and the model
    /// choice is the SkinManageDialog pair, matched trimmed and case-insensitively (which
    /// the ordinal <c>OneOf</c> cannot express); an empty value counts as unset — the
    /// handler applies the classic default.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (File is null || File.Length == 0)
        {
            yield return new ValidationResult(
                "The field File must carry a skin image file.", [nameof(File)]);
        }

        if (Model?.Trim().ToLowerInvariant() is not (null or "" or "classic" or "slim"))
        {
            yield return new ValidationResult(
                "The field Model must be one of: 'classic', 'slim'.", [nameof(Model)]);
        }
    }
}

/// <summary>PUT /accounts/{profileId}/cape body: the multipart form field naming the cape
/// to equip (capes equip by id only — the Minecraft services API has no cape *file*
/// upload; the C++ CapeChange turns an empty id into the cape *removal* request, which
/// the DELETE route serves directly). Like <see cref="SkinUploadRequest"/>, a
/// form-derived record the handler validates through the engine.</summary>
[ValidatableType]
public sealed record CapeChangeRequest(string CapeId) : IValidatableObject
{
    /// <summary>The body's rule: an equip names a cape — the blank field the removal
    /// semantics use is never a valid equip body.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(CapeId))
        {
            yield return new ValidationResult(
                "The field CapeId must name the cape to equip.", [nameof(CapeId)]);
        }
    }
}

// ------------------------------------------------- skins (local skin library)

/// <summary>One entry of the local skin library (GET /skins). model is CLASSIC/SLIM;
/// capeId/url are the stored metadata (null when unknown); fileExists reports whether the
/// texture png is present in the skins dir.</summary>
public sealed record SkinView(string Name, string Model, string? CapeId, string? Url, bool FileExists);

/// <summary>POST /skins/{name}/apply body: which account wears the stored skin. profileId
/// is never blank (an <c>IValidatableObject</c> rule because the stock
/// <c>RegularExpression</c> passes empty strings and full-matches its pattern); model
/// overrides the stored variant ("classic"/"slim", matched trimmed and case-insensitively,
/// empty = unset); omitted = the stored one.</summary>
public sealed record SkinApplyRequest(
    string ProfileId,
    string? Model = null) : IValidatableObject
{
    /// <summary>The profileId is not blank; the override names the Mojang variant spelling,
    /// matched the way the handler applies it — trimmed and case-insensitively, which the
    /// ordinal <c>OneOf</c> cannot express — and an empty value counts as unset, exactly
    /// like the handler's stored-variant fallback.</summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(ProfileId))
        {
            yield return new ValidationResult(
                "The field ProfileId must not be blank.", [nameof(ProfileId)]);
        }

        if (Model?.Trim().ToLowerInvariant() is not (null or "" or "classic" or "slim"))
        {
            yield return new ValidationResult(
                "The field Model must be one of: 'classic', 'slim'.", [nameof(Model)]);
        }
    }
}

/// <summary>POST /skins response.</summary>
public sealed record SkinStoredResponse(string Name);

// ----------------------------------------------------------------- migration

/// <summary>The shared source-directory rule of the migration requests: the legacy-launcher
/// id a source directory files its decision record under — the directory's own name matched
/// (case-insensitively) against the KNOWN launcher directories the detector scans. Null
/// when the directory is not a known launcher data directory: letting an unrelated
/// directory (e.g. ~/prism-backup) through would file its record under the canonical
/// PrismLauncher source's key and seal that source away.</summary>
internal static class PrismMigrationSources
{
    public static string? LegacyNameFor(string sourceDir)
    {
        var dirName = Path.GetFileName(Path.TrimEndingDirectorySeparator(sourceDir));
        foreach (var (name, _) in PrismSourceDetector.KnownLaunchers)
        {
            if (string.Equals(dirName, PrismSourceDetector.NameToDirectory(name),
                    StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return null;
    }
}

/// <summary>POST /migration/prism body; mode is one of 'cow', 'move', 'copy' (default
/// 'cow', matched trimmed and case-insensitively, an empty value taking the default).
/// source must be a fully qualified path (the one HTTP-boundary parse: it stays a string on
/// the wire and the rule asserts it converts to the typed domain, which accepts only fully
/// qualified paths) naming a known launcher data directory.</summary>
public sealed record PrismImportRequest(string Source, bool DryRun, string Mode = "cow") : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Path.IsPathFullyQualified(Source))
        {
            yield return new ValidationResult(
                "The field Source must be a fully qualified path.", [nameof(Source)]);
        }

        if (PrismMigrationSources.LegacyNameFor(Source) is null)
        {
            yield return new ValidationResult(
                "The field Source must be a known launcher data directory.", [nameof(Source)]);
        }

        if (PrismImportModes.Unsupported(Mode) is { } unsupportedMode)
        {
            yield return unsupportedMode;
        }
    }
}

/// <summary>GET /migration/prism/plan's mode query parameter: one of 'cow', 'move', 'copy'
/// (default 'cow'), ruled and matched like the POST body's mode.</summary>
public sealed record PrismPlanQuery(string Mode = "cow") : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (PrismImportModes.Unsupported(Mode) is { } unsupportedMode)
        {
            yield return unsupportedMode;
        }
    }
}

/// <summary>The import-mode rule and parse the POST /migration/prism body and the
/// /migration/prism/plan query share: the values 'cow', 'move' and 'copy', matched trimmed and
/// case-insensitively, an empty value taking the default.</summary>
internal static class PrismImportModes
{
    public static ValidationResult? Unsupported(string mode) =>
        mode.Trim().ToLowerInvariant() is "" or "cow" or "move" or "copy"
            ? null
            : new ValidationResult("The field Mode must be one of: 'cow', 'move', 'copy'.", ["Mode"]);

    /// <summary>The mode a request names; total for a value the rule accepted.</summary>
    public static ImportMode Parse(string mode) => mode.Trim().ToLowerInvariant() switch
    {
        "move" => ImportMode.Move,
        "copy" => ImportMode.Copy,
        _ => ImportMode.CopyOnWrite,
    };
}

/// <summary>POST /migration/prism/decline body: source must name a known launcher data
/// directory — a decline is an auditable record and must never seal the canonical source's
/// key for an unrelated directory.</summary>
public sealed record PrismDeclineRequest(string Source) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (PrismMigrationSources.LegacyNameFor(Source) is null)
        {
            yield return new ValidationResult(
                "The field Source must be a known launcher data directory.", [nameof(Source)]);
        }
    }
}
