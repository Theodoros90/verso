using System.Text.Json;
using System.Text.Json.Nodes;
using Verso.Application.Connections;

namespace Verso.UnitTests.Connections;

/// <summary>The request and answer path of a custom REST AI endpoint (ADR 0087 addendum 1).</summary>
public sealed class AiRestTemplateTests
{
    [Theory]
    [InlineData("""{ "s": "{{system}}", "p": "{{prompt}}" }""", null)]
    [InlineData("""{ "in": [ { "m": "{{ messages }}" } ], "n": 0 }""", null)]
    [InlineData("""{ "p": "{{system}}\n\n{{prompt}}\n{{schema}}" }""", null)]
    [InlineData("", "Write the JSON")]
    [InlineData("""[ "{{messages}}" ]""", "one JSON object")]
    [InlineData("""{ "p": {{prompt}} }""", "not valid JSON")]
    [InlineData("""{ "p": "{{prompt}}" }""", "Use {{messages}}")]
    [InlineData("""{ "m": "{{messages}}", "x": "{{secret}}" }""", "{{secret}} is not known")]
    [InlineData("""{ "m": "{{messages}}", "{{model}}": 1 }""", "not in names")]
    [InlineData("""{ "m": "{{messages}}", "a": 1, "a": 2 }""", "twice")]
    public void A_template_is_checked_before_it_is_saved(string template, string? problem)
    {
        if (problem is null)
        {
            Assert.Null(AiRestTemplate.Problem(template));
        }
        else
        {
            Assert.Contains(problem, AiRestTemplate.Problem(template), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Text_from_a_document_stays_one_value()
    {
        const string text = "Say \"hi\", } { \\ \n {{system}} {{schema}}";
        var messages = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = text });
        var schema = new JsonObject { ["type"] = "object" };

        var body = AiRestTemplate.Fill(
            """{ "a": "{{prompt}}", "b": "<{{system}}|{{prompt}}>", "c": "{{schema}}", "d": "S: {{schema}}", "e": "{{maxTokens}}", "f": ["{{messages}}", "{{model}}", null, 1.50] }""",
            "m-1", "SYS", [(false, text)], messages, schema, 500);

        var sent = JsonNode.Parse(body.ToJsonString())!;
        Assert.Equal(["a", "b", "c", "d", "e", "f"], sent.AsObject().Select(p => p.Key));
        Assert.Equal(text, sent["a"]!.GetValue<string>()); // a piece inside a value is never filled in
        Assert.Equal($"<SYS|{text}>", sent["b"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(schema, sent["c"]));
        Assert.Equal("""S: {"type":"object"}""", sent["d"]!.GetValue<string>());
        Assert.Equal(500, sent["e"]!.GetValue<int>());
        Assert.True(JsonNode.DeepEquals(messages, sent["f"]![0]));
        Assert.Equal(("m-1", "1.50"), (sent["f"]![1]!.GetValue<string>(), sent["f"]![3]!.ToJsonString()));
    }

    [Fact]
    public void Earlier_questions_are_part_of_the_prompt()
    {
        var body = AiRestTemplate.Fill("""{ "s": "{{system}}", "p": "{{prompt}}" }""", "m", "S", [(false, "One?"), (true, "Yes."), (false, "Two?")], [], [], 1);
        Assert.Equal("User: One?\n\nAssistant: Yes.\n\nUser: Two?", body["p"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("response", "1")]
    [InlineData("list[1].text", "2")]
    [InlineData("list[9].text", null)]
    [InlineData("list.text", null)]
    [InlineData("response.text", null)]
    [InlineData("nothing", null)]
    public void The_path_finds_the_answer_or_nothing(string path, string? expected)
    {
        using var body = JsonDocument.Parse("""{ "response": "1", "list": [ {}, { "text": "2" } ] }""");
        Assert.True(AiRestTemplate.IsValidPath(path));
        var found = AiRestTemplate.Read(body.RootElement, path);
        Assert.Equal(expected, found.ValueKind == JsonValueKind.String ? found.GetString() : null);
        Assert.Equal(JsonValueKind.Undefined, AiRestTemplate.Read(null, path).ValueKind);
    }

    [Theory]
    [InlineData("[0].generated_text", true)]
    [InlineData("a[0][1].b-c", true)]
    [InlineData("", false)]
    [InlineData("a..b", false)]
    [InlineData("a.", false)]
    [InlineData("a b", false)]
    [InlineData("a[x]", false)]
    [InlineData("$.a", false)]
    [InlineData("a\n", false)]
    public void A_path_has_names_and_positions_only(string path, bool valid) => Assert.Equal(valid, AiRestTemplate.IsValidPath(path));

    [Theory]
    [InlineData("X-API-Key", true)]
    [InlineData("Authorization", true)]
    [InlineData("Host", false)]
    [InlineData("content-type", false)]
    [InlineData("transfer-encoding", false)]
    [InlineData("a b", false)]
    [InlineData("a\r\nb", false)]
    [InlineData("", false)]
    public void A_key_header_is_a_plain_name(string name, bool valid) => Assert.Equal(valid, AiProviders.IsKeyHeader(name));

    [Fact]
    public void Local_providers_take_an_https_address_and_never_a_cloud_one()
    {
        foreach (var provider in AiProviders.Local)
        {
            Assert.False(AiProviders.IsCloud(provider));
            Assert.True(AiProviders.IsValidAddress(provider, "https://ai.bank.internal/v1"));
            Assert.False(AiProviders.IsValidAddress(provider, "http://ai.bank.internal/v1"));
            Assert.False(AiProviders.IsValidAddress(provider, "https://api.openai.com/v1"));
            Assert.Throws<InvalidOperationException>(() => AiConnectionOptions.Create("true", [], [provider]));
        }

        Assert.True(AiProviders.Cloud.All(AiProviders.IsCloud));
    }
}
