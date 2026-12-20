namespace DotVer.Application;

public sealed class CiTemplateService : ICiTemplateService
{
    private readonly IEnvironmentContext _environment;

    public CiTemplateService(IEnvironmentContext environment)
    {
        _environment = environment;
    }

    public string Render(CiTemplateKind kind, bool includeAudit) => kind switch
    {
        CiTemplateKind.GitHubActions => RenderGitHubWorkflow(includeAudit),
        CiTemplateKind.DevContainer => RenderDevContainer(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported CI template kind.")
    };

    public CiTemplateResult Generate(CiTemplateKind kind, string? outputPath, bool includeAudit, bool force, bool writeFile)
    {
        var defaultRelative = kind switch
        {
            CiTemplateKind.GitHubActions => Path.Combine(".github", "workflows", "dotver.yml"),
            CiTemplateKind.DevContainer => Path.Combine(".devcontainer", "devcontainer.json"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported CI template kind.")
        };

        var destination = Path.GetFullPath(
            string.IsNullOrWhiteSpace(outputPath) ? defaultRelative : outputPath.Trim(),
            _environment.CurrentDirectory);
        var content = Render(kind, includeAudit);

        if (!writeFile)
        {
            return new CiTemplateResult(kind, destination, content, Written: false);
        }

        var parentDirectory = Path.GetDirectoryName(destination)!;
        if (Directory.Exists(parentDirectory))
        {
            GlobalJsonService.EnsureNoLinkedDirectories(parentDirectory, _environment.CurrentDirectory);
        }

        if (!force && (File.Exists(destination) || new FileInfo(destination).LinkTarget is not null))
        {
            throw new InvalidOperationException(
                $"'{TerminalText.Sanitize(destination)}' already exists; pass --force to overwrite it.");
        }

        Directory.CreateDirectory(parentDirectory);
        GlobalJsonService.EnsureNoLinkedDirectories(parentDirectory, _environment.CurrentDirectory);
        GlobalJsonService.WriteAtomically(destination, content);

        return new CiTemplateResult(kind, destination, content, Written: true);
    }

    private static string RenderGitHubWorkflow(bool includeAudit)
    {
        var auditInput = includeAudit ? "          audit: \"true\"\n" : string.Empty;
        return $$$"""
            name: dotnet

            on:
              push:
                branches: [main, master]
              pull_request:

            permissions:
              contents: read

            jobs:
              build:
                runs-on: ubuntu-latest
                steps:
                  - uses: actions/checkout@11d5960a326750d5838078e36cf38b85af677262 # v4.4.0

                  - name: Setup .NET with dotver
                    uses: stescobedo92/dotver@v0.6.1
                    env:
                      GH_TOKEN: ${{ github.token }}
                    with:
            {{{auditInput}}}          working-directory: "."

                  - name: Restore, build, and test
                    run: |
                      dotnet --info
                      dotnet test --configuration Release
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    private static string RenderDevContainer() =>
        """
        {
          "name": "dotver .NET DevContainer",
          "image": "mcr.microsoft.com/devcontainers/base:ubuntu",
          "features": {
            "ghcr.io/devcontainers/features/github-cli:1": {}
          },
          "postCreateCommand": "gh release download --repo stescobedo92/dotver --pattern dotver-linux-x64 --dir /tmp && gh attestation verify /tmp/dotver-linux-x64 --repo stescobedo92/dotver --signer-workflow stescobedo92/dotver/.github/workflows/release.yml && sudo install -m 755 /tmp/dotver-linux-x64 /usr/local/bin/dotver && rm -f /tmp/dotver-linux-x64 && dotver scan --ensure",
          "remoteEnv": {
            "PATH": "/home/vscode/.dotver/shims:${containerEnv:PATH}"
          }
        }
        """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
}
