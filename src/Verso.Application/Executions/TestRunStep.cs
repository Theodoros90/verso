using System.Text.Json;
using Verso.Application.Workflows;

namespace Verso.Application.Executions;

/// <summary>
/// What a designer's test run (ADR 0047) does differently: every step that sends something, writes outside the run, stores the document in the archive
/// or waits for a person or an event is simulated, whatever its settings. It takes its main output (the first in the catalog: Sent, Written, Approved,
/// Received, Unique...) and records what it would have done, never a value from the data. Everything else runs as in a real run: validation, mapping,
/// branching, the documents (rendered and stored, but never archived), and the steps that only read (Query database, Fetch from API, Lookup, AI steps).
/// </summary>
public static class TestRunStep
{
    /// <summary>The step types a test run never runs for real, with the sentence its result shows.</summary>
    public static readonly IReadOnlyDictionary<string, string> Simulated = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [NodeCatalog.SendEmail] = "Test run: the email was not sent.",
        [NodeCatalog.SendSms] = "Test run: the SMS was not sent.",
        [NodeCatalog.WriteDatabase] = "Test run: the statement was not run; no row changed.",
        [NodeCatalog.CallProcedure] = "Test run: the procedure changes data, so it was not called.",
        [NodeCatalog.SealPdf] = "Test run: the document was not sealed; the open one goes on.",
        [NodeCatalog.PrintQueue] = "Test run: nothing was sent to the print queue.",
        [NodeCatalog.PrintDocument] = "Test run: nothing was printed.",
        [NodeCatalog.UploadSftp] = "Test run: no file was uploaded.",
        [NodeCatalog.UploadFtps] = "Test run: no file was uploaded.",
        [NodeCatalog.FolderOutput] = "Test run: no file was saved in the folder.",
        [NodeCatalog.WriteMetadata] = "Test run: no metadata file was written.",
        [NodeCatalog.AppendExcel] = "Test run: no rows were added to the workbook.",
        [NodeCatalog.DeliverApi] = "Test run: nothing was delivered.",
        [NodeCatalog.CallSoap] = "Test run: the operation changes data, so the service was not called.",
        [NodeCatalog.RequestSignature] = "Test run: no envelope was sent; taken as signed.",
        [NodeCatalog.Archive] = "Test run: the document was not archived.",
        [NodeCatalog.ApprovalStep] = "Test run: no one was asked; taken as approved.",
        [NodeCatalog.HumanReviewStep] = "Test run: no one was asked; taken as approved without changes.",
        [NodeCatalog.WaitEvent] = "Test run: nothing was awaited; taken as received.",
        [NodeCatalog.Deduplicate] = "Test run: no key was kept; taken as unique.",
    };

    /// <summary>
    /// Whether a test run simulates this step. A Call stored procedure step that only reads runs for real (inside its always rolled-back transaction, ADR 0039);
    /// one that changes data is simulated like a write. A Call SOAP service step (ADR 0082) is treated the same way.
    /// </summary>
    public static bool Simulates(bool isTest, string type, JsonElement config) =>
        isTest && Simulated.ContainsKey(type) && (type != NodeCatalog.CallProcedure || StoredProcedureStep.ChangesData(config))
        && (type != NodeCatalog.CallSoap || CallSoapStep.ChangesData(config));

    /// <summary>The output a simulated step takes: its main one, or none for a step without outputs (Archive).</summary>
    public static string? Port(string type, JsonElement config) =>
        NodeCatalog.Find(type) is { } nodeType && NodeCatalog.OutputsOf(nodeType, config) is { Count: > 0 } outputs ? outputs[0].Id : null;

    /// <summary>The result a simulated step records: no data values, no settings.</summary>
    public static object Result(string type) => new { simulated = true, test = true, note = Simulated.TryGetValue(type, out var note) ? note : "Test run: simulated." };
}
