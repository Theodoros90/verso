using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using Verso.Application.Documents;
using Verso.Application.Ingestion;
using Verso.Application.Mail;
using Verso.Application.Mailboxes;
using Verso.Domain.Executions;
using Verso.Domain.Ingestion;
using Verso.Infrastructure.Persistence;

namespace Verso.Api.Tests;

/// <summary>A mailbox that exists only in memory: the messages a test puts in it, and a record of what was read and marked. Never connects anywhere.</summary>
internal sealed class FakeMailbox(string address)
{
    public string Address { get; } = address;
    public List<(MailSummary Summary, MailFetch Fetch)> Messages { get; } = [];
    public List<string> Fetched { get; } = [];
    public List<(string Id, MailAfter After, string Folder)> Marked { get; } = [];
    public int Opened { get; set; }
    public int FailMarks { get; set; }

    public void Add(string id, string from, string subject, MailContent? content = null, string? rejectCode = null) =>
        Messages.Add((new MailSummary(id, from, subject), content is null ? MailFetch.Rejected(rejectCode ?? "mail.unreadable") : MailFetch.Of(content)));
}

/// <summary>An IMAP reader whose sessions read <see cref="FakeMailbox"/>es by address; any other mailbox in the shared test database lists nothing.</summary>
internal sealed class FakeMailboxReader(params FakeMailbox[] mailboxes) : IMailboxReader
{
    public string Provider => MailboxProviders.Imap;

    public Task<MailboxProbeResult> ProbeAsync(MailboxSettings settings, CancellationToken ct) => Task.FromResult(MailboxProbeResult.Success(1));

    public Task<IMailboxSession> OpenAsync(MailboxSettings settings, string folder, CancellationToken ct)
    {
        var box = mailboxes.FirstOrDefault(m => m.Address == settings.Address);
        if (box is not null)
        {
            box.Opened++;
        }

        return Task.FromResult<IMailboxSession>(new Session(box));
    }

    private sealed class Session(FakeMailbox? box) : IMailboxSession
    {
        public Task<IReadOnlyList<MailSummary>> ListAsync(int max, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MailSummary>>(box is null ? [] : [.. box.Messages.Select(m => m.Summary).Take(max)]);

        public Task<MailFetch> FetchAsync(string id, long maxBytes, CancellationToken ct)
        {
            box!.Fetched.Add(id);
            return Task.FromResult(box.Messages.Single(m => m.Summary.Id == id).Fetch);
        }

        public Task MarkProcessedAsync(string id, MailAfter after, string processedFolder, CancellationToken ct)
        {
            if (box!.FailMarks > 0)
            {
                box.FailMarks--;
                throw new MailboxException("mailbox.unreachable");
            }

            box.Marked.Add((id, after, processedFolder));
            box.Messages.RemoveAll(m => m.Summary.Id == id); // processed: no longer listed
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// The Email inbox step (ADR 0024, stage 2): the Worker's mailbox poll against a fake mailbox, the run it starts, the attachments it stages, and the
/// engine step that takes them. Synthetic messages only; no mailbox is ever contacted.
/// </summary>
[Collection(ApiTestGroup.Name)]
public sealed class EmailInboxTests : IDisposable
{
    private readonly MigratedDatabaseFixture _fixture;
    private readonly HttpClient _client;
    private readonly ExecutionTestKit _kit;
    private readonly TestDocumentStore _store = new();
    private readonly FakePdfPrinter _printer = new();
    private readonly RecordingExecutionJobs _jobs = new();

    public EmailInboxTests(MigratedDatabaseFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Factory.CreateClient();
        _kit = new ExecutionTestKit(fixture.Factory, _client);
    }

    public void Dispose()
    {
        _store.Dispose();
        _client.Dispose();
    }

    private sealed class ShiftedClock(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }

    private static byte[] SyntheticPdf() => Encoding.ASCII.GetBytes($"%PDF-1.7\n% synthetic invoice {Guid.NewGuid():N}\n%%EOF\n");

    private static string UniqueAddress() => $"inbox-{Guid.NewGuid():N}"[..18] + "@bank.example";

    private async Task<string> CreateConnectionAsync(string address, bool allowReading = true)
    {
        var key = $"mbx-{Guid.NewGuid():N}"[..20];
        using var response = await _client.PostAsJsonAsync("/api/v1/mailbox-connections",
            new { key, name = "Inbox " + key, provider = "imap", address, server = "imap.bank.example", security = "tls", userName = "svc", secret = "not-a-real-password", allowReading });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return key;
    }

    private static JsonObject InboxTrigger(string connection, JsonObject? extra = null)
    {
        var config = new JsonObject
        {
            ["connection"] = connection, ["folder"] = "Inbox", ["attachments"] = true, ["accept"] = "PDF", ["maxSize"] = "1mb",
            ["afterProcessing"] = "move", ["processedFolder"] = "Done",
        };
        foreach (var (name, value) in extra ?? [])
        {
            config[name] = value?.DeepClone();
        }

        return new JsonObject
        {
            ["id"] = "trigger", ["type"] = "email-inbox", ["title"] = "Email inbox", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 80 }, ["config"] = config,
        };
    }

    private async Task<MailboxPassResult> PollAsync(FakeMailbox box, TimeSpan? offset = null)
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var polling = new MailboxPolling(
            scope.ServiceProvider.GetRequiredService<VersoDbContext>(), _fixture.Factory.Services.GetRequiredService<ISecretProtector>(),
            new MailboxReaders([new FakeMailboxReader(box)]), new MailboxConnectionOptions(), new MailboxPollingOptions(), _jobs,
            new ShiftedClock(offset ?? TimeSpan.Zero), NullLoggerFactory.Instance, new Verso.Archives.SharpCompressArchiveReader());
        return await polling.RunOnceAsync(CancellationToken.None);
    }

    private async Task<T> WithDb<T>(Func<VersoDbContext, Task<T>> action)
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<VersoDbContext>());
    }

    private Task<List<Execution>> RunsAsync(string workflowKey) =>
        WithDb(db => db.Executions.AsNoTracking().Where(e => e.WorkflowKey == workflowKey).ToListAsync());

    private Task<List<string>> AuditAsync(string action) =>
        WithDb(db => db.AuditEntries.AsNoTracking().Where(a => a.Action == action).Select(a => a.Details ?? "").ToListAsync());

    private static MailContent Mail(string subject, params MailFile[] attachments) =>
        new("customer@bank.example", ["accounts@bank.example"], subject, DateTimeOffset.Parse("2026-11-28T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
            "Please find the invoice attached.", attachments);

    /// <summary>ADR 0095: two Email inbox steps on one mailbox sort its mail by their filters; an email both would take starts one run.</summary>
    [Fact]
    public async Task Two_inboxes_of_one_workflow_take_their_own_mail_and_share_none()
    {
        var address = UniqueAddress();
        var connection = await CreateConnectionAsync(address);
        var workflowKey = await _kit.PublishWithInputsAsync(
            ExecutionTestKit.As(InboxTrigger(connection, new JsonObject { ["subjectContains"] = "Invoice" }), "invoices"),
            ExecutionTestKit.As(InboxTrigger(connection, new JsonObject { ["subjectContains"] = "Order" }), "orders"));
        var box = new FakeMailbox(address);
        box.Add("1:1", "customer@bank.example", "Invoice 1", Mail("Invoice 1", new MailFile("a.pdf", SyntheticPdf())));
        box.Add("1:2", "customer@bank.example", "Order 2", Mail("Order 2", new MailFile("b.pdf", SyntheticPdf())));
        box.Add("1:3", "customer@bank.example", "Invoice for Order 3", Mail("Invoice for Order 3", new MailFile("c.pdf", SyntheticPdf())));

        await PollAsync(box);
        await PollAsync(box, TimeSpan.FromMinutes(5));

        var starts = await _kit.StartsAsync(workflowKey, "email-inbox");
        Assert.Equal(3, starts.Count);
        Assert.Contains(starts, s => s.NodeId == "invoices" && s.Key == MailboxPolling.RunKey(connection, "Inbox", "1:1"));
        Assert.Contains(starts, s => s.NodeId == "orders" && s.Key == MailboxPolling.RunKey(connection, "Inbox", "1:2"));
        Assert.Empty(box.Messages);
        Assert.Equal(3, box.Marked.Count);
    }

    [Fact]
    public async Task A_new_email_starts_one_run_with_references_and_is_then_marked_processed()
    {
        var address = UniqueAddress();
        var connection = await CreateConnectionAsync(address);
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: InboxTrigger(connection, new JsonObject { ["senders"] = "@bank.example" }));
        var box = new FakeMailbox(address);
        var pdf = SyntheticPdf();
        box.Add("1:10", "customer@bank.example", "Invoice 42", Mail("Invoice 42", new MailFile("invoice.pdf", pdf), new MailFile("run-me.exe", [0x4D, 0x5A, 0x90])));
        box.Add("1:11", "someone@elsewhere.example", "Not for us", Mail("Not for us"));

        var result = await PollAsync(box);

        Assert.True(result.Started >= 1);
        var run = Assert.Single(await RunsAsync(workflowKey));
        Assert.Equal(MailboxPolling.RunKey(connection, "Inbox", "1:10"), run.IdempotencyKey);
        Assert.Equal(MailboxUser.ActorId, run.SubmittedBy);
        using var input = JsonDocument.Parse(run.InputPayload);
        var mail = input.RootElement.GetProperty("mail");
        Assert.Equal("customer@bank.example", mail.GetProperty("from").GetString());
        Assert.Equal("Invoice 42", mail.GetProperty("subject").GetString());
        Assert.Equal("Please find the invoice attached.", mail.GetProperty("text").GetString());
        var attachment = Assert.Single(input.RootElement.GetProperty("attachments").EnumerateArray());
        Assert.Equal("invoice.pdf", attachment.GetProperty("fileName").GetString());
        Assert.DoesNotContain(Convert.ToBase64String(pdf), run.InputPayload, StringComparison.Ordinal); // a reference, never the bytes
        var rejected = Assert.Single(input.RootElement.GetProperty("rejectedAttachments").EnumerateArray());
        Assert.Equal("upload.type_not_allowed", rejected.GetProperty("reason").GetString());

        var staged = await WithDb(db => db.MailAttachments.AsNoTracking().Where(a => a.RunKey == run.IdempotencyKey).ToListAsync());
        var row = Assert.Single(staged);
        Assert.Equal(UploadStatus.Staged, row.Status);
        Assert.Equal(run.Id, row.ExecutionId);
        Assert.Equal(pdf, row.Content);

        Assert.Equal(["1:10"], box.Fetched); // the other sender's email is not even read
        Assert.Equal([("1:10", MailAfter.Move, "Done")], box.Marked);
        var received = Assert.Single(await AuditAsync(MailboxPolling.Actions.EmailReceived), d => d.Contains(workflowKey, StringComparison.Ordinal));
        Assert.DoesNotContain("Invoice 42", received, StringComparison.Ordinal);
        Assert.DoesNotContain("customer@bank.example", received, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_step_copies_the_attachments_into_the_store_and_drops_the_staged_bytes()
    {
        var address = UniqueAddress();
        var connection = await CreateConnectionAsync(address);
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: InboxTrigger(connection));
        var box = new FakeMailbox(address);
        var pdf = SyntheticPdf();
        box.Add("1:20", "customer@bank.example", "Invoice", Mail("Invoice", new MailFile("invoice.pdf", pdf)));
        await PollAsync(box);
        var run = Assert.Single(await RunsAsync(workflowKey));

        await _kit.RunEngineAsync(run.Id, _printer, _store, _jobs);

        Assert.Equal(pdf, await _store.ReadAsync(DocumentKeys.Staging(run.Id, "trigger-a0", 0, ".pdf"), CancellationToken.None));
        var row = await WithDb(db => db.MailAttachments.AsNoTracking().SingleAsync(a => a.RunKey == run.IdempotencyKey));
        Assert.Equal(UploadStatus.Taken, row.Status);
        Assert.Null(row.Content);
        var trigger = (await _kit.GetExecutionAsync(run.Id)).GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("nodeId").GetString() == "trigger");
        Assert.Equal("Succeeded", trigger.GetProperty("status").GetString());
        Assert.Equal(1, trigger.GetProperty("result").GetProperty("attachments").GetInt32());
        var file = Assert.Single(trigger.GetProperty("result").GetProperty("files").EnumerateArray());
        Assert.Equal("invoice.pdf", file.GetProperty("fileName").GetString());
        Assert.Equal(pdf.Length, file.GetProperty("size").GetInt64());
        Assert.Empty(trigger.GetProperty("result").GetProperty("rejected").EnumerateArray());
        Assert.DoesNotContain("Invoice", trigger.GetProperty("result").GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_7z_attachment_is_unpacked_only_when_7Z_is_accepted()
    {
        // ADR 0072 addendum 1.
        var address = UniqueAddress();
        var connection = await CreateConnectionAsync(address);
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: InboxTrigger(connection, new JsonObject { ["accept"] = "7Z, PDF" }));
        var box = new FakeMailbox(address);
        var invoices = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "archives", "invoices.7z")); // a.pdf, in/b.pdf
        var rar = Verso.TestFixtures.RarBuilder.Rar5(("c.pdf", SyntheticPdf()));
        box.Add("1:40", "customer@bank.example", "Invoices", Mail("Invoices", new MailFile("invoices.7z", invoices), new MailFile("more.rar", rar)));

        await PollAsync(box);

        var run = Assert.Single(await RunsAsync(workflowKey));
        using var input = JsonDocument.Parse(run.InputPayload);
        Assert.Equal(["a.pdf", "b.pdf"], input.RootElement.GetProperty("attachments").EnumerateArray().Select(a => a.GetProperty("fileName").GetString()));
        var rejected = Assert.Single(input.RootElement.GetProperty("rejectedAttachments").EnumerateArray()); // RAR isn't accepted here
        Assert.Equal("more.rar", rejected.GetProperty("name").GetString());
        Assert.Equal("upload.type_not_allowed", rejected.GetProperty("reason").GetString());
        var unpacked = Assert.Single(await AuditAsync(ZipInput.UnpackedAction), d => d.Contains(workflowKey, StringComparison.Ordinal));
        Assert.Contains("\"format\":\"7z\"", unpacked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_zip_attachment_the_step_accepts_is_replaced_by_the_files_inside_it()
    {
        var address = UniqueAddress();
        var connection = await CreateConnectionAsync(address);
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: InboxTrigger(connection, new JsonObject { ["accept"] = "ZIP, PDF" }));
        var box = new FakeMailbox(address);
        var first = SyntheticPdf();
        var second = SyntheticPdf();
        var zip = SftpFolderInputTests.Zip(("a.pdf", first), ("docs/b.pdf", second), ("notes.exe", [0x4D, 0x5A, 0x90]));
        var bomb = SftpFolderInputTests.Zip(("big.pdf", new byte[2 * 1024 * 1024]));
        box.Add("1:30", "customer@bank.example", "Invoices", Mail("Invoices", new MailFile("pack.zip", zip), new MailFile("other.zip", bomb)));

        await PollAsync(box);

        var run = Assert.Single(await RunsAsync(workflowKey));
        using var input = JsonDocument.Parse(run.InputPayload);
        Assert.Equal(["a.pdf", "b.pdf"], input.RootElement.GetProperty("attachments").EnumerateArray().Select(a => a.GetProperty("fileName").GetString()));
        var rejected = input.RootElement.GetProperty("rejectedAttachments").EnumerateArray()
            .Select(r => (r.GetProperty("name").GetString(), r.GetProperty("reason").GetString())).ToList();
        Assert.Contains(("pack.zip / notes.exe", "upload.type_not_allowed"), rejected);
        Assert.Contains(rejected, r => r.Item1 == "other.zip" && r.Item2 is "zip.too_large" or "zip.entry_too_large"); // a bomb: refused before it is read out
        var staged = await WithDb(db => db.MailAttachments.AsNoTracking().Where(a => a.RunKey == run.IdempotencyKey).OrderBy(a => a.Position).ToListAsync());
        Assert.Equal([first, second], staged.Select(s => s.Content!));
        var unpacked = Assert.Single(await AuditAsync(ZipInput.UnpackedAction), d => d.Contains(workflowKey, StringComparison.Ordinal));
        Assert.Contains(DocumentKeys.Sha256Hex(zip), unpacked, StringComparison.Ordinal);
        Assert.DoesNotContain("a.pdf", unpacked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_message_whose_run_exists_is_only_marked_again_never_a_second_run()
    {
        var address = UniqueAddress();
        var connection = await CreateConnectionAsync(address);
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: InboxTrigger(connection));
        var box = new FakeMailbox(address) { FailMarks = 1 };
        box.Add("1:30", "customer@bank.example", "Invoice", Mail("Invoice", new MailFile("invoice.pdf", SyntheticPdf())));

        await PollAsync(box);
        Assert.Empty(box.Marked); // the marking failed; the run stands
        await PollAsync(box, TimeSpan.FromMinutes(2));

        Assert.Single(await RunsAsync(workflowKey));
        Assert.Equal(["1:30"], box.Fetched); // read once only
        Assert.Equal("1:30", Assert.Single(box.Marked).Id);
    }

    [Fact]
    public async Task A_poll_that_is_not_due_does_nothing()
    {
        var address = UniqueAddress();
        var connection = await CreateConnectionAsync(address);
        await _kit.PublishInvoiceWorkflowAsync(trigger: InboxTrigger(connection));
        var box = new FakeMailbox(address);

        await PollAsync(box);
        await PollAsync(box, TimeSpan.FromSeconds(10));

        Assert.Equal(1, box.Opened);
    }

    [Fact]
    public async Task Reading_not_allowed_fails_the_poll_and_is_audited_once_per_outage()
    {
        var address = UniqueAddress();
        var connection = await CreateConnectionAsync(address, allowReading: false);
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: InboxTrigger(connection));
        var box = new FakeMailbox(address);
        box.Add("1:40", "customer@bank.example", "Invoice", Mail("Invoice"));

        await PollAsync(box);
        await PollAsync(box, TimeSpan.FromMinutes(2));

        Assert.Equal(0, box.Opened); // checked before any connection
        Assert.Empty(await RunsAsync(workflowKey));
        var watch = await WithDb(db => db.MailboxWatches.AsNoTracking().SingleAsync(w => w.WorkflowKey == workflowKey));
        Assert.Equal("mailbox.reading_not_allowed", watch.LastCode);
        Assert.Single(await AuditAsync(MailboxPolling.Actions.MailboxPollFailed), d => d.Contains(workflowKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_message_that_cannot_be_read_starts_no_run_and_is_audited_and_marked()
    {
        var address = UniqueAddress();
        var connection = await CreateConnectionAsync(address);
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: InboxTrigger(connection));
        var box = new FakeMailbox(address);
        box.Add("1:50", "customer@bank.example", "Huge", rejectCode: "mail.too_large");

        await PollAsync(box);

        Assert.Empty(await RunsAsync(workflowKey));
        Assert.Single(await AuditAsync(MailboxPolling.Actions.EmailRejected), d => d.Contains(workflowKey, StringComparison.Ordinal) && d.Contains("mail.too_large", StringComparison.Ordinal));
        Assert.Equal("1:50", Assert.Single(box.Marked).Id);
    }

    [Fact]
    public async Task A_required_attachment_that_is_missing_rejects_the_run()
    {
        var address = UniqueAddress();
        var connection = await CreateConnectionAsync(address);
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: InboxTrigger(connection, new JsonObject { ["requireAttachment"] = true }));
        var box = new FakeMailbox(address);
        box.Add("1:60", "customer@bank.example", "No attachment", Mail("No attachment", new MailFile("notes.docx", [1, 2, 3])));
        await PollAsync(box);
        var run = Assert.Single(await RunsAsync(workflowKey));

        await _kit.RunEngineAsync(run.Id, _printer, _store, _jobs);

        var done = await WithDb(db => db.Executions.AsNoTracking().SingleAsync(e => e.Id == run.Id));
        Assert.Equal(ExecutionStatus.Rejected, done.Status);
        Assert.Equal("data.mail_no_attachment", done.FailureCode);
    }

    [Fact]
    public async Task A_very_long_text_is_cut_so_the_run_data_stays_within_the_limit()
    {
        var address = UniqueAddress();
        var connection = await CreateConnectionAsync(address);
        var workflowKey = await _kit.PublishInvoiceWorkflowAsync(trigger: InboxTrigger(connection));
        var box = new FakeMailbox(address);
        var huge = Mail("Long") with { Text = new string('"', 900_000) }; // every quote is escaped: twice the room
        box.Add("1:70", "customer@bank.example", "Long", huge);

        await PollAsync(box);

        var run = Assert.Single(await RunsAsync(workflowKey));
        Assert.True(run.InputPayload.Length <= Verso.Application.Executions.ExecutionService.MaxDataChars);
    }

    [Fact]
    public async Task Html_only_mail_becomes_text_without_scripts_and_attachments_keep_their_names()
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse("customer@bank.example"));
        message.To.Add(MailboxAddress.Parse("accounts@bank.example"));
        message.Subject = "Statement";
        var body = new BodyBuilder { HtmlBody = "<p>Hello <b>team</b></p><script>alert('x')</script><style>p{}</style><p>Thanks</p>" };
        body.Attachments.Add("statement.pdf", SyntheticPdf(), ContentType.Parse("application/pdf"));
        message.Body = body.ToMessageBody();
        using var raw = new MemoryStream();
        await message.WriteToAsync(raw);
        raw.Position = 0;

        var fetched = Verso.Mailboxes.MimeConversion.Parse(raw);

        var content = Assert.IsType<MailContent>(fetched.Content);
        Assert.Contains("Hello team", content.Text, StringComparison.Ordinal);
        Assert.Contains("Thanks", content.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("alert", content.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("<", content.Text, StringComparison.Ordinal);
        Assert.Equal("customer@bank.example", content.From);
        Assert.Equal("statement.pdf", Assert.Single(content.Attachments).Name);
    }

    [Fact]
    public void Run_keys_are_stable_short_and_name_nothing()
    {
        var key = MailboxPolling.RunKey("accounts", "Inbox", "AAMkAGI2THVSAAA=");

        Assert.Equal(key, MailboxPolling.RunKey("accounts", "Inbox", "AAMkAGI2THVSAAA="));
        Assert.NotEqual(key, MailboxPolling.RunKey("accounts", "Other", "AAMkAGI2THVSAAA="));
        Assert.Matches("^mail:[0-9a-f]{32}$", key);
    }
}
