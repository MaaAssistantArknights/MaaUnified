using MAAUnified.Platform;

namespace MAAUnified.Tests;

public sealed class MacNotificationPosterChainTests
{
    [Fact]
    public async Task ShowAsync_WhenModernBackendIsRejected_UsesTheLegacyBackend()
    {
        var modern = new FakePoster("user-notification-center", new NotificationAvailabilityStatus(true, string.Empty), throwOnShow: true);
        var legacy = new FakePoster(MacLegacyNotificationPoster.ProviderName, new NotificationAvailabilityStatus(true, string.Empty));
        using var chain = new MacNotificationPosterChain(modern, legacy);

        await chain.ShowAsync(new SystemNotificationRequest("title", "message"), CancellationToken.None);

        Assert.Equal(1, modern.ShowCallCount);
        Assert.Equal(1, legacy.ShowCallCount);
        Assert.Equal(MacLegacyNotificationPoster.ProviderName, chain.Capability.Provider);
    }

    [Fact]
    public async Task ShowAsync_WhenModernBackendSucceeds_DoesNotTouchTheLegacyBackend()
    {
        var modern = new FakePoster("user-notification-center", new NotificationAvailabilityStatus(true, string.Empty));
        var legacy = new FakePoster(MacLegacyNotificationPoster.ProviderName, new NotificationAvailabilityStatus(true, string.Empty));
        using var chain = new MacNotificationPosterChain(modern, legacy);

        await chain.ShowAsync(new SystemNotificationRequest("title", "message"), CancellationToken.None);

        Assert.Equal(1, modern.ShowCallCount);
        Assert.Equal(0, legacy.ShowCallCount);
        Assert.Equal("user-notification-center", chain.Capability.Provider);
    }

    [Fact]
    public async Task ShowAsync_WhenBothBackendsFail_Throws()
    {
        var modern = new FakePoster("user-notification-center", new NotificationAvailabilityStatus(true, string.Empty), throwOnShow: true);
        var legacy = new FakePoster(
            MacLegacyNotificationPoster.ProviderName,
            new NotificationAvailabilityStatus(true, string.Empty),
            throwOnShow: true);
        using var chain = new MacNotificationPosterChain(modern, legacy);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => chain.ShowAsync(new SystemNotificationRequest("title", "message"), CancellationToken.None));
    }

    [Fact]
    public async Task ShowAsync_WhenNoLegacyBackendExists_ThrowsForModernFailure()
    {
        var modern = new FakePoster("user-notification-center", new NotificationAvailabilityStatus(true, string.Empty), throwOnShow: true);
        using var chain = new MacNotificationPosterChain(modern, legacy: null);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => chain.ShowAsync(new SystemNotificationRequest("title", "message"), CancellationToken.None));
    }

    [Fact]
    public void GetAvailability_WhenModernIsRefusedButLegacyWorks_ReportsAvailable()
    {
        var modern = new FakePoster(
            "user-notification-center",
            new NotificationAvailabilityStatus(false, "macOS rejected the sender.", NotificationAvailabilityReason.BackendUnavailable));
        var legacy = new FakePoster(MacLegacyNotificationPoster.ProviderName, new NotificationAvailabilityStatus(true, string.Empty));
        using var chain = new MacNotificationPosterChain(modern, legacy);

        var availability = chain.GetAvailability();

        Assert.True(availability.IsAvailable);
        Assert.Contains("NSUserNotificationCenter", availability.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void GetAvailability_WhenEveryBackendIsRefused_ReportsUnavailable()
    {
        var modern = new FakePoster(
            "user-notification-center",
            new NotificationAvailabilityStatus(false, "modern refused.", NotificationAvailabilityReason.BackendUnavailable));
        var legacy = new FakePoster(
            MacLegacyNotificationPoster.ProviderName,
            new NotificationAvailabilityStatus(false, "legacy refused.", NotificationAvailabilityReason.BackendUnavailable));
        using var chain = new MacNotificationPosterChain(modern, legacy);

        var availability = chain.GetAvailability();

        Assert.False(availability.IsAvailable);
        Assert.Equal(NotificationAvailabilityReason.BackendUnavailable, availability.Reason);
        Assert.Contains("modern refused.", availability.Detail, StringComparison.Ordinal);
        Assert.Contains("legacy refused.", availability.Detail, StringComparison.Ordinal);
    }

    private sealed class FakePoster(
        string provider,
        NotificationAvailabilityStatus availability,
        bool throwOnShow = false) : INotificationPoster
    {
        public event EventHandler<NotificationActionActivatedEventArgs>? ActionActivated
        {
            add { }
            remove { }
        }

        public PlatformCapabilityStatus Capability => new(
            Supported: true,
            Message: "fake macOS poster",
            Provider: provider,
            HasFallback: true,
            FallbackMode: "command-or-in-app");

        public int ShowCallCount { get; private set; }

        public NotificationAvailabilityStatus GetAvailability() => availability;

        public Task ShowAsync(SystemNotificationRequest notification, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ShowCallCount++;
            if (throwOnShow)
            {
                throw new InvalidOperationException("macOS did not grant notification authorization.");
            }

            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}
