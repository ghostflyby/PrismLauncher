// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Instance endpoints: list/get/create-vanilla/import/delete/patch + instance settings.

using System.Text.Json;
using System.Text.Json.Nodes;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.Instances.Creation;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.Net;
using FlintLauncher.Core.Settings;
using FlintLauncher.Core.Tasks;
using FlintLauncher.Core.Validation;
using FlintLauncher.ExternalApi.Flame;
using FlintLauncher.ExternalApi.Modrinth;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.AspNetCore.Mvc;
using TruePath;

namespace FlintLauncher.Web.Endpoints;

public static class InstanceEndpoints
{
    public static void MapInstances(this RouteGroupBuilder api)
    {
        api.WithTags("Instances");
        api.MapGet("/instances", async ([FromServices] InstanceList instances, [FromServices] InstanceMutationLock instanceLock,
            string search = "", string group = "") =>
        {
            await instanceLock.WaitAsync();
            try
            {
                // MainWindow's instance-view filter: name contains + group equals (both
                // case-insensitive; the group match is exact except for casing)
                IEnumerable<InstanceSummary> summaries = instances.Instances
                    .Select(inst => Summary(inst, instances));
                if (!string.IsNullOrEmpty(search))
                {
                    summaries = summaries.Where(summary =>
                        summary.Name.Contains(search, StringComparison.OrdinalIgnoreCase));
                }

                if (!string.IsNullOrEmpty(group))
                {
                    summaries = summaries.Where(summary =>
                        string.Equals(summary.Group, group, StringComparison.OrdinalIgnoreCase));
                }

                return Results.Ok(summaries.ToArray());
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces<InstanceSummary[]>();

        // the group index of the instance list (MainWindow's group view)
        api.MapGet("/instances/groups", async ([FromServices] InstanceList instances,
            [FromServices] InstanceMutationLock instanceLock) =>
        {
            await instanceLock.WaitAsync();
            try
            {
                var byGroup = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (var inst in instances.Instances)
                {
                    var group = instances.GetInstanceGroup(inst.Id());
                    if (group.Length == 0)
                    {
                        continue; // ungrouped instances are not a group
                    }

                    if (!byGroup.TryGetValue(group, out var uuids))
                    {
                        uuids = new List<string>();
                        byGroup[group] = uuids;
                    }

                    uuids.Add(inst.Uuid ?? "");
                }

                return Results.Ok(byGroup.Select(pair =>
                    new InstanceGroupView(pair.Key, pair.Value.OrderBy(id => id, StringComparer.Ordinal)
                        .ToArray())).ToArray());
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces<InstanceGroupView[]>();

        // {ref} resolves through the addressing chain (inode → uuid → dirname); direct
        // GetInstanceById is banned at the API boundary
        api.MapGet("/instances/{ref}", async (string @ref,
            [FromServices] InstanceList instances, [FromServices] InstanceMutationLock instanceLock) =>
        {
            await instanceLock.WaitAsync();
            try
            {
                var inst = instances.ResolveInstance(@ref);
                return inst is null
                    ? ApiJson.NotFound("instance_not_found", $"no instance '{@ref}'")
                    : Results.Ok(Detail(inst, instances));
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces<InstanceDetail>();

        api.MapPost("/instances/vanilla", async (VanillaCreateRequest request,
            [FromServices] InstanceList instances, [FromServices] InstanceMutationLock instanceLock) =>
        {
            await instanceLock.WaitAsync();
            try
            {
                // staged-commit path: VanillaCreationTask runs inside an InstanceList staging
                // folder; InstanceStaging commits the folder into instances/ on success. The
                // flow is quick and offline-safe (only the component list is written), so the
                // endpoint runs it synchronously and returns the committed instance id.
                var task = new VanillaCreationTask(request.McVersion)
                {
                    TargetDir = default,
                    Group = request.Group ?? "",
                };
                task.SetName(request.Name);
                task.Icon = request.IconKey ?? "default";

                var wrapped = instances.WrapInstanceTask(task);
                // the commit derives the folder from the display name: compute the expected
                // id BEFORE running the task (after the commit the directory already exists
                // and DirNameFromString would return "<name>(1)")
                AbsolutePath inDir = new AbsolutePath(instances.PrimaryDir());
                var expectedId = FileNaming.DirNameFromString(request.Name, [inDir]);
                try
                {
                    await wrapped(CancellationToken.None);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    return ApiJson.Error("creation_failed", TaskWork.ReasonOf(e), 500);
                }

                await instances.LoadListAsync();
                var inst = instances.ResolveInstance(expectedId);
                return inst is null
                    ? ApiJson.Error("creation_failed", "instance was committed but not discovered", 500)
                    : Results.Created($"/api/v1/instances/{inst.Uuid}",
                        new InstanceCreatedResponse(inst.Id(), inst.Name()));
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces<InstanceCreatedResponse>(201);

        api.MapPost("/instances/import", async (ImportRequest request, [FromServices] InstanceList instances,
            [FromServices] InstanceMutationLock instanceLock, [FromServices] ModrinthClient modrinth, [FromServices] HttpClient http, [FromServices] FlameClient flame, [FromServices] HttpMetaCache metaCache, [FromServices] FlintTaskRegistry registry) =>
        {
            await instanceLock.WaitAsync();
            try
            {
                var importTask = new InstanceImportTask(new Uri(request.Url), trustedSource: true,
                    modrinth: modrinth, http: http, flame: flame)
                {
                    MetaCache = metaCache,
                    // the OptionalModDialog answers for mrpack/CurseForge packs:
                    // keys are the manifest file paths, unselected files install disabled
                    OptionalModsSelection = request.OptionalMods ?? new Dictionary<string, bool>(),
                };
                // optional display name: without one the committed folder cannot be derived
                // (the C++ always has the pack name from the import dialog)
                if (!string.IsNullOrWhiteSpace(request.Name))
                {
                    importTask.SetName(request.Name);
                }

                // the creation narrates through its own events; forwarding them is what fills
                // the task view's status and progress. Built here, inside the lock, so the
                // staging area is claimed under the same discipline as every other creation.
                var entry = registry.Start("import", handle =>
                    {
                        var wrapped = instances.WrapInstanceTask(importTask, handle.SetStatus,
                            handle.SetProgress);
                        return handle.RunAsync(wrapped);
                    },
                    onFinished: () => _ = Task.Run(async () =>
                    {
                        await instanceLock.WaitAsync();
                        try
                        {
                            await instances.LoadListAsync();
                        }
                        finally
                        {
                            instanceLock.Release();
                        }
                    }));
                return Results.Accepted($"/api/v1/tasks/{entry.Id}", new TaskAcceptedResponse(entry.Id));
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces<TaskAcceptedResponse>(202);

        // CopyInstanceDialog: a selective copy runs as a staged instance task (the copy is
        // committed into instances/ on success) and is tracked like import
        api.MapPost("/instances/{ref}/copy", async (string @ref, CopyInstanceRequest request,
            [FromServices] InstanceList instances, [FromServices] InstanceMutationLock instanceLock,
            [FromServices] FlintTaskRegistry registry) =>
        {
            await instanceLock.WaitAsync();
            try
            {
                var original = instances.ResolveInstance(@ref);
                if (original is null)
                {
                    return ApiJson.NotFound("instance_not_found", $"no instance '{@ref}'");
                }

                // the dialog checkboxes; unspecified flags keep the InstanceCopyPrefs defaults
                var prefs = new InstanceCopyPrefs
                {
                    CopySaves = request.CopySaves ?? true,
                    KeepPlaytime = request.KeepPlaytime ?? true,
                    CopyGameOptions = request.CopyGameOptions ?? true,
                    CopyResourcePacks = request.CopyResourcePacks ?? true,
                    CopyShaderPacks = request.CopyShaderPacks ?? true,
                    CopyServers = request.CopyServers ?? true,
                    CopyMods = request.CopyMods ?? true,
                    CopyScreenshots = request.CopyScreenshots ?? true,
                    UseSymLinks = request.UseSymLinks ?? false,
                    LinkRecursively = request.LinkRecursively ?? false,
                    UseHardLinks = request.UseHardLinks ?? false,
                    DontLinkSaves = request.DontLinkSaves ?? false,
                    UseClone = request.UseClone ?? false,
                };

                var task = new InstanceCopyTask(original, prefs)
                {
                    TargetDir = default,
                    Group = request.Group ?? "",
                };
                task.SetName(request.Name);
                // the dialog copies the original's icon when none was picked (and the copy
                // carries the original's iconKey inside instance.cfg either way)
                task.Icon = request.IconKey ?? original.IconKey();

                var wrapped = instances.WrapInstanceTask(task);
                var entry = registry.Start("copy",
                    handle => handle.RunAsync(token => wrapped(token)),
                    instanceId: @ref,
                    onFinished: () => _ = Task.Run(async () =>
                    {
                        await instanceLock.WaitAsync();
                        try
                        {
                            await instances.LoadListAsync();
                        }
                        finally
                        {
                            instanceLock.Release();
                        }
                    }));
                return Results.Accepted($"/api/v1/tasks/{entry.Id}", new TaskAcceptedResponse(entry.Id));
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces<TaskAcceptedResponse>(202);

        api.MapDelete("/instances/{ref}", async (string @ref,
            [FromServices] InstanceList instances, [FromServices] InstanceMutationLock instanceLock) =>
        {
            await instanceLock.WaitAsync();
            try
            {
                var inst = instances.ResolveInstance(@ref);
                if (inst is null)
                {
                    return ApiJson.NotFound("instance_not_found", $"no instance '{@ref}'");
                }

                await instances.DeleteInstanceAsync(inst.Id());
                return Results.NoContent();
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces(204);

        // a rename is a pure METADATA write — the directory name stays (it is the
        // display form, not the identity); references hold through the chain (uuid),
        // so there is no directory move, no LoadList reload and no group re-attachment
        // (the old syncInstanceDirName flow is gone).
        api.MapPatch("/instances/{ref}", async (string @ref, PatchInstanceRequest request,
            [FromServices] InstanceList instances, [FromServices] InstanceMutationLock instanceLock) =>
        {
            await instanceLock.WaitAsync();
            try
            {
                var inst = instances.ResolveInstance(@ref);
                if (inst is null)
                {
                    return ApiJson.NotFound("instance_not_found", $"no instance '{@ref}'");
                }

                if (request.Name is { } name && name.Length != 0 && name != inst.Name())
                {
                    await inst.SetNameAsync(name);
                }

                if (request.IconKey is { } icon)
                {
                    await inst.SetIconKeyAsync(icon);
                }

                if (request.Notes is { } notes)
                {
                    await inst.SetNotesAsync(notes);
                }

                if (request.Group is { } group)
                {
                    await instances.SetInstanceGroupAsync(inst.Id(), group);
                }

                instances.SaveNow();
                return Results.NoContent();
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces(204);

        // ------------------------------------------------------------ instance settings
        api.MapGet("/instances/{ref}/settings", async (string @ref,
            [FromServices] InstanceList instances, [FromServices] InstanceMutationLock instanceLock) =>
        {
            await instanceLock.WaitAsync();
            try
            {
                var inst = instances.ResolveInstance(@ref);
                if (inst is null)
                {
                    return ApiJson.NotFound("instance_not_found", $"no instance '{@ref}'");
                }

                var settings = inst.Settings;
                var node = new JsonObject();
                if (settings is InstanceJsonSettingsObject typed)
                {
                    // the instance's own layer: the derived gate states, every
                    // instance-layer member that is set — across the settings files and the
                    // descriptor record, with its EFFECTIVE value (the fold over
                    // flint.json) — and the runtime time trio (playtime.json). Keys the
                    // instance layer never set are absent — they inherit.
                    foreach (var entry in InstanceConfigKeys.All
                                 .OrderBy(e => e.Key, StringComparer.Ordinal))
                    {
                        var derivedGate = entry.Key.StartsWith("Override", StringComparison.Ordinal);
                        // NullInstance only registers the BaseInstance key set — type-specific
                        // keys that never registered are absent, like un-set ones
                        if ((derivedGate || entry.IsSet(typed.SettingsStore.Current, typed.DescriptorStore.Current)) &&
                            settings.GetSetting(entry.Key) is { } setting)
                        {
                            node[entry.Key] = ToNode(TypedByDefaultKind(setting));
                        }
                    }

                    node["lastLaunchTime"] = typed.PlaytimeStore.Current.LastLaunchTime;
                    node["lastTimePlayed"] = typed.PlaytimeStore.Current.LastTimePlayed;
                    node["totalTimePlayed"] = typed.PlaytimeStore.Current.TotalTimePlayed;
                }

                var dict = new Dictionary<string, JsonElement>();
                foreach (var pair in node)
                {
                    dict[pair.Key] = pair.Value is null
                        ? JsonDocument.Parse("null").RootElement.Clone()
                        : JsonDocument.Parse(pair.Value.ToJsonString()).RootElement.Clone();
                }

                // flat wire shape (the keys at the top level, exactly what ApiJson.Node used
                // to write) — a wrapper record would nest it behind a "settings" property
                return Results.Ok(dict);
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces<Dictionary<string, JsonElement>>();

        api.MapPut("/instances/{ref}/settings", async (string @ref, SettingsPutRequest request,
            [FromServices] InstanceList instances, [FromServices] InstanceMutationLock instanceLock) =>
        {
            await instanceLock.WaitAsync();
            try
            {
                var inst = instances.ResolveInstance(@ref);
                if (inst is null)
                {
                    return ApiJson.NotFound("instance_not_found", $"no instance '{@ref}'");
                }

                var settings = inst.Settings;

                // phase 1 — the whole batch is checked before anything is written: one
                // unknown key or one wrong-typed value refuses all of it (the same
                // shape-checked-up-front contract as the global PUT /settings)
                var writes = new List<(Setting Setting, object? Value)>();
                foreach (var property in request.Overrides.EnumerateObject())
                {
                    var setting = settings.GetSetting(property.Name);
                    if (setting is null)
                    {
                        return ApiJson.Error("unknown_setting", $"no registered setting '{property.Name}'", 400);
                    }

                    var entry = InstanceConfigKeys.Resolve(setting.Id);
                    if (!TryConvertSetting(property.Value, setting, entry, out var converted))
                    {
                        return ApiJson.Error([new ValidationFailure(property.Name,
                            $"The field {property.Name} must be {SettingKindName(setting, entry)}.")]);
                    }

                    writes.Add((setting, converted));
                }

                // phase 2 — the batch lands file by file, each file as one update; a
                // refused file stops the batch there and the envelope carries its failures
                try
                {
                    await settings.SetManyAsync(writes);
                }
                catch (ValidationFailedException e)
                {
                    return ApiJson.Error(e.Failures);
                }

                return Results.NoContent();
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces(204);
    }

    // ----------------------------------------------------------------- DTO mapping

    public static InstanceSummary Summary(BaseInstance inst, InstanceList instances)
    {
        _ = inst.Settings; // ensure the type-specific settings (and InstanceType) are loaded
        return new InstanceSummary(
            inst.Id(),
            inst.Uuid ?? "",
            instances.InodeOf(inst),
            inst.Id(),
            inst.Name(),
            inst.IconKey(),
            instances.GetInstanceGroup(inst.Id()),
            inst.LastLaunch(),
            inst.TotalTimePlayed(),
            inst.IsRunning,
            InstanceType(inst));
    }

    public static InstanceDetail Detail(BaseInstance inst, InstanceList instances)
    {
        _ = inst.Settings;
        return new InstanceDetail(
            inst.Id(),
            inst.Uuid ?? "",
            instances.InodeOf(inst),
            inst.Id(),
            inst.Name(),
            inst.IconKey(),
            instances.GetInstanceGroup(inst.Id()),
            inst.LastLaunch(),
            inst.TotalTimePlayed(),
            inst.IsRunning,
            InstanceType(inst),
            inst.Notes(),
            inst.GameRoot.Value);
    }

    private static string InstanceType(BaseInstance inst) =>
        inst is NullInstance ? "null" : inst.InstanceType() is { Length: > 0 } t ? t : "unknown";

    /// <summary>The effective value of a registered setting, converted to the kind the
    /// setting declares through its default (bool/int/long/double/string).</summary>
    private static object? TypedByDefaultKind(Setting setting)
    {
        var value = setting.Get();
        return setting.Default switch
        {
            bool => Variant.AsBool(value),
            int => Variant.AsInt(value),
            long => Variant.AsLong(value),
            double => Variant.AsDouble(value),
            _ => value,
        };
    }

    private static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create((long)i),
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        string s => JsonValue.Create(s),
        IReadOnlyList<string> list => new JsonArray(list.Select(v => JsonValue.Create(v)).ToArray()),
        IReadOnlyList<ShortcutData> shortcuts => new JsonArray(shortcuts.Select(static shortcut => (JsonNode?)new JsonObject
        {
            ["name"] = shortcut.Name,
            ["filePath"] = shortcut.FilePath,
            ["target"] = (int)shortcut.Target,
        }).ToArray()),
        EnvMap map => new JsonObject(map.Select(static pair => new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value))),
        byte[] bytes => JsonValue.Create(Convert.ToBase64String(bytes)),
        _ => JsonValue.Create(value.ToString()),
    };

    /// <summary>Accepts a value for an instance setting: a JSON-shaped key takes its declared
    /// shape (<see cref="TryConvertJsonShape"/>), any other the kind the setting declares
    /// (<see cref="TryConvertByKind"/> — its current value, else the kind its key stores).</summary>
    private static bool TryConvertSetting(JsonElement value, Setting setting, InstanceKeyEntry? entry,
        out object? converted) =>
        entry?.JsonShape is { } shape
            ? TryConvertJsonShape(value, shape, out converted)
            : TryConvertByKind(value, setting.Get() ?? entry?.StoredKind, out converted);

    /// <summary>The expected JSON type of an instance setting, for the refusal message.</summary>
    private static string SettingKindName(Setting setting, InstanceKeyEntry? entry) =>
        entry?.JsonShape is { } shape ? JsonShapeName(shape) : KindName(setting.Get() ?? entry?.StoredKind);

    /// <summary>Accepts a value for a JSON-shaped setting, the shape its key declares
    /// (<see cref="SettingsJsonShape"/>): the native JSON shape, or the legacy JSON-text
    /// string of the same shape, every element of the declared kind — both handed on as the
    /// JSON text the stored converters read. JSON null and a blank string reset the member.
    /// Anything else is refused, so no element is dropped on the way in and no junk text
    /// lands as an empty map or an unset list. The one entry a stored converter still drops
    /// — a shortcut whose file path does not exist — is decided at the write: a rule never
    /// touches the file system.</summary>
    internal static bool TryConvertJsonShape(JsonElement value, SettingsJsonShape shape, out object? converted)
    {
        converted = null;
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.String:
            {
                var text = value.GetString();
                if (string.IsNullOrWhiteSpace(text))
                {
                    return true;
                }

                if (TextOf(text) is not { } document)
                {
                    return false;
                }

                using (document)
                {
                    return HasShape(document.RootElement, shape, out converted);
                }
            }

            default:
                return HasShape(value, shape, out converted);
        }
    }

    /// <summary>The JSON document of a JSON text, or null when it does not parse.</summary>
    private static JsonDocument? TextOf(string text)
    {
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether a JSON value has the declared shape down to its elements; when it
    /// does, its text is the converted form.</summary>
    private static bool HasShape(JsonElement json, SettingsJsonShape shape, out object? converted)
    {
        var accepted = shape switch
        {
            SettingsJsonShape.Map => json.ValueKind == JsonValueKind.Object && MembersDistinct(json) &&
                                     json.EnumerateObject().All(static property => property.Value.ValueKind == JsonValueKind.String),
            SettingsJsonShape.StringList => json.ValueKind == JsonValueKind.Array &&
                                            json.EnumerateArray().All(static element => element.ValueKind == JsonValueKind.String),
            _ => json.ValueKind == JsonValueKind.Array && json.EnumerateArray().All(IsShortcut),
        };
        converted = accepted ? json.GetRawText() : null;
        return accepted;
    }

    /// <summary>Whether an object's member names are distinct: a duplicated name would be
    /// ruled on one occurrence and read on another.</summary>
    private static bool MembersDistinct(JsonElement json) =>
        json.EnumerateObject().Select(static property => property.Name).Distinct(StringComparer.Ordinal).Count() ==
        json.EnumerateObject().Count();

    /// <summary>A shortcut entry as the stored converter keeps it: exactly its three members
    /// — a string <c>name</c>, a string <c>filePath</c> and an integer <c>target</c> from 0
    /// to 2, each once. Whether the file path exists is not a member rule: the stored
    /// converter drops such an entry at the write.</summary>
    private static bool IsShortcut(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || element.EnumerateObject().Count() != 3)
        {
            return false;
        }

        return element.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
               element.TryGetProperty("filePath", out var filePath) && filePath.ValueKind == JsonValueKind.String &&
               element.TryGetProperty("target", out var target) && target.TryGetInt32(out var value) &&
               value is >= 0 and < 3;
    }

    /// <summary>The expected JSON shape of a JSON-shaped setting, for the refusal message.</summary>
    internal static string JsonShapeName(SettingsJsonShape shape) => shape switch
    {
        SettingsJsonShape.Map => "a JSON object of strings",
        SettingsJsonShape.StringList => "a JSON array of strings",
        _ => "a JSON array of shortcuts (a string name, a string filePath, a target from 0 to 2)",
    };

    /// <summary>Accepts a JSON value only when its type matches the kind the setting
    /// declares (bool/int/long/double/string/array-of-string): a wrong type is refused,
    /// never silently coerced (docs/VALIDATION.md section 2.2). A global setting declares
    /// its kind through the key's default, an instance setting through its current value or,
    /// when it carries none, through the kind its key stores; a setting that declares no
    /// kind refuses every value. A JSON-shaped setting is converted by
    /// <see cref="TryConvertJsonShape"/> instead. An explicit JSON null on the string kind
    /// clears the value, like the global settings handler's null-to-empty convention.</summary>
    internal static bool TryConvertByKind(JsonElement value, object? current, out object? converted)
    {
        switch (current)
        {
            case bool:
                if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    converted = value.GetBoolean();
                    return true;
                }

                break;
            case int:
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i))
                {
                    converted = i;
                    return true;
                }

                break;
            case long:
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var l))
                {
                    converted = l;
                    return true;
                }

                break;
            case double:
                if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d))
                {
                    converted = d;
                    return true;
                }

                break;
            case IReadOnlyList<string>:
                if (value.ValueKind == JsonValueKind.Array &&
                    value.EnumerateArray().All(static entry => entry.ValueKind == JsonValueKind.String))
                {
                    converted = value.EnumerateArray().Select(static entry => entry.ToString()).ToList();
                    return true;
                }

                break;
            case null:
                // a setting that declares no kind has no storage a write could land in
                break;
            default:
                if (value.ValueKind == JsonValueKind.Null)
                {
                    converted = "";
                    return true;
                }

                if (value.ValueKind == JsonValueKind.String)
                {
                    converted = value.GetString();
                    return true;
                }

                break;
        }

        converted = null;
        return false;
    }

    /// <summary>The expected JSON type of a setting, for the refusal message.</summary>
    internal static string KindName(object? current) => current switch
    {
        bool => "a boolean",
        int or long => "an integer",
        double => "a number",
        IReadOnlyList<string> => "an array of strings",
        null => "the value of a setting that declares a kind",
        _ => "a string",
    };
}
