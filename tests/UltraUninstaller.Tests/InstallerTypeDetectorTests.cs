using UltraUninstaller.Core.Models;
using UltraUninstaller.Core.Services;

namespace UltraUninstaller.Tests;

public class InstallerTypeDetectorTests
{
    private static InstalledApp MakeApp(
        string keyName = "MyApp",
        string? uninstall = null,
        string? quiet = null,
        string? installLocation = @"C:\Program Files\MyApp",
        bool looksLikeMsi = false,
        InstallerKind kind = InstallerKind.Unknown) => new()
        {
            RegistryKeyName = keyName,
            Scope = RegistryScope.LocalMachine64,
            DisplayName = "MyApp",
            UninstallString = uninstall,
            QuietUninstallString = quiet,
            InstallLocation = installLocation,
            LooksLikeMsi = looksLikeMsi,
            FullRegistryPath = $@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{keyName}",
            DetectedInstallerKind = kind,
        };

    [Fact]
    public void Detect_RecognizesCommonInstallers()
    {
        Assert.Equal(InstallerKind.Msi, InstallerTypeDetector.Detect(MakeApp(keyName: "{12345678-1234-1234-1234-123456789012}", looksLikeMsi: true)));
        Assert.Equal(InstallerKind.InnoSetup, InstallerTypeDetector.Detect(MakeApp(uninstall: "\"C:\\App\\unins000.exe\"")));
        Assert.Equal(InstallerKind.NsisSetup, InstallerTypeDetector.Detect(MakeApp(uninstall: "\"C:\\App\\uninstall.exe\"")));
        Assert.Equal(InstallerKind.Squirrel, InstallerTypeDetector.Detect(MakeApp(uninstall: "\"C:\\App\\Update.exe\" --uninstall")));
        Assert.Equal(InstallerKind.InstallShield, InstallerTypeDetector.Detect(MakeApp(uninstall: "\"C:\\Program Files\\InstallShield Installation Information\\{ABC}\\setup.exe\"")));
        Assert.Equal(InstallerKind.Msix, InstallerTypeDetector.Detect(MakeApp(kind: InstallerKind.Msix)));
    }

    [Fact]
    public void BuildSilentCommand_PrefersQuietUninstallString_WithoutInferredFlag()
    {
        var app = MakeApp(
            uninstall: "\"C:\\App\\unins000.exe\"",
            quiet: "\"C:\\App\\unins000.exe\" /VERYSILENT");

        var cmd = InstallerTypeDetector.BuildSilentCommand(app);

        Assert.NotNull(cmd);
        Assert.Equal(@"C:\App\unins000.exe", cmd.FileName);
        Assert.Equal("/VERYSILENT", cmd.Arguments);
        Assert.False(cmd.UsedInferredSwitch);
    }

    [Fact]
    public void BuildSilentCommand_AppendsSwitchAndMarksUsedInferredSwitch()
    {
        var app = MakeApp(uninstall: "\"C:\\App\\uninstall.exe\"");

        var cmd = InstallerTypeDetector.BuildSilentCommand(app);

        Assert.NotNull(cmd);
        Assert.Equal(InstallerKind.NsisSetup, cmd.Kind);
        Assert.Equal("/S", cmd.Arguments);
        Assert.True(cmd.UsedInferredSwitch);
    }

    [Fact]
    public void BuildSilentCommand_RewritesMsiInstallSwitchToUninstall()
    {
        var app = MakeApp(
            keyName: "{12345678-1234-1234-1234-123456789012}",
            uninstall: "MsiExec.exe /I{12345678-1234-1234-1234-123456789012}",
            looksLikeMsi: true);

        var cmd = InstallerTypeDetector.BuildSilentCommand(app);

        Assert.NotNull(cmd);
        Assert.Equal("msiexec.exe", cmd.FileName);
        Assert.Contains("/x {12345678-1234-1234-1234-123456789012}", cmd.Arguments, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/quiet", cmd.Arguments, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SplitCommandLine_HandlesQuotedPath()
    {
        var (file, args) = InstallerTypeDetector.SplitCommandLine("\"C:\\Program Files\\My App\\uninstall.exe\" /S /norestart");
        Assert.Equal(@"C:\Program Files\My App\uninstall.exe", file);
        Assert.Equal("/S /norestart", args);
    }

    [Fact]
    public void SplitCommandLine_UnquotedMissingPathWithSpaces_SplitsAtExeExtension()
    {
        var (file, args) = InstallerTypeDetector.SplitCommandLine(@"C:\Program Files\NonExistent App 999\uninstall.exe /S");
        Assert.Equal(@"C:\Program Files\NonExistent App 999\uninstall.exe", file);
        Assert.Equal("/S", args);
    }
}
