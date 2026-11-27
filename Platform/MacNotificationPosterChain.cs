using System.Diagnostics.CodeAnalysis;

namespace MAAUnified.Platform;

/// <summary>
/// macOS poster that tries <c>UNUserNotificationCenter</c> first and falls back to the
/// deprecated <c>NSUserNotificationCenter</c> API when the modern framework rejects the
/// sender, which is what happens for unsigned and ad-hoc signed builds.
/// </summary>
/// <remarks>
/// The modern backend can be created successfully and only reports the rejection when the
/// first notification is authorized, so the decision cannot be made at construction time:
/// this poster keeps both backends and walks the chain per notification.
/// </remarks>
internal sealed class MacNotificationPosterChain : INotificationPoster
{
    private readonly INotificationPoster _modern;
    private readonly INotificationPoster? _legacy;
    private INotificationPoster _lastUsed;

    internal MacNotificationPosterChain(INotificationPoster modern, INotificationPoster? legacy)
    {
        _modern = modern;
        _legacy = legacy;
        _lastUsed = modern;
    }

    public event EventHandler<NotificationActionActivatedEventArgs>? ActionActivated
    {
        add => _modern.ActionActivated += value;
        remove => _modern.ActionActivated -= value;
    }

    public PlatformCapabilityStatus Capability => _lastUsed.Capability;

    /// <summary>
    /// Creates the chain when at least one macOS backend is available.
    /// </summary>
    public static bool TryCreate([NotNullWhen(true)] out MacNotificationPosterChain? poster)
    {
        poster = null;
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        if (!MacUserNotificationCenterPoster.TryCreate(out var modern))
        {
            // Without a modern backend the legacy API is the only native option left.
            return false;
        }

        _ = MacLegacyNotificationPoster.TryCreate(out var legacy);
        poster = new MacNotificationPosterChain(modern, legacy);
        return true;
    }

    public NotificationAvailabilityStatus GetAvailability()
    {
        var modern = _modern.GetAvailability();
        if (modern.IsAvailable || _legacy is null)
        {
            return modern;
        }

        var legacy = _legacy.GetAvailability();
        if (legacy.IsAvailable)
        {
            return new NotificationAvailabilityStatus(
                true,
                "The modern macOS notification backend was rejected; using NSUserNotificationCenter.",
                NotificationAvailabilityReason.None);
        }

        return new NotificationAvailabilityStatus(
            false,
            $"{modern.Detail} {legacy.Detail}".Trim(),
            NotificationAvailabilityReason.BackendUnavailable);
    }

    public async Task ShowAsync(SystemNotificationRequest notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        cancellationToken.ThrowIfCancellationRequested();

        var modernAvailability = _modern.GetAvailability();
        if (modernAvailability.IsAvailable)
        {
            try
            {
                await _modern.ShowAsync(notification, cancellationToken).ConfigureAwait(false);
                _lastUsed = _modern;
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception modernFailure)
            {
                if (_legacy is null)
                {
                    throw new InvalidOperationException(modernFailure.Message, modernFailure);
                }
            }
        }

        if (_legacy is null)
        {
            throw new InvalidOperationException(_modern.GetAvailability().Detail);
        }

        await _legacy.ShowAsync(notification, cancellationToken).ConfigureAwait(false);
        _lastUsed = _legacy;
    }

    public void Dispose()
    {
        _modern.Dispose();
        _legacy?.Dispose();
    }
}
