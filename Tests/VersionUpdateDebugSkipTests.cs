using MAAUnified.Application.Services.VersionUpdate;

namespace MAAUnified.Tests;

public sealed class VersionUpdateDebugSkipTests
{
    [Theory]
    [InlineData("1.0.0-DEBUG")]
    [InlineData("DEBUG_VERSION")]
    [InlineData("v1.2.3-45-gabcdef12")]
    public void ShouldSkipUpdateCheckForDebugVersion_DevelopmentVersions_ReturnsTrue(string version)
    {
        Assert.True(AppUpdateWorkflowService.ShouldSkipUpdateCheckForDebugVersion(version));
    }

    [Theory]
    [InlineData("v6.22.0")]
    [InlineData("1.0.0")]
    [InlineData("1.0.0-pre-alpha")]
    [InlineData("")]
    public void ShouldSkipUpdateCheckForDebugVersion_ReleaseVersions_ReturnsFalse(string version)
    {
        Assert.False(AppUpdateWorkflowService.ShouldSkipUpdateCheckForDebugVersion(version));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("TRUE")]
    [InlineData(" true ")]
    public void IsTruthy_EnabledValues_ReturnsTrue(string value)
    {
        Assert.True(AppUpdateWorkflowService.IsTruthy(value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("false")]
    [InlineData("no")]
    public void IsTruthy_DisabledValues_ReturnsFalse(string? value)
    {
        Assert.False(AppUpdateWorkflowService.IsTruthy(value));
    }

    [Fact]
    public void IsUpdateCheckDisabledByEnvironment_ReadsTheEnvironmentVariable()
    {
        var original = Environment.GetEnvironmentVariable(AppUpdateWorkflowService.SkipUpdateCheckEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(AppUpdateWorkflowService.SkipUpdateCheckEnvironmentVariable, "1");
            Assert.True(AppUpdateWorkflowService.IsUpdateCheckDisabledByEnvironment());

            Environment.SetEnvironmentVariable(AppUpdateWorkflowService.SkipUpdateCheckEnvironmentVariable, null);
            Assert.False(AppUpdateWorkflowService.IsUpdateCheckDisabledByEnvironment());
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppUpdateWorkflowService.SkipUpdateCheckEnvironmentVariable, original);
        }
    }
}
