using System;
using System.IO;
using Xunit;

namespace Youthnic.Desktop.Tests;

public class InstallerUpgradeConfigurationTests
{
    [Fact]
    public void SetupScript_KeepsStableIdentityAndOverwritesPreviousInstall()
    {
        var setupPath = FindRepositoryFile(Path.Combine("installer", "setup.iss"));
        var setup = File.ReadAllText(setupPath);

        // Inno Setup uses AppId to detect an existing installation. Changing it
        // would install a second copy instead of upgrading the current one.
        Assert.Contains("AppId={{7C3A9E10-4F1B-4E5A-9C2D-YPDESK001}", setup);
        Assert.Contains(@"DefaultDirName={autopf}\Youthnic\PackingDesk", setup);
        Assert.Contains("AppVersion={#AppVersion}", setup);

        // Both application payloads must overwrite the previous version's files.
        var overwriteFlags = setup.Split("Flags: ignoreversion recursesubdirs").Length - 1;
        Assert.Equal(2, overwriteFlags);
    }

    private static string FindRepositoryFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }

        throw new FileNotFoundException(
            $"Could not locate '{relativePath}' from '{AppContext.BaseDirectory}'.");
    }
}