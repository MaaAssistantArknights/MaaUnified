using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MAAUnified.Application.Models;
using MAAUnified.Application.Services.Features;
using MAAUnified.Application.Services.Localization;
using MAAUnified.Compat.Constants;
using MAAUnified.Platform;

namespace MAAUnified.Application.Services.Notifications;

/// <summary>
/// Feedback for a failed automatic external-notification delivery. WPF
/// (<c>ExternalNotificationService.SendAsync</c>, frozen <c>23ddd271</c>) only writes the failure to
/// the log and shows a plain toast, so the run keeps going. The delivery pump must therefore never
/// raise <c>DialogFeatureService.ErrorRaised</c>: the error dialog is modal on the main window, and a
/// misconfigured channel (for example Bark without a send key) fails on every task-chain error, so
/// the queued dialogs block the run behind the user.
/// </summary>
public sealed class NotificationFailureFeedbackService : IDisposable
{
    private const int MaxDedupeKeys = 256;
    private const string Scope = "NotificationFailureFeedback";

    // `Dispatch` reports `External notification via {provider} failed: {reason}`; a thrown send
    // carries no reason. Only the provider token is needed here, the reason stays in the log.
    private static readonly Regex ProviderPattern = new(
        @"^External notification via (?<provider>.+?) failed",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly IReadOnlyDictionary<string, string> ProviderDisplayNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Smtp"] = "SMTP",
            ["DiscordWebhook"] = "Discord Webhook",
            ["CustomWebhook"] = "Custom Webhook",
        };

    private readonly UnifiedConfigurationService _configService;
    private readonly IPlatformCapabilityService _platformCapabilityService;
    private readonly UiDiagnosticsService _diagnosticsService;
    private readonly object _dedupeGate = new();
    private readonly HashSet<string> _reportedFailures = new(StringComparer.Ordinal);
    private readonly Queue<string> _reportedOrder = new();
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="NotificationFailureFeedbackService"/> class.
    /// </summary>
    /// <param name="configService">Configuration source for the UI language and change notifications.</param>
    /// <param name="platformCapabilityService">In-app warning transport.</param>
    /// <param name="diagnosticsService">Diagnostics log that keeps the failure in the support bundle.</param>
    public NotificationFailureFeedbackService(
        UnifiedConfigurationService configService,
        IPlatformCapabilityService platformCapabilityService,
        UiDiagnosticsService diagnosticsService)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _platformCapabilityService = platformCapabilityService ?? throw new ArgumentNullException(nameof(platformCapabilityService));
        _diagnosticsService = diagnosticsService ?? throw new ArgumentNullException(nameof(diagnosticsService));
        // 用户补填渠道参数后再失败时应重新提示一次；其余保存不重置，避免同一次运行里反复提示。
        _configService.ConfigValueChanged += OnConfigValueChanged;
    }

    /// <summary>
    /// Records one failed automatic delivery and, for the first identical failure of the current
    /// run, shows a non-modal in-app warning. The caller's run is never blocked.
    /// </summary>
    /// <param name="scope">Diagnostics scope of the producer.</param>
    /// <param name="message">Failure message built by the delivery pump.</param>
    /// <param name="exception">Thrown exception, when the provider call itself failed.</param>
    /// <param name="errorCode">Provider error code, when known.</param>
    /// <param name="details">Provider error details, when known.</param>
    /// <returns>A task that completes once the diagnostics line is written.</returns>
    public async Task ReportAsync(
        string scope,
        string message,
        Exception? exception = null,
        string? errorCode = null,
        string? details = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        try
        {
            if (exception is not null)
            {
                await _diagnosticsService.RecordErrorAsync(scope, message, exception).ConfigureAwait(false);
            }
            else
            {
                await _diagnosticsService.RecordFailedResultAsync(
                    scope,
                    UiOperationResult.Fail(
                        errorCode ?? UiErrorCode.NotificationProviderFailed,
                        message,
                        details)).ConfigureAwait(false);
            }
        }
        catch
        {
            // 反馈链路本身必须是全函数：调用方都是后台投递泵，诊断写盘失败不应变成未观察异常。
        }

        // 去重只看范围与渠道：失败原因里可能带一次性细节（HTTP 状态、响应片段），
        // 用整条消息做键会让每次失败都提示一遍。
        var provider = MatchProvider(message);
        if (!TryRegisterDedupe(scope, provider))
        {
            return;
        }

        var localizer = UiLocalizer.Create(ResolveLanguage());
        var title = localizer.GetOrDefault(
            "PlatformCapability.Notification.SendFailed",
            "External notification failed",
            Scope);
        var body = provider is null
            ? message
            : BuildMessage(localizer, provider);
        _ = Task.Run(async () =>
        {
            try
            {
                await _platformCapabilityService.SendSystemNotificationAsync(
                    new SystemNotificationRequest(
                        title,
                        body,
                        [],
                        UseSystemNotification: false,
                        InAppSeverity: InAppNotificationSeverity.Warning),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // A presentation failure must never take down the delivery pump or the run.
            }
        });
    }

    /// <summary>Drops the de-duplication state, e.g. when a new run starts.</summary>
    public void ClearDedupe()
    {
        lock (_dedupeGate)
        {
            _reportedFailures.Clear();
            _reportedOrder.Clear();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _configService.ConfigValueChanged -= OnConfigValueChanged;
    }

    private static string? MatchProvider(string message)
    {
        var match = ProviderPattern.Match(message);
        if (!match.Success)
        {
            return null;
        }

        var provider = match.Groups["provider"].Value.Trim();
        return provider.Length == 0 ? null : provider;
    }

    private static string BuildMessage(UiLocalizer localizer, string provider)
    {
        // 失败原因本身是英文诊断文本（如 ｢Bark requires `sendKey`｣），格式串只携带渠道名与设置入口，
        // 与 WPF 的 ｢Bark 发送失败｣ 轻提示一致；具体原因留在诊断日志里。
        var template = localizer.GetOrDefault(
            "PlatformCapability.Notification.SendFailedDetail",
            "The {0} channel failed. Check the channel parameters in Settings → Notifications → External notifications.",
            Scope);
        return string.Format(CultureInfo.CurrentCulture, template, FormatProviderName(provider));
    }

    private static string FormatProviderName(string provider)
    {
        return ProviderDisplayNames.TryGetValue(provider, out var displayName) ? displayName : provider;
    }

    private string ResolveLanguage()
    {
        if (_configService.CurrentConfig.GlobalValues.TryGetValue(ConfigurationKeys.Localization, out var node)
            && node is JsonValue jsonValue
            && jsonValue.TryGetValue(out string? language)
            && !string.IsNullOrWhiteSpace(language))
        {
            return UiLanguageCatalog.Normalize(language);
        }

        return UiLanguageCatalog.DefaultLanguage;
    }

    private bool TryRegisterDedupe(string scope, string? provider)
    {
        var key = $"{scope}|{provider ?? "-"}";
        lock (_dedupeGate)
        {
            if (!_reportedFailures.Add(key))
            {
                return false;
            }

            _reportedOrder.Enqueue(key);
            while (_reportedOrder.Count > MaxDedupeKeys)
            {
                _reportedFailures.Remove(_reportedOrder.Dequeue());
            }

            return true;
        }
    }

    private void OnConfigValueChanged(ConfigValueChange change)
    {
        if (!change.Path.Contains("ExternalNotification", StringComparison.Ordinal))
        {
            return;
        }

        ClearDedupe();
    }
}
