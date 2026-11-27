using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Microsoft.Win32;
using SharpHook;
using SharpHook.Data;

namespace MAAUnified.Platform;

internal static class PlatformNativeDependencyProbe
{
    public static bool HasAssembly(string assemblyName)
    {
        try
        {
            _ = Assembly.Load(assemblyName);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

internal static class HotkeyGestureNormalizer
{
    public static bool TryNormalize(string gesture, out string normalized)
    {
        return HotkeyGestureCodec.TryNormalize(gesture, out normalized);
    }
}

internal interface IGlobalKeyboardHook : IDisposable
{
    event EventHandler<KeyboardHookEventArgs>? KeyPressed;

    Task RunAsync();

    void Stop();
}

internal sealed class SharpHookEventLoopKeyboardHook : IGlobalKeyboardHook
{
    private readonly EventLoopGlobalHook _inner = new(GlobalHookType.Keyboard);

    public event EventHandler<KeyboardHookEventArgs>? KeyPressed
    {
        add => _inner.KeyPressed += value;
        remove => _inner.KeyPressed -= value;
    }

    public Task RunAsync() => _inner.RunAsync();

    public void Stop() => _inner.Stop();

    public void Dispose() => _inner.Dispose();
}

public sealed class WindowsNotifyIconTrayService : ITrayService, IDisposable
{
    private const nint DefaultAppIconId = 32512; // IDI_APPLICATION
    private const uint CallbackMessageId = 0x8001; // WM_APP + 1
    private const uint NotifyIconId = 1;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NimSetFocus = 0x00000003;
    private const uint NiifNone = 0x00000000;
    private const uint MfString = 0x00000000;
    private const uint MfGrayed = 0x00000001;
    private const uint MfPopup = 0x00000010;
    private const uint TpmRightButton = 0x00000002;
    private const uint TpmRightAlign = 0x00000008;
    private const uint TpmReturnCmd = 0x00000100;
    private const uint WmNull = 0x0000;
    private const uint WmContextMenu = 0x007B;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const long ActivationDebounceMilliseconds = 500;
    private const int SmMenuDropAlignment = 40;
    private const uint NativeMenuStartId = 10_001;
    private const uint NativeLanguageMenuStartId = 11_001;
    private readonly CommandNotificationService _notificationFallback = new();
    private readonly WindowMenuTrayService _fallbackService = new();
    private readonly TrayWindowProc _windowProc;
    private readonly string _windowClassName = $"MAAUnified.TrayWindow.{Guid.NewGuid():N}";
    private nint _iconHandle;
    private nint _windowHandle;
    private bool _ownsIconHandle;
    // Start hidden so GUI.UseTray=false cannot briefly add an icon before startup applies it.
    private bool _visible;
    private bool _initialized;
    private bool _fallbackMode;
    private bool _iconAdded;
    private bool _trackingNativeMenu;
    private long _lastPrimaryActivationTick = -1;
    private ushort _windowClassAtom;
    private uint _taskbarCreatedMessage;
    private long _lastActivationTicks;
    private TrayMenuState _menuState = new(true, true, true, true, true);
    private TrayMenuText _menuText = TrayMenuText.Default;
    private string _toolTip = "MAAUnified";

    public PlatformCapabilityStatus Capability => new(
        Supported: true,
        Message: "System tray integration is available via Windows Shell notify icon backend.",
        Provider: "windows-shell-notifyicon",
        HasFallback: true,
        FallbackMode: "window-menu");

    public event EventHandler<TrayCommandEvent>? CommandInvoked;

    public event EventHandler<TrayMenuRequestEvent>? MenuRequested;

    public event EventHandler<TrayActivationEvent>? ActivationRequested;
    internal bool IsVisibleForTesting => _visible;

    public WindowsNotifyIconTrayService()
    {
        _windowProc = WindowProc;
        _fallbackService.CommandInvoked += (_, e) => RaiseCommand(e.Command, e.TargetLanguage);
    }

    public static bool TryCreate([NotNullWhen(true)] out WindowsNotifyIconTrayService? service)
    {
        service = null;
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        service = new WindowsNotifyIconTrayService();
        return true;
    }

    public async Task<PlatformOperationResult> InitializeAsync(
        string appTitle,
        TrayMenuText? menuText,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _menuText = menuText ?? TrayMenuText.Default;

        if (_fallbackMode)
        {
            return await _fallbackService.InitializeAsync(appTitle, _menuText, cancellationToken);
        }

        if (_initialized)
        {
            try
            {
                _toolTip = NormalizeToolTip(appTitle);
                EnsureWindowCreated();
                EnsureIconState();
                return PlatformOperation.NativeSuccess(
                    Capability.Provider,
                    "Tray service already initialized.",
                    "tray.initialize");
            }
            catch (Exception ex)
            {
                return await SwitchToFallbackTrayAsync(appTitle, ex, cancellationToken);
            }
        }

        try
        {
            _toolTip = NormalizeToolTip(appTitle);
            _iconHandle = LoadTrayIconHandle(out _ownsIconHandle);
            EnsureWindowCreated();
            EnsureIconState();
            _initialized = true;
            _fallbackMode = false;
            return PlatformOperation.NativeSuccess(
                Capability.Provider,
                "Tray service initialized.",
                "tray.initialize");
        }
        catch (Exception ex)
        {
            return await SwitchToFallbackTrayAsync(appTitle, ex, cancellationToken);
        }
    }

    public Task<PlatformOperationResult> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_fallbackMode)
        {
            return _fallbackService.ShutdownAsync(cancellationToken);
        }

        try
        {
            RemoveIcon();
            DestroyWindowResources();
            ReleaseIconHandle();
            _initialized = false;
            _fallbackMode = false;
            return Task.FromResult(PlatformOperation.NativeSuccess(
                Capability.Provider,
                "Tray service shutdown completed.",
                "tray.shutdown"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Tray shutdown failed: {ex.Message}",
                PlatformErrorCodes.TrayInitFailed,
                "tray.shutdown"));
        }
    }

    public void Dispose()
    {
        try
        {
            _ = ShutdownAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
            // Tray cleanup is best-effort.
        }
    }

    public async Task<PlatformOperationResult> ShowAsync(string title, string message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_fallbackMode)
        {
            return await _fallbackService.ShowAsync(title, message, cancellationToken);
        }

        if (_initialized && _iconAdded)
        {
            try
            {
                var data = CreateNotifyIconData(NifInfo);
                data.szInfoTitle = Truncate(title, 63);
                data.szInfo = Truncate(message, 255);
                data.dwInfoFlags = NiifNone;
                data.uTimeoutOrVersion = 8000;

                if (!Shell_NotifyIcon(NimModify, ref data))
                {
                    throw new InvalidOperationException("Show notification failed.");
                }

                return PlatformOperation.NativeSuccess(
                    Capability.Provider,
                    "Tray notification dispatched.",
                    "tray.show");
            }
            catch
            {
                // fall through to notification fallback
            }
        }

        var fallback = await _notificationFallback.NotifyAsync(title, message, cancellationToken);
        if (!fallback.Success)
        {
            return PlatformOperation.Failed(
                Capability.Provider,
                "Tray notification failed and fallback could not be delivered.",
                PlatformErrorCodes.TrayFallback,
                "tray.show",
                usedFallback: true);
        }

        return PlatformOperation.FallbackSuccess(
            Capability.Provider,
            "Tray notification fallback delivered via notification service.",
            "tray.show",
            PlatformErrorCodes.TrayFallback);
    }

    public Task<PlatformOperationResult> SetMenuStateAsync(TrayMenuState state, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_fallbackMode)
        {
            return _fallbackService.SetMenuStateAsync(state, cancellationToken);
        }

        _menuState = state;
        return Task.FromResult(PlatformOperation.NativeSuccess(
            Capability.Provider,
            "Tray menu state updated.",
            "tray.setMenuState"));
    }

    public Task<PlatformOperationResult> SetVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_fallbackMode)
        {
            return _fallbackService.SetVisibleAsync(visible, cancellationToken);
        }

        _visible = visible;
        if (!_initialized)
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                "Tray service is not initialized.",
                PlatformErrorCodes.TrayNotInitialized,
                "tray.setVisible"));
        }

        try
        {
            EnsureWindowCreated();
            EnsureIconState();

            return Task.FromResult(PlatformOperation.NativeSuccess(
                Capability.Provider,
                $"Tray visibility set to {visible}.",
                "tray.setVisible"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Tray visibility update failed: {ex.Message}",
                PlatformErrorCodes.TrayMenuDispatchFailed,
                "tray.setVisible"));
        }
    }

    private void EnsureIconState()
    {
        if (_visible)
        {
            AddOrUpdateIcon(addIfMissing: true);
        }
        else
        {
            RemoveIcon();
        }
    }

    private void EnsureWindowCreated()
    {
        if (_windowHandle != nint.Zero)
        {
            return;
        }

        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
        _windowClassAtom = RegisterTrayWindowClass();
        var hInstance = GetModuleHandle(null);
        _windowHandle = CreateWindowEx(
            0,
            _windowClassName,
            _windowClassName,
            0,
            0,
            0,
            0,
            0,
            nint.Zero,
            nint.Zero,
            hInstance,
            nint.Zero);

        if (_windowHandle == nint.Zero)
        {
            throw new InvalidOperationException($"Tray message window creation failed: {Marshal.GetLastWin32Error()}");
        }
    }

    private ushort RegisterTrayWindowClass()
    {
        if (_windowClassAtom != 0)
        {
            return _windowClassAtom;
        }

        var hInstance = GetModuleHandle(null);
        var wndClass = new WndClass
        {
            lpfnWndProc = _windowProc,
            hInstance = hInstance,
            lpszClassName = _windowClassName,
        };

        var atom = RegisterClass(ref wndClass);
        if (atom == 0)
        {
            throw new InvalidOperationException($"Tray window class registration failed: {Marshal.GetLastWin32Error()}");
        }

        return atom;
    }

    private void AddOrUpdateIcon(bool addIfMissing)
    {
        if (_windowHandle == nint.Zero)
        {
            throw new InvalidOperationException("Tray message window is not initialized.");
        }

        if (_iconHandle == nint.Zero)
        {
            _iconHandle = LoadTrayIconHandle(out _ownsIconHandle);
        }

        if (_iconAdded)
        {
            var modifyData = CreateNotifyIconData(NifMessage | NifIcon | NifTip);
            if (!Shell_NotifyIcon(NimModify, ref modifyData))
            {
                throw new InvalidOperationException("Tray icon update failed.");
            }

            return;
        }

        if (!addIfMissing)
        {
            return;
        }

        var addData = CreateNotifyIconData(NifMessage | NifIcon | NifTip);
        if (!Shell_NotifyIcon(NimAdd, ref addData))
        {
            throw new InvalidOperationException("TryCreate failed.");
        }

        _iconAdded = true;
    }

    private void RemoveIcon()
    {
        if (!_iconAdded || _windowHandle == nint.Zero)
        {
            return;
        }

        var deleteData = CreateNotifyIconData(0);
        _ = Shell_NotifyIcon(NimDelete, ref deleteData);
        _iconAdded = false;
    }

    private void RaiseCommand(TrayCommandId command, string? targetLanguage = null)
    {
        try
        {
            CommandInvoked?.Invoke(this, new TrayCommandEvent(command, Capability.Provider, DateTimeOffset.UtcNow, targetLanguage));
        }
        catch
        {
            // Ignore user event exceptions to avoid destabilizing tray message loop.
        }
    }

    private void RaiseActivation()
    {
        // WPF parity (NotifyIcon Click/MouseDoubleClick debounce): a double click raises
        // WmLButtonUp + WmLButtonDblClk + WmLButtonUp; collapse bursts into one activation.
        var now = Environment.TickCount64;
        if (now - _lastActivationTicks < ActivationDebounceMilliseconds)
        {
            return;
        }

        _lastActivationTicks = now;
        try
        {
            ActivationRequested?.Invoke(this, new TrayActivationEvent(Capability.Provider, DateTimeOffset.UtcNow));
        }
        catch
        {
            // Ignore user event exceptions to avoid destabilizing tray message loop.
        }
    }

    private nint WindowProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == _taskbarCreatedMessage)
        {
            if (_initialized && !_fallbackMode)
            {
                try
                {
                    _iconAdded = false;
                    EnsureIconState();
                }
                catch
                {
                    // Best-effort tray restore after explorer restart.
                }
            }

            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        if (msg != CallbackMessageId)
        {
            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        if (!_initialized || _fallbackMode)
        {
            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        try
        {
            var eventMessage = unchecked((uint)lParam.ToInt64());
            if (TryGetActivationCommand(eventMessage, out var activationCommand)
                && TryAcceptPrimaryActivation())
            {
                RaiseCommand(activationCommand);
            }
            else
            {
                switch (eventMessage)
                {
                    case WmRButtonUp:
                    case WmContextMenu:
                        if (!TryShowNativeContextMenu()
                            && TryCreateTrayMenuRequest(out var menuRequest))
                        {
                            MenuRequested?.Invoke(
                                this,
                                menuRequest);
                        }

                        break;
                }
            }
        }
        catch
        {
            // Ignore user event exceptions to avoid destabilizing tray message loop.
        }

        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private bool TryShowNativeContextMenu()
    {
        if (_trackingNativeMenu || _windowHandle == nint.Zero)
        {
            return true;
        }

        if (!GetCursorPos(out var point))
        {
            return false;
        }

        var hasIconRect = TryGetNotifyIconRect(out var iconRect);
        if (hasIconRect && !IsPointNearRect(point, iconRect, tolerance: 48))
        {
            point = GetRectCenter(iconRect);
        }

        var menu = CreatePopupMenu();
        if (menu == nint.Zero)
        {
            return false;
        }

        _trackingNativeMenu = true;
        try
        {
            AppendTrayMenu(menu);
            _ = SetForegroundWindow(_windowHandle);
            var selectedId = TrackPopupMenuEx(
                menu,
                GetNativeMenuFlags(),
                point.X,
                point.Y,
                _windowHandle,
                nint.Zero);

            RestoreNotificationAreaFocus();
            _ = PostMessage(_windowHandle, WmNull, nuint.Zero, nint.Zero);
            if (TryMapNativeMenuCommand(selectedId, _menuText, out var command, out var targetLanguage))
            {
                RaiseCommand(command, targetLanguage);
            }

            return true;
        }
        finally
        {
            _trackingNativeMenu = false;
            _ = DestroyMenu(menu);
        }
    }

    private void RestoreNotificationAreaFocus()
    {
        var data = CreateNotifyIconData(0);
        _ = Shell_NotifyIcon(NimSetFocus, ref data);
    }

    private void AppendTrayMenu(nint menu)
    {
        AppendMenuItem(menu, TrayCommandId.Start, _menuText.Start, _menuState.StartEnabled);
        AppendMenuItem(menu, TrayCommandId.Stop, _menuText.Stop, _menuState.StopEnabled);
        AppendLanguageSubmenu(menu);
        AppendMenuItem(menu, TrayCommandId.ForceShow, _menuText.ForceShow, _menuState.ForceShowEnabled);
        if (_menuState.HideTrayVisible)
        {
            AppendMenuItem(menu, TrayCommandId.HideTray, _menuText.HideTray, _menuState.HideTrayEnabled);
        }

        AppendMenuItem(menu, TrayCommandId.ToggleOverlay, _menuText.ToggleOverlay, _menuState.OverlayEnabled);
        AppendMenuItem(menu, TrayCommandId.Restart, _menuText.Restart, enabled: true);
        AppendMenuItem(menu, TrayCommandId.Exit, _menuText.Exit, enabled: true);
    }

    private static void AppendMenuItem(nint menu, TrayCommandId command, string text, bool enabled)
    {
        var flags = MfString | (enabled ? 0 : MfGrayed);
        _ = AppendMenu(menu, flags, GetNativeMenuId(command), string.IsNullOrWhiteSpace(text) ? command.ToString() : text);
    }

    private static uint GetNativeMenuFlags()
    {
        var flags = TpmReturnCmd | TpmRightButton;
        if (GetSystemMetrics(SmMenuDropAlignment) != 0)
        {
            flags |= TpmRightAlign;
        }

        return flags;
    }

    private static nuint GetNativeMenuId(TrayCommandId command)
    {
        return NativeMenuStartId + (uint)command;
    }

    private void AppendLanguageSubmenu(nint menu)
    {
        var languageItems = _menuText.LanguageItems;
        if (languageItems is not { Count: > 0 })
        {
            return;
        }

        var languageMenu = CreatePopupMenu();
        if (languageMenu == nint.Zero)
        {
            return;
        }

        try
        {
            for (var index = 0; index < languageItems.Count; index++)
            {
                var item = languageItems[index];
                if (string.IsNullOrWhiteSpace(item.Language))
                {
                    continue;
                }

                var text = string.IsNullOrWhiteSpace(item.Text) ? item.Language : item.Text;
                _ = AppendMenu(languageMenu, MfString, NativeLanguageMenuStartId + (uint)index, text);
            }

            if (AppendMenu(menu, MfString | MfPopup, unchecked((nuint)languageMenu), _menuText.SwitchLanguage))
            {
                languageMenu = nint.Zero;
            }
        }
        finally
        {
            if (languageMenu != nint.Zero)
            {
                _ = DestroyMenu(languageMenu);
            }
        }
    }

    internal static bool TryMapNativeMenuCommand(
        uint selectedId,
        TrayMenuText menuText,
        out TrayCommandId command,
        out string? targetLanguage)
    {
        command = default;
        targetLanguage = null;
        if (selectedId < NativeMenuStartId)
        {
            return false;
        }

        var languageItems = menuText.LanguageItems;
        if (selectedId >= NativeLanguageMenuStartId && languageItems is not null)
        {
            var languageIndex = selectedId - NativeLanguageMenuStartId;
            if (languageIndex < languageItems.Count)
            {
                var language = languageItems[(int)languageIndex].Language;
                if (!string.IsNullOrWhiteSpace(language))
                {
                    command = TrayCommandId.SwitchLanguage;
                    targetLanguage = language;
                    return true;
                }
            }

            return false;
        }

        var raw = selectedId - NativeMenuStartId;
        if (!Enum.IsDefined(typeof(TrayCommandId), (int)raw))
        {
            return false;
        }

        command = (TrayCommandId)raw;
        return true;
    }

    internal static bool TryGetActivationCommand(uint eventMessage, out TrayCommandId command)
    {
        command = eventMessage switch
        {
            WmLButtonUp or WmLButtonDblClk => TrayCommandId.ForceShow,
            _ => default,
        };
        return eventMessage is WmLButtonUp or WmLButtonDblClk;
    }

    internal static bool ShouldDispatchPrimaryActivation(
        long currentTick,
        long previousTick,
        uint doubleClickInterval)
        => previousTick < 0 || currentTick - previousTick >= doubleClickInterval;

    private bool TryAcceptPrimaryActivation()
    {
        var currentTick = Environment.TickCount64;
        if (!ShouldDispatchPrimaryActivation(currentTick, _lastPrimaryActivationTick, GetDoubleClickTime()))
        {
            return false;
        }

        _lastPrimaryActivationTick = currentTick;
        return true;
    }

    private static Point GetRectCenter(Rect rect)
    {
        return new Point
        {
            X = rect.Left + ((rect.Right - rect.Left) / 2),
            Y = rect.Top + ((rect.Bottom - rect.Top) / 2),
        };
    }

    private bool TryCreateTrayMenuRequest([NotNullWhen(true)] out TrayMenuRequestEvent? request)
    {
        request = null;
        var timestamp = DateTimeOffset.UtcNow;

        if (!GetCursorPos(out var point))
        {
            return false;
        }

        if (TryGetNotifyIconRect(out var iconRect)
            && IsPointNearRect(point, iconRect, tolerance: 48))
        {
            request = new TrayMenuRequestEvent(
                point.X,
                point.Y,
                Capability.Provider,
                timestamp,
                iconRect.Left,
                iconRect.Top,
                iconRect.Right,
                iconRect.Bottom);
            return true;
        }

        request = new TrayMenuRequestEvent(
            point.X,
            point.Y,
            Capability.Provider,
            timestamp);
        return true;
    }

    private NotifyIconData CreateNotifyIconData(uint flags)
    {
        return new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _windowHandle,
            uID = NotifyIconId,
            uFlags = flags,
            uCallbackMessage = CallbackMessageId,
            hIcon = _iconHandle,
            szTip = Truncate(_toolTip, 127),
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
            guidItem = Guid.Empty,
            hBalloonIcon = nint.Zero,
        };
    }

    private bool TryGetNotifyIconRect(out Rect rect)
    {
        rect = default;
        if (_windowHandle == nint.Zero)
        {
            return false;
        }

        var identifier = new NotifyIconIdentifier
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconIdentifier>(),
            hWnd = _windowHandle,
            uID = NotifyIconId,
            guidItem = Guid.Empty,
        };

        return Shell_NotifyIconGetRect(ref identifier, out rect) == 0;
    }

    private static bool IsPointNearRect(Point point, Rect rect, int tolerance)
    {
        return point.X >= rect.Left - tolerance
            && point.X <= rect.Right + tolerance
            && point.Y >= rect.Top - tolerance
            && point.Y <= rect.Bottom + tolerance;
    }

    private void DestroyWindowResources()
    {
        if (_windowHandle != nint.Zero)
        {
            _ = DestroyWindow(_windowHandle);
            _windowHandle = nint.Zero;
        }

        if (_windowClassAtom != 0)
        {
            _ = UnregisterClass(_windowClassName, GetModuleHandle(null));
            _windowClassAtom = 0;
        }

        _iconAdded = false;
    }

    private static string NormalizeToolTip(string appTitle)
    {
        return string.IsNullOrWhiteSpace(appTitle) ? "MAAUnified" : appTitle.Trim();
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private async Task<PlatformOperationResult> SwitchToFallbackTrayAsync(
        string appTitle,
        Exception exception,
        CancellationToken cancellationToken)
    {
        try
        {
            RemoveIcon();
            DestroyWindowResources();
        }
        catch
        {
            // Best-effort cleanup before switching providers.
        }

        ReleaseIconHandle();
        _initialized = false;
        _fallbackMode = true;
        var fallbackResult = await _fallbackService.InitializeAsync(appTitle, _menuText, cancellationToken);
        if (fallbackResult.Success)
        {
            return PlatformOperation.FallbackSuccess(
                Capability.Provider,
                $"Native tray initialization failed and switched to fallback menu: {exception.Message}",
                "tray.initialize",
                PlatformErrorCodes.TrayFallback);
        }

        return PlatformOperation.Failed(
            Capability.Provider,
            $"Failed to initialize tray service: {exception.Message}",
            PlatformErrorCodes.TrayInitFailed,
            "tray.initialize");
    }

    [DllImport("user32.dll")]
    private static extern nint LoadIcon(nint hInstance, nint lpIconName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandle(string? lpModuleName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, nint[]? phiconLarge, nint[]? phiconSmall, uint nIcons);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out Rect iconLocation);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass([In] ref WndClass lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClass(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProc(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hwnd, nint lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;

        public uint dwState;
        public uint dwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;

        public uint uTimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;

        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClass
    {
        public uint style;
        public TrayWindowProc lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private delegate nint TrayWindowProc(nint hWnd, uint msg, nuint wParam, nint lParam);

    private static nint LoadTrayIconHandle(out bool ownsHandle)
    {
        ownsHandle = false;
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            var largeIcons = new nint[1];
            try
            {
                var extracted = ExtractIconEx(processPath, 0, largeIcons, null, 1);
                if (extracted > 0 && largeIcons[0] != nint.Zero)
                {
                    ownsHandle = true;
                    return largeIcons[0];
                }
            }
            catch
            {
                // Fall back to the default application icon when icon extraction fails.
            }
        }

        return LoadIcon(nint.Zero, DefaultAppIconId);
    }

    private void ReleaseIconHandle()
    {
        if (_ownsIconHandle && _iconHandle != nint.Zero)
        {
            _ = DestroyIcon(_iconHandle);
        }

        _iconHandle = nint.Zero;
        _ownsIconHandle = false;
    }
}

public sealed class AvaloniaTrayIconTrayService : ITrayService, IDisposable
{
    // 1x1 transparent PNG used when no app icon is available.
    private const string DefaultPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO7+N3EAAAAASUVORK5CYII=";
    private static readonly Uri AppIconUri = new("avares://MAAUnified/Assets/Brand/newlogo.ico");

    private readonly CommandNotificationService _notificationFallback = new();
    private readonly WindowMenuTrayService _fallbackService = new();
    private readonly Dictionary<TrayCommandId, NativeMenuItem> _menuItems = new();
    private bool _visible = true;
    private bool _initialized;
    private bool _fallbackMode;
    private TrayMenuState _menuState = new(true, true, true, true, true);
    private TrayMenuText _menuText = TrayMenuText.Default;
    private Avalonia.Controls.TrayIcon? _trayIcon;
    private Avalonia.Controls.TrayIcons? _trayIcons;
    private NativeMenu? _menu;

    public PlatformCapabilityStatus Capability => new(
        Supported: true,
        Message: "System tray integration is available via Avalonia tray icon backend.",
        Provider: "avalonia-trayicon",
        HasFallback: true,
        FallbackMode: "window-menu");

    public event EventHandler<TrayCommandEvent>? CommandInvoked;

    public event EventHandler<TrayMenuRequestEvent>? MenuRequested;

    public event EventHandler<TrayActivationEvent>? ActivationRequested;

    public AvaloniaTrayIconTrayService()
    {
        _fallbackService.CommandInvoked += (_, e) => RaiseCommand(e.Command);
        _fallbackService.ActivationRequested += (_, _) => RaiseActivation();
    }

    public static bool TryCreate([NotNullWhen(true)] out AvaloniaTrayIconTrayService? service)
    {
        service = null;
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            return false;
        }

        if (!PlatformNativeDependencyProbe.HasAssembly("Avalonia.Controls"))
        {
            return false;
        }

        service = new AvaloniaTrayIconTrayService();
        return true;
    }

    public async Task<PlatformOperationResult> InitializeAsync(
        string appTitle,
        TrayMenuText? menuText,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _menuText = menuText ?? TrayMenuText.Default;

        if (_fallbackMode)
        {
            return await _fallbackService.InitializeAsync(appTitle, _menuText, cancellationToken);
        }

        if (_initialized && _trayIcon is not null)
        {
            try
            {
                _trayIcon.ToolTipText = string.IsNullOrWhiteSpace(appTitle) ? "MAAUnified" : appTitle.Trim();
                RebuildMenu();
                ApplyMenuState();
                _trayIcon.IsVisible = _visible;
                return PlatformOperation.NativeSuccess(
                    Capability.Provider,
                    "Tray service already initialized.",
                    "tray.initialize");
            }
            catch (Exception ex)
            {
                return await SwitchToFallbackTrayAsync(appTitle, ex, cancellationToken);
            }
        }

        try
        {
            if (Application.Current is null)
            {
                throw new InvalidOperationException("Avalonia application is not initialized.");
            }

            _trayIcon = new Avalonia.Controls.TrayIcon
            {
                ToolTipText = string.IsNullOrWhiteSpace(appTitle) ? "MAAUnified" : appTitle.Trim(),
                IsVisible = _visible,
                Icon = BuildDefaultIcon(),
            };
            // WPF parity (NotifyIcon.Click -> MainWindowManager.Show): left click on the
            // tray icon shows the main window.
            _trayIcon.Clicked += OnTrayIconClicked;
            RebuildMenu();
            _trayIcons = new Avalonia.Controls.TrayIcons
            {
                _trayIcon,
            };
            Application.Current.SetValue(Avalonia.Controls.TrayIcon.IconsProperty, _trayIcons);

            _initialized = true;
            _fallbackMode = false;
            ApplyMenuState();
            return PlatformOperation.NativeSuccess(
                Capability.Provider,
                "Tray service initialized.",
                "tray.initialize");
        }
        catch (Exception ex)
        {
            return await SwitchToFallbackTrayAsync(appTitle, ex, cancellationToken);
        }
    }

    public Task<PlatformOperationResult> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_fallbackMode)
        {
            return _fallbackService.ShutdownAsync(cancellationToken);
        }

        try
        {
            DisposeNative();
            _initialized = false;
            _fallbackMode = false;
            return Task.FromResult(PlatformOperation.NativeSuccess(
                Capability.Provider,
                "Tray service shutdown completed.",
                "tray.shutdown"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Tray shutdown failed: {ex.Message}",
                PlatformErrorCodes.TrayInitFailed,
                "tray.shutdown"));
        }
    }

    public async Task<PlatformOperationResult> ShowAsync(string title, string message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_fallbackMode)
        {
            return await _fallbackService.ShowAsync(title, message, cancellationToken);
        }

        var fallback = await _notificationFallback.NotifyAsync(title, message, cancellationToken);
        if (!fallback.Success)
        {
            return PlatformOperation.Failed(
                Capability.Provider,
                "Tray notification fallback could not be delivered.",
                PlatformErrorCodes.TrayFallback,
                "tray.show",
                usedFallback: true);
        }

        return PlatformOperation.FallbackSuccess(
            Capability.Provider,
            "Tray notification fallback delivered via notification service.",
            "tray.show",
            PlatformErrorCodes.TrayFallback);
    }

    public Task<PlatformOperationResult> SetMenuStateAsync(TrayMenuState state, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_fallbackMode)
        {
            return _fallbackService.SetMenuStateAsync(state, cancellationToken);
        }

        _menuState = state;
        if (_initialized)
        {
            try
            {
                ApplyMenuState();
            }
            catch (Exception ex)
            {
                return Task.FromResult(PlatformOperation.Failed(
                    Capability.Provider,
                    $"Tray menu state update failed: {ex.Message}",
                    PlatformErrorCodes.TrayMenuDispatchFailed,
                    "tray.setMenuState"));
            }
        }

        return Task.FromResult(PlatformOperation.NativeSuccess(
            Capability.Provider,
            "Tray menu state updated.",
            "tray.setMenuState"));
    }

    public Task<PlatformOperationResult> SetVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_fallbackMode)
        {
            return _fallbackService.SetVisibleAsync(visible, cancellationToken);
        }

        _visible = visible;
        if (_trayIcon is null || !_initialized)
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                "Tray service is not initialized.",
                PlatformErrorCodes.TrayNotInitialized,
                "tray.setVisible"));
        }

        try
        {
            _trayIcon.IsVisible = visible;
            return Task.FromResult(PlatformOperation.NativeSuccess(
                Capability.Provider,
                $"Tray visibility set to {visible}.",
                "tray.setVisible"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Tray visibility update failed: {ex.Message}",
                PlatformErrorCodes.TrayMenuDispatchFailed,
                "tray.setVisible"));
        }
    }

    public void Dispose()
    {
        DisposeNative();
    }

    private void RebuildMenu()
    {
        if (_trayIcon is null)
        {
            return;
        }

        if (_menu is null)
        {
            _menu = new NativeMenu();
            _trayIcon.Menu = _menu;
            _menuItems.Clear();
            AddMenuItem(TrayCommandId.Start, _menuText.Start);
            AddMenuItem(TrayCommandId.Stop, _menuText.Stop);
            _menu.Items.Add(new NativeMenuItemSeparator());
            AddMenuItem(TrayCommandId.ForceShow, _menuText.ForceShow);
            AddMenuItem(TrayCommandId.HideTray, _menuText.HideTray);
            AddMenuItem(TrayCommandId.ToggleOverlay, _menuText.ToggleOverlay);
            AddMenuItem(TrayCommandId.Restart, _menuText.Restart);
            _menu.Items.Add(new NativeMenuItemSeparator());
            AddMenuItem(TrayCommandId.Exit, _menuText.Exit);
            return;
        }

        UpdateMenuItemText(TrayCommandId.Start, _menuText.Start);
        UpdateMenuItemText(TrayCommandId.Stop, _menuText.Stop);
        UpdateMenuItemText(TrayCommandId.ForceShow, _menuText.ForceShow);
        UpdateMenuItemText(TrayCommandId.HideTray, _menuText.HideTray);
        UpdateMenuItemText(TrayCommandId.ToggleOverlay, _menuText.ToggleOverlay);
        UpdateMenuItemText(TrayCommandId.Restart, _menuText.Restart);
        UpdateMenuItemText(TrayCommandId.Exit, _menuText.Exit);
    }

    private void AddMenuItem(TrayCommandId command, string text)
    {
        _menu?.Items.Add(CreateMenuItem(command, text));
    }

    private NativeMenuItem CreateMenuItem(TrayCommandId command, string text)
    {
        var item = new NativeMenuItem(text);
        item.Click += (_, _) => RaiseCommand(command);
        _menuItems[command] = item;
        return item;
    }

    private void UpdateMenuItemText(TrayCommandId command, string text)
    {
        if (_menuItems.TryGetValue(command, out var item))
        {
            item.Header = text;
        }
    }

    private void ApplyMenuState()
    {
        SetEnabled(TrayCommandId.Start, _menuState.StartEnabled);
        SetEnabled(TrayCommandId.Stop, _menuState.StopEnabled);
        SetEnabled(TrayCommandId.ToggleOverlay, _menuState.OverlayEnabled);
        SetEnabled(TrayCommandId.ForceShow, _menuState.ForceShowEnabled);
        SetEnabled(TrayCommandId.HideTray, _menuState.HideTrayEnabled);
        SetEnabled(TrayCommandId.Restart, true);
        SetEnabled(TrayCommandId.Exit, true);
    }

    private void SetEnabled(TrayCommandId command, bool enabled)
    {
        if (_menuItems.TryGetValue(command, out var item))
        {
            item.IsEnabled = enabled;
        }
    }

    private void RaiseCommand(TrayCommandId command)
    {
        try
        {
            CommandInvoked?.Invoke(this, new TrayCommandEvent(command, Capability.Provider, DateTimeOffset.UtcNow));
        }
        catch
        {
            // Ignore user event exceptions to avoid destabilizing tray message loop.
        }
    }

    private void OnTrayIconClicked(object? sender, EventArgs e)
    {
        RaiseActivation();
    }

    private void RaiseActivation()
    {
        try
        {
            ActivationRequested?.Invoke(this, new TrayActivationEvent(Capability.Provider, DateTimeOffset.UtcNow));
        }
        catch
        {
            // Ignore user event exceptions to avoid destabilizing tray event dispatch.
        }
    }

    private async Task<PlatformOperationResult> SwitchToFallbackTrayAsync(
        string appTitle,
        Exception exception,
        CancellationToken cancellationToken)
    {
        try
        {
            DisposeNative();
        }
        catch
        {
            // Best-effort cleanup before switching providers.
        }

        _initialized = false;
        _fallbackMode = true;
        var fallbackResult = await _fallbackService.InitializeAsync(appTitle, _menuText, cancellationToken);
        if (fallbackResult.Success)
        {
            return PlatformOperation.FallbackSuccess(
                Capability.Provider,
                $"Native tray initialization failed and switched to fallback menu: {exception.Message}",
                "tray.initialize",
                PlatformErrorCodes.TrayFallback);
        }

        return PlatformOperation.Failed(
            Capability.Provider,
            $"Failed to initialize tray service: {exception.Message}",
            PlatformErrorCodes.TrayInitFailed,
            "tray.initialize");
    }

    private static WindowIcon BuildDefaultIcon()
    {
        try
        {
            using var stream = AssetLoader.Open(AppIconUri);
            return new WindowIcon(stream);
        }
        catch
        {
            var stream = new MemoryStream(Convert.FromBase64String(DefaultPngBase64));
            return new WindowIcon(stream);
        }
    }

    private void DisposeNative()
    {
        try
        {
            if (Application.Current is not null)
            {
                Application.Current.SetValue(Avalonia.Controls.TrayIcon.IconsProperty, null);
            }
        }
        catch
        {
            // Tray cleanup is best-effort.
        }

        try
        {
            if (_trayIcon is not null)
            {
                _trayIcon.Clicked -= OnTrayIconClicked;
                _trayIcon.Dispose();
            }
        }
        catch
        {
            // Tray cleanup is best-effort.
        }
        _trayIcon = null;
        _trayIcons?.Clear();
        _trayIcons = null;
        _menu = null;
        _menuItems.Clear();
    }
}

public sealed class DesktopNotificationService : INotificationService, INotificationInteractionSource, IDisposable
{
    private const int PendingActivationLimit = 8;
    private readonly CommandNotificationService _fallback = new();
    private readonly object _nativeAdapterGate = new();
    private readonly object _activationGate = new();
    private readonly BufferedNotificationActivationSource _activationSource = new(PendingActivationLimit);
    private readonly string _appName;
    private INotificationPoster? _nativeAdapter;
    private string? _nativeAdapterFailureReason;
    private bool _nativeAdapterInitialized;
    private bool _disposed;

    public DesktopNotificationService()
    {
        _appName = "MaaAssistantArknights";
    }

    internal DesktopNotificationService(INotificationPoster nativeAdapter)
        : this()
    {
        AttachNativeAdapter(nativeAdapter);
        _nativeAdapterInitialized = true;
    }

    public event EventHandler<NotificationActionActivatedEventArgs>? ActionActivated
    {
        add => _activationSource.ActionActivated += value;
        remove => _activationSource.ActionActivated -= value;
    }

    public event EventHandler<InAppNotificationRequestedEventArgs>? InAppNotificationRequested;

    public PlatformCapabilityStatus Capability => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240)
        ? new PlatformCapabilityStatus(
            Supported: true,
            Message: "System notification uses the Windows Toast backend.",
            Provider: "windows-toast",
            HasFallback: true,
            FallbackMode: "in-app")
        : OperatingSystem.IsMacOS()
            ? new PlatformCapabilityStatus(
                Supported: true,
                Message: "System notification uses the macOS UserNotifications backend and falls back to NSUserNotificationCenter for unsigned builds; both require an application bundle.",
                Provider: MacUserNotificationCenterPoster.ProviderName,
                HasFallback: true,
                FallbackMode: "command-or-in-app")
            : new PlatformCapabilityStatus(
                Supported: true,
                Message: "System notification uses DesktopNotifications backend when available.",
                Provider: "desktop-notifications",
                HasFallback: true,
                FallbackMode: "command-or-in-app");

    public static bool TryCreate([NotNullWhen(true)] out DesktopNotificationService? service)
    {
        service = null;
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            return false;
        }

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240))
        {
            if (!WindowsToastNotificationPoster.TryCreate(out var windowsToast))
            {
                return false;
            }

            service = new DesktopNotificationService(windowsToast);
            return true;
        }

        if (OperatingSystem.IsMacOS())
        {
            // macOS has no D-Bus, so the DesktopNotifications package used on Linux never
            // applies here. This service still owns the command/in-app fallback chain, and
            // reports the real backend status through GetAvailability.
            service = new DesktopNotificationService();
            return true;
        }

        if (!PlatformNativeDependencyProbe.HasAssembly("DesktopNotifications"))
        {
            return false;
        }

        service = new DesktopNotificationService();
        return true;
    }

    public NotificationAvailabilityStatus GetAvailability()
    {
        try
        {
            var nativeAdapter = EnsureNativeAdapter();
            if (nativeAdapter is null)
            {
                return new NotificationAvailabilityStatus(
                    false,
                    DescribeMissingNativeAdapter(),
                    NotificationAvailabilityReason.BackendUnavailable);
            }

            return nativeAdapter.GetAvailability();
        }
        catch (Exception ex)
        {
            return new NotificationAvailabilityStatus(
                false,
                ex.Message,
                NotificationAvailabilityReason.BackendUnavailable);
        }
    }

    public async Task<PlatformOperationResult> NotifyAsync(string title, string message, CancellationToken cancellationToken = default)
        => await NotifyAsync(new SystemNotificationRequest(title, message), cancellationToken);

    public async Task<PlatformOperationResult> NotifyAsync(
        SystemNotificationRequest notification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        cancellationToken.ThrowIfCancellationRequested();
        if (!notification.UseSystemNotification)
        {
            return await NotifyFallbackAsync(
                notification,
                "System notifications are disabled in application settings.",
                cancellationToken,
                forceInApp: true);
        }

        try
        {
            var nativeAdapter = EnsureNativeAdapter();
            if (nativeAdapter is null)
            {
                return await NotifyFallbackAsync(notification, DescribeMissingNativeAdapter(), cancellationToken);
            }

            var availability = nativeAdapter.GetAvailability();
            if (!availability.IsAvailable)
            {
                return await NotifyFallbackAsync(
                    notification,
                    $"Native notification backend is unavailable: {availability.Detail}",
                    cancellationToken);
            }

            await nativeAdapter.ShowAsync(notification, cancellationToken);
            return PlatformOperation.NativeSuccess(nativeAdapter.Capability.Provider, "System notification dispatched.", "notification.notify");
        }
        catch (Exception ex)
        {
            return await NotifyFallbackAsync(
                notification,
                $"Native notification dispatch failed: {ex.Message}",
                cancellationToken);
        }
    }

    private async Task<PlatformOperationResult> NotifyFallbackAsync(
        SystemNotificationRequest notification,
        string reason,
        CancellationToken cancellationToken,
        bool forceInApp = false)
    {
        if (forceInApp
            || OperatingSystem.IsWindows()
            || string.Equals(_nativeAdapter?.Capability.Provider, "windows-toast", StringComparison.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvokeInAppNotificationRequestedSafely(new InAppNotificationRequestedEventArgs(notification, reason));
            return PlatformOperation.FallbackSuccess(
                Capability.Provider,
                $"{reason} Switched to in-app notification.",
                "notification.notify",
                PlatformErrorCodes.NotificationFallback);
        }

        var fallbackResult = await _fallback.NotifyAsync(notification, cancellationToken);
        if (!fallbackResult.Success)
        {
            return PlatformOperation.Failed(
                Capability.Provider,
                $"{reason} Fallback notification also failed.",
                PlatformErrorCodes.NotificationSendFailed,
                "notification.notify",
                usedFallback: true);
        }

        return PlatformOperation.FallbackSuccess(
            Capability.Provider,
            $"{reason} Switched to fallback notification provider.",
            "notification.notify",
            PlatformErrorCodes.NotificationFallback);
    }

    /// <summary>
    /// Explains why no native poster was created, so the platform event log and the settings
    /// page show an actionable reason instead of a generic "backend unavailable".
    /// </summary>
    private string DescribeMissingNativeAdapter()
    {
        if (_nativeAdapterFailureReason is { Length: > 0 } reason)
        {
            return reason;
        }

        if (OperatingSystem.IsMacOS())
        {
            return "The macOS notification backend requires running from an application bundle with its own bundle identifier; "
                + "a bare executable cannot post system notifications.";
        }

        return "Native notification backend is unavailable.";
    }

    public void Dispose()
    {
        lock (_activationGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _activationSource.Dispose();
        }

        INotificationPoster? nativeAdapter;
        lock (_nativeAdapterGate)
        {
            nativeAdapter = _nativeAdapter;
            _nativeAdapter = null;
            _nativeAdapterInitialized = true;
        }

        if (nativeAdapter is not null)
        {
            nativeAdapter.ActionActivated -= OnNativeActionActivated;
            nativeAdapter.Dispose();
        }
    }

    private INotificationPoster? EnsureNativeAdapter()
    {
        lock (_activationGate)
        {
            if (_disposed)
            {
                return null;
            }
        }

        if (_nativeAdapterInitialized)
        {
            return _nativeAdapter;
        }

        lock (_nativeAdapterGate)
        {
            lock (_activationGate)
            {
                if (_disposed)
                {
                    return null;
                }
            }

            if (!_nativeAdapterInitialized)
            {
                INotificationPoster? nativeAdapter;
                if (OperatingSystem.IsWindows())
                {
                    nativeAdapter = WindowsToastNotificationPoster.TryCreate(out var windowsToast) ? windowsToast : null;
                }
                else if (OperatingSystem.IsMacOS())
                {
                    // UNUserNotificationCenter needs the main bundle identifier, so a bare
                    // executable keeps the command fallback instead of requesting a backend
                    // that would crash the process. Unsigned and ad-hoc signed bundles are
                    // rejected by that framework, so the chain retries with the deprecated
                    // but permissive NSUserNotificationCenter API.
                    nativeAdapter = MacNotificationPosterChain.TryCreate(out var macNotifications)
                        ? macNotifications
                        : null;
                }
                else
                {
                    nativeAdapter = DesktopNotificationAdapter.TryCreate(_appName);
                }

                if (nativeAdapter is not null)
                {
                    AttachNativeAdapter(nativeAdapter);
                    _nativeAdapterFailureReason = null;
                }
                else if (OperatingSystem.IsMacOS())
                {
                    _nativeAdapterFailureReason = MacUserNotificationCenterPoster.DescribeUnavailableReason();
                }

                _nativeAdapterInitialized = true;
            }

            return _nativeAdapter;
        }
    }

    private void AttachNativeAdapter(INotificationPoster nativeAdapter)
    {
        _nativeAdapter = nativeAdapter;
        nativeAdapter.ActionActivated += OnNativeActionActivated;
    }

    private void OnNativeActionActivated(object? sender, NotificationActionActivatedEventArgs e)
        => _activationSource.Publish(this, e);

    private void InvokeInAppNotificationRequestedSafely(InAppNotificationRequestedEventArgs eventArgs)
    {
        var handlers = InAppNotificationRequested;
        if (handlers is null)
        {
            return;
        }

        foreach (EventHandler<InAppNotificationRequestedEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, eventArgs);
            }
            catch
            {
                // Notification fallback must remain successful if a UI consumer fails.
            }
        }
    }

    private sealed class DesktopNotificationAdapter : INotificationPoster
    {
        private readonly object _manager;
        private readonly MethodInfo _showMethod;
        private readonly Type _notificationType;
        private readonly ConstructorInfo? _notificationCtor;

        private DesktopNotificationAdapter(
            object manager,
            MethodInfo showMethod,
            Type notificationType,
            ConstructorInfo? notificationCtor)
        {
            _manager = manager;
            _showMethod = showMethod;
            _notificationType = notificationType;
            _notificationCtor = notificationCtor;
        }

        public PlatformCapabilityStatus Capability => new(
            Supported: true,
            Message: "System notification uses DesktopNotifications backend when available.",
            Provider: "desktop-notifications",
            HasFallback: true,
            FallbackMode: "command-or-in-app");

        public event EventHandler<NotificationActionActivatedEventArgs>? ActionActivated
        {
            add { }
            remove { }
        }

        public static DesktopNotificationAdapter? TryCreate(string appName)
        {
            try
            {
                var assembly = Assembly.Load("DesktopNotifications");
                var managerType = assembly.GetType("DesktopNotifications.NotificationManager");
                var notificationType = assembly.GetType("DesktopNotifications.Notification");
                if (managerType is null || notificationType is null)
                {
                    return null;
                }

                var manager = CreateManagerInstance(managerType, assembly, appName);
                if (manager is null)
                {
                    return null;
                }

                var showMethod = managerType
                    .GetMethods(BindingFlags.Instance | BindingFlags.Public)
                    .FirstOrDefault(m =>
                    {
                        if (!string.Equals(m.Name, "ShowNotification", StringComparison.Ordinal))
                        {
                            return false;
                        }

                        var parameters = m.GetParameters();
                        return parameters.Length == 1 && parameters[0].ParameterType.IsAssignableFrom(notificationType);
                    });

                if (showMethod is null)
                {
                    return null;
                }

                var ctor = notificationType.GetConstructors(BindingFlags.Instance | BindingFlags.Public)
                    .OrderBy(c => c.GetParameters().Length)
                    .FirstOrDefault();

                return new DesktopNotificationAdapter(manager, showMethod, notificationType, ctor);
            }
            catch
            {
                return null;
            }
        }

        public NotificationAvailabilityStatus GetAvailability() => new(true, string.Empty);

        public async Task ShowAsync(SystemNotificationRequest notification, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nativeNotification = CreateNotification(notification.Title, notification.Message);
            var result = _showMethod.Invoke(_manager, new[] { nativeNotification });
            if (result is Task task)
            {
                await task.WaitAsync(cancellationToken);
            }
        }

        public void Dispose()
        {
            if (_manager is IDisposable disposable)
            {
                disposable.Dispose();
                return;
            }

            var disposeMethod = _manager.GetType().GetMethod(
                "Dispose",
                BindingFlags.Instance | BindingFlags.Public,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            disposeMethod?.Invoke(_manager, null);
        }

        private object CreateNotification(string title, string message)
        {
            object notification;
            if (_notificationCtor is not null)
            {
                var args = _notificationCtor
                    .GetParameters()
                    .Select(p => BuildConstructorArgument(p, title, message))
                    .ToArray();
                notification = _notificationCtor.Invoke(args);
            }
            else
            {
                notification = Activator.CreateInstance(_notificationType)
                    ?? throw new InvalidOperationException("Cannot create notification object.");
            }

            SetProperty(notification, "Title", title);
            SetProperty(notification, "Body", message);
            return notification;
        }

        private static object? CreateManagerInstance(Type managerType, Assembly assembly, string appName)
        {
            foreach (var ctor in managerType.GetConstructors(BindingFlags.Instance | BindingFlags.Public)
                         .OrderBy(c => c.GetParameters().Length))
            {
                try
                {
                    var args = ctor.GetParameters()
                        .Select(p => BuildManagerArgument(assembly, p, appName))
                        .ToArray();
                    return ctor.Invoke(args);
                }
                catch
                {
                    // try next constructor
                }
            }

            return null;
        }

        private static object? BuildManagerArgument(Assembly assembly, ParameterInfo parameter, string appName)
        {
            if (parameter.ParameterType == typeof(string))
            {
                return appName;
            }

            if (parameter.ParameterType == typeof(bool))
            {
                return false;
            }

            if (parameter.ParameterType == typeof(int))
            {
                return 0;
            }

            if (parameter.ParameterType == typeof(DateTimeOffset))
            {
                return DateTimeOffset.UtcNow;
            }

            var fullName = parameter.ParameterType.FullName ?? string.Empty;
            if (string.Equals(fullName, "DesktopNotifications.Application", StringComparison.Ordinal))
            {
                return CreateByName(assembly, fullName, appName);
            }

            if (string.Equals(fullName, "DesktopNotifications.ApplicationContext", StringComparison.Ordinal))
            {
                var app = CreateByName(assembly, "DesktopNotifications.Application", appName);
                return CreateByName(assembly, fullName, app);
            }

            return parameter.HasDefaultValue
                ? parameter.DefaultValue
                : parameter.ParameterType.IsValueType
                    ? Activator.CreateInstance(parameter.ParameterType)
                    : null;
        }

        private static object? BuildConstructorArgument(ParameterInfo parameter, string title, string message)
        {
            if (parameter.ParameterType == typeof(string))
            {
                if (parameter.Name?.Contains("title", StringComparison.OrdinalIgnoreCase) == true)
                {
                    return title;
                }

                return message;
            }

            if (parameter.ParameterType == typeof(DateTimeOffset))
            {
                return DateTimeOffset.UtcNow;
            }

            if (parameter.ParameterType == typeof(bool))
            {
                return false;
            }

            if (parameter.ParameterType == typeof(int))
            {
                return 0;
            }

            if (parameter.ParameterType == typeof(byte))
            {
                return (byte)0;
            }

            return parameter.HasDefaultValue
                ? parameter.DefaultValue
                : parameter.ParameterType.IsValueType
                    ? Activator.CreateInstance(parameter.ParameterType)
                    : null;
        }

        private static object? CreateByName(Assembly assembly, string typeName, params object?[] args)
        {
            var type = assembly.GetType(typeName);
            if (type is null)
            {
                return null;
            }

            foreach (var ctor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public)
                         .OrderBy(c => c.GetParameters().Length))
            {
                try
                {
                    var ctorParams = ctor.GetParameters();
                    if (ctorParams.Length == 0)
                    {
                        return ctor.Invoke(null);
                    }

                    var values = new object?[ctorParams.Length];
                    for (var i = 0; i < ctorParams.Length; i++)
                    {
                        values[i] = i < args.Length
                            ? args[i]
                            : ctorParams[i].HasDefaultValue
                                ? ctorParams[i].DefaultValue
                                : ctorParams[i].ParameterType.IsValueType
                                    ? Activator.CreateInstance(ctorParams[i].ParameterType)
                                    : null;
                    }

                    return ctor.Invoke(values);
                }
                catch
                {
                    // try next constructor
                }
            }

            return null;
        }

        private static void SetProperty(object target, string propertyName, string value)
        {
            var property = target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public);
            if (property?.CanWrite == true && property.PropertyType == typeof(string))
            {
                property.SetValue(target, value);
            }
        }
    }
}

internal interface IWindowsHotkeyReservation
{
    bool TryReserve(HotkeyGesture gesture, nint windowHandle, out int errorCode);

    void Release();
}

internal sealed class Win32HotkeyReservation : IWindowsHotkeyReservation
{
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private static int _nextId = 0x4D20;
    private readonly int _id = Interlocked.Increment(ref _nextId);
    private nint _windowHandle;
    private bool _reserved;

    public bool TryReserve(HotkeyGesture gesture, nint windowHandle, out int errorCode)
    {
        errorCode = 0;
        if (!HotkeyGestureCodec.TryGetWindowsVirtualKey(gesture.Key, out var virtualKey))
        {
            return false;
        }

        var modifiers = (gesture.Alt ? ModAlt : 0)
            | (gesture.Ctrl ? ModControl : 0)
            | (gesture.Shift ? ModShift : 0)
            | (gesture.Meta ? ModWin : 0);
        if (!RegisterHotKey(windowHandle, _id, modifiers, virtualKey))
        {
            errorCode = Marshal.GetLastWin32Error();
            return false;
        }

        _reserved = true;
        _windowHandle = windowHandle;
        return true;
    }

    public void Release()
    {
        if (!_reserved)
        {
            return;
        }

        _ = UnregisterHotKey(_windowHandle, _id);
        _reserved = false;
        _windowHandle = nint.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);
}

public sealed class SharpHookGlobalHotkeyService : IGlobalHotkeyService, IDisposable
{
    private static readonly TimeSpan DefaultStartupProbeWindow = TimeSpan.FromMilliseconds(250);
    private readonly object _syncRoot = new();
    private readonly Dictionary<string, RegisteredHotkey> _registeredByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _registeredByChord = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<IGlobalKeyboardHook> _hookFactory;
    private readonly Func<IWindowsHotkeyReservation>? _windowsReservationFactory;
    private readonly TimeSpan _startupProbeWindow;
    private readonly Dictionary<string, IWindowsHotkeyReservation> _windowsReservationsByName = new(StringComparer.OrdinalIgnoreCase);
    private HotkeyHostContext _hostContext = new(nint.Zero, string.Empty, string.Empty);
    private IGlobalKeyboardHook? _hook;
    private Task? _hookTask;

    public PlatformCapabilityStatus Capability => new(
        Supported: true,
        Message: "Global hotkeys are available via SharpHook backend.",
        Provider: "sharp-hook",
        HasFallback: true,
        FallbackMode: "window-scoped");

    public event EventHandler<GlobalHotkeyTriggeredEvent>? Triggered;

    internal SharpHookGlobalHotkeyService(
        Func<IGlobalKeyboardHook>? hookFactory = null,
        TimeSpan? startupProbeWindow = null,
        Func<IWindowsHotkeyReservation>? windowsReservationFactory = null)
    {
        _hookFactory = hookFactory ?? (() => new SharpHookEventLoopKeyboardHook());
        _startupProbeWindow = startupProbeWindow ?? DefaultStartupProbeWindow;
        _windowsReservationFactory = windowsReservationFactory;
        if (_windowsReservationFactory is null && OperatingSystem.IsWindows())
        {
            _windowsReservationFactory = static () => new Win32HotkeyReservation();
        }
    }

    public static bool TryCreate([NotNullWhen(true)] out SharpHookGlobalHotkeyService? service)
    {
        service = null;
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            return false;
        }

        if (!PlatformNativeDependencyProbe.HasAssembly("SharpHook"))
        {
            return false;
        }

        service = new SharpHookGlobalHotkeyService();
        return true;
    }

    public async Task<PlatformOperationResult> RegisterAsync(string name, string gesture, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(name))
        {
            return PlatformOperation.Failed(
                Capability.Provider,
                "Hotkey name cannot be empty.",
                PlatformErrorCodes.HotkeyNameMissing,
                "hotkey.register");
        }

        if (!TryParseGesture(gesture, out var binding))
        {
            return PlatformOperation.Failed(
                Capability.Provider,
                "Invalid hotkey gesture format.",
                PlatformErrorCodes.HotkeyInvalidGesture,
                "hotkey.register");
        }

        RegisteredHotkey? previous;
        IWindowsHotkeyReservation? previousReservation;
        nint hostWindowHandle;
        lock (_syncRoot)
        {
            previous = _registeredByName.TryGetValue(name, out var existingPrevious)
                ? existingPrevious
                : null;
            _windowsReservationsByName.TryGetValue(name, out previousReservation);
            hostWindowHandle = _hostContext.WindowHandle;
            if (previous.HasValue
                && string.Equals(previous.Value.ChordKey, binding.ChordKey, StringComparison.Ordinal))
            {
                return PlatformOperation.NativeSuccess(
                    Capability.Provider,
                    $"Global hotkey already registered: {name} => {binding.NormalizedGesture}",
                    "hotkey.register");
            }

            if (_registeredByChord.TryGetValue(binding.ChordKey, out var existingName)
                && !string.Equals(existingName, name, StringComparison.OrdinalIgnoreCase))
            {
                return PlatformOperation.Failed(
                    Capability.Provider,
                    "Hotkey gesture already in use.",
                    PlatformErrorCodes.HotkeyConflict,
                    "hotkey.register");
            }

        }

        IWindowsHotkeyReservation? reservation = null;
        if (_windowsReservationFactory is not null)
        {
            previousReservation?.Release();
            reservation = _windowsReservationFactory();
            if (!TryReserveWindowsHotkey(reservation, binding, hostWindowHandle, out var reservationError))
            {
                RestoreWindowsReservation(previousReservation, previous, hostWindowHandle);
                return reservationError;
            }
        }

        lock (_syncRoot)
        {
            if (previous.HasValue)
            {
                _registeredByChord.Remove(previous.Value.ChordKey);
            }

            _registeredByName[name] = binding with { Name = name };
            _registeredByChord[binding.ChordKey] = name;
            if (previousReservation is not null)
            {
                _windowsReservationsByName.Remove(name);
            }

            if (reservation is not null)
            {
                _windowsReservationsByName[name] = reservation;
            }
        }

        var hookResult = await EnsureHookStartedAsync(cancellationToken);
        if (!hookResult.Success)
        {
            reservation?.Release();
            lock (_syncRoot)
            {
                if (_registeredByName.TryGetValue(name, out var rollback) && rollback.ChordKey == binding.ChordKey)
                {
                    _registeredByName.Remove(name);
                    _registeredByChord.Remove(binding.ChordKey);
                }

                _windowsReservationsByName.Remove(name);
                if (previous.HasValue)
                {
                    _registeredByName[name] = previous.Value;
                    _registeredByChord[previous.Value.ChordKey] = name;
                }

                if (previousReservation is not null)
                {
                    _windowsReservationsByName[name] = previousReservation;
                }
            }

            RestoreWindowsReservation(previousReservation, previous, hostWindowHandle);

            return hookResult;
        }

        return PlatformOperation.NativeSuccess(
            Capability.Provider,
            $"Global hotkey registered: {name} => {binding.NormalizedGesture}",
            "hotkey.register");
    }

    public Task<PlatformOperationResult> UnregisterAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(name))
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                "Hotkey name cannot be empty.",
                PlatformErrorCodes.HotkeyNameMissing,
                "hotkey.unregister"));
        }

        bool removed;
        IWindowsHotkeyReservation? reservation;
        lock (_syncRoot)
        {
            removed = _registeredByName.Remove(name, out var existing);
            _windowsReservationsByName.Remove(name, out reservation);
            if (removed)
            {
                _registeredByChord.Remove(existing.ChordKey);
            }
        }

        reservation?.Release();

        if (!removed)
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Hotkey `{name}` was not registered.",
                PlatformErrorCodes.HotkeyNotFound,
                "hotkey.unregister"));
        }

        StopHookIfIdle();
        return Task.FromResult(PlatformOperation.NativeSuccess(
            Capability.Provider,
            $"Global hotkey unregistered: {name}",
            "hotkey.unregister"));
    }

    public void Dispose()
    {
        lock (_syncRoot)
        {
            StopHookUnsafe();
            _registeredByName.Clear();
            _registeredByChord.Clear();
            foreach (var reservation in _windowsReservationsByName.Values)
            {
                reservation.Release();
            }

            _windowsReservationsByName.Clear();
        }
    }

    public Task<PlatformOperationResult> ConfigureHostContextAsync(
        HotkeyHostContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_syncRoot)
        {
            _hostContext = context;
        }

        return Task.FromResult(PlatformOperation.NativeSuccess(
            Capability.Provider,
            "Captured hotkey host window context.",
            "hotkey.configure-host"));
    }

    private async Task<PlatformOperationResult> EnsureHookStartedAsync(CancellationToken cancellationToken)
    {
        IGlobalKeyboardHook? createdHook = null;
        Task? createdHookTask = null;

        lock (_syncRoot)
        {
            if (_hook is not null)
            {
                return PlatformOperation.NativeSuccess(Capability.Provider, "Global hook already running.", "hotkey.hook");
            }

            try
            {
                createdHook = _hookFactory();
                createdHook.KeyPressed += OnHookKeyPressed;
                createdHookTask = createdHook.RunAsync();
                _hook = createdHook;
                _hookTask = createdHookTask;
                _hookTask.ContinueWith(
                    ObserveHookCompletion,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                StopHookUnsafe();
                return CreateHookFailureResult(ex);
            }
        }

        var startupFailure = await WaitForImmediateHookFailureAsync(createdHookTask!, cancellationToken);
        if (startupFailure is null)
        {
            return PlatformOperation.NativeSuccess(Capability.Provider, "Global hook started.", "hotkey.hook");
        }

        lock (_syncRoot)
        {
            if (ReferenceEquals(_hook, createdHook) || ReferenceEquals(_hookTask, createdHookTask))
            {
                StopHookUnsafe();
            }
        }

        return CreateHookFailureResult(startupFailure);
    }

    private void StopHookIfIdle()
    {
        lock (_syncRoot)
        {
            if (_registeredByName.Count == 0)
            {
                StopHookUnsafe();
            }
        }
    }

    private void StopHookUnsafe()
    {
        try
        {
            if (_hook is not null)
            {
                _hook.KeyPressed -= OnHookKeyPressed;
                _hook.Stop();
                _hook.Dispose();
            }
        }
        catch
        {
            // ignored
        }
        finally
        {
            _hook = null;
            _hookTask = null;
        }
    }

    private async Task<Exception?> WaitForImmediateHookFailureAsync(Task hookTask, CancellationToken cancellationToken)
    {
        if (_startupProbeWindow <= TimeSpan.Zero)
        {
            return ExtractHookFailure(hookTask);
        }

        if (!hookTask.IsCompleted)
        {
            var delayTask = Task.Delay(_startupProbeWindow, cancellationToken);
            var completedTask = await Task.WhenAny(hookTask, delayTask);
            if (ReferenceEquals(completedTask, delayTask))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }
        }

        return ExtractHookFailure(hookTask);
    }

    private void ObserveHookCompletion(Task hookTask)
    {
        var failure = ExtractHookFailure(hookTask);
        if (failure is null)
        {
            return;
        }

        lock (_syncRoot)
        {
            if (ReferenceEquals(_hookTask, hookTask))
            {
                StopHookUnsafe();
            }
        }
    }

    private static Exception? ExtractHookFailure(Task hookTask)
    {
        if (hookTask.IsFaulted)
        {
            var aggregate = hookTask.Exception;
            return aggregate?.InnerExceptions.Count == 1
                ? aggregate.InnerExceptions[0]
                : aggregate;
        }

        return hookTask.IsCanceled
            ? new OperationCanceledException("Global hotkey hook task was canceled.")
            : null;
    }

    private PlatformOperationResult CreateHookFailureResult(Exception ex)
    {
        return PlatformOperation.Failed(
            Capability.Provider,
            $"Failed to start global hotkey hook: {DescribeHookFailure(ex)}",
            GetHookFailureErrorCode(ex),
            "hotkey.hook");
    }

    private static string DescribeHookFailure(Exception ex)
    {
        return IsAccessibilityApiDisabled(ex)
            ? "macOS Accessibility API is disabled for global keyboard hooks."
            : ex.Message;
    }

    private static string GetHookFailureErrorCode(Exception ex)
    {
        return IsPermissionDenied(ex)
            ? PlatformErrorCodes.HotkeyPermissionDenied
            : PlatformErrorCodes.HotkeyHookStartFailed;
    }

    private static bool IsPermissionDenied(Exception ex)
    {
        return IsAccessibilityApiDisabled(ex)
               || ex.Message.Contains("permission", StringComparison.OrdinalIgnoreCase)
               || ex.Message.Contains("access", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAccessibilityApiDisabled(Exception ex)
    {
        return ex.Message.Contains("ErrorAxApiDisabled", StringComparison.OrdinalIgnoreCase)
               || ex.Message.Contains("ax api", StringComparison.OrdinalIgnoreCase)
               || ex.Message.Contains("accessibility", StringComparison.OrdinalIgnoreCase);
    }

    private void OnHookKeyPressed(object? sender, KeyboardHookEventArgs e)
    {
        RegisteredHotkey? matched = null;
        lock (_syncRoot)
        {
            foreach (var item in _registeredByName.Values)
            {
                if (IsMatch(item, e))
                {
                    matched = item;
                    break;
                }
            }
        }

        if (!matched.HasValue)
        {
            return;
        }

        var hotkey = matched.Value;
        try
        {
            Triggered?.Invoke(this, new GlobalHotkeyTriggeredEvent(
                hotkey.Name,
                hotkey.NormalizedGesture,
                DateTimeOffset.UtcNow));
        }
        catch
        {
            // Ignore callback errors to keep hook thread alive.
        }
    }

    private static bool IsMatch(RegisteredHotkey hotkey, KeyboardHookEventArgs args)
    {
        if (args.Data.KeyCode != hotkey.KeyCode)
        {
            return false;
        }

        var mask = args.RawEvent.Mask;
        var ctrl = mask.HasFlag(EventMask.Ctrl);
        var shift = mask.HasFlag(EventMask.Shift);
        var alt = mask.HasFlag(EventMask.Alt);
        var meta = mask.HasFlag(EventMask.Meta);
        return ctrl == hotkey.Ctrl
               && shift == hotkey.Shift
               && alt == hotkey.Alt
               && meta == hotkey.Meta;
    }

    private static bool TryParseGesture(string gesture, out RegisteredHotkey hotkey)
    {
        hotkey = default;
        if (!HotkeyGestureCodec.TryParse(gesture, out var parsed))
        {
            return false;
        }

        var normalized = parsed.ToStorageString();
        if (!TryParseKeyCode(parsed.Key, out var keyCode))
        {
            return false;
        }

        var chord = $"{(int)keyCode}:{parsed.Ctrl}:{parsed.Shift}:{parsed.Alt}:{parsed.Meta}";
        hotkey = new RegisteredHotkey(
            string.Empty,
            normalized,
            keyCode,
            parsed.Ctrl,
            parsed.Shift,
            parsed.Alt,
            parsed.Meta,
            chord);
        return true;
    }

    private static bool TryParseKeyCode(string token, out KeyCode keyCode)
    {
        keyCode = KeyCode.VcUndefined;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var upper = token.Trim().ToUpperInvariant();
        if (upper.Length == 1 && upper[0] is >= 'A' and <= 'Z')
        {
            return Enum.TryParse($"Vc{upper}", out keyCode);
        }

        if (upper.Length == 1 && upper[0] is >= '0' and <= '9')
        {
            return Enum.TryParse($"Vc{upper}", out keyCode);
        }

        if (upper.StartsWith("NUMPAD", StringComparison.Ordinal)
            && upper.Length == 7
            && upper[6] is >= '0' and <= '9')
        {
            return Enum.TryParse($"VcNumPad{upper[6]}", out keyCode)
                || Enum.TryParse($"VcNumpad{upper[6]}", out keyCode);
        }

        if (upper.StartsWith("F", StringComparison.Ordinal)
            && int.TryParse(upper[1..], out var fn)
            && fn is >= 1 and <= 24)
        {
            return Enum.TryParse($"VcF{fn}", out keyCode);
        }

        return upper switch
        {
            "ENTER" => Enum.TryParse("VcEnter", out keyCode),
            "TAB" => Enum.TryParse("VcTab", out keyCode),
            "SPACE" => Enum.TryParse("VcSpace", out keyCode),
            "ESC" or "ESCAPE" => Enum.TryParse("VcEscape", out keyCode),
            "BACKSPACE" => Enum.TryParse("VcBackspace", out keyCode),
            "DELETE" => Enum.TryParse("VcDelete", out keyCode),
            "INSERT" => Enum.TryParse("VcInsert", out keyCode),
            "HOME" => Enum.TryParse("VcHome", out keyCode),
            "END" => Enum.TryParse("VcEnd", out keyCode),
            "PAGEUP" => Enum.TryParse("VcPageUp", out keyCode),
            "PAGEDOWN" => Enum.TryParse("VcPageDown", out keyCode),
            "LEFT" => Enum.TryParse("VcLeft", out keyCode),
            "UP" => Enum.TryParse("VcUp", out keyCode),
            "RIGHT" => Enum.TryParse("VcRight", out keyCode),
            "DOWN" => Enum.TryParse("VcDown", out keyCode),
            "PLUS" => Enum.TryParse("VcEquals", out keyCode),
            "ADD" => Enum.TryParse("VcNumPadAdd", out keyCode),
            "OEMPLUS" => Enum.TryParse("VcEquals", out keyCode),
            "MINUS" or "OEMMINUS" => Enum.TryParse("VcMinus", out keyCode),
            "SUBTRACT" => Enum.TryParse("VcNumPadSubtract", out keyCode),
            "MULTIPLY" => Enum.TryParse("VcNumPadMultiply", out keyCode),
            "DIVIDE" => Enum.TryParse("VcNumPadDivide", out keyCode),
            "DECIMAL" => Enum.TryParse("VcNumPadDecimal", out keyCode),
            "SEPARATOR" => Enum.TryParse("VcNumPadSeparator", out keyCode),
            "OEM1" => Enum.TryParse("VcSemicolon", out keyCode),
            "OEMCOMMA" => Enum.TryParse("VcComma", out keyCode),
            "OEMPERIOD" => Enum.TryParse("VcPeriod", out keyCode),
            "OEMQUESTION" => Enum.TryParse("VcSlash", out keyCode),
            "OEMTILDE" => Enum.TryParse("VcBackQuote", out keyCode),
            "OEMOPENBRACKETS" => Enum.TryParse("VcOpenBracket", out keyCode),
            "OEMPIPE" => Enum.TryParse("VcBackslash", out keyCode),
            "OEM6" => Enum.TryParse("VcCloseBracket", out keyCode),
            "OEMQUOTES" => Enum.TryParse("VcQuote", out keyCode),
            "OEM102" => Enum.TryParse("Vc102", out keyCode),
            "PAUSE" => Enum.TryParse("VcPause", out keyCode),
            "CANCEL" => Enum.TryParse("VcCancel", out keyCode),
            "CAPSLOCK" or "CAPITAL" => Enum.TryParse("VcCapsLock", out keyCode),
            "PRINTSCREEN" or "SNAPSHOT" => Enum.TryParse("VcPrintScreen", out keyCode),
            "NUMLOCK" => Enum.TryParse("VcNumLock", out keyCode),
            "SCROLL" or "SCROLLLOCK" => Enum.TryParse("VcScrollLock", out keyCode),
            "SLEEP" => Enum.TryParse("VcSleep", out keyCode),
            "HELP" => Enum.TryParse("VcHelp", out keyCode),
            "BROWSERBACK" => Enum.TryParse("VcBrowserBack", out keyCode),
            "BROWSERFORWARD" => Enum.TryParse("VcBrowserForward", out keyCode),
            "BROWSERREFRESH" => Enum.TryParse("VcBrowserRefresh", out keyCode),
            "BROWSERSTOP" => Enum.TryParse("VcBrowserStop", out keyCode),
            "BROWSERSEARCH" => Enum.TryParse("VcBrowserSearch", out keyCode),
            "BROWSERFAVORITES" => Enum.TryParse("VcBrowserFavorites", out keyCode),
            "BROWSERHOME" => Enum.TryParse("VcBrowserHome", out keyCode),
            "VOLUMEMUTE" => Enum.TryParse("VcVolumeMute", out keyCode),
            "VOLUMEDOWN" => Enum.TryParse("VcVolumeDown", out keyCode),
            "VOLUMEUP" => Enum.TryParse("VcVolumeUp", out keyCode),
            "MEDIANEXTTRACK" => Enum.TryParse("VcMediaNext", out keyCode),
            "MEDIAPREVIOUSTRACK" => Enum.TryParse("VcMediaPrevious", out keyCode),
            "MEDIASTOP" => Enum.TryParse("VcMediaStop", out keyCode),
            "MEDIAPLAYPAUSE" => Enum.TryParse("VcMediaPlay", out keyCode),
            "LAUNCHMAIL" => Enum.TryParse("VcAppMail", out keyCode),
            "SELECTMEDIA" => Enum.TryParse("VcMediaSelect", out keyCode),
            "LAUNCHAPPLICATION1" => Enum.TryParse("VcApp1", out keyCode),
            "LAUNCHAPPLICATION2" => Enum.TryParse("VcApp2", out keyCode),
            _ => false,
        };
    }

    private static bool TryReserveWindowsHotkey(
        IWindowsHotkeyReservation reservation,
        RegisteredHotkey binding,
        nint hostWindowHandle,
        out PlatformOperationResult error)
    {
        if (!HotkeyGestureCodec.TryParse(binding.NormalizedGesture, out var gesture))
        {
            error = PlatformOperation.Failed(
                "sharp-hook",
                "The hotkey cannot be represented by the Windows hotkey API.",
                PlatformErrorCodes.HotkeyInvalidGesture,
                "hotkey.register");
            return false;
        }

        if (reservation.TryReserve(gesture, hostWindowHandle, out var nativeError))
        {
            error = default!;
            return true;
        }

        var conflict = nativeError == 1409; // ERROR_HOTKEY_ALREADY_REGISTERED
        error = PlatformOperation.Failed(
            "sharp-hook",
            conflict
                ? $"Global hotkey is already registered by another application: {binding.NormalizedGesture}"
                : $"Windows could not reserve global hotkey `{binding.NormalizedGesture}` (Win32 error {nativeError}).",
            conflict ? PlatformErrorCodes.HotkeyConflict : PlatformErrorCodes.HotkeyNativeRegistrationFailed,
            "hotkey.register");
        return false;
    }

    private static void RestoreWindowsReservation(
        IWindowsHotkeyReservation? reservation,
        RegisteredHotkey? binding,
        nint hostWindowHandle)
    {
        if (reservation is null || !binding.HasValue)
        {
            return;
        }

        if (HotkeyGestureCodec.TryParse(binding.Value.NormalizedGesture, out var gesture))
        {
            _ = reservation.TryReserve(gesture, hostWindowHandle, out _);
        }
    }

    public bool TryGetRegisteredHotkey(string name, out RegisteredHotkeyState state)
    {
        lock (_syncRoot)
        {
            if (!_registeredByName.TryGetValue(name, out var registered))
            {
                state = default!;
                return false;
            }

            state = new RegisteredHotkeyState(
                registered.Name,
                registered.NormalizedGesture,
                HotkeyGestureCodec.FormatDisplay(registered.NormalizedGesture),
                Capability.Provider,
                PlatformExecutionMode.Native);
            return true;
        }
    }

    private readonly record struct RegisteredHotkey(
        string Name,
        string NormalizedGesture,
        KeyCode KeyCode,
        bool Ctrl,
        bool Shift,
        bool Alt,
        bool Meta,
        string ChordKey);
}

public sealed class WindowMenuTrayService : ITrayService
{
    private bool _visible = true;
    private TrayMenuState _menuState = new(true, true, true, true, true);

    public event EventHandler<TrayCommandEvent>? CommandInvoked;

    public event EventHandler<TrayMenuRequestEvent>? MenuRequested;

    // Window-menu fallback has no clickable tray icon; activation is never raised.
    public event EventHandler<TrayActivationEvent>? ActivationRequested;

    public PlatformCapabilityStatus Capability => new(
        Supported: false,
        Message: "System tray native integration is unavailable, fallback to window menu.",
        Provider: "window-menu",
        HasFallback: true,
        FallbackMode: "window-menu");

    public Task<PlatformOperationResult> InitializeAsync(string appTitle, TrayMenuText? menuText, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(PlatformOperation.FallbackSuccess(
            Capability.Provider,
            "Window-menu tray fallback initialized.",
            operationId: "tray.initialize",
            errorCode: PlatformErrorCodes.TrayFallback));
    }

    public Task<PlatformOperationResult> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(PlatformOperation.FallbackSuccess(
            Capability.Provider,
            "Window-menu tray fallback shutdown completed.",
            operationId: "tray.shutdown",
            errorCode: PlatformErrorCodes.TrayFallback));
    }

    public Task<PlatformOperationResult> ShowAsync(string title, string message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(PlatformOperation.FallbackSuccess(
            Capability.Provider,
            $"Window menu fallback message: {title} - {message}",
            operationId: "tray.show",
            errorCode: PlatformErrorCodes.TrayFallback));
    }

    public Task<PlatformOperationResult> SetMenuStateAsync(TrayMenuState state, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _menuState = state;
        return Task.FromResult(PlatformOperation.FallbackSuccess(
            Capability.Provider,
            "Window menu tray state updated.",
            operationId: "tray.setMenuState",
            errorCode: PlatformErrorCodes.TrayFallback));
    }

    public Task<PlatformOperationResult> SetVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _visible = visible;
        return Task.FromResult(PlatformOperation.FallbackSuccess(
            Capability.Provider,
            $"Window menu tray visibility set to {visible}.",
            operationId: "tray.setVisible",
            errorCode: PlatformErrorCodes.TrayFallback));
    }
}

public sealed class CommandNotificationService : INotificationService, INotificationInteractionSource
{
    private readonly PlatformCapabilityStatus _capability;
    private readonly bool _useInAppOnly;

    public CommandNotificationService()
        : this(BuildCapability(), OperatingSystem.IsWindows())
    {
    }

    internal CommandNotificationService(PlatformCapabilityStatus capability, bool useInAppOnly)
    {
        _capability = capability ?? throw new ArgumentNullException(nameof(capability));
        _useInAppOnly = useInAppOnly;
    }

    public PlatformCapabilityStatus Capability => _capability;

    public event EventHandler<NotificationActionActivatedEventArgs>? ActionActivated
    {
        add { }
        remove { }
    }

    public event EventHandler<InAppNotificationRequestedEventArgs>? InAppNotificationRequested;

    public NotificationAvailabilityStatus GetAvailability()
        => _useInAppOnly
            ? new NotificationAvailabilityStatus(
                false,
                _capability.Message,
                NotificationAvailabilityReason.BackendUnavailable)
            : new NotificationAvailabilityStatus(_capability.Supported, _capability.Message);

    public async Task<PlatformOperationResult> NotifyAsync(string title, string message, CancellationToken cancellationToken = default)
        => await NotifyAsync(new SystemNotificationRequest(title, message), cancellationToken);

    public async Task<PlatformOperationResult> NotifyAsync(
        SystemNotificationRequest notification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        cancellationToken.ThrowIfCancellationRequested();

        if (!notification.UseSystemNotification)
        {
            return RequestInAppFallback(notification, "System notifications are disabled in application settings.");
        }

        if (_useInAppOnly)
        {
            return RequestInAppFallback(notification, _capability.Message);
        }

        if (!_capability.Supported)
        {
            return RequestInAppFallback(notification, _capability.Message);
        }

        var command = BuildCommand(notification.Title, notification.Message);
        if (command is null)
        {
            return RequestInAppFallback(notification, "Notification command is unavailable.");
        }

        var result = await ExecuteCommandAsync(command.Value.fileName, command.Value.arguments, cancellationToken);
        if (result.exitCode == 0)
        {
            return PlatformOperation.FallbackSuccess(
                _capability.Provider,
                "System notification dispatched by fallback command provider.",
                operationId: "notification.notify",
                errorCode: PlatformErrorCodes.NotificationFallback);
        }

        return RequestInAppFallback(notification, $"System notification failed (exit={result.exitCode}).");
    }

    private PlatformOperationResult RequestInAppFallback(SystemNotificationRequest notification, string reason)
    {
        InAppNotificationRequested?.Invoke(this, new InAppNotificationRequestedEventArgs(notification, reason));
        return PlatformOperation.FallbackSuccess(
            _capability.Provider,
            $"{reason} Switched to in-app notification.",
            operationId: "notification.notify",
            errorCode: PlatformErrorCodes.NotificationFallback);
    }

    private static PlatformCapabilityStatus BuildCapability()
    {
        if (OperatingSystem.IsLinux())
        {
            return new PlatformCapabilityStatus(
                Supported: IsCommandAvailable("which", "notify-send"),
                Message: "Linux notifications use notify-send.",
                Provider: "notify-send",
                HasFallback: true,
                FallbackMode: "in-app");
        }

        if (OperatingSystem.IsMacOS())
        {
            return new PlatformCapabilityStatus(
                Supported: IsCommandAvailable("which", "osascript"),
                Message: "macOS notifications use osascript.",
                Provider: "osascript",
                HasFallback: true,
                FallbackMode: "in-app");
        }

        if (OperatingSystem.IsWindows())
        {
            return new PlatformCapabilityStatus(
                Supported: true,
                Message: "Windows notification fallback uses in-app notifications.",
                Provider: "in-app",
                HasFallback: true,
                FallbackMode: "in-app");
        }

        return new PlatformCapabilityStatus(
            Supported: false,
            Message: "No supported system notification backend for current platform.",
            Provider: "unknown",
            HasFallback: true,
            FallbackMode: "in-app");
    }

    private static (string fileName, string arguments)? BuildCommand(string title, string message)
    {
        var safeTitle = EscapeSingleLine(title);
        var safeMessage = EscapeSingleLine(message);

        if (OperatingSystem.IsLinux())
        {
            return ("notify-send", $"--app-name MAAUnified \"{safeTitle}\" \"{safeMessage}\"");
        }

        if (OperatingSystem.IsMacOS())
        {
            var script = $"display notification \"{EscapeAppleScript(safeMessage)}\" with title \"{EscapeAppleScript(safeTitle)}\"";
            return ("osascript", $"-e \"{script}\"");
        }

        if (OperatingSystem.IsWindows())
        {
            var escapedTitle = EscapePowerShellLiteral(safeTitle);
            var escapedMessage = EscapePowerShellLiteral(safeMessage);
            var script =
                "$ErrorActionPreference='Stop';" +
                "[Windows.UI.Notifications.ToastNotificationManager,Windows.UI.Notifications,ContentType=WindowsRuntime] > $null;" +
                "$template=[Windows.UI.Notifications.ToastTemplateType]::ToastText02;" +
                "$xml=[Windows.UI.Notifications.ToastNotificationManager]::GetTemplateContent($template);" +
                "$texts=$xml.GetElementsByTagName('text');" +
                $"$texts.Item(0).AppendChild($xml.CreateTextNode('{escapedTitle}')) > $null;" +
                $"$texts.Item(1).AppendChild($xml.CreateTextNode('{escapedMessage}')) > $null;" +
                "$toast=[Windows.UI.Notifications.ToastNotification]::new($xml);" +
                "$notifier=[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('MAAUnified');" +
                "$notifier.Show($toast);";
            return ("powershell", $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"{script}\"");
        }

        return null;
    }

    private static bool IsCommandAvailable(string command, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(command, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            process.WaitForExit(1500);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(int exitCode, string output, string error)> ExecuteCommandAsync(
        string fileName,
        string args,
        CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return (-1, string.Empty, "Process start failed.");
            }

            using var registration = cancellationToken.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // ignored
                }
            });

            await process.WaitForExitAsync(cancellationToken);
            var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = await process.StandardError.ReadToEndAsync(cancellationToken);
            return (process.ExitCode, output, error);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
    }

    private static string EscapeSingleLine(string text)
    {
        return (text ?? string.Empty)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
    }

    private static string EscapeAppleScript(string text)
    {
        return text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    private static string EscapePowerShellLiteral(string text)
    {
        return text.Replace("'", "''", StringComparison.Ordinal);
    }
}

public sealed class WindowScopedHotkeyService : IGlobalHotkeyService
{
    private readonly Dictionary<string, HotkeyGesture> _registeredByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _registeredGestures = new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler<GlobalHotkeyTriggeredEvent>? Triggered;

    public PlatformCapabilityStatus Capability => new(
        Supported: false,
        Message: "Global hotkeys are unavailable, fallback to window-scoped hotkeys.",
        Provider: "window-scoped",
        HasFallback: true,
        FallbackMode: "window-scoped");

    public Task<PlatformOperationResult> RegisterAsync(string name, string gesture, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(name))
        {
            return Task.FromResult(PlatformOperation.Failed(Capability.Provider, "Hotkey name cannot be empty.", PlatformErrorCodes.HotkeyNameMissing, "hotkey.register"));
        }

        if (!HotkeyGestureCodec.TryParse(gesture, out var parsed))
        {
            return Task.FromResult(PlatformOperation.Failed(Capability.Provider, "Invalid hotkey gesture format.", PlatformErrorCodes.HotkeyInvalidGesture, "hotkey.register"));
        }

        var normalizedGesture = parsed.ToStorageString();
        if (_registeredByName.TryGetValue(name, out var existingGesture))
        {
            _registeredGestures.Remove(existingGesture.ToChordKey());
        }

        var chordKey = parsed.ToChordKey();
        if (_registeredGestures.Contains(chordKey))
        {
            return Task.FromResult(PlatformOperation.Failed(Capability.Provider, "Hotkey gesture already in use.", PlatformErrorCodes.HotkeyConflict, "hotkey.register", usedFallback: true));
        }

        _registeredByName[name] = parsed;
        _registeredGestures.Add(chordKey);

        return Task.FromResult(PlatformOperation.FallbackSuccess(
            Capability.Provider,
            $"Window-scoped hotkey registered: {name} => {normalizedGesture}",
            operationId: "hotkey.register",
            errorCode: PlatformErrorCodes.HotkeyFallback));
    }

    public Task<PlatformOperationResult> UnregisterAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(name))
        {
            return Task.FromResult(PlatformOperation.Failed(Capability.Provider, "Hotkey name cannot be empty.", PlatformErrorCodes.HotkeyNameMissing, "hotkey.unregister"));
        }

        if (_registeredByName.TryGetValue(name, out var existingGesture))
        {
            _registeredByName.Remove(name);
            _registeredGestures.Remove(existingGesture.ToChordKey());
            return Task.FromResult(PlatformOperation.FallbackSuccess(
                Capability.Provider,
                $"Window-scoped hotkey unregistered: {name}",
                operationId: "hotkey.unregister",
                errorCode: PlatformErrorCodes.HotkeyFallback));
        }

        return Task.FromResult(PlatformOperation.Failed(
            Capability.Provider,
            $"Hotkey `{name}` was not registered.",
            PlatformErrorCodes.HotkeyNotFound,
            operationId: "hotkey.unregister",
            usedFallback: true));
    }

    public bool TryDispatchWindowScopedHotkey(HotkeyGesture gesture)
    {
        KeyValuePair<string, HotkeyGesture>? matched = null;
        foreach (var item in _registeredByName)
        {
            if (item.Value.ToChordKey() == gesture.ToChordKey())
            {
                matched = item;
                break;
            }
        }

        if (matched is null)
        {
            return false;
        }

        try
        {
            Triggered?.Invoke(this, new GlobalHotkeyTriggeredEvent(
                matched.Value.Key,
                matched.Value.Value.ToStorageString(),
                DateTimeOffset.UtcNow));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryGetRegisteredHotkey(string name, out RegisteredHotkeyState state)
    {
        if (_registeredByName.TryGetValue(name, out var gesture))
        {
            state = new RegisteredHotkeyState(
                name,
                gesture.ToStorageString(),
                HotkeyGestureCodec.FormatDisplay(gesture.ToStorageString()),
                Capability.Provider,
                PlatformExecutionMode.Fallback);
            return true;
        }

        state = default!;
        return false;
    }
}

public sealed class CrossPlatformAutostartService : IAutostartService
{
    private const string WindowsRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly PlatformCapabilityStatus _capability;
    private readonly string _processPath;
    private readonly string _windowsValueName;
    private readonly string _linuxAutostartFile;
    private readonly string _macLaunchAgentFile;

    public CrossPlatformAutostartService()
    {
        _processPath = Environment.ProcessPath ?? string.Empty;

        _windowsValueName = string.IsNullOrWhiteSpace(_processPath)
            ? "MAA_UNIFIED"
            : "MAA_" + ComputeStableHash(_processPath);

        var configDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _linuxAutostartFile = Path.Combine(configDir, "autostart", "maa-unified.desktop");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
        _macLaunchAgentFile = Path.Combine(home, "Library", "LaunchAgents", "io.maa.unified.autostart.plist");

        _capability = BuildCapability();
    }

    public PlatformCapabilityStatus Capability => _capability;

    public Task<PlatformOperationResult<bool>> IsEnabledAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_capability.Supported)
        {
            return Task.FromResult(new PlatformOperationResult<bool>(
                false,
                false,
                _capability.Message,
                PlatformErrorCodes.AutostartUnsupported,
                false,
                _capability.Provider,
                "autostart.query",
                PlatformExecutionMode.Failed));
        }

        try
        {
            var enabled = QueryAutostartEnabled();
            return Task.FromResult(new PlatformOperationResult<bool>(
                true,
                enabled,
                enabled ? "Autostart is enabled." : "Autostart is disabled.",
                null,
                false,
                _capability.Provider,
                "autostart.query",
                PlatformExecutionMode.Native));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new PlatformOperationResult<bool>(
                false,
                false,
                $"Failed to query autostart: {ex.Message}",
                PlatformErrorCodes.AutostartQueryFailed,
                false,
                _capability.Provider,
                "autostart.query",
                PlatformExecutionMode.Failed));
        }
    }

    public async Task<PlatformOperationResult> SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_capability.Supported)
        {
            return PlatformOperation.Failed(_capability.Provider, _capability.Message, PlatformErrorCodes.AutostartUnsupported, "autostart.set");
        }

        if (enabled && OperatingSystem.IsWindows() && IsRunningAsWindowsAdministratorWithUac())
        {
            // WPF parity (AutoStart.SetStart @23ddd271): the denial is surfaced through
            // the localized LaunchOnSystemStartupAdminPrompt guidance; the dedicated
            // error code lets the settings page resolve that localized text.
            return PlatformOperation.Failed(
                _capability.Provider,
                "Autostart cannot be enabled while MAAUnified is running as administrator.",
                PlatformErrorCodes.AutostartAdminDenied,
                "autostart.set");
        }

        if (string.IsNullOrWhiteSpace(_processPath) || !File.Exists(_processPath))
        {
            return PlatformOperation.Failed(_capability.Provider, "Executable path is unavailable for autostart.", PlatformErrorCodes.AutostartExecutableMissing, "autostart.set");
        }

        try
        {
            ApplyAutostart(enabled);
            var current = await IsEnabledAsync(cancellationToken);
            if (!current.Success || current.Value != enabled)
            {
                return PlatformOperation.Failed(_capability.Provider, "Autostart verification failed after update.", PlatformErrorCodes.AutostartVerificationFailed, "autostart.set");
            }

            return PlatformOperation.NativeSuccess(_capability.Provider, $"Autostart set to {enabled}.", "autostart.set");
        }
        catch (Exception ex)
        {
            return PlatformOperation.Failed(_capability.Provider, $"Failed to set autostart: {ex.Message}", PlatformErrorCodes.AutostartSetFailed, "autostart.set");
        }
    }

    private PlatformCapabilityStatus BuildCapability()
    {
        if (OperatingSystem.IsWindows())
        {
            return new PlatformCapabilityStatus(true, "Autostart uses HKCU Run registry entry.", "registry-run", false, null);
        }

        if (OperatingSystem.IsLinux())
        {
            return new PlatformCapabilityStatus(true, "Autostart uses XDG desktop autostart file.", "xdg-autostart", false, null);
        }

        if (OperatingSystem.IsMacOS())
        {
            return new PlatformCapabilityStatus(true, "Autostart uses LaunchAgents plist.", "launch-agent", false, null);
        }

        return new PlatformCapabilityStatus(false, "Autostart is not supported on current platform.", "unsupported", false, null);
    }

    private bool QueryAutostartEnabled()
    {
        if (OperatingSystem.IsWindows())
        {
            if (IsRunningAsWindowsAdministratorWithUac())
            {
                // WPF removes the per-user Run entry while elevated because it
                // would later relaunch unelevated. Preserve that visible state.
                try
                {
                    using var elevatedKey = Registry.CurrentUser.OpenSubKey(WindowsRunKey, writable: true);
                    elevatedKey?.DeleteValue(_windowsValueName, throwOnMissingValue: false);
                }
                catch
                {
                    // CheckStart in the frozen WPF build ignores this cleanup failure.
                }

                return false;
            }

            using var key = Registry.CurrentUser.OpenSubKey(WindowsRunKey, false);
            return key?.GetValue(_windowsValueName) is not null;
        }

        if (OperatingSystem.IsLinux())
        {
            return File.Exists(_linuxAutostartFile);
        }

        if (OperatingSystem.IsMacOS())
        {
            return File.Exists(_macLaunchAgentFile);
        }

        return false;
    }

    private static bool IsRunningAsWindowsAdministratorWithUac()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        bool isAdministrator;
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            isAdministrator = principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }

        return EvaluateAdministratorWithUacPolicy(isAdministrator, ReadWindowsUacPolicyValue);
    }

    private static object? ReadWindowsUacPolicyValue()
    {
        using var policy = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System",
            writable: false);
        return policy?.GetValue("EnableLUA");
    }

    // WPF parity (Bootstrapper.IsUacEnabled @23ddd271): a missing policy key, a
    // non-int EnableLUA value, or an exception while reading the policy are all
    // treated as "UAC enabled". Combined with an elevated identity this refuses
    // autostart enablement instead of silently allowing an elevated install to
    // relaunch unelevated at logon.
    internal static bool EvaluateAdministratorWithUacPolicy(bool isAdministrator, Func<object?> readPolicyValue)
    {
        if (!isAdministrator)
        {
            return false;
        }

        try
        {
            return readPolicyValue() is not int enabled || enabled != 0;
        }
        catch
        {
            return true;
        }
    }

    private void ApplyAutostart(bool enabled)
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Registry.CurrentUser.OpenSubKey(WindowsRunKey, writable: true)
                ?? throw new InvalidOperationException("Cannot open HKCU Run registry key.");

            if (enabled)
            {
                key.SetValue(_windowsValueName, $"\"{_processPath}\"");
            }
            else
            {
                key.DeleteValue(_windowsValueName, throwOnMissingValue: false);
            }

            return;
        }

        if (OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_linuxAutostartFile) ?? string.Empty);
            if (enabled)
            {
                var content = BuildLinuxDesktopEntry(_processPath);
                File.WriteAllText(_linuxAutostartFile, content, Encoding.UTF8);
            }
            else
            {
                File.Delete(_linuxAutostartFile);
            }

            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_macLaunchAgentFile) ?? string.Empty);
            if (enabled)
            {
                var plist = BuildMacLaunchAgentPlist(_processPath);
                File.WriteAllText(_macLaunchAgentFile, plist, Encoding.UTF8);
            }
            else
            {
                File.Delete(_macLaunchAgentFile);
            }
        }
    }

    private static string ComputeStableHash(string input)
    {
        var hash1 = (5381 << 16) + 5381;
        var hash2 = hash1;

        for (var i = 0; i < input.Length; i += 2)
        {
            hash1 = ((hash1 << 5) + hash1) ^ input[i];
            if (i == input.Length - 1)
            {
                break;
            }

            hash2 = ((hash2 << 5) + hash2) ^ input[i + 1];
        }

        return (hash1 + (hash2 * 1566083941)).ToString("X");
    }

    private static string BuildLinuxDesktopEntry(string processPath)
    {
        return new StringBuilder()
            .AppendLine("[Desktop Entry]")
            .AppendLine("Type=Application")
            .AppendLine("Version=1.0")
            .AppendLine("Name=MAAUnified")
            .AppendLine("Comment=Start MAAUnified at login")
            .AppendLine($"Exec=\"{processPath}\"")
            .AppendLine("Terminal=false")
            .AppendLine("X-GNOME-Autostart-enabled=true")
            .ToString();
    }

    private static string BuildMacLaunchAgentPlist(string processPath)
    {
        var escapedPath = processPath
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);

        return new StringBuilder()
            .AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>")
            .AppendLine("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">")
            .AppendLine("<plist version=\"1.0\">")
            .AppendLine("<dict>")
            .AppendLine("  <key>Label</key>")
            .AppendLine("  <string>io.maa.unified.autostart</string>")
            .AppendLine("  <key>ProgramArguments</key>")
            .AppendLine("  <array>")
            .AppendLine($"    <string>{escapedPath}</string>")
            .AppendLine("  </array>")
            .AppendLine("  <key>RunAtLoad</key>")
            .AppendLine("  <true/>")
            .AppendLine("</dict>")
            .AppendLine("</plist>")
            .ToString();
    }
}

public sealed class WindowsOverlayCapabilityService : IOverlayCapabilityService, IAttachWindowTargetFinder, IDisposable
{
    private static readonly nint HwndTopMost = new(-1);
    private static readonly nint HwndNoTopMost = new(-2);
    private const int GwlExStyle = -20;
    private const int GwlHwndParent = -8;
    private const int MaxConsecutiveSyncFailures = 3;
    private const nint WsExLayered = 0x00080000;
    private const nint WsExTransparent = 0x00000020;
    private const nint WsExNoActivate = 0x08000000;
    private const nint WsExTopmost = 0x00000008;
    private const uint LwaAlpha = 0x2;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;

    internal readonly record struct OverlayRect(int Left, int Top, int Right, int Bottom);

    internal interface INativeApi
    {
        IEnumerable<nint> EnumerateWindows();

        bool IsWindow(nint hWnd);

        bool IsWindowVisible(nint hWnd);

        int GetWindowTextLength(nint hWnd);

        string GetWindowText(nint hWnd);

        uint GetWindowThreadProcessId(nint hWnd);

        bool TryGetWindowRect(nint hWnd, out OverlayRect rect);

        bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        bool ShowWindow(nint hWnd, int nCmdShow);

        nint GetWindowLongPtr(nint hWnd, int nIndex);

        int GetLastWin32Error();

        nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

        bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);
    }

    private readonly object _syncRoot = new();
    private readonly INativeApi _api;
    private nint _selectedTarget;
    private nint _hostWindow;
    private bool _clickThrough = true;
    private double _opacity = 0.85d;
    private bool _visible;
    private Timer? _attachSyncTimer;
    private OverlayRect _lastTargetRect;
    private DateTimeOffset _lastSyncAt;
    private string? _lastSyncIssue;
    private int _consecutiveSyncFailures;

    public WindowsOverlayCapabilityService()
        : this(new Win32NativeApi())
    {
    }

    internal WindowsOverlayCapabilityService(INativeApi api)
    {
        _api = api;
    }

    public PlatformCapabilityStatus Capability => new(
        Supported: true,
        Message: "Overlay attachment is available via Win32 window targets.",
        Provider: "win32-overlay",
        HasFallback: true,
        FallbackMode: "preview-and-log");

    public event EventHandler<OverlayStateChangedEvent>? OverlayStateChanged;

    public Task<PlatformOperationResult> BindHostWindowAsync(
        nint hostWindowHandle,
        bool clickThrough,
        double opacity,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (hostWindowHandle == nint.Zero || !_api.IsWindow(hostWindowHandle))
            {
                return Task.FromResult(PlatformOperation.Failed(
                    Capability.Provider,
                    "Overlay host window handle is invalid.",
                    PlatformErrorCodes.OverlayHostNotBound,
                    "overlay.bindHost"));
            }

            _hostWindow = hostWindowHandle;
            _clickThrough = clickThrough;
            _opacity = Math.Clamp(opacity, 0.05d, 1.0d);

            if (!ConfigureHostWindow())
            {
                return Task.FromResult(PlatformOperation.Failed(
                    Capability.Provider,
                    "Failed to configure overlay host window styles.",
                    PlatformErrorCodes.OverlayAttachFailed,
                    "overlay.bindHost"));
            }

            return Task.FromResult(PlatformOperation.NativeSuccess(
                Capability.Provider,
                "Overlay host window bound.",
                "overlay.bindHost"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Overlay host bind failed: {ex.Message}",
                PlatformErrorCodes.OverlayAttachFailed,
                "overlay.bindHost"));
        }
    }

    public Task<PlatformOperationResult<IReadOnlyList<OverlayTarget>>> QueryTargetsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var targets = new List<OverlayTarget>();
            var seen = new HashSet<nint>();

            foreach (var hWnd in _api.EnumerateWindows())
            {
                if (!_api.IsWindowVisible(hWnd))
                {
                    continue;
                }

                var len = _api.GetWindowTextLength(hWnd);
                if (len <= 0)
                {
                    continue;
                }

                var title = _api.GetWindowText(hWnd).Trim();
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var pid = _api.GetWindowThreadProcessId(hWnd);
                if (pid == (uint)Environment.ProcessId)
                {
                    continue;
                }

                if (!seen.Add(hWnd))
                {
                    continue;
                }

                string? processName = null;
                try
                {
                    processName = Process.GetProcessById((int)pid).ProcessName;
                }
                catch
                {
                    // Best-effort metadata for target restore.
                }

                var display = string.IsNullOrWhiteSpace(processName)
                    ? $"{title} (pid:{pid})"
                    : $"{title} - {processName} - {pid}";
                targets.Add(new OverlayTarget(
                    $"hwnd:{hWnd:X}",
                    display,
                    false,
                    NativeHandle: (long)hWnd,
                    ProcessId: (int)pid,
                    ProcessName: processName,
                    WindowTitle: title));
                if (targets.Count >= 80)
                {
                    break;
                }
            }

            targets.Insert(0, new OverlayTarget("preview", "Preview + Logs", true));
            IReadOnlyList<OverlayTarget> resultTargets = targets;
            if (targets.Count <= 1)
            {
                return Task.FromResult(PlatformOperation.FallbackSuccess(
                    Capability.Provider,
                    resultTargets,
                    "No native overlay target is available, switched to preview mode.",
                    "overlay.query-targets",
                    PlatformErrorCodes.OverlayPreviewMode));
            }

            return Task.FromResult(PlatformOperation.NativeSuccess(
                Capability.Provider,
                resultTargets,
                $"Found {targets.Count - 1} native overlay target(s).",
                "overlay.query-targets"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Overlay target query failed: {ex.Message}",
                PlatformErrorCodes.OverlayQueryFailed,
                "overlay.query-targets",
                value: (IReadOnlyList<OverlayTarget>)Array.Empty<OverlayTarget>()));
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<nint> FindVisibleWindowsByExactTitle(string exactTitle)
    {
        // WPF parity (AsstProxy.FindWindowsByName, freeze 23ddd27): visible top-level windows
        // whose raw (untrimmed) title matches exactly; no result cap and no own-process exclusion,
        // unlike the 80-target capped picker enumeration in QueryTargetsAsync.
        var matches = new List<nint>();
        foreach (var hWnd in _api.EnumerateWindows())
        {
            if (!_api.IsWindowVisible(hWnd))
            {
                continue;
            }

            if (_api.GetWindowTextLength(hWnd) <= 0)
            {
                continue;
            }

            if (string.Equals(_api.GetWindowText(hWnd), exactTitle, StringComparison.Ordinal))
            {
                matches.Add(hWnd);
            }
        }

        return matches;
    }

    public Task<PlatformOperationResult> SelectTargetAsync(string targetId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return SelectTargetCore(targetId);
        }
        catch (Exception ex)
        {
            EnterPreviewMode(
                "Overlay target selection failed; switched to Preview + Logs mode.",
                "fallback-enter",
                PlatformErrorCodes.OverlayAttachFailed);
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Overlay target selection failed: {ex.Message}",
                PlatformErrorCodes.OverlayAttachFailed,
                operationId: "overlay.selectTarget"));
        }
    }

    private Task<PlatformOperationResult> SelectTargetCore(string targetId)
    {
        if (string.Equals(targetId, "preview", StringComparison.OrdinalIgnoreCase))
        {
            _selectedTarget = nint.Zero;
            _consecutiveSyncFailures = 0;
            StopAttachSync();
            if (_visible)
            {
                ShowPreviewHostBestEffort();
                EmitStateChanged(
                    OverlayRuntimeMode.Preview,
                    visible: true,
                    targetId: "preview",
                    action: "fallback-enter",
                    message: "Overlay switched to Preview + Logs mode.",
                    usedFallback: true,
                    errorCode: PlatformErrorCodes.OverlayPreviewMode);
            }

            return Task.FromResult(PlatformOperation.FallbackSuccess(
                Capability.Provider,
                "Overlay target switched to preview mode.",
                operationId: "overlay.selectTarget",
                errorCode: PlatformErrorCodes.OverlayPreviewMode));
        }

        if (!TryParseHandle(targetId, out var handle))
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Invalid overlay target id: {targetId}",
                PlatformErrorCodes.OverlayTargetInvalid,
                operationId: "overlay.selectTarget"));
        }

        if (!_api.IsWindow(handle))
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Overlay target is unavailable: 0x{handle:X}",
                PlatformErrorCodes.OverlayTargetGone,
                operationId: "overlay.selectTarget"));
        }

        _selectedTarget = handle;
        _consecutiveSyncFailures = 0;
        if (_visible)
        {
            if (_hostWindow == nint.Zero)
            {
                EnterPreviewMode(
                    "Overlay host is unavailable; switched to Preview + Logs mode.",
                    "fallback-enter",
                    PlatformErrorCodes.OverlayHostNotBound);
                return Task.FromResult(PlatformOperation.Failed(
                    Capability.Provider,
                    "Overlay host is unavailable; switched to Preview + Logs mode.",
                    PlatformErrorCodes.OverlayHostNotBound,
                    operationId: "overlay.selectTarget"));
            }

            if (!ConfigureHostWindow())
            {
                EnterPreviewMode(
                    "Overlay target attach failed; switched to Preview + Logs mode.",
                    "fallback-enter",
                    PlatformErrorCodes.OverlayAttachFailed);
                return Task.FromResult(PlatformOperation.Failed(
                    Capability.Provider,
                    "Overlay target attach failed; switched to Preview + Logs mode.",
                    PlatformErrorCodes.OverlayAttachFailed,
                    operationId: "overlay.selectTarget"));
            }

            if (!TryAttachSelectedTarget(out var attachMessage, out var attachErrorCode))
            {
                return Task.FromResult(PlatformOperation.Failed(
                    Capability.Provider,
                    attachMessage,
                    attachErrorCode,
                    operationId: "overlay.selectTarget"));
            }

            EmitStateChanged(
                OverlayRuntimeMode.Native,
                visible: true,
                targetId: GetSelectedTargetId(),
                action: "target-change",
                message: $"Overlay target changed to 0x{handle:X}.",
                usedFallback: false,
                errorCode: null);
        }

        return Task.FromResult(PlatformOperation.NativeSuccess(
            Capability.Provider,
            $"Overlay target selected: 0x{handle:X}",
            operationId: "overlay.selectTarget"));
    }

    public Task<PlatformOperationResult> SetVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return SetVisibleCore(visible);
        }
        catch (Exception ex)
        {
            EnterPreviewMode(
                "Overlay visibility update failed; switched to Preview + Logs mode.",
                "fallback-enter",
                PlatformErrorCodes.OverlayAttachFailed);
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Overlay visibility update failed: {ex.Message}",
                PlatformErrorCodes.OverlayAttachFailed,
                operationId: "overlay.setVisible"));
        }
    }

    private Task<PlatformOperationResult> SetVisibleCore(bool visible)
    {
        _visible = visible;

        if (!visible)
        {
            _consecutiveSyncFailures = 0;
            StopAttachSync();
            RestoreFloatingZOrder();
            HideHostWindow();
            EmitStateChanged(
                OverlayRuntimeMode.Hidden,
                visible: false,
                targetId: GetSelectedTargetId(),
                action: "hide",
                message: "Overlay hidden.",
                usedFallback: false,
                errorCode: null);
            return Task.FromResult(PlatformOperation.NativeSuccess(
                Capability.Provider,
                "Overlay visibility set to false.",
                operationId: "overlay.setVisible"));
        }

        if (_selectedTarget == nint.Zero)
        {
            _consecutiveSyncFailures = 0;
            StopAttachSync();
            ShowPreviewHostBestEffort();
            EmitStateChanged(
                OverlayRuntimeMode.Preview,
                visible: true,
                targetId: "preview",
                action: "fallback-enter",
                message: "Overlay switched to Preview + Logs mode because no native target is selected.",
                usedFallback: true,
                errorCode: PlatformErrorCodes.OverlayPreviewMode);
            return Task.FromResult(PlatformOperation.FallbackSuccess(
                Capability.Provider,
                "Overlay switched to preview mode because no native target is selected.",
                operationId: "overlay.setVisible",
                errorCode: PlatformErrorCodes.OverlayPreviewMode));
        }

        if (_hostWindow == nint.Zero)
        {
            EnterPreviewMode(
                "Overlay host is unavailable; switched to Preview + Logs mode.",
                "fallback-enter",
                PlatformErrorCodes.OverlayHostNotBound);
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                "Overlay host is unavailable; switched to Preview + Logs mode.",
                PlatformErrorCodes.OverlayHostNotBound,
                operationId: "overlay.setVisible"));
        }

        if (!ConfigureHostWindow())
        {
            EnterPreviewMode(
                "Overlay host configuration failed; switched to Preview + Logs mode.",
                "fallback-enter",
                PlatformErrorCodes.OverlayAttachFailed);
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                "Overlay host configuration failed; switched to Preview + Logs mode.",
                PlatformErrorCodes.OverlayAttachFailed,
                operationId: "overlay.setVisible"));
        }

        if (!TryAttachSelectedTarget(out var attachMessage, out var attachErrorCode))
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                attachMessage,
                attachErrorCode,
                operationId: "overlay.setVisible"));
        }

        EmitStateChanged(
            OverlayRuntimeMode.Native,
            visible: true,
            targetId: GetSelectedTargetId(),
            action: "show-native",
            message: $"Overlay attached to native target: 0x{_selectedTarget:X}.",
            usedFallback: false,
            errorCode: null);

        var extra = _lastSyncAt == default
            ? string.Empty
            : $" last-sync={_lastSyncAt:O}";
        var issue = string.IsNullOrWhiteSpace(_lastSyncIssue)
            ? string.Empty
            : $" issue={_lastSyncIssue}";
        return Task.FromResult(PlatformOperation.NativeSuccess(
            Capability.Provider,
            $"Overlay visibility set to {visible}.{extra}{issue}",
            operationId: "overlay.setVisible"));
    }

    public void Dispose()
    {
        StopAttachSync();
    }

    internal void SyncNowForTesting()
    {
        SyncSelectedTarget();
    }

    private void StartAttachSync()
    {
        lock (_syncRoot)
        {
            _attachSyncTimer ??= new Timer(_ => SyncSelectedTargetSafe(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(300));
        }
    }

    private void StopAttachSync()
    {
        lock (_syncRoot)
        {
            _attachSyncTimer?.Dispose();
            _attachSyncTimer = null;
        }
    }

    private void SyncSelectedTarget()
    {
        var handle = _selectedTarget;
        if (handle == nint.Zero || _hostWindow == nint.Zero || !_visible)
        {
            return;
        }

        if (SyncSelectedTargetCore(handle, ensureVisible: false, out var failureMessage, out var failureCode))
        {
            return;
        }

        if (string.Equals(failureCode, PlatformErrorCodes.OverlayTargetGone, StringComparison.Ordinal))
        {
            EnterPreviewMode(
                "Overlay target was lost; switched to Preview + Logs mode.",
                "target-lost",
                PlatformErrorCodes.OverlayTargetGone);
            return;
        }

        _consecutiveSyncFailures++;
        _lastSyncIssue = failureMessage;
        if (_consecutiveSyncFailures >= MaxConsecutiveSyncFailures)
        {
            EnterPreviewMode(
                "Overlay sync failed repeatedly; switched to Preview + Logs mode.",
                "fallback-enter",
                failureCode);
        }
    }

    private void SyncSelectedTargetSafe()
    {
        try
        {
            SyncSelectedTarget();
        }
        catch
        {
            EnterPreviewMode(
                "Overlay sync failed unexpectedly; switched to Preview + Logs mode.",
                "fallback-enter",
                PlatformErrorCodes.OverlayAttachFailed);
        }
    }

    private bool TryAttachSelectedTarget(out string failureMessage, out string failureCode)
    {
        ApplyTargetOwnedZOrder(_selectedTarget);
        if (!SyncSelectedTargetCore(_selectedTarget, ensureVisible: true, out failureMessage, out failureCode))
        {
            EnterPreviewMode(
                string.Equals(failureCode, PlatformErrorCodes.OverlayTargetGone, StringComparison.Ordinal)
                    ? "Overlay target was lost; switched to Preview + Logs mode."
                    : "Overlay target attach failed; switched to Preview + Logs mode.",
                string.Equals(failureCode, PlatformErrorCodes.OverlayTargetGone, StringComparison.Ordinal)
                    ? "target-lost"
                    : "fallback-enter",
                failureCode);
            return false;
        }

        _consecutiveSyncFailures = 0;
        StartAttachSync();
        return true;
    }

    private bool SyncSelectedTargetCore(nint handle, bool ensureVisible, out string failureMessage, out string failureCode)
    {
        if (handle == nint.Zero || !_api.IsWindow(handle))
        {
            failureMessage = $"Overlay target is unavailable: 0x{handle:X}";
            failureCode = PlatformErrorCodes.OverlayTargetGone;
            return false;
        }

        if (!_api.TryGetWindowRect(handle, out var rect))
        {
            failureMessage = "GetWindowRect failed.";
            failureCode = PlatformErrorCodes.OverlayAttachFailed;
            return false;
        }

        if (!SetHostBounds(rect, ensureVisible))
        {
            failureMessage = "SetWindowPos failed.";
            failureCode = PlatformErrorCodes.OverlayAttachFailed;
            return false;
        }

        _lastTargetRect = rect;
        _lastSyncAt = DateTimeOffset.UtcNow;
        _lastSyncIssue = null;
        _consecutiveSyncFailures = 0;
        failureMessage = string.Empty;
        failureCode = string.Empty;
        return true;
    }

    private void EnterPreviewMode(string message, string action, string? errorCode)
    {
        // Avoid duplicate Preview notifications when concurrent sync callbacks
        // observe the same loss/fallback after the first state transition.
        if (_selectedTarget == nint.Zero
            && string.Equals(_lastSyncIssue, message, StringComparison.Ordinal)
            && (_attachSyncTimer is null || string.Equals(action, "target-lost", StringComparison.Ordinal)))
        {
            return;
        }

        _selectedTarget = nint.Zero;
        _consecutiveSyncFailures = 0;
        _lastSyncIssue = message;
        StopAttachSync();
        if (_visible)
        {
            ShowPreviewHostBestEffort();
        }
        else
        {
            HideHostWindow();
        }
        EmitStateChanged(
            OverlayRuntimeMode.Preview,
            visible: _visible,
            targetId: "preview",
            action: action,
            message: message,
            usedFallback: true,
            errorCode: errorCode);
    }

    private void EmitStateChanged(
        OverlayRuntimeMode mode,
        bool visible,
        string targetId,
        string action,
        string message,
        bool usedFallback,
        string? errorCode)
    {
        try
        {
            OverlayStateChanged?.Invoke(
                this,
                new OverlayStateChangedEvent(
                    mode,
                    visible,
                    targetId,
                    action,
                    message,
                    DateTimeOffset.UtcNow,
                    Capability.Provider,
                    usedFallback,
                    errorCode));
        }
        catch
        {
            // Overlay state consumers must not destabilize native callbacks.
        }
    }

    private string GetSelectedTargetId()
    {
        return _selectedTarget == nint.Zero
            ? "preview"
            : $"hwnd:{_selectedTarget:X}";
    }

    private bool ConfigureHostWindow()
    {
        if (_hostWindow == nint.Zero || !_api.IsWindow(_hostWindow))
        {
            return false;
        }

        var style = _api.GetWindowLongPtr(_hostWindow, GwlExStyle);
        if (style == nint.Zero && _api.GetLastWin32Error() != 0)
        {
            return false;
        }

        style |= WsExLayered;
        style |= WsExNoActivate;
        if (_clickThrough)
        {
            style |= WsExTransparent;
        }
        else
        {
            style &= ~WsExTransparent;
        }

        _ = _api.SetWindowLongPtr(_hostWindow, GwlExStyle, style);
        var alpha = (byte)Math.Round(_opacity * 255d, MidpointRounding.AwayFromZero);
        return _api.SetLayeredWindowAttributes(_hostWindow, 0, alpha, LwaAlpha);
    }

    private bool SetHostBounds(OverlayRect targetRect, bool ensureVisible)
    {
        if (_hostWindow == nint.Zero)
        {
            return false;
        }

        var width = Math.Max(1, targetRect.Right - targetRect.Left);
        var height = Math.Max(1, targetRect.Bottom - targetRect.Top);
        // WPF parity (OverlayWindow.UpdatePosition, freeze 23ddd27): position sync never touches
        // the Z-order and never force-shows the window; the overlay stays above the target through
        // window ownership instead of being globally topmost, and when the owned target is
        // minimized the OS hides the overlay until the target is restored. The host is only shown
        // once when the attach is established (WPF InitializeAndShowAsync -> Show()).
        var flags = SwpNoActivate | SwpNoZOrder | (ensureVisible ? SwpShowWindow : 0u);
        var ok = _api.SetWindowPos(
            _hostWindow,
            nint.Zero,
            targetRect.Left,
            targetRect.Top,
            width,
            height,
            flags);
        if (ok && ensureVisible)
        {
            _ = _api.ShowWindow(_hostWindow, SwShowNoActivate);
        }

        return ok;
    }

    private void ApplyTargetOwnedZOrder(nint targetHandle)
    {
        // WPF parity (OverlayWindow.InitializeAndShowAsync, freeze 23ddd27): the overlay host is
        // owned by the target window (GWLP_HWNDPARENT) so it tracks the target's Z-order instead
        // of staying globally topmost; the Avalonia-level Topmost style is removed for the
        // duration of the native attach.
        if (_hostWindow == nint.Zero || targetHandle == nint.Zero || !_api.IsWindow(_hostWindow))
        {
            return;
        }

        var style = _api.GetWindowLongPtr(_hostWindow, GwlExStyle);
        if (style != nint.Zero || _api.GetLastWin32Error() == 0)
        {
            _ = _api.SetWindowLongPtr(_hostWindow, GwlExStyle, style & ~WsExTopmost);
        }

        _ = _api.SetWindowPos(_hostWindow, HwndNoTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        _ = _api.SetWindowLongPtr(_hostWindow, GwlHwndParent, targetHandle);
    }

    private void RestoreFloatingZOrder()
    {
        // Preview mode keeps MAAUnified's floating topmost presentation (the Avalonia host window
        // is created with Topmost=true); native attach removes it, so restore both the cleared
        // ownership and the topmost band when leaving the native attach.
        if (_hostWindow == nint.Zero || !_api.IsWindow(_hostWindow))
        {
            return;
        }

        _ = _api.SetWindowLongPtr(_hostWindow, GwlHwndParent, nint.Zero);
        var style = _api.GetWindowLongPtr(_hostWindow, GwlExStyle);
        if (style != nint.Zero || _api.GetLastWin32Error() == 0)
        {
            _ = _api.SetWindowLongPtr(_hostWindow, GwlExStyle, style | WsExTopmost);
        }

        _ = _api.SetWindowPos(_hostWindow, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    private void ShowPreviewHostBestEffort()
    {
        try
        {
            if (_hostWindow == nint.Zero || !_api.IsWindow(_hostWindow))
            {
                return;
            }

            if (!ConfigureHostWindow())
            {
                return;
            }

            RestoreFloatingZOrder();

            _ = _api.ShowWindow(_hostWindow, SwShowNoActivate);
        }
        catch
        {
            // Preview fallback is best-effort when native handles are unhealthy.
        }
    }

    private void HideHostWindow()
    {
        try
        {
            if (_hostWindow != nint.Zero && _api.IsWindow(_hostWindow))
            {
                _ = _api.ShowWindow(_hostWindow, SwHide);
            }
        }
        catch
        {
            // Hide is best-effort during fallback/shutdown.
        }
    }

    private static bool TryParseHandle(string targetId, out nint handle)
    {
        handle = nint.Zero;
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return false;
        }

        var payload = targetId.StartsWith("hwnd:", StringComparison.OrdinalIgnoreCase)
            ? targetId[5..]
            : targetId;

        if (!long.TryParse(payload, System.Globalization.NumberStyles.HexNumber, null, out var value)
            && !long.TryParse(payload, out value))
        {
            return false;
        }

        handle = (nint)value;
        return handle != nint.Zero;
    }

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    private sealed class Win32NativeApi : INativeApi
    {
        public IEnumerable<nint> EnumerateWindows()
        {
            var windows = new List<nint>();
            EnumWindows((hWnd, lParam) =>
            {
                _ = lParam;
                windows.Add(hWnd);
                return true;
            }, nint.Zero);
            return windows;
        }

        public bool IsWindow(nint hWnd) => WindowsOverlayCapabilityService.IsWindow(hWnd);

        public bool IsWindowVisible(nint hWnd) => WindowsOverlayCapabilityService.IsWindowVisible(hWnd);

        public int GetWindowTextLength(nint hWnd) => WindowsOverlayCapabilityService.GetWindowTextLength(hWnd);

        public string GetWindowText(nint hWnd)
        {
            var len = GetWindowTextLength(hWnd);
            if (len <= 0)
            {
                return string.Empty;
            }

            var titleBuilder = new StringBuilder(len + 1);
            _ = WindowsOverlayCapabilityService.GetWindowText(hWnd, titleBuilder, titleBuilder.Capacity);
            return titleBuilder.ToString();
        }

        public uint GetWindowThreadProcessId(nint hWnd)
        {
            WindowsOverlayCapabilityService.GetWindowThreadProcessId(hWnd, out var pid);
            return pid;
        }

        public bool TryGetWindowRect(nint hWnd, out OverlayRect rect)
        {
            if (WindowsOverlayCapabilityService.GetWindowRect(hWnd, out var winRect))
            {
                rect = new OverlayRect(winRect.Left, winRect.Top, winRect.Right, winRect.Bottom);
                return true;
            }

            rect = default;
            return false;
        }

        public bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags)
            => WindowsOverlayCapabilityService.SetWindowPos(hWnd, hWndInsertAfter, x, y, cx, cy, uFlags);

        public bool ShowWindow(nint hWnd, int nCmdShow)
            => WindowsOverlayCapabilityService.ShowWindow(hWnd, nCmdShow);

        public nint GetWindowLongPtr(nint hWnd, int nIndex)
            => GetWindowLongPtrCompat(hWnd, nIndex);

        public int GetLastWin32Error()
            => Marshal.GetLastWin32Error();

        public nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong)
            => SetWindowLongPtrCompat(hWnd, nIndex, dwNewLong);

        public bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags)
            => WindowsOverlayCapabilityService.SetLayeredWindowAttributes(hwnd, crKey, bAlpha, dwFlags);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out WinRect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        nint hWnd,
        nint hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr64(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr64(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(nint hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    private static nint GetWindowLongPtrCompat(nint hWnd, int nIndex)
    {
        return IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, nIndex)
            : new nint(GetWindowLong32(hWnd, nIndex));
    }

    private static nint SetWindowLongPtrCompat(nint hWnd, int nIndex, nint dwNewLong)
    {
        return IntPtr.Size == 8
            ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong)
            : new nint(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));
    }
}

public sealed class LinuxOverlayCapabilityService : IOverlayCapabilityService
{
    private const int MaxTargets = 80;
    private const int MaxConsecutiveSyncFailures = 3;
    private const int NativeAttachInset = 8;
    private readonly IX11WindowEnumerator _x11WindowEnumerator;
    private readonly ICommandRunner _commandRunner;
    private readonly object _syncRoot = new();
    private nint _hostWindow;
    private nint _selectedTarget;
    private string _selectedTargetId = "preview";
    private bool _clickThrough = true;
    private bool _visible;
    private Timer? _attachSyncTimer;
    private int _consecutiveSyncFailures;
    private DateTimeOffset _lastSyncAt;
    private string? _lastSyncIssue;

    internal interface IX11WindowEnumerator
    {
        IReadOnlyList<OverlayTarget> EnumerateTargets(int currentProcessId);
    }

    internal interface ICommandRunner
    {
        Task<CommandResult> RunAsync(string fileName, string arguments, CancellationToken cancellationToken);
    }

    internal sealed record CommandResult(int ExitCode, string StandardOutput, string StandardError);

    public LinuxOverlayCapabilityService()
        : this(new NativeX11WindowEnumerator(), new ProcessCommandRunner())
    {
    }

    internal LinuxOverlayCapabilityService(ICommandRunner commandRunner)
        : this(new UnsupportedX11WindowEnumerator(), commandRunner)
    {
    }

    internal LinuxOverlayCapabilityService(IX11WindowEnumerator x11WindowEnumerator, ICommandRunner commandRunner)
    {
        _x11WindowEnumerator = x11WindowEnumerator;
        _commandRunner = commandRunner;
    }

    public PlatformCapabilityStatus Capability => new(
        Supported: true,
        Message: "Linux overlay target discovery is available via X11; native attachment falls back to preview.",
        Provider: "linux-x11-overlay",
        HasFallback: true,
        FallbackMode: "preview-and-log");

    public event EventHandler<OverlayStateChangedEvent>? OverlayStateChanged;

    public static bool TryCreate([NotNullWhen(true)] out LinuxOverlayCapabilityService? service)
    {
        service = null;
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            return false;
        }

        service = new LinuxOverlayCapabilityService();
        return true;
    }

    public Task<PlatformOperationResult> BindHostWindowAsync(
        nint hostWindowHandle,
        bool clickThrough,
        double opacity,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (hostWindowHandle == nint.Zero || !X11WindowInterop.IsWindow(hostWindowHandle))
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                "Linux overlay host window handle is invalid.",
                PlatformErrorCodes.OverlayHostNotBound,
                "overlay.bindHost"));
        }

        _hostWindow = hostWindowHandle;
        _clickThrough = clickThrough;
        if (_clickThrough)
        {
            X11WindowInterop.TrySetInputPassthrough(_hostWindow);
        }

        return Task.FromResult(PlatformOperation.NativeSuccess(
            Capability.Provider,
            "Linux overlay host window bound.",
            "overlay.bindHost"));
    }

    public async Task<PlatformOperationResult<IReadOnlyList<OverlayTarget>>> QueryTargetsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string? x11FailureMessage = null;
        IReadOnlyList<OverlayTarget> targets;
        try
        {
            targets = _x11WindowEnumerator.EnumerateTargets(Environment.ProcessId);
            if (targets.Count > 1)
            {
                return PlatformOperation.NativeSuccess(
                    Capability.Provider,
                    targets,
                    $"Found {targets.Count - 1} Linux overlay target(s).",
                    "overlay.query-targets");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            x11FailureMessage = ex.Message;
        }

        try
        {
            targets = await QueryTargetsWithWmctrlAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            targets = [CreatePreviewTarget()];
            return PlatformOperation.FallbackSuccess(
                Capability.Provider,
                targets,
                BuildUnavailableMessage(ex.Message, x11FailureMessage),
                "overlay.query-targets",
                PlatformErrorCodes.OverlayPreviewMode);
        }

        if (targets.Count <= 1)
        {
            return PlatformOperation.FallbackSuccess(
                Capability.Provider,
                targets,
                string.IsNullOrWhiteSpace(x11FailureMessage)
                    ? "No Linux overlay target is available, switched to preview mode."
                    : $"No Linux overlay target is available, switched to preview mode. X11 query: {x11FailureMessage}",
                "overlay.query-targets",
                PlatformErrorCodes.OverlayPreviewMode);
        }

        return PlatformOperation.NativeSuccess(
            Capability.Provider,
            targets,
            $"Found {targets.Count - 1} Linux overlay target(s).",
            "overlay.query-targets");
    }

    private async Task<IReadOnlyList<OverlayTarget>> QueryTargetsWithWmctrlAsync(CancellationToken cancellationToken)
    {
        var result = await _commandRunner.RunAsync("wmctrl", "-lpx", cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(result.StandardError);
        }

        return ParseWmctrlTargets(result.StandardOutput, Environment.ProcessId);
    }

    public Task<PlatformOperationResult> SelectTargetAsync(string targetId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                "Overlay target id is empty.",
                PlatformErrorCodes.OverlayTargetInvalid,
                "overlay.selectTarget"));
        }

        if (string.Equals(targetId, "preview", StringComparison.OrdinalIgnoreCase))
        {
            _selectedTarget = nint.Zero;
            _selectedTargetId = "preview";
            _consecutiveSyncFailures = 0;
            StopAttachSync();
            if (_visible)
            {
                EmitPreviewState("fallback-enter", "Overlay switched to Preview + Logs mode.");
            }

            return Task.FromResult(PlatformOperation.FallbackSuccess(
                Capability.Provider,
                "Overlay target switched to preview mode.",
                "overlay.selectTarget",
                PlatformErrorCodes.OverlayPreviewMode));
        }

        if (!TryParseX11TargetId(targetId, out var targetWindow))
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Invalid Linux overlay target id: {targetId}",
                PlatformErrorCodes.OverlayTargetInvalid,
                "overlay.selectTarget"));
        }

        if (!X11WindowInterop.IsWindow(targetWindow))
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Linux overlay target is unavailable: 0x{targetWindow:X}",
                PlatformErrorCodes.OverlayTargetGone,
                "overlay.selectTarget"));
        }

        _selectedTarget = targetWindow;
        _selectedTargetId = targetId;
        if (_visible)
        {
            if (_hostWindow == nint.Zero)
            {
                EnterPreviewMode(
                    "Overlay host is unavailable; switched to Preview + Logs mode.",
                    "fallback-enter",
                    PlatformErrorCodes.OverlayHostNotBound);
                return Task.FromResult(PlatformOperation.Failed(
                    Capability.Provider,
                    "Overlay host is unavailable; switched to Preview + Logs mode.",
                    PlatformErrorCodes.OverlayHostNotBound,
                    "overlay.selectTarget"));
            }

            if (!TryAttachSelectedTarget(out var attachMessage, out var attachErrorCode))
            {
                return Task.FromResult(PlatformOperation.Failed(
                    Capability.Provider,
                    attachMessage,
                    attachErrorCode,
                    "overlay.selectTarget"));
            }

            EmitStateChanged(
                OverlayRuntimeMode.Native,
                visible: true,
                targetId: _selectedTargetId,
                action: "target-change",
                message: $"Overlay target changed to 0x{targetWindow:X}.",
                usedFallback: false,
                errorCode: null);
        }

        return Task.FromResult(PlatformOperation.NativeSuccess(
            Capability.Provider,
            $"Overlay target selected: {targetId}",
            "overlay.selectTarget"));
    }

    public Task<PlatformOperationResult> SetVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _visible = visible;
        if (!visible)
        {
            _consecutiveSyncFailures = 0;
            StopAttachSync();
            HideHostWindow();
            EmitStateChanged(
                OverlayRuntimeMode.Hidden,
                visible: false,
                targetId: _selectedTargetId,
                action: "hide",
                message: "Overlay hidden.",
                usedFallback: false,
                errorCode: null);
            return Task.FromResult(PlatformOperation.NativeSuccess(
                Capability.Provider,
                "Overlay visibility set to false.",
                "overlay.setVisible"));
        }

        if (_selectedTarget == nint.Zero)
        {
            _consecutiveSyncFailures = 0;
            StopAttachSync();
            ShowHostWindowBestEffort();
            EmitPreviewState("fallback-enter", "Overlay switched to Preview + Logs mode because no native target is selected.");
            return Task.FromResult(PlatformOperation.FallbackSuccess(
                Capability.Provider,
                "Overlay switched to preview mode because no native target is selected.",
                "overlay.setVisible",
                PlatformErrorCodes.OverlayPreviewMode));
        }

        if (_hostWindow == nint.Zero)
        {
            EnterPreviewMode(
                "Overlay host is unavailable; switched to Preview + Logs mode.",
                "fallback-enter",
                PlatformErrorCodes.OverlayHostNotBound);
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                "Overlay host is unavailable; switched to Preview + Logs mode.",
                PlatformErrorCodes.OverlayHostNotBound,
                "overlay.setVisible"));
        }

        if (!TryAttachSelectedTarget(out var attachMessage, out var attachErrorCode))
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                attachMessage,
                attachErrorCode,
                "overlay.setVisible"));
        }

        EmitStateChanged(
            OverlayRuntimeMode.Native,
            visible: true,
            targetId: _selectedTargetId,
            action: "show-native",
            message: $"Overlay attached to Linux target: 0x{_selectedTarget:X}.",
            usedFallback: false,
            errorCode: null);

        return Task.FromResult(PlatformOperation.NativeSuccess(
            Capability.Provider,
            $"Overlay visibility set to true. last-sync={_lastSyncAt:O}",
            "overlay.setVisible"));
    }

    internal void SyncNowForTesting()
    {
        SyncSelectedTarget();
    }

    internal static IReadOnlyList<OverlayTarget> ParseWmctrlTargets(string output, int currentProcessId)
    {
        var targets = new List<OverlayTarget> { CreatePreviewTarget() };
        var seen = new HashSet<long>();

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var parts = line.Split([' ', '\t'], 6, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 6
                || !TryParseWindowId(parts[0], out var windowId)
                || !int.TryParse(parts[2], out var pid)
                || pid == currentProcessId
                || !seen.Add(windowId))
            {
                continue;
            }

            var windowClass = NormalizeWmClass(parts[3]);
            var title = parts[5].Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            var processName = ResolveProcessName(pid, windowClass);
            var display = string.IsNullOrWhiteSpace(processName)
                ? $"{title} (pid:{pid})"
                : $"{title} - {processName} - {pid}";

            targets.Add(new OverlayTarget(
                $"x11:0x{windowId:X}",
                display,
                false,
                NativeHandle: windowId,
                ProcessId: pid,
                ProcessName: processName,
                WindowTitle: title));

            if (targets.Count > MaxTargets)
            {
                break;
            }
        }

        return targets;
    }

    private static OverlayTarget CreatePreviewTarget()
        => new("preview", "Preview + Logs", true);

    private static string BuildUnavailableMessage(string details, string? x11FailureMessage)
    {
        var commandDetails = details.Trim();
        if (!string.IsNullOrWhiteSpace(commandDetails) && !string.IsNullOrWhiteSpace(x11FailureMessage))
        {
            return $"Linux overlay target query fell back to preview mode. X11 query: {x11FailureMessage}; wmctrl: {commandDetails}";
        }

        if (!string.IsNullOrWhiteSpace(commandDetails))
        {
            return $"Linux overlay target query fell back to preview mode: {commandDetails}";
        }

        if (!string.IsNullOrWhiteSpace(x11FailureMessage))
        {
            return $"Linux overlay target query fell back to preview mode. X11 query: {x11FailureMessage}";
        }

        return "Linux overlay target query fell back to preview mode; no window data was returned.";
    }

    private static bool TryParseWindowId(string text, out long windowId)
    {
        windowId = 0;
        var span = text.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            span = span[2..];
        }

        return long.TryParse(span, System.Globalization.NumberStyles.HexNumber, null, out windowId);
    }

    private static string? NormalizeWmClass(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "N/A")
        {
            return null;
        }

        var text = value.Trim();
        var dot = text.LastIndexOf('.');
        return dot >= 0 && dot < text.Length - 1
            ? text[(dot + 1)..]
            : text;
    }

    private static string? ResolveProcessName(int pid, string? fallback)
    {
        if (pid > 0)
        {
            try
            {
                return Process.GetProcessById(pid).ProcessName;
            }
            catch
            {
                // Best-effort metadata for target restore.
            }
        }

        return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
    }

    private void StartAttachSync()
    {
        lock (_syncRoot)
        {
            _attachSyncTimer ??= new Timer(_ => SyncSelectedTargetSafe(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(300));
        }
    }

    private void StopAttachSync()
    {
        lock (_syncRoot)
        {
            _attachSyncTimer?.Dispose();
            _attachSyncTimer = null;
        }
    }

    private void SyncSelectedTarget()
    {
        var target = _selectedTarget;
        if (!_visible || target == nint.Zero || _hostWindow == nint.Zero)
        {
            return;
        }

        if (SyncSelectedTargetCore(target, out var failureMessage, out var failureCode))
        {
            return;
        }

        if (string.Equals(failureCode, PlatformErrorCodes.OverlayTargetGone, StringComparison.Ordinal))
        {
            EnterPreviewMode(
                "Overlay target was lost; switched to Preview + Logs mode.",
                "target-lost",
                PlatformErrorCodes.OverlayTargetGone);
            return;
        }

        _consecutiveSyncFailures++;
        _lastSyncIssue = failureMessage;
        if (_consecutiveSyncFailures >= MaxConsecutiveSyncFailures)
        {
            EnterPreviewMode(
                "Overlay sync failed repeatedly; switched to Preview + Logs mode.",
                "fallback-enter",
                failureCode);
        }
    }

    private void SyncSelectedTargetSafe()
    {
        try
        {
            SyncSelectedTarget();
        }
        catch
        {
            EnterPreviewMode(
                "Overlay sync failed unexpectedly; switched to Preview + Logs mode.",
                "fallback-enter",
                PlatformErrorCodes.OverlayAttachFailed);
        }
    }

    private bool TryAttachSelectedTarget(out string failureMessage, out string failureCode)
    {
        if (!SyncSelectedTargetCore(_selectedTarget, out failureMessage, out failureCode))
        {
            EnterPreviewMode(
                string.Equals(failureCode, PlatformErrorCodes.OverlayTargetGone, StringComparison.Ordinal)
                    ? "Overlay target was lost; switched to Preview + Logs mode."
                    : "Overlay target attach failed; switched to Preview + Logs mode.",
                string.Equals(failureCode, PlatformErrorCodes.OverlayTargetGone, StringComparison.Ordinal)
                    ? "target-lost"
                    : "fallback-enter",
                failureCode);
            return false;
        }

        _consecutiveSyncFailures = 0;
        StartAttachSync();
        return true;
    }

    private bool SyncSelectedTargetCore(nint target, out string failureMessage, out string failureCode)
    {
        if (target == nint.Zero || !X11WindowInterop.IsWindow(target))
        {
            failureMessage = $"Linux overlay target is unavailable: 0x{target:X}";
            failureCode = PlatformErrorCodes.OverlayTargetGone;
            return false;
        }

        if (_hostWindow == nint.Zero || !X11WindowInterop.IsWindow(_hostWindow))
        {
            failureMessage = "Linux overlay host window is unavailable.";
            failureCode = PlatformErrorCodes.OverlayHostNotBound;
            return false;
        }

        if (!X11WindowInterop.TryGetAbsoluteBounds(target, out var bounds))
        {
            failureMessage = $"Unable to read Linux overlay target bounds: 0x{target:X}";
            failureCode = PlatformErrorCodes.OverlayAttachFailed;
            return false;
        }

        bounds = X11WindowInterop.Inset(bounds, NativeAttachInset, NativeAttachInset);
        if (!X11WindowInterop.TryMoveResizeAndRaise(_hostWindow, bounds))
        {
            failureMessage = $"Unable to move Linux overlay host to target bounds: 0x{target:X}";
            failureCode = PlatformErrorCodes.OverlayAttachFailed;
            return false;
        }

        _lastSyncAt = DateTimeOffset.UtcNow;
        _lastSyncIssue = null;
        _consecutiveSyncFailures = 0;
        failureMessage = string.Empty;
        failureCode = string.Empty;
        return true;
    }

    private void EnterPreviewMode(string message, string action, string? errorCode)
    {
        _selectedTarget = nint.Zero;
        _selectedTargetId = "preview";
        _consecutiveSyncFailures = 0;
        _lastSyncIssue = message;
        StopAttachSync();
        if (!_visible)
        {
            HideHostWindow();
        }
        else
        {
            ShowHostWindowBestEffort();
        }

        EmitStateChanged(
            OverlayRuntimeMode.Preview,
            visible: _visible,
            targetId: "preview",
            action: action,
            message: message,
            usedFallback: true,
            errorCode: errorCode);
    }

    private void HideHostWindow()
    {
        if (_hostWindow != nint.Zero)
        {
            X11WindowInterop.HideWindow(_hostWindow);
        }
    }

    private void ShowHostWindowBestEffort()
    {
        if (_hostWindow != nint.Zero)
        {
            X11WindowInterop.ShowWindow(_hostWindow);
        }
    }

    private void EmitPreviewState(string action, string message)
    {
        EmitStateChanged(
            OverlayRuntimeMode.Preview,
            visible: true,
            targetId: "preview",
            action: action,
            message: message,
            usedFallback: true,
            errorCode: PlatformErrorCodes.OverlayPreviewMode);
    }

    private void EmitStateChanged(
        OverlayRuntimeMode mode,
        bool visible,
        string targetId,
        string action,
        string message,
        bool usedFallback,
        string? errorCode)
    {
        try
        {
            OverlayStateChanged?.Invoke(
                this,
                new OverlayStateChangedEvent(
                    mode,
                    visible,
                    targetId,
                    action,
                    message,
                    DateTimeOffset.UtcNow,
                    Capability.Provider,
                    usedFallback,
                    errorCode));
        }
        catch
        {
            // Overlay state consumers must not destabilize native callbacks.
        }
    }

    private static bool TryParseX11TargetId(string targetId, out nint target)
    {
        target = nint.Zero;
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return false;
        }

        var payload = targetId.StartsWith("x11:", StringComparison.OrdinalIgnoreCase)
            ? targetId[4..]
            : targetId;
        if (payload.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            payload = payload[2..];
        }

        if (!long.TryParse(payload, System.Globalization.NumberStyles.HexNumber, null, out var value)
            && !long.TryParse(payload, out value))
        {
            return false;
        }

        target = (nint)value;
        return target != nint.Zero;
    }

    private sealed class UnsupportedX11WindowEnumerator : IX11WindowEnumerator
    {
        public IReadOnlyList<OverlayTarget> EnumerateTargets(int currentProcessId)
            => throw new InvalidOperationException("X11 native overlay target enumeration is not configured.");
    }

    private sealed class NativeX11WindowEnumerator : IX11WindowEnumerator
    {
        public IReadOnlyList<OverlayTarget> EnumerateTargets(int currentProcessId)
        {
            using var session = X11WindowInterop.OpenSession();
            var root = X11WindowInterop.XDefaultRootWindow(session.Display);
            var windows = ReadWindowList(session.Display, root);
            var targets = new List<OverlayTarget> { CreatePreviewTarget() };
            var seen = new HashSet<long>();

            foreach (var window in windows)
            {
                var windowId = window.ToInt64();
                if (windowId == 0 || !seen.Add(windowId))
                {
                    continue;
                }

                var pid = ReadCardinalProperty(session.Display, window, "_NET_WM_PID");
                if (pid == currentProcessId)
                {
                    continue;
                }

                var title = ReadTextProperty(session.Display, window, "_NET_WM_NAME", preferUtf8: true)
                            ?? ReadTextProperty(session.Display, window, "WM_NAME", preferUtf8: false);
                if (string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var windowClass = ReadWindowClass(session.Display, window);
                var processName = ResolveProcessName(pid ?? 0, windowClass);
                var displayName = string.IsNullOrWhiteSpace(processName)
                    ? pid is > 0 ? $"{title} (pid:{pid})" : title.Trim()
                    : pid is > 0 ? $"{title} - {processName} - {pid}" : $"{title} - {processName}";

                targets.Add(new OverlayTarget(
                    $"x11:0x{windowId:X}",
                    displayName,
                    false,
                    NativeHandle: windowId,
                    ProcessId: pid,
                    ProcessName: processName,
                    WindowTitle: title.Trim()));

                if (targets.Count > MaxTargets)
                {
                    break;
                }
            }

            return targets;
        }

        private static IReadOnlyList<nint> ReadWindowList(nint display, nint root)
        {
            var targets = ReadWindowListProperty(display, root, "_NET_CLIENT_LIST_STACKING");
            return targets.Count > 0
                ? targets
                : ReadWindowListProperty(display, root, "_NET_CLIENT_LIST");
        }

        private static IReadOnlyList<nint> ReadWindowListProperty(nint display, nint root, string atomName)
        {
            var property = X11WindowInterop.XInternAtom(display, atomName, X11WindowInterop.False);
            if (property == nint.Zero)
            {
                return [];
            }

            var windowAtom = X11WindowInterop.XInternAtom(display, "WINDOW", X11WindowInterop.False);
            var result = X11WindowInterop.XGetWindowProperty(
                display,
                root,
                property,
                0,
                4096,
                X11WindowInterop.False,
                windowAtom == nint.Zero ? X11WindowInterop.AnyPropertyType : windowAtom,
                out _,
                out var actualFormat,
                out var itemCount,
                out _,
                out var propertyData);
            if (result != 0 || propertyData == nint.Zero)
            {
                return [];
            }

            try
            {
                if (actualFormat != 32 || itemCount.ToInt64() <= 0)
                {
                    return [];
                }

                var windows = new List<nint>();
                var count = itemCount.ToInt64();
                for (var i = 0L; i < count; i++)
                {
                    windows.Add(Marshal.ReadIntPtr(propertyData, checked((int)(i * IntPtr.Size))));
                }

                return windows;
            }
            finally
            {
                X11WindowInterop.XFree(propertyData);
            }
        }

        private static string? ReadTextProperty(nint display, nint window, string atomName, bool preferUtf8)
        {
            var property = X11WindowInterop.XInternAtom(display, atomName, X11WindowInterop.False);
            if (property == nint.Zero)
            {
                return null;
            }

            var utf8Atom = preferUtf8 ? X11WindowInterop.XInternAtom(display, "UTF8_STRING", X11WindowInterop.False) : nint.Zero;
            var requestedType = utf8Atom == nint.Zero ? X11WindowInterop.AnyPropertyType : utf8Atom;
            var value = ReadRawStringProperty(display, window, property, requestedType);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private static string? ReadWindowClass(nint display, nint window)
        {
            var property = X11WindowInterop.XInternAtom(display, "WM_CLASS", X11WindowInterop.False);
            if (property == nint.Zero)
            {
                return null;
            }

            var raw = ReadRawStringProperty(display, window, property, X11WindowInterop.XaString);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var parts = raw.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return parts.Length == 0 ? null : parts[^1];
        }

        private static string? ReadRawStringProperty(nint display, nint window, nint property, nint requestedType)
        {
            var result = X11WindowInterop.XGetWindowProperty(
                display,
                window,
                property,
                0,
                4096,
                X11WindowInterop.False,
                requestedType,
                out _,
                out var actualFormat,
                out var itemCount,
                out _,
                out var propertyData);
            if (result != 0 || propertyData == nint.Zero)
            {
                return null;
            }

            try
            {
                if (actualFormat != 8 || itemCount.ToInt64() <= 0)
                {
                    return null;
                }

                var length = checked((int)itemCount.ToInt64());
                var bytes = new byte[length];
                Marshal.Copy(propertyData, bytes, 0, length);
                return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
            }
            finally
            {
                X11WindowInterop.XFree(propertyData);
            }
        }

        private static int? ReadCardinalProperty(nint display, nint window, string atomName)
        {
            var property = X11WindowInterop.XInternAtom(display, atomName, X11WindowInterop.False);
            if (property == nint.Zero)
            {
                return null;
            }

            var cardinalAtom = X11WindowInterop.XInternAtom(display, "CARDINAL", X11WindowInterop.False);
            var result = X11WindowInterop.XGetWindowProperty(
                display,
                window,
                property,
                0,
                1,
                X11WindowInterop.False,
                cardinalAtom == nint.Zero ? X11WindowInterop.AnyPropertyType : cardinalAtom,
                out _,
                out var actualFormat,
                out var itemCount,
                out _,
                out var propertyData);
            if (result != 0 || propertyData == nint.Zero)
            {
                return null;
            }

            try
            {
                if (actualFormat != 32 || itemCount.ToInt64() <= 0)
                {
                    return null;
                }

                var raw = Marshal.ReadIntPtr(propertyData).ToInt64();
                return raw > 0 && raw <= int.MaxValue ? (int)raw : null;
            }
            finally
            {
                X11WindowInterop.XFree(propertyData);
            }
        }
    }

    private sealed class X11WindowInterop
    {
        internal const int False = 0;
        internal const int AnyPropertyType = 0;
        internal const int XaString = 31;
        private const int IsViewable = 2;
        private const int ShapeSet = 0;
        private const int ShapeInput = 2;

        internal readonly record struct X11Bounds(int X, int Y, int Width, int Height);

        internal static X11Bounds Inset(X11Bounds bounds, int dx, int dy)
        {
            return new X11Bounds(
                bounds.X + dx,
                bounds.Y + dy,
                Math.Max(1, bounds.Width - dx),
                Math.Max(1, bounds.Height - dy));
        }

        internal static X11Session OpenSession()
        {
            var display = XOpenDisplay(null);
            if (display == nint.Zero)
            {
                throw new InvalidOperationException("XOpenDisplay returned null.");
            }

            return new X11Session(display);
        }

        internal static bool IsWindow(nint window)
        {
            if (window == nint.Zero)
            {
                return false;
            }

            try
            {
                using var session = OpenSession();
                return XGetWindowAttributes(session.Display, window, out _) != 0;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryGetAbsoluteBounds(nint window, out X11Bounds bounds)
        {
            bounds = default;
            try
            {
                using var session = OpenSession();
                if (XGetWindowAttributes(session.Display, window, out var attributes) == 0)
                {
                    return false;
                }

                if (attributes.MapState != IsViewable)
                {
                    return false;
                }

                var root = XDefaultRootWindow(session.Display);
                if (XTranslateCoordinates(
                        session.Display,
                        window,
                        root,
                        0,
                        0,
                        out var rootX,
                        out var rootY,
                        out _) == 0)
                {
                    return false;
                }

                bounds = new X11Bounds(
                    rootX,
                    rootY,
                    Math.Max(1, attributes.Width),
                    Math.Max(1, attributes.Height));
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryMoveResizeAndRaise(nint window, X11Bounds bounds)
        {
            try
            {
                using var session = OpenSession();
                if (XMoveResizeWindow(session.Display, window, bounds.X, bounds.Y, (uint)bounds.Width, (uint)bounds.Height) == 0)
                {
                    return false;
                }

                _ = XMapRaised(session.Display, window);
                _ = XRaiseWindow(session.Display, window);
                _ = XFlush(session.Display);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TrySetInputPassthrough(nint window)
        {
            try
            {
                using var session = OpenSession();
                XShapeCombineRectangles(
                    session.Display,
                    window,
                    ShapeInput,
                    0,
                    0,
                    nint.Zero,
                    0,
                    ShapeSet,
                    0);
                _ = XFlush(session.Display);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static void HideWindow(nint window)
        {
            try
            {
                using var session = OpenSession();
                _ = XUnmapWindow(session.Display, window);
                _ = XFlush(session.Display);
            }
            catch
            {
                // Best effort during shutdown/fallback transitions.
            }
        }

        internal static void ShowWindow(nint window)
        {
            try
            {
                using var session = OpenSession();
                _ = XMapRaised(session.Display, window);
                _ = XFlush(session.Display);
            }
            catch
            {
                // Best effort during preview/fallback transitions.
            }
        }

        [DllImport("libX11.so.6")]
        internal static extern nint XDefaultRootWindow(nint display);

        [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
        internal static extern nint XInternAtom(nint display, string atomName, int onlyIfExists);

        [DllImport("libX11.so.6")]
        internal static extern int XGetWindowProperty(
            nint display,
            nint window,
            nint property,
            nint longOffset,
            nint longLength,
            int delete,
            nint requestedType,
            out nint actualType,
            out int actualFormat,
            out nint itemCount,
            out nint bytesAfter,
            out nint propertyData);

        [DllImport("libX11.so.6")]
        internal static extern int XFree(nint data);

        [DllImport("libX11.so.6")]
        private static extern nint XOpenDisplay(string? displayName);

        [DllImport("libX11.so.6")]
        private static extern int XCloseDisplay(nint display);

        [DllImport("libX11.so.6")]
        private static extern int XGetWindowAttributes(nint display, nint window, out XWindowAttributes attributes);

        [DllImport("libX11.so.6")]
        private static extern int XTranslateCoordinates(
            nint display,
            nint sourceWindow,
            nint destinationWindow,
            int sourceX,
            int sourceY,
            out int destinationX,
            out int destinationY,
            out nint child);

        [DllImport("libX11.so.6")]
        private static extern int XMoveResizeWindow(nint display, nint window, int x, int y, uint width, uint height);

        [DllImport("libX11.so.6")]
        private static extern int XMapRaised(nint display, nint window);

        [DllImport("libX11.so.6")]
        private static extern int XRaiseWindow(nint display, nint window);

        [DllImport("libX11.so.6")]
        private static extern int XUnmapWindow(nint display, nint window);

        [DllImport("libX11.so.6")]
        private static extern int XFlush(nint display);

        [DllImport("libXext.so.6")]
        private static extern void XShapeCombineRectangles(
            nint display,
            nint destinationWindow,
            int destinationKind,
            int xOffset,
            int yOffset,
            nint rectangles,
            int rectangleCount,
            int operation,
            int ordering);

        [StructLayout(LayoutKind.Sequential)]
        private struct XWindowAttributes
        {
            public int X;
            public int Y;
            public int Width;
            public int Height;
            public int BorderWidth;
            public int Depth;
            public nint Visual;
            public nint Root;
            public int Class;
            public int BitGravity;
            public int WinGravity;
            public int BackingStore;
            public nint BackingPlanes;
            public nint BackingPixel;
            public int SaveUnder;
            public nint Colormap;
            public int MapInstalled;
            public int MapState;
            public nint AllEventMasks;
            public nint YourEventMask;
            public nint DoNotPropagateMask;
            public int OverrideRedirect;
            public nint Screen;
        }

        internal sealed class X11Session : IDisposable
        {
            public X11Session(nint display)
            {
                Display = display;
            }

            public nint Display { get; }

            public void Dispose()
            {
                _ = XCloseDisplay(Display);
            }
        }
    }

    private sealed class ProcessCommandRunner : ICommandRunner
    {
        public async Task<CommandResult> RunAsync(string fileName, string arguments, CancellationToken cancellationToken)
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(fileName, arguments)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };

            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            return new CommandResult(
                process.ExitCode,
                await stdoutTask,
                await stderrTask);
        }
    }
}

public sealed class CommandPostActionExecutorService : IPostActionExecutorService
{
    public CommandPostActionExecutorService()
    {
        CapabilityMatrix = GetCapabilityMatrix();
    }

    public PostActionCapabilityMatrix CapabilityMatrix { get; }

    public PostActionCapabilityMatrix GetCapabilityMatrix(PostActionExecutorRequest? request = null)
        => PostActionExecutorSupport.BuildCapabilityMatrix(request);

    public async Task<PlatformOperationResult> ExecuteAsync(
        PostActionType action,
        PostActionExecutorRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var capability = GetCapabilityMatrix(request).Get(action);
        if (!capability.Supported)
        {
            return PlatformOperation.Failed(
                capability.Provider,
                capability.Message,
                PlatformErrorCodes.PostActionUnsupported,
                operationId: $"post-action.{action}",
                usedFallback: capability.HasFallback);
        }

        return action switch
        {
            PostActionType.ExitArknights => PlatformOperation.Failed(
                "maa-core",
                "Exit Arknights requires MaaCore native provider.",
                PlatformErrorCodes.PostActionUnsupported,
                $"post-action.{action}"),
            PostActionType.BackToAndroidHome => PlatformOperation.Failed(
                "maa-core",
                "Back to Android home requires MaaCore native provider.",
                PlatformErrorCodes.PostActionUnsupported,
                $"post-action.{action}"),
            PostActionType.ExitPCClient => PlatformOperation.Failed(
                "maa-core",
                "Exit PC client requires MaaCore native provider.",
                PlatformErrorCodes.PostActionUnsupported,
                $"post-action.{action}"),
            PostActionType.ExitEmulator => await PostActionExecutorSupport.ExecuteExitEmulatorAsync(request, cancellationToken),
            PostActionType.ExitSelf => PlatformOperation.Failed(
                "app-lifecycle",
                "Exit MAA requires app lifecycle native provider.",
                PlatformErrorCodes.PostActionUnsupported,
                $"post-action.{action}"),
            PostActionType.Hibernate => await PostActionExecutorSupport.ExecutePowerActionAsync(action, cancellationToken),
            PostActionType.Shutdown => await PostActionExecutorSupport.ExecutePowerActionAsync(action, cancellationToken),
            PostActionType.Sleep => await PostActionExecutorSupport.ExecutePowerActionAsync(action, cancellationToken),
            PostActionType.LockScreen => await PostActionExecutorSupport.ExecuteLockScreenAsync(cancellationToken),
            _ => PlatformOperation.Failed("post-action", "Unknown post action.", PlatformErrorCodes.PostActionExecutionFailed, $"post-action.{action}"),
        };
    }

    public async Task<PlatformOperationResult> ExecuteUserScriptAsync(
        string scriptPath,
        CancellationToken cancellationToken = default)
        => await PostActionExecutorSupport.ExecuteUserScriptAsync(scriptPath, cancellationToken);
}
/// <summary>
/// Windows taskbar progress projection via ITaskbarList3 (WPF parity:
/// RootViewModel.TaskProgress -> TaskbarManager.SetProgressValue).
/// </summary>
public sealed class WindowsTaskbarProgressService : ITaskbarProgressService
{
    private const int TbpfNoProgress = 0x0;
    private const int TbpfNormal = 0x2;

    private readonly object _sync = new();
    private ITaskbarList3? _taskbarList;
    private bool _initializationFailed;

    public PlatformCapabilityStatus Capability => new(
        Supported: true,
        Message: "Windows taskbar progress is available via ITaskbarList3.",
        Provider: "windows-taskbarlist",
        HasFallback: false);

    public static bool TryCreate([NotNullWhen(true)] out WindowsTaskbarProgressService? service)
    {
        service = OperatingSystem.IsWindows() ? new WindowsTaskbarProgressService() : null;
        return service is not null;
    }

    public Task<PlatformOperationResult> SetProgressAsync(
        nint windowHandle,
        int current,
        int maximum,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maximum <= 0)
        {
            return ClearProgressAsync(windowHandle, cancellationToken);
        }

        var clamped = Math.Clamp(current, 0, maximum);
        return ApplyProgress(
            windowHandle,
            list => list.SetProgressValue(windowHandle, (ulong)clamped, (ulong)maximum),
            list => list.SetProgressState(windowHandle, TbpfNormal),
            $"taskbar progress set to {clamped}/{maximum}.");
    }

    public Task<PlatformOperationResult> ClearProgressAsync(nint windowHandle, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ApplyProgress(
            windowHandle,
            list => list.SetProgressValue(windowHandle, 0, 0),
            list => list.SetProgressState(windowHandle, TbpfNoProgress),
            "taskbar progress cleared.");
    }

    private Task<PlatformOperationResult> ApplyProgress(
        nint windowHandle,
        Func<ITaskbarList3, int> setValue,
        Func<ITaskbarList3, int> setState,
        string successMessage)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult(PlatformOperation.FallbackSuccess(
                Capability.Provider,
                "Taskbar progress is only supported on Windows.",
                operationId: "taskbarProgress.apply"));
        }

        if (windowHandle == nint.Zero)
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                "Main window handle is unavailable for taskbar progress.",
                PlatformErrorCodes.TrayMenuDispatchFailed,
                "taskbarProgress.apply"));
        }

        try
        {
            var list = GetTaskbarList();
            if (list is null)
            {
                return Task.FromResult(PlatformOperation.Failed(
                    Capability.Provider,
                    "ITaskbarList3 initialization failed.",
                    PlatformErrorCodes.TrayMenuDispatchFailed,
                    "taskbarProgress.apply"));
            }

            // WPF parity: value first, then state, mirroring TaskbarManager.SetProgressValue.
            _ = setValue(list);
            var stateHr = setState(list);
            if (stateHr < 0)
            {
                return Task.FromResult(PlatformOperation.Failed(
                    Capability.Provider,
                    $"SetProgressState failed: 0x{stateHr:X8}",
                    PlatformErrorCodes.TrayMenuDispatchFailed,
                    "taskbarProgress.apply"));
            }

            return Task.FromResult(PlatformOperation.NativeSuccess(
                Capability.Provider,
                successMessage,
                "taskbarProgress.apply"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(PlatformOperation.Failed(
                Capability.Provider,
                $"Taskbar progress update failed: {ex.Message}",
                PlatformErrorCodes.TrayMenuDispatchFailed,
                "taskbarProgress.apply"));
        }
    }

    private ITaskbarList3? GetTaskbarList()
    {
        lock (_sync)
        {
            if (_initializationFailed)
            {
                return null;
            }

            if (_taskbarList is not null)
            {
                return _taskbarList;
            }

            try
            {
                var list = (ITaskbarList3)new TaskbarListComClass();
                if (list.HrInit() != 0)
                {
                    _initializationFailed = true;
                    return null;
                }

                _taskbarList = list;
                return list;
            }
            catch
            {
                _initializationFailed = true;
                return null;
            }
        }
    }

    [ComImport]
    [Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
    [ClassInterface(ClassInterfaceType.None)]
    private class TaskbarListComClass
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf")]
    private interface ITaskbarList3
    {
        // ITaskbarList
        [PreserveSig]
        int HrInit();

        [PreserveSig]
        int AddTab(nint hwnd);

        [PreserveSig]
        int DeleteTab(nint hwnd);

        [PreserveSig]
        int ActivateTab(nint hwnd);

        [PreserveSig]
        int SetActiveAlt(nint hwnd);

        // ITaskbarList2
        [PreserveSig]
        int MarkFullscreenWindow([MarshalAs(UnmanagedType.Bool)] bool fFullscreen);

        // ITaskbarList3
        [PreserveSig]
        int SetProgressValue(nint hwnd, ulong ullCompleted, ulong ullTotal);

        [PreserveSig]
        int SetProgressState(nint hwnd, int tbpFlags);
    }
}
