using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Executions;
using Verso.Scripting;

namespace Verso.UnitTests.Executions;

/// <summary>The Transform data "Run JavaScript" rule (ADR 0048) on the real Jint runner: values, limits, the sandbox and messages that never echo data.</summary>
public sealed class ScriptRuleTests
{
    private static readonly JintScriptRunner Runner = new();

    private static ScriptOutcome Js(string script, string data = "{}")
    {
        using var doc = JsonDocument.Parse(data);
        return Runner.Run(script, doc.RootElement.Clone());
    }

    private static TransformResult Transform(string rules, string data, IScriptRunner? scripts)
    {
        using var config = JsonDocument.Parse($$"""{ "rules": {{rules}} }""");
        using var doc = JsonDocument.Parse(data);
        return DataTransformer.Apply(config.RootElement.Clone(), doc.RootElement.Clone(), scripts);
    }

    private static string ScriptRule(string target, string script) =>
        new JsonObject { ["target"] = target, ["operation"] = "script", ["script"] = script }.ToJsonString();

    [Theory]
    [InlineData("""{ "amount": 1500 }""", "\"High\"")]
    [InlineData("""{ "amount": 900 }""", "\"Low\"")]
    public void AConditionChoosesTheValue(string data, string expected)
    {
        var r = Js("return data.amount > 1000 ? 'High' : 'Low';", data);
        Assert.False(r.Failed);
        Assert.Equal(expected, r.Value!.ToJsonString());
    }

    [Theory]
    [InlineData("return 12.5;", "12.5")]
    [InlineData("return true;", "true")]
    [InlineData("return null;", "null")]
    [InlineData("return [1, 'a'];", """[1,"a"]""")]
    [InlineData("return { band: 'A', items: data.items.length };", """{"band":"A","items":2}""")]
    [InlineData("return data.items.map(i => i.qty * i.price).reduce((a, b) => a + b, 0);", "23")]
    [InlineData("const t = { SAV: 'Savings', CUR: 'Current' };\nreturn t[data.type] ?? 'Other';", "\"Savings\"")]
    public void AnyJsonValueCanBeReturned(string script, string expected)
    {
        var r = Js(script, """{ "type": "SAV", "items": [ { "qty": 2, "price": 4 }, { "qty": 3, "price": 5 } ] }""");
        Assert.Null(r.Code);
        Assert.Equal(expected, r.Value?.ToJsonString() ?? "null"); // JSON null is written as null
    }

    [Fact]
    public void ARuleSeesWhatTheRulesAboveItWrote_AndOnlyTheTargetChanges()
    {
        var r = Transform(
            $"""[ {ScriptRule("band", "data.amount = 0; return data.amount2 > 100 ? 'big' : 'small';")}, {ScriptRule("label", "return data.band.toUpperCase() + ' ' + data.amount;")} ]""",
            """{ "amount": 5, "amount2": 500 }""",
            Runner);
        Assert.Empty(r.Issues);
        Assert.Equal("""{"amount":5,"amount2":500,"band":"big","label":"BIG 5"}""", r.Data!.Value.GetRawText()); // the script's own change to data.amount is not kept
    }

    [Fact]
    public void WithoutARunner_TheRuleFails_AsInTheApi()
    {
        var issue = Assert.Single(Transform($"[{ScriptRule("x", "return 1;")}]", "{}", null).Issues);
        Assert.Equal("transform.script_unavailable", issue.Code);
        Assert.Equal("rules[0]", issue.Field);
    }

    [Fact]
    public void AFailingScript_FailsTheStep_WithTheRuleNumber()
    {
        var issue = Assert.Single(Transform($"[{ScriptRule("a", "return 1;")}, {ScriptRule("b", "return data.missing.x;")}]", "{}", Runner).Issues);
        Assert.Equal("transform.script_error", issue.Code);
        Assert.Equal("Rule 2: the script stopped with a TypeError at line 1. (Run JavaScript)", issue.Message);
    }

    [Theory]
    [InlineData("", "transform.script_empty")]
    [InlineData("   ", "transform.script_empty")]
    [InlineData("data.x = 1;", "transform.script_no_value")]
    [InlineData("return undefined;", "transform.script_no_value")]
    [InlineData("return () => 1;", "transform.script_no_value")]
    [InlineData("return 'x'.repeat(300000);", "transform.script_result_too_large")]
    [InlineData("return (", "transform.script_syntax")]
    [InlineData("return eval('1 + 1');", "transform.script_error")]
    [InlineData("return new Function('return 1')();", "transform.script_error")]
    [InlineData("undeclared = 1; return 1;", "transform.script_error")] // strict mode
    [InlineData("function f(n) { return f(n + 1); } return f(0);", "transform.script_recursion")]
    public void ScriptsThatGiveNoUsableValue_Fail(string script, string code) =>
        Assert.Equal(code, Js(script).Code);

    [Fact]
    public void AScriptLongerThanTheLimit_Fails() =>
        Assert.Equal("transform.script_too_long", Js("return 1;" + new string(' ', ScriptLimits.MaxLength)).Code);

    [Fact]
    public void AnEndlessLoop_StopsAtTheTimeLimit()
    {
        var watch = Stopwatch.StartNew();
        Assert.Equal("transform.script_timeout", Js("while (true) {}").Code);
        Assert.True(watch.Elapsed < ScriptLimits.Timeout + TimeSpan.FromSeconds(3), $"took {watch.Elapsed}");
    }

    [Fact]
    public void ACodeEscapingTheFunction_IsStillLimited() =>
        Assert.Equal("transform.script_timeout", Js("return 1; }; while (true) {} {").Code);

    [Fact]
    public void AllocatingTooMuch_Fails()
    {
        var code = Js("const a = []; while (true) { a.push('x'.repeat(10000) + a.length); }").Code;
        Assert.Equal("transform.script_memory", code);
    }

    [Theory]
    [InlineData("System")]
    [InlineData("importNamespace")]
    [InlineData("require")]
    [InlineData("fetch")]
    [InlineData("XMLHttpRequest")]
    [InlineData("setTimeout")]
    [InlineData("process")]
    [InlineData("module")]
    public void TheSandbox_HasNoHostObjects(string name) =>
        Assert.Equal("\"undefined\"", Js($"return typeof {name};").Value!.ToJsonString());

    [Fact]
    public void LineNumbers_AreTheAuthors()
    {
        var r = Js("const a = 1;\nconst b = 2;\nreturn data.nothing.here;");
        Assert.Equal("the script stopped with a TypeError at line 3.", r.Message);
    }

    [Fact]
    public void Messages_NeverEchoDataOrTheScriptsOwnText()
    {
        const string secret = "CY17002001280000001200527600";
        var thrown = Js("throw new Error('IBAN ' + data.iban);", $$"""{ "iban": "{{secret}}" }""");
        Assert.Equal("transform.script_error", thrown.Code);
        Assert.Equal("the script stopped with an Error at line 1.", thrown.Message);

        var raw = Js("throw data.iban;", $$"""{ "iban": "{{secret}}" }""");
        Assert.Equal("the script threw an error at line 1.", raw.Message);

        var syntax = Js($"return '{secret}' +;");
        Assert.DoesNotContain(secret, syntax.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EachRunGetsAFreshEngine()
    {
        Assert.Equal("1", Js("globalThis.counter = (globalThis.counter ?? 0) + 1; return globalThis.counter;").Value!.ToJsonString());
        Assert.Equal("1", Js("globalThis.counter = (globalThis.counter ?? 0) + 1; return globalThis.counter;").Value!.ToJsonString());
    }

    [Theory]
    [InlineData("", "Enter the JavaScript: the body of a function of data that returns the value to write, such as return data.amount > 1000 ? 'High' : 'Low';")]
    [InlineData("return 1;", null)]
    public void Incomplete_NeedsAScript(string script, string? expected) =>
        Assert.Equal(expected, DataTransformer.Incomplete("script", "t.x", "", "", "", script));

    [Fact]
    public void Incomplete_RefusesAScriptOverTheLimit() =>
        Assert.Equal($"The script is longer than {ScriptLimits.MaxLength} characters.", DataTransformer.Incomplete("script", "t.x", "", "", "", new string('x', ScriptLimits.MaxLength + 1)));
}
