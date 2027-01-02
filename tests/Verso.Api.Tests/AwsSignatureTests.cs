using System.Text;
using Verso.Infrastructure.Connections;

namespace Verso.Api.Tests;

/// <summary>AWS Signature Version 4 (ADR 0088) against the examples AWS publishes (synthetic keys from its documentation).</summary>
public sealed class AwsSignatureTests
{
    private const string Id = "AKIDEXAMPLE";
    private const string Secret = "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY";
    private const string Date = "20150830T123600Z";

    [Theory]
    [InlineData("GET", "5fa00fa31553b73ebf1942676e86291e8372ff2a2260956d9b8aae1d763fbf31")] // test suite: get-vanilla
    [InlineData("POST", "5da7c1a2acd57cee7505fc6676e4e544621c30862966e37dddb68e92efbe5d6b")] // test suite: post-vanilla
    public void The_test_suite_gives_the_published_signatures(string method, string signature) =>
        Assert.Equal(
            $"AWS4-HMAC-SHA256 Credential={Id}/20150830/us-east-1/service/aws4_request, SignedHeaders=host;x-amz-date, Signature={signature}",
            AwsSignature.Authorization(method, "/", "", [("host", "example.amazonaws.com"), ("x-amz-date", Date)], "", Id, Secret, "us-east-1", "service", Date));

    [Fact]
    public void The_documentation_example_gives_the_published_signature() =>
        Assert.EndsWith(
            "SignedHeaders=content-type;host;x-amz-date, Signature=5d672d79c15b13162d9279b0855cfba6789a8edb4c82c400e06b5924a6f2b5d7",
            AwsSignature.Authorization(
                "GET", "/", "Action=ListUsers&Version=2010-05-08",
                [("content-type", "application/x-www-form-urlencoded; charset=utf-8"), ("host", "iam.amazonaws.com"), ("x-amz-date", Date)], "", Id, Secret, "us-east-1", "iam", Date),
            StringComparison.Ordinal);

    [Fact]
    public void A_request_is_signed_with_its_encoded_path_encoded_once_more()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://bedrock-runtime.eu-central-1.amazonaws.com/model/amazon.nova-pro-v1%3A0/converse")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        AwsSignature.Sign(request, "{}", Id, Secret, "eu-central-1", "bedrock", new DateTimeOffset(2015, 8, 30, 12, 36, 0, TimeSpan.Zero));

        var expected = AwsSignature.Authorization(
            "POST", "/model/amazon.nova-pro-v1%253A0/converse", "",
            [("content-type", "application/json; charset=utf-8"), ("host", "bedrock-runtime.eu-central-1.amazonaws.com"), ("x-amz-date", Date)], "{}", Id, Secret, "eu-central-1", "bedrock", Date);
        Assert.Equal(expected, Assert.Single(request.Headers.GetValues("Authorization")));
        Assert.Equal(Date, Assert.Single(request.Headers.GetValues("X-Amz-Date")));
    }

    [Theory]
    [InlineData("test.txt", "bytes=0-9", "f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41")] // S3's own examples: GET Object, not signed by Verso with a range
    [InlineData("?max-keys=2&prefix=J", null, "34b48302e7b5fa45bde8084f4b7868a86f0a534bc59db6670ed5711ef69dc6f7")] // GET Bucket (List Objects)
    public void The_S3_examples_give_the_published_signatures(string address, string? range, string signature)
    {
        var date = "20130524T000000Z";
        var empty = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        const string id = "AKIAIOSFODNN7EXAMPLE";
        const string secret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
        if (range is not null)
        {
            Assert.EndsWith("Signature=" + signature, AwsSignature.Authorization(
                "GET", "/" + address, "", [("host", "examplebucket.s3.amazonaws.com"), ("range", range), ("x-amz-content-sha256", empty), ("x-amz-date", date)], "", id, secret, "us-east-1", "s3", date), StringComparison.Ordinal);
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://examplebucket.s3.amazonaws.com/" + address);
        AwsSignature.SignS3Get(request, id, secret, "us-east-1", new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero));
        Assert.EndsWith("SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature=" + signature, Assert.Single(request.Headers.GetValues("Authorization")), StringComparison.Ordinal);
    }

    [Fact]
    public void An_S3_path_is_signed_as_it_is_sent_and_every_AWS_header_is_signed()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://loans.s3.eu-central-1.amazonaws.com/a%20b%2B.pdf");
        request.Headers.Add("x-amz-checksum-mode", "ENABLED");
        AwsSignature.SignS3Get(request, Id, Secret, "eu-central-1", new DateTimeOffset(2015, 8, 30, 12, 36, 0, TimeSpan.Zero));

        var expected = AwsSignature.Authorization(
            "GET", "/a%20b%2B.pdf", "",
            [("host", "loans.s3.eu-central-1.amazonaws.com"), ("x-amz-checksum-mode", "ENABLED"), ("x-amz-content-sha256", Assert.Single(request.Headers.GetValues("x-amz-content-sha256"))), ("x-amz-date", Date)],
            "", Id, Secret, "eu-central-1", "s3", Date);
        Assert.Equal(expected, Assert.Single(request.Headers.GetValues("Authorization")));
    }
}
