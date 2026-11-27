using MAAUnified.Compat.Runtime;

namespace MAAUnified.Tests;

public sealed class RuntimeLayoutOverrideTests
{
    [Fact]
    public void ResolveRuntimeBaseDirectory_WhenOverrideIsSet_UsesItInsteadOfTheAppBundleDefault()
    {
        var original = Environment.GetEnvironmentVariable(RuntimeLayout.RuntimeRootOverrideEnvironmentVariable);
        var overrideRoot = Path.Combine(Path.GetTempPath(), "maa-unified-runtime-override", Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable(RuntimeLayout.RuntimeRootOverrideEnvironmentVariable, overrideRoot);

            var executableBaseDirectory = Path.Combine(
                Path.GetTempPath(),
                "maa-unified-runtime-layout",
                Guid.NewGuid().ToString("N"),
                "MAAUnified.app",
                "Contents",
                "MacOS");
            var appSupportRoot = Path.Combine(Path.GetTempPath(), "maa-unified-app-support", Guid.NewGuid().ToString("N"));

            var resolved = RuntimeLayout.ResolveRuntimeBaseDirectory(executableBaseDirectory, appSupportRoot);

            Assert.Equal(Path.GetFullPath(overrideRoot), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable(RuntimeLayout.RuntimeRootOverrideEnvironmentVariable, original);
        }
    }

    [Fact]
    public void ResolveRuntimeBaseDirectory_WhenOverrideIsUnset_KeepsTheExistingLayoutRules()
    {
        var original = Environment.GetEnvironmentVariable(RuntimeLayout.RuntimeRootOverrideEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(RuntimeLayout.RuntimeRootOverrideEnvironmentVariable, null);
            var executableBaseDirectory = Path.Combine(
                Path.GetTempPath(),
                "maa-unified-runtime-layout",
                Guid.NewGuid().ToString("N"));

            var resolved = RuntimeLayout.ResolveRuntimeBaseDirectory(executableBaseDirectory);

            Assert.Equal(Path.GetFullPath(executableBaseDirectory), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable(RuntimeLayout.RuntimeRootOverrideEnvironmentVariable, original);
        }
    }
}
