using Verso.Application.Printing;

namespace Verso.Api.Tests;

/// <summary>Stands in for the printer behind a Print document step: answers as told, records every job. Never connects.</summary>
internal sealed class FakePrintDocuments : IPrintDocuments
{
    public PrintResult Result { get; set; } = PrintResult.Accepted(41);

    /// <summary>When set, every call throws it.</summary>
    public Exception? Throw { get; set; }

    public List<(string Connection, PrintPlan Plan)> Jobs { get; } = [];

    public Task<PrintResult> RunAsync(string connectionKey, PrintPlan plan, CancellationToken ct)
    {
        Jobs.Add((connectionKey, plan));
        return Throw is null ? Task.FromResult(Result) : throw Throw;
    }
}

/// <summary>Stands in for the IPP client, below the connection checks: answers as told, records the settings it was given. Never connects.</summary>
internal sealed class FakePrinterClient : IPrinterClient
{
    public static readonly PrinterCapabilitiesDto Office = new(true, true, ["a4", "letter"], ["tray-1", "tray-2"], ["one-sided", "long-edge"], ["monochrome"], 99);

    public PrinterProbeResult Probe { get; set; } = new(null, Office, new string('A', 64), true);
    public PrintResult Print { get; set; } = PrintResult.Accepted(41);
    public PrintJobStatus Status { get; set; } = PrintJobStatus.Of(PrinterJobState.Completed);
    public List<PrinterSettings> Settings { get; } = [];
    public List<int> Asked { get; } = [];

    public Task<PrinterProbeResult> ProbeAsync(PrinterSettings settings, CancellationToken ct)
    {
        Settings.Add(settings);
        return Task.FromResult(Probe);
    }

    public Task<PrintResult> PrintAsync(PrinterSettings settings, PrintPlan plan, CancellationToken ct)
    {
        Settings.Add(settings);
        return Task.FromResult(Print);
    }

    public Task<PrintJobStatus> JobStatusAsync(PrinterSettings settings, int jobId, CancellationToken ct)
    {
        Settings.Add(settings);
        Asked.Add(jobId);
        return Task.FromResult(Status);
    }
}
