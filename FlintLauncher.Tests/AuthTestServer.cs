// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors

using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace FlintLauncher.Tests;

public sealed class AuthStubServer : IWebHostStub<AuthStubServer>
{
    private const string LoginHost = "login.microsoftonline.com";
    private const string XboxUserHost = "user.auth.xboxlive.com";
    private const string XstsHost = "xsts.auth.xboxlive.com";
    private const string MinecraftServicesHost = "api.minecraftservices.com";
    private const string TexturesHost = "textures.minecraft.net";

    public static void MapEndpoints(IEndpointRouteBuilder endpoints, Func<AuthStubServer> current)
    {
        var login = endpoints.MapGroup("/consumers/oauth2/v2.0").RequireHost(LoginHost);
        login.MapPost("/devicecode", (HttpRequest req) => current().DeviceCodeAsync(req));
        login.MapPost("/token", (HttpRequest req) => current().TokenAsync(req));
        login.MapGet("/authorize", (HttpRequest req) => current().NotFoundAsync(req));

        endpoints.MapPost("/user/authenticate", (HttpRequest req) => current().UserAuthenticateAsync(req)).RequireHost(XboxUserHost);
        endpoints.MapPost("/xsts/authorize", (HttpRequest req) => current().XstsAuthorizeAsync(req)).RequireHost(XstsHost);

        var mc = endpoints.MapGroup("").RequireHost(MinecraftServicesHost);
        mc.MapPost("/launcher/login", (HttpRequest req) => current().LauncherLoginAsync(req));
        mc.MapGet("/entitlements/license", (HttpRequest req) => current().EntitlementsAsync(req));
        mc.MapGet("/minecraft/profile", (HttpRequest req) => current().ProfileAsync(req));
        mc.MapPost("/minecraft/profile/skins", (HttpRequest req) => current().UploadSkinAsync(req));
        mc.MapDelete("/minecraft/profile/skins/active", (HttpRequest req) => current().DeleteActiveSkinAsync(req));
        mc.MapPut("/minecraft/profile/capes/active", (HttpRequest req) => current().EquipCapeAsync(req));
        mc.MapDelete("/minecraft/profile/capes/active", (HttpRequest req) => current().RemoveCapeAsync(req));

        var textures = endpoints.MapGroup("").RequireHost(TexturesHost);
        textures.MapGet("/skin.png", (HttpRequest req) => current().SkinAsync(req));
        textures.MapGet("/cape.png", (HttpRequest req) => current().CapeAsync(req));

        endpoints.MapFallback((HttpRequest req) => current().NotFoundAsync(req));
    }
    private readonly Lock _stateLock = new();

    /// <summary>The official Minecraft-services base URL the stub models.</summary>
    public string BaseUrl => "https://api.minecraftservices.com";

    public List<RecordedRequest> Requests { get; } = [];

    // ---- behaviour knobs ----
    public enum DeviceCodeTokenMode
    {
        PendingThenSuccess,
        AlwaysExpired,
    }

    /// <summary>How many /token calls answer authorization_pending before the success response.</summary>
    public int PendingTokenResponses { get; set; } = 2;

    public DeviceCodeTokenMode TokenMode { get; set; } = DeviceCodeTokenMode.PendingThenSuccess;

    /// <summary>expires_in of the /devicecode answer.</summary>
    public int DeviceCodeExpiresIn { get; set; } = 900;

    /// <summary>After this many /devicecode answers the endpoint replies 500.</summary>
    public int DeviceCodeFailAfter { get; set; } = int.MaxValue;

    /// <summary>xsts/authorize answers 401 with this XErr code instead of a token (null = success).</summary>
    public long? XErr { get; set; }

    /// <summary>HTTP status of GET /minecraft/profile (200, 404, 500, ...).</summary>
    public int ProfileStatus { get; set; } = 200;

    /// <summary>The last recorded request for a method+path, or null.</summary>
    public RecordedRequest? Request(string method, string path)
    {
        lock (_stateLock)
        {
            return Requests.LastOrDefault(r => r.Method == method && r.Path == path);
        }
    }

    public string ProfileJson => $$"""
                                   {
                                       "id": "b50ad385829d3141a2167e7d7539ba7f",
                                       "name": "TestPlayer",
                                       "skins": [
                                           {
                                               "id": "skin-id",
                                               "state": "ACTIVE",
                                               "url": "https://textures.minecraft.net/skin.png",
                                               "variant": "CLASSIC"
                                           }
                                       ],
                                       "capes": [
                                           {
                                               "id": "cape-id",
                                               "state": "ACTIVE",
                                               "url": "https://textures.minecraft.net/cape.png",
                                               "alias": "Migrator"
                                           }
                                       ]
                                   }
                                   """;

    private const string XTokenJson = """
                                      {
                                          "IssueInstant": "2020-12-07T19:52:08.4463796Z",
                                          "NotAfter": "2020-12-21T19:52:08.4463796Z",
                                          "Token": "USER_TOKEN_STUB",
                                          "DisplayClaims": {
                                              "xui": [
                                                  { "uhs": "UHS_STUB" }
                                              ]
                                          }
                                      }
                                      """;

    private const string XstsJson = """
                                    {
                                        "IssueInstant": "2020-12-07T19:52:08.4463796Z",
                                        "NotAfter": "2020-12-21T19:52:08.4463796Z",
                                        "Token": "XSTS_TOKEN_STUB",
                                        "DisplayClaims": {
                                            "xui": [
                                                { "uhs": "UHS_STUB", "xid": "2533274837352155" }
                                            ]
                                        }
                                    }
                                    """;

    private string XstsErrorJson(long xerr) => $$"""
                                                 {
                                                     "Identity": "0",
                                                     "XErr": {{xerr}},
                                                     "Message": "",
                                                     "Redirect": "https://start.ui.xboxlive.com/AddChildToFamily"
                                                 }
                                                 """;

    private const string LauncherLoginJson = """
                                             {
                                                 "expires_in": 86400,
                                                 "username": "d71da8eef9b34d24a1f7d2a4bb2b1b7c",
                                                 "access_token": "MC_ACCESS_TOKEN_STUB",
                                                 "token_type": "Bearer"
                                             }
                                             """;

    private const string EntitlementsJson = """
                                            {
                                                "items": [
                                                    { "name": "game_minecraft" },
                                                    { "name": "product_minecraft" }
                                                ],
                                                "signature": "sig",
                                                "jwt": "jwt"
                                            }
                                            """;

    internal async Task<IResult> DeviceCodeAsync(HttpRequest request)
    {
        await RecordAsync(request);
        var (status, body) = DeviceCodeResponse();
        return Results.Text(body, "application/json", statusCode: status);
    }

    internal async Task<IResult> TokenAsync(HttpRequest request)
    {
        await RecordAsync(request);
        var (status, body) = TokenResponse();
        return Results.Text(body, "application/json", statusCode: status);
    }

    internal Task<IResult> UserAuthenticateAsync(HttpRequest request) => RespondAsync(request, 200, XTokenJson);

    internal async Task<IResult> XstsAuthorizeAsync(HttpRequest request)
    {
        await RecordAsync(request);
        var (status, body) = XErr is { } xerr ? (401, XstsErrorJson(xerr)) : (200, XstsJson);
        return Results.Text(body, "application/json", statusCode: status);
    }

    internal Task<IResult> LauncherLoginAsync(HttpRequest request) => RespondAsync(request, 200, LauncherLoginJson);

    internal Task<IResult> EntitlementsAsync(HttpRequest request) => RespondAsync(request, 200, EntitlementsJson);

    internal Task<IResult> ProfileAsync(HttpRequest request) =>
        RespondAsync(request, ProfileStatus, ProfileStatus == 200 ? ProfileJson : "");

    internal Task<IResult> SkinAsync(HttpRequest request) => RespondAsync(request, 200, "fake-png-bytes-for-testing", "image/png");

    internal Task<IResult> CapeAsync(HttpRequest request) => RespondAsync(request, 200, "fake-cape-bytes", "image/png");

    internal Task<IResult> UploadSkinAsync(HttpRequest request) => RespondAsync(request, 200, "");

    internal Task<IResult> DeleteActiveSkinAsync(HttpRequest request) => RespondAsync(request, 200, "");

    internal Task<IResult> EquipCapeAsync(HttpRequest request) => RespondAsync(request, 200, "");

    internal Task<IResult> RemoveCapeAsync(HttpRequest request) => RespondAsync(request, 200, "");

    internal Task<IResult> NotFoundAsync(HttpRequest request) => RespondAsync(request, 404, "{}");

    private async Task<IResult> RespondAsync(HttpRequest request, int status, string body,
        string contentType = "application/json")
    {
        await RecordAsync(request);
        return Results.Text(body, contentType, statusCode: status);
    }

    private async Task RecordAsync(HttpRequest request)
    {
        var body = await TestHttp.ReadBodyAsync(request);
        var recorded = new RecordedRequest(
            request.Method,
            request.Path.Value ?? "",
            request.QueryString.Value ?? "",
            TestHttp.Headers(request),
            Encoding.UTF8.GetString(body));
        lock (_stateLock)
        {
            Requests.Add(recorded);
        }
    }

    private int _deviceCodeCalls;

    private (int, string) DeviceCodeResponse()
    {
        lock (_stateLock)
        {
            if (++_deviceCodeCalls > DeviceCodeFailAfter)
            {
                return (500, "{}");
            }
        }

        return (200, $$"""
                        {
                            "device_code": "DEV_CODE_STUB",
                            "user_code": "FLINT-CODE",
                            "verification_uri": "https://microsoft.com/link",
                            "expires_in": {{DeviceCodeExpiresIn}},
                            "interval": 1
                        }
                        """);
    }

    private (int, string) TokenResponse()
    {
        lock (_stateLock)
        {
            if (TokenMode == DeviceCodeTokenMode.AlwaysExpired)
            {
                return (200, """
                             {
                                 "error": "expired_token",
                                 "error_description": "Device token has expired."
                             }
                             """);
            }

            if (PendingTokenResponses > 0)
            {
                PendingTokenResponses--;
                return (200, """
                             {
                                 "error": "authorization_pending",
                                 "error_description": "Authorization pending."
                             }
                             """);
            }
        }

        return (200, """
                     {
                         "access_token": "MSA_ACCESS",
                         "refresh_token": "MSA_REFRESH",
                         "token_type": "Bearer",
                         "expires_in": 86400
                     }
                     """);
    }
}

internal static class StubAuthExtensions
{
    /// <summary>Configures the auth and skin stub on the official Microsoft, Xbox, and
    /// Minecraft hosts over <see cref="Microsoft.AspNetCore.TestHost.TestServer"/>.</summary>
    public static AuthStubServer UseAuthStub(this IWebHostBuilder builder)
    {
        var stub = new AuthStubServer();
        builder.UseStubEndpoints(endpoints => AuthStubServer.MapEndpoints(endpoints, () => stub));
        return stub;
    }
}

public sealed record RecordedRequest(
    string Method,
    string Path,
    string Query,
    Dictionary<string, string> Headers,
    string Body);
