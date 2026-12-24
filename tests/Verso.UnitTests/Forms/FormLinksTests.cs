using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Verso.Application.Forms;

namespace Verso.UnitTests.Forms;

/// <summary>Customer form links (ADR 0071): the address, the token's shape, the proof of work and the carried values.</summary>
public sealed class FormLinksTests
{
    [Theory]
    [InlineData("https://forms.bank.example", "https://forms.bank.example/f/T")]
    [InlineData("https://forms.bank.example/", "https://forms.bank.example/f/T")]
    [InlineData("https://bank.example/verso", "https://bank.example/verso/f/T")]
    [InlineData("http://forms.bank.example", null)] // https only
    [InlineData("https://forms.bank.example/?a=1", null)]
    [InlineData("forms.bank.example", null)]
    [InlineData("", null)]
    public void The_link_is_the_https_base_address_and_the_page(string baseUrl, string? expected) => Assert.Equal(expected, FormLinks.Url(baseUrl, "T"));

    [Theory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", true)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", false)] // 42
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+", false)]
    [InlineData(null, false)]
    public void A_token_is_43_base64url_characters(string? token, bool valid) => Assert.Equal(valid, FormLinks.IsToken(token));

    [Fact]
    public void A_nonce_solves_the_challenge_only_with_enough_leading_zero_bits()
    {
        const string challenge = "1766534400.0123456789abcdef.tag";
        var nonce = Enumerable.Range(0, 2_000_000).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .First(n => SHA256.HashData(Encoding.ASCII.GetBytes(challenge + ":" + n))[0] == 0);

        Assert.True(FormLinks.Solves(challenge, nonce, 8));
        Assert.False(FormLinks.Solves(challenge, "", 8));
        Assert.False(FormLinks.Solves(challenge, "a:b", 8));
    }

    [Fact]
    public void Carried_values_are_plain_values_from_the_data_and_issues_never_repeat_a_value()
    {
        using var data = JsonDocument.Parse("""{ "customer": { "id": "C-1", "score": 7, "vip": true, "address": { "city": "secret city" } } }""");
        var (items, problem) = CreateFormLinkStep.ParseCarry("customerId = customer.id\nscore = customer.score\nvip = customer.vip");
        Assert.Null(problem);

        var (values, issues) = CreateFormLinkStep.ResolveCarry(items, data.RootElement);
        Assert.Empty(issues);
        Assert.Equal("""{"customerId":"C-1","score":7,"vip":true}""", values.ToJsonString());

        var (_, bad) = CreateFormLinkStep.ResolveCarry(CreateFormLinkStep.ParseCarry("address = customer.address\nmissing = customer.none").Items, data.RootElement);
        Assert.Equal(["form_link.value_invalid", "form_link.value_missing"], bad.Select(i => i.Code));
        Assert.DoesNotContain(bad, i => i.Message.Contains("secret", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{ "expiresDays": 3 }""", 3)]
    [InlineData("""{ "expiresDays": 99 }""", 30)]
    [InlineData("""{}""", 7)]
    public void The_link_works_for_one_to_thirty_days(string config, int days)
    {
        using var document = JsonDocument.Parse(config);
        Assert.Equal(days, CreateFormLinkStep.ExpiresDays(document.RootElement));
    }
}
