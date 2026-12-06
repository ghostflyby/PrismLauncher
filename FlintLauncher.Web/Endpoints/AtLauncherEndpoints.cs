// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// ATLauncher endpoints: the packsnew.json pass-through (the pack list and the
// per-pack version list, both mapped through AtLauncherJson.LoadPackIndex like the
// C++ AtlListModel) and the pack install — AtLauncherPackInstallTask run through the same
// staged-commit flow as POST /instances/vanilla (the ATL configs/mods downloads are small,
// so the flow is synchronous: 201 with the committed instance, 500 creation_failed with the
// failure reason otherwise, e.g. a Configs.json 404 for an unknown pack/version).
//
// The ATL download-server/API URL hooks (AtLauncherClientOptions.DownloadServerUrl /
// ApiBaseUrl) are per-host state (AtLauncherClient — the headless equivalent of the C++
// BuildConfig constants). The install's `serverUrl` body field selects a per-request derived
// client instead of mutating the shared one, so an override can never leak into other
// requests (and needs no restore).

using System.Text.Json;
using FlintLauncher.Core.Instances;
using FlintLauncher.Core.IO;
using FlintLauncher.Core.ModPlatform.AtLauncher;
using FlintLauncher.Core.Net;
using FlintLauncher.Core.Tasks;
using FlintLauncher.ExternalApi.AtLauncher;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.Services;
using Microsoft.AspNetCore.Mvc;
using TruePath;

namespace FlintLauncher.Web.Endpoints;

public static class AtLauncherEndpoints
{
    public static void MapAtLauncher(this RouteGroupBuilder api)
    {
        api.WithTags("ModPlatform");
        // ------------------------------------------------ modplatform/atlauncher/packs
        // the packsnew.json pass-through (AtlListModel::loadIndexedPack's mapping)
        api.MapGet("/modplatform/atlauncher/packs", ([FromServices] AtLauncherClient atlauncher, [FromServices] HttpClient http) =>
                WithIndexAsync(atlauncher, http, packs => Results.Ok(packs.Select(PackView).ToArray())))
            .Produces<AtLauncherPackView[]>();

        // ---------------------------------------- modplatform/atlauncher/packs/{name}/versions
        // the index carries each pack's version list (the ATL CDN has no per-pack index URL,
        // so this re-reads packsnew.json and matches the pack by name, case-insensitively)
        api.MapGet("/modplatform/atlauncher/packs/{name}/versions", (string name,
                [FromServices] AtLauncherClient atlauncher, [FromServices] HttpClient http) => WithIndexAsync(
                atlauncher, http,
                packs =>
                {
                    var pack = packs.FirstOrDefault(candidate =>
                        string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
                    return pack is null
                        ? ApiJson.NotFound("pack_not_found", $"no ATLauncher pack '{name}'")
                        : Results.Ok(pack.Versions
                            .Select(version => new AtLauncherPackVersionView(version.Version, version.Minecraft))
                            .ToArray());
                }))
            .Produces<AtLauncherPackVersionView[]>();

        // ------------------------------------------------ modplatform/atlauncher/install
        api.MapPost("/modplatform/atlauncher/install", async Task<IResult> (
            AtLauncherInstallRequest request, [FromServices] AtLauncherClient atlauncherApi, [FromServices] HttpClient http,
            [FromServices] InstanceList instances, [FromServices] InstanceMutationLock instanceLock) =>
        {
            // the request's client is resolved up front: a serverUrl override derives its own
            // client, the shared one is never mutated (nothing to restore)
            var atlauncher = ResolveApi(atlauncherApi, request.ServerUrl);

            await instanceLock.WaitAsync();
            try
            {
                var task = new AtLauncherPackInstallTask(request.Name, request.Version, api: atlauncher,
                    http: http)
                {
                    TargetDir = default,
                    Group = request.Group ?? "",
                    OptionalModsSelection = request.OptionalMods ?? new Dictionary<string, bool>(),
                    // the task is created without a MetaCache, so it downloads into a
                    // temporary folder (see the task header note)
                };
                // the staged commit derives the folder from the display name: the pack name is
                // the instance name (like the C++ ATL import dialog's default), the icon
                // follows the vanilla endpoint's "default" fallback
                task.SetName(request.Name);
                task.Icon = request.IconKey ?? "default";
                if (!string.IsNullOrWhiteSpace(request.ChooseLoaderVersion))
                {
                    // the loader "choose" mode's pre-set answer
                    task.ChooseLoaderVersion = (_, _) => request.ChooseLoaderVersion;
                }

                // staged-commit path: the task runs inside an InstanceList staging folder that
                // InstanceStaging commits into instances/ on success (WrapInstanceTask)
                var wrapped = instances.WrapInstanceTask(task);
                // compute the expected id BEFORE running the task: after the commit the
                // directory already exists and DirNameFromString would return "<name>(1)"
                AbsolutePath inDir = instances.PrimaryDir();
                var expectedId = FileNaming.DirNameFromString(request.Name, [inDir]);
                try
                {
                    await wrapped(CancellationToken.None);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // the inner task's reason surfaces as the exception (unknown pack/version
                    // keep their text)
                    return ApiJson.Error("creation_failed", TaskWork.ReasonOf(e), 500);
                }

                await instances.LoadListAsync();
                // the staged commit's expected dirname, resolved through the chain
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
    }

    // ----------------------------------------------------------------- helpers

    /// <summary>The request's ATLauncher client: the shared one, or — with a `serverUrl`
    /// override — a derived client, leaving the shared instance untouched. A set override is
    /// an absolute http(s) URL by the request record's rule; a blank one means "no
    /// override".</summary>
    private static AtLauncherClient ResolveApi(AtLauncherClient atlauncher, string? serverUrl)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            return atlauncher;
        }

        var trimmed = serverUrl.Trim();
        // the URL builders concatenate directly onto the base, so keep the slash
        return new AtLauncherClient(new AtLauncherClientOptions
        {
            DownloadServerUrl = trimmed.EndsWith('/') ? trimmed : trimmed + "/",
            // (ApiBaseUrl is only read by the share-code flow, never by the install)
        });
    }

    /// <summary>Fetch + parse packsnew.json (the shared logic of the two GET endpoints) and
    /// hand the packs to <paramref name="map"/>; fetch/parse failures map to the uniform
    /// 502 error envelope instead.</summary>
    private static async Task<IResult> WithIndexAsync(AtLauncherClient atlauncher, HttpClient http,
        Func<List<IndexedPack>, IResult> map)
    {
        List<IndexedPack> packs;
        try
        {
            packs = await atlauncher.Packs.Index().FetchAsync(http);
        }
        catch (AtLauncherApiException e) when (e.InnerException is JsonException)
        {
            return ApiJson.Error("atlauncher_invalid_response",
                $"atlauncher pack index is invalid: {e.Message}", 502);
        }
        catch (AtLauncherApiException e)
        {
            return ApiJson.Error("atlauncher_unavailable",
                $"atlauncher pack index failed: {e.Message}", 502);
        }

        return map(packs);
    }

    /// <summary>The packsnew.json entry as the C++ AtlListModel maps it (safeName is the
    /// normalized pack *image* name, "&lt;safe&gt;.png"; type is "public"/"private").</summary>
    private static AtLauncherPackView PackView(IndexedPack pack) => new(
        pack.Name,
        pack.SafeName,
        pack.Description ?? "",
        pack.Type == PackType.Private ? "private" : "public",
        pack.Versions.Select(version => new AtLauncherPackVersionView(version.Version, version.Minecraft))
            .ToList());
}
