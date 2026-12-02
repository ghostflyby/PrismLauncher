// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Account skin endpoints: the AccountPage/SkinManageDialog skin surface —
//   GET    /accounts/{profileId}/skin   -> the profile's current skin {url, variant}
//   PUT    /accounts/{profileId}/skin   -> SkinUpload (multipart {file, model}, sync)
//   DELETE /accounts/{profileId}/skin   -> SkinDelete (DELETE skins/active)
//   PUT    /accounts/{profileId}/cape   -> CapeChange equip (multipart {capeId})
//   DELETE /accounts/{profileId}/cape   -> CapeChange with the empty id: the C++
//                                          CapeChange::getReply turns an empty cape id into
//                                          a bare DELETE of capes/active (cape removal)
// The upload/delete/change requests are single-round-trip Minecraft services calls, so they
// run synchronously: 204 on success, 400 with the request failure reason otherwise. They go
// through the injected AuthEndpointsOptions (defaults byte-identical to the hardcoded
// upstream URL; tests construct options pointed at their stub).
//
// Cape equip by id is the whole upstream capability: neither the Mojang API nor the ported
// CapeChange accepts a cape *file*, so a file-only PUT body is rejected (a file part may
// accompany the id, mirroring the multipart shape, but it cannot be used).

using System.Diagnostics.CodeAnalysis;
using FlintLauncher.Core.Auth;
using FlintLauncher.Core.Skins;
using FlintLauncher.Core.Validation;
using FlintLauncher.ExternalApi.Mojang;
using FlintLauncher.Web.Models;
using FlintLauncher.Web.OpenApi;
using Microsoft.AspNetCore.Mvc;

namespace FlintLauncher.Web.Endpoints;

public static class SkinEndpoints
{
    public static void MapSkins(this RouteGroupBuilder api)
    {
        api.WithTags("Accounts");
        // ------------------------------------------------- accounts/{id}/skin (read)
        api.MapGet("/accounts/{profileId}/skin", (string profileId, [FromServices] AccountList accounts) =>
        {
            if (!TryLookupAccount(accounts, profileId, out var account, out var notFound))
            {
                return notFound;
            }

            // the profile skin data the login flow stored on the account
            // (AccountData::MinecraftProfile::skin)
            var skin = account.AccountData.MinecraftProfile.SkinField;
            return Results.Ok(new AccountSkinView(skin.Url ?? "", skin.Variant ?? ""));
        }).Produces<AccountSkinView>();

        // ------------------------------------------------- accounts/{id}/skin (upload)
        api.MapPut("/accounts/{profileId}/skin", async Task<IResult> (string profileId,
            HttpRequest request, [FromServices] AccountList accounts, [FromServices] AuthEndpointsOptions auth, [FromServices] HttpClient http,
            [FromServices] FlintValidation validation) =>
        {
            if (!TryLookupAccount(accounts, profileId, out var account, out var notFound))
            {
                return notFound;
            }

            var form = await request.ReadFormAsync();
            var skin = new SkinUploadRequest(form.Files.FirstOrDefault(), form["model"].ToString());
            var outcome = validation.Validate(skin);
            if (!outcome.Succeeded)
            {
                return ApiJson.Error(outcome.Failures);
            }

            // the SkinManageDialog's model choice: classic (wide) or slim (Alex); the
            // record's rule matched the value trimmed and case-insensitively, so the only
            // non-choice shapes left here are the empty ones — the classic default
            var model = skin.Model?.Trim().ToLowerInvariant();
            if (model is not ("classic" or "slim"))
            {
                model = "classic";
            }

            using var body = new MemoryStream();
            // the record's file rule guarantees a part with content
            await skin.File!.CopyToAsync(body);
            var upload = SkinUpload.Make(account.AccessToken() ?? "", body.ToArray(), model, auth, http);
            try
            {
                await upload.SendAsync();
            }
            catch (MojangApiException e)
            {
                return ApiJson.Error("skin_upload_failed", e.Message, 400);
            }

            return Results.NoContent();
        }).WithMetadata(new FormUploadMarker("multipart form: skin image file (png) + optional model field (slim/classic)")).Produces(204);

        // ------------------------------------------------- accounts/{id}/skin (delete)
        api.MapDelete("/accounts/{profileId}/skin", async Task<IResult> (string profileId,
            [FromServices] AccountList accounts, [FromServices] AuthEndpointsOptions auth) =>
        {
            if (!TryLookupAccount(accounts, profileId, out var account, out var notFound))
            {
                return notFound;
            }

            try
            {
                await SkinDelete.DeleteAsync(account.AccessToken() ?? "", auth);
            }
            catch (MojangApiException e)
            {
                return ApiJson.Error("skin_delete_failed", e.Message, 400);
            }

            return Results.NoContent();
        }).Produces(204);

        // ------------------------------------------------- accounts/{id}/cape (equip)
        api.MapPut("/accounts/{profileId}/cape", async Task<IResult> (string profileId,
            HttpRequest request, [FromServices] AccountList accounts, [FromServices] AuthEndpointsOptions auth,
            [FromServices] FlintValidation validation) =>
        {
            if (!TryLookupAccount(accounts, profileId, out var account, out var notFound))
            {
                return notFound;
            }

            var form = await request.ReadFormAsync();
            var change = new CapeChangeRequest(form["capeId"].ToString());
            var outcome = validation.Validate(change);
            if (!outcome.Succeeded)
            {
                return ApiJson.Error(outcome.Failures);
            }

            try
            {
                await CapeChange.ChangeAsync(account.AccessToken() ?? "", change.CapeId.Trim(), auth);
            }
            catch (MojangApiException e)
            {
                return ApiJson.Error("cape_change_failed", e.Message, 400);
            }

            return Results.NoContent();
        }).WithMetadata(new FormUploadMarker("form field capeId")).Produces(204);

        // ------------------------------------------------- accounts/{id}/cape (remove)
        // CapeChange's delete semantics: the empty cape id turns the request into a bare
        // DELETE of minecraft/profile/capes/active
        api.MapDelete("/accounts/{profileId}/cape", async Task<IResult> (string profileId,
            [FromServices] AccountList accounts, [FromServices] AuthEndpointsOptions auth) =>
        {
            if (!TryLookupAccount(accounts, profileId, out var account, out var notFound))
            {
                return notFound;
            }

            try
            {
                await CapeChange.ChangeAsync(account.AccessToken() ?? "", "", auth);
            }
            catch (MojangApiException e)
            {
                return ApiJson.Error("cape_change_failed", e.Message, 400);
            }

            return Results.NoContent();
        }).Produces(204);
    }

    /// <summary>The account for a profile id, or the uniform 404 through
    /// <paramref name="notFound"/> (AccountList lookups are index-based).</summary>
    private static bool TryLookupAccount(AccountList accounts, string profileId,
        [NotNullWhen(true)] out MinecraftAccount? account, [NotNullWhen(false)] out IResult? notFound)
    {
        var index = accounts.FindAccountByProfileId(profileId);
        if (index == -1)
        {
            account = null;
            notFound = ApiJson.NotFound("account_not_found",
                $"no account with profile id '{profileId}'");
            return false;
        }

        account = accounts[index];
        notFound = null;
        return true;
    }
}
