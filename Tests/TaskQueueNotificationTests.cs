using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MAAUnified.App.ViewModels;
using MAAUnified.App.ViewModels.Settings;
using MAAUnified.App.ViewModels.TaskQueue;
using MAAUnified.Application.Configuration;
using MAAUnified.Application.Models;
using MAAUnified.Application.Orchestration;
using MAAUnified.Application.Services;
using MAAUnified.Application.Services.Features;
using MAAUnified.Application.Services.Localization;
using MAAUnified.CoreBridge;
using MAAUnified.Compat.Constants;
using MAAUnified.Platform;
using Xunit;

namespace MAAUnified.Tests;

[Collection("MainShellSerial")]
public sealed class TaskQueueNotificationTests
{
    [Fact]
    public void SanityReminder_IsScheduledSixMinutesBeforeRecovery()
    {
        var now = DateTimeOffset.Parse("2026-07-26T10:00:00+08:00");
        var reportTime = now;

        var delay = TaskQueuePageViewModel.CalculateSanityReminderDelay(reportTime, 0, 10, now);

        Assert.Equal(TimeSpan.FromMinutes(54), delay);
    }

    [Fact]
    public void SanityReminder_IsNotScheduledWhenRecoveryIsWithinSixMinutes()
    {
        var now = DateTimeOffset.Parse("2026-07-26T10:00:00+08:00");

        var delay = TaskQueuePageViewModel.CalculateSanityReminderDelay(now, 9, 10, now);

        Assert.Null(delay);
    }

    [Fact]
    public async Task AllTasksCompleted_SendsNotification_WhenUseNotifyEnabled()
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: true);
        await fixture.ViewModel.InitializeAsync();

        var payload = new JsonObject
        {
            ["RunId"] = "completion-run",
            ["finished_tasks"] = new JsonArray(1),
        };
        fixture.MapCoreTaskId(1, 0);
        var runLease = fixture.AcquireTaskQueueRun();
        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(0, "AllTasksCompleted", payload.ToJsonString(), DateTimeOffset.UtcNow),
            runLease);

        await WaitForNotificationCountAsync(fixture.NotificationCapability, 1);
        Assert.Contains("completed", fixture.NotificationCapability.LastTitle, StringComparison.OrdinalIgnoreCase);
        Assert.True(fixture.NotificationCapability.LastNotification?.UseSystemNotification);
    }

    [Fact]
    public async Task AllTasksCompleted_UsesInAppFallback_WhenUseNotifyDisabled()
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: false);
        await fixture.ViewModel.InitializeAsync();

        var payload = new JsonObject
        {
            ["RunId"] = "completion-run",
            ["finished_tasks"] = new JsonArray(1),
        };
        fixture.MapCoreTaskId(1, 0);
        var runLease = fixture.AcquireTaskQueueRun();
        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(0, "AllTasksCompleted", payload.ToJsonString(), DateTimeOffset.UtcNow),
            runLease);

        await WaitForNotificationCountAsync(fixture.NotificationCapability, 1);
        Assert.False(fixture.NotificationCapability.LastNotification?.UseSystemNotification);
    }

    [Fact]
    public async Task TaskChainError_SendsNotification_WhenUseNotifyEnabled()
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: true);
        await fixture.ViewModel.InitializeAsync();

        var payload = new JsonObject
        {
            ["run_id"] = "error-run",
            ["task_chain"] = "Fight",
        };
        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(0, "TaskChainError", payload.ToJsonString(), DateTimeOffset.UtcNow));

        await WaitForNotificationCountAsync(fixture.NotificationCapability, 1);
        Assert.Contains("Task error", fixture.NotificationCapability.LastTitle, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, fixture.NotificationCapability.LastMessage);
    }

    [Fact]
    public void ScheduledStartExternalNotification_FollowsDeliverySwitch()
    {
        var config = new UnifiedConfig
        {
            CurrentProfile = "Default",
        };
        config.Profiles["Default"] = new UnifiedProfile();
        var profile = config.Profiles["Default"];
        profile.Values[ConfigurationKeys.ExternalNotificationEnabled] = JsonValue.Create("Telegram");
        var notification = new TaskQueuePageViewModel.TaskQueueSystemNotification(
            "title",
            "content",
            "TaskQueue.Notification.ScheduledStart",
            "scheduled start");

        profile.Values[ConfigurationKeys.ExternalNotificationSendBeforeScheduledStart] = JsonValue.Create(true);
        Assert.Single(TaskQueuePageViewModel.BuildAutomaticExternalNotificationRequests(
            "ScheduledStart",
            notification,
            config));

        profile.Values[ConfigurationKeys.ExternalNotificationSendBeforeScheduledStart] = JsonValue.Create(false);
        Assert.Empty(TaskQueuePageViewModel.BuildAutomaticExternalNotificationRequests(
            "ScheduledStart",
            notification,
            config));

        // Other callback names must not be gated by the scheduled-start switch.
        profile.Values[ConfigurationKeys.ExternalNotificationSendWhenComplete] = JsonValue.Create(true);
        Assert.Single(TaskQueuePageViewModel.BuildAutomaticExternalNotificationRequests(
            "AllTasksCompleted",
            notification,
            config));
    }

    [Fact]
    public async Task TaskChainError_SendsExternalNotification_WhenConfigured()
    {
        var notificationProvider = new ScriptedNotificationProviderFeatureService();
        await using var fixture = await NotificationFixture.CreateAsync(
            useNotify: false,
            notificationProviderFeatureService: notificationProvider);
        if (fixture.Config.TryGetCurrentProfile(out var profile))
        {
            profile.Values[ConfigurationKeys.ExternalNotificationEnabled] = JsonValue.Create("Bark");
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenError] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationBarkSendKey] = JsonValue.Create("bark-key");
            profile.Values[ConfigurationKeys.ExternalNotificationBarkServer] = JsonValue.Create("https://api.day.app");
        }

        await fixture.ViewModel.InitializeAsync();

        var payload = new JsonObject
        {
            ["run_id"] = "external-error-run",
            ["task_chain"] = "Fight",
        };
        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(0, "TaskChainError", payload.ToJsonString(), DateTimeOffset.UtcNow));

        await WaitForExternalNotificationCountAsync(notificationProvider, 1);
        Assert.Equal(1, fixture.NotificationCapability.NotificationCallCount);
        Assert.False(fixture.NotificationCapability.LastNotification?.UseSystemNotification);
        var call = Assert.Single(notificationProvider.SendCalls);
        Assert.Equal("Bark", call.Provider);
        Assert.Contains("sendKey=bark-key", call.ParametersText, StringComparison.Ordinal);
        Assert.Contains("server=https://api.day.app", call.ParametersText, StringComparison.Ordinal);
        Assert.Contains("Task error", call.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(call.Title, call.Message);
    }

    [Fact]
    public async Task RepeatedExternalNotificationFailure_ShowsOneInAppWarningPerRun()
    {
        // 每个任务链错误都会重新投递一次外部通知；同一个失败（例如 Bark 未填发送密钥）
        // 只应提示一次非模态的轻提示，否则一次运行会连弹多个同样的提示。
        // 两次失败的诊断文本不同（真实链路里会带上一次性细节），去重必须只按范围与渠道判断，
        // 否则同一个渠道每次失败都会再提示一遍。
        var attempt = 0;
        var notificationProvider = new ScriptedNotificationProviderFeatureService
        {
            SendHandler = _ => Interlocked.Increment(ref attempt) == 1
                ? UiOperationResult.Fail(
                    UiErrorCode.NotificationProviderInvalidParameters,
                    "Bark requires `sendKey`.")
                : UiOperationResult.Fail(
                    UiErrorCode.NotificationProviderNetworkFailure,
                    "Bark request failed with status 400."),
        };
        await using var fixture = await NotificationFixture.CreateAsync(
            useNotify: false,
            notificationProviderFeatureService: notificationProvider);
        if (fixture.Config.TryGetCurrentProfile(out var profile))
        {
            profile.Values[ConfigurationKeys.ExternalNotificationEnabled] = JsonValue.Create("Bark");
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenError] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationBarkSendKey] = JsonValue.Create("bark-key");
            profile.Values[ConfigurationKeys.ExternalNotificationBarkServer] = JsonValue.Create("https://api.day.app");
        }

        var raised = new List<DialogErrorRaisedEvent>();
        fixture.Runtime.DialogFeatureService.ErrorRaised += (_, e) =>
        {
            lock (raised)
            {
                raised.Add(e);
            }
        };
        await fixture.ViewModel.InitializeAsync();

        foreach (var chain in new[] { "Fight", "Recruit" })
        {
            await NotificationFixture.InvokeCallbackAsync(
                fixture.ViewModel,
                new CoreCallbackEvent(
                    0,
                    "TaskChainError",
                    new JsonObject
                    {
                        ["run_id"] = "repeat-failure-run",
                        ["task_chain"] = chain,
                    }.ToJsonString(),
                    DateTimeOffset.UtcNow));
        }

        await WaitForExternalNotificationCountAsync(notificationProvider, 2);
        Assert.True(await WaitForConditionAsync(
            () => fixture.NotificationCapability.Notifications.Any(
                n => n.InAppSeverity == InAppNotificationSeverity.Warning)));
        // The delivery runs on a background pump; give the second failure handler time to run.
        await Task.Delay(200);

        List<DialogErrorRaisedEvent> failures;
        lock (raised)
        {
            failures = raised
                .Where(e => string.Equals(e.Context, "TaskQueue.Notification", StringComparison.Ordinal))
                .ToList();
        }

        // A failed automatic delivery must not open the modal error dialog: queued dialogs
        // blocked the run behind the user instead of mirroring the WPF toast.
        Assert.Empty(failures);
        var warnings = fixture.NotificationCapability.Notifications
            .Where(n => n.InAppSeverity == InAppNotificationSeverity.Warning)
            .ToList();
        var warning = Assert.Single(warnings);
        Assert.False(warning.UseSystemNotification);
        Assert.Equal("External notification failed", warning.Title);
        Assert.Contains("Bark", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AllTasksCompleted_ExternalNotification_UsesWpfCompletionBody()
    {
        var notificationProvider = new ScriptedNotificationProviderFeatureService();
        await using var fixture = await NotificationFixture.CreateAsync(
            useNotify: false,
            notificationProviderFeatureService: notificationProvider);
        if (fixture.Config.TryGetCurrentProfile(out var profile))
        {
            profile.Values[ConfigurationKeys.ExternalNotificationEnabled] = JsonValue.Create("Bark");
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenComplete] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationEnableDetails] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationBarkSendKey] = JsonValue.Create("bark-key");
            profile.Values[ConfigurationKeys.ExternalNotificationBarkServer] = JsonValue.Create("https://api.day.app");
        }

        await fixture.ViewModel.InitializeAsync();
        fixture.ViewModel.AppendSystemLog("detail-line");
        fixture.MapCoreTaskId(1, 0);
        var runLease = fixture.AcquireTaskQueueRun();
        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                0,
                "AllTasksCompleted",
                """{"run_id":"external-completion-run","finished_tasks":[1]}""",
                DateTimeOffset.UtcNow),
            runLease);

        await WaitForExternalNotificationCountAsync(notificationProvider, 1);
        var call = Assert.Single(notificationProvider.SendCalls);
        Assert.Contains("completed", call.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("completed all tasks", call.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(fixture.Config.CurrentConfig.CurrentProfile, call.Message, StringComparison.Ordinal);
        // WPF stores the default TraceLogBrush on entries without an explicit color.
        Assert.Contains("[TraceLogBrush]detail-line", call.Message, StringComparison.Ordinal);
        Assert.Equal(1, fixture.NotificationCapability.NotificationCallCount);
        Assert.False(fixture.NotificationCapability.LastNotification?.UseSystemNotification);
    }

    [Fact]
    public async Task ContentMatchTrigger_SendsOnlyForWhitelistedLines()
    {
        var notificationProvider = new ScriptedNotificationProviderFeatureService();
        await using var fixture = await NotificationFixture.CreateAsync(
            useNotify: false,
            notificationProviderFeatureService: notificationProvider);
        if (fixture.Config.TryGetCurrentProfile(out var profile))
        {
            profile.Values[ConfigurationKeys.ExternalNotificationEnabled] = JsonValue.Create("Bark");
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenComplete] = JsonValue.Create(false);
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenError] = JsonValue.Create(false);
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenStalled] = JsonValue.Create(false);
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenContentMatches] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationWhitelist] = JsonValue.Create("MATCH-ME");
            profile.Values[ConfigurationKeys.ExternalNotificationBarkSendKey] = JsonValue.Create("bark-key");
            profile.Values[ConfigurationKeys.ExternalNotificationBarkServer] = JsonValue.Create("https://api.day.app");
        }

        await fixture.ViewModel.InitializeAsync();

        fixture.ViewModel.AppendSystemLog("unrelated-line");
        await Task.Delay(150);
        Assert.DoesNotContain(
            notificationProvider.SendCalls,
            static item => item.Title.Contains("unrelated-line", StringComparison.Ordinal));

        fixture.ViewModel.AppendSystemLog("MATCH-ME");
        var call = await WaitForExternalNotificationAsync(
            notificationProvider,
            static item => item.Title.Contains("MATCH-ME", StringComparison.Ordinal));
        Assert.Equal("Bark", call.Provider);
        Assert.Contains("MATCH-ME", call.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LogCountTrigger_SendsExternalNotificationForTheTriggeringLine()
    {
        var notificationProvider = new ScriptedNotificationProviderFeatureService();
        await using var fixture = await NotificationFixture.CreateAsync(
            useNotify: false,
            notificationProviderFeatureService: notificationProvider);
        if (fixture.Config.TryGetCurrentProfile(out var profile))
        {
            profile.Values[ConfigurationKeys.ExternalNotificationEnabled] = JsonValue.Create("Bark");
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenComplete] = JsonValue.Create(false);
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenError] = JsonValue.Create(false);
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenStalled] = JsonValue.Create(false);
            // WPF f9c14e0be1 Delivery section: every third line may trigger a delivery.
            profile.Values[ConfigurationKeys.ExternalNotificationSendAfterLogCount] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationNewLogCount] = JsonValue.Create(3);
            profile.Values[ConfigurationKeys.ExternalNotificationIncludePreviousLogs] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationMaxEntries] = JsonValue.Create(5);
            profile.Values[ConfigurationKeys.ExternalNotificationBarkSendKey] = JsonValue.Create("bark-key");
            profile.Values[ConfigurationKeys.ExternalNotificationBarkServer] = JsonValue.Create("https://api.day.app");
        }

        await fixture.ViewModel.InitializeAsync();

        for (var index = 0; index < 6; index++)
        {
            fixture.ViewModel.AppendSystemLog($"trigger-line-{index}");
        }

        var call = await WaitForExternalNotificationAsync(
            notificationProvider,
            static item => item.Title.StartsWith("trigger-line-", StringComparison.Ordinal));
        Assert.Equal("Bark", call.Provider);
        Assert.Contains("sendKey=bark-key", call.ParametersText, StringComparison.Ordinal);
        // The triggering line is both title and body; it must not be duplicated as a previous log.
        Assert.EndsWith(call.Title, call.Message, StringComparison.Ordinal);
        var occurrences = call.Message.Split(call.Title, StringSplitOptions.None).Length - 1;
        Assert.Equal(1, occurrences);
    }

    [Fact]
    public void StalledExternalNotification_PrefersWpfSetting_AndDefaultsToEnabled()
    {
        // WPF frozen 23ddd271 defaults ExternalNotificationSendWhenTimeout to true.
        var config = new UnifiedConfig
        {
            CurrentProfile = "Default",
            Profiles =
            {
                ["Default"] = new UnifiedProfile(),
            },
        };
        var profile = config.Profiles["Default"];
        profile.Values[ConfigurationKeys.ExternalNotificationEnabled] = JsonValue.Create("Bark");
        var notification = new TaskQueuePageViewModel.TaskQueueSystemNotification(
            "stalled",
            string.Empty,
            "test",
            "test",
            "recent logs");

        // Fresh install (no gate keys): parity default is enabled.
        Assert.Single(TaskQueuePageViewModel.BuildAutomaticExternalNotificationRequests(
            "TaskStalled",
            notification,
            config));

        // Explicit legacy opt-out is honored.
        profile.Values[ConfigurationKeys.ExternalNotificationSendWhenTimeout] = JsonValue.Create(false);
        Assert.Empty(TaskQueuePageViewModel.BuildAutomaticExternalNotificationRequests(
            "TaskStalled",
            notification,
            config));

        // Legacy opt-in is honored as well.
        profile.Values[ConfigurationKeys.ExternalNotificationSendWhenTimeout] = JsonValue.Create(true);
        Assert.Single(TaskQueuePageViewModel.BuildAutomaticExternalNotificationRequests(
            "TaskStalled",
            notification,
            config));

        // The new key takes precedence over the legacy key in both directions.
        profile.Values[ConfigurationKeys.ExternalNotificationSendWhenStalled] = JsonValue.Create(false);
        Assert.Empty(TaskQueuePageViewModel.BuildAutomaticExternalNotificationRequests(
            "TaskStalled",
            notification,
            config));

        profile.Values[ConfigurationKeys.ExternalNotificationSendWhenTimeout] = JsonValue.Create(false);
        profile.Values[ConfigurationKeys.ExternalNotificationSendWhenStalled] = JsonValue.Create(true);
        Assert.Single(TaskQueuePageViewModel.BuildAutomaticExternalNotificationRequests(
            "TaskStalled",
            notification,
            config));
    }

    [Fact]
    public async Task AllTasksCompleted_WithoutFinishedMainTask_DoesNotSendNotification()
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: true);
        await fixture.ViewModel.InitializeAsync();

        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                0,
                "AllTasksCompleted",
                """{"RunId":"non-main-completion"}""",
                DateTimeOffset.UtcNow));

        await Task.Delay(50);
        Assert.Equal(0, fixture.NotificationCapability.NotificationCallCount);
    }

    [Fact]
    public async Task TaskChainError_SendsEveryOccurrence_InSameRun()
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: true);
        await fixture.ViewModel.InitializeAsync();
        var callback = new CoreCallbackEvent(
            0,
            "TaskChainError",
            """{"run_id":"repeated-error-run","task_chain":"Fight"}""",
            DateTimeOffset.UtcNow);

        await NotificationFixture.InvokeCallbackAsync(fixture.ViewModel, callback);
        await NotificationFixture.InvokeCallbackAsync(fixture.ViewModel, callback);

        await WaitForNotificationCountAsync(fixture.NotificationCapability, 2);
    }

    [Fact]
    public async Task SubTaskError_DoesNotSendNotification()
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: true);
        await fixture.ViewModel.InitializeAsync();

        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                0,
                "SubTaskError",
                """{"run_id":"subtask-error-run","task_chain":"Fight","subtask":"RecognizeDrops"}""",
                DateTimeOffset.UtcNow));

        await Task.Delay(50);
        Assert.Equal(0, fixture.NotificationCapability.NotificationCallCount);
    }

    [Fact]
    public async Task CloseDownTaskChainError_DoesNotSendNotification()
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: true);
        await fixture.ViewModel.InitializeAsync();

        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                0,
                "TaskChainError",
                """{"run_id":"close-down-error-run","task_chain":"CloseDown"}""",
                DateTimeOffset.UtcNow));

        await Task.Delay(50);
        Assert.Equal(0, fixture.NotificationCapability.NotificationCallCount);
    }

    [Fact]
    public async Task RecruitTaskChainError_SendsRecognitionAndTaskErrorNotifications()
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: true);
        await fixture.ViewModel.InitializeAsync();

        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                0,
                "TaskChainError",
                """{"run_id":"recruit-error-run","task_chain":"Recruit"}""",
                DateTimeOffset.UtcNow));

        await WaitForNotificationCountAsync(fixture.NotificationCapability, 2);
        Assert.Contains("error", fixture.NotificationCapability.LastTitle, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FightMissionFailedAndStop_SendsNotification()
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: true);
        await fixture.ViewModel.InitializeAsync();

        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                10001,
                "SubTaskStart",
                """{"task_chain":"Fight","subtask":"ProcessTask","details":{"task":"FightMissionFailedAndStop"}}""",
                DateTimeOffset.UtcNow));

        await WaitForNotificationCountAsync(fixture.NotificationCapability, 1);
        Assert.Contains("stopped", fixture.NotificationCapability.LastTitle, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("RecruitSpecialTag")]
    [InlineData("RecruitPreservedTag")]
    [InlineData("RecruitRobotTag")]
    public async Task RecruitRareTagEvents_SendNotification(string what)
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: true);
        await fixture.ViewModel.InitializeAsync();

        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                10003,
                "SubTaskExtraInfo",
                new JsonObject
                {
                    ["task_chain"] = "Recruit",
                    ["subtask"] = "AutoRecruitTask",
                    ["what"] = what,
                    ["details"] = new JsonObject { ["tag"] = "Senior Operator" },
                }.ToJsonString(),
                DateTimeOffset.UtcNow));

        await WaitForNotificationCountAsync(fixture.NotificationCapability, 1);
        Assert.Equal("Senior Operator", fixture.NotificationCapability.LastMessage);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task RecruitSpecialTag_SupportMachine_SuppressedWhenLevel1RecruitmentAllowed(
        bool notChooseLevel1,
        int expectedCount)
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: true);
        await fixture.ViewModel.InitializeAsync();
        fixture.ViewModel.RecruitModule.NotChooseLevel1 = notChooseLevel1;

        // WPF AsstProxy.RecruitSpecialTag: the support-machine tag toast is skipped
        // when NotChooseLevel1 == false.
        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                10004,
                "SubTaskExtraInfo",
                new JsonObject
                {
                    ["task_chain"] = "Recruit",
                    ["subtask"] = "AutoRecruitTask",
                    ["what"] = "RecruitSpecialTag",
                    ["details"] = new JsonObject { ["tag"] = "支援机械" },
                }.ToJsonString(),
                DateTimeOffset.UtcNow));

        if (expectedCount > 0)
        {
            await WaitForNotificationCountAsync(fixture.NotificationCapability, expectedCount);
        }

        Assert.Equal(expectedCount, fixture.NotificationCapability.NotificationCallCount);
    }

    [Theory]
    [InlineData(4, 0)]
    [InlineData(5, 1)]
    [InlineData(6, 1)]
    public async Task RecruitResult_OnlySendsForFiveStarsOrHigher(int level, int expectedCount)
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: true);
        await fixture.ViewModel.InitializeAsync();

        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                10003,
                "SubTaskExtraInfo",
                new JsonObject
                {
                    ["task_chain"] = "Recruit",
                    ["subtask"] = "AutoRecruitTask",
                    ["what"] = "RecruitResult",
                    ["details"] = new JsonObject { ["level"] = level },
                }.ToJsonString(),
                DateTimeOffset.UtcNow));

        if (expectedCount > 0)
        {
            await WaitForNotificationCountAsync(fixture.NotificationCapability, expectedCount);
        }
        else
        {
            await Task.Delay(50);
        }

        Assert.Equal(expectedCount, fixture.NotificationCapability.NotificationCallCount);
    }

    [Fact]
    public async Task AllTasksCompleted_WithLogCountTriggerEnabled_SendsSingleExternalNotification()
    {
        // WPF f9c14e0be1 NotificationService: the completion line is published once with the
        // TaskComplete kind, so a kind-selected delivery and the log-count trigger cannot both
        // fire for the same event.
        var notificationProvider = new ScriptedNotificationProviderFeatureService();
        await using var fixture = await NotificationFixture.CreateAsync(
            useNotify: false,
            notificationProviderFeatureService: notificationProvider);
        if (fixture.Config.TryGetCurrentProfile(out var profile))
        {
            profile.Values[ConfigurationKeys.ExternalNotificationEnabled] = JsonValue.Create("Bark");
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenComplete] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenError] = JsonValue.Create(false);
            profile.Values[ConfigurationKeys.ExternalNotificationSendAfterLogCount] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationNewLogCount] = JsonValue.Create(1);
            profile.Values[ConfigurationKeys.ExternalNotificationBarkSendKey] = JsonValue.Create("bark-key");
            profile.Values[ConfigurationKeys.ExternalNotificationBarkServer] = JsonValue.Create("https://api.day.app");
        }

        await fixture.ViewModel.InitializeAsync();
        fixture.MapCoreTaskId(1, 0);
        var runLease = fixture.AcquireTaskQueueRun();
        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                0,
                "AllTasksCompleted",
                """{"run_id":"completion-dedupe-run","finished_tasks":[1]}""",
                DateTimeOffset.UtcNow),
            runLease);

        await WaitForExternalNotificationAsync(
            notificationProvider,
            static call => call.Title.Contains("completed", StringComparison.OrdinalIgnoreCase));
        await Task.Delay(150);
        Assert.Single(
            notificationProvider.SendCalls,
            static call => call.Title.Contains("completed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TaskChainError_WithLogCountTriggerEnabled_SendsSingleExternalNotification()
    {
        // Same single-publication rule for the error path: the TaskChainError line must not also
        // satisfy the log-count trigger.
        var notificationProvider = new ScriptedNotificationProviderFeatureService();
        await using var fixture = await NotificationFixture.CreateAsync(
            useNotify: false,
            notificationProviderFeatureService: notificationProvider);
        if (fixture.Config.TryGetCurrentProfile(out var profile))
        {
            profile.Values[ConfigurationKeys.ExternalNotificationEnabled] = JsonValue.Create("Bark");
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenComplete] = JsonValue.Create(false);
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenError] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationSendAfterLogCount] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationNewLogCount] = JsonValue.Create(1);
            profile.Values[ConfigurationKeys.ExternalNotificationBarkSendKey] = JsonValue.Create("bark-key");
            profile.Values[ConfigurationKeys.ExternalNotificationBarkServer] = JsonValue.Create("https://api.day.app");
        }

        await fixture.ViewModel.InitializeAsync();
        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                0,
                "TaskChainError",
                """{"run_id":"error-dedupe-run","task_chain":"Fight"}""",
                DateTimeOffset.UtcNow));

        await WaitForExternalNotificationAsync(
            notificationProvider,
            static call => call.Title.Contains("Task error", StringComparison.OrdinalIgnoreCase));
        await Task.Delay(150);
        Assert.Single(
            notificationProvider.SendCalls,
            static call => call.Title.Contains("Task error", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AllTasksCompleted_RepeatedCallbackForSameRun_SendsOneNotification()
    {
        var notificationProvider = new ScriptedNotificationProviderFeatureService();
        await using var fixture = await NotificationFixture.CreateAsync(
            useNotify: true,
            notificationProviderFeatureService: notificationProvider);
        if (fixture.Config.TryGetCurrentProfile(out var profile))
        {
            profile.Values[ConfigurationKeys.ExternalNotificationEnabled] = JsonValue.Create("Bark");
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenComplete] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationBarkSendKey] = JsonValue.Create("bark-key");
            profile.Values[ConfigurationKeys.ExternalNotificationBarkServer] = JsonValue.Create("https://api.day.app");
        }

        await fixture.ViewModel.InitializeAsync();
        fixture.MapCoreTaskId(1, 0);
        var runLease = fixture.AcquireTaskQueueRun();
        var callback = new CoreCallbackEvent(
            0,
            "AllTasksCompleted",
            """{"run_id":"completion-repeat-run","finished_tasks":[1]}""",
            DateTimeOffset.UtcNow);
        await NotificationFixture.InvokeCallbackAsync(fixture.ViewModel, callback, runLease);
        await NotificationFixture.InvokeCallbackAsync(fixture.ViewModel, callback, runLease);

        await WaitForNotificationCountAsync(fixture.NotificationCapability, 1);
        await WaitForExternalNotificationAsync(
            notificationProvider,
            static call => call.Title.Contains("completed", StringComparison.OrdinalIgnoreCase));
        await Task.Delay(150);
        Assert.Equal(1, fixture.NotificationCapability.NotificationCallCount);
        Assert.Single(
            notificationProvider.SendCalls,
            static call => call.Title.Contains("completed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AllTasksCompleted_WithFailedTask_UsesErrorTitleAndSummary()
    {
        // WPF cda1c3b07f: the completion uses the error title, logs the failed task list and
        // appends the same list to the external notification body.
        var notificationProvider = new ScriptedNotificationProviderFeatureService();
        await using var fixture = await NotificationFixture.CreateAsync(
            useNotify: true,
            notificationProviderFeatureService: notificationProvider);
        Assert.True((await fixture.Runtime.TaskQueueFeatureService.AddTaskAsync("Fight", "fight-a")).Success);
        if (fixture.Config.TryGetCurrentProfile(out var profile))
        {
            profile.Values[ConfigurationKeys.ExternalNotificationEnabled] = JsonValue.Create("Bark");
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenComplete] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenError] = JsonValue.Create(false);
            profile.Values[ConfigurationKeys.ExternalNotificationBarkSendKey] = JsonValue.Create("bark-key");
            profile.Values[ConfigurationKeys.ExternalNotificationBarkServer] = JsonValue.Create("https://api.day.app");
        }

        await fixture.ViewModel.InitializeAsync();
        fixture.MapCoreTaskId(1, 0);
        var runLease = fixture.AcquireTaskQueueRun();
        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                0,
                "TaskChainError",
                """{"run_id":"completion-error-run","task_chain":"Fight","task_id":1}""",
                DateTimeOffset.UtcNow),
            runLease);
        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                0,
                "AllTasksCompleted",
                """{"run_id":"completion-error-run","finished_tasks":[1]}""",
                DateTimeOffset.UtcNow),
            runLease);

        var external = await WaitForExternalNotificationAsync(
            notificationProvider,
            static call => call.Title.Contains("errors", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Errors occurred in this run", external.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fight-a", external.Message, StringComparison.Ordinal);
        Assert.Contains(
            fixture.NotificationCapability.Notifications,
            notification => notification.Title.Contains("errors", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            fixture.ViewModel.OverlayLogs,
            log => log.Content.Contains("Errors occurred in this run", StringComparison.OrdinalIgnoreCase)
                && log.Content.Contains("fight-a", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CheckEncounterUncollected_PublishesTaskCompleteEventAndWarningLog()
    {
        // WPF f9c14e0be1: the interactive-exhibition prompt is a TaskComplete event on the
        // task-queue source; it also writes the warning line through its display callback.
        var notificationProvider = new ScriptedNotificationProviderFeatureService();
        await using var fixture = await NotificationFixture.CreateAsync(
            useNotify: true,
            notificationProviderFeatureService: notificationProvider);
        if (fixture.Config.TryGetCurrentProfile(out var profile))
        {
            profile.Values[ConfigurationKeys.ExternalNotificationEnabled] = JsonValue.Create("Bark");
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenComplete] = JsonValue.Create(true);
            profile.Values[ConfigurationKeys.ExternalNotificationSendWhenError] = JsonValue.Create(false);
            profile.Values[ConfigurationKeys.ExternalNotificationBarkSendKey] = JsonValue.Create("bark-key");
            profile.Values[ConfigurationKeys.ExternalNotificationBarkServer] = JsonValue.Create("https://api.day.app");
        }

        await fixture.ViewModel.InitializeAsync();
        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                10002,
                "SubTaskStart",
                """{"task_chain":"Fight","subtask":"ProcessTask","details":{"task":"CheckEncounter-Uncollected"}}""",
                DateTimeOffset.UtcNow));

        var external = await WaitForExternalNotificationAsync(
            notificationProvider,
            static call => call.Title.Contains("Interactive Exhibition", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("stopped exploring", external.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            fixture.ViewModel.OverlayLogs,
            log => string.Equals(log.Level, "WARN", StringComparison.OrdinalIgnoreCase)
                && log.Content.Contains("stopped exploring", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            fixture.NotificationCapability.Notifications,
            notification => notification.Title.Contains("Interactive Exhibition", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<bool> WaitForConditionAsync(
        Func<bool> condition,
        int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(50);
        }

        return condition();
    }

    private static async Task WaitForNotificationCountAsync(
        NotificationTrackingPlatformCapabilityService service,
        int expectedCount,
        int timeoutMs = 1000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (service.NotificationCallCount != expectedCount && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        if (service.NotificationCallCount != expectedCount)
        {
            throw new TimeoutException(
                $"Expected notification count {expectedCount}, but saw {service.NotificationCallCount}.");
        }
    }

    private static async Task<NotificationProviderTestRequest> WaitForExternalNotificationAsync(
        ScriptedNotificationProviderFeatureService service,
        Func<NotificationProviderTestRequest, bool> predicate,
        int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var match = service.SendCalls.FirstOrDefault(predicate);
            if (match is not null)
            {
                return match;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("Expected a matching external notification, but none was sent.");
    }

    private static async Task WaitForExternalNotificationCountAsync(
        ScriptedNotificationProviderFeatureService service,
        int expectedCount,
        int timeoutMs = 1000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (service.SendCalls.Count != expectedCount && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        if (service.SendCalls.Count != expectedCount)
        {
            throw new TimeoutException(
                $"Expected external notification count {expectedCount}, but saw {service.SendCalls.Count}.");
        }
    }

    private sealed class ScriptedNotificationProviderFeatureService : INotificationProviderFeatureService
    {
        public List<NotificationProviderTestRequest> SendCalls { get; } = [];

        /// <summary>Gets or sets the send result factory; defaults to success.</summary>
        public Func<NotificationProviderTestRequest, UiOperationResult>? SendHandler { get; set; }

        public Task<string[]> GetAvailableProvidersAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new[]
            {
                "Smtp",
                "ServerChan",
                "Bark",
                "Discord",
                "DingTalk",
                "Telegram",
                "Qmsg",
                "Gotify",
                "CustomWebhook",
            });
        }

        public Task<UiOperationResult> ValidateProviderParametersAsync(
            NotificationProviderRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(UiOperationResult.Ok("valid"));
        }

        public Task<UiOperationResult> SendTestAsync(
            NotificationProviderTestRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SendCalls.Add(request);
            return Task.FromResult(SendHandler?.Invoke(request) ?? UiOperationResult.Ok("sent"));
        }
    }


    private async Task RecruitSpecialTag_RobotTag_SuppressedUnlessNotChooseLevel1(
        bool notChooseLevel1,
        int expectedCount)
    {
        await using var fixture = await NotificationFixture.CreateAsync(useNotify: true);
        await fixture.ViewModel.InitializeAsync();

        // Frozen WPF AsstProxy.cs suppresses the 支援机械 toast when
        // RecruitTask.NotChooseLevel1 == false.
        fixture.ViewModel.RecruitModule.NotChooseLevel1 = notChooseLevel1;

        await NotificationFixture.InvokeCallbackAsync(
            fixture.ViewModel,
            new CoreCallbackEvent(
                10003,
                "SubTaskExtraInfo",
                new JsonObject
                {
                    ["task_chain"] = "Recruit",
                    ["subtask"] = "AutoRecruitTask",
                    ["what"] = "RecruitSpecialTag",
                    ["details"] = new JsonObject { ["tag"] = "支援机械" },
                }.ToJsonString(),
                DateTimeOffset.UtcNow));

        if (expectedCount > 0)
        {
            await WaitForNotificationCountAsync(fixture.NotificationCapability, expectedCount);
            Assert.Equal("支援机械", fixture.NotificationCapability.LastMessage);
        }
        else
        {
            await Task.Delay(50);
        }

        Assert.Equal(expectedCount, fixture.NotificationCapability.NotificationCallCount);
    }

    private sealed class NotificationFixture : IAsyncDisposable
    {
        private NotificationFixture(
            string root,
            UnifiedConfigurationService config,
            MAAUnifiedRuntime runtime,
            NotificationTrackingPlatformCapabilityService notificationCapability,
            TaskQueuePageViewModel viewModel)
        {
            Root = root;
            Config = config;
            Runtime = runtime;
            NotificationCapability = notificationCapability;
            ViewModel = viewModel;
        }

        public string Root { get; }

        public UnifiedConfigurationService Config { get; }

        public MAAUnifiedRuntime Runtime { get; }

        public NotificationTrackingPlatformCapabilityService NotificationCapability { get; }

        public TaskQueuePageViewModel ViewModel { get; }

        public void MapCoreTaskId(int taskId, int taskIndex)
        {
            var method = typeof(UnifiedSessionService).GetMethod(
                "SetTaskIdMapping",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Unable to locate task id mapping method.");
            method.Invoke(Runtime.SessionService, new object[] { taskId, taskIndex });
        }

        public static async Task<NotificationFixture> CreateAsync(
            bool useNotify,
            string language = "en-us",
            INotificationProviderFeatureService? notificationProviderFeatureService = null)
        {
            var root = Path.Combine(Path.GetTempPath(), "maa-taskqueue-notification-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "config"));

            var log = new UiLogService();
            var diagnostics = new UiDiagnosticsService(root, log);
            var config = new UnifiedConfigurationService(
                new AvaloniaJsonConfigStore(root),
                new GuiNewJsonConfigImporter(),
                new GuiJsonConfigImporter(),
                log,
                root);
            await config.LoadOrBootstrapAsync();

            config.CurrentConfig.GlobalValues[ConfigurationKeys.Localization] = JsonValue.Create(language);
            config.CurrentConfig.GlobalValues[ConfigurationKeys.UseNotify] = JsonValue.Create(useNotify);
            if (config.TryGetCurrentProfile(out var profile))
            {
                profile.Values["ClientType"] = JsonValue.Create("Official");
                profile.Values["ServerType"] = JsonValue.Create("CN");
                profile.Values["ConnectAddress"] = JsonValue.Create("127.0.0.1:5555");
                profile.Values["ConnectConfig"] = JsonValue.Create("General");
                profile.Values["AutoDetect"] = JsonValue.Create(true);
            }

            var bridge = new TestBridge();
            var session = new UnifiedSessionService(bridge, config, log, new SessionStateMachine());
            var platform = new PlatformServiceBundle
            {
                TrayService = new NoOpTrayService(),
                NotificationService = new NoOpNotificationService(),
                HotkeyService = new NoOpGlobalHotkeyService(),
                AutostartService = new NoOpAutostartService(),
                FileDialogService = new NoOpFileDialogService(),
                OverlayService = new NoOpOverlayCapabilityService(),
                PostActionExecutorService = new NoOpPostActionExecutorService(),
            };

            var capability = new PlatformCapabilityFeatureService(platform, diagnostics);
            var tracking = new NotificationTrackingPlatformCapabilityService(capability);
            var connect = new ConnectFeatureService(session, config);
            var shell = new ShellFeatureService(connect);
            var taskQueue = new TaskQueueFeatureService(session, config);
            var dialog = new DialogFeatureService(diagnostics);
            var postAction = new PostActionFeatureService(config, diagnostics, platform.PostActionExecutorService);
            var versionUpdate = new VersionUpdateFeatureService(config, diagnostics, uiLogService: log, runtimeBaseDirectory: root);

            var runtime = new MAAUnifiedRuntime
            {
                CoreBridge = bridge,
                ConfigurationService = config,
                ResourceWorkflowService = new ResourceWorkflowService(root, bridge, log),
                SessionService = session,
                Platform = platform,
                LogService = log,
                DiagnosticsService = diagnostics,
                ConnectFeatureService = connect,
                ShellFeatureService = shell,
                TaskQueueFeatureService = taskQueue,
                CopilotFeatureService = new CopilotFeatureService(),
                ToolboxFeatureService = new ToolboxFeatureService(),
                RemoteControlFeatureService = new RemoteControlFeatureService(),
                PlatformCapabilityService = tracking,
                OverlayFeatureService = new OverlayFeatureService(tracking),
                NotificationProviderFeatureService = notificationProviderFeatureService ?? new NotificationProviderFeatureService(),
                SettingsFeatureService = new SettingsFeatureService(config, tracking, diagnostics),
                DialogFeatureService = dialog,
                PostActionFeatureService = postAction,
                VersionUpdateFeatureService = versionUpdate,
                UiLanguageCoordinator = new UiLanguageCoordinator(config),
            };

            var connectionState = new ConnectionGameSharedStateViewModel
            {
                ConnectAddress = "127.0.0.1:5555",
                ConnectConfig = "General",
                ClientType = "Official",
                AutoDetect = true,
            };

            var viewModel = new TaskQueuePageViewModel(runtime, connectionState);
            return new NotificationFixture(root, config, runtime, tracking, viewModel);
        }

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch
            {
                // ignore cleanup failures
            }
        }

        public static async Task InvokeCallbackAsync(
            TaskQueuePageViewModel vm,
            CoreCallbackEvent callback,
            RunOwnershipLease? runLease = null)
        {
            var method = typeof(TaskQueuePageViewModel).GetMethod(
                "HandleCallbackCoreAsync",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (method is null)
            {
                throw new InvalidOperationException("Unable to locate TaskQueue callback handler.");
            }

            var result = method.Invoke(vm, new object?[] { callback, runLease ?? GetActiveRunLease(vm) }) as Task
                ?? throw new InvalidOperationException("TaskQueue callback handler did not return a task.");
            await result;
        }

        /// <summary>
        /// Declares the main-queue run ownership a real StartAsync would hold. WPF dev-v2
        /// decides AllTasksCompleted notification/post-action eligibility by that ownership.
        /// </summary>
        public RunOwnershipLease AcquireTaskQueueRun()
        {
            Assert.True(Runtime.SessionService.TryAcquireRun("TaskQueue", out var lease, out _));
            return lease;
        }

        private static RunOwnershipLease? GetActiveRunLease(TaskQueuePageViewModel vm)
        {
            var field = typeof(TaskQueuePageViewModel).GetField("_activeRunLease", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Unable to locate the active run lease field.");
            var snapshot = field.GetValue(vm);
            if (snapshot is null)
            {
                return null;
            }

            var leaseProperty = snapshot.GetType().GetProperty("Lease", BindingFlags.Instance | BindingFlags.Public)
                ?? throw new InvalidOperationException("Unable to locate the run lease snapshot property.");
            return (RunOwnershipLease)leaseProperty.GetValue(snapshot)!;
        }

        private sealed class TestBridge : IMaaCoreBridge
        {
            public Task<CoreResult<CoreInitializeInfo>> InitializeAsync(CoreInitializeRequest request, CancellationToken cancellationToken = default)
                => Task.FromResult(CoreResult<CoreInitializeInfo>.Ok(new CoreInitializeInfo(request.BaseDirectory, "fake", "fake", request.ClientType)));

            public Task<CoreResult<bool>> ConnectAsync(CoreConnectionInfo connectionInfo, CancellationToken cancellationToken = default)
                => Task.FromResult(CoreResult<bool>.Ok(true));

            public Task<CoreResult<int>> AppendTaskAsync(CoreTaskRequest task, CancellationToken cancellationToken = default)
                => Task.FromResult(CoreResult<int>.Ok(1));

            public Task<CoreResult<bool>> StartAsync(CancellationToken cancellationToken = default)
                => Task.FromResult(CoreResult<bool>.Ok(true));

            public Task<CoreResult<bool>> StopAsync(CancellationToken cancellationToken = default)
                => Task.FromResult(CoreResult<bool>.Ok(true));

            public Task<CoreResult<CoreRuntimeStatus>> GetRuntimeStatusAsync(CancellationToken cancellationToken = default)
                => Task.FromResult(CoreResult<CoreRuntimeStatus>.Ok(new CoreRuntimeStatus(true, true, false)));

            public Task<CoreResult<bool>> AttachWindowAsync(CoreAttachWindowRequest request, CancellationToken cancellationToken = default)
                => Task.FromResult(CoreResult<bool>.Fail(new CoreError(CoreErrorCode.NotSupported, "not supported")));

            public Task<CoreResult<byte[]>> GetImageAsync(CancellationToken cancellationToken = default)
                => Task.FromResult(CoreResult<byte[]>.Ok(Array.Empty<byte>()));

            public async IAsyncEnumerable<CoreCallbackEvent> CallbackStreamAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask;
                yield break;
            }

            public ValueTask DisposeAsync()
                => ValueTask.CompletedTask;
        }
    }
}
