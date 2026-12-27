using System.Text.Json;
using Verso.Application.Ingestion;
using Verso.Rendering.Binding;

namespace Verso.Application.Executions;

/// <summary>
/// Settings and rules of the Generate Excel step (ADR 0065): a list in the run's data becomes the rows of a new workbook (.xlsx), which is the run's current
/// document, so Folder output, Upload to SFTP, Send email, Deliver via API and Archive take it like any other document.
/// </summary>
public static class GenerateExcelStep
{
    public const string Success = "success";
    public const string Failed = "failed";
    public const string DefaultSheetName = "Data";

    public static string Text(JsonElement config, string name) => UploadSftpStep.Text(config, name);

    public static string List(JsonElement config) => Text(config, "list");

    public static string Columns(JsonElement config) => Text(config, "columns");

    /// <summary>Where the workbook's look comes from: <c>columns</c> (the default and every step saved before ADR 0078) or <c>template</c>, a workbook designed in Excel.</summary>
    public const string SourceColumns = "columns";
    public const string SourceTemplate = "template";

    public static bool FromTemplate(JsonElement config) => Text(config, "source") == SourceTemplate;

    /// <summary>The key of the Excel template to fill.</summary>
    public static string Template(JsonElement config) => Text(config, "template");

    public static string SheetName(JsonElement config) => Text(config, "sheetName") is { Length: > 0 } name ? name : DefaultSheetName;

    /// <summary>The problems that can be found without data: field and message. The shapes and lengths are checked by the schema.</summary>
    public static IEnumerable<(string Field, string Message)> Check(JsonElement config)
    {
        if (FromTemplate(config))
        {
            yield break; // the template itself is checked by the graph validator; the list and columns are not used
        }

        if (!DataPath.IsValid(List(config)))
        {
            yield return ("list", "Type the data path of the list, such as transactions or account.entries.");
        }

        if (ExcelRows.ParseColumns(Columns(config)).Problem is { } columns)
        {
            yield return ("columns", columns);
        }

        if (ExcelWorkbookWriter.ValidateSheetName(SheetName(config)) is { } sheet)
        {
            yield return ("sheetName", sheet);
        }
    }
}

/// <summary>
/// Settings and rules of the Add rows to Excel step (ADR 0065): rows from a list in the run's data are added below the last row of the first sheet of a
/// workbook in a local location the administrator configured (<c>FileOutput:Locations</c>, as Folder output and Write metadata file), or the workbook is
/// created when it isn't there and the step says so. Nothing here holds a data value or a folder path.
/// </summary>
public static class AppendExcelStep
{
    public const string Saved = "saved";
    public const string Failed = "failed";
    public const string IfMissingCreate = "create";
    public const string IfMissingFail = "fail";

    /// <summary>The workbook is read whole into memory to be rewritten: the most it can be.</summary>
    public const long MaxFileBytes = 25L * 1024 * 1024;

    public static readonly IReadOnlyDictionary<string, string> IfMissing = new Dictionary<string, string>
    {
        [IfMissingCreate] = "Create the file",
        [IfMissingFail] = "Fail",
    };

    public static string Text(JsonElement config, string name) => UploadSftpStep.Text(config, name);

    public static string Location(JsonElement config) => Text(config, "location");

    /// <summary>The sub-folder as stored, without a leading or trailing <c>/</c>.</summary>
    public static string SubFolder(JsonElement config) => Text(config, "folder").Trim('/');

    public static bool CreateWhenMissing(JsonElement config) => Text(config, "ifMissing") != IfMissingFail;

    /// <summary>Why the file-name template can't be used, or null. It is required and ends in <c>.xlsx</c>; the rest follows Upload to SFTP.</summary>
    public static string? ValidateFileNameTemplate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return "Type the name of the Excel file, such as ledger.xlsx.";
        }

        return !template.Trim().EndsWith(ExcelWorkbook.Extension, StringComparison.OrdinalIgnoreCase)
            ? "The file name must end in .xlsx."
            : UploadSftpStep.ValidateFileNameTemplate(template);
    }

    /// <summary>The file name for this run (see <see cref="UploadSftpStep.ResolveFileName"/>), ending in <c>.xlsx</c>; issues are coded <c>excel.*</c>.</summary>
    public static (string? Name, IReadOnlyList<object> Issues) ResolveFileName(string template, JsonElement data)
    {
        var (name, issues) = UploadSftpStep.ResolveFileName(template, data, "", "excel");
        if (name is not null && !name.EndsWith(ExcelWorkbook.Extension, StringComparison.OrdinalIgnoreCase))
        {
            return (null, [new { code = "excel.file_name_invalid", message = "The file name must end in .xlsx.", field = "fileName" }]);
        }

        return (name, issues);
    }

    /// <summary>The problems that can be found without data: field and message. The shapes and lengths are checked by the schema.</summary>
    public static IEnumerable<(string Field, string Message)> Check(JsonElement config)
    {
        if (!PrintQueues.IsValidKey(Location(config)))
        {
            yield return ("location", "Type the key of a folder location (lower-case letters, digits and hyphens), as the administrator configured it.");
        }

        if (!MetadataFileStep.IsValidSubFolder(SubFolder(config)))
        {
            yield return ("folder", "The sub-folder is made of plain folder names such as ledgers/2026: no '..', no name starting with '.' or '~'.");
        }

        if (ValidateFileNameTemplate(Text(config, "fileName")) is { } name)
        {
            yield return ("fileName", name);
        }

        if (!DataPath.IsValid(GenerateExcelStep.List(config)))
        {
            yield return ("list", "Type the data path of the list, such as transactions or account.entries.");
        }

        if (ExcelRows.ParseColumns(GenerateExcelStep.Columns(config)).Problem is { } columns)
        {
            yield return ("columns", columns);
        }

        if (ExcelWorkbookWriter.ValidateSheetName(GenerateExcelStep.SheetName(config)) is { } sheet)
        {
            yield return ("sheetName", sheet);
        }
    }
}

/// <summary>Verso's own wording for the unknown outcome of a workbook update (never the file system's).</summary>
public static class ExcelMessages
{
    public const string OutcomeUnknown = "The workbook was being put in place when the step failed, so the rows may or may not be in the file. They are not added again automatically: open the file and check, then run the step again if the rows aren't there.";
}
