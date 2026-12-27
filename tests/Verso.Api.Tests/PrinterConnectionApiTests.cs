using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Verso.Application;
using Verso.Application.Mail;
using Verso.Application.Printing;

namespace Verso.Api.Tests;

/// <summary>Printer connections (ADR 0084): administrators only, a write-only encrypted password, audited without values, tested by the Worker (a fake client here).</summary>
[Collection(ApiTestGroup.Name)]
public sealed class PrinterConnectionApiTests(MigratedDatabaseFixture fixture) : IDisposable
{
    private const string Password = "printer-password-not-real-0123";
    private const string Host = "printer.private-office.example";
    private readonly HttpClient _client = fixture.Factory.CreateClient();
    private readonly FakePrinterClient _printer = new();
    private ExecutionTestKit Kit => new(fixture.Factory, _client);

    public void Dispose() => _client.Dispose();

    private static string UniqueKey() => $"prn-{Guid.NewGuid():N}"[..20];

    private static object Body(string key, string? authType = "basic", string? password = Password, bool? allowPrinting = null, string host = Host, string? path = null, string? thumbprint = null) =>
        new { key, name = "Printer " + key, host, path, authType, userName = authType == "basic" ? "svc-print" : null, password, allowPrinting, certificateThumbprint = thumbprint };

    private async Task<JsonElement> CreateAsync(object body)
    {
        using var response = await _client.PostAsJsonAsync("/api/v1/printer-connections", body);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await ExecutionTestKit.ReadAsync(response);
    }

    private async Task<JsonElement> RunTestAsync(Guid id, PrinterConnectionOptions? options = null)
    {
        using var requested = await _client.PostAsync(new Uri($"/api/v1/printer-connections/{id}/tests", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.Accepted, requested.StatusCode);
        var testId = (await ExecutionTestKit.ReadAsync(requested)).GetProperty("id").GetGuid();
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            await new PrinterConnectionTestRunner(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(),
                _printer, options ?? new PrinterConnectionOptions(), TimeProvider.System).RunAsync(testId, CancellationToken.None);
        }

        return await _client.GetFromJsonAsync<JsonElement>($"/api/v1/printer-connections/tests/{testId}");
    }

    [Fact]
    public async Task A_connection_gets_defaults_and_keeps_its_password_encrypted_and_out_of_answers_and_audit()
    {
        var key = UniqueKey();
        var created = await CreateAsync(Body(key));

        Assert.Equal((631, "/ipp/print", true, false), (created.GetProperty("port").GetInt32(), created.GetProperty("path").GetString(), created.GetProperty("hasPassword").GetBoolean(), created.GetProperty("allowPrinting").GetBoolean()));
        Assert.DoesNotContain(Password, created.GetRawText(), StringComparison.Ordinal);
        var stored = await Kit.WithDbAsync(db => db.PrinterConnections.AsNoTracking().SingleAsync(c => c.Key == key));
        Assert.DoesNotContain(Password, stored.PasswordProtected!, StringComparison.Ordinal);
        var audits = await Kit.WithDbAsync(db => db.AuditEntries.AsNoTracking().Where(a => a.Details!.Contains(key)).Select(a => a.Details!).ToListAsync());
        Assert.NotEmpty(audits);
        Assert.All(audits, d => Assert.True(!d.Contains(Password, StringComparison.Ordinal) && !d.Contains(Host, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Without_a_login_no_password_is_kept_and_switching_to_none_removes_it()
    {
        Assert.False((await CreateAsync(Body(UniqueKey(), authType: "none"))).GetProperty("hasPassword").GetBoolean());

        var key = UniqueKey();
        var id = (await CreateAsync(Body(key))).GetProperty("id").GetGuid();
        using var updated = await _client.PutAsJsonAsync($"/api/v1/printer-connections/{id}", Body(key, authType: "none", password: null));
        Assert.False((await ExecutionTestKit.ReadAsync(updated)).GetProperty("hasPassword").GetBoolean());
    }

    [Theory]
    [InlineData("ipp://printer", "/ipp/print", "none", "host")]
    [InlineData("printer.example", "/ipp/../x", "none", "path")]
    [InlineData("printer.example", "/ipp/print", "digest", "authType")]
    public async Task Bad_settings_are_refused_by_field(string host, string path, string authType, string field)
    {
        using var response = await _client.PostAsJsonAsync("/api/v1/printer-connections", Body(UniqueKey(), authType, null, host: host, path: path));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal([field], (await ExecutionTestKit.ReadAsync(response)).GetProperty("errors").EnumerateObject().Select(e => e.Name));
    }

    [Fact]
    public async Task A_key_is_used_once()
    {
        var key = UniqueKey();
        await CreateAsync(Body(key));
        using var again = await _client.PostAsJsonAsync("/api/v1/printer-connections", Body(key));

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task The_printing_switch_is_kept_when_left_out_audited_when_changed_and_listed_without_the_host()
    {
        var key = UniqueKey();
        var id = (await CreateAsync(Body(key))).GetProperty("id").GetGuid();
        using (await _client.PutAsJsonAsync($"/api/v1/printer-connections/{id}", Body(key, password: null, allowPrinting: true))) { }
        using (var kept = await _client.PutAsJsonAsync($"/api/v1/printer-connections/{id}", Body(key, password: null)))
        {
            Assert.True((await ExecutionTestKit.ReadAsync(kept)).GetProperty("allowPrinting").GetBoolean());
        }

        Assert.Equal(1, await Kit.WithDbAsync(db => db.AuditEntries.CountAsync(a => a.Action == "PrinterConnectionPrintingChanged" && a.Details!.Contains(key))));
        using var author = fixture.Factory.CreateClientAs("dev.workflow-author");
        var options = await author.GetStringAsync(new Uri("/api/v1/printer-connection-options", UriKind.Relative));
        Assert.Contains(key, options, StringComparison.Ordinal);
        Assert.DoesNotContain(Host, options, StringComparison.Ordinal);
        using var refused = await author.GetAsync(new Uri("/api/v1/printer-connections", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task Test_connection_keeps_what_the_printer_offers_until_the_address_changes()
    {
        var key = UniqueKey();
        var id = (await CreateAsync(Body(key))).GetProperty("id").GetGuid();
        var test = await RunTestAsync(id);

        Assert.Equal("Succeeded", test.GetProperty("status").GetString());
        Assert.Equal(new string('A', 64), test.GetProperty("presentedThumbprint").GetString());
        Assert.Equal(Password, Assert.Single(_printer.Settings).Password);
        async Task<JsonElement> Option() => (await _client.GetFromJsonAsync<JsonElement>("/api/v1/printer-connection-options")).EnumerateArray().Single(o => o.GetProperty("key").GetString() == key);
        Assert.Equal(["tray-1", "tray-2"], (await Option()).GetProperty("capabilities").GetProperty("trays").EnumerateArray().Select(t => t.GetString()));

        using (await _client.PutAsJsonAsync($"/api/v1/printer-connections/{id}", Body(key, password: null, host: "other.example.test"))) { }
        Assert.Equal(JsonValueKind.Null, (await Option()).GetProperty("capabilities").ValueKind);
    }

    [Fact]
    public async Task Checks_stop_before_anything_connects()
    {
        var service = (FakePrinterClient client, IServiceScope scope, PrinterConnectionOptions options) =>
            new PrintDocumentService(scope.ServiceProvider.GetRequiredService<IVersoDbContext>(), fixture.Factory.Services.GetRequiredService<ISecretProtector>(), client, options);
        var plan = new PrintPlan("verso-x", [1], 1, "one-sided", "printer-default", "", "printer-default");
        using var scope = fixture.Factory.Services.CreateScope();
        async Task<string?> Code(string key, PrinterConnectionOptions? options = null) => (await service(_printer, scope, options ?? new()).RunAsync(key, plan, CancellationToken.None)).Code;

        var off = UniqueKey();
        await CreateAsync(Body(off));
        var on = UniqueKey();
        await CreateAsync(Body(on, allowPrinting: true));
        var noPassword = UniqueKey();
        await CreateAsync(Body(noPassword, password: null, allowPrinting: true));

        Assert.Equal("print.connection_unavailable", await Code("missing"));
        Assert.Equal("print.not_allowed", await Code(off));
        Assert.Equal("print.server_not_allowed", await Code(on, new() { AllowedServers = ["other.example"] }));
        Assert.Equal("print.secret_unreadable", await Code(noPassword));
        Assert.Empty(_printer.Settings);
        Assert.Null(await Code(on, new() { AllowedServers = [Host.ToUpperInvariant()] }));
    }
}
