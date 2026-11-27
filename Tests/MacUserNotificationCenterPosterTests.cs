using MAAUnified.Platform;

namespace MAAUnified.Tests;

public sealed class MacUserNotificationCenterPosterTests
{
    [Fact]
    public void TryCreate_OnNonMacHosts_ReturnsFalse()
    {
        if (OperatingSystem.IsMacOS())
        {
            // The test host runs outside an application bundle, so macOS refuses the
            // backend there as well; native coverage lives in the platform smoke run.
            return;
        }

        Assert.False(MacUserNotificationCenterPoster.TryCreate(out var poster));
        Assert.Null(poster);
    }

    [Fact]
    public void Capability_ReportsTheUserNotificationCenterProvider()
    {
        using var poster = new MacUserNotificationCenterPoster(new FakeBridge(Authorized));

        Assert.Equal(MacUserNotificationCenterPoster.ProviderName, poster.Capability.Provider);
        Assert.True(poster.Capability.Supported);
        Assert.True(poster.Capability.HasFallback);
        Assert.Equal("command-or-in-app", poster.Capability.FallbackMode);
    }

    [Fact]
    public void GetAvailability_ForwardsTheBridgeStatus()
    {
        var bridge = new FakeBridge(new NotificationAvailabilityStatus(
            false,
            "macOS did not grant notification authorization: Notifications are not allowed for this application.",
            NotificationAvailabilityReason.BackendUnavailable));
        using var poster = new MacUserNotificationCenterPoster(bridge);

        var availability = poster.GetAvailability();

        Assert.False(availability.IsAvailable);
        Assert.Equal(NotificationAvailabilityReason.BackendUnavailable, availability.Reason);
        Assert.Contains("notification authorization", availability.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShowAsync_ForwardsTitleAndMessageToTheBridge()
    {
        var bridge = new FakeBridge(Authorized);
        using var poster = new MacUserNotificationCenterPoster(bridge);

        await poster.ShowAsync(new SystemNotificationRequest("title", "message"), CancellationToken.None);

        Assert.Equal(("title", "message"), bridge.LastPost);
        Assert.Equal(1, bridge.ShowCount);
    }

    [Fact]
    public async Task DesktopNotificationService_WhenMacBackendIsRefused_SkipsTheNativePosterAndFallsBack()
    {
        var bridge = new FakeBridge(new NotificationAvailabilityStatus(
            false,
            "macOS did not grant notification authorization: Notifications are not allowed for this application.",
            NotificationAvailabilityReason.BackendUnavailable));
        using var poster = new MacUserNotificationCenterPoster(bridge);
        using var service = new DesktopNotificationService(poster);

        var result = await service.NotifyAsync("title", "message");

        Assert.True(result.Success);
        Assert.True(result.UsedFallback);
        Assert.Equal(PlatformErrorCodes.NotificationFallback, result.ErrorCode);
        Assert.Contains("notification authorization", result.Message, StringComparison.Ordinal);
        Assert.Equal(0, bridge.ShowCount);
    }

    private static NotificationAvailabilityStatus Authorized => new(true, string.Empty);

    private sealed class FakeBridge(NotificationAvailabilityStatus availability) : IMacNotificationCenterBridge
    {
        public (string Title, string Message)? LastPost { get; private set; }

        public int ShowCount { get; private set; }

        public NotificationAvailabilityStatus GetAvailability() => availability;

        public Task ShowAsync(string title, string message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastPost = (title, message);
            ShowCount++;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}
