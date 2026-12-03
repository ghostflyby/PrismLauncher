// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the request contract of docs/VALIDATION.md section 5.1 — a request record is read
// by its declaration, so every declaration shape of the section's table gets an
// absent-member and a JSON-null case; and the section 8 gate: every record the endpoints
// bind a request body from resolves to validation metadata.

using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Reflection;
using System.Text.Json;
using FlintLauncher.Web.Models;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Validation;
using Xunit;

namespace FlintLauncher.Tests;

[Collection("LauncherJars")]
public class ApiRequestContractTests
{
    // ------------------------------------------------------- section 8: the metadata gate

    [Fact]
    public async Task Every_Request_Body_Record_The_Endpoints_Bind_Carries_Validation_Metadata()
    {
        await using var host = await FlintApiHost.StartAsync();
        var options = host.Services.GetRequiredService<IOptions<ValidationOptions>>();

        // the served OpenAPI document is the endpoint table's own projection: every JSON
        // request body it references is a record the endpoints bind
        var document = JsonDocument.Parse(
            await (await host.GetAsync("/openapi/v1.json")).Content.ReadAsStringAsync()).RootElement;
        var schemasByName = typeof(VanillaCreateRequest).Assembly.GetTypes()
            .Where(t => IsRecord(t))
            .GroupBy(t => t.Name)
            .ToDictionary(g => g.Key, g => g.First());

        var requestRecords = new SortedSet<Type>(Comparer<Type>.Create((a, b) =>
            string.Compare(a.FullName, b.FullName, StringComparison.Ordinal)));
        foreach (var operation in document.GetProperty("paths").EnumerateObject()
                     .SelectMany(path => path.Value.EnumerateObject()))
        {
            if (operation.Value.ValueKind != JsonValueKind.Object ||
                !operation.Value.TryGetProperty("requestBody", out var body))
            {
                continue;
            }

            if (body.TryGetProperty("content", out var content) &&
                content.TryGetProperty("application/json", out var json) &&
                json.TryGetProperty("schema", out var schema))
            {
                CollectRequestRecords(ResolveSchema(schema, schemasByName), requestRecords);
            }
        }

        Assert.True(requestRecords.Count >= 20,
            $"only {requestRecords.Count} request records were bound by the endpoint scan");
        foreach (var record in requestRecords)
        {
            Assert.True(options.Value.TryGetValidatableTypeInfo(record, out _),
                $"{record.FullName} is bound as a request body but carries no validation metadata");
        }
    }

    [Fact]
    public async Task Every_Rule_Bearing_Record_Of_The_Web_Assembly_Carries_Validation_Metadata()
    {
        await using var host = await FlintApiHost.StartAsync();
        var options = host.Services.GetRequiredService<IOptions<ValidationOptions>>();

        // the route/query parameter records ([AsParameters]) are not request bodies, so the
        // endpoint scan above does not reach them: this holds the line for every record that
        // declares rules — a member rule or a record-level IValidatableObject —, whichever
        // way an endpoint binds it
        var ruleBearing = typeof(VanillaCreateRequest).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract)
            .Where(t => typeof(IValidatableObject).IsAssignableFrom(t) ||
                        t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Any(property =>
                            property.GetCustomAttributes(typeof(ValidationAttribute), true).Length > 0))
            .ToArray();

        Assert.True(ruleBearing.Length >= 30,
            $"only {ruleBearing.Length} rule-bearing records were found in the Web assembly");
        foreach (var record in ruleBearing)
        {
            Assert.True(options.Value.TryGetValidatableTypeInfo(record, out _),
                $"{record.FullName} declares rules but carries no validation metadata");
        }
    }

    /// <summary>Resolves an OpenAPI schema node to its CLR record type (null for the
    /// array-of-elements wrappers whose items carry the record).</summary>
    private static Type? ResolveSchema(JsonElement schema, Dictionary<string, Type> schemasByName)
    {
        if (schema.TryGetProperty("$ref", out var reference))
        {
            // the "#/components/schemas/" prefix of the generated references
            var name = reference.GetString()!.Split('/')[^1];
            return schemasByName.TryGetValue(name, out var type) ? type : null;
        }

        if (schema.TryGetProperty("items", out var items))
        {
            return ResolveSchema(items, schemasByName);
        }

        return null;
    }

    /// <summary>The request-body record of a schema plus the record-typed members and
    /// collection elements below it (the engine rules the whole graph, so nested records
    /// need metadata too).</summary>
    private static void CollectRequestRecords(Type? type, SortedSet<Type> found)
    {
        if (type is null)
        {
            return;
        }

        if (type.IsArray || type.IsGenericType)
        {
            foreach (var argument in type.IsArray
                         ? [type.GetElementType()!]
                         : type.GetGenericArguments())
            {
                CollectRequestRecords(argument, found);
            }

            return;
        }

        // route/query scalars, services, HttpRequest/JsonElement and the like stop here
        if (type.Assembly != typeof(VanillaCreateRequest).Assembly || !IsRecord(type))
        {
            return;
        }

        if (!found.Add(type))
        {
            return;
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            CollectRequestRecords(property.PropertyType, found);
        }
    }

    private static bool IsRecord(Type type) =>
        type.GetProperty("EqualityContract", BindingFlags.NonPublic | BindingFlags.Instance)?
            .PropertyType == typeof(Type);

    // ------------------------------------------ section 5.1: the declaration shapes
    // (the two enum rows with no test here, a required enum member and a nullable enum
    // member, are held by ExportApiEndpointsTests and WireEnumBindingTests respectively)

    [Fact]
    public async Task Shape_Member_Without_Default_Absent_Is_A_Binding_Failure()
    {
        await using var host = await FlintApiHost.StartAsync();

        // an absent member fails at the end of the object, so the failure keys the object's
        // own JSON path (the document root here), not the member's
        var response = await host.PostAsync("/api/v1/instances/vanilla", new { name = "x" });
        await AssertInvalidRequestAsync(response, "$");
    }

    [Fact]
    public async Task Shape_Member_Without_Default_Json_Null_Is_A_Binding_Failure()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/instances/vanilla",
            new { name = "x", mcVersion = (string?)null });
        await AssertInvalidRequestAsync(response, "mcVersion");
    }

    // The required shape of section 5.1 has no subject on the endpoints: a request record
    // is a positional record (the validation engine only roots endpoint-discovered records
    // that are positional — the metadata gate above holds that line), and a positional
    // record cannot declare a required member. The shape is therefore pinned at the
    // request-body read itself: the served serializer options honor required regardless of
    // the two declaration-strict options.
    private sealed record RequiredMemberBody(string? Filler = null)
    {
        public required string Name { get; init; }
    }

    [Fact]
    public async Task Shape_Required_Member_Absent_And_Json_Null_Are_Binding_Failures()
    {
        await using var host = await FlintApiHost.StartAsync();
        var options = host.Services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RequiredMemberBody>("{}", options));
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<RequiredMemberBody>("""{"name":null}""", options));
        // the honored declaration: a present, non-null member binds
        Assert.NotNull(JsonSerializer.Deserialize<RequiredMemberBody>("""{"name":"x"}""", options));
    }

    [Fact]
    public async Task Shape_Member_With_Non_Nullable_Default_Absent_Takes_The_Default()
    {
        await using var host = await FlintApiHost.StartAsync();

        // mode defaults to LaunchMode.Normal: the binding passes and the handler runs (the
        // ghost instance is only unreachable after the contract check, hence a 404, not a
        // 400)
        var response = await host.PostAsync("/api/v1/instances/ghost/launch", new { });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("instance_not_found", ErrorCode(response));
    }

    [Fact]
    public async Task Shape_Member_With_Non_Nullable_Default_Json_Null_Is_A_Binding_Failure()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/instances/ghost/launch",
            new { mode = (string?)null });
        await AssertInvalidRequestAsync(response, "mode");
    }

    [Fact]
    public async Task Shape_Nullable_Member_With_Default_Absent_Takes_The_Default()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/instances/vanilla",
            new { name = "Iconless", mcVersion = "1.20.1" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Shape_Nullable_Member_With_Default_Json_Null_Is_Accepted()
    {
        await using var host = await FlintApiHost.StartAsync();

        var response = await host.PostAsync("/api/v1/instances/vanilla",
            new { name = "Null Icon", mcVersion = "1.20.1", iconKey = (string?)null });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    // ----------------------------------------------------------------------- assertions

    private static async Task AssertInvalidRequestAsync(HttpResponseMessage response, string member)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error");
        Assert.Equal("invalid_request", error.GetProperty("code").GetString());
        Assert.True(error.GetProperty("errors").TryGetProperty(member, out var messages),
            $"'{member}' is missing from the failures: {error.GetProperty("errors").GetRawText()}");
        Assert.NotEmpty(messages.EnumerateArray());
    }

    private static string ErrorCode(HttpResponseMessage response)
    {
        var json = JsonDocument.Parse(response.Content.ReadAsStream()).RootElement;
        var code = json.GetProperty("error").GetProperty("code").GetString();
        Assert.NotNull(code);
        return code;
    }
}
