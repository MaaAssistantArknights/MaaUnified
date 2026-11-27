using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MAAUnified.Platform;

/// <summary>
/// Seam over the macOS UserNotifications framework so the poster's availability and
/// fallback semantics stay testable on hosts where the framework cannot be loaded.
/// </summary>
internal interface IMacNotificationCenterBridge : IDisposable
{
    NotificationAvailabilityStatus GetAvailability();

    Task ShowAsync(string title, string message, CancellationToken cancellationToken);
}

/// <summary>
/// macOS native poster backed by <c>UNUserNotificationCenter</c>.
/// </summary>
/// <remarks>
/// <para>
/// The framework identifies the sender by the main bundle identifier and the code
/// signature, so this poster can only work when the process runs inside an <c>.app</c>
/// bundle. A bare executable (for example <c>publish/bin/MAAUnified</c>) has no bundle
/// identifier, and <c>+[UNUserNotificationCenter currentNotificationCenter]</c> raises an
/// Objective-C exception that cannot be caught from managed code, so the bundle
/// identifier is checked before anything else is touched.
/// </para>
/// <para>
/// Authorization is requested lazily on the first notification instead of at startup, so
/// macOS shows its permission prompt when the user actually enables or triggers
/// notifications. Denied authorization throws, which lets
/// <see cref="DesktopNotificationService"/> keep its command/in-app fallback working.
/// </para>
/// <para>
/// Notification action buttons are not implemented: the framework needs a category
/// registration plus an <c>UNUserNotificationCenterDelegate</c>, and the previous
/// <c>osascript</c> fallback never supported actions either.
/// </para>
/// </remarks>
internal sealed class MacUserNotificationCenterPoster : INotificationPoster
{
    internal const string ProviderName = "user-notification-center";

    private readonly IMacNotificationCenterBridge _bridge;

    internal MacUserNotificationCenterPoster(IMacNotificationCenterBridge bridge)
        => _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));

    public event EventHandler<NotificationActionActivatedEventArgs>? ActionActivated
    {
        add { }
        remove { }
    }

    public PlatformCapabilityStatus Capability => new(
        Supported: true,
        Message: "System notification uses the macOS UserNotifications backend.",
        Provider: ProviderName,
        HasFallback: true,
        FallbackMode: "command-or-in-app");

    public static bool TryCreate([NotNullWhen(true)] out MacUserNotificationCenterPoster? poster)
    {
        poster = null;
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        if (!MacUserNotificationCenterBridge.TryCreate(out var bridge))
        {
            return false;
        }

        poster = new MacUserNotificationCenterPoster(bridge);
        return true;
    }

    /// <summary>
    /// Explains why the backend could not be created, so the caller can surface an actionable
    /// reason instead of a generic "backend unavailable".
    /// </summary>
    internal static string DescribeUnavailableReason()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return "The macOS notification backend is only available on macOS.";
        }

        if (!MacUserNotificationCenterBridge.HasMainBundleIdentifier())
        {
            return "System notifications need the application bundle identifier, but this process runs as a bare executable "
                + "without one. Launch MAAUnified from its .app bundle to receive system notifications.";
        }

        return "The macOS UserNotifications backend could not be initialized.";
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
/// Objective-C bridge for <c>UNUserNotificationCenter</c>. Every native entry point is
/// wrapped so a missing framework, a missing bundle identifier or a rejected
/// authorization degrades into a status instead of a process crash.
/// </summary>
internal sealed class MacUserNotificationCenterBridge : IMacNotificationCenterBridge
{
    private const string FoundationFrameworkPath = "/System/Library/Frameworks/Foundation.framework/Foundation";
    private const string UserNotificationsFrameworkPath = "/System/Library/Frameworks/UserNotifications.framework/UserNotifications";
    private const string SystemLibraryPath = "/usr/lib/libSystem.B.dylib";

    // UNAuthorizationOptions: Badge = 1 << 0, Sound = 1 << 1, Alert = 1 << 2.
    private const nuint AuthorizationOptions = 0x7;

    // BLOCK_IS_GLOBAL from libclosure; global blocks are copied as-is, so the block we
    // hand to requestAuthorizationWithOptions: never needs _Block_copy bookkeeping.
    private const int BlockIsGlobalFlag = 1 << 28;

    private static MacUserNotificationCenterBridge? s_activeBridge;
    private static nint s_globalBlockClass;

    private readonly nint _center;
    private readonly nint _contentClass;
    private readonly nint _requestClass;
    private readonly nint _soundClass;
    private readonly nint _stringClass;
    private readonly nint _authorizationBlock;
    private readonly nint _deliveryBlock;
    private readonly object _authorizationGate = new();
    private readonly object _deliveryGate = new();
    private TaskCompletionSource<NotificationAvailabilityStatus>? _authorizationCompletion;
    private TaskCompletionSource<string?>? _deliveryCompletion;
    private NotificationAvailabilityStatus? _authorizationResult;
    private bool _disposed;

    private MacUserNotificationCenterBridge()
    {
        _contentClass = Selectors.GetClass("UNMutableNotificationContent");
        _requestClass = Selectors.GetClass("UNNotificationRequest");
        _soundClass = Selectors.GetClass("UNNotificationSound");
        _stringClass = Selectors.GetClass("NSString");
        var centerClass = Selectors.GetClass("UNUserNotificationCenter");
        if (_contentClass == nint.Zero
            || _requestClass == nint.Zero
            || _soundClass == nint.Zero
            || _stringClass == nint.Zero
            || centerClass == nint.Zero)
        {
            throw new PlatformNotSupportedException("The UserNotifications framework is unavailable.");
        }

        s_globalBlockClass = Selectors.ResolveGlobalBlockClass();
        _center = Selectors.SendMessage(centerClass, Selectors.CurrentNotificationCenter);
        if (_center == nint.Zero)
        {
            throw new PlatformNotSupportedException("UNUserNotificationCenter is unavailable.");
        }

        // The blocks are intentionally never freed: macOS may invoke them after Dispose, and
        // they are allocated once per bridge (a few dozen bytes) for the whole process.
        _authorizationBlock = CreateBlock(AuthorizationCompletionPointer);
        _deliveryBlock = CreateBlock(DeliveryCompletionPointer);
        Volatile.Write(ref s_activeBridge, this);
    }

    internal static bool HasMainBundleIdentifier()
    {
        try
        {
            return !string.IsNullOrEmpty(ReadMainBundleIdentifier());
        }
        catch
        {
            return false;
        }
    }

    public static bool TryCreate([NotNullWhen(true)] out MacUserNotificationCenterBridge? bridge)
    {
        bridge = null;
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        MacUserNotificationCenterBridge? candidate = null;
        try
        {
            if (!HasMainBundleIdentifier())
            {
                return false;
            }

            LoadFramework(FoundationFrameworkPath);
            LoadFramework(UserNotificationsFrameworkPath);

            candidate = new MacUserNotificationCenterBridge();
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
        lock (_authorizationGate)
        {
            if (_disposed)
            {
                return new NotificationAvailabilityStatus(
                    false,
                    "The macOS notification bridge is disposed.",
                    NotificationAvailabilityReason.BackendUnavailable);
            }

            // Before the first request macOS reports "not determined": the prompt is still
            // pending, so treat the backend as available instead of warning the user.
            return _authorizationResult ?? new NotificationAvailabilityStatus(true, string.Empty);
        }
    }

    public async Task ShowAsync(string title, string message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        var availability = await EnsureAuthorizationAsync(cancellationToken).ConfigureAwait(false);
        if (!availability.IsAvailable)
        {
            throw new InvalidOperationException(availability.Detail);
        }

        await PostAsync(title, message, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        TaskCompletionSource<NotificationAvailabilityStatus>? pendingAuthorization;
        TaskCompletionSource<string?>? pendingDelivery;

        lock (_authorizationGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            pendingAuthorization = _authorizationCompletion;
            _authorizationCompletion = null;
        }

        lock (_deliveryGate)
        {
            pendingDelivery = _deliveryCompletion;
            _deliveryCompletion = null;
        }

        // Clear the static hook before completing waiters: a late native callback must not
        // reach a disposed bridge.
        if (ReferenceEquals(Volatile.Read(ref s_activeBridge), this))
        {
            Volatile.Write(ref s_activeBridge, null);
        }

        pendingAuthorization?.TrySetResult(new NotificationAvailabilityStatus(
            false,
            "The macOS notification bridge was disposed.",
            NotificationAvailabilityReason.BackendUnavailable));
        pendingDelivery?.TrySetResult("The macOS notification bridge was disposed.");
    }

    private static void LoadFramework(string path)
    {
        if (!NativeLibrary.TryLoad(path, out _))
        {
            throw new PlatformNotSupportedException($"Failed to load {path}.");
        }
    }

    private static string? ReadMainBundleIdentifier()
    {
        var bundleClass = Selectors.GetClass("NSBundle");
        if (bundleClass == nint.Zero)
        {
            return null;
        }

        var bundle = Selectors.SendMessage(bundleClass, Selectors.MainBundle);
        if (bundle == nint.Zero)
        {
            return null;
        }

        return ReadString(Selectors.SendMessage(bundle, Selectors.BundleIdentifier));
    }

    private static string? ReadString(nint nsString)
    {
        if (nsString == nint.Zero)
        {
            return null;
        }

        var utf8 = Selectors.SendMessage(nsString, Selectors.Utf8String);
        return utf8 == nint.Zero ? null : Marshal.PtrToStringUTF8(utf8);
    }

    private async Task<NotificationAvailabilityStatus> EnsureAuthorizationAsync(CancellationToken cancellationToken)
    {
        Task<NotificationAvailabilityStatus> pending;
        var requestAuthorization = false;

        lock (_authorizationGate)
        {
            if (_authorizationResult?.IsAvailable == true)
            {
                return _authorizationResult;
            }

            // Ask again whenever the previous answer was a refusal: macOS answers immediately
            // once the user already decided, so a permission granted later in System Settings
            // starts working without restarting MAA.
            if (_authorizationCompletion is null || _authorizationCompletion.Task.IsCompleted)
            {
                _authorizationCompletion = new TaskCompletionSource<NotificationAvailabilityStatus>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _authorizationResult = null;
                requestAuthorization = true;
            }

            pending = _authorizationCompletion.Task;
        }

        if (requestAuthorization)
        {
            // Never call back into the framework while holding the gate: the completion
            // block may be scheduled on another queue and would deadlock on the same lock.
            Selectors.RequestAuthorization(_center, _authorizationBlock);
        }

        try
        {
            return await pending.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Drop the unanswered request so the next notification asks again instead of
            // waiting on a task the system never completes (for example when the prompt was
            // dismissed or never shown because the bundle is not a trusted client).
            lock (_authorizationGate)
            {
                if (ReferenceEquals(_authorizationCompletion?.Task, pending))
                {
                    _authorizationCompletion = null;
                }
            }

            return new NotificationAvailabilityStatus(
                false,
                "macOS did not answer the notification authorization prompt in time. "
                    + "Check System Settings > Notifications for MAAUnified.",
                NotificationAvailabilityReason.Unknown);
        }
    }

    private void CompleteAuthorization(bool granted, nint error)
    {
        TaskCompletionSource<NotificationAvailabilityStatus>? completion;
        var status = granted
            ? new NotificationAvailabilityStatus(true, string.Empty)
            : DescribeAuthorizationFailure(error);

        lock (_authorizationGate)
        {
            _authorizationResult = status;
            completion = _authorizationCompletion;
        }

        completion?.TrySetResult(status);
    }

    private void CompleteDelivery(nint error)
    {
        TaskCompletionSource<string?>? completion;
        var failure = error == nint.Zero
            ? null
            : ReadString(Selectors.SendMessage(error, Selectors.LocalizedDescription))
                ?? "macOS rejected the notification request.";

        lock (_deliveryGate)
        {
            completion = _deliveryCompletion;
        }

        completion?.TrySetResult(failure);
    }

    private static NotificationAvailabilityStatus DescribeAuthorizationFailure(nint error)
    {
        var description = error == nint.Zero ? null : ReadString(Selectors.SendMessage(error, Selectors.LocalizedDescription));
        var reason = string.IsNullOrEmpty(description)
            ? "macOS did not grant notification authorization for this application."
            : $"macOS did not grant notification authorization: {description}";

        // UNErrorCodeNotificationsNotAllowed means macOS refuses this sender. Either the user
        // denied the permission, or the bundle is not a trusted notification client (unsigned
        // or ad-hoc signed builds are rejected without ever showing the prompt).
        var detail = $"{reason} Check System Settings > Notifications for MAAUnified; "
            + "unsigned or ad-hoc signed builds cannot register as a notification client.";
        return new NotificationAvailabilityStatus(
            false,
            detail,
            NotificationAvailabilityReason.BackendUnavailable);
    }

    /// <summary>
    /// Hands the notification to the system and waits for the delivery callback, so a
    /// rejection is reported instead of being silently recorded as a success.
    /// </summary>
    private async Task PostAsync(string title, string message, CancellationToken cancellationToken)
    {
        TaskCompletionSource<string?> completion;
        lock (_deliveryGate)
        {
            completion = new TaskCompletionSource<string?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _deliveryCompletion = completion;
        }

        string? failure;
        try
        {
            // Factory methods (requestWithIdentifier:, stringWithUTF8String:, ...) return
            // autoreleased objects and notification sends may run on a thread without an
            // autorelease pool, so own one here instead of relying on the AppKit run loop.
            var pool = Selectors.AutoreleasePoolPush();
            try
            {
                PostCore(title, message);
            }
            finally
            {
                Selectors.AutoreleasePoolPop(pool);
            }

            failure = await completion.Task
                .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The system accepted the request but never answered; treat it as dispatched.
            return;
        }
        finally
        {
            lock (_deliveryGate)
            {
                if (ReferenceEquals(_deliveryCompletion, completion))
                {
                    _deliveryCompletion = null;
                }
            }
        }

        if (!string.IsNullOrEmpty(failure))
        {
            throw new InvalidOperationException(failure);
        }
    }

    private void PostCore(string title, string message)
    {
        var content = Selectors.SendMessage(_contentClass, Selectors.Alloc);
        if (content == nint.Zero)
        {
            throw new InvalidOperationException("Failed to allocate UNMutableNotificationContent.");
        }

        content = Selectors.SendMessage(content, Selectors.Init);
        if (content == nint.Zero)
        {
            throw new InvalidOperationException("Failed to initialize UNMutableNotificationContent.");
        }

        try
        {
            using var titleText = ObjCString.Create(_stringClass, title);
            using var bodyText = ObjCString.Create(_stringClass, message);
            using var identifierText = ObjCString.Create(_stringClass, $"maa-unified-{Guid.NewGuid():N}");

            Selectors.SendVoidWithObject(content, Selectors.SetTitle, titleText.Pointer);
            Selectors.SendVoidWithObject(content, Selectors.SetBody, bodyText.Pointer);

            var sound = Selectors.SendMessage(_soundClass, Selectors.DefaultSound);
            if (sound != nint.Zero)
            {
                Selectors.SendVoidWithObject(content, Selectors.SetSound, sound);
            }

            var request = Selectors.RequestWithContent(
                _requestClass,
                identifierText.Pointer,
                content);
            if (request == nint.Zero)
            {
                throw new InvalidOperationException("Failed to build a UNNotificationRequest.");
            }

            Selectors.AddNotificationRequest(_center, request, _deliveryBlock);
        }
        finally
        {
            // The request retains the content, so releasing our alloc/init reference here is
            // safe; factory-created objects are autoreleased and deliberately left alone.
            Selectors.SendVoid(content, Selectors.Release);
        }
    }

    private unsafe nint CreateBlock(nint invoke)
    {
        // Block layout: isa | flags (int32) | reserved (int32) | invoke | descriptor.
        var blockSize = Selectors.BlockSize;
        var descriptorSize = Selectors.DescriptorSize;
        var block = (nint)NativeMemory.Alloc((nuint)blockSize);
        var descriptor = (nint)NativeMemory.Alloc((nuint)descriptorSize);

        // Descriptor for a global block: reserved, size, copy, dispose. A null copy/dispose
        // pair is exactly what libclosure expects for blocks that never need moving.
        Marshal.WriteIntPtr(descriptor, 0, nint.Zero);
        Marshal.WriteIntPtr(descriptor, IntPtr.Size, (nint)blockSize);
        Marshal.WriteIntPtr(descriptor, IntPtr.Size * 2, nint.Zero);
        Marshal.WriteIntPtr(descriptor, IntPtr.Size * 3, nint.Zero);

        Marshal.WriteIntPtr(block, 0, s_globalBlockClass);
        Marshal.WriteInt32(block, IntPtr.Size, BlockIsGlobalFlag);
        Marshal.WriteInt32(block, IntPtr.Size + sizeof(int), 0);
        Marshal.WriteIntPtr(block, IntPtr.Size * 2, invoke);
        Marshal.WriteIntPtr(block, IntPtr.Size * 3, descriptor);
        return block;
    }

    private static unsafe nint AuthorizationCompletionPointer
        => (nint)(delegate* unmanaged[Cdecl]<nint, byte, nint, void>)&OnAuthorizationCompleted;

    private static unsafe nint DeliveryCompletionPointer
        => (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnDeliveryCompleted;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAuthorizationCompleted(nint block, byte granted, nint error)
    {
        try
        {
            Volatile.Read(ref s_activeBridge)?.CompleteAuthorization(granted != 0, error);
        }
        catch
        {
            // A managed exception must never unwind into the native completion handler.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDeliveryCompleted(nint block, nint error)
    {
        try
        {
            Volatile.Read(ref s_activeBridge)?.CompleteDelivery(error);
        }
        catch
        {
            // A managed exception must never unwind into the native completion handler.
        }
    }

    /// <summary>
    /// Borrowed <c>NSString</c> built from a managed string; owns the UTF-8 buffer only.
    /// </summary>
    private sealed class ObjCString : IDisposable
    {
        private nint _utf8;
        private nint _pointer;

        private ObjCString(nint utf8, nint pointer)
        {
            _utf8 = utf8;
            _pointer = pointer;
        }

        public nint Pointer => _pointer;

        public static ObjCString Create(nint stringClass, string value)
        {
            var utf8 = Marshal.StringToCoTaskMemUTF8(value ?? string.Empty);
            try
            {
                var pointer = Selectors.SendWithUtf8(stringClass, Selectors.StringWithUtf8, utf8);
                if (pointer == nint.Zero)
                {
                    throw new InvalidOperationException("Failed to create an NSString.");
                }

                return new ObjCString(utf8, pointer);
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

    /// <summary>
    /// Objective-C runtime entry points. Kept in a nested type so the P/Invoke and selector
    /// lookups only run after the macOS guard in <see cref="TryCreate"/> has passed.
    /// </summary>
    private static class Selectors
    {
        private const string ObjectiveCRuntimePath = "/usr/lib/libobjc.A.dylib";

        public static readonly nint MainBundle = Sel("mainBundle");
        public static readonly nint BundleIdentifier = Sel("bundleIdentifier");
        public static readonly nint Utf8String = Sel("UTF8String");
        public static readonly nint CurrentNotificationCenter = Sel("currentNotificationCenter");
        public static readonly nint RequestAuthorizationSelector = Sel("requestAuthorizationWithOptions:completionHandler:");
        public static readonly nint Alloc = Sel("alloc");
        public static readonly nint Init = Sel("init");
        public static readonly nint SetTitle = Sel("setTitle:");
        public static readonly nint SetBody = Sel("setBody:");
        public static readonly nint SetSound = Sel("setSound:");
        public static readonly nint DefaultSound = Sel("defaultSound");
        public static readonly nint StringWithUtf8 = Sel("stringWithUTF8String:");
        public static readonly nint RequestWithContentSelector = Sel("requestWithIdentifier:content:trigger:");
        public static readonly nint AddNotificationRequestSelector = Sel("addNotificationRequest:withCompletionHandler:");
        public static readonly nint Release = Sel("release");
        public static readonly nint LocalizedDescription = Sel("localizedDescription");

        public static int BlockSize => IntPtr.Size * 3 + 8;

        public static int DescriptorSize => IntPtr.Size * 4;

        public static nint GetClass(string name) => objc_getClass(name);

        public static nint AutoreleasePoolPush() => objc_autoreleasePoolPush();

        public static void AutoreleasePoolPop(nint pool) => objc_autoreleasePoolPop(pool);

        public static nint ResolveGlobalBlockClass()
        {
            if (s_globalBlockClass == nint.Zero)
            {
                // The libSystem handle is kept for the whole process: releasing it would drop
                // the reference the block class pointer came from.
                if (!NativeLibrary.TryLoad(SystemLibraryPath, out var library))
                {
                    throw new PlatformNotSupportedException("Failed to load libSystem.");
                }

                s_globalBlockClass = NativeLibrary.GetExport(library, "_NSConcreteGlobalBlock");
            }

            return s_globalBlockClass;
        }

        public static nint SendMessage(nint receiver, nint selector)
            => Send_nint(receiver, selector);

        public static nint SendWithUtf8(nint receiver, nint selector, nint utf8)
            => Send_nint_nint(receiver, selector, utf8);

        public static void SendVoid(nint receiver, nint selector)
            => Send_void(receiver, selector);

        public static void SendVoidWithObject(nint receiver, nint selector, nint argument)
            => Send_void_nint(receiver, selector, argument);

        public static void RequestAuthorization(nint center, nint block)
            => Send_void_u64_nint(center, RequestAuthorizationSelector, AuthorizationOptions, block);

        public static nint RequestWithContent(nint requestClass, nint identifier, nint content)
            => Send_nint_nint_nint_nint(requestClass, RequestWithContentSelector, identifier, content, nint.Zero);

        public static void AddNotificationRequest(nint center, nint request, nint completionBlock)
            => Send_void_nint_nint(center, AddNotificationRequestSelector, request, completionBlock);

        private static nint Sel(string name) => sel_registerName(name);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_getClass", CharSet = CharSet.Ansi)]
        private static extern nint objc_getClass(string name);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "sel_registerName", CharSet = CharSet.Ansi)]
        private static extern nint sel_registerName(string name);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_autoreleasePoolPush")]
        private static extern nint objc_autoreleasePoolPush();

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_autoreleasePoolPop")]
        private static extern void objc_autoreleasePoolPop(nint pool);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
        private static extern nint Send_nint(nint receiver, nint selector);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
        private static extern nint Send_nint_nint(nint receiver, nint selector, nint argument);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
        private static extern void Send_void(nint receiver, nint selector);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
        private static extern void Send_void_nint(nint receiver, nint selector, nint argument);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
        private static extern void Send_void_nint_nint(nint receiver, nint selector, nint argument1, nint argument2);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
        private static extern void Send_void_u64_nint(nint receiver, nint selector, nuint argument1, nint argument2);

        [DllImport(ObjectiveCRuntimePath, EntryPoint = "objc_msgSend")]
        private static extern nint Send_nint_nint_nint_nint(
            nint receiver,
            nint selector,
            nint argument1,
            nint argument2,
            nint argument3);
    }
}
