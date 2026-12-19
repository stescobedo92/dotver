using DotVer.Domain;

namespace DotVer.Application;

public interface IIdeSettingsService
{
    /// <summary>Points the C# extensions of VS Code at <paramref name="sdk"/> through .vscode/settings.json in <paramref name="projectDirectory"/>.</summary>
    IdeSettingsResult WriteVsCode(string projectDirectory, SdkInstallation sdk);

    /// <summary>Like <see cref="WriteVsCode(string, SdkInstallation)"/>, checking intermediate directories back to <paramref name="anchorDirectory"/> for links.</summary>
    IdeSettingsResult WriteVsCode(string projectDirectory, SdkInstallation sdk, string? anchorDirectory) =>
        WriteVsCode(projectDirectory, sdk);
}
