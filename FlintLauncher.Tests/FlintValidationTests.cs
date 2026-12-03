// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// Tests: the Core validation face (docs/VALIDATION.md section 4.1) — Validate refuses a
// type without metadata instead of silently passing it, the generated rules run through
// the container registration and report camelCase member paths, OneOf passes on null and
// rules off-set values, the collection rules refuse a null element and a short list, the
// string rules (blankness, URL schemes, the OneOf matching flags and OneOf over a sequence)
// decide as their use declares, ThrowIfFailed hands the failures to
// ValidationFailedException, and AddFlintValidation registers FlintValidation on the
// container.

using System.ComponentModel.DataAnnotations;
using FlintLauncher.Core.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Validation;
using Xunit;

namespace FlintLauncher.Tests;

public class FlintValidationTests : IDisposable
{
    private readonly ServiceProvider _provider;

    public FlintValidationTests()
    {
        var services = new ServiceCollection();
        services.AddFlintValidation();
        // one registration covers one assembly: the probe roots below live here, so this
        // assembly carries its own AddValidation() call next to the Core one
        services.AddValidation();
        _provider = services.BuildServiceProvider();
        Validation = _provider.GetRequiredService<FlintValidation>();
    }

    public void Dispose() => _provider.Dispose();

    private FlintValidation Validation { get; }

    [Fact]
    public void Validate_Throws_For_A_Type_Without_Metadata()
    {
        Assert.Throws<InvalidOperationException>(() => Validation.Validate(new UntypedProbe()));
    }

    [Fact]
    public void Rules_Run_Over_The_Graph_And_Report_CamelCase_Member_Paths()
    {
        var outcome = Validation.Validate(new ProbeRoot(70000, "None", new ProbeChild(9999)));

        Assert.False(outcome.Succeeded);
        Assert.Equal(["child.gibibytes", "port"], outcome.Failures.Select(static f => f.Member).Order());

        var port = Assert.Single(outcome.Failures, static f => f.Member == "port");
        Assert.Contains("must be between 0 and 65535", port.Message);
    }

    [Fact]
    public void A_Value_Graph_That_Passes_Every_Rule_Succeeds_With_No_Failures()
    {
        var outcome = Validation.Validate(new ProbeRoot(8080, "HTTP", new ProbeChild(16)));

        Assert.True(outcome.Succeeded);
        Assert.Empty(outcome.Failures);
    }

    [Fact]
    public void A_Null_Graph_Skips_Member_Rules_And_Succeeds()
    {
        // null carries no members: the probe's range and OneOf rules never see a value
        var outcome = Validation.Validate<ProbeRoot>(null!);

        Assert.True(outcome.Succeeded);
        Assert.Empty(outcome.Failures);
    }

    [Fact]
    public void A_Null_Graph_Still_Hits_A_Type_Level_Attribute()
    {
        // the engine runs type-level attributes even for null (against a throwaway
        // instance), so a class-targeted rule reports where member rules cannot
        var outcome = Validation.Validate<NonNullGraphProbe>(null!);

        Assert.False(outcome.Succeeded);
        var failure = Assert.Single(outcome.Failures);
        Assert.Contains("must be set", failure.Message);

        // a real graph passes the same type-level rule
        Assert.True(Validation.Validate(new NonNullGraphProbe()).Succeeded);
    }

    [Fact]
    public void OneOf_Passes_On_Null_And_Rules_Off_Set_Values()
    {
        Assert.True(Validation.Validate(new ProbeRoot(8080, null, null)).Succeeded);
        Assert.True(Validation.Validate(new ProbeRoot(8080, "SOCKS5", null)).Succeeded);

        var outcome = Validation.Validate(new ProbeRoot(8080, "gopher", null));
        Assert.False(outcome.Succeeded);
        var failure = Assert.Single(outcome.Failures);
        Assert.Equal("proxyType", failure.Member);
        Assert.Contains("must be one of", failure.Message);
    }

    [Fact]
    public void Collection_Rules_Pass_On_Null_And_Refuse_A_Null_Element_And_A_Short_List()
    {
        Assert.True(Validation.Validate(new CollectionProbe(null)).Succeeded);
        Assert.True(Validation.Validate(new CollectionProbe(["a"])).Succeeded);

        // the engine skips a null element itself: only the element rule reports it
        var nullElement = Validation.Validate(new CollectionProbe(["a", null]));
        var nullFailure = Assert.Single(nullElement.Failures);
        Assert.Equal("items", nullFailure.Member);
        Assert.Contains("null element", nullFailure.Message);

        var empty = Validation.Validate(new CollectionProbe([]));
        var shortFailure = Assert.Single(empty.Failures);
        Assert.Equal("items", shortFailure.Member);
        Assert.Contains("at least 1", shortFailure.Message);
    }

    [Fact]
    public void NotBlank_Refuses_Null_Empty_And_Whitespace()
    {
        Assert.Empty(Members(new StringRulesProbe("x", "https://a", null, null, null)));

        foreach (var label in new string?[] { null, "", "   " })
        {
            var outcome = Validation.Validate(new StringRulesProbe(label, "https://a", null, null, null));
            Assert.Equal(["label"], Members(outcome));
            Assert.Contains("must not be blank", outcome.Failures[0].Message);
        }
    }

    [Fact]
    public void AbsoluteUrl_Refuses_Other_Schemes_And_Follows_Trim_And_Empty()
    {
        // a value the consumer parses as it arrives: another scheme and blank fail
        var fetch = Validation.Validate(new StringRulesProbe("x", "ftp://a", null, null, null));
        Assert.Equal(["fetchUrl"], Members(fetch));
        Assert.Contains("absolute http/https URL", fetch.Failures[0].Message);
        Assert.Equal(["fetchUrl"], Members(new StringRulesProbe("x", "not a url", null, null, null)));
        Assert.Equal(["fetchUrl"], Members(new StringRulesProbe("x", "", null, null, null)));

        // a value the consumer trims: blank is unset and surrounding whitespace is ignored
        Assert.Empty(Members(new StringRulesProbe("x", "https://a", "  ", null, null)));
        Assert.Empty(Members(new StringRulesProbe("x", "https://a", " https://a ", null, null)));
        Assert.Equal(["serverUrl"], Members(new StringRulesProbe("x", "https://a", "ftp://a", null, null)));
    }

    [Fact]
    public void OneOf_Matches_Trimmed_And_Case_Insensitively_And_Passes_Empty_As_Unset()
    {
        foreach (var mode in new string?[] { null, "", "  ", "cow", " Move " })
        {
            Assert.True(Validation.Validate(new StringRulesProbe("x", "https://a", null, mode, null)).Succeeded, mode);
        }

        var outcome = Validation.Validate(new StringRulesProbe("x", "https://a", null, "copy", null));
        Assert.Equal(["mode"], Members(outcome));
        Assert.Contains("'cow', 'move'", outcome.Failures[0].Message);
    }

    [Fact]
    public void OneOf_On_A_Sequence_Rules_Every_Element()
    {
        Assert.Empty(Members(new StringRulesProbe("x", "https://a", null, null, ["Release", "beta"])));
        Assert.Empty(Members(new StringRulesProbe("x", "https://a", null, null, [])));

        // the rule reports on the member, under the message its use declares
        var outcome = Validation.Validate(new StringRulesProbe("x", "https://a", null, null, ["Release", "gamma"]));
        Assert.Equal(["channels"], Members(outcome));
        Assert.Equal("Each Channels entry must be one of: 'Release', 'Beta'.", outcome.Failures[0].Message);

        Assert.Equal(["channels"], Members(
            new StringRulesProbe("x", "https://a", null, null, ["Release", null!])));
    }

    private static string[] Members(ValidationOutcome outcome) =>
        [.. outcome.Failures.Select(static failure => failure.Member)];

    private string[] Members<T>(T probe) where T : class => Members(Validation.Validate(probe));

    [Fact]
    public void ThrowIfFailed_Throws_The_Exception_Carrying_The_Failures()
    {
        var outcome = Validation.Validate(new ProbeRoot(70000, "gopher", null));
        var exception = Assert.Throws<ValidationFailedException>(() => outcome.ThrowIfFailed());

        Assert.Equal(outcome.Failures, exception.Failures);
        Assert.Equal(2, exception.Failures.Count);
        Assert.Contains("port:", exception.Message);
        Assert.Contains("proxyType:", exception.Message);

        // a run that passed every rule throws nothing
        Validation.Validate(new ProbeRoot(8080, "HTTP", null)).ThrowIfFailed();
    }

    [Fact]
    public void AddFlintValidation_Registers_FlintValidation_On_The_Container()
    {
        var services = new ServiceCollection();
        services.AddFlintValidation();
        using var provider = services.BuildServiceProvider();

        var validation = provider.GetRequiredService<FlintValidation>();
        // the singleton registration: both resolutions hand the same instance
        Assert.Same(validation, provider.GetRequiredService<FlintValidation>());
    }
}

/// <summary>Validation root probe: a range rule, a OneOf member and a nested root.</summary>
[ValidatableType]
internal sealed record ProbeRoot([property: Range(0, 65535)] int? Port,
    [property: OneOf("None", "HTTP", "SOCKS5")] string? ProxyType, ProbeChild? Child);

/// <summary>Nested probe root: its member path joins the parent's ("child.gibibytes").</summary>
[ValidatableType]
internal sealed record ProbeChild([property: Range(1, 1024)] int? Gibibytes);

/// <summary>Collection rule probe: the element rule and the count rule on one list.</summary>
[ValidatableType]
internal sealed record CollectionProbe(
    [property: NotNullElements][MinElements(1)] IReadOnlyList<string?>? Items);

/// <summary>String rule probe: blankness, a URL the consumer parses as it arrives, a URL it
/// trims with blank as unset, the OneOf matching flags, and OneOf over a sequence.</summary>
[ValidatableType]
internal sealed record StringRulesProbe(
    [property: NotBlank] string? Label,
    [property: AbsoluteUrl("http", "https")] string? FetchUrl,
    [property: AbsoluteUrl("http", "https", Trim = true, AllowEmpty = true)] string? ServerUrl,
    [property: OneOf("cow", "move", IgnoreCase = true, Trim = true, AllowEmpty = true)] string? Mode,
    [property: OneOf("Release", "Beta", IgnoreCase = true, ErrorMessage = "Each {0} entry must be one of: {1}.")]
    IReadOnlyList<string>? Channels);

/// <summary>No [ValidatableType] anywhere above it: Validate must refuse it.</summary>
internal sealed record UntypedProbe;

/// <summary>Type-level rule probe: the class-targeted attribute sees even a null graph
/// (member rules cannot), so null fails here.</summary>
[ValidatableType]
[NonNullGraph]
internal sealed record NonNullGraphProbe;

/// <summary>Class-targeted rule: the validated graph itself must be set.</summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class NonNullGraphAttribute : ValidationAttribute
{
    public NonNullGraphAttribute() : base("The graph of the {0} type must be set.") { }

    public override bool IsValid(object? value) => value is not null;
}
