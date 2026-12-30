using Xunit;
using Youthnic.Desktop.Services;

namespace Youthnic.Desktop.Tests;

public class UpdateCheckerExitGateTests
{
    [Fact]
    public async Task LaunchInstallerAndExitAsync_AuthorizerDenies_DoesNotLaunch()
    {
        var original = UpdateChecker.ExitAuthorizer;
        try
        {
            var calledWithReason = string.Empty;
            UpdateChecker.ExitAuthorizer = reason =>
            {
                calledWithReason = reason;
                return Task.FromResult(false);
            };

            var launched = await UpdateChecker.LaunchInstallerAndExitAsync(
                @"Z:\definitely-not-a-real-installer.exe",
                "test update");

            Assert.False(launched);
            Assert.Equal("test update", calledWithReason);
        }
        finally
        {
            UpdateChecker.ExitAuthorizer = original;
        }
    }
}