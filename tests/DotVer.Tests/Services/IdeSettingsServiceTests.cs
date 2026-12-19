using System.Text.Json;
using DotVer.Application;

namespace DotVer.Tests;

public sealed class IdeSettingsServiceTests
{
    [Fact]
    public void WriteVsCode_CreatesSettingsWithBothDotnetPathKeys()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var project = sandbox.CreateDirectory("project");

        var result = new IdeSettingsService().WriteVsCode(project, sdk);

        Assert.True(result.Created);
        Assert.Equal(Path.Combine(project, ".vscode", "settings.json"), result.FilePath);
        using var doc = JsonDocument.Parse(File.ReadAllText(result.FilePath));
        Assert.Equal(sdk.HostRoot, doc.RootElement.GetProperty("dotnet.dotnetPath").GetString());
        Assert.Equal(sdk.HostRoot, doc.RootElement.GetProperty("omnisharp.dotnetPath").GetString());
        Assert.Equal(["dotnet.dotnetPath", "omnisharp.dotnetPath"], result.KeysWritten);
    }

    [Fact]
    public void WriteVsCode_MergesIntoExistingSettingsAndKeepsOtherKeys()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var project = sandbox.CreateDirectory("project");
        var vscode = Directory.CreateDirectory(Path.Combine(project, ".vscode")).FullName;
        // VS Code writes JSONC: comments and trailing commas must not break the merge.
        File.WriteAllText(Path.Combine(vscode, "settings.json"), """
            {
              // keep me
              "editor.formatOnSave": true,
              "dotnet.dotnetPath": "C:/old/dotnet",
            }
            """);

        var result = new IdeSettingsService().WriteVsCode(project, sdk);

        Assert.False(result.Created);
        Assert.True(result.CommentsDropped);
        using var doc = JsonDocument.Parse(File.ReadAllText(result.FilePath));
        Assert.True(doc.RootElement.GetProperty("editor.formatOnSave").GetBoolean());
        Assert.Equal(sdk.HostRoot, doc.RootElement.GetProperty("dotnet.dotnetPath").GetString());
        Assert.Empty(Directory.EnumerateFiles(vscode, "*.tmp"));
    }

    [Fact]
    public void WriteVsCode_RefusesSymlinkedSettingsFile()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var project = sandbox.CreateDirectory("project");
        var vscode = Directory.CreateDirectory(Path.Combine(project, ".vscode")).FullName;
        var target = Path.Combine(sandbox.CreateDirectory("elsewhere"), "secret.json");
        File.WriteAllText(target, """{"token":"s3cr3t"}""");
        if (!SymlinkSupport.TryCreateFile(Path.Combine(vscode, "settings.json"), target))
        {
            return; // symlink creation needs a privilege this runner lacks
        }

        Assert.Throws<InvalidOperationException>(() => new IdeSettingsService().WriteVsCode(project, sdk));

        Assert.Equal("""{"token":"s3cr3t"}""", File.ReadAllText(target));
        Assert.NotNull(new FileInfo(Path.Combine(vscode, "settings.json")).LinkTarget);
    }

    [Fact]
    public void WriteVsCode_RefusesALinkedVsCodeDirectory()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var project = sandbox.CreateDirectory("project");
        // A repository can ship `.vscode` as a link to any directory of the victim.
        var elsewhere = sandbox.CreateDirectory("user-settings");
        const string original = """{"editor.fontSize":14}""";
        File.WriteAllText(Path.Combine(elsewhere, "settings.json"), original);
        if (!SymlinkSupport.TryCreateDirectory(Path.Combine(project, ".vscode"), elsewhere))
        {
            return; // symlink creation needs a privilege this runner lacks
        }

        var exception = Assert.Throws<InvalidOperationException>(() => new IdeSettingsService().WriteVsCode(project, sdk));

        Assert.Contains("link", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(original, File.ReadAllText(Path.Combine(elsewhere, "settings.json")));
        Assert.Empty(Directory.EnumerateFiles(elsewhere, "*.tmp"));
    }

    [Fact]
    public void WriteVsCode_KeepsTheModeOfAnExistingSettingsFile()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix permission bits only
        }

        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var project = sandbox.CreateDirectory("project");
        var vscode = Directory.CreateDirectory(Path.Combine(project, ".vscode")).FullName;
        var settings = Path.Combine(vscode, "settings.json");
        File.WriteAllText(settings, "{}");
        File.SetUnixFileMode(settings, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        new IdeSettingsService().WriteVsCode(project, sdk);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(settings));
    }

    [Fact]
    public void WriteVsCode_OnDuplicatePropertyNames_RefusesWithoutEchoingControlCharacters()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var project = sandbox.CreateDirectory("project");
        var vscode = Directory.CreateDirectory(Path.Combine(project, ".vscode")).FullName;
        const string content = """{"k\u001b]0;owned\u0007":1,"k\u001b]0;owned\u0007":2}""";
        File.WriteAllText(Path.Combine(vscode, "settings.json"), content);

        var exception = Assert.Throws<InvalidOperationException>(() => new IdeSettingsService().WriteVsCode(project, sdk));

        Assert.DoesNotContain(exception.Message, static c => char.IsControl(c));
        Assert.Equal(content, File.ReadAllText(Path.Combine(vscode, "settings.json")));
    }

    [Fact]
    public void WriteVsCode_RefusesSettingsThatAreNotAnObject()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var project = sandbox.CreateDirectory("project");
        var vscode = Directory.CreateDirectory(Path.Combine(project, ".vscode")).FullName;
        File.WriteAllText(Path.Combine(vscode, "settings.json"), "[1, 2]");

        Assert.Throws<InvalidOperationException>(() => new IdeSettingsService().WriteVsCode(project, sdk));

        Assert.Equal("[1, 2]", File.ReadAllText(Path.Combine(vscode, "settings.json")));
    }

    [Fact]
    public void WriteVsCode_RefusesIntermediateLinkedDirectoryUnderAnchor()
    {
        using var sandbox = new TestSandbox(TestPlatform.Windows);
        var sdk = sandbox.CreateSdkInstall("8.0.412", isManaged: true);
        var repo = sandbox.CreateDirectory("repo");
        var outside = sandbox.CreateDirectory("outside");
        var nestedOutside = Directory.CreateDirectory(Path.Combine(outside, "nested")).FullName;
        var linkedSub = Path.Combine(repo, "linked-sub");
        if (!SymlinkSupport.TryCreateDirectory(linkedSub, outside))
        {
            return; // symlink creation needs a privilege this runner lacks
        }

        var exception = Assert.Throws<InvalidOperationException>(
            () => new IdeSettingsService().WriteVsCode(Path.Combine("linked-sub", "nested"), sdk, repo));

        Assert.Contains("link", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(nestedOutside, ".vscode")));
    }
}
