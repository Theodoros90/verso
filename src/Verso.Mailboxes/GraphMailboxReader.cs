using System.Text.Json;
using Verso.Application.Mailboxes;

namespace Verso.Mailboxes;

/// <summary>
/// Microsoft 365 through the Microsoft Graph REST API with <c>HttpClient</c> (no package), app-only OAuth client credentials (ADR 0024). The token host
/// and the Graph host are fixed in code. The token is used once and never stored. For now it only lists the mailbox's top-level folders.
/// The application should be limited to the mailboxes the flows need (a Graph application access policy): that, not Verso, is the real protection.
/// </summary>
public sealed class GraphMailboxReader(Func<HttpMessageHandler>? handlerFactory = null) : IMailboxReader
{
    internal const string LoginHost = "https://login.microsoftonline.com";
    internal const string GraphHost = "https://graph.microsoft.com";

    public string Provider => MailboxProviders.Microsoft365;

    public async Task<MailboxProbeResult> ProbeAsync(MailboxSettings settings, CancellationToken ct)
    {
        using var http = MailboxHttp.CreateClient(handlerFactory?.Invoke() ?? MailboxHttp.CreateHandler(settings.Timeout), settings.Timeout);
        try
        {
            if (settings.Secret.Length == 0 || !MailboxProviders.IsValidGuid(settings.TenantId) || !MailboxProviders.IsValidGuid(settings.ClientId))
            {
                return MailboxProbeResult.Failure("mailbox.login_failed");
            }

            var token = await RequestTokenAsync(http, settings, ct);
            if (token.Code is not null)
            {
                return MailboxProbeResult.Failure(token.Code);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{GraphHost}/v1.0/users/{Uri.EscapeDataString(settings.Address)}/mailFolders?$top=100&$select=id");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.Value);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                return MailboxProbeResult.Failure(MailboxHttp.CodeForStatus((int)response.StatusCode));
            }

            using var doc = await MailboxHttp.ReadJsonAsync(response, ct);
            if (doc is null || !doc.RootElement.TryGetProperty("value", out var folders) || folders.ValueKind != JsonValueKind.Array)
            {
                return MailboxProbeResult.Failure("mailbox.protocol_error");
            }

            return MailboxProbeResult.Success(folders.GetArrayLength());
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return MailboxProbeResult.Failure(MailboxHttp.CodeForException(ex, ct));
        }
    }

    public async Task<IMailboxSession> OpenAsync(MailboxSettings settings, string folder, CancellationToken ct)
    {
        var http = MailboxHttp.CreateClient(handlerFactory?.Invoke() ?? MailboxHttp.CreateHandler(settings.Timeout), settings.Timeout);
        try
        {
            if (settings.Secret.Length == 0 || !MailboxProviders.IsValidGuid(settings.TenantId) || !MailboxProviders.IsValidGuid(settings.ClientId))
            {
                throw new MailboxException("mailbox.login_failed");
            }

            (string? Value, string? Code) token;
            try
            {
                token = await RequestTokenAsync(http, settings, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                throw new MailboxException(MailboxHttp.CodeForException(ex, ct));
            }

            return token.Code is not null
                ? throw new MailboxException(token.Code)
                : await GraphSession.OpenAsync(http, token.Value!, settings.Address, folder, ct);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    private static async Task<(string? Value, string? Code)> RequestTokenAsync(HttpClient http, MailboxSettings s, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{LoginHost}/{s.TenantId}/oauth2/v2.0/token")
        {
            Content = new FormUrlEncodedContent(
            [
                new("grant_type", "client_credentials"),
                new("client_id", s.ClientId),
                new("client_secret", s.Secret),
                new("scope", $"{GraphHost}/.default"),
            ]),
        };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            // 400 / 401 from the token endpoint: wrong tenant, client id or secret. Nothing of the answer is kept.
            return (null, response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized
                ? "mailbox.login_failed"
                : MailboxHttp.CodeForStatus((int)response.StatusCode));
        }

        using var doc = await MailboxHttp.ReadJsonAsync(response, ct);
        return doc is not null && doc.RootElement.TryGetProperty("access_token", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } token
            ? (token, null)
            : (null, "mailbox.protocol_error");
    }
}
