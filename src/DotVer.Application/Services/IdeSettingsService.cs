using System.Text.Json;
using System.Text.Json.Nodes;
using DotVer.Domain;

namespace DotVer.Application;

/// <summary>
/// Shims only reach terminals; editors start from the desktop and use the
/// system dotnet. VS Code (C# Dev Kit and OmniSharp) reads the SDK host
/// directory from settings.json, so that is what gets written here.
/// </summary>
public sealed class IdeSettingsService : IIdeSettingsService
{
    private const long MaxSettingsBytes = 1024 * 1024;

    // VS Code writes JSONC; the strict pass only detects comments so the user
    // can be told they were not preserved (JsonNode cannot round-trip them).
    // Neither pass accepts a repeated property name: the mutable JSON tree
    // would throw on it with the name echoed verbatim, and writing the file
    // back would silently keep only one of the duplicates.
    private static readonly JsonDocumentOptions LenientOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false
    };

    private static readonly JsonDocumentOptions StrictOptions = new()
    {
        CommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private static readonly string[] Keys = ["dotnet.dotnetPath", "omnisharp.dotnetPath"];

    public IdeSettingsResult WriteVsCode(string projectDirectory, SdkInstallation sdk) =>
        WriteVsCode(projectDirectory, sdk, anchorDirectory: null);

    public IdeSettingsResult WriteVsCode(string projectDirectory, SdkInstallation sdk, string? anchorDirectory)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var directory = anchorDirectory is null
            ? Path.GetFullPath(projectDirectory)
            : Path.GetFullPath(projectDirectory, anchorDirectory);
        if (!Directory.Exists(directory))
        {
            throw new InvalidOperationException($"Directory '{TerminalText.Sanitize(directory)}' does not exist.");
        }

        GlobalJsonService.EnsureNoLinkedDirectories(directory, anchorDirectory);

        var vscodeDirectory = Path.Combine(directory, ".vscode");
        var target = Path.Combine(vscodeDirectory, "settings.json");

        // `.vscode` comes from the (possibly cloned) project: a link or junction
        // there would move both the read and the rewrite into whatever directory
        // it names, e.g. the user's global editor settings.
        var vscodeInfo = new DirectoryInfo(vscodeDirectory);
        if (vscodeInfo.LinkTarget is not null ||
            (vscodeInfo.Exists && (vscodeInfo.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new InvalidOperationException(
                $"'{TerminalText.Sanitize(vscodeDirectory)}' is a symbolic link or junction; refusing to write settings through it.");
        }

        var root = new JsonObject();
        var created = true;
        var commentsDropped = false;
        if (File.Exists(target) || new FileInfo(target).LinkTarget is not null)
        {
            created = false;
            root = ReadExisting(target, out commentsDropped);
        }

        foreach (var key in Keys)
        {
            root[key] = sdk.HostRoot;
        }

        Directory.CreateDirectory(vscodeDirectory);
        GlobalJsonService.WriteAtomically(target, root.ToJsonString(WriteOptions) + Environment.NewLine);
        return new IdeSettingsResult(target, created, Keys, commentsDropped, sdk.HostRoot);
    }

    private static JsonObject ReadExisting(string target, out bool commentsDropped)
    {
        // The project directory may be a cloned repository: never follow a
        // link and never read more than a settings file could reasonably be.
        byte[]? bytes;
        using (var stream = GlobalJsonService.OpenRegularFile(target)
                            ?? throw new InvalidOperationException($"'{TerminalText.Sanitize(target)}' is a symbolic link or not a regular file; refusing to modify it."))
        {
            bytes = GlobalJsonService.ReadBounded(stream, MaxSettingsBytes);
        }

        if (bytes is null)
        {
            throw new InvalidOperationException($"'{TerminalText.Sanitize(target)}' exceeds the {MaxSettingsBytes}-byte limit; refusing to modify it.");
        }

        var payload = GlobalJsonService.StripUtf8Bom(bytes);
        commentsDropped = false;
        try
        {
            using var strict = JsonDocument.Parse(payload, StrictOptions);
        }
        catch (JsonException)
        {
            commentsDropped = true;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(payload.Span, documentOptions: LenientOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"'{TerminalText.Sanitize(target)}' is not valid JSON or repeats a property name; refusing to overwrite it. {TerminalText.Sanitize(exception.Message)}",
                exception);
        }

        return node as JsonObject
            ?? throw new InvalidOperationException($"'{TerminalText.Sanitize(target)}' does not contain a JSON object; refusing to overwrite it.");
    }
}
