using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Application.Workflows;
using Verso.Scripting;

namespace Verso.UnitTests.Executions;

/// <summary>Shared JavaScript functions (ADR 0051) on the real Jint runner: rules call them, errors say where, and nothing is shared between rules.</summary>
public sealed class SharedFunctionsTests
{
    private static readonly JintScriptRunner Runner = new();

    private const string Library = """
        const BANDS = { SAV: 'Savings', CUR: 'Current' };
        function riskBand(amount) {
          return amount > 10000 ? 'High' : amount > 1000 ? 'Medium' : 'Low';
        }
        function accountLabel(type) {
          return BANDS[type] ?? 'Other';
        }
        function brokenAt4(x) {
          return x.missing.value;
        }
        """;

    private static ScriptOutcome Js(string script, string? library, string data = "{}")
    {
        using var doc = JsonDocument.Parse(data);
        return Runner.Run(script, doc.RootElement.Clone(), library);
    }

    [Theory]
    [InlineData("""{ "amount": 15000, "type": "SAV" }""", "\"High Savings\"")]
    [InlineData("""{ "amount": 50, "type": "XYZ" }""", "\"Low Other\"")]
    public void ARuleCallsTheSharedFunctions(string data, string expected)
    {
        var r = Js("return riskBand(data.amount) + ' ' + accountLabel(data.type);", Library, data);
        Assert.Null(r.Code);
        Assert.Equal(expected, r.Value!.ToJsonString());
    }

    [Fact]
    public void WithoutTheLibrary_AFunctionIsNotDefined()
    {
        var r = Js("return riskBand(5);", null);
        Assert.Equal("transform.script_error", r.Code);
        Assert.Equal("the script stopped with a ReferenceError at line 1.", r.Message);
    }

    [Fact]
    public void AnErrorInsideASharedFunction_NamesItsLineInTheSharedFunctions()
    {
        var r = Js("return brokenAt4({});", Library);
        Assert.Equal("transform.script_error", r.Code);
        Assert.Equal("the script stopped with a TypeError at line 9 of the shared functions.", r.Message);
    }

    [Fact]
    public void ASyntaxErrorInTheSharedFunctions_IsToldApartFromOneInTheRule()
    {
        var library = Js("return 1;", "function ok() { return 1; }\nfunction bad( { }");
        Assert.Equal("transform.script_library_syntax", library.Code);
        Assert.Equal("the shared functions have a syntax error at line 2.", library.Message);

        var rule = Js("return (;", "function ok() { return 1; }");
        Assert.Equal("transform.script_syntax", rule.Code);
    }

    [Fact]
    public void TheLibraryNeverEchoesAValue_InItsErrors()
    {
        var r = Js("return explode(data.iban);", "function explode(v) { throw new Error('IBAN ' + v); }", """{ "iban": "CY17002001280000001200527600" }""");
        Assert.Equal("transform.script_error", r.Code);
        Assert.DoesNotContain("CY17", r.Message, StringComparison.Ordinal);
        Assert.Equal("the script stopped with an Error at line 1 of the shared functions.", r.Message);
    }

    [Fact]
    public void TheLibraryRunsWithinTheRulesTimeLimit()
    {
        var r = Js("return 1;", "while (true) {}");
        Assert.Equal("transform.script_timeout", r.Code);
    }

    [Fact]
    public void TheLibraryCannotReachDotNetOrCompileStrings()
    {
        Assert.Equal("transform.script_error", Js("return 1;", "const t = System;").Code);
        Assert.NotNull(Js("return 1;", "const f = new Function('return 1');").Code);
    }

    [Fact]
    public void ALibraryOverTheLimit_FailsTheRule()
    {
        var r = Js("return 1;", "//" + new string('x', ScriptLimits.MaxLibraryLength));
        Assert.Equal("transform.script_library_too_long", r.Code);
    }

    [Fact]
    public void StateInTheLibrary_IsNotCarriedFromOneRuleToTheNext()
    {
        const string counter = "let calls = 0; function next() { calls++; return calls; }";
        Assert.Equal("1", Js("return next();", counter).Value!.ToJsonString());
        Assert.Equal("1", Js("return next();", counter).Value!.ToJsonString()); // a new engine per rule
    }

    [Fact]
    public void TransformData_PassesTheLibraryToEveryScriptRule()
    {
        using var config = JsonDocument.Parse(new JsonObject
        {
            ["rules"] = new JsonArray(
                new JsonObject { ["target"] = "band", ["operation"] = "script", ["script"] = "return riskBand(data.amount);" },
                new JsonObject { ["target"] = "label", ["operation"] = "script", ["script"] = "return accountLabel(data.type);" }),
        }.ToJsonString());
        using var data = JsonDocument.Parse("""{ "amount": 2000, "type": "CUR" }""");
        var result = DataTransformer.Apply(config.RootElement.Clone(), data.RootElement.Clone(), Runner, library: Library);
        Assert.Empty(result.Issues);
        Assert.Equal("""{"amount":2000,"type":"CUR","band":"Medium","label":"Current"}""", result.Data!.Value.GetRawText());
    }

    [Fact]
    public void Freezer_WritesAndReadsTheRevisionAndText()
    {
        var json = ScriptLibraryFreezer.Write(new FrozenScripts(3, "function a() { return 1; }"));
        var read = ScriptLibraryFreezer.Read(json);
        Assert.Equal(new FrozenScripts(3, "function a() { return 1; }"), read);
        Assert.Null(ScriptLibraryFreezer.Write(null));
        Assert.Null(ScriptLibraryFreezer.Read(null));
    }

    [Theory]
    [InlineData("""{"nodes":[{"id":"t","type":"transform","title":"T","position":{"x":0,"y":0},"config":{"rules":[{"target":"a","operation":"script","script":"return 1;"}]}}],"edges":[]}""", true)]
    [InlineData("""{"nodes":[{"id":"t","type":"transform","title":"T","position":{"x":0,"y":0},"config":{"rules":[{"target":"a","operation":"copy","a":"b"}]}}],"edges":[]}""", false)]
    [InlineData("""{"nodes":[{"id":"t","type":"api-trigger","title":"T","position":{"x":0,"y":0},"config":{"script":"return 1;"}}],"edges":[]}""", false)]
    public void Freezer_FreezesOnlyForAWorkflowWithAJavaScriptRule(string definition, bool expected) =>
        Assert.Equal(expected, ScriptLibraryFreezer.UsesScripts(definition));
}
