using Microsoft.Extensions.Options;
using Verso.Application.Executions;

namespace Verso.Infrastructure.Ingestion;

/// <summary>One local location of the Write metadata file step: a display name and the folder as the Worker's server sees it.</summary>
public sealed class FileOutputLocation
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}

/// <summary>Configuration section <c>FileOutput</c> (Worker): the local locations the administrator allows, by key. Authors in the designer only name a key (ADR 0046).</summary>
public sealed class FileOutputOptions
{
    public const string Section = "FileOutput";

    public Dictionary<string, FileOutputLocation> Locations { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Writes a metadata file into a configured location (ADR 0046): to a temporary dot-file, size checked, then renamed. The folder must already exist, the
/// sub-folder must stay inside the location and no folder below the location may be a link or junction. The Worker's service account needs Modify on the
/// location; no credentials are stored. Messages name the location key, never a path.
/// </summary>
public sealed class LocalMetadataFolderWriter(IOptions<FileOutputOptions> options) : IMetadataFolderWriter
{
    public async Task<bool> WriteAsync(MetadataFileWrite write, CancellationToken ct)
    {
        if (!options.Value.Locations.TryGetValue(write.Location, out var location) || string.IsNullOrWhiteSpace(location.Path))
        {
            throw new MetadataFileException("file.location_unknown", $"The local location '{write.Location}' isn't set up on this server (FileOutput:Locations).", retryable: false);
        }

        if (!MetadataFileStep.IsValidSubFolder(write.SubFolder) || !UploadSftpStep.IsValidFileName(write.FileName) || !UploadSftpStep.IsValidFileName(write.TempName.TrimStart('.')))
        {
            throw new MetadataFileException("file.path_not_allowed", "The folder or file name isn't allowed.", retryable: false);
        }

        var folder = ResolveFolder(write.Location, location.Path, write.SubFolder);
        var temp = Path.Combine(folder, write.TempName);
        var target = Path.Combine(folder, write.FileName);

        var replaced = false;
        try
        {
            await File.WriteAllBytesAsync(temp, write.Content, ct);
            if (new FileInfo(temp).Length != write.Content.LongLength)
            {
                throw new IOException("size mismatch");
            }

            replaced = File.Exists(target);
        }
        catch (UnauthorizedAccessException ex)
        {
            TryDelete(temp);
            throw new MetadataFileException("file.permission_denied", $"The Worker may not write to the local location '{write.Location}'.", retryable: false, inner: ex);
        }
        catch (IOException ex)
        {
            TryDelete(temp);
            throw new MetadataFileException("file.unavailable", $"The folder of local location '{write.Location}' can't be written to.", retryable: true, inner: ex);
        }

        try
        {
            File.Move(temp, target, overwrite: write.Overwrite);
        }
        catch (IOException) when (!write.Overwrite && File.Exists(target) && File.Exists(temp))
        {
            // The file system refused to replace: nothing changed under the final name. Remove our temporary file.
            TryDelete(temp);
            throw new MetadataFileException("file.exists", "A file with this name is already in the folder.", retryable: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The rename was sent: the file may or may not be in place (ADR 0046, section 5).
            throw new MetadataFileException("metadata.outcome_unknown", MetadataMessages.OutcomeUnknown, retryable: false, outcomeUnknown: true, inner: ex);
        }

        return write.Overwrite && replaced;
    }

    /// <summary>The folder to write in: inside the location, existing, and no link or junction below the location.</summary>
    private static string ResolveFolder(string key, string root, string subFolder)
    {
        string rootFull;
        try
        {
            rootFull = Path.GetFullPath(root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new MetadataFileException("file.folder_not_found", $"The folder of local location '{key}' doesn't exist.", retryable: false, inner: ex);
        }

        if (!Directory.Exists(rootFull))
        {
            throw new MetadataFileException("file.folder_not_found", $"The folder of local location '{key}' doesn't exist.", retryable: false);
        }

        var current = rootFull;
        foreach (var segment in string.IsNullOrEmpty(subFolder) ? [] : subFolder.Split('/'))
        {
            current = Path.Combine(current, segment);
            var info = new DirectoryInfo(current);
            if (!info.Exists)
            {
                throw new MetadataFileException("file.folder_not_found", $"The sub-folder in local location '{key}' doesn't exist.", retryable: false);
            }

            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new MetadataFileException("file.path_not_allowed", $"A folder below local location '{key}' is a link and can't be used.", retryable: false);
            }
        }

        var full = Path.GetFullPath(current);
        var prefix = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!(full + Path.DirectorySeparatorChar).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new MetadataFileException("file.path_not_allowed", "The folder isn't inside the location.", retryable: false);
        }

        return full;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the next attempt overwrites the same temporary name.
        }
    }
}
