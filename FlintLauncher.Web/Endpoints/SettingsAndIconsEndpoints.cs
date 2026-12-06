// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Settings groups (the global settings pages of the C++ UI collapse into named key groups
// over the typed flint.json stack; the group KEYS are the wire contract and stay except
// where the key placement retires one, while the values come from the single key registry
// FlintConfigKeys — the old Groups value-table + GlobalSettingsRegistration double
// bookkeeping retired) and the global icon library endpoints (IconPickerDialog). The icon
// half runs on the injected IconPool model (IconsDir setting honored).
//
// Secret rerouting: PUT of ProxyPass/ModrinthToken/FlameKeyOverride writes the
// ISecretStore (flint.json carries no secret fields); GET serves the stored values so
// the wire contract is unchanged for the host.

using System.Text.Json;
using System.Text.Json.Nodes;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Icons;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.Secrets;
using FlintLauncher.Core.Settings;
using FlintLauncher.Core.Validation;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.OpenApi;
using FlintLauncher.Web.Services;
using Microsoft.AspNetCore.Mvc;
using TruePath;
using TruePath.SystemIo;

namespace FlintLauncher.Web.Endpoints;

public static class SettingsAndIconsEndpoints
{
    /// <summary>group -> ordered wire keys — the keys each C++ settings page owns. Each
    /// group is a view across the two launcher files and the secret store: GET reads the
    /// resolved union of flint.json and .local/flint.json (the secret trio from the
    /// ISecretStore), PUT routes every key through the registry to the file of its
    /// placement (docs/reform/LAYERING.md section 3). Membership and order live here;
    /// the values and placements live in FlintConfigKeys / the record initializers.</summary>
    public static readonly IReadOnlyDictionary<SettingsGroup, IReadOnlyList<string>> Groups =
        new Dictionary<SettingsGroup, IReadOnlyList<string>>()
        {
            [SettingsGroup.Launcher] =
            [
                "MenuBarInsteadOfToolBar",
                "NumberOfConcurrentTasks",
                "NumberOfConcurrentDownloads",
                "NumberOfManualRetries",
                "RequestTimeout",
                "CloseAfterLaunch",
                "QuitAfterGameStop",
                "AutoCloseConsole",
                // LauncherPage (instance list + console behavior)
                "InstSortMode",
                "InstRenamingMode",
                "ShowConsole",
                "ShowConsoleOnError",
                "LogPrePostOutput",
                "ConsoleMaxLines",
                "ConsoleOverflowStop",
                // java wizard / modpack flow switches owned by the launcher pages
                "IgnoreJavaWizard",
                "ModDependenciesDisabled",
                "SkipModpackUpdatePrompt",
                "DownloadGameFilesDuringInstanceCreation",
                "ShowModIncompat",
            ],
            [SettingsGroup.Minecraft] =
            [
                "MinMemAlloc",
                "MaxMemAlloc",
                "MinecraftWinWidth",
                "MinecraftWinHeight",
                "LaunchMaximized",
                "PreLaunchCommand",
                "PostExitCommand",
                "WrapperCommand",
                "Env",
                // game time (MinecraftPage "game time" section)
                "ShowGameTime",
                "ShowGlobalGameTime",
                "RecordGameTime",
                "ShowGameTimeWithoutDays",
                // native library workarounds + performance (MinecraftPage "workarounds")
                "UseNativeOpenAL",
                "CustomOpenALPath",
                "UseNativeGLFW",
                "CustomGLFWPath",
                "UseNativeSDL",
                "CustomSDLPath",
                "EnableFeralGamemode",
                "EnableMangoHud",
                "UseDiscreteGpu",
                "UseZink",
                "LowMemWarning",
                "OnlineFixes",
            ],
            [SettingsGroup.Java] =
            [
                // C++ default is the empty path: the automatic-java machinery fills it
                "JavaPath",
                "JvmArgs",
                "IgnoreJavaCompatibility",
                // the GLOBAL automatic-java switches whose C++ defaults derive from JavaPath
                // being empty (Application.cpp:768-770 — the one-shot import materializes the
                // derived pair into flint.json). AutomaticJava itself is the instance-level
                // flag (MinecraftInstance.cpp:191 registers it instance-side; AutoInstallJava
                // writes it, BaseInstance consults it): it serves from the instance settings
                // endpoints and retired from this launcher view (LAYERING.md section 3)
                "AutomaticJavaDownload",
                "AutomaticJavaSwitch",
            ],
            [SettingsGroup.Dirs] =
            [
                // LauncherPage folders (IconsDir/SkinsDir relative to the data dir, JavaDir
                // under store root semantics since the store remount; InstanceDir itself is
                // structural in the host and stays unwritable). CentralModsDir left with
                // (true dead setting, unregistered).
                "IconsDir",
                "DownloadsDir",
                "DownloadsDirWatchRecursive",
                "MoveModsFromDownloadsDir",
                "SkinsDir",
                "JavaDir",
            ],
            [SettingsGroup.Language] =
            [
                // LanguagePage
                "Language",
                "UseSystemLocale",
            ],
            [SettingsGroup.Meta] =
            [
                // custom mirrors: MetaURLOverride feeds the metadata index, ResourceURLOverride
                // the AssetUpdateTask and LegacyFMLLibsURLOverride the LegacyFMLLibrariesTask
                // (read hooks already live in the core launch steps)
                "MetaURLOverride",
                "ResourceURLOverride",
                "LegacyFMLLibsURLOverride",
            ],
            [SettingsGroup.Proxy] =
            [
                // ProxyPage: written values reach the client's handlers through NetConfigApplier;
                // ProxyPass is a secret — same wire key, ISecretStore storage
                "ProxyType",
                "ProxyAddr",
                "ProxyPort",
                "ProxyUser",
                "ProxyPass",
            ],
            [SettingsGroup.Api] =
            [
                "FlameKeyOverride",
                "ModrinthToken",
                "MetaURLOverride",
                "MSAClientIDOverride",
                "UserAgentOverride",
                // paste providers (the registerSettings "HACK" block; the paste endpoint reads them)
                "PastebinType",
                "PastebinCustomAPIBase",
            ],
            [SettingsGroup.Tools] =
            [
                "JsonEditor",
                "JProfilerPath",
                "JVisualVMPath",
                "MCEditPath",
            ],
        };

    public static void MapSettingsAndIcons(this RouteGroupBuilder api)
    {
        api.WithTags("Settings");
        api.MapGet("/settings", ([FromServices] FlintConfigStore config, [FromServices] ISecretStore secrets) =>
        {
            var groups = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (group, keys) in Groups)
            {
                var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var key in keys)
                {
                    // the secret trio serves from the store; everything else from the
                    // typed stack's resolved fold (defaults = the record property defaults)
                    values[key] = FlintConfigKeys.IsSecret(key)
                        ? secrets.Get(key) ?? ""
                        : FlintConfigKeys.ShapeOf(key) is { } shape
                            ? JsonOf(config.Get(key), shape)
                            : TypedValue(config.Get(key), FlintConfigKeys.Default(key));
                }

                groups[group.WireName()] = values;
            }

            return Results.Ok(new SettingsGroupsResponse(groups));
        }).Produces<SettingsGroupsResponse>();

        api.MapPut("/settings", async ([FromServices] FlintConfigStore config, [FromServices] ISecretStore secrets,
            [FromServices] NetConfigApplier netConfig, [FromServices] DirSettingsApplier dirSettings,
            GlobalSettingsPutRequest body) =>
        {
            var keys = Groups[body.Group];

            // the whole request is checked before anything is written: one unknown key
            // refuses all of it
            foreach (var prop in body.Values.EnumerateObject())
            {
                if (!keys.Contains(prop.Name))
                {
                    return ApiJson.Error("unknown_setting",
                        $"key '{prop.Name}' is not part of group '{body.Group.WireName()}'", 400);
                }
            }

            var writes = new List<KeyValuePair<string, object?>>();
            var secretWrites = new List<KeyValuePair<string, string>>();
            foreach (var prop in body.Values.EnumerateObject())
            {
                // a JSON-shaped key takes its declared shape (the native JSON, or the
                // legacy JSON-text form); every other key converts by the kind its default
                // declares. A value of the wrong JSON type is refused, never coerced
                // (docs/VALIDATION.md section 2.2) — the same contract as the instance
                // settings endpoint
                if (!TryConvertSetting(prop, out var value, out var expected))
                {
                    return ApiJson.Error([new ValidationFailure(prop.Name,
                            $"The field {prop.Name} must be {expected}.")]);
                }

                if (FlintConfigKeys.IsSecret(prop.Name))
                {
                    // the secret trio never touches flint.json — its write goes to the
                    // ISecretStore (empty clears the stored secret)
                    secretWrites.Add(new(prop.Name, Variant.AsString(value)));
                }
                else
                {
                    writes.Add(new(prop.Name, value));
                }
            }

            // one update per file; a file whose update is refused is not written
            try
            {
                var entries = writes
                    .Select(write => (Entry: FlintConfigKeys.Resolve(write.Key)!, write.Value))
                    .ToArray();
                foreach (var placement in new[] { ConfigPlacement.Local, ConfigPlacement.Roamable })
                {
                    if (entries.Any(entry => entry.Entry.Placement == placement))
                    {
                        await config.UpdateAsync(placement, current => entries
                            .Where(entry => entry.Entry.Placement == placement)
                            .Aggregate(current, (payload, entry) => entry.Entry.Apply(payload, entry.Value)));
                    }
                }
            }
            catch (ValidationFailedException e)
            {
                return ApiJson.Error(e.Failures);
            }

            // the secret trio lands after the config writes
            if (secretWrites.Count > 0)
            {
                await secrets.UpdateAsync(stored =>
                {
                    var next = new Dictionary<string, string>(stored, StringComparer.Ordinal);
                    foreach (var (name, secret) in secretWrites)
                    {
                        if (secret.Length > 0)
                        {
                            next[name] = secret;
                        }
                        else
                        {
                            next.Remove(name);
                        }
                    }

                    return next;
                });
            }

            if (secretWrites.Count > 0)
            {
                netConfig.Apply();
            }

            // the dir-kind models re-pointed through the subscription already; this second,
            // idempotent pass is the one whose failure reaches the caller (a root that cannot
            // be created is a 500, not a log line)
            if (body.Group == SettingsGroup.Dirs)
            {
                dirSettings.Apply();
            }

            return Results.NoContent();
        }).Produces(204);

        // ---- global icon library (IconPickerDialog) ------------------------------------
        // the surface talks to the injected IconPool model (key→path index, scan,
        // install/delete) and the IconsDir SETTING decides where the library lives — the
        // three former hardcoded Path.Combine(DataDir, "icons") sites ignored the setting.

        api.MapGet("/icons", ([FromServices] IconPool icons) =>
        {
            icons.IconsDir.CreateDirectory();
            return Results.Ok(icons.Entries()
                .Select(entry => new IconView(entry.Key, entry.DisplayName))
                .ToArray());
        }).Produces<IconView[]>();

        api.MapPost("/icons", async (HttpRequest request, [FromServices] IconPool icons) =>
        {
            if (!request.HasFormContentType || request.Form.Files.Count == 0)
            {
                return ApiJson.Error("invalid_request", "multipart file field is required", 400);
            }

            icons.IconsDir.CreateDirectory();
            var installed = new List<string>();
            foreach (var file in request.Form.Files)
            {
                var suffix = Path.GetExtension(file.FileName).TrimStart('.');
                if (!IconFiles.IsIconSuffix(suffix.ToLowerInvariant()))
                {
                    return ApiJson.Error("invalid_icon", $"unsupported icon type: {file.FileName}", 400);
                }

                var temp = new AbsolutePath(Path.GetTempPath())
                           / $"flint-icon-{Guid.NewGuid():N}{Path.GetExtension(file.FileName)}";
                await using (var stream = temp.Create())
                {
                    await file.CopyToAsync(stream);
                }

                var name = Path.GetFileNameWithoutExtension(file.FileName);
                if (!icons.Install(temp, name))
                {
                    return ApiJson.Error("invalid_icon", $"could not install {file.FileName}", 400);
                }

                installed.Add(name);
            }

            return Results.Ok(new IconInstalledResponse(installed[0]));
        }).WithMetadata(new FormUploadMarker("multipart form: icon file (png/jpg/svg)")).Produces<IconInstalledResponse>();

        api.MapDelete("/icons/{key}", (string key, [FromServices] IconPool icons) =>
            icons.Delete(key)
                ? Results.NoContent()
                : ApiJson.NotFound("icon_not_found", $"no icon '{key}'")).Produces(204);

        api.MapPut("/instances/{ref}/icon", async (string @ref, HttpRequest request,
            [FromServices] InstanceList instances, [FromServices] IconPool icons) =>
        {
            if (instances.ResolveInstance(@ref) is not MinecraftInstance instance)
            {
                return ApiJson.NotFound("instance_not_found", $"no launchable instance '{@ref}'");
            }

            string key;
            if (request is { HasFormContentType: true, Form.Files.Count: > 0 })
            {
                icons.IconsDir.CreateDirectory();
                var file = request.Form.Files[0];
                var temp = new AbsolutePath(Path.GetTempPath())
                           / $"flint-icon-{Guid.NewGuid():N}{Path.GetExtension(file.FileName)}";
                await using (var stream = temp.Create())
                {
                    await file.CopyToAsync(stream);
                }

                if (!icons.Install(temp, instance.Id()))
                {
                    return ApiJson.Error("invalid_icon", $"could not install {file.FileName}", 400);
                }

                key = instance.Id();
            }
            else
            {
                var form = await request.ReadFormAsync();
                key = form["iconKey"].ToString();
                if (key.Length == 0)
                {
                    return ApiJson.Error("invalid_request", "iconKey or multipart file is required", 400);
                }
            }

            await instance.SetIconKeyAsync(key);
            instance.SaveNow();
            return Results.NoContent();
        }).WithMetadata(new FormUploadMarker("multipart form: icon file, or form field iconKey referencing an installed icon")).Produces(204);
    }

    /// <summary>Converts a body value by its key's declared kind: a JSON-shaped key takes its
    /// shape, every other key the kind its default declares. On a refusal,
    /// <paramref name="expected"/> names the JSON type for the message.</summary>
    private static bool TryConvertSetting(JsonProperty property, out object? value, out string expected)
    {
        if (FlintConfigKeys.ShapeOf(property.Name) is { } shape)
        {
            expected = InstanceEndpoints.JsonShapeName(shape);
            return InstanceEndpoints.TryConvertJsonShape(property.Value, shape, out value);
        }

        var kind = FlintConfigKeys.Default(property.Name);
        expected = InstanceEndpoints.KindName(kind);
        return InstanceEndpoints.TryConvertByKind(property.Value, kind, out value);
    }

    /// <summary>The JSON a JSON-shaped key's stored value takes on the wire: the native map
    /// or list, the text a member that stores it already is. An unset member reads as the
    /// empty shape.</summary>
    private static JsonNode JsonOf(object? value, SettingsJsonShape shape) => value switch
    {
        null => shape == SettingsJsonShape.Map ? new JsonObject() : new JsonArray(),
        string text => JsonValue.Create(text),
        EnvMap map => new JsonObject(map.Select(static pair => new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value))),
        IEnumerable<string> list => new JsonArray(list.Select(static item => (JsonNode?)JsonValue.Create(item)).ToArray()),
        _ => shape == SettingsJsonShape.Map ? new JsonObject() : new JsonArray(),
    };

    /// <summary>Normalize a stored value to the kind its key's default declares, for the
    /// settings view.</summary>
    private static object TypedValue(object? value, object? def) => def switch
    {
        bool => Variant.AsBool(value),
        int => Variant.AsInt(value),
        long => Variant.AsLong(value),
        double => Variant.AsDouble(value),
        _ => Variant.AsString(value),
    };
}
