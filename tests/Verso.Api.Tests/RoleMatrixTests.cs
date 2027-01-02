using System.Net;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Verso.Api.Tests;

/// <summary>
/// Plan §7 / M9: the endpoint × role matrix, checked by calling every endpoint as every development user.
/// The expectations are written out here, independently of the policy table in the API, so a wrong policy can't
/// agree with itself. Calls use unknown ids and empty bodies: an allowed call answers 400/404/409 (never 401/403)
/// and changes nothing; a denied one is 403 (signed in) or 401 (anonymous).
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class RoleMatrixTests(MigratedDatabaseFixture fixture)
{
    // V viewer · O operator · T template author · W workflow author · A auditor · X admin · N signed in, no Verso role
    private const string Anyone = "anonymous";
    private const string SignedIn = "VOTWAXN";
    private const string AnyRole = "VOTWAX";

    private static readonly Dictionary<char, string> Users = new()
    {
        ['V'] = "dev.viewer", ['O'] = "dev.operator", ['T'] = "dev.template-author", ['W'] = "dev.workflow-author",
        ['A'] = "dev.auditor", ['X'] = "dev.admin", ['N'] = "dev.no-access",
    };

    private static readonly string Id = Guid.NewGuid().ToString();

    /// <summary>(method, route pattern as registered, a concrete URL, who may call it).</summary>
    public static readonly TheoryData<string, string, string, string> Matrix = new()
    {
        { "GET", "/api/health", "/api/health", Anyone },
        { "GET", "/api/auth/config", "/api/auth/config", Anyone },
        { "GET", "/api/v1/me", "/api/v1/me", SignedIn },

        { "GET", "/api/v1/templates/", "/api/v1/templates", AnyRole },
        { "POST", "/api/v1/templates/", "/api/v1/templates", "TX" },
        { "GET", "/api/v1/templates/{id:guid}", $"/api/v1/templates/{Id}", AnyRole },
        { "GET", "/api/v1/templates/{id:guid}/versions", $"/api/v1/templates/{Id}/versions", AnyRole },
        { "GET", "/api/v1/templates/{id:guid}/versions/{versionId:guid}", $"/api/v1/templates/{Id}/versions/{Id}", AnyRole },
        { "GET", "/api/v1/templates/{id:guid}/draft", $"/api/v1/templates/{Id}/draft", AnyRole },
        { "PUT", "/api/v1/templates/{id:guid}/category", $"/api/v1/templates/{Id}/category", "TX" },
        { "PUT", "/api/v1/templates/{id:guid}/format", $"/api/v1/templates/{Id}/format", "TX" },
        { "DELETE", "/api/v1/templates/{id:guid}", $"/api/v1/templates/{Id}", "X" },
        { "POST", "/api/v1/templates/{id:guid}/draft", $"/api/v1/templates/{Id}/draft", "TX" },
        { "PUT", "/api/v1/templates/{id:guid}/draft", $"/api/v1/templates/{Id}/draft", "TX" },
        { "POST", "/api/v1/templates/{id:guid}/draft/publish", $"/api/v1/templates/{Id}/draft/publish", "TX" },
        { "POST", "/api/v1/templates/{id:guid}/draft/preview/html", $"/api/v1/templates/{Id}/draft/preview/html", "TX" },
        { "POST", "/api/v1/templates/{id:guid}/draft/preview/pdf", $"/api/v1/templates/{Id}/draft/preview/pdf", "TX" },
        { "GET", "/api/v1/previews/{previewId:guid}", $"/api/v1/previews/{Id}", "TX" },
        { "GET", "/api/v1/previews/{previewId:guid}/content", $"/api/v1/previews/{Id}/content", "TX" },

        { "GET", "/api/v1/document-categories/", "/api/v1/document-categories", AnyRole },
        { "POST", "/api/v1/document-categories/", "/api/v1/document-categories", "TX" },
        { "PUT", "/api/v1/document-categories/{id:guid}", $"/api/v1/document-categories/{Id}", "TX" },
        { "POST", "/api/v1/document-categories/{id:guid}/deactivate", $"/api/v1/document-categories/{Id}/deactivate", "TX" },
        { "POST", "/api/v1/document-categories/{id:guid}/activate", $"/api/v1/document-categories/{Id}/activate", "TX" },
        { "GET", "/api/v1/format-settings/", "/api/v1/format-settings", AnyRole },
        { "PUT", "/api/v1/format-settings/", "/api/v1/format-settings", "X" },
        { "GET", "/api/v1/format-sets/", "/api/v1/format-sets", AnyRole },
        { "POST", "/api/v1/format-sets/", "/api/v1/format-sets", "X" },
        { "PUT", "/api/v1/format-sets/{key}", "/api/v1/format-sets/no-such-format", "X" },
        { "POST", "/api/v1/format-sets/{key}/default", "/api/v1/format-sets/no-such-format/default", "X" },
        { "POST", "/api/v1/format-sets/{key}/deactivate", "/api/v1/format-sets/no-such-format/deactivate", "X" },
        { "POST", "/api/v1/format-sets/{key}/activate", "/api/v1/format-sets/no-such-format/activate", "X" },
        { "GET", "/api/v1/shared-images/", "/api/v1/shared-images", AnyRole },
        { "GET", "/api/v1/shared-images/{key}", "/api/v1/shared-images/no-such-image", AnyRole },
        { "POST", "/api/v1/shared-images/", "/api/v1/shared-images", "X" },
        { "PUT", "/api/v1/shared-images/{key}", "/api/v1/shared-images/no-such-image", "X" },
        { "POST", "/api/v1/shared-images/{key}/republish", "/api/v1/shared-images/no-such-image/republish", "X" },
        { "GET", "/api/v1/script-library/", "/api/v1/script-library", AnyRole },
        { "PUT", "/api/v1/script-library/", "/api/v1/script-library", "X" },
        { "POST", "/api/v1/script-library/republish", "/api/v1/script-library/republish", "X" },
        { "GET", "/api/v1/database-commands/", "/api/v1/database-commands", AnyRole },
        { "POST", "/api/v1/database-commands/", "/api/v1/database-commands", "X" },
        { "PUT", "/api/v1/database-commands/{key}", "/api/v1/database-commands/no-such-command", "X" },
        { "POST", "/api/v1/database-commands/{key}/deactivate", "/api/v1/database-commands/no-such-command/deactivate", "X" },
        { "POST", "/api/v1/database-commands/{key}/activate", "/api/v1/database-commands/no-such-command/activate", "X" },
        { "POST", "/api/v1/database-commands/{key}/republish", "/api/v1/database-commands/no-such-command/republish", "X" },
        { "GET", "/api/v1/excel-templates/", "/api/v1/excel-templates", AnyRole },
        { "POST", "/api/v1/excel-templates/", "/api/v1/excel-templates", "X" },
        { "PUT", "/api/v1/excel-templates/{key}", "/api/v1/excel-templates/no-such-template", "X" },
        { "GET", "/api/v1/excel-templates/{key}/file", "/api/v1/excel-templates/no-such-template/file", "X" },
        { "POST", "/api/v1/excel-templates/{key}/deactivate", "/api/v1/excel-templates/no-such-template/deactivate", "X" },
        { "POST", "/api/v1/excel-templates/{key}/activate", "/api/v1/excel-templates/no-such-template/activate", "X" },
        { "POST", "/api/v1/excel-templates/{key}/republish", "/api/v1/excel-templates/no-such-template/republish", "X" },
        { "GET", "/api/v1/email-relays/", "/api/v1/email-relays", "X" },
        { "GET", "/api/v1/email-relay-options", "/api/v1/email-relay-options", AnyRole },
        { "POST", "/api/v1/email-relays/", "/api/v1/email-relays", "X" },
        { "PUT", "/api/v1/email-relays/{id:guid}", $"/api/v1/email-relays/{Id}", "X" },
        { "POST", "/api/v1/email-relays/{id:guid}/deactivate", $"/api/v1/email-relays/{Id}/deactivate", "X" },
        { "POST", "/api/v1/email-relays/{id:guid}/activate", $"/api/v1/email-relays/{Id}/activate", "X" },
        { "POST", "/api/v1/email-relays/{id:guid}/tests", $"/api/v1/email-relays/{Id}/tests", "X" },
        { "GET", "/api/v1/email-relays/tests/{testId:guid}", $"/api/v1/email-relays/tests/{Id}", "X" },
        { "GET", "/api/v1/database-connection-options", "/api/v1/database-connection-options", "WX" },
        { "GET", "/api/v1/database-connections/", "/api/v1/database-connections", "X" },
        { "POST", "/api/v1/database-connections/", "/api/v1/database-connections", "X" },
        { "PUT", "/api/v1/database-connections/{id:guid}", $"/api/v1/database-connections/{Id}", "X" },
        { "POST", "/api/v1/database-connections/{id:guid}/deactivate", $"/api/v1/database-connections/{Id}/deactivate", "X" },
        { "POST", "/api/v1/database-connections/{id:guid}/activate", $"/api/v1/database-connections/{Id}/activate", "X" },
        { "POST", "/api/v1/database-connections/{id:guid}/tests", $"/api/v1/database-connections/{Id}/tests", "X" },
        { "GET", "/api/v1/database-connections/tests/{testId:guid}", $"/api/v1/database-connections/tests/{Id}", "X" },
        { "GET", "/api/v1/api-connection-options", "/api/v1/api-connection-options", "WX" },
        { "GET", "/api/v1/webhooks/", "/api/v1/webhooks", "X" },
        { "POST", "/api/v1/webhooks/", "/api/v1/webhooks", "X" },
        { "PUT", "/api/v1/webhooks/{key}", "/api/v1/webhooks/no-such-webhook", "X" },
        { "POST", "/api/v1/webhooks/{key}/deactivate", "/api/v1/webhooks/no-such-webhook/deactivate", "X" },
        { "POST", "/api/v1/webhooks/{key}/activate", "/api/v1/webhooks/no-such-webhook/activate", "X" },
        { "POST", "/api/v1/webhooks/{key}/secret", "/api/v1/webhooks/no-such-webhook/secret", "X" },
        { "POST", "/api/v1/webhooks/{key}/secret/end-previous", "/api/v1/webhooks/no-such-webhook/secret/end-previous", "X" },
        { "POST", "/api/v1/webhooks/{key}/test", "/api/v1/webhooks/no-such-webhook/test", "X" },
        { "GET", "/api/v1/webhooks/{key}/deliveries", "/api/v1/webhooks/no-such-webhook/deliveries", "X" },
        { "POST", "/api/v1/webhooks/{key}/deliveries/{id:guid}/resend", $"/api/v1/webhooks/no-such-webhook/deliveries/{Id}/resend", "X" },
        { "GET", "/api/v1/api-connections/", "/api/v1/api-connections", "X" },
        { "POST", "/api/v1/api-connections/", "/api/v1/api-connections", "X" },
        { "PUT", "/api/v1/api-connections/{id:guid}", $"/api/v1/api-connections/{Id}", "X" },
        { "POST", "/api/v1/api-connections/{id:guid}/deactivate", $"/api/v1/api-connections/{Id}/deactivate", "X" },
        { "POST", "/api/v1/api-connections/{id:guid}/activate", $"/api/v1/api-connections/{Id}/activate", "X" },
        { "POST", "/api/v1/api-connections/{id:guid}/tests", $"/api/v1/api-connections/{Id}/tests", "X" },
        { "GET", "/api/v1/api-connections/tests/{testId:guid}", $"/api/v1/api-connections/tests/{Id}", "X" },
        { "POST", "/api/v1/mapping-suggestions/", "/api/v1/mapping-suggestions", "WX" },
        { "GET", "/api/v1/template-text-options", "/api/v1/template-text-options", "TX" },
        { "POST", "/api/v1/template-text-requests/", "/api/v1/template-text-requests", "TX" },
        { "GET", "/api/v1/template-text-requests/{id:guid}", $"/api/v1/template-text-requests/{Id}", "TX" },
        { "POST", "/api/v1/mapping-targets/sql", "/api/v1/mapping-targets/sql", "WX" },
        { "GET", "/api/v1/mapping-suggestions/{id:guid}", $"/api/v1/mapping-suggestions/{Id}", "WX" },
        { "GET", "/api/v1/assistant/", "/api/v1/assistant", AnyRole },
        { "POST", "/api/v1/assistant/messages", "/api/v1/assistant/messages", AnyRole },
        { "GET", "/api/v1/assistant/messages/{id:guid}", $"/api/v1/assistant/messages/{Id}", AnyRole },
        { "GET", "/api/v1/mailbox-connection-options", "/api/v1/mailbox-connection-options", "WX" },
        { "GET", "/api/v1/mailbox-connections/", "/api/v1/mailbox-connections", "X" },
        { "POST", "/api/v1/mailbox-connections/", "/api/v1/mailbox-connections", "X" },
        { "PUT", "/api/v1/mailbox-connections/{id:guid}", $"/api/v1/mailbox-connections/{Id}", "X" },
        { "POST", "/api/v1/mailbox-connections/{id:guid}/deactivate", $"/api/v1/mailbox-connections/{Id}/deactivate", "X" },
        { "POST", "/api/v1/mailbox-connections/{id:guid}/activate", $"/api/v1/mailbox-connections/{Id}/activate", "X" },
        { "POST", "/api/v1/mailbox-connections/{id:guid}/tests", $"/api/v1/mailbox-connections/{Id}/tests", "X" },
        { "GET", "/api/v1/mailbox-connections/tests/{testId:guid}", $"/api/v1/mailbox-connections/tests/{Id}", "X" },
        { "GET", "/api/v1/sftp-connection-options", "/api/v1/sftp-connection-options", "WX" },
        { "GET", "/api/v1/sftp-connections/", "/api/v1/sftp-connections", "X" },
        { "POST", "/api/v1/sftp-connections/", "/api/v1/sftp-connections", "X" },
        { "PUT", "/api/v1/sftp-connections/{id:guid}", $"/api/v1/sftp-connections/{Id}", "X" },
        { "POST", "/api/v1/sftp-connections/{id:guid}/deactivate", $"/api/v1/sftp-connections/{Id}/deactivate", "X" },
        { "POST", "/api/v1/sftp-connections/{id:guid}/activate", $"/api/v1/sftp-connections/{Id}/activate", "X" },
        { "POST", "/api/v1/sftp-connections/{id:guid}/tests", $"/api/v1/sftp-connections/{Id}/tests", "X" },
        { "GET", "/api/v1/sftp-connections/tests/{testId:guid}", $"/api/v1/sftp-connections/tests/{Id}", "X" },
        { "GET", "/api/v1/ftps-connection-options", "/api/v1/ftps-connection-options", "WX" },
        { "GET", "/api/v1/ftps-connections/", "/api/v1/ftps-connections", "X" },
        { "POST", "/api/v1/ftps-connections/", "/api/v1/ftps-connections", "X" },
        { "PUT", "/api/v1/ftps-connections/{id:guid}", $"/api/v1/ftps-connections/{Id}", "X" },
        { "POST", "/api/v1/ftps-connections/{id:guid}/deactivate", $"/api/v1/ftps-connections/{Id}/deactivate", "X" },
        { "POST", "/api/v1/ftps-connections/{id:guid}/activate", $"/api/v1/ftps-connections/{Id}/activate", "X" },
        { "POST", "/api/v1/ftps-connections/{id:guid}/tests", $"/api/v1/ftps-connections/{Id}/tests", "X" },
        { "GET", "/api/v1/ftps-connections/tests/{testId:guid}", $"/api/v1/ftps-connections/tests/{Id}", "X" },
        { "GET", "/api/v1/sharepoint-connection-options", "/api/v1/sharepoint-connection-options", "WX" },
        { "GET", "/api/v1/sharepoint-connections/", "/api/v1/sharepoint-connections", "X" },
        { "POST", "/api/v1/sharepoint-connections/", "/api/v1/sharepoint-connections", "X" },
        { "PUT", "/api/v1/sharepoint-connections/{id:guid}", $"/api/v1/sharepoint-connections/{Id}", "X" },
        { "POST", "/api/v1/sharepoint-connections/{id:guid}/deactivate", $"/api/v1/sharepoint-connections/{Id}/deactivate", "X" },
        { "POST", "/api/v1/sharepoint-connections/{id:guid}/activate", $"/api/v1/sharepoint-connections/{Id}/activate", "X" },
        { "POST", "/api/v1/sharepoint-connections/{id:guid}/tests", $"/api/v1/sharepoint-connections/{Id}/tests", "X" },
        { "GET", "/api/v1/sharepoint-connections/tests/{testId:guid}", $"/api/v1/sharepoint-connections/tests/{Id}", "X" },
        { "GET", "/api/v1/azure-blob-connection-options", "/api/v1/azure-blob-connection-options", "WX" },
        { "GET", "/api/v1/azure-blob-connections/", "/api/v1/azure-blob-connections", "X" },
        { "POST", "/api/v1/azure-blob-connections/", "/api/v1/azure-blob-connections", "X" },
        { "PUT", "/api/v1/azure-blob-connections/{id:guid}", $"/api/v1/azure-blob-connections/{Id}", "X" },
        { "POST", "/api/v1/azure-blob-connections/{id:guid}/deactivate", $"/api/v1/azure-blob-connections/{Id}/deactivate", "X" },
        { "POST", "/api/v1/azure-blob-connections/{id:guid}/activate", $"/api/v1/azure-blob-connections/{Id}/activate", "X" },
        { "POST", "/api/v1/azure-blob-connections/{id:guid}/tests", $"/api/v1/azure-blob-connections/{Id}/tests", "X" },
        { "GET", "/api/v1/azure-blob-connections/tests/{testId:guid}", $"/api/v1/azure-blob-connections/tests/{Id}", "X" },
        { "GET", "/api/v1/s3-connection-options", "/api/v1/s3-connection-options", "WX" },
        { "GET", "/api/v1/s3-connections/", "/api/v1/s3-connections", "X" },
        { "POST", "/api/v1/s3-connections/", "/api/v1/s3-connections", "X" },
        { "PUT", "/api/v1/s3-connections/{id:guid}", $"/api/v1/s3-connections/{Id}", "X" },
        { "POST", "/api/v1/s3-connections/{id:guid}/deactivate", $"/api/v1/s3-connections/{Id}/deactivate", "X" },
        { "POST", "/api/v1/s3-connections/{id:guid}/activate", $"/api/v1/s3-connections/{Id}/activate", "X" },
        { "POST", "/api/v1/s3-connections/{id:guid}/tests", $"/api/v1/s3-connections/{Id}/tests", "X" },
        { "GET", "/api/v1/s3-connections/tests/{testId:guid}", $"/api/v1/s3-connections/tests/{Id}", "X" },
        { "GET", "/api/v1/ai-connection-options", "/api/v1/ai-connection-options", "WX" },
        { "GET", "/api/v1/ai-connections/", "/api/v1/ai-connections", "X" },
        { "POST", "/api/v1/ai-connections/", "/api/v1/ai-connections", "X" },
        { "PUT", "/api/v1/ai-connections/{id:guid}", $"/api/v1/ai-connections/{Id}", "X" },
        { "POST", "/api/v1/ai-connections/{id:guid}/deactivate", $"/api/v1/ai-connections/{Id}/deactivate", "X" },
        { "POST", "/api/v1/ai-connections/{id:guid}/activate", $"/api/v1/ai-connections/{Id}/activate", "X" },
        { "POST", "/api/v1/ai-connections/{id:guid}/tests", $"/api/v1/ai-connections/{Id}/tests", "X" },
        { "GET", "/api/v1/ai-connections/tests/{testId:guid}", $"/api/v1/ai-connections/tests/{Id}", "X" },
        { "GET", "/api/v1/printer-connection-options", "/api/v1/printer-connection-options", "WX" },
        { "GET", "/api/v1/printer-connections/", "/api/v1/printer-connections", "X" },
        { "POST", "/api/v1/printer-connections/", "/api/v1/printer-connections", "X" },
        { "PUT", "/api/v1/printer-connections/{id:guid}", $"/api/v1/printer-connections/{Id}", "X" },
        { "POST", "/api/v1/printer-connections/{id:guid}/deactivate", $"/api/v1/printer-connections/{Id}/deactivate", "X" },
        { "POST", "/api/v1/printer-connections/{id:guid}/activate", $"/api/v1/printer-connections/{Id}/activate", "X" },
        { "POST", "/api/v1/printer-connections/{id:guid}/tests", $"/api/v1/printer-connections/{Id}/tests", "X" },
        { "GET", "/api/v1/printer-connections/tests/{testId:guid}", $"/api/v1/printer-connections/tests/{Id}", "X" },
        { "GET", "/api/v1/signature-connection-options", "/api/v1/signature-connection-options", "WX" },
        { "GET", "/api/v1/signature-connections/", "/api/v1/signature-connections", "X" },
        { "POST", "/api/v1/signature-connections/", "/api/v1/signature-connections", "X" },
        { "PUT", "/api/v1/signature-connections/{id:guid}", $"/api/v1/signature-connections/{Id}", "X" },
        { "POST", "/api/v1/signature-connections/{id:guid}/deactivate", $"/api/v1/signature-connections/{Id}/deactivate", "X" },
        { "POST", "/api/v1/signature-connections/{id:guid}/activate", $"/api/v1/signature-connections/{Id}/activate", "X" },
        { "POST", "/api/v1/signature-connections/{id:guid}/tests", $"/api/v1/signature-connections/{Id}/tests", "X" },
        { "GET", "/api/v1/signature-connections/tests/{testId:guid}", $"/api/v1/signature-connections/tests/{Id}", "X" },
        { "GET", "/api/v1/sms-connection-options", "/api/v1/sms-connection-options", "WX" },
        { "GET", "/api/v1/sms-connections/", "/api/v1/sms-connections", "X" },
        { "POST", "/api/v1/sms-connections/", "/api/v1/sms-connections", "X" },
        { "PUT", "/api/v1/sms-connections/{id:guid}", $"/api/v1/sms-connections/{Id}", "X" },
        { "POST", "/api/v1/sms-connections/{id:guid}/deactivate", $"/api/v1/sms-connections/{Id}/deactivate", "X" },
        { "POST", "/api/v1/sms-connections/{id:guid}/activate", $"/api/v1/sms-connections/{Id}/activate", "X" },
        { "POST", "/api/v1/sms-connections/{id:guid}/tests", $"/api/v1/sms-connections/{Id}/tests", "X" },
        { "GET", "/api/v1/sms-connections/tests/{testId:guid}", $"/api/v1/sms-connections/tests/{Id}", "X" },

        { "GET", "/api/v1/node-types", "/api/v1/node-types", AnyRole },
        { "GET", "/api/v1/workflows/", "/api/v1/workflows", AnyRole },
        { "POST", "/api/v1/workflows/", "/api/v1/workflows", "WX" },
        { "GET", "/api/v1/workflows/{id:guid}", $"/api/v1/workflows/{Id}", AnyRole },
        { "GET", "/api/v1/workflows/{id:guid}/versions", $"/api/v1/workflows/{Id}/versions", AnyRole },
        { "GET", "/api/v1/workflows/{id:guid}/versions/{versionId:guid}", $"/api/v1/workflows/{Id}/versions/{Id}", AnyRole },
        { "GET", "/api/v1/workflows/{id:guid}/draft", $"/api/v1/workflows/{Id}/draft", AnyRole },
        { "POST", "/api/v1/workflows/{id:guid}/draft", $"/api/v1/workflows/{Id}/draft", "WX" },
        { "PUT", "/api/v1/workflows/{id:guid}/draft", $"/api/v1/workflows/{Id}/draft", "WX" },
        { "POST", "/api/v1/workflows/{id:guid}/draft/validate", $"/api/v1/workflows/{Id}/draft/validate", "WX" },
        { "POST", "/api/v1/workflows/{id:guid}/draft/publish", $"/api/v1/workflows/{Id}/draft/publish", "WX" },
        { "POST", "/api/v1/workflows/{id:guid}/test-runs", $"/api/v1/workflows/{Id}/test-runs", "WX" },

        { "POST", "/api/v1/workflows/{id:guid}/duplicate", $"/api/v1/workflows/{Id}/duplicate", "WX" },
        { "POST", "/api/v1/workflows/{id:guid}/activate", $"/api/v1/workflows/{Id}/activate", "WX" },
        { "POST", "/api/v1/workflows/{id:guid}/deactivate", $"/api/v1/workflows/{Id}/deactivate", "WX" },
        { "DELETE", "/api/v1/workflows/{id:guid}", $"/api/v1/workflows/{Id}", "X" },
        { "PUT", "/api/v1/workflows/{id:guid}/format", $"/api/v1/workflows/{Id}/format", "WX" },

        { "POST", "/api/v1/workflows/{key}/executions", "/api/v1/workflows/no-such-workflow/executions", "OX" },
        { "POST", "/api/v1/workflows/{key}/uploads", "/api/v1/workflows/no-such-workflow/uploads", "OX" },
        { "GET", "/api/v1/workflows/{key}/upload-settings", "/api/v1/workflows/no-such-workflow/upload-settings", "OX" },
        { "POST", "/api/v1/workflows/{key}/form-files", "/api/v1/workflows/no-such-workflow/form-files?field=f", "OX" },
        // Customer forms (ADR 0071): no sign-in; switched off in tests, so every caller gets the same 404.
        { "GET", "/api/v1/public/forms/{token}", "/api/v1/public/forms/no-such-link", Anyone },
        { "POST", "/api/v1/public/forms/{token}", "/api/v1/public/forms/no-such-link", Anyone },
        { "POST", "/api/v1/events", "/api/v1/events", "OX" },
        { "GET", "/api/v1/executions/", "/api/v1/executions", AnyRole },
        { "GET", "/api/v1/executions/{id:guid}", $"/api/v1/executions/{Id}", AnyRole },
        { "GET", "/api/v1/executions/{id:guid}/events", $"/api/v1/executions/{Id}/events", AnyRole },
        { "GET", "/api/v1/executions/{id:guid}/document", $"/api/v1/executions/{Id}/document", "OX" }, // and only the run's own submitter, checked in the service (ADR 0086)
        { "GET", "/api/v1/executions/{id:guid}/input", $"/api/v1/executions/{Id}/input", "AX" },
        { "POST", "/api/v1/executions/{id:guid}/retry", $"/api/v1/executions/{Id}/retry", "OX" },
        { "POST", "/api/v1/executions/{id:guid}/approvals/{nodeId}", $"/api/v1/executions/{Id}/approvals/approve", AnyRole }, // the step's approver role is checked in the service
        { "POST", "/api/v1/executions/{id:guid}/reviews/{nodeId}", $"/api/v1/executions/{Id}/reviews/review", AnyRole }, // the step's reviewer role is checked in the service (ADR 0029)
        { "GET", "/api/v1/executions/{id:guid}/reviews/{nodeId}/document", $"/api/v1/executions/{Id}/reviews/review/document", AnyRole }, // likewise

        { "GET", "/api/v1/documents/", "/api/v1/documents", AnyRole },
        { "GET", "/api/v1/documents/{id:guid}", $"/api/v1/documents/{Id}", AnyRole },
        { "GET", "/api/v1/documents/{id:guid}/content", $"/api/v1/documents/{Id}/content", AnyRole },

        { "POST", "/api/v1/configuration/export", "/api/v1/configuration/export", AnyRole },
        { "POST", "/api/v1/configuration/import", "/api/v1/configuration/import", "X" },

        { "GET", "/api/v1/audit/", "/api/v1/audit", "AX" },
        { "GET", "/api/v1/audit/actions", "/api/v1/audit/actions", "AX" },

        { "GET", "/api/v1/folder-locations", "/api/v1/folder-locations", AnyRole },
        { "POST", "/api/v1/folder-access-tests", "/api/v1/folder-access-tests", "WX" },
        { "GET", "/api/v1/folder-access-tests/{id:guid}", $"/api/v1/folder-access-tests/{Id}", "WX" },
        { "GET", "/api/v1/workflows/{id:guid}/folder-input", $"/api/v1/workflows/{Id}/folder-input", AnyRole },
        { "POST", "/hubs/executions/negotiate", "/hubs/executions/negotiate?negotiateVersion=1", AnyRole },
    };

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task EveryUser_GetsExactlyTheAccessTheMatrixGrants(string method, string route, string url, string allowed)
    {
        _ = route;
        var failures = new List<string>();
        foreach (var (letter, user) in Users.Select(u => (u.Key, (string?)u.Value)).Append(('-', null)))
        {
            using var client = fixture.Factory.CreateClientAs(user);
            using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(url, UriKind.Relative));
            if (method is "POST" or "PUT")
            {
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            }

            using var response = await client.SendAsync(request);
            var status = (int)response.StatusCode;
            var expected = allowed == Anyone || (user is not null && allowed.Contains(letter, StringComparison.Ordinal))
                ? "allowed"
                : user is null ? "401" : "403";
            var actual = status is 401 or 403 ? status.ToString(System.Globalization.CultureInfo.InvariantCulture) : "allowed";
            if (actual != expected)
            {
                failures.Add($"{user ?? "anonymous"}: expected {expected}, got {status}");
            }
        }

        Assert.True(failures.Count == 0, $"{method} {url}:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void EveryEndpoint_IsInTheMatrix_AndNamesAPolicyOrIsExplicitlyAnonymous()
    {
        var known = Matrix.Select(row => $"{row[0]} {row[1]}").ToHashSet(StringComparer.Ordinal); // xUnit 2: rows are object[]
        var problems = new List<string>();
        foreach (var endpoint in fixture.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var route = endpoint.RoutePattern.RawText ?? "";
            if (route.StartsWith("/openapi", StringComparison.Ordinal) || route == "/hubs/executions")
            {
                // OpenAPI: anonymous, Development/Testing only (checked in ContractTests). Hub connect: same policy as negotiate (below).
                Assert.True(endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null || HasPolicy(endpoint), $"{route} has no explicit access rule.");
                continue;
            }

            // SignalR's negotiate endpoint declares no HTTP method: match it by route.
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods
                ?? [.. known.Where(k => k.EndsWith(" " + route, StringComparison.Ordinal)).Select(k => k.Split(' ')[0]).DefaultIfEmpty("*")];
            foreach (var method in methods)
            {
                if (!known.Contains($"{method} {route}"))
                {
                    problems.Add($"{method} {route} is not in the role matrix (add a row to RoleMatrixTests.Matrix and docs/api.md).");
                }
            }

            if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null && !HasPolicy(endpoint))
            {
                problems.Add($"{route} names no policy (it would fall back to 'any Verso role'); name one explicitly.");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    private static bool HasPolicy(Endpoint endpoint) =>
        endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => !string.IsNullOrEmpty(a.Policy));
}
