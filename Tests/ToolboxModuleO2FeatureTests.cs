using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using MAAUnified.App.Features.Dialogs;
using MAAUnified.App.ViewModels.Infrastructure;
using MAAUnified.App.ViewModels.Toolbox;
using MAAUnified.Application.Models;
using MAAUnified.CoreBridge;
using LegacyConfigurationKeys = MAAUnified.Compat.Constants.ConfigurationKeys;

namespace MAAUnified.Tests;

public sealed class ToolboxModuleO2FeatureTests
{
    [Fact]
    public async Task InitializeAsync_ShouldLoadBridgeSettingsAndPersistedToolData()
    {
        var globalSeeds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LegacyConfigurationKeys.ChooseLevel3] = "false",
            [LegacyConfigurationKeys.ChooseLevel4] = "true",
            [LegacyConfigurationKeys.ChooseLevel5] = "true",
            [LegacyConfigurationKeys.ChooseLevel6] = "false",
            [LegacyConfigurationKeys.ToolBoxChooseLevel3Time] = "510",
            [LegacyConfigurationKeys.ToolBoxChooseLevel4Time] = "520",
            [LegacyConfigurationKeys.ToolBoxChooseLevel5Time] = "530",
            [LegacyConfigurationKeys.AutoSetTime] = "false",
            [LegacyConfigurationKeys.RecruitmentShowPotential] = "false",
            [LegacyConfigurationKeys.GachaShowDisclaimerNoMore] = "true",
            [LegacyConfigurationKeys.PeepTargetFps] = "37",
            [LegacyConfigurationKeys.MiniGameTaskName] = "MiniGame@SecretFront",
            [LegacyConfigurationKeys.MiniGameSecretFrontEnding] = "D",
            [LegacyConfigurationKeys.MiniGameSecretFrontEvent] = "游侠",
            [LegacyConfigurationKeys.OperBoxData] = "[{\"id\":\"char_003_kalts\",\"name\":\"凯尔希\",\"rarity\":6,\"elite\":2,\"level\":90,\"own\":true,\"potential\":6}]",
            [LegacyConfigurationKeys.DepotResult] = "{\"done\":true,\"data\":\"{\\\"2001\\\":123}\",\"syncTime\":\"2026-03-12T08:00:00.0000000+00:00\"}",
        };

        await using var fixture = await ToolboxTestFixture.CreateAsync(globalSeeds);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);

        await vm.InitializeAsync();

        Assert.False(vm.ChooseLevel3);
        Assert.True(vm.ChooseLevel4);
        Assert.True(vm.ChooseLevel5);
        Assert.False(vm.ChooseLevel6);
        Assert.Equal(510, vm.RecruitLevel3Time);
        Assert.Equal(520, vm.RecruitLevel4Time);
        Assert.Equal(530, vm.RecruitLevel5Time);
        Assert.False(vm.RecruitAutoSetTime);
        Assert.False(vm.RecruitmentShowPotential);
        Assert.True(vm.GachaShowDisclaimerNoMore);
        Assert.True(vm.GachaShowDisclaimer);
        Assert.Equal(37, vm.PeepTargetFps);
        Assert.Equal("MiniGame@SecretFront", vm.MiniGameTaskName);
        Assert.Equal("D", vm.MiniGameSecretFrontEnding);
        Assert.Equal("游侠", vm.MiniGameSecretFrontEvent);
        Assert.Equal("MiniGame@SecretFront@Begin@EndingD@游侠", vm.GetMiniGameTask());
        Assert.Empty(vm.OperBoxHaveList);
        vm.SelectedTabIndex = 1;
        Dispatcher.UIThread.RunJobs(null);
        Assert.Single(vm.OperBoxHaveList);
        Assert.Single(vm.DepotResult);
        Assert.Contains("char_003_kalts", vm.OperBoxExportText, StringComparison.Ordinal);
        Assert.Contains("@penguin-statistics/depot", vm.ArkPlannerResult, StringComparison.Ordinal);
        Assert.Contains("2001", vm.LoliconResult, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InitializeAsync_ShouldResolveToolboxImagesAndDefaultMiniGameTips()
    {
        var globalSeeds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LegacyConfigurationKeys.OperBoxData] = "[{\"id\":\"char_003_kalts\",\"name\":\"凯尔希\",\"rarity\":6,\"elite\":2,\"level\":90,\"own\":true,\"potential\":6}]",
            [LegacyConfigurationKeys.DepotResult] = "{\"done\":true,\"data\":\"{\\\"2001\\\":123}\"}",
        };

        await using var fixture = await ToolboxTestFixture.CreateAsync(globalSeeds);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);

        await vm.InitializeAsync();
        Assert.Empty(vm.OperBoxHaveList);
        vm.SelectedTabIndex = 1;
        Dispatcher.UIThread.RunJobs(null);

        Assert.NotNull(ToolboxAssetCatalog.ResolveOperatorEliteAssetPath(vm.OperBoxHaveList[0].Elite));
        Assert.NotNull(ToolboxAssetCatalog.ResolveOperatorPotentialAssetPath(vm.OperBoxHaveList[0].Potential));
        var itemPath = ToolboxAssetCatalog.ResolveItemImagePath(vm.DepotResult[0].Id);
        Assert.NotNull(itemPath);
        Assert.Contains(Path.Combine("Assets", "Toolbox", "Items"), itemPath!, StringComparison.Ordinal);

        vm.MiniGameTaskName = "SS@Store@Begin";
        Assert.Equal("请在活动商店页面开始。\n不买无限池。", vm.MiniGameTip);
        vm.MiniGameTaskName = "MiniGame@SecretFront";
        Assert.Equal("在选小队界面开始，如有存档须手动删除。\n第一次打自己看完把教程关了。\n推荐勾选游戏内「继承上一支队伍发回的数据」", vm.MiniGameTip);
    }

    [Fact]
    public async Task SetLanguage_ShouldRefreshToolboxLocalizedHeadersAndTips()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        vm.SetLanguage("en-us");

        var notOwnedHeaderTemplate = vm.Texts["Toolbox.OperBox.Header.NotOwned"];
        var ownedHeaderTemplate = vm.Texts["Toolbox.OperBox.Header.Owned"];
        var currentMiniGame = Assert.Single(
            vm.MiniGameTaskList, item => string.Equals(item.Value, vm.MiniGameTaskName, StringComparison.Ordinal));
        var expectedMiniGameTip = string.IsNullOrWhiteSpace(currentMiniGame.Tip)
            ? string.Format(CultureInfo.InvariantCulture, vm.Texts["Toolbox.MiniGame.CurrentTask"], currentMiniGame.Display)
            : currentMiniGame.Tip;

        AssertHeaderMatchesLocalizedTemplate(notOwnedHeaderTemplate, vm.OperBoxNotHaveHeader);
        AssertHeaderMatchesLocalizedTemplate(ownedHeaderTemplate, vm.OperBoxHaveHeader);
        Assert.Equal("Not synced yet", vm.LastDepotSyncTimeText);
        Assert.Equal("Peek through MAA's eyes?", vm.PeepTip);
        Assert.Equal(expectedMiniGameTip, vm.MiniGameTip);
    }

    [Fact]
    public async Task SetLanguage_ShouldNotifyLocalizedTextMapsForViewBindings()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.SetLanguage("en-us");

        Assert.Contains(nameof(ToolboxPageViewModel.Texts), changed);
        Assert.Contains(nameof(ToolboxPageViewModel.RootTexts), changed);
        Assert.Contains(nameof(ToolboxPageViewModel.RecruitTabTitle), changed);
        Assert.Contains(nameof(ToolboxPageViewModel.ExecutionReviewTitle), changed);
        Assert.Contains(string.Empty, changed);
    }

    [Fact]
    public async Task SetLanguage_ShouldRefreshToolboxTextsAcrossMultipleLanguageSwitches()
    {
        var globalSeeds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LegacyConfigurationKeys.OperBoxData] = "[{\"id\":\"char_003_kalts\",\"name\":\"凯尔希\",\"rarity\":6,\"elite\":2,\"level\":90,\"own\":true,\"potential\":6}]",
        };

        await using var fixture = await ToolboxTestFixture.CreateAsync(globalSeeds);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();
        vm.SelectedTabIndex = 1;
        Dispatcher.UIThread.RunJobs(null);

        var zhTexts = vm.Texts;

        vm.SetLanguage("en-us");

        var enTexts = vm.Texts;
        Assert.NotSame(zhTexts, enTexts);
        Assert.Equal("Recruit Recognition", vm.Texts["Toolbox.Tab.Recruit"]);
        Assert.Equal("Copy to clipboard", vm.Texts["Toolbox.OperBox.CopyToClipboard"]);
        Assert.Equal(vm.Texts["Toolbox.Tab.Recruit"], vm.RecruitTabTitle);
        Assert.Equal(vm.Texts["Toolbox.OperBox.CopyToClipboard"], vm.OperBoxCopyToClipboardText);
        Assert.Equal(vm.Texts["Toolbox.Action.StartRecognition"], vm.StartRecognitionText);
        Assert.Equal(vm.Texts["Toolbox.Section.ExecutionReview"], vm.ExecutionReviewTitle);
        AssertHeaderMatchesLocalizedTemplate(vm.Texts["Toolbox.OperBox.Header.Owned"], vm.OperBoxHaveHeader);

        vm.SetLanguage("ja-jp");

        var jaTexts = vm.Texts;
        Assert.NotSame(enTexts, jaTexts);
        Assert.Equal("公開求人認識", vm.Texts["Toolbox.Tab.Recruit"]);
        Assert.Equal("クリップボードにコピー", vm.Texts["Toolbox.OperBox.CopyToClipboard"]);
        Assert.Equal("目標FPS", vm.Texts["Toolbox.Peep.TargetFps"]);
        Assert.Equal(vm.Texts["Toolbox.Tab.Recruit"], vm.RecruitTabTitle);
        Assert.Equal(vm.Texts["Toolbox.OperBox.CopyToClipboard"], vm.OperBoxCopyToClipboardText);
        Assert.Equal(vm.Texts["Toolbox.Action.StartRecognition"], vm.StartRecognitionText);
        Assert.Equal(vm.Texts["Toolbox.Section.ExecutionReview"], vm.ExecutionReviewTitle);
        Assert.Equal(vm.Texts["Toolbox.Peep.TargetFps"], vm.PeepTargetFpsText);
        AssertHeaderMatchesLocalizedTemplate(vm.Texts["Toolbox.OperBox.Header.Owned"], vm.OperBoxHaveHeader);
    }

    [Fact]
    public async Task StartRecruitAsync_ShouldConnectAppendStartAndPersistSettings()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync(
            profileSeeds: new Dictionary<string, JsonNode?>
            {
                ["ServerType"] = JsonValue.Create("KR"),
            });
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();
        vm.ChooseLevel3 = true;
        vm.ChooseLevel4 = false;
        vm.ChooseLevel5 = true;
        vm.ChooseLevel6 = true;
        vm.RecruitLevel3Time = 500;
        vm.RecruitLevel4Time = 510;
        vm.RecruitLevel5Time = 520;

        await vm.StartRecruitAsync();

        Assert.Equal(ToolboxExecutionState.Executing, vm.ExecutionState);
        Assert.Equal(1, fixture.Bridge.ConnectCallCount);
        Assert.Equal(1, fixture.Bridge.StartCallCount);
        var task = Assert.Single(fixture.Bridge.AppendedTasks);
        Assert.Equal("Recruit", task.Type);
        var payload = Assert.IsType<JsonObject>(JsonNode.Parse(task.ParamsJson));
        var selectLevels = Assert.IsType<JsonArray>(payload["select"]);
        var selected = selectLevels
            .Select(node => node is null ? int.MinValue : node.GetValue<int>())
            .ToArray();
        Assert.Contains(3, selected);
        Assert.Contains(5, selected);
        Assert.Contains(6, selected);
        Assert.DoesNotContain(4, selected);
        Assert.True(payload["set_time"]?.GetValue<bool>() ?? false);
        var recruitTime = Assert.IsType<JsonObject>(payload["recruitment_time"]);
        Assert.DoesNotContain("6", recruitTime.Select(pair => pair.Key), StringComparer.Ordinal);
        Assert.Equal("KR", payload["server"]?.GetValue<string>());
        Assert.Equal("500", fixture.Config.CurrentConfig.GlobalValues[LegacyConfigurationKeys.ToolBoxChooseLevel3Time]?.ToString());
        Assert.Equal("520", fixture.Config.CurrentConfig.GlobalValues[LegacyConfigurationKeys.ToolBoxChooseLevel5Time]?.ToString());
        Assert.Equal("Toolbox", fixture.Runtime.SessionService.CurrentRunOwner);
    }

    [Fact]
    public async Task StartRecruitAsync_WithNoSelectedLevels_ShouldDispatchAnEmptySelect()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();
        vm.ChooseLevel3 = false;
        vm.ChooseLevel4 = false;
        vm.ChooseLevel5 = false;
        vm.ChooseLevel6 = false;

        await vm.StartRecruitAsync();

        Assert.Equal(ToolboxExecutionState.Executing, vm.ExecutionState);
        var payload = Assert.IsType<JsonObject>(JsonNode.Parse(Assert.Single(fixture.Bridge.AppendedTasks).ParamsJson));
        Assert.Empty(Assert.IsType<JsonArray>(payload["select"]));
    }

    [Fact]
    public async Task StartRecognition_WhenConnectionFails_ShouldPersistRecruitSettingsAndReplacePageStatus()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        fixture.Bridge.ForceConnectFailure = true;
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();
        vm.ChooseLevel3 = false;
        vm.ChooseLevel4 = true;
        vm.ChooseLevel5 = false;
        vm.ChooseLevel6 = false;

        await vm.StartRecruitAsync();

        Assert.Equal(ToolboxExecutionState.Failed, vm.ExecutionState);
        Assert.Equal(bool.FalseString, fixture.Config.CurrentConfig.GlobalValues[LegacyConfigurationKeys.ChooseLevel3]?.ToString());
        Assert.NotEqual(vm.Texts["Toolbox.Status.Recognizing"], vm.RecruitInfo);
        Assert.Contains("连接", vm.RecruitInfo, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartOperBoxAsync_WhenConnectionFails_ShouldReplacePageStatus()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        fixture.Bridge.ForceConnectFailure = true;
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        await vm.StartOperBoxAsync();

        Assert.Equal(ToolboxExecutionState.Failed, vm.ExecutionState);
        Assert.NotEqual(vm.Texts["Toolbox.Status.Recognizing"], vm.OperBoxInfo);
        Assert.Contains("连接", vm.OperBoxInfo, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InitializeAsync_ShouldLoadWpfOperBoxAndDepotDataFiles()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var dataDirectory = Path.Combine(fixture.Root, "data");
        Directory.CreateDirectory(dataDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(dataDirectory, "OperBoxData.json"),
            """[{"id":"char_003_kalts","name":"凯尔希","rarity":6,"elite":2,"level":90,"own":true,"potential":6}]""");
        await File.WriteAllTextAsync(
            Path.Combine(dataDirectory, "DepotData.json"),
            """{"2001":123}""");

        using var _ = ToolboxAssetCatalog.PushTestBaseDirectoriesForTests(fixture.Root);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        Assert.True(vm.CanExportOperBox);
        Assert.Contains("char_003_kalts", vm.OperBoxExportText, StringComparison.Ordinal);
        Assert.Equal("2001", Assert.Single(vm.DepotResult).Id);
    }

    [Fact]
    public async Task OperBoxExport_WithoutRecognitionHistory_ShouldBeDisabledAndEmpty()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        Assert.False(vm.CanExportOperBox);
        Assert.Equal(string.Empty, vm.OperBoxExportText);
    }

    [Fact]
    public async Task PeepTargetFps_ShouldAllow600AndPersistImmediately()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        vm.PeepTargetFps = 600;
        await WaitForGlobalSettingAsync(fixture, LegacyConfigurationKeys.PeepTargetFps, "600");

        Assert.Equal(600, vm.PeepTargetFps);
        Assert.Equal("600", fixture.Config.CurrentConfig.GlobalValues[LegacyConfigurationKeys.PeepTargetFps]?.ToString());
    }

    [Fact]
    public async Task RecruitSettings_ShouldPersistImmediatelyWithoutDispatch()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        vm.ChooseLevel3 = false;
        await WaitForGlobalSettingAsync(fixture, LegacyConfigurationKeys.ChooseLevel3, "False");

        vm.RecruitAutoSetTime = false;
        await WaitForGlobalSettingAsync(fixture, LegacyConfigurationKeys.AutoSetTime, "False");

        vm.RecruitmentShowPotential = false;
        await WaitForGlobalSettingAsync(fixture, LegacyConfigurationKeys.RecruitmentShowPotential, "False");

        vm.RecruitLevel3Time = 120;
        await WaitForGlobalSettingAsync(fixture, LegacyConfigurationKeys.ToolBoxChooseLevel3Time, "120");

        Assert.Equal("False", fixture.Config.CurrentConfig.GlobalValues[LegacyConfigurationKeys.ChooseLevel3]?.ToString());
        Assert.Equal("120", fixture.Config.CurrentConfig.GlobalValues[LegacyConfigurationKeys.ToolBoxChooseLevel3Time]?.ToString());
    }

    [Fact]
    public async Task MiniGameSettings_ShouldPersistImmediatelyWithoutDispatch()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        vm.MiniGameTaskName = "GreenTicket@Store@Begin";
        await WaitForGlobalSettingAsync(fixture, LegacyConfigurationKeys.MiniGameTaskName, "GreenTicket@Store@Begin");

        vm.MiniGameSecretFrontEnding = "B";
        await WaitForGlobalSettingAsync(fixture, LegacyConfigurationKeys.MiniGameSecretFrontEnding, "B");

        vm.MiniGameSecretFrontEvent = "游侠";
        await WaitForGlobalSettingAsync(fixture, LegacyConfigurationKeys.MiniGameSecretFrontEvent, "游侠");

        Assert.Equal("GreenTicket@Store@Begin", fixture.Config.CurrentConfig.GlobalValues[LegacyConfigurationKeys.MiniGameTaskName]?.ToString());
    }

    [Fact]
    public async Task MiniGameRunningState_ShouldLockOptionEditingUntilStopped()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        Assert.False(vm.IsMiniGameRunning);
        Assert.True(vm.CanEditMiniGameOptions);

        await vm.StartMiniGameAsync();

        Assert.Equal(ToolboxExecutionState.Executing, vm.ExecutionState);
        Assert.True(vm.IsMiniGameRunning);
        Assert.False(vm.CanEditMiniGameOptions);

        await vm.StopActiveToolAsync();

        Assert.False(vm.IsMiniGameRunning);
        Assert.True(vm.CanEditMiniGameOptions);
        Assert.Equal(UiErrorCode.ToolboxExecutionCancelled, vm.LastExecutionErrorCode);
    }

    [Fact]
    public async Task InitializeAsync_ShouldNotPersistProgrammaticMiniGameFallback()
    {
        var globalSeeds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LegacyConfigurationKeys.MiniGameTaskName] = "MiniGame@Unavailable@Begin",
        };

        await using var fixture = await ToolboxTestFixture.CreateAsync(globalSeeds);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        // WPF dev-v2 ordering starts the built-in list with Secret Front, so the
        // programmatic fallback is the first available entry for the active client.
        Assert.NotEqual("MiniGame@Unavailable@Begin", vm.MiniGameTaskName);
        Assert.Contains(vm.MiniGameTaskList, item => string.Equals(item.Value, vm.MiniGameTaskName, StringComparison.Ordinal));

        // The unavailable persisted selection is dropped from the view model, but
        // the programmatic fallback must not silently overwrite the persisted value.
        await Task.Delay(200);
        Assert.Equal(
            "MiniGame@Unavailable@Begin",
            fixture.Config.CurrentConfig.GlobalValues[LegacyConfigurationKeys.MiniGameTaskName]?.ToString());
    }

    [Fact]
    public async Task MiniGameEntries_ShouldUseCurrentClientAndFilterTimeAndCoreVersion()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "gui"));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, "gui", "StageActivityV2.json"),
            """
            {
              "Official": {
                "miniGame": [
                  { "Display": "可用", "Value": "MiniGame@Available", "MinimumRequired": "v1.0.0", "Activity": { "UtcStartTime": "2026/01/01 00:00:00", "UtcExpireTime": "2026/12/31 00:00:00", "TimeZone": 0 } },
                  { "Display": "过期", "Value": "MiniGame@Expired", "Activity": { "UtcStartTime": "2025/01/01 00:00:00", "UtcExpireTime": "2025/12/31 00:00:00", "TimeZone": 0 } },
                  { "Display": "版本过低", "Value": "MiniGame@NewCore", "MinimumRequired": "v2.0.0" }
                ]
              }
            }
            """);

        using var _ = ToolboxAssetCatalog.PushTestBaseDirectoriesForTests(fixture.Root);
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var official = ToolboxAssetCatalog.GetMiniGameEntries("Official", "zh-cn", "v1.0.0", now);
        var en = ToolboxAssetCatalog.GetMiniGameEntries("YoStarEN", "zh-cn", "v1.0.0", now);

        Assert.Contains(official, entry => entry.Value == "MiniGame@Available");
        Assert.DoesNotContain(official, entry => entry.Value is "MiniGame@Expired" or "MiniGame@NewCore");
        Assert.DoesNotContain(en, entry => entry.Value == "MiniGame@Available");
    }

    [Fact]
    public async Task StartDepotAsync_ShouldKeepPreviousResultsUntilNewResultArrives()
    {
        var globalSeeds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LegacyConfigurationKeys.DepotResult] = "{\"done\":true,\"data\":\"{\\\"2001\\\":123}\"}",
        };

        await using var fixture = await ToolboxTestFixture.CreateAsync(globalSeeds);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();
        Assert.Single(vm.DepotResult);

        await vm.StartDepotAsync();

        // WPF parity (0302381585): starting a recognition must not wipe the cached inventory.
        // The list is only replaced after a non-empty result arrives, so export payloads keep
        // showing the last known depot while the run is in progress.
        Assert.Single(vm.DepotResult);
        Assert.True(vm.HasDepotResult);
        Assert.Contains("2001", vm.ArkPlannerResult, StringComparison.Ordinal);
        Assert.Contains("2001", vm.LoliconResult, StringComparison.Ordinal);
        Assert.Equal(ToolboxExecutionState.Executing, vm.ExecutionState);
        Assert.Equal("Depot", Assert.Single(fixture.Bridge.AppendedTasks).Type);
    }

    [Fact]
    public async Task StartToolAsync_WhenToolboxBusy_ShouldShowDedicatedBusyDialogWithoutAppending()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var dialogService = new RecordingDialogService(DialogReturnSemantic.Confirm);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState, dialogService);
        await vm.InitializeAsync();

        DialogErrorRaisedEvent? raised = null;
        fixture.Runtime.DialogFeatureService.ErrorRaised += (_, e) => raised = e;

        await vm.StartRecruitAsync();
        await vm.StartDepotAsync();

        Assert.Equal(1, dialogService.WarningConfirmCallCount);
        Assert.Equal("Toolbox.Busy", dialogService.LastScope);
        Assert.NotNull(dialogService.LastRequest);
        Assert.Contains("正在执行", dialogService.LastRequest!.Title, StringComparison.Ordinal);
        Assert.Contains("招募识别", dialogService.LastRequest.Message, StringComparison.Ordinal);
        Assert.Equal("取消", dialogService.LastRequest.ConfirmText);
        Assert.Equal("停止当前任务", dialogService.LastRequest.CancelText);
        var appendedTask = Assert.Single(fixture.Bridge.AppendedTasks);
        Assert.Equal("Recruit", appendedTask.Type);
        Assert.Equal("Toolbox", fixture.Runtime.SessionService.CurrentRunOwner);
        Assert.Equal(ToolboxExecutionState.Executing, vm.ExecutionState);
        Assert.Equal(UiErrorCode.ToolboxExecutionFailed, vm.LastExecutionErrorCode);
        Assert.Null(raised);
        Assert.Equal(0, dialogService.ErrorCallCount);
    }

    [Fact]
    public async Task StartToolAsync_WhenBridgeNotInitialized_ShouldShowRetryableDialogWithoutGlobalErrorPopup()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        fixture.Bridge.ForceConnectFailure = true;
        fixture.Bridge.ConnectFailureCode = CoreErrorCode.NotInitialized;
        fixture.Bridge.ConnectFailureMessage = "Bridge is not initialized.";
        var dialogService = new RecordingDialogService(DialogReturnSemantic.Close);
        DialogErrorRaisedEvent? raised = null;
        fixture.Runtime.DialogFeatureService.ErrorRaised += (_, e) => raised = e;
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState, dialogService);
        await vm.InitializeAsync();

        await vm.StartRecruitAsync();

        Assert.Equal(1, dialogService.WarningConfirmCallCount);
        Assert.Equal("Toolbox.RetryableError", dialogService.LastScope);
        Assert.NotNull(dialogService.LastRequest);
        Assert.Contains("手速", dialogService.LastRequest!.Message, StringComparison.Ordinal);
        Assert.Equal("重试", dialogService.LastRequest.ConfirmText);
        Assert.Equal("稍后再试", dialogService.LastRequest.CancelText);
        Assert.Equal(ToolboxExecutionState.Failed, vm.ExecutionState);
        Assert.Equal(CoreErrorCode.NotInitialized.ToString(), vm.LastExecutionErrorCode);
        Assert.Null(raised);
        Assert.Equal(0, dialogService.ErrorCallCount);
    }

    [Fact]
    public async Task StartToolAsync_WhenBridgeNotInitializedAndDetailsClicked_ShouldOpenErrorDetails()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        fixture.Bridge.ForceConnectFailure = true;
        fixture.Bridge.ConnectFailureCode = CoreErrorCode.NotInitialized;
        fixture.Bridge.ConnectFailureMessage = "Bridge is not initialized.";
        var dialogService = new RecordingDialogService(DialogReturnSemantic.Details);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState, dialogService);
        await vm.InitializeAsync();

        await vm.StartRecruitAsync();

        Assert.Equal(1, dialogService.WarningConfirmCallCount);
        Assert.Equal(1, dialogService.ErrorCallCount);
        Assert.Equal("Toolbox.Busy.ErrorDetails", dialogService.LastErrorScope);
        Assert.NotNull(dialogService.LastErrorRequest);
        Assert.Equal("Toolbox.Recruit", dialogService.LastErrorRequest!.Context);
        Assert.Equal(CoreErrorCode.NotInitialized.ToString(), dialogService.LastErrorRequest.Result.Error?.Code);
    }

    [Fact]
    public async Task StartOperBoxAsync_WhenConnectionFails_ShouldReportFriendlyConnectFailedError()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        fixture.Bridge.ForceConnectFailure = true;
        DialogErrorRaisedEvent? raised = null;
        fixture.Runtime.DialogFeatureService.ErrorRaised += (_, e) => raised = e;
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        await vm.StartOperBoxAsync();

        Assert.Equal(ToolboxExecutionState.Failed, vm.ExecutionState);
        Assert.Equal(UiErrorCode.ConnectFailed, vm.LastExecutionErrorCode);
        Assert.NotNull(raised);
        Assert.Equal("Toolbox.OperBox", raised!.Context);
        Assert.Equal(UiErrorCode.ConnectFailed, raised.Result.Error?.Code);
        Assert.DoesNotContain("Connection command failed to exec", raised.Result.Message, StringComparison.Ordinal);
        Assert.Contains("\"stage\":\"connect\"", raised.Result.Error?.Details ?? string.Empty, StringComparison.Ordinal);

        var localized = DialogTextCatalog.LocalizeErrorResult("zh-cn", raised.Result);
        Assert.Equal("连接模拟器失败。", localized.Message);
        Assert.Contains("ADB", DialogTextCatalog.BuildErrorSuggestion("zh-cn", raised.Result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartGachaAsync_ShouldStartCustomTaskAndAutoPeep()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();
        vm.AgreeGachaDisclaimer();

        await vm.StartGachaAsync(once: false);

        Assert.Equal(ToolboxExecutionState.Executing, vm.ExecutionState);
        Assert.True(vm.IsGachaInProgress);
        Assert.True(vm.Peeping);
        Assert.Equal(1, fixture.Bridge.StartCallCount);
        Assert.Single(fixture.Bridge.AppendedTasks);
        Assert.Contains("GachaTenTimes", fixture.Bridge.AppendedTasks[0].ParamsJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfirmGachaDisclaimerAsync_ShouldIssueLocalizedDialogRequest_AndAcceptOnConfirm()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var dialogService = new RecordingDialogService(DialogReturnSemantic.Confirm);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState, dialogService);
        await vm.InitializeAsync();

        vm.SetLanguage("en-us");

        var confirmed = await vm.ConfirmGachaDisclaimerAsync();

        Assert.True(confirmed);
        Assert.False(vm.GachaShowDisclaimer);
        Assert.Equal(1, dialogService.WarningConfirmCallCount);
        Assert.Equal("Toolbox.Gacha.Disclaimer", dialogService.LastScope);
        var request = dialogService.LastRequest;
        Assert.NotNull(request);
        Assert.Equal(DialogTextCatalog.WarningDialogTitle("en-us"), request.Title);
        Assert.Equal(vm.GachaWarningText, request.Message);
        Assert.Equal(DialogTextCatalog.WarningDialogConfirmButton("en-us"), request.ConfirmText);
        Assert.Equal(DialogTextCatalog.WarningDialogCancelButton("en-us"), request.CancelText);
        Assert.Equal("en-us", request.Language);

        var chrome = request.Chrome;
        Assert.NotNull(chrome);
        var chromeSnapshot = chrome!.GetSnapshot("en-us");
        Assert.Equal(vm.GachaWarningText, chromeSnapshot.GetNamedTextOrDefault(DialogTextCatalog.ChromeKeys.Prompt));
        Assert.Equal(vm.GachaDisclaimerLeadText, chromeSnapshot.GetNamedTextOrDefault(DialogTextCatalog.ChromeKeys.LeadText));
        Assert.Equal(vm.GachaDisclaimerEmphasisText, chromeSnapshot.GetNamedTextOrDefault(DialogTextCatalog.ChromeKeys.EmphasisText));
        Assert.Equal(vm.GachaDisclaimerBodyText, chromeSnapshot.GetNamedTextOrDefault(DialogTextCatalog.ChromeKeys.DetailText));
    }

    [Fact]
    public async Task ConfirmGachaDisclaimerAsync_ShouldKeepDisclaimerVisible_WhenDialogIsNotConfirmed()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var dialogService = new RecordingDialogService(DialogReturnSemantic.Cancel);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState, dialogService);
        await vm.InitializeAsync();

        var confirmed = await vm.ConfirmGachaDisclaimerAsync();

        Assert.False(confirmed);
        Assert.True(vm.GachaShowDisclaimer);
        Assert.Equal(1, dialogService.WarningConfirmCallCount);
    }

    [Fact]
    public async Task TogglePeepAsync_ShouldAcquireOwnerAndReleaseOnSecondToggle()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        await vm.TogglePeepAsync();
        Assert.True(vm.Peeping);
        Assert.Equal("Toolbox", fixture.Runtime.SessionService.CurrentRunOwner);

        await vm.TogglePeepAsync();
        Assert.False(vm.Peeping);
        Assert.Null(fixture.Runtime.SessionService.CurrentRunOwner);
    }

    [Theory]
    [InlineData(1280 * 720 * 3, 1280, 720)]
    [InlineData(1600 * 900 * 3, 1600, 900)]
    [InlineData(1920 * 1080 * 3, 1920, 1080)]
    [InlineData(2560 * 1440 * 3, 2560, 1440)]
    [InlineData(3200 * 1800 * 3, 3200, 1800)]
    [InlineData(3840 * 2160 * 3, 3840, 2160)]
    public void TryResolvePeepRawFrameSize_ShouldAcceptSupported16By9Resolutions(int byteLength, int expectedWidth, int expectedHeight)
    {
        var resolved = ToolboxPageViewModel.TryResolvePeepRawFrameSize(byteLength, out var width, out var height);

        Assert.True(resolved);
        Assert.Equal(expectedWidth, width);
        Assert.Equal(expectedHeight, height);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(1280 * 720 * 3 - 1)]
    [InlineData(1280 * 720 * 3 + 3)]
    [InlineData(1366 * 768 * 3)]
    public void TryResolvePeepRawFrameSize_ShouldRejectUnknownSizes(int byteLength)
    {
        var resolved = ToolboxPageViewModel.TryResolvePeepRawFrameSize(byteLength, out _, out _);

        Assert.False(resolved);
    }

    [Fact]
    public async Task TogglePeepAsync_WithUnresolvableRawFrameSize_ShouldFallBackToEncodedScreenshot()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        fixture.Bridge.RawBgrFrameOverride = new byte[1366 * 768 * 3];
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        await vm.TogglePeepAsync();
        Assert.True(vm.Peeping);

        var fallbackUsed = false;
        for (var attempt = 0; attempt < 100 && !fallbackUsed; attempt++)
        {
            await Task.Delay(20);
            fallbackUsed = fixture.Bridge.GetImageCallCount > 0;
        }

        await vm.TogglePeepAsync();
        Assert.False(vm.Peeping);

        Assert.True(fallbackUsed, "Expected the encoded screenshot fallback after an unresolvable raw frame size.");
        Assert.Equal(1, fixture.Bridge.GetImageBgrCallCount);
    }

    [Fact]
    public async Task TogglePeepAsync_WhenAnotherToolRunning_ShouldShowLocalizedToolNameInBusyMessage()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var dialogService = new RecordingDialogService(DialogReturnSemantic.Close);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState, dialogService);
        await vm.InitializeAsync();

        await vm.StartOperBoxAsync();
        Assert.True(vm.IsOperBoxExecuting);

        await vm.TogglePeepAsync();

        var localizedName = vm.Texts["Toolbox.ToolName.OperBox"];
        Assert.False(vm.Peeping);
        Assert.Equal("Toolbox.Busy", dialogService.LastScope);
        var busyRecord = Assert.Single(vm.ExecutionHistory, record => !record.Success);
        Assert.Contains($"`{localizedName}`", busyRecord.ResultSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("`OperBox`", busyRecord.ResultSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopActiveToolAsync_WhenRecruitRunning_ShouldStopViaToolboxService()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        await vm.StartRecruitAsync();
        Assert.True(vm.IsRecruitExecuting);
        Assert.Equal(vm.Texts["Toolbox.Action.Recognizing"], vm.RecruitStartRecognitionText);

        vm.SetToolActionHover(ToolboxToolKind.Recruit, hovering: true);
        Assert.Equal(vm.Texts["Toolbox.Action.Stop"], vm.RecruitStartRecognitionText);

        await vm.StopActiveToolAsync();

        Assert.Equal(1, fixture.Bridge.StopCallCount);
        Assert.Null(fixture.Runtime.SessionService.CurrentRunOwner);
        Assert.Equal(ToolboxExecutionState.Failed, vm.ExecutionState);
        Assert.Equal(UiErrorCode.ToolboxExecutionCancelled, vm.LastExecutionErrorCode);
        Assert.Equal(vm.Texts["Toolbox.Status.ManuallyStopped"], vm.RecruitInfo);
        Assert.Equal(vm.Texts["Toolbox.Action.StartRecognition"], vm.RecruitStartRecognitionText);
    }

    [Fact]
    public async Task StopActiveToolAsync_WhenStoppedDuringConnect_ShouldNotReportSupersededConnectAsError()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var dialogErrors = new List<DialogErrorRaisedEvent>();
        fixture.Runtime.DialogFeatureService.ErrorRaised += (_, e) => dialogErrors.Add(e);

        // 卡住连接，模拟「已点开始识别、还在连接中」
        fixture.Bridge.ConnectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Bridge.ConnectGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        var startTask = vm.StartOperBoxAsync();
        await fixture.Bridge.ConnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(vm.IsOperBoxExecuting);

        // 连接阶段点「停止执行」：在途 Connect 被顶掉，返回 superseded 的 ConnectTimeout
        await vm.StopActiveToolAsync();
        fixture.Bridge.ConnectGate.SetResult(true);
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(dialogErrors);
        Assert.Equal(ToolboxExecutionState.Failed, vm.ExecutionState);
        Assert.Equal(UiErrorCode.ToolboxExecutionCancelled, vm.LastExecutionErrorCode);
        Assert.Equal(vm.Texts["Toolbox.Status.ManuallyStopped"], vm.OperBoxInfo);
        Assert.Null(fixture.Runtime.SessionService.CurrentRunOwner);

        // 只留一条「已停止」历史，不混入连接失败记录
        var record = Assert.Single(vm.ExecutionHistory);
        Assert.False(record.Success);
        Assert.Equal(UiErrorCode.ToolboxExecutionCancelled, record.ErrorCode);
    }

    [Fact]
    public async Task StartOperBoxAsync_WhenConnectFailsWithoutAStop_ShouldStillReportConnectError()
    {
        // 回归护栏：真实连接失败仍必须按失败上报，不能被「停止抑制」吃掉
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var dialogErrors = new List<DialogErrorRaisedEvent>();
        fixture.Runtime.DialogFeatureService.ErrorRaised += (_, e) => dialogErrors.Add(e);
        fixture.Bridge.ForceConnectFailure = true;
        fixture.Bridge.ConnectFailureCode = CoreErrorCode.ConnectFailed;
        fixture.Bridge.ConnectFailureMessage = "Connection command failed to exec";

        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();
        await vm.StartOperBoxAsync();

        var raised = Assert.Single(dialogErrors);
        Assert.Equal("Toolbox.OperBox", raised.Context);
        Assert.NotEqual(UiErrorCode.ToolboxExecutionCancelled, vm.LastExecutionErrorCode);
        Assert.Equal(ToolboxExecutionState.Failed, vm.ExecutionState);
    }

    [Fact]
    public async Task StopActiveToolAsync_WhenStoppedDuringConnect_ForMiniGame_ShouldAlsoSuppressErrorDialog()
    {
        // MiniGame / PixelPaint / Gacha 走 transitionBeforeConnect=false：
        // 连接阶段 _activeTool 还没有值，停止也得能收尾且不弹框。
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var dialogErrors = new List<DialogErrorRaisedEvent>();
        fixture.Runtime.DialogFeatureService.ErrorRaised += (_, e) => dialogErrors.Add(e);

        fixture.Bridge.ConnectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Bridge.ConnectGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        var startTask = vm.StartMiniGameAsync();
        await fixture.Bridge.ConnectStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await vm.StopActiveToolAsync();
        fixture.Bridge.ConnectGate.SetResult(true);
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(dialogErrors);
        Assert.Equal(UiErrorCode.ToolboxExecutionCancelled, vm.LastExecutionErrorCode);
        Assert.Equal(vm.Texts["Toolbox.Status.ManuallyStopped"], vm.MiniGameTip);
        Assert.Null(fixture.Runtime.SessionService.CurrentRunOwner);
    }

    [Fact]
    public async Task InitializeAsync_ShouldLoadMiniGameEntriesFromStageActivityOverride()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "gui"));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, "gui", "StageActivityV2.json"),
            """
            {
              "Official": {
                "miniGame": [
                  {
                    "Display": "测试小游戏",
                    "Value": "MiniGame@Test@Begin",
                    "Tip": "测试提示"
                  }
                ]
              }
            }
            """);

        using var _ = ToolboxAssetCatalog.PushTestBaseDirectoriesForTests(fixture.Root);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);

        await vm.InitializeAsync();

        var entry = Assert.Single(vm.MiniGameTaskList, item => item.Value == "MiniGame@Test@Begin");
        Assert.Equal("测试小游戏", entry.Display);
        Assert.Equal("测试提示", entry.Tip);
    }

    [Fact]
    public async Task MiniGameEntries_ShouldFilterByCurrentClient_AndRefreshWhenClientChanges()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "gui"));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, "gui", "StageActivityV2.json"),
            """
            {
              "Official": {
                "miniGame": [
                  {
                    "Display": "国服小游戏",
                    "Value": "MiniGame@Official@Begin",
                    "Tip": "国服提示"
                  }
                ]
              },
              "YoStarEN": {
                "miniGame": [
                  {
                    "Display": "EN小游戏",
                    "Value": "MiniGame@EN@Begin",
                    "Tip": "EN提示"
                  }
                ]
              }
            }
            """);

        using var _ = ToolboxAssetCatalog.PushTestBaseDirectoriesForTests(fixture.Root);
        fixture.ConnectionState.ClientType = "Official";
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);

        await vm.InitializeAsync();

        Assert.Contains(vm.MiniGameTaskList, item => item.Value == "MiniGame@Official@Begin");
        Assert.DoesNotContain(vm.MiniGameTaskList, item => item.Value == "MiniGame@EN@Begin");

        fixture.ConnectionState.ClientType = "YoStarEN";

        Assert.Contains(vm.MiniGameTaskList, item => item.Value == "MiniGame@EN@Begin");
        Assert.DoesNotContain(vm.MiniGameTaskList, item => item.Value == "MiniGame@Official@Begin");
    }

    [Fact]
    public async Task OperatorCatalog_ShouldExcludeWpfVirtualOperators()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var resourceDirectory = Path.Combine(fixture.Root, "resource");
        Directory.CreateDirectory(resourceDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(resourceDirectory, "battle_data.json"),
            """
            {
              "chars": {
                "char_003_kalts": { "name": "凯尔希", "profession": "MEDIC", "rarity": 6 },
                "char_504_rguard": { "name": "预备干员-近战", "profession": "PIONEER", "rarity": 3 },
                "char_508_aguard": { "name": "Sharp", "profession": "WARRIOR", "rarity": 5 },
                "char_1001_amiya2": { "name": "阿米娅-WARRIOR", "profession": "WARRIOR", "rarity": 5 },
                "token_test": { "name": "测试召唤物", "profession": "TOKEN", "rarity": 0 }
              }
            }
            """);

        using var _ = ToolboxAssetCatalog.PushTestBaseDirectoriesForTests(fixture.Root);

        var operators = ToolboxAssetCatalog.GetOperators();

        Assert.Equal("凯尔希", Assert.Single(operators).Value.Name);
        Assert.DoesNotContain("char_504_rguard", operators.Keys);
        Assert.DoesNotContain("char_508_aguard", operators.Keys);
        Assert.DoesNotContain("char_1001_amiya2", operators.Keys);
        Assert.DoesNotContain("token_test", operators.Keys);
    }

    [Fact]
    public async Task InitializeAsync_ShouldNotResurrectPersistedMiniGameTaskUnavailableForCurrentClient()
    {
        var globalSeeds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LegacyConfigurationKeys.MiniGameTaskName] = "MiniGame@Official@Begin",
        };

        await using var fixture = await ToolboxTestFixture.CreateAsync(globalSeeds);
        Directory.CreateDirectory(Path.Combine(fixture.Root, "gui"));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, "gui", "StageActivityV2.json"),
            """
            {
              "Official": {
                "miniGame": [
                  { "Display": "国服小游戏", "Value": "MiniGame@Official@Begin", "Tip": "国服提示" }
                ]
              }
            }
            """);

        using var _ = ToolboxAssetCatalog.PushTestBaseDirectoriesForTests(fixture.Root);
        fixture.ConnectionState.ClientType = "YoStarEN";
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);

        await vm.InitializeAsync();

        Assert.DoesNotContain(vm.MiniGameTaskList, item => item.Value == "MiniGame@Official@Begin");
        Assert.NotEqual("MiniGame@Official@Begin", vm.MiniGameTaskName);
        Assert.Contains(vm.MiniGameTaskList, item => item.Value == vm.MiniGameTaskName);
        Assert.DoesNotContain("MiniGame@Official@Begin", vm.GetMiniGameTask(), StringComparison.Ordinal);

        await vm.StartMiniGameAsync();

        var appended = Assert.Single(fixture.Bridge.AppendedTasks);
        Assert.DoesNotContain("MiniGame@Official@Begin", appended.ParamsJson, StringComparison.Ordinal);
        Assert.Contains(vm.MiniGameTaskName, appended.ParamsJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InitializeAsync_ShouldNotResurrectPersistedExpiredMiniGameTask()
    {
        var globalSeeds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LegacyConfigurationKeys.MiniGameTaskName] = "MiniGame@Expired",
        };

        await using var fixture = await ToolboxTestFixture.CreateAsync(globalSeeds);
        Directory.CreateDirectory(Path.Combine(fixture.Root, "gui"));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, "gui", "StageActivityV2.json"),
            """
            {
              "Official": {
                "miniGame": [
                  { "Display": "过期", "Value": "MiniGame@Expired", "Activity": { "UtcStartTime": "2025/01/01 00:00:00", "UtcExpireTime": "2025/12/31 00:00:00", "TimeZone": 0 } }
                ]
              }
            }
            """);

        using var _ = ToolboxAssetCatalog.PushTestBaseDirectoriesForTests(fixture.Root);
        fixture.ConnectionState.ClientType = "Official";
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);

        await vm.InitializeAsync();

        Assert.DoesNotContain(vm.MiniGameTaskList, item => item.Value == "MiniGame@Expired");
        Assert.NotEqual("MiniGame@Expired", vm.MiniGameTaskName);
        Assert.Contains(vm.MiniGameTaskList, item => item.Value == vm.MiniGameTaskName);
        Assert.DoesNotContain("MiniGame@Expired", vm.GetMiniGameTask(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClientSwitch_ShouldResetMiniGameSelectionUnavailableForNewClient()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "gui"));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, "gui", "StageActivityV2.json"),
            """
            {
              "Official": {
                "miniGame": [
                  { "Display": "国服小游戏", "Value": "MiniGame@Official@Begin", "Tip": "国服提示" }
                ]
              }
            }
            """);

        using var _ = ToolboxAssetCatalog.PushTestBaseDirectoriesForTests(fixture.Root);
        fixture.ConnectionState.ClientType = "Official";
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        vm.MiniGameTaskName = "MiniGame@Official@Begin";
        Assert.Contains(vm.MiniGameTaskList, item => item.Value == "MiniGame@Official@Begin");

        fixture.ConnectionState.ClientType = "YoStarEN";

        Assert.DoesNotContain(vm.MiniGameTaskList, item => item.Value == "MiniGame@Official@Begin");
        Assert.NotEqual("MiniGame@Official@Begin", vm.MiniGameTaskName);
        Assert.Contains(vm.MiniGameTaskList, item => item.Value == vm.MiniGameTaskName);
        Assert.DoesNotContain("MiniGame@Official@Begin", vm.GetMiniGameTask(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgreeGachaDisclaimer_ShouldPersistUncheckedShowDisclaimerNoMore()
    {
        var globalSeeds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LegacyConfigurationKeys.GachaShowDisclaimerNoMore] = "true",
        };

        await using var fixture = await ToolboxTestFixture.CreateAsync(globalSeeds);
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();
        Assert.True(vm.GachaShowDisclaimerNoMore);

        vm.GachaShowDisclaimerNoMore = false;
        vm.AgreeGachaDisclaimer();
        await WaitForGlobalSettingAsync(fixture, LegacyConfigurationKeys.GachaShowDisclaimerNoMore, "False");

        Assert.False(vm.GachaShowDisclaimer);
        Assert.False(vm.GachaShowDisclaimerNoMore);
    }

    private static async Task WaitForGlobalSettingAsync(ToolboxTestFixture fixture, string key, string expected)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (fixture.Config.CurrentConfig.GlobalValues.TryGetValue(key, out var value)
                && string.Equals(value?.ToString(), expected, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(10);
        }

        var actual = fixture.Config.CurrentConfig.GlobalValues.TryGetValue(key, out var finalValue)
            ? finalValue?.ToString()
            : "<missing>";
        Assert.Fail($"Expected global setting `{key}` to be `{expected}`, actual `{actual}`.");
    }

    private static void AssertHeaderMatchesLocalizedTemplate(string template, string actual)
    {
        const string placeholder = "{0}";
        var index = template.IndexOf(placeholder, StringComparison.Ordinal);
        Assert.True(index >= 0, $"Header template must contain {placeholder}: {template}");

        var prefix = template[..index];
        var suffix = template[(index + placeholder.Length)..];
        var pattern = $"^{Regex.Escape(prefix)}\\d+{Regex.Escape(suffix)}$";
        Assert.Matches(pattern, actual);
    }

    private sealed class RecordingDialogService : IAppDialogService
    {
        private readonly DialogReturnSemantic _warningConfirmReturn;

        public RecordingDialogService(DialogReturnSemantic warningConfirmReturn)
        {
            _warningConfirmReturn = warningConfirmReturn;
        }

        public int WarningConfirmCallCount { get; private set; }

        public string? LastScope { get; private set; }

        public WarningConfirmDialogRequest? LastRequest { get; private set; }

        public int ErrorCallCount { get; private set; }

        public string? LastErrorScope { get; private set; }

        public ErrorDialogRequest? LastErrorRequest { get; private set; }

        public Task<DialogCompletion<AnnouncementDialogPayload>> ShowAnnouncementAsync(
            AnnouncementDialogRequest request,
            string sourceScope,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DialogCompletion<AnnouncementDialogPayload>(DialogReturnSemantic.Close, null, "recording"));

        public Task<DialogCompletion<VersionUpdateDialogPayload>> ShowVersionUpdateAsync(
            VersionUpdateDialogRequest request,
            string sourceScope,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DialogCompletion<VersionUpdateDialogPayload>(DialogReturnSemantic.Close, null, "recording"));

        public Task<DialogCompletion<ProcessPickerDialogPayload>> ShowProcessPickerAsync(
            ProcessPickerDialogRequest request,
            string sourceScope,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DialogCompletion<ProcessPickerDialogPayload>(DialogReturnSemantic.Close, null, "recording"));

        public Task<DialogCompletion<EmulatorPathDialogPayload>> ShowEmulatorPathAsync(
            EmulatorPathDialogRequest request,
            string sourceScope,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DialogCompletion<EmulatorPathDialogPayload>(DialogReturnSemantic.Close, null, "recording"));

        public Task<DialogCompletion<ErrorDialogPayload>> ShowErrorAsync(
            ErrorDialogRequest request,
            string sourceScope,
            Func<CancellationToken, Task<UiOperationResult>>? openIssueReportAsync = null,
            Func<CancellationToken, Task<UiOperationResult>>? openSettingsAsync = null,
            CancellationToken cancellationToken = default)
        {
            ErrorCallCount++;
            LastErrorScope = sourceScope;
            LastErrorRequest = request;
            return Task.FromResult(new DialogCompletion<ErrorDialogPayload>(DialogReturnSemantic.Close, null, "recording"));
        }

        public Task<DialogCompletion<AchievementListDialogPayload>> ShowAchievementListAsync(
            AchievementListDialogRequest request,
            string sourceScope,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DialogCompletion<AchievementListDialogPayload>(DialogReturnSemantic.Close, null, "recording"));

        public Task<DialogCompletion<TextDialogPayload>> ShowTextAsync(
            TextDialogRequest request,
            string sourceScope,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new DialogCompletion<TextDialogPayload>(DialogReturnSemantic.Close, null, "recording"));

        public Task<DialogCompletion<WarningConfirmDialogPayload>> ShowWarningConfirmAsync(
            WarningConfirmDialogRequest request,
            string sourceScope,
            CancellationToken cancellationToken = default)
        {
            WarningConfirmCallCount++;
            LastScope = sourceScope;
            LastRequest = request;
            return Task.FromResult(new DialogCompletion<WarningConfirmDialogPayload>(
                _warningConfirmReturn,
                _warningConfirmReturn == DialogReturnSemantic.Confirm ? new WarningConfirmDialogPayload(true) : null,
                "recording"));
        }
    }
}
