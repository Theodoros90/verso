using System.Text.Json;

namespace Verso.Application.Executions;

/// <summary>
/// Settings and rules of the Folder output step (ADR 0059): the run's current document (PDF, DOCX or HTML email) saved as one file in a local location the
/// administrator configured (<c>FileOutput:Locations</c>, the same list as Write metadata file). The file name template, the sub-folder and the location key
/// follow the rules of Upload to SFTP and Write metadata file. Nothing here ever holds a data value or a folder path.
/// </summary>
public static class FolderOutputStep
{
    public const string Saved = "saved";
    public const string Failed = "failed";

    /// <summary>A location key as typed in the step (the same shape as a print queue key).</summary>
    public const string LocationKeyPattern = PrintQueues.KeyPattern;

    public static string Text(JsonElement config, string name) => UploadSftpStep.Text(config, name);

    public static string Location(JsonElement config) => Text(config, "location");

    /// <summary>The sub-folder as stored, without a leading or trailing <c>/</c>.</summary>
    public static string SubFolder(JsonElement config) => Text(config, "folder").Trim('/');

    public static bool Overwrite(JsonElement config) => UploadSftpStep.Overwrite(config);

    /// <summary>Why the file-name template can't be used, or null. Empty is fine (the document's own name).</summary>
    public static string? ValidateFileNameTemplate(string? template) => UploadSftpStep.ValidateFileNameTemplate(template);

    /// <summary>The file name for this run (see <see cref="UploadSftpStep.ResolveFileName"/>); issues are coded <c>folder.*</c>.</summary>
    public static (string? Name, IReadOnlyList<object> Issues) ResolveFileName(string template, JsonElement data, string documentFileName) =>
        UploadSftpStep.ResolveFileName(template, data, documentFileName, "folder");
}

/// <summary>Verso's own wording for the unknown outcome of a saved file (never the file system's).</summary>
public static class FolderOutputMessages
{
    public const string OutcomeUnknown = "The file was being put in place when the step failed, so it may or may not be in the folder. It is not saved again automatically: check the folder, then run the step again if it isn't there.";
}
