using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Verso.Application;
using Verso.Application.Connections;
using Verso.Application.Documents;
using Verso.Application.Executions;
using Verso.Databases;
using Verso.Ftp;
using Verso.Infrastructure;
using Verso.Rendering;
using Verso.Rendering.Docx;
using Verso.Scripting;
using Verso.Sftp;

namespace Verso.Api.Tests;

/// <summary>
/// Final review: the Worker's registrations give the execution engine the real query service with all four runners, and the API never references
/// the database drivers (ADR 0019 §5: the API never connects to a customer database).
/// </summary>
public sealed class QueryDatabaseWiringTests
{
    [Fact]
    public void WorkerRegistrations_ResolveTheEngine_WithTheRealQueryService_AndAllFourRunners()
    {
        // The Query-database part of src/Verso.Worker/Program.cs, plus fakes for what needs Chromium, files or Hangfire. Nothing connects: resolving opens no connection.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Verso"] = "Server=(localdb)\\MSSQLLocalDB;Database=verso-wiring-not-opened;Integrated Security=true",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddVersoPersistence(configuration);
        services.AddVersoWorkerUseCases();
        services.AddVersoDatabaseConnections(configuration);
        services.AddVersoDatabaseDrivers();
        services.AddVersoApiConnections(configuration);
        services.AddVersoSmsConnections(configuration);
        services.AddVersoSftpConnections(configuration); // Upload to SFTP (ADR 0040)
        services.AddVersoSftpClient();
        services.AddVersoFtpsConnections(configuration); // Upload to FTPS (ADR 0080)
        services.AddVersoFtpsClient();
        services.AddVersoPrinters(configuration); // Print document (ADR 0084)
        services.AddVersoSharePoint(configuration); // Get SharePoint file (ADR 0097)
        services.AddVersoAzureBlob(configuration); // Get Azure Blob file (ADR 0098)
        services.AddVersoS3(configuration); // Get S3 file (ADR 0099)
        services.AddVersoScripting(); // Transform data JavaScript rules (ADR 0048)
        services.AddVersoSignatureConnections(configuration); // Request e-signature (ADR 0042)
        services.AddSingleton<IPdfPrinter, FakePdfPrinter>();
        services.AddSingleton<IDocxWriter, FakeDocxWriter>();
        services.AddSingleton<IPdfCombiner, FakePdfCombiner>();
        services.AddSingleton<Verso.Rendering.IPdfProtector, FakePdfProtector>(); // Protect PDF (ADR 0056): PDFsharp in the Worker; IPdfPasswords comes from AddVersoPersistence
        services.AddSingleton<Verso.Rendering.IPdfSealer, Verso.Rendering.PdfCombine.PdfSharpSealer>(); // Seal PDF (ADR 0085)
        services.AddVersoSealing(configuration);
        services.AddSingleton<IPdfTextReader, FakePdfTextReader>(); // Extract fields (ADR 0027): PdfPig in the Worker
        services.AddSingleton<Verso.Rendering.IOcrReader, FakeOcrReader>(); // OCR of scanned documents (ADR 0068): Tesseract in the Worker
        services.AddSingleton<IEmailSender, FakeEmailSender>();
        services.AddSingleton<IPrintSpooler, FakePrintSpooler>();
        services.AddVersoFileOutput(configuration); // Write metadata file, local location (ADR 0046)
        services.AddSingleton<IDocumentStore, TestDocumentStore>();
        services.AddSingleton<IExecutionJobs, RecordingExecutionJobs>();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ExecutionEngine>());
        Assert.IsType<DatabaseQueryService>(scope.ServiceProvider.GetRequiredService<IDatabaseQuery>());
        var providers = scope.ServiceProvider.GetServices<IProviderQueryRunner>().Select(r => r.Provider).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { DatabaseProviders.MySql, DatabaseProviders.Oracle, DatabaseProviders.PostgreSql, DatabaseProviders.SqlServer }.Order(StringComparer.Ordinal), providers);

        // Write to database step (Phase 2): the write service resolves in a scope; the SQL Server write runner is registered (the other providers arrive with Verso.Databases).
        Assert.IsType<DatabaseWriteService>(scope.ServiceProvider.GetRequiredService<IDatabaseWrite>());
        Assert.Contains(scope.ServiceProvider.GetServices<IProviderWriteRunner>(), r => r.Provider == DatabaseProviders.SqlServer);
    }

    [Fact]
    public void Worker_DI_resolves_the_engine_with_the_pdf_protector_and_the_master_key_passwords()
    {
        // Protect PDF (ADR 0056): the engine needs IPdfProtector (PDFsharp in the Worker, a fake here) and IPdfPasswords (the real one, from AddVersoPersistence).
        using (var provider = WorkerServices().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        using (var scope = provider.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ExecutionEngine>());
            Assert.IsType<Verso.Infrastructure.Security.MasterKeyPdfPasswords>(scope.ServiceProvider.GetRequiredService<IPdfPasswords>());
        }

        var withoutProtector = WorkerServices();
        withoutProtector.RemoveAll<Verso.Rendering.IPdfProtector>();
        using var broken = withoutProtector.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var brokenScope = broken.CreateScope();
        var ex = Assert.Throws<InvalidOperationException>(() => brokenScope.ServiceProvider.GetRequiredService<ExecutionEngine>());
        Assert.Contains("IPdfProtector", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Worker_DI_resolves_the_engine_with_IDatabaseWrite()
    {
        // Write to database step, Task 6: the engine now needs IDatabaseWrite. With the Worker's registrations it resolves (ValidateScopes: the scoped write
        // service is taken in a scope); without IDatabaseWrite it does not, so the engine really asks for it.
        using (var provider = WorkerServices().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        using (var scope = provider.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ExecutionEngine>());
            Assert.IsType<DatabaseWriteService>(scope.ServiceProvider.GetRequiredService<IDatabaseWrite>());
        }

        var withoutWrite = WorkerServices();
        withoutWrite.RemoveAll<IDatabaseWrite>();
        using var broken = withoutWrite.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var brokenScope = broken.CreateScope();
        var ex = Assert.Throws<InvalidOperationException>(() => brokenScope.ServiceProvider.GetRequiredService<ExecutionEngine>());
        Assert.Contains(nameof(IDatabaseWrite), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Worker_DI_resolves_the_engine_with_IApiFetch()
    {
        // Fetch from API step (Phase 3): the engine needs IApiFetch. With the Worker's registrations (AddVersoApiConnections) it resolves the real, scoped
        // ApiFetchService (ValidateScopes); without IApiFetch it does not, so the engine really asks for it. Resolving sends nothing.
        using (var provider = WorkerServices().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        using (var scope = provider.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ExecutionEngine>());
            Assert.IsType<ApiFetchService>(scope.ServiceProvider.GetRequiredService<IApiFetch>());
        }

        var withoutFetch = WorkerServices();
        withoutFetch.RemoveAll<IApiFetch>();
        using var broken = withoutFetch.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var brokenScope = broken.CreateScope();
        var ex = Assert.Throws<InvalidOperationException>(() => brokenScope.ServiceProvider.GetRequiredService<ExecutionEngine>());
        Assert.Contains(nameof(IApiFetch), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Worker_DI_resolves_the_engine_with_IApiDelivery()
    {
        // Deliver via API step (ADR 0041): the engine needs IApiDelivery. With the Worker's registrations (AddVersoApiConnections) it resolves the real,
        // scoped ApiDeliveryService; without IApiDelivery it does not, so the engine really asks for it. Resolving sends nothing.
        using (var provider = WorkerServices().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        using (var scope = provider.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ExecutionEngine>());
            Assert.IsType<ApiDeliveryService>(scope.ServiceProvider.GetRequiredService<IApiDelivery>());
        }

        var withoutDelivery = WorkerServices();
        withoutDelivery.RemoveAll<IApiDelivery>();
        using var broken = withoutDelivery.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var brokenScope = broken.CreateScope();
        var ex = Assert.Throws<InvalidOperationException>(() => brokenScope.ServiceProvider.GetRequiredService<ExecutionEngine>());
        Assert.Contains(nameof(IApiDelivery), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Worker_DI_resolves_the_engine_with_ISoapCall()
    {
        // Call SOAP service step (ADR 0082), as for IApiDelivery above. Resolving sends nothing.
        using (var provider = WorkerServices().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        using (var scope = provider.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ExecutionEngine>());
            Assert.IsType<SoapCallService>(scope.ServiceProvider.GetRequiredService<ISoapCall>());
        }

        var withoutSoap = WorkerServices();
        withoutSoap.RemoveAll<ISoapCall>();
        using var broken = withoutSoap.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var brokenScope = broken.CreateScope();
        var ex = Assert.Throws<InvalidOperationException>(() => brokenScope.ServiceProvider.GetRequiredService<ExecutionEngine>());
        Assert.Contains(nameof(ISoapCall), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Worker_DI_resolves_the_engine_with_ISmsSend()
    {
        // Send SMS step (Phase 4): the engine needs ISmsSend. With the Worker's registrations (AddVersoSmsConnections) it resolves the real, scoped
        // SmsSendService (ValidateScopes); without ISmsSend it does not, so the engine really asks for it. Resolving sends nothing.
        using (var provider = WorkerServices().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        using (var scope = provider.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ExecutionEngine>());
            Assert.IsType<SmsSendService>(scope.ServiceProvider.GetRequiredService<ISmsSend>());
        }

        var withoutSms = WorkerServices();
        withoutSms.RemoveAll<ISmsSend>();
        using var broken = withoutSms.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var brokenScope = broken.CreateScope();
        var ex = Assert.Throws<InvalidOperationException>(() => brokenScope.ServiceProvider.GetRequiredService<ExecutionEngine>());
        Assert.Contains(nameof(ISmsSend), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Worker_DI_resolves_the_engine_with_IAiExtract()
    {
        // Extract fields step (ADR 0027): the engine needs IAiExtract. With the Worker's registrations (AddVersoApiConnections plus the Worker's IPdfTextReader)
        // it resolves the real, scoped AiExtractService; without IAiExtract or without a PDF text reader it does not. Resolving sends nothing.
        using (var provider = WorkerServices().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        using (var scope = provider.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ExecutionEngine>());
            Assert.IsType<AiExtractService>(scope.ServiceProvider.GetRequiredService<IAiExtract>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<Verso.Rendering.IOcrReader>()); // ADR 0068: the Worker's OCR reader reaches the service
        }

        var withoutExtract = WorkerServices();
        withoutExtract.RemoveAll<IAiExtract>();
        using var broken = withoutExtract.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var brokenScope = broken.CreateScope();
        var ex = Assert.Throws<InvalidOperationException>(() => brokenScope.ServiceProvider.GetRequiredService<ExecutionEngine>());
        Assert.Contains(nameof(IAiExtract), ex.Message, StringComparison.Ordinal);

        var withoutReader = WorkerServices();
        withoutReader.RemoveAll<IPdfTextReader>();
        using var noReader = withoutReader.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var noReaderScope = noReader.CreateScope();
        Assert.Throws<InvalidOperationException>(() => noReaderScope.ServiceProvider.GetRequiredService<IAiExtract>());
    }

    [Fact]
    public void Worker_DI_resolves_the_engine_with_ISftpUpload()
    {
        // Upload to SFTP step (ADR 0040): the engine needs ISftpUpload. With the Worker's registrations it resolves the real, scoped SftpUploadService
        // and the SSH.NET client; without ISftpUpload it does not. Resolving connects to nothing.
        using (var provider = WorkerServices().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        using (var scope = provider.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ExecutionEngine>());
            Assert.IsType<Verso.Application.Sftp.SftpUploadService>(scope.ServiceProvider.GetRequiredService<Verso.Application.Sftp.ISftpUpload>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<Verso.Application.Sftp.SftpConnectionTestRunner>());
            Assert.IsType<Verso.Application.Ftps.FtpsUploadService>(scope.ServiceProvider.GetRequiredService<Verso.Application.Ftps.IFtpsUpload>()); // Upload to FTPS (ADR 0080)
            Assert.IsType<Verso.Application.Printing.PrintDocumentService>(scope.ServiceProvider.GetRequiredService<Verso.Application.Printing.IPrintDocuments>()); // Print document (ADR 0084)
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<Verso.Application.Printing.PrintJobPolling>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<Verso.Application.Connections.AiConnectionTestRunner>()); // AI connections (ADR 0087)
            Assert.False(scope.ServiceProvider.GetRequiredService<Verso.Application.Connections.AiConnectionOptions>().CloudEnabled); // off unless configured
            Assert.Equal(["azure-openai"], scope.ServiceProvider.GetRequiredService<Verso.Application.Connections.AiConnectionOptions>().CloudProviders); // the others need approval (ADR 0088)
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<Verso.Application.Printing.PrinterConnectionTestRunner>());
        }

        var withoutSftp = WorkerServices();
        withoutSftp.RemoveAll<Verso.Application.Sftp.ISftpUpload>();
        using var broken = withoutSftp.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var brokenScope = broken.CreateScope();
        var ex = Assert.Throws<InvalidOperationException>(() => brokenScope.ServiceProvider.GetRequiredService<ExecutionEngine>());
        Assert.Contains(nameof(Verso.Application.Sftp.ISftpUpload), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Worker_DI_resolves_the_engine_with_ISignatureSend_and_the_polling()
    {
        // Request e-signature step (ADR 0042): the engine needs ISignatureSend. With the Worker's registrations it resolves the real, scoped SignatureService,
        // which is also what the follow-up uses; without ISignatureSend the engine does not resolve. Resolving connects to nothing.
        using (var provider = WorkerServices().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        using (var scope = provider.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ExecutionEngine>());
            Assert.IsType<Verso.Application.Signatures.SignatureService>(scope.ServiceProvider.GetRequiredService<Verso.Application.Signatures.ISignatureSend>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<Verso.Application.Signatures.SignaturePolling>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<Verso.Application.Signatures.SignatureConnectionTestRunner>());
            Assert.Equal(Verso.Application.Signatures.SignaturePollingOptions.MinPollInterval, scope.ServiceProvider.GetRequiredService<Verso.Application.Signatures.SignaturePollingOptions>().PollInterval);
        }

        var without = WorkerServices();
        without.RemoveAll<Verso.Application.Signatures.ISignatureSend>();
        using var broken = without.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var brokenScope = broken.CreateScope();
        var ex = Assert.Throws<InvalidOperationException>(() => brokenScope.ServiceProvider.GetRequiredService<ExecutionEngine>());
        Assert.Contains(nameof(Verso.Application.Signatures.ISignatureSend), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_poll_interval_below_fifteen_minutes_is_raised()
    {
        // DocuSign's polling rule (ADR 0042, point 4): an envelope's status at most once per 15 minutes, whatever ESignature:PollInterval says.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ESignature:PollInterval"] = "00:01:00" }).Build();
        var services = new ServiceCollection();
        services.AddVersoSignatureConnections(configuration);
        Assert.Equal(TimeSpan.FromMinutes(15), services.BuildServiceProvider().GetRequiredService<Verso.Application.Signatures.SignaturePollingOptions>().PollInterval);

        configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ESignature:PollInterval"] = "01:00:00" }).Build();
        services = new ServiceCollection();
        services.AddVersoSignatureConnections(configuration);
        Assert.Equal(TimeSpan.FromHours(1), services.BuildServiceProvider().GetRequiredService<Verso.Application.Signatures.SignaturePollingOptions>().PollInterval);
    }

    [Fact]
    public void TheApi_DoesNotReference_TheSftpClient()
    {
        using var stream = File.OpenRead(typeof(Program).Assembly.Location);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        var assemblies = md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)).ToList();

        Assert.DoesNotContain(assemblies, a => a is "Verso.Sftp" or "Renci.SshNet");
        Assert.DoesNotContain("Verso.Sftp", File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Verso.Api", "Verso.Api.csproj")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Worker_DI_resolves_the_engine_with_the_Jint_script_runner()
    {
        // Transform data JavaScript rules (ADR 0048): the engine needs IScriptRunner; the Worker registers Jint's, and without it the engine does not resolve.
        using (var provider = WorkerServices().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true }))
        using (var scope = provider.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ExecutionEngine>());
            Assert.IsType<JintScriptRunner>(scope.ServiceProvider.GetRequiredService<IScriptRunner>());
        }

        var without = WorkerServices();
        without.RemoveAll<IScriptRunner>();
        using var broken = without.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var brokenScope = broken.CreateScope();
        var ex = Assert.Throws<InvalidOperationException>(() => brokenScope.ServiceProvider.GetRequiredService<ExecutionEngine>());
        Assert.Contains(nameof(IScriptRunner), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheApi_DoesNotReference_OrResolve_Ocr()
    {
        // ADR 0068: only the Worker runs OCR. The API assembly references neither Verso.Ocr nor TesseractOCR, and its host has no IOcrReader.
        using (var stream = File.OpenRead(typeof(Program).Assembly.Location))
        using (var pe = new PEReader(stream))
        {
            var md = pe.GetMetadataReader();
            var assemblies = md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)).ToList();
            Assert.DoesNotContain(assemblies, a => a is "Verso.Ocr" or "TesseractOCR");
        }

        Assert.DoesNotContain("Verso.Ocr", File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Verso.Api", "Verso.Api.csproj")), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TesseractOCR", File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Verso.Application", "Verso.Application.csproj")), StringComparison.OrdinalIgnoreCase);
        await using var factory = new VersoApiFactory(new TestDatabase("noocr").ConnectionString); // no DB access needed
        using var scope = factory.Services.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<Verso.Rendering.IOcrReader>());
    }

    [Fact]
    public async Task TheApi_and_the_Worker_both_register_the_archive_reader()
    {
        // ADR 0072 addendum 1: File upload unpacks 7z and RAR in the API, the folder, SFTP, FTPS and mailbox inputs in the Worker; both use Verso.Archives.
        await using var factory = new VersoApiFactory(new TestDatabase("archives").ConnectionString); // no DB access needed
        using var scope = factory.Services.CreateScope();
        Assert.IsType<Verso.Archives.SharpCompressArchiveReader>(scope.ServiceProvider.GetRequiredService<Verso.Application.Ingestion.IArchiveReader>());

        foreach (var host in new[] { "Verso.Api", "Verso.Worker" })
        {
            Assert.Contains("Verso.Archives", File.ReadAllText(Path.Combine(RepositoryRoot(), "src", host, host + ".csproj")), StringComparison.Ordinal);
            Assert.Contains("AddVersoArchives()", File.ReadAllText(Path.Combine(RepositoryRoot(), "src", host, "Program.cs")), StringComparison.Ordinal);
        }

        Assert.DoesNotContain("SharpCompress", File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Verso.Application", "Verso.Application.csproj")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheApi_DoesNotReference_OrResolve_AScriptEngine()
    {
        // ADR 0048: only the Worker runs JavaScript. The API assembly references neither Verso.Scripting nor Jint, and its host has no IScriptRunner.
        using (var stream = File.OpenRead(typeof(Program).Assembly.Location))
        using (var pe = new PEReader(stream))
        {
            var md = pe.GetMetadataReader();
            var assemblies = md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)).ToList();
            Assert.DoesNotContain(assemblies, a => a is "Verso.Scripting" or "Jint" or "Acornima");
        }

        Assert.DoesNotContain("Verso.Scripting", File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Verso.Api", "Verso.Api.csproj")), StringComparison.OrdinalIgnoreCase);
        await using var factory = new VersoApiFactory(new TestDatabase("noscript").ConnectionString); // no DB access needed
        using var scope = factory.Services.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<IScriptRunner>());
    }

    private sealed class FakePdfTextReader : IPdfTextReader
    {
        public PdfText Read(byte[] pdf, int maxPages) => new("text", 1, null);
    }

    private sealed class FakeOcrReader : Verso.Rendering.IOcrReader
    {
        public Verso.Rendering.OcrOptions Options { get; } = new();

        public Task<Verso.Rendering.OcrPage> ReadAsync(byte[] image, int page, CancellationToken ct) => Task.FromResult(Verso.Rendering.OcrPage.Unread(Verso.Rendering.OcrPage.NotConfigured));
    }

    /// <summary>The Worker's registrations (src/Verso.Worker/Program.cs) relevant to the engine, with fakes for what needs Chromium, files or Hangfire. Nothing connects.</summary>
    private static ServiceCollection WorkerServices()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Verso"] = "Server=(localdb)\\MSSQLLocalDB;Database=verso-wiring-not-opened;Integrated Security=true",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddVersoPersistence(configuration);
        services.AddVersoWorkerUseCases();
        services.AddVersoDatabaseConnections(configuration);
        services.AddVersoDatabaseDrivers();
        services.AddVersoApiConnections(configuration);
        services.AddVersoSmsConnections(configuration);
        services.AddVersoSftpConnections(configuration); // Upload to SFTP (ADR 0040)
        services.AddVersoSftpClient();
        services.AddVersoFtpsConnections(configuration); // Upload to FTPS (ADR 0080)
        services.AddVersoFtpsClient();
        services.AddVersoPrinters(configuration); // Print document (ADR 0084)
        services.AddVersoSharePoint(configuration); // Get SharePoint file (ADR 0097)
        services.AddVersoAzureBlob(configuration); // Get Azure Blob file (ADR 0098)
        services.AddVersoS3(configuration); // Get S3 file (ADR 0099)
        services.AddVersoScripting(); // Transform data JavaScript rules (ADR 0048)
        services.AddVersoSignatureConnections(configuration); // Request e-signature (ADR 0042)
        services.AddSingleton<IPdfPrinter, FakePdfPrinter>();
        services.AddSingleton<IDocxWriter, FakeDocxWriter>();
        services.AddSingleton<IPdfCombiner, FakePdfCombiner>();
        services.AddSingleton<Verso.Rendering.IPdfProtector, FakePdfProtector>(); // Protect PDF (ADR 0056): PDFsharp in the Worker; IPdfPasswords comes from AddVersoPersistence
        services.AddSingleton<Verso.Rendering.IPdfSealer, Verso.Rendering.PdfCombine.PdfSharpSealer>(); // Seal PDF (ADR 0085)
        services.AddVersoSealing(configuration);
        services.AddSingleton<IPdfTextReader, FakePdfTextReader>(); // Extract fields (ADR 0027): PdfPig in the Worker
        services.AddSingleton<Verso.Rendering.IOcrReader, FakeOcrReader>(); // OCR of scanned documents (ADR 0068): Tesseract in the Worker
        services.AddSingleton<IEmailSender, FakeEmailSender>();
        services.AddSingleton<IPrintSpooler, FakePrintSpooler>();
        services.AddVersoFileOutput(configuration); // Write metadata file, local location (ADR 0046)
        services.AddSingleton<IDocumentStore, TestDocumentStore>();
        services.AddSingleton<IExecutionJobs, RecordingExecutionJobs>();
        return services;
    }

    [Fact]
    public async Task TheApiHost_CannotResolve_TheWriteService_OrAnyWriteRunner()
    {
        await using var factory = new VersoApiFactory(new TestDatabase("nowrite").ConnectionString); // no DB access needed
        using var scope = factory.Services.CreateScope();

        Assert.Null(scope.ServiceProvider.GetService<IDatabaseWrite>());
        Assert.Empty(scope.ServiceProvider.GetServices<IProviderWriteRunner>());
    }

    [Fact]
    public void TheApi_DoesNotReference_TheDatabaseDrivers()
    {
        // Read from the compiled Verso.Api assembly's metadata (as RendererPurityTests does for the renderer).
        using var stream = File.OpenRead(typeof(Program).Assembly.Location);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        var assemblies = md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)).ToList();

        Assert.Contains("Verso.Infrastructure", assemblies); // the check reads the right assembly
        Assert.DoesNotContain("Verso.Databases", assemblies);
        Assert.DoesNotContain(assemblies, a => a is "Npgsql" or "MySqlConnector" or "Oracle.ManagedDataAccess");

        // And the project file itself names no reference to it (a reference whose types are unused would not show in the metadata).
        var project = Path.Combine(RepositoryRoot(), "src", "Verso.Api", "Verso.Api.csproj");
        Assert.DoesNotContain("Verso.Databases", File.ReadAllText(project), StringComparison.OrdinalIgnoreCase);
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Verso.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Verso.slnx not found above the test output.");
    }
}
