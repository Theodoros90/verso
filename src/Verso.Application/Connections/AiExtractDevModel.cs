namespace Verso.Application.Connections;

/// <summary>
/// Development only (ADR 0027 addendum 1): a model server on the developer's own machine, such as Ollama at <c>http://localhost:11434/v1</c>, that the Extract
/// fields step uses INSTEAD of the step's API connection. Set with <c>AiExtract:DevModelUrl</c> in the Worker's configuration. Only an http(s) address on
/// localhost, 127.0.0.1 or ::1 is accepted, and the Worker refuses to start when it is set outside the Development environment. Every other API call keeps the
/// rules of ADR 0017 (https only, loopback refused); this exists because a developer's model server is normally plain http on loopback.
/// </summary>
public sealed class AiExtractDevModel
{
    public const string Section = "AiExtract";
    public const string Key = "DevModelUrl";

    private AiExtractDevModel(Uri baseUrl) => BaseUrl = baseUrl;

    /// <summary>The server's OpenAI-compatible root, without a trailing slash (the step posts to it + <c>/chat/completions</c>).</summary>
    public Uri BaseUrl { get; }

    /// <summary>
    /// The setting read and checked. Null (and no problem) when it is empty. A problem when the address is not an http(s) loopback address, or when the
    /// environment is not Development: the caller must refuse to start rather than ignore it.
    /// </summary>
    public static (AiExtractDevModel? Model, string? Problem) Create(string? url, bool isDevelopment)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return (null, null);
        }

        if (!isDevelopment)
        {
            return (null, $"{Section}:{Key} is set, but it is only allowed in the Development environment. Remove it.");
        }

        if (!Uri.TryCreate(url.Trim().TrimEnd('/'), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !uri.IsLoopback || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0
            || !(string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) || uri.Host is "127.0.0.1" or "[::1]"))
        {
            return (null, $"{Section}:{Key} must be an http(s) address on localhost, 127.0.0.1 or [::1], such as http://localhost:11434/v1.");
        }

        return (new AiExtractDevModel(uri), null);
    }

    public override string ToString() => BaseUrl.ToString();
}
