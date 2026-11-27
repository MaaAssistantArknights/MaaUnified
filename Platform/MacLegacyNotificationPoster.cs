using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace MAAUnified.Platform;

/// <summary>
/// Fallback macOS poster backed by the deprecated <c>NSUserNotificationCenter</c> API.
/// </summary>
/// <remarks>
/// <para>
/// <c>UNUserNotificationCenter</c> refuses senders it does not consider a trusted
/// notification client, which in practice means unsigned or ad-hoc signed builds never get
/// the authorization prompt. The legacy <c>NSUserNotificationCenter</c> API predates that
/// check: it registers the bundle as a notification client anyway, so development and
/// ad-hoc builds can still show banners. It is deprecated since macOS 11 and Apple may
/// remove it at any time, so it is only used after the modern backend was rejected.
/// </para>
/// <para>
/// The legacy API has no authorization step and no completion handler; delivery is verified
/// by checking that the notification shows up in the center's delivered list.
/// </para>
/// </remarks>
internal sealed class MacLegacyNotificationPoster : INotificationPoster
{
    internal const string ProviderName = "ns-user-notification-center";

    private readonly IMacNotificationCenterBridge _bridge;

    internal MacLegacyNotificationPoster(IMacNotificationCenterBridge bridge)
        => _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));

    public event EventHandler<NotificationActionActivatedEventArgs>? ActionActivated
    {
        add { }
        remove { }
    }

    public PlatformCapabilityStatus Capability => new(
        Supported: true,
        Message: "System notification uses the deprecated NSUserNotificationCenter backend, which also works for unsigned builds.",
        Provider: ProviderName,
        HasFallback: true,
        FallbackMode: "command-or-in-app");

    public static bool TryCreate([NotNullWhen(true)] out MacLegacyNotificationPoster? poster)
    {
        poster = null;
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        if (!MacLegacyNotificationBridge.TryCreate(out var bridge))
        {
            return false;
        }

        poster = new MacLegacyNotificationPoster(bridge);
        return true;
    }

    public NotificationAvailabilityStatus GetAvailability() => _bridge.GetAvailability();

    public Task ShowAsync(SystemNotificationRequest notification, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);
        return _bridge.ShowAsync(notification.Title, notification.Message, cancellationToken);
    }

    public void Dispose() => _bridge.Dispose();
}

/// <summary>
/// Objective-C bridge for <c>NSUserNotificationCenter</c>. Kept in its own type so a future
/// macOS that drops the legacy API only disables this fallback.
/// </summary>
internal sealed class MacLegacyNotificationBridge : IMacNotificationCenterBridge
{
    private const string FoundationFrameworkPath = "/System/Library/Frameworks/Foundation.framework/Foundation";
    private const string AppKitFrameworkPath = "/System/Library/Frameworks/AppKit.framework/AppKit";

    private readonly nint _noteClass;
    private readonly nint _stringClass;
    private readonly nint _center;
    private bool _disposed;

    private MacLegacyNotificationBridge(nint noteClass, nint stringClass, nint center)
    {
        _noteClass = noteClass;
        _stringClass = stringClass;
        _center = center;
    }

    internal static bool TryCreate([NotNullWhen(true)] out MacLegacyNotificationBridge? bridge)
    {
        bridge = null;
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        MacLegacyNotificationBridge? candidate = null;
        try
        {
            if (!MacUserNotificationCenterBridge.HasMainBundleIdentifier())
            {
                return false;
            }

            if (!NativeLibrary.TryLoad(FoundationFrameworkPath, out _)
                || !NativeLibrary.TryLoad(AppKitFrameworkPath, out _))
            {
                return false;
            }

            var centerClass = LegacySelectors.GetClass("NSUserNotificationCenter");
            var noteClass = LegacySelectors.GetClass("NSUserNotification");
            var stringClass = LegacySelectors.GetClass("NSString");
            if (centerClass == nint.Zero || noteClass == nint.Zero || stringClass == nint.Zero)
            {
                // A future macOS may remove the legacy classes; report unavailable instead of
                // failing the whole notification chain.
                return false;
            }

            var center = LegacySelectors.SendMessage(centerClass, LegacySelectors.DefaultCenter);
            if (center == nint.Zero)
            {
                return false;
            }

            candidate = new MacLegacyNotificationBridge(noteClass, stringClass, center);
            bridge = candidate;
            return true;
        }
        catch
        {
            candidate?.Dispose();
            return false;
        }
    }

    public NotificationAvailabilityStatus GetAvailability()
    {
        if (_disposed)
        {
            return new NotificationAvailabilityStatus(
                false,
                "The macOS legacy notification bridge is disposed.",
                NotificationAvailabilityReason.BackendUnavailable);
        }

        // The legacy API exposes no authorization state: macOS silently drops notifications
        // when the user disabled them, so the best we can report is "backend present".
        return new NotificationAvailabilityStatus(true, string.Empty);
    }

    public async Task ShowAsync(string title, string message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        var pool = LegacySelectors.AutoreleasePoolPush();
        nint before;
        try
        {
            before = CountDelivered();
            Deliver(title, message);
        }
        finally
        {
            LegacySelectors.AutoreleasePoolPop(pool);
        }

        // deliverNotification: is fire-and-forget and the center updates its delivered list
        // asynchronously, so poll briefly before concluding the request was rejected.
        for (var attempt = 0; attempt < 15; attempt++)
        {
            if (CountDelivered() > before)
            {
                return;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException("macOS did not accept the legacy notification request.");
    }

    public void Dispose() => _disposed = true;

    private void Deliver(string title, string message)
    {
        var note = LegacySelectors.SendMessage(_noteClass, LegacySelectors.Alloc);
        if (note == nint.Zero)
        {
            throw new InvalidOperationException("Failed to allocate NSUserNotification.");
        }

        note = LegacySelectors.SendMessage(note, LegacySelectors.Init);
        if (note == nint.Zero)
        {
            throw new InvalidOperationException("Failed to initialize NSUserNotification.");
        }

        try
        {
            using var titleText = LegacyString.Create(_stringClass, title);
            using var bodyText = LegacyString.Create(_stringClass, message);
            using var soundText = LegacyString.Create(_stringClass, "NSUserNotificationDefaultSoundName");

            LegacySelectors.SendVoidWithObject(note, LegacySelectors.SetTitle, titleText.Pointer);
            LegacySelectors.SendVoidWithObject(note, LegacySelectors.SetInformativeText, bodyText.Pointer);
            LegacySelectors.SendVoidWithObject(note, LegacySelectors.SetSoundName, soundText.Pointer);
            LegacySelectors.SendVoidWithObject(_center, LegacySelectors.DeliverNotification, note);
        }
        finally
        {
            LegacySelectors.SendVoid(note, LegacySelectors.Release);
        }
    }

    private nint CountDelivered()
    {
        var notifications = LegacySelectors.SendMessage(_center, LegacySelectors.DeliveredNotifications);
        return notifications == nint.Zero
            ? nint.Zero
            : LegacySelectors.SendMessage(notifications, LegacySelectors.Count);
    }

    /// <summary>
    /// Borrowed <c>NSString</c> built from a managed string; owns the UTF-8 buffer only.
    /// </summary>
    private sealed class LegacyString : IDisposable
    {
        private nint _utf8;
        private nint _pointer;

        private LegacyString(nint utf8, nint pointer)
        {
            _utf8 = utf8;
            _pointer = pointer;
        }

        public nint Pointer => _pointer;

        public static LegacyString Create(nint stringClass, string value)
        {
            var utf8 = Marshal.StringToCoTaskMemUTF8(value ?? string.Empty);
            try
            {
                var pointer = LegacySelectors.SendWithUtf8(stringClass, LegacySelectors.StringWithUtf8, utf8);
                if (pointer == nint.Zero)
                {
                    throw new InvalidOperationException("Failed to create an NSString.");
                }

                return new LegacyString(utf8, pointer);
            }
            catch
            {
                Marshal.FreeCoTaskMem(utf8);
                throw;
            }
        }

        public void Dispose()
        {
            if (_utf8 != nint.Zero)
            {
                Marshal.FreeCoTaskMem(_utf8);
                _utf8 = nint.Zero;
            }

            _pointer = nint.Zero;
        }
    }

    private static class LegacySelectors
    {
        private const string ObjectiveCRuntimePath = "/usr/lib/libobjc.A.dylib";

        public static readonly nint DefaultCenter = Sel("defaultUserNotificationCenter");
        public static readonly nint Alloc = Sel("alloc");
        public static readonly nint Init = Sel("init");
        public static readonly nint SetTitle = Sel("setTitle:");
        public static readonly nint SetInformativeText = Sel("setInformativeText:");
        public static readonly nint SetSoundName = Sel("setSoundName:");
        public static readonly nint DeliverNotification = Sel("deliverNotification:");
        public static readonly nint DeliveredNotifications = Sel("deliveredNotifications");
        public static readonly nint Count = Sel("count");
        public static readonly nint StringWithUtf8 = Sel("stringWithUTF8String:");
        public static readonly nint Release = Sel("release");

        public static nint GetClass(string name) => objc_getClass(name);

        public static nint SendMessage(nint receiver, nint selector) => Send_nint(receiver, selector);

        public static nint SendWithUtf8(nint receiver, nint selector, nint utf8)
            => Send_nint_nint(receiver, selector, utf8);

        public static void SendVoid(nint receiver, nint selector) => Send_void(receiver, selector);

        public static void SendVoidWithObject(nint receiver, nint selector, nint argument)
            => Send_void_nint(receiver, selector, argument);

        public static nint AutoreleasePoolPush() => objc_autoreleasePoolPush();

        public static void AutoreleasePoolPop(nint pool) => objc_autoreleasePoolPop(pool);

        private static nint Sel(string name) => sel_registerName(name);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_getClass", CharSet = CharSet.Ansi)]
        private static extern nint objc_getClass(string name);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "sel_registerName", CharSet = CharSet.Ansi)]
        private static extern nint sel_registerName(string name);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
        private static extern nint Send_nint(nint receiver, nint selector);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
        private static extern nint Send_nint_nint(nint receiver, nint selector, nint argument);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
        private static extern void Send_void(nint receiver, nint selector);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
        private static extern void Send_void_nint(nint receiver, nint selector, nint argument);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_autoreleasePoolPush")]
        private static extern nint objc_autoreleasePoolPush();

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_autoreleasePoolPop")]
        private static extern void objc_autoreleasePoolPop(nint pool);
    }
}
