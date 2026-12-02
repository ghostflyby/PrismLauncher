// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Modplatform endpoints: the merged per-provider
// search pass-through (provider = modrinth|flame), the per-provider indexed version lists,
// and the per-instance mods surface (list / tracked install / tracked update plus the
// enable/disable/uninstall renames). The install/update flows run as registered tasks
// (202 + taskId) like launch/import; the update task additionally publishes its found
// updates through the task view's optional result payload.

using System.Globalization;
using System.Text.Json;
using FlintLauncher.Core.Config;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.Minecraft;
using FlintLauncher.Core.ModPlatform;
using FlintLauncher.Core.ModPlatform.Flame;
using FlintLauncher.Core.ModPlatform.Modrinth;
using FlintLauncher.Core.Settings;
using FlintLauncher.Core.Validation;
using FlintLauncher.Core.Versioning;
using FlintLauncher.ExternalApi;
using FlintLauncher.ExternalApi.Flame;
using FlintLauncher.ExternalApi.Modrinth;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace FlintLauncher.Web.Endpoints;

public static class ModPlatformEndpoints
{
    public static void MapModPlatform(this RouteGroupBuilder api)
    {
        api.WithTags("ModPlatform");
        // ------------------------------------------------ modplatform/atlauncher/*
        // the ATLauncher surface (packsnew.json pass-through + staged pack install)
        api.MapAtLauncher();

        // -------------------------------------------------------- modplatform/ftb/*
        // the FTB App API surface (/modpack/all + /modpack/{id} pass-throughs + staged
        // pack install)
        api.MapFtb();

        // ---------------------------------------------------- modplatform/technic/*
        // the Technic Platform surface (search/trending pass-through, pack metadata with
        // solder detection + staged zip/Solder pack install)
        api.MapTechnic();

        // ------------------------------------------------ modplatform/{provider}/search
        // the merged search route of the two former /modplatform/{modrinth,flame}/search
        // endpoints; each provider keeps its own header hooks and hit mapping. The `type`
        // query param (default mods, back-compat) selects the searched resource type.
        api.MapGet("/modplatform/{provider}/search", async Task<IResult> (
            [AsParameters] ProviderSearchQuery query,
            [FromServices] ModrinthClient modrinth,
            [FromServices] HttpClient http,
            [FromServices] FlameClient flame,
            CancellationToken cancellationToken) =>
        {
            ModPlatformTasks.TryParseProvider(query.Provider, out var provider);
            var searchType = ProviderQueries.NormalizeSearchType(ProviderQueries.ParseSearchType(query.Type));
            return provider == ResourceProvider.Flame
                ? await FlameSearchAsync(searchType, query, flame, http, cancellationToken)
                : await ModrinthSearchAsync(searchType, query, modrinth, http, cancellationToken);
        }).Produces<FlameSearchResult[]>().Produces<ModrinthSearchResultView[]>();

        // ----------------------------------------------------- modplatform/{provider}/categories
        // GET /categories?gameId=432&classId=... (Flame) or GET /tag/category filtered by
        // project_type (Modrinth), mapped to [{id, name, icon}]. An explicit numeric classId
        // wins over `type` on Flame (search hits carry the raw CurseForge class id).
        api.MapGet("/modplatform/{provider}/categories", async Task<IResult> (
            [AsParameters] ProviderCategoriesQuery query,
            [FromServices] ModrinthClient modrinth, [FromServices] HttpClient http, [FromServices] FlameClient flame,
            CancellationToken cancellationToken) =>
        {
            ModPlatformTasks.TryParseProvider(query.Provider, out var provider);
            var searchType = ProviderQueries.NormalizeSearchType(ProviderQueries.ParseSearchType(query.Type));
            if (provider == ResourceProvider.Flame)
            {
                var effectiveClassId = string.IsNullOrWhiteSpace(query.ClassId)
                    ? FlameMod.GetClassId(searchType)
                    : ProviderQueries.ParseCurseForgeId(query.ClassId);

                FlameCategoryList categories;
                try
                {
                    categories = await flame.Categories.ForClassId(effectiveClassId)
                        .SendTo(http, cancellationToken);
                }
                catch (Exception e) when (e is FlameApiException)
                {
                    return ApiJson.Error("flame_unavailable",
                        $"curseforge categories failed: {e.Message}", 502);
                }

                return Results.Ok(ParseFlameCategories(categories).ToArray());
            }

            var projectType = ModrinthProjectType(searchType);

            List<ModrinthCategory>? modrinthCategories;
            try
            {
                modrinthCategories = await modrinth.Tags.Categories().SendTo(http, cancellationToken);
            }
            catch (Exception e) when (e is ModrinthApiException)
            {
                return ApiJson.Error("modrinth_unavailable",
                    $"modrinth categories failed: {e.Message}", 502);
            }

            return Results.Ok(ParseModrinthCategories(modrinthCategories, projectType).ToArray());
        }).Produces<ProviderCategoryView[]>();

        // --------------------------------------------------- modplatform/{provider}/mods/{projectId}/description
        api.MapGet("/modplatform/{provider}/mods/{projectId}/description",
            async Task<IResult> ([AsParameters] ProviderProjectQuery query,
                [FromServices] ModrinthClient modrinth, [FromServices] HttpClient http,
                [FromServices] FlameClient flame, CancellationToken cancellationToken) =>
        {
            ModPlatformTasks.TryParseProvider(query.Provider, out var provider);
            var projectId = query.ProjectId;

            string body;
            if (provider == ResourceProvider.Flame)
            {
                var modId = ProviderQueries.ParseCurseForgeId(projectId);

                try
                {
                    body = await flame.Projects.Description(modId).SendTo(http, cancellationToken);
                }
                catch (FlameApiException)
                {
                    // the failed fetch degrades to an empty body (the endpoint's own rule)
                    body = "";
                }
            }
            else
            {
                // the Modrinth body endpoint answers with plain text; a failed fetch
                // degrades to an empty body (the endpoint's own status rule)
                try
                {
                    body = await modrinth.Projects.Description(projectId).SendTo(http, cancellationToken);
                }
                catch (ModrinthApiException)
                {
                    body = "";
                }
            }

            return Results.Ok(new ProviderBodyView(body));
        }).Produces<ProviderBodyView>();

        // ------------------------------------------------ modplatform/{provider}/mods/{projectId}/changelog
        api.MapGet("/modplatform/{provider}/mods/{projectId}/changelog",
            async Task<IResult> ([AsParameters] ProviderChangelogQuery query, [FromServices] FlameClient flame,
                [FromServices] HttpClient http, CancellationToken cancellationToken) =>
        {
            // CurseForge only: the query record's rule refused every other provider
            var modId = ProviderQueries.ParseCurseForgeId(query.ProjectId);
            var fileIdNum = ProviderQueries.ParseCurseForgeId(query.FileId);

            string body;
            try
            {
                body = await flame.Files.Changelog(modId, fileIdNum).SendTo(http, cancellationToken);
            }
            catch (FlameApiException)
            {
                // the failed fetch degrades to an empty body (the endpoint's own rule)
                body = "";
            }

            return Results.Ok(new ProviderBodyView(body));
        }).Produces<ProviderBodyView>();

        // ------------------------------------------------ modplatform/{provider}/versions
        api.MapGet("/modplatform/{provider}/versions", async Task<IResult> (
            [AsParameters] ProviderVersionsQuery query, [FromServices] ModrinthClient modrinth,
            [FromServices] HttpClient http, [FromServices] FlameClient flame) =>
        {
            ModPlatformTasks.TryParseProvider(query.Provider, out var provider);
            var projectId = query.ProjectId;

            var versions = new List<IndexedVersion>();
            if (provider == ResourceProvider.Flame)
            {
                FlameFileList doc;
                try
                {
                    doc = await flame.Files.List(projectId).SendTo(http);
                }
                catch (Exception e) when (e is FlameApiException)
                {
                    return ApiJson.Error("flame_unavailable",
                        $"{query.Provider} version list failed: {e.Message}", 502);
                }

                try
                {
                    // loads + validates every file, sorted newest first (a broken body
                    // surfaces as the invalid-response error below)
                    versions.AddRange(FlameMod.LoadIndexedPackVersions(projectId, doc.Data));
                }
                catch (JsonException e)
                {
                    return ApiJson.Error("flame_invalid_response",
                        $"{query.Provider} version list is invalid: {e.Message}", 502);
                }
            }
            else
            {
                List<ModrinthVersion> versionDtos;
                try
                {
                    versionDtos = await modrinth.Versions.Query(projectId).SendTo(http);
                }
                catch (Exception e) when (e is ModrinthApiException)
                {
                    return ApiJson.Error("modrinth_unavailable",
                        $"{query.Provider} version list failed: {e.Message}", 502);
                }

                foreach (var dto in versionDtos)
                {
                    try
                    {
                        if (ModrinthPackIndex.LoadIndexedPackVersion(dto) is not { } version)
                        {
                            continue;
                        }

                        if (version.FileId.Length != 0)
                        {
                            versions.Add(version);
                        }
                    }
                    catch (JsonException)
                    {
                        // skip malformed entries, like the dependency resolver
                    }
                }
            }

            return Results.Ok(versions.Select(VersionView).ToArray());
        }).Produces<ProviderVersionView[]>();

        // ------------------------------------------------------ instances/{id}/mods
        api.MapGet("/instances/{id}/mods", async (string id,
            [FromServices] InstanceList instances, [FromServices] InstanceMutationLock instanceLock) =>
        {
            await instanceLock.WaitAsync();
            try
            {
                if (LookupInstance(instances, id) is not { } instance)
                {
                    return ApiJson.NotFound("instance_not_found", $"no launchable instance '{id}'");
                }

                var folder = instance.LoaderModList();
                folder.Update();
                var mods = folder.Mods
                    .Where(mod => !mod.Fileinfo.Name.StartsWith('.'))
                    .Select(mod =>
                    {
                        var metadata = folder.GetMetadata(mod);
                        var fileName = mod.Fileinfo.Name;
                        var name = metadata is { } meta && meta.Name.Length != 0
                            ? meta.Name
                            : Path.GetFileNameWithoutExtension(fileName);
                        return new InstalledModView(
                            fileName,
                            name,
                            metadata is { VersionNumber: { Length: > 0 } versionNumber } ? versionNumber : null,
                            metadata is { Provider: { } provider } ? ModPlatformTasks.ProviderKey(provider) : null,
                            mod.Enabled);
                    })
                    .ToArray();
                return Results.Ok(mods);
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces<InstalledModView[]>();

        // the body is a bare array of selections; the two collection rules and the
        // selections' own rules run ahead of the handler
        api.MapPost("/instances/{id}/mods/install", async (string id,
            [NotNullElements][MinElements(1)] List<ModInstallSelection> selections,
            [FromServices] InstanceList instances, [FromServices] InstanceMutationLock instanceLock,
            [FromServices] ModrinthClient modrinth, [FromServices] HttpClient http, [FromServices] FlameClient flame,
            [FromServices] FlintTaskRegistry registry) =>
        {
            // the selections' rules already accepted every provider and projectId, so this
            // parse has no failure branch left (docs/VALIDATION.md section 2.1)
            var requests = selections.Select(selection =>
            {
                ModPlatformTasks.TryParseProvider(selection.Provider, out var provider);
                return new ModInstallRequest(provider, selection.ProjectId, selection.VersionId ?? "");
            }).ToList();

            await instanceLock.WaitAsync();
            try
            {
                if (LookupInstance(instances, id) is not { } instance)
                {
                    return ApiJson.NotFound("instance_not_found", $"no launchable instance '{id}'");
                }

                ModPlatformTasks.EnsureProfileLoaded(instance);
                var profile = instance.GetPackProfile();
                var mcVersion = profile.GetComponentVersion("net.minecraft");
                if (mcVersion.Length == 0)
                {
                    return ApiJson.Error("instance_unresolved",
                        $"instance '{id}' has no resolved minecraft version; its components must be resolved first", 409);
                }

                var task = new ModInstallTask(instance, instance.LoaderModList(), requests,
                    mcVersion, profile.GetSupportedModLoaders() ?? ModLoaderType.None,
                    modrinth, http, flame);

                // the payload is the install's own result; a failed install has none, which is
                // what the failure branch means
                var entry = registry.Start("mods-install", handle => handle.RunAsync(async token => handle.Result = await task.RunAsync(token).ConfigureAwait(false)),
                    instance.Id());

                return Results.Accepted($"/api/v1/tasks/{entry.Id}", new TaskAcceptedResponse(entry.Id));
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces<TaskAcceptedResponse>(202);

        api.MapPost("/instances/{id}/mods/update", async (string id, ModsUpdateRequest? filter,
            [FromServices] InstanceList instances, [FromServices] InstanceMutationLock instanceLock, [FromServices] IOptionsMonitor<FlintConfigFile> config,
            [FromServices] ModrinthClient modrinth, [FromServices] HttpClient http, [FromServices] FlameClient flame, [FromServices] FlintTaskRegistry registry) =>
        {
            await instanceLock.WaitAsync();
            try
            {
                if (LookupInstance(instances, id) is not { } instance)
                {
                    return ApiJson.NotFound("instance_not_found", $"no launchable instance '{id}'");
                }

                ModPlatformTasks.EnsureProfileLoaded(instance);

                // release channels (#3404): the request's explicit list wins; otherwise the
                // global ModUpdateReleaseTypes setting (the ResourceUpdateDialog fallback) —
                // read from the typed user layer
                IReadOnlyList<IndexedVersionType> releaseTypes =
                    filter?.ReleaseTypes is { Count: > 0 } requested
                        ? IndexedVersionType.FromStringList(requested)
                        : IndexedVersionType.FromStringList(SettingsJson.ToStringList(
                            config.CurrentValue.ModDownload.ModUpdateReleaseTypes ?? "[]"));

                var task = new ModsUpdateTask(instance, instance.LoaderModList(), filter?.Mods, modrinth, http, flame, releaseTypes);

                // the payload is the check's own result; a failed check has none
                var entry = registry.Start("mods-update", handle => handle.RunAsync(async token => handle.Result = await task.RunAsync(token).ConfigureAwait(false)),
                    instance.Id());

                return Results.Accepted($"/api/v1/tasks/{entry.Id}", new TaskAcceptedResponse(entry.Id));
            }
            finally
            {
                instanceLock.Release();
            }
        }).Produces<TaskAcceptedResponse>(202);
    }

    // ----------------------------------------------------------------- helpers

    /// <summary>The Modrinth project_type facet value of a normalized search type (the C++
    /// resourceTypeParameter map is mod/resourcepack/shader/datapack/modpack).</summary>
    private static string ModrinthProjectType(ResourceType type) => type switch
    {
        ResourceType.Mod => "mod",
        ResourceType.ResourcePack => "resourcepack",
        ResourceType.ShaderPack => "shader",
        ResourceType.DataPack => "datapack",
        ResourceType.Modpack => "modpack",
        _ => "",
    };

    /// <summary>The Flame /categories response mapped to [{id, name, icon}] (missing icons
    /// become "").</summary>
    private static List<ProviderCategoryView> ParseFlameCategories(FlameCategoryList doc)
    {
        var result = new List<ProviderCategoryView>();
        foreach (var entry in doc.Data ?? [])
        {
            if (entry is not { } cat)
            {
                continue;
            }

            result.Add(new ProviderCategoryView(
                (cat.Id ?? 0).ToString(CultureInfo.InvariantCulture),
                cat.Name ?? "",
                cat.Icon ?? ""));
        }

        return result;
    }

    /// <summary>The Modrinth /tag/category response filtered by project_type and mapped to
    /// [{id, name, icon}] (the Modrinth category id is its name, like LoadCategories).</summary>
    private static List<ProviderCategoryView> ParseModrinthCategories(List<ModrinthCategory>? entries,
        string projectType)
    {
        var result = new List<ProviderCategoryView>();
        if (entries is null)
        {
            return result;
        }

        foreach (var entry in entries)
        {
            if (entry.ProjectType != projectType)
            {
                continue;
            }

            var name = entry.Name;
            result.Add(new ProviderCategoryView(name, name, entry.Icon));
        }

        return result;
    }

    /// <summary>The CurseForge search pass-through (the x-api-key header rides the
    /// operation's request builder; hits map through FlameMod.LoadIndexedPack).</summary>
    private static async Task<IResult> FlameSearchAsync(ResourceType resourceType, ProviderSearchQuery query,
        FlameClient flame, HttpClient http, CancellationToken cancellationToken)
    {
        var loaders = string.IsNullOrWhiteSpace(query.Loader)
            ? (ModLoaderType?)null
            : ModIndex.GetModLoaderFromString(query.Loader.Trim().ToLowerInvariant());

        IReadOnlyList<int>? loaderIds = null;
        if (loaders is { } selected)
        {
            selected &= ~ModLoaderType.DataPack;
            if (selected != 0)
            {
                loaderIds = FlameMod.GetModLoaderFilterIds(selected);
            }
        }

        var sorting = FlameSorting(query.Index);

        FlameProjectList doc;
        try
        {
            doc = await flame.Search.Query(
                    classId: FlameMod.GetClassId(resourceType),
                    offset: query.Offset < 0 ? 0 : query.Offset,
                    searchFilter: string.IsNullOrWhiteSpace(query.Query) ? null : query.Query,
                    sortField: (int)sorting.Index,
                    modLoaderTypes: loaderIds,
                    gameVersion: string.IsNullOrWhiteSpace(query.Version) ? null : query.Version)
                .SendTo(http, cancellationToken);
        }
        catch (Exception e) when (e is FlameApiException)
        {
            return ApiJson.Error("flame_unavailable",
                $"curseforge search failed: {e.Message}", 502);
        }

        var results = new List<FlameSearchResult>();
        foreach (var hit in doc.Data ?? [])
        {
            if (hit is not { } hitDto)
            {
                continue;
            }

            // map the hit through the core loader, like the C++ search page does
            IndexedPack pack;
            try
            {
                pack = FlameMod.LoadIndexedPack(hitDto);
            }
            catch (JsonException)
            {
                continue;
            }

            results.Add(new FlameSearchResult(
                pack.AddonId,
                pack.Slug ?? "",
                pack.Name,
                pack.LogoUrl ?? "",
                pack.Authors.Count != 0 ? pack.Authors[0].Name : "",
                hitDto.DownloadCount));
        }

        return Results.Ok(results.ToArray());
    }

    /// <summary>The Modrinth search pass-through (PAT header through the operation's request
    /// builder; the launcher search vocabulary translates into the wire's facet groups —
    /// each group OR-s its values, the groups AND together).</summary>
    private static async Task<IResult> ModrinthSearchAsync(ResourceType resourceType, ProviderSearchQuery query,
        ModrinthClient modrinth, HttpClient http, CancellationToken cancellationToken)
    {
        var projectType = ModrinthProjectType(resourceType);
        var loaderFlags = string.IsNullOrWhiteSpace(query.Loader)
            ? (ModLoaderType?)null
            : ModIndex.GetModLoaderFromString(query.Loader.Trim().ToLowerInvariant());

        var facets = new List<IReadOnlyList<string>>();
        if (loaderFlags is { } supported)
        {
            facets.Add(ProviderQueries.ModrinthSearchLoaders.Where(known => (supported & known) != 0)
                .Select(ModIndex.GetModLoaderAsString).Select(name => "categories:" + name).ToList());
        }

        if (!string.IsNullOrWhiteSpace(query.Version))
        {
            facets.Add(["versions:" + ModrinthVersionFormat.ToWire(new McVersion(query.Version))]);
        }

        facets.Add(["project_type:" + projectType]);

        ModrinthSearchResults search;
        try
        {
            search = await modrinth.Search.Query(
                offset: query.Offset < 0 ? 0 : query.Offset,
                query: string.IsNullOrWhiteSpace(query.Query) ? null : query.Query,
                index: string.IsNullOrWhiteSpace(query.Index) ? "relevance" : query.Index,
                projectType: projectType,
                facets: facets).SendTo(http, cancellationToken);
        }
        catch (Exception e) when (e is ModrinthApiException)
        {
            return ApiJson.Error("modrinth_unavailable", $"modrinth search failed: {e.Message}", 502);
        }

        var results = new List<ModrinthSearchResultView>();
        foreach (var hit in search.Hits)
        {
            results.Add(new ModrinthSearchResultView(
                hit.ProjectId,
                hit.Slug,
                hit.Title,
                hit.IconUrl ?? "",
                hit.Author,
                hit.Downloads));
        }

        return Results.Ok(results.ToArray());
    }

    /// <summary>The MinecraftInstance for a {ref} (null when missing or not a Minecraft
    /// instance — the mods surface only exists for real instances, like launch).
    /// every endpoint resolves through the addressing chain.</summary>
    private static MinecraftInstance? LookupInstance(InstanceList instances, string reference) =>
        instances.ResolveInstance(reference) as MinecraftInstance;

    /// <summary>The Flame sorting method by (case-insensitive) name, defaulting to Popularity
    /// (the CurseForge API's default sortField).</summary>
    private static SortingMethod FlameSorting(string index)
    {
        var methods = FlameMod.GetSortingMethods();
        if (!string.IsNullOrWhiteSpace(index))
        {
            foreach (var method in methods)
            {
                if (string.Equals(method.Name, index, StringComparison.OrdinalIgnoreCase))
                {
                    return method;
                }
            }
        }

        return methods.FirstOrDefault(m => m.Name == "Popularity",
            new SortingMethod { Index = 2, Name = "Popularity" });
    }

    private static ProviderVersionView VersionView(IndexedVersion version) => new(
        version.FileId,
        // CurseForge has no version numbers — fall back to the display name (the
        // Packwiz::createModFormat rule)
        version.VersionNumber ?? version.Version,
        version.Date,
        version.FileName,
        version.DownloadUrl ?? "",
        ModIndex.ModLoaderTypesToList(version.Loaders).Select(ModIndex.GetModLoaderAsString).ToArray(),
        version.McVersion.Distinct().ToArray());
}
