using DotVer.Application;

namespace DotVer.Tests;

public sealed class CiTemplateServiceTests
{
    [Fact]
    public void Generate_GitHubAndDevContainer_WritesAtomicallyAndRespectsForce()
    {
        using var sandbox = new TestSandbox(TestPlatform.Linux);
        var environment = sandbox.CreateEnvironment();
        var service = new CiTemplateService(environment);

        var workflow = service.Generate(CiTemplateKind.GitHubActions, outputPath: null, includeAudit: true, force: false, writeFile: true);
        Assert.True(workflow.Written);
        Assert.True(File.Exists(workflow.FilePath));
        Assert.Contains("uses: stescobedo92/dotver@v0.6.0", workflow.Content, StringComparison.Ordinal);
        Assert.Contains("audit: \"true\"", workflow.Content, StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(
            () => service.Generate(CiTemplateKind.GitHubActions, outputPath: null, includeAudit: false, force: false, writeFile: true));

        var overwritten = service.Generate(CiTemplateKind.GitHubActions, outputPath: null, includeAudit: false, force: true, writeFile: true);
        Assert.True(overwritten.Written);

        var devcontainer = service.Generate(CiTemplateKind.DevContainer, outputPath: null, includeAudit: false, force: false, writeFile: true);
        Assert.True(File.Exists(devcontainer.FilePath));
        Assert.Contains("gh attestation verify", devcontainer.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void RepositoryActionYml_ExistsAndDoesNotInterpolateInputsInsideRunBlocks()
    {
        var cursor = new DirectoryInfo(AppContext.BaseDirectory);
        string? actionPath = null;
        while (cursor is not null)
        {
            var candidate = Path.Combine(cursor.FullName, "action.yml");
            if (File.Exists(candidate))
            {
                actionPath = candidate;
                break;
            }

            cursor = cursor.Parent;
        }

        Assert.NotNull(actionPath);
        var content = File.ReadAllText(actionPath!);
        Assert.Contains("using: composite", content, StringComparison.Ordinal);

        var inRunBlock = false;
        foreach (var line in content.Split('\n'))
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("run: |", StringComparison.Ordinal))
            {
                inRunBlock = true;
                continue;
            }

            if (trimmed.StartsWith("- name:", StringComparison.Ordinal) || trimmed.StartsWith("env:", StringComparison.Ordinal))
            {
                inRunBlock = false;
            }

            if (inRunBlock)
            {
                Assert.DoesNotContain("${{ inputs.", line, StringComparison.Ordinal);
            }
        }
    }
}
