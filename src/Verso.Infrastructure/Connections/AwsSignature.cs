using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Verso.Infrastructure.Connections;

/// <summary>AWS Signature Version 4 (ADR 0088), with .NET's own SHA-256 and HMAC. Checked against AWS's published examples in the tests.</summary>
internal static class AwsSignature
{
    /// <summary>Adds X-Amz-Date and Authorization to a request with a body. Signs the content type, the host and the date.</summary>
    internal static void Sign(HttpRequestMessage request, string body, string accessKeyId, string secretKey, string region, string service, DateTimeOffset now)
    {
        var uri = request.RequestUri!;
        var date = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var headers = new List<(string, string)> { ("content-type", request.Content!.Headers.ContentType!.ToString()), ("host", uri.IdnHost), ("x-amz-date", date) };
        // Every service but S3 signs the path as it is sent, encoded once more.
        var path = string.Join('/', uri.AbsolutePath.Split('/').Select(Uri.EscapeDataString));
        request.Headers.TryAddWithoutValidation("X-Amz-Date", date);
        request.Headers.TryAddWithoutValidation("Authorization", Authorization(request.Method.Method, path, "", headers, body, accessKeyId, secretKey, region, service, date));
    }

    /// <summary>
    /// Signs a GET request without a body for S3 (ADR 0099): the host, every <c>x-amz-</c> header, the path as it is sent (encoded once, unlike the other services)
    /// and the query, whose parameters must already be sorted. Adds the hash of the empty body, which S3 requires.
    /// </summary>
    internal static void SignS3Get(HttpRequestMessage request, string accessKeyId, string secretKey, string region, DateTimeOffset now)
    {
        var uri = request.RequestUri!;
        var date = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", Hash(""));
        request.Headers.TryAddWithoutValidation("x-amz-date", date);
        var headers = request.Headers
            .Where(h => h.Key.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase))
            .Select(h => (Name: h.Key.ToLowerInvariant(), Value: string.Join(',', h.Value)))
            .Append((Name: "host", Value: uri.IdnHost))
            .OrderBy(h => h.Name, StringComparer.Ordinal)
            .ToList();
        request.Headers.TryAddWithoutValidation("Authorization", Authorization("GET", uri.AbsolutePath, uri.Query.TrimStart('?'), headers, "", accessKeyId, secretKey, region, "s3", date));
    }

    /// <param name="headers">Lower-case names, sorted by name.</param>
    internal static string Authorization(
        string method, string canonicalPath, string canonicalQuery, IReadOnlyList<(string Name, string Value)> headers, string body,
        string accessKeyId, string secretKey, string region, string service, string date)
    {
        var signed = string.Join(';', headers.Select(h => h.Name));
        var canonical = $"{method}\n{canonicalPath}\n{canonicalQuery}\n{string.Concat(headers.Select(h => $"{h.Name}:{h.Value.Trim()}\n"))}\n{signed}\n{Hash(body)}";
        var day = date[..8];
        var scope = $"{day}/{region}/{service}/aws4_request";
        var key = Encoding.UTF8.GetBytes("AWS4" + secretKey);
        foreach (var part in new[] { day, region, service, "aws4_request" })
        {
            key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));
        }

        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"AWS4-HMAC-SHA256\n{date}\n{scope}\n{Hash(canonical)}")));
        return $"AWS4-HMAC-SHA256 Credential={accessKeyId}/{scope}, SignedHeaders={signed}, Signature={signature}";
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
