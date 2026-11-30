using UltraUninstaller.Core.Services;

namespace UltraUninstaller.Tests;

public class PathSafetyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void IsProtected_ReturnsTrue_ForEmptyOrWhitespace(string? path)
    {
        Assert.True(PathSafety.IsProtected(path));
    }

    [Fact]
    public void IsProtected_ReturnsTrue_ForDriveRootAndSystemFolders()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var root = Path.GetPathRoot(windows)!;

        Assert.True(PathSafety.IsProtected(root));
        Assert.True(PathSafety.IsProtected(windows));
        Assert.True(PathSafety.IsProtected(Path.Combine(windows, "System32")));
        Assert.True(PathSafety.IsProtected(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));
        Assert.True(PathSafety.IsProtected(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)));
        Assert.True(PathSafety.IsProtected(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
    }

    [Fact]
    public void IsProtected_ReturnsFalse_ForSpecificAppSubfolder()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var appFolder = Path.Combine(programFiles, "SomeSpecificThirdPartyApp");

        Assert.False(PathSafety.IsProtected(appFolder));
    }

    [Fact]
    public void IsSameOrInside_MatchesExactAndNestedPathsOnly()
    {
        Assert.True(PathSafety.IsSameOrInside(@"C:\Program Files\MyApp", @"C:\Program Files\MyApp"));
        Assert.True(PathSafety.IsSameOrInside(@"C:\Program Files\MyApp\bin\app.exe", @"C:\Program Files\MyApp"));
        Assert.False(PathSafety.IsSameOrInside(@"C:\Program Files\MyApp2", @"C:\Program Files\MyApp"));
    }
}
