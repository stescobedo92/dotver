namespace DotVer.Application;

public enum CiTemplateKind
{
    GitHubActions,
    DevContainer
}

public sealed record CiTemplateResult(CiTemplateKind Kind, string FilePath, string Content, bool Written);

public interface ICiTemplateService
{
    string Render(CiTemplateKind kind, bool includeAudit);

    CiTemplateResult Generate(CiTemplateKind kind, string? outputPath, bool includeAudit, bool force, bool writeFile);
}
