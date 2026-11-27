using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MAAUnified.App.Features.Dialogs;
using MAAUnified.App.Services;
using MAAUnified.App.ViewModels.Infrastructure;
using MAAUnified.App.ViewModels.Settings;
using MAAUnified.Application.Models;
using MAAUnified.Application.Models.TaskParams;
using MAAUnified.Application.Orchestration;
using MAAUnified.Application.Services;
using MAAUnified.Application.Services.Localization;
using MAAUnified.Application.Services.Notifications;
using MAAUnified.Application.Services.TaskParams;
using MAAUnified.Compat.Constants;
using MAAUnified.CoreBridge;
using MAAUnified.Platform;

namespace MAAUnified.App.ViewModels.TaskQueue;

public sealed class TaskQueuePageViewModel : PageViewModelBase
{
    private const string DefaultLogItemDateFormat = "HH:mm:ss";
    private const string TaskQueueRunOwner = "TaskQueue";
    private const string CopilotRunOwnerId = "Copilot";
    private const string ToolboxRunOwnerId = "Toolbox";
    private const string WebApiRunOwnerId = "WebApi";
    private const string TaskSelectedIndexConfigKey = "TaskSelectedIndex";
    private const string TaskQueueSaveKey = "TaskQueue.Queue";
    private static readonly TimeSpan LinkStartCancelStopTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan ConnectRetryTotalBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ConnectCandidateTotalBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AdbRecoveryCommandTimeout = TimeSpan.FromSeconds(8);
    private static readonly string[] WpfDefaultTaskOrder =
    [
        TaskModuleTypes.StartUp,
        TaskModuleTypes.Fight,
        TaskModuleTypes.Infrast,
        TaskModuleTypes.Recruit,
        TaskModuleTypes.Mall,
        TaskModuleTypes.Award,
        TaskModuleTypes.Roguelike,
    ];

    // Keep AllTasksCompleted notification eligibility aligned with WPF's _mainTaskTypes.
    private static readonly HashSet<string> MainTaskModules = new(StringComparer.OrdinalIgnoreCase)
    {
        TaskModuleTypes.StartUp,
        TaskModuleTypes.Fight,
        TaskModuleTypes.Recruit,
        TaskModuleTypes.Infrast,
        TaskModuleTypes.Mall,
        TaskModuleTypes.Award,
        TaskModuleTypes.Roguelike,
    };

    private int _mainTasksCompletedCount;
    private (int Current, int Max)? _mainTasksProgress;

    // WPF parity (TaskQueueViewModel.MainTasksCompletedCount): number of main task chains
    // completed during the current run; reset on every LinkStart.
    public int MainTasksCompletedCount
    {
        get => _mainTasksCompletedCount;
        private set => SetProperty(ref _mainTasksCompletedCount, value);
    }

    // WPF parity (TaskQueueViewModel.MainTasksSelectedCount): enabled main queue tasks.
    public int MainTasksSelectedCount => Tasks.Count(static task => task.IsEnabled ?? true);

    // WPF parity (RootViewModel.TaskProgress): null hides the taskbar progress bar.
    public (int Current, int Max)? MainTasksProgress
    {
        get => _mainTasksProgress;
        private set => SetProperty(ref _mainTasksProgress, value);
    }

    // WPF parity (TaskQueueViewModel.UpdateMainTasksProgress).
    public void UpdateMainTasksProgress(int? completedCount = null)
    {
        if (MainTasksSelectedCount == 0)
        {
            MainTasksProgress = null;
            return;
        }

        MainTasksCompletedCount = completedCount ?? MainTasksCompletedCount + 1;
        MainTasksProgress = MainTasksCompletedCount >= MainTasksSelectedCount
            ? null
            : (MainTasksCompletedCount, MainTasksSelectedCount);
    }

    private bool IsMainTaskChainForProgress(string? taskChain)
        => !string.IsNullOrWhiteSpace(taskChain)
            && MainTaskModules.Contains(TaskModuleTypes.Normalize(taskChain));

    private static readonly string[] AddableTaskModules =
    [
        TaskModuleTypes.StartUp,
        TaskModuleTypes.Fight,
        TaskModuleTypes.Infrast,
        TaskModuleTypes.Recruit,
        TaskModuleTypes.Mall,
        TaskModuleTypes.Award,
        TaskModuleTypes.Roguelike,
        TaskModuleTypes.SwitchTheme,
        TaskModuleTypes.OperProgress,
        TaskModuleTypes.DepotMaintain,
        TaskModuleTypes.SingleStep,
        TaskModuleTypes.UserDataUpdate,
        TaskModuleTypes.Custom,
    ];

    private static readonly IReadOnlyDictionary<string, string[]> LegacyTaskNameAliases =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            [TaskModuleTypes.StartUp] =
            [
                "StartUp",
                "Start Up",
                "WakeUp",
                "Wake Up",
                "开始唤醒",
                "開始喚醒",
            ],
            [TaskModuleTypes.Fight] =
            [
                "Fight",
                "Combat",
                "理智作战",
                "理智作戰",
                "刷理智",
                "作戦",
                "이성 사용",
            ],
            [TaskModuleTypes.Infrast] =
            [
                "Infrast",
                "Infrastructure",
                "Base",
                "基建换班",
                "基建換班",
                "基建",
            ],
            [TaskModuleTypes.Recruit] =
            [
                "Recruit",
                "Auto Recruit",
                "自动公招",
                "自動公招",
                "公开招募",
                "公開招募",
                "公開求人",
                "공개채용",
            ],
            [TaskModuleTypes.Mall] =
            [
                "Mall",
                "Credit",
                "信用收支",
                "信用收支",
                "商店",
            ],
            [TaskModuleTypes.Award] =
            [
                "Award",
                "Awards",
                "领取奖励",
                "領取獎勵",
                "奖励",
                "獎勵",
                "報酬",
                "보상",
            ],
            [TaskModuleTypes.Roguelike] =
            [
                "Roguelike",
                "IS",
                "自动肉鸽",
                "自動肉鴿",
                "肉鸽",
                "肉鴿",
                "ローグライク",
                "로그라이크",
            ],
            [TaskModuleTypes.Reclamation] =
            [
                "Reclamation",
                "生息演算",
                "生息演算",
                "생식연산",
            ],
            [TaskModuleTypes.SwitchTheme] =
            [
                "SwitchTheme",
                "Switch Theme",
                "更换主题",
                "更換主題",
                "テーマ変更",
                "테마 변경",
            ],
            [TaskModuleTypes.OperProgress] =
            [
                "OperProgress",
                "Operator Progression",
                "干员培养",
                "幹員培養",
                "オペレーター育成",
                "오퍼레이터 육성",
            ],
            [TaskModuleTypes.DepotMaintain] =
            [
                "DepotMaintain",
                "Depot Maintain",
                "库存保持",
                "庫存保持",
                "在庫維持",
                "재고 유지",
            ],
            [TaskModuleTypes.UserDataUpdate] =
            [
                "UserDataUpdate",
                "Update Doctor Data",
                "更新数据",
                "更新使用者資料",
                "ユーザーデータ更新",
                "사용자 데이터 업데이트",
            ],
            [TaskModuleTypes.SingleStep] =
            [
                "SingleStep",
                "Single Step",
                "SingleStepTask",
                "单步任务",
                "單步任務",
            ],
            [TaskModuleTypes.Custom] =
            [
                "Custom",
                "Custom Task",
                "自定义任务",
                "自訂任務",
                "カスタム",
                "커스텀",
            ],
            [TaskModuleTypes.PostAction] =
            [
                "PostAction",
                "Post Action",
                "After Completion",
                "完成后",
                "完成後",
                "後置動作",
            ],
        };

    private static readonly IReadOnlyDictionary<string, string[]> LegacyLocalizedTaskTitleKeys =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            [TaskModuleTypes.Fight] =
            [
                "RemainingSanityStage",
            ],
        };

    private const int MaxLogCards = 180;
    // WPF TaskQueueViewModel.ManualStop unlocks TaskStartCancel when a manual stop happens
    // within five seconds of LinkStart recording _taskStartTime.
    private static readonly TimeSpan TaskStartCancelUnlockWindow = TimeSpan.FromSeconds(5);
    private const int MaxTimeoutMinutes = 11451;
    // WPF dev-v2 NotificationSettings defaults (24639a0fdd): 30 min without any log output is
    // the first stall warning, later warnings follow the reminder interval (also 30 min).
    private const int DefaultStallTimeoutMinutes = 30;
    private const int DefaultReminderIntervalMinutes = 30;
    // WPF dev-v2 RuntimeSettings.RunDurationLimitMinutes default (5a55fc8ac1).
    private const int DefaultRunDurationLimitMinutes = 240;
    private const int MaxOverlayLogs = 200;
    private const string GuideSaveScope = "TaskQueue.Guide.Save";
    private const int GuideMaxStep = SettingsGuideStateMachine.StepCount;
    private static readonly TimeSpan TaskQueueAutoSaveDelay = TimeSpan.FromMilliseconds(200);
    private const string UiMallCreditFightLastTime = "_ui_mall_credit_fight_last_time";
    private const string UiMallVisitFriendsLastTime = "_ui_mall_visit_friends_last_time";
    private readonly INotificationDispatchService? _fallbackNotificationDispatch;
    private readonly SemaphoreSlim _logThumbnailSemaphore = new(1, 1);
    private readonly SemaphoreSlim _queueMutationLock = new(1, 1);
    private readonly SemaphoreSlim _runTransitionLock = new(1, 1);
    private readonly object _pendingBindingGate = new();
    private readonly object _moduleAutoSaveGate = new();
    private readonly object _taskQueueAutoSaveGate = new();
    private readonly OverlaySharedState _overlaySharedState;
    private readonly ConnectionGameSharedStateViewModel _connectionGameSharedState;
    private readonly GameDataReportService _gameDataReportService;
    private readonly Func<CancellationToken, Task>? _stopActiveSessionOperationAsync;
    private bool _isStoppingExternalSessionActivity;
    private Task _reportRequestTask = Task.CompletedTask;
    private readonly Action<LocalizationFallbackInfo>? _localizationFallbackReporter;
    private readonly IAppDialogService _dialogService;
    private readonly Action<string>? _navigateToSettingsSection;
    private readonly Func<CancellationToken, Task<bool>>? _ensureCoreReadyForExecutionAsync;
    private readonly Func<string, CancellationToken, Task>? _stopRunOwnerAsync;
    private readonly StartUpTaskModuleViewModel _fallbackStartUpModule;
    private readonly FightTaskModuleViewModel _fallbackFightModule;
    private readonly RecruitTaskModuleViewModel _fallbackRecruitModule;
    private readonly InfrastModuleViewModel _fallbackInfrastModule;
    private readonly MallModuleViewModel _fallbackMallModule;
    private readonly AwardModuleViewModel _fallbackAwardModule;
    private readonly RoguelikeModuleViewModel _fallbackRoguelikeModule;
    private readonly ReclamationModuleViewModel _fallbackReclamationModule;
    private readonly SwitchThemeModuleViewModel _fallbackSwitchThemeModule;
    private readonly OperProgressModuleViewModel _fallbackOperProgressModule;
    private readonly DepotMaintainModuleViewModel _fallbackDepotMaintainModule;
    private readonly UserDataUpdateModuleViewModel _fallbackUserDataUpdateModule;
    private readonly SingleStepModuleViewModel _fallbackSingleStepModule;
    private readonly CustomModuleViewModel _fallbackCustomModule;
    private Task _pendingBindingTask = Task.CompletedTask;
    private Task<bool>? _stopStartRequestTask;
    private CancellationTokenSource? _moduleAutoSaveCts;
    private CancellationTokenSource? _taskQueueAutoSaveCts;
    private CancellationTokenSource? _startRequestCts;
    // Reference-type snapshot behind a volatile field so the callback pump thread can
    // atomically capture the active lease at dispatch time; a nullable struct field could
    // tear when read off the UI thread.
    private volatile ActiveRunLeaseSnapshot? _activeRunLease;

    private sealed class ActiveRunLeaseSnapshot
    {
        public ActiveRunLeaseSnapshot(RunOwnershipLease lease) => Lease = lease;

        public RunOwnershipLease Lease { get; }
    }
    private CancellationTokenSource? _stallReminderCts;
    private int _stallReminderCount;
    private CancellationTokenSource? _runDurationLimitCts;
    // WPF RunningState/TaskQueueViewModel 5a55fc8ac1: 本轮时长上限来自 ｢仅本次｣（配置为 null），
    // 本轮结束后把该值写回 false，半选只生效一次。
    private bool _runDurationLimitOnce;
    private int _stopScriptLaunched;
    // Resource-broken (UnknownTask) 停止请求发射权：一条链可能连发多次 SubTaskError，
    // 只允许触发一次停止，新一轮运行开始时重置。
    private int _resourceBrokenStopRequested;
    // Durable ｢this run was started by the main queue｣ marker for terminal callback handling.
    // The session clears its run owner as soon as the state watermark flips to Connected, which
    // can happen before the queued AllTasksCompleted handler runs; WPF snapshots the owner in the
    // callback before SetIdle(true) for exactly this reason.
    private bool _taskQueueRunActive;
    // One SettingsMinuteUnit of the stall / run-duration timers. Production is one minute;
    // tests compress it so the timer behavior is observable without waiting real minutes.
    internal TimeSpan SettingsMinuteUnit { get; set; } = TimeSpan.FromMinutes(1);

    // WPF TaskQueueViewModel.Stop default wait window: 60 s before the UI is force collected.
    internal TimeSpan StopConfirmTimeout { get; set; } = TimeSpan.FromSeconds(60);
    private CancellationTokenSource? _sanityReminderCts;
    private bool _suppressTaskEnabledSync;
    private bool _suppressModuleAutoSave;
    private SessionState _currentSessionState;
    private bool _hasBlockingConfigIssues;
    private int _blockingConfigIssueCount;
    private bool _isCoreReady = true;
    private bool _isAdvancedSettingsSelected;
    private bool _isPostActionPanelSelected;
    private bool _isWaitingForStop;
    private bool _isStartRequestActive;
    private bool _isCoreQueueCleanupRequired;
    private bool _isRunButtonStopHovered;
    private SelectionBatchMode _selectionBatchMode = SelectionBatchMode.Clear;
    private bool _showBatchModeToggle;
    private bool _clearTaskStatusesWhenStopped;
    private string _dailyStageHint = string.Empty;
    private string _lastStageRefreshSlot = string.Empty;
    private int _stageActivityWebRefreshInProgress;
    private string _selectedTaskModule = TaskModuleTypes.StartUp;
    private TaskModuleOption? _selectedTaskModuleOption;
    private string _renameTargetName = string.Empty;
    private string _overlayStatusText = string.Empty;
    private OverlayTarget? _selectedOverlayTarget = new("preview", "Preview + Logs", true);
    private bool _overlayVisible;
    private OverlayRuntimeMode _overlayMode = OverlayRuntimeMode.Hidden;
    private string _currentRunId = "-";
    private DateTime? _runStartTime;

    // 每个队列任务的开始时间戳（Stopwatch），完成时在日志里追加用时（WPF 8a347797a9）。
    private readonly Dictionary<int, long> _taskChainStartedAt = [];
    private string _lastPostActionRunId = string.Empty;
    private string _selectedTaskValidationSummary = string.Empty;
    private bool _selectedTaskHasBlockingValidationIssues;
    private int _selectedTaskValidationIssueCount;
    private string _coreInitializationMessage = string.Empty;
    private string _noTaskSelectedHint = "Select a task from the left list to edit its settings.";
    private TaskQueueLogEntryViewModel _downloadLogEntry = new(string.Empty, string.Empty, "INFO");
    private TaskRuntimeStatusSnapshot? _lastRuntimeStatus;
    private TaskQueueItemViewModel? _selectedTask;
    private bool _roguelikeInCombat;
    private volatile bool _roguelikeDelayStopWaiting;
    private volatile bool _roguelikeDelayStopForceRequested;
    private DateTimeOffset? _runStartedAt;
    private DateTimeOffset? _fightSanityReportTime;
    private int? _fightSanityCurrent;
    private int? _fightSanityMax;
    private int? _fightSanityCost;
    private int? _fightSeries;
    private int? _fightTimesFinished;
    private int _medicineUsedTimes;
    private int _expiringMedicineUsedTimes;
    private int _stoneUsedTimes;
    private string _logTimestampFormat = DefaultLogItemDateFormat;
    private bool _useSystemNotifications = true;
    private bool _useCardLog = true;
    // WPF cda1c3b07f: failed main-queue tasks of the current run. Keyed by Core task id so a
    // repeated TaskChainError for the same chain is recorded once; the value is the display name
    // snapshot (with the multi-chain suffix) taken at failure time. Cleared on the next run start,
    // never on completion: the names are still needed while the post actions run.
    private readonly object _failedTasksGate = new();
    private readonly Dictionary<int, string> _failedTasks = [];
    private readonly List<int> _failedTaskOrder = [];
    private bool _selectedTaskSettingsHostResetPending;
    private bool _isSelectedTaskBindingPending;
    private TaskQueueTaskPanelViewModel? _selectedTaskPanel;
    private readonly IUiLanguageCoordinator _uiLanguageCoordinator;

    private bool _isGuideSuspendedForTaskEditing;
    private readonly SettingsGuideStateMachine _guideState;


    public int GuideStepIndex => _guideState.CurrentStep;

    public int GuideStepCount => GuideMaxStep;

    public bool IsGuideVisible => _guideState.IsVisible && !_isGuideSuspendedForTaskEditing;

    public bool IsTaskQueueContentVisible => !IsGuideVisible;

    public bool CanResumeGuide => _isGuideSuspendedForTaskEditing && _guideState.IsVisible;

    public bool IsGuideNextVisible => IsGuideVisible && GuideStepIndex < GuideMaxStep - 1;

    public bool IsGuideDoneVisible => IsGuideVisible && GuideStepIndex >= GuideMaxStep - 1;

    public bool CanGoToPreviousGuideStep => GuideStepIndex > 0;

    public string GuideStepProgressText => $"{Math.Clamp(GuideStepIndex, 0, GuideMaxStep - 1) + 1} / {GuideMaxStep}";

    /// <summary>
    /// Gets a value indicating whether the user agreement is confirmed. The gate is persisted
    /// separately from the step index so replaying the guide never loses the confirmation.
    /// </summary>
    public bool IsGuideAgreementConfirmed => _guideState.AgreementConfirmed;

    public bool IsGuideAgreementUnconfirmed => !_guideState.AgreementConfirmed;

    public bool IsGuideAgreementStep => IsGuideVisible && _guideState.IsAgreementStep;

    public bool IsGuideTaskDemoStep => IsGuideVisible && _guideState.IsTaskDemoStep;

    public bool CanConfirmGuideAgreement =>
        IsGuideVisible && _guideState.IsAgreementStep && !_guideState.AgreementConfirmed;

    /// <summary>Gets a value indicating whether the task demo needs the agreement confirmed first.</summary>
    public bool IsGuideAgreementRequiredForDemo =>
        IsGuideVisible && _guideState.IsTaskDemoStep && !_guideState.AgreementConfirmed;

    /// <summary>
    /// Gets the red-dot state for the unconfirmed agreement. The dot reuses the shared
    /// <c>app-badge</c> shell and is cleared as soon as <see cref="ConfirmGuideAgreementAsync"/> succeeds.
    /// </summary>
    public bool GuideAgreementBadgeVisible => IsGuideVisible && _guideState.AgreementBadgeVisible;

    public bool IsGuideAgreementTipVisible =>
        IsGuideVisible && _guideState.IsAgreementStep && !_guideState.AgreementConfirmed;

    /// <summary>
    /// Gets the localized reason the current step cannot advance, or <see langword="null"/>.
    /// The agreement step deliberately keeps <see cref="IsGuideNextEnabled"/> true; only the
    /// task-demo step is hard-gated by the agreement and its own completeness.
    /// </summary>
    public string? GuideNextGateTip
    {
        get
        {
            if (!IsGuideVisible)
            {
                return null;
            }

            if (_guideState.IsAgreementStep && !_guideState.AgreementConfirmed)
            {
                return RootTexts.GetOrDefault(
                    "TaskQueue.Guide.Agreement.Tip",
                    "The user agreement is not confirmed yet. You can continue, but the task demo requires confirmation.");
            }

            if (_guideState.IsTaskDemoStep)
            {
                if (!_guideState.AgreementConfirmed)
                {
                    return RootTexts.GetOrDefault(
                        "TaskQueue.Guide.Agreement.RequiredForDemo",
                        "Confirm the user agreement in the user guide step before completing the task demo.");
                }

                if (_guideState.NextDemoAction is { } next)
                {
                    return string.Format(
                        CultureInfo.CurrentCulture,
                        RootTexts.GetOrDefault("TaskQueue.Guide.Demo.Next", "Next: {0}"),
                        next.Label);
                }
            }

            return null;
        }
    }

    public bool GuideNextGateTipVisible => !string.IsNullOrWhiteSpace(GuideNextGateTip);

    /// <summary>
    /// Gets a value indicating whether the Next button is enabled. The agreement step is never
    /// disabled; the task-demo gate is the interlock that requires confirmation.
    /// </summary>
    public bool IsGuideNextEnabled => IsGuideVisible && !_guideState.IsLastStep && _guideState.CanGoToNext;

    public bool IsGuideSkipVisible => IsGuideVisible;

    public IReadOnlyList<SettingsGuideDemoStep> GuideDemoSteps => _guideState.DemoSteps;

    public string GuideDemoProgressText => string.Format(
        CultureInfo.CurrentCulture,
        RootTexts.GetOrDefault("TaskQueue.Guide.Demo.Progress", "{0} / {1} completed"),
        _guideState.CompletedDemoActionCount,
        _guideState.DemoSteps.Count);

    public bool IsGuideDemoComplete => _guideState.AllDemoActionsComplete;

    public bool IsGuideDemoLocked => !_guideState.AgreementConfirmed;

    public bool IsGuideStep0Visible => GuideStepIndex == 0;

    public bool IsGuideStep1Visible => GuideStepIndex == 1;

    public bool IsGuideStep2Visible => GuideStepIndex == 2;

    public bool IsGuideStep3Visible => GuideStepIndex == 3;

    public bool IsGuideStep4Visible => GuideStepIndex == 4;

    public bool IsGuideStep5Visible => GuideStepIndex == 5;

    public bool IsGuideStep6Visible => GuideStepIndex == 6;

    public bool IsGuideStep0Current => GuideStepIndex == 0;

    public bool IsGuideStep1Current => GuideStepIndex == 1;

    public bool IsGuideStep2Current => GuideStepIndex == 2;

    public bool IsGuideStep3Current => GuideStepIndex == 3;

    public bool IsGuideStep4Current => GuideStepIndex == 4;

    public bool IsGuideStep5Current => GuideStepIndex == 5;

    public bool IsGuideStep6Current => GuideStepIndex == 6;

    public TaskQueuePageViewModel(
        MAAUnifiedRuntime runtime,
        ConnectionGameSharedStateViewModel connectionGameSharedState,
        Action<LocalizationFallbackInfo>? localizationFallbackReporter = null,
        IAppDialogService? dialogService = null,
        Action<string>? navigateToSettingsSection = null,
        Func<CancellationToken, Task<bool>>? ensureCoreReadyForExecutionAsync = null,
        Func<string, CancellationToken, Task>? stopRunOwnerAsync = null,
        GameDataReportService? gameDataReportService = null,
        Func<CancellationToken, Task>? stopActiveSessionOperationAsync = null)
        : base(runtime)
    {
        _gameDataReportService = gameDataReportService ?? new GameDataReportService();
        _stopActiveSessionOperationAsync = stopActiveSessionOperationAsync;
        _connectionGameSharedState = connectionGameSharedState;
        _localizationFallbackReporter = localizationFallbackReporter;
        _dialogService = dialogService ?? NoOpAppDialogService.Instance;
        _navigateToSettingsSection = navigateToSettingsSection;
        _ensureCoreReadyForExecutionAsync = ensureCoreReadyForExecutionAsync;
        _stopRunOwnerAsync = stopRunOwnerAsync;
        _uiLanguageCoordinator = runtime.UiLanguageCoordinator;
        _uiLanguageCoordinator.LanguageChanged += OnUnifiedLanguageChanged;
        _fallbackNotificationDispatch = runtime.NotificationDispatchService is null
            ? new NotificationDispatchService(
                runtime.ConfigurationService,
                runtime.PlatformCapabilityService,
                runtime.NotificationProviderFeatureService,
                new NotificationLogHistory(),
                new ExternalNotificationTrigger(),
                HandleExternalNotificationFailureAsync,
                HandleSystemNotificationFailureAsync)
            : null;
        TaskModules = new ObservableCollection<TaskModuleOption>();
        Tasks = new ObservableCollection<TaskQueueItemViewModel>();
        TaskPanels = new ObservableCollection<TaskQueueTaskPanelViewModel>();
        LogCards = new ObservableCollection<TaskQueueLogCardViewModel>();
        OverlayLogs = new ObservableCollection<TaskQueueLogEntryViewModel>();
        OverlayTargets = new ObservableCollection<OverlayTarget>();
        _overlaySharedState = OverlaySharedStateRegistry.Get(runtime);
        _overlayVisible = _overlaySharedState.Visible;
        _overlayMode = _overlaySharedState.Mode;

        Texts = new LocalizedTextMap
        {
            Language = ResolveLanguage(),
        };
        RootTexts = new RootLocalizationTextMap("Root.Localization.TaskQueue")
        {
            Language = ResolveLanguage(),
        };
        RootTexts.FallbackReported += info => _localizationFallbackReporter?.Invoke(info);
        _guideState = CreateGuideState(runtime.ConfigurationService.CurrentConfig);
        _logTimestampFormat = ResolveLogTimestampFormat();
        _dailyStageHint = Texts.GetOrDefault("TaskQueue.DailyStageHintDefault", "Daily stage hints will be shown after resources are loaded.");
        _noTaskSelectedHint = RootTexts.GetOrDefault(
            "TaskQueue.SelectionHint",
            "Select a task from the left list to edit its settings.");
        _overlayStatusText = string.IsNullOrWhiteSpace(_overlaySharedState.StatusMessage)
            ? Texts.GetOrDefault("TaskQueue.OverlayDisconnected", "Overlay disconnected")
            : _overlaySharedState.StatusMessage;
        _fallbackStartUpModule = new StartUpTaskModuleViewModel(
            runtime,
            Texts,
            _connectionGameSharedState,
            RunAccountSwitchManualAsync);
        _fallbackFightModule = new FightTaskModuleViewModel(runtime, Texts, ConfirmAllowUseStoneSaveAsync);
        _fallbackRecruitModule = new RecruitTaskModuleViewModel(runtime, Texts);
        _fallbackInfrastModule = new InfrastModuleViewModel(runtime, Texts);
        _fallbackMallModule = new MallModuleViewModel(runtime, Texts);
        _fallbackAwardModule = new AwardModuleViewModel(runtime, Texts);
        _fallbackRoguelikeModule = new RoguelikeModuleViewModel(runtime, Texts);
        _fallbackReclamationModule = new ReclamationModuleViewModel(runtime, Texts);
        _fallbackSwitchThemeModule = new SwitchThemeModuleViewModel(runtime, Texts);
        _fallbackOperProgressModule = new OperProgressModuleViewModel(runtime, Texts);
        _fallbackDepotMaintainModule = new DepotMaintainModuleViewModel(runtime, Texts);
        _fallbackUserDataUpdateModule = new UserDataUpdateModuleViewModel(runtime, Texts);
        _fallbackSingleStepModule = new SingleStepModuleViewModel(runtime, Texts);
        _fallbackCustomModule = new CustomModuleViewModel(runtime, Texts);
        PostActionModule = new PostActionModuleViewModel(runtime, Texts, _connectionGameSharedState);
        ApplySettingsModeToTaskModules();
        _fallbackStartUpModule.PropertyChanged += OnTypedModulePropertyChanged;
        _fallbackFightModule.PropertyChanged += OnTypedModulePropertyChanged;
        _fallbackRecruitModule.PropertyChanged += OnTypedModulePropertyChanged;
        _fallbackRoguelikeModule.PropertyChanged += OnTypedModulePropertyChanged;
        _fallbackReclamationModule.PropertyChanged += OnTypedModulePropertyChanged;
        _fallbackCustomModule.PropertyChanged += OnTypedModulePropertyChanged;
        PostActionModule.PropertyChanged += OnPostActionModulePropertyChanged;

        RebuildTaskModuleOptions();
        SelectedTaskModuleOption = TaskModules.FirstOrDefault();
        UpdatePostActionSummary();
        RefreshSelectionBatchModeFromConfig();

        runtime.LogService.LogReceived += log => Dispatcher.UIThread.Post(() => UpdateDownloadLog(log.Timestamp, log.Level, log.Message));

        runtime.SessionService.CallbackReceived += callback => _ = HandleCallbackAsync(callback);
        runtime.SessionService.SessionStateChanged += OnSessionStateChanged;
        runtime.ConfigurationService.ConfigChanged += _ =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                RefreshGuideStepFromConfig();
                ApplyGuiSettingsFromConfig();
                RefreshConfigValidationState(runtime.ConfigurationService.CurrentValidationIssues);
            });
        };
        _connectionGameSharedState.PropertyChanged += OnConnectionGameSharedStateChanged;
        _currentSessionState = runtime.SessionService.CurrentState;
        _overlaySharedState.PropertyChanged += OnOverlaySharedStateChanged;
        SyncOverlayPresentationFromSharedState();
    }

    public ObservableCollection<TaskModuleOption> TaskModules { get; }

    public ObservableCollection<TaskQueueItemViewModel> Tasks { get; }

    public ObservableCollection<TaskQueueTaskPanelViewModel> TaskPanels { get; }

    public ObservableCollection<TaskQueueLogCardViewModel> LogCards { get; }

    /// <summary>
    /// WPF parity (GUI.UseCardLog): card-style log rendering vs. plain rows.
    /// </summary>
    public bool UseCardLog
    {
        get => _useCardLog;
        private set => SetProperty(ref _useCardLog, value);
    }

    public ObservableCollection<TaskQueueLogEntryViewModel> OverlayLogs { get; }

    public TaskQueueLogEntryViewModel DownloadLogEntry
    {
        get => _downloadLogEntry;
        private set
        {
            if (SetProperty(ref _downloadLogEntry, value))
            {
                OnPropertyChanged(nameof(HasDownloadLog));
            }
        }
    }

    public bool HasDownloadLog => !string.IsNullOrWhiteSpace(DownloadLogEntry.Content);

    public ObservableCollection<OverlayTarget> OverlayTargets { get; }

    public LocalizedTextMap Texts { get; }

    public RootLocalizationTextMap RootTexts { get; }

    public StartUpTaskModuleViewModel StartUpModule => ResolveModuleForProjection<StartUpTaskModuleViewModel>() ?? _fallbackStartUpModule;

    public FightTaskModuleViewModel FightModule => ResolveModuleForProjection<FightTaskModuleViewModel>() ?? _fallbackFightModule;

    public RecruitTaskModuleViewModel RecruitModule => ResolveModuleForProjection<RecruitTaskModuleViewModel>() ?? _fallbackRecruitModule;

    public InfrastModuleViewModel InfrastModule => ResolveModuleForProjection<InfrastModuleViewModel>() ?? _fallbackInfrastModule;

    public MallModuleViewModel MallModule => ResolveModuleForProjection<MallModuleViewModel>() ?? _fallbackMallModule;

    public AwardModuleViewModel AwardModule => ResolveModuleForProjection<AwardModuleViewModel>() ?? _fallbackAwardModule;

    public RoguelikeModuleViewModel RoguelikeModule => ResolveModuleForProjection<RoguelikeModuleViewModel>() ?? _fallbackRoguelikeModule;

    public ReclamationModuleViewModel ReclamationModule => ResolveModuleForProjection<ReclamationModuleViewModel>() ?? _fallbackReclamationModule;

    public SwitchThemeModuleViewModel SwitchThemeModule => ResolveModuleForProjection<SwitchThemeModuleViewModel>() ?? _fallbackSwitchThemeModule;

    public OperProgressModuleViewModel OperProgressModule => ResolveModuleForProjection<OperProgressModuleViewModel>() ?? _fallbackOperProgressModule;

    public DepotMaintainModuleViewModel DepotMaintainModule => ResolveModuleForProjection<DepotMaintainModuleViewModel>() ?? _fallbackDepotMaintainModule;

    public UserDataUpdateModuleViewModel UserDataUpdateModule => ResolveModuleForProjection<UserDataUpdateModuleViewModel>() ?? _fallbackUserDataUpdateModule;

    public SingleStepModuleViewModel SingleStepModule => ResolveModuleForProjection<SingleStepModuleViewModel>() ?? _fallbackSingleStepModule;

    public CustomModuleViewModel CustomModule => ResolveModuleForProjection<CustomModuleViewModel>() ?? _fallbackCustomModule;

    public PostActionModuleViewModel PostActionModule { get; }

    /// <summary>
    /// Gets the single notification routing entry point. WPF f9c14e0be1 (NotificationService):
    /// producers publish events here; transports (system toast, external channels) only deliver
    /// the already selected payload.
    /// </summary>
    private INotificationDispatchService NotificationDispatch =>
        Runtime.NotificationDispatchService ?? _fallbackNotificationDispatch!;

    private NotificationFailureFeedbackService NotificationFailureFeedback =>
        Runtime.NotificationFailureFeedbackService;

    public TaskRuntimeStatusSnapshot? LastRuntimeStatus
    {
        get => _lastRuntimeStatus;
        private set => SetProperty(ref _lastRuntimeStatus, value);
    }

    public string SelectedTaskValidationSummary
    {
        get => _selectedTaskValidationSummary;
        private set
        {
            if (SetProperty(ref _selectedTaskValidationSummary, value))
            {
                OnPropertyChanged(nameof(HasSelectedTaskValidationSummary));
            }
        }
    }

    public bool SelectedTaskHasBlockingValidationIssues
    {
        get => _selectedTaskHasBlockingValidationIssues;
        private set => SetProperty(ref _selectedTaskHasBlockingValidationIssues, value);
    }

    public int SelectedTaskValidationIssueCount
    {
        get => _selectedTaskValidationIssueCount;
        private set
        {
            if (SetProperty(ref _selectedTaskValidationIssueCount, value))
            {
                OnPropertyChanged(nameof(SelectedTaskHasValidationIssues));
            }
        }
    }

    public bool HasSelectedTaskValidationSummary => !string.IsNullOrWhiteSpace(SelectedTaskValidationSummary);

    public bool SelectedTaskHasValidationIssues => SelectedTaskValidationIssueCount > 0;

    public string CoreInitializationMessage
    {
        get => _coreInitializationMessage;
        private set
        {
            if (SetProperty(ref _coreInitializationMessage, value))
            {
                OnPropertyChanged(nameof(HasCoreInitializationMessage));
            }
        }
    }

    public bool HasCoreInitializationMessage => !string.IsNullOrWhiteSpace(CoreInitializationMessage);

    public string NoTaskSelectedHint
    {
        get => _noTaskSelectedHint;
        private set => SetProperty(ref _noTaskSelectedHint, value);
    }

    public bool IsNoTaskSelected => SelectedTask is null;

    public bool IsStartUpTaskSelected => IsSelectedTaskType(TaskModuleTypes.StartUp);

    public bool IsFightTaskSelected => IsSelectedTaskType(TaskModuleTypes.Fight);

    public bool IsRecruitTaskSelected => IsSelectedTaskType(TaskModuleTypes.Recruit);

    public bool IsInfrastTaskSelected => IsSelectedTaskType(TaskModuleTypes.Infrast);

    public bool IsMallTaskSelected => IsSelectedTaskType(TaskModuleTypes.Mall);

    public bool IsAwardTaskSelected => IsSelectedTaskType(TaskModuleTypes.Award);

    public bool IsRoguelikeTaskSelected => IsSelectedTaskType(TaskModuleTypes.Roguelike);

    public bool IsReclamationTaskSelected => IsSelectedTaskType(TaskModuleTypes.Reclamation);

    public bool IsSwitchThemeTaskSelected => IsSelectedTaskType(TaskModuleTypes.SwitchTheme);

    public bool IsOperProgressTaskSelected => IsSelectedTaskType(TaskModuleTypes.OperProgress);

    public bool IsDepotMaintainTaskSelected => IsSelectedTaskType(TaskModuleTypes.DepotMaintain);

    public bool IsUserDataUpdateTaskSelected => IsSelectedTaskType(TaskModuleTypes.UserDataUpdate);

    public bool IsSingleStepTaskSelected => IsSelectedTaskType(TaskModuleTypes.SingleStep);

    public bool IsCustomTaskSelected => IsSelectedTaskType(TaskModuleTypes.Custom);

    public bool IsPostActionTaskSelected => IsSelectedTaskType(TaskModuleTypes.PostAction);

    public TaskQueueItemViewModel? SelectedTask
    {
        get => _selectedTask;
        set
        {
            if (!SetProperty(ref _selectedTask, value))
            {
                return;
            }

            SelectedTaskModule = value is null
                ? TaskModuleTypes.StartUp
                : TaskModuleTypes.Normalize(value.Type);
            RenameTargetName = value?.Name ?? string.Empty;
            if (value is not null)
            {
                IsPostActionPanelSelected = false;
            }
            RememberSelectedTaskIndex();
            UpdateSelectedTaskPanel();
            RaiseSelectedTaskProjectionChanged();
            ResetSettingsModeForSelectedTask();
        }
    }

    public TaskQueueTaskPanelViewModel? SelectedTaskPanel
    {
        get => _selectedTaskPanel;
        private set
        {
            if (SetProperty(ref _selectedTaskPanel, value))
            {
                OnPropertyChanged(nameof(SelectedTaskSettingsViewModel));
                ProjectSelectedTaskValidationSummary();
                RaiseModuleProjectionPropertiesChanged();
            }
        }
    }

    public string SelectedTaskModule
    {
        get => _selectedTaskModule;
        set
        {
            var normalized = TaskModuleTypes.Normalize(value);
            if (!SetProperty(ref _selectedTaskModule, normalized))
            {
                return;
            }

            var matched = TaskModules.FirstOrDefault(
                option => string.Equals(option.Type, normalized, StringComparison.OrdinalIgnoreCase));
            if (matched is not null && !Equals(_selectedTaskModuleOption, matched))
            {
                _selectedTaskModuleOption = matched;
                OnPropertyChanged(nameof(SelectedTaskModuleOption));
            }
        }
    }

    public TaskModuleOption? SelectedTaskModuleOption
    {
        get => _selectedTaskModuleOption;
        set
        {
            if (!SetProperty(ref _selectedTaskModuleOption, value))
            {
                return;
            }

            if (value is not null)
            {
                SelectedTaskModule = value.Type;
            }
        }
    }

    public string RenameTargetName
    {
        get => _renameTargetName;
        set => SetProperty(ref _renameTargetName, value);
    }

    public bool IsPostActionPanelSelected
    {
        get => _isPostActionPanelSelected;
        private set
        {
            if (!SetProperty(ref _isPostActionPanelSelected, value))
            {
                return;
            }

            if (value)
            {
                SetAdvancedSettingsSelected(false);
            }

            UpdateSelectedTaskPanel();
            RaiseSelectedTaskProjectionChanged();
        }
    }

    public SessionState CurrentSessionState
    {
        get => _currentSessionState;
        private set
        {
            if (SetProperty(ref _currentSessionState, value))
            {
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(CanEdit));
                OnPropertyChanged(nameof(CanEditSelectedTaskSettings));
                OnPropertyChanged(nameof(RunButtonText));
                OnPropertyChanged(nameof(RunButtonToolTip));
                OnPropertyChanged(nameof(IsRunOwnedByAnotherFeature));
                OnPropertyChanged(nameof(IsOwnRunActive));
                OnPropertyChanged(nameof(CanToggleRun));
                OnPropertyChanged(nameof(CanWaitAndStop));
            }
        }
    }

    public bool IsRunning => _isStartRequestActive || _isCoreQueueCleanupRequired || CurrentSessionState is SessionState.Running or SessionState.Stopping;

    public bool CanEdit =>
        !_isStartRequestActive
        && !_isCoreQueueCleanupRequired
        && CurrentSessionState is not (SessionState.Connecting or SessionState.Running or SessionState.Stopping)
        && !_connectionGameSharedState.IsSessionOperationActive;

    public bool IsSelectedTaskBindingPending
    {
        get => _isSelectedTaskBindingPending;
        private set => SetProperty(ref _isSelectedTaskBindingPending, value);
    }

    public bool CanEditSelectedTaskSettings => CanEdit;

    public string RunButtonText
    {
        get
        {
            if (IsExternalSessionActivityActive)
            {
                return RootTexts.GetOrDefault("TaskQueue.Root.Stop", "Stop");
            }

            if (IsOwnRunActive)
            {
                return _isRunButtonStopHovered
                    || _isStartRequestActive
                    || IsWaitingForStop
                    || CurrentSessionState == SessionState.Stopping
                    ? RootTexts.GetOrDefault("TaskQueue.Root.Stop", "Stop")
                    : RootTexts.GetOrDefault("Toolbox.Action.Running", "Running...");
            }

            return RootTexts.GetOrDefault("TaskQueue.Root.LinkStart", "Link Start!");
        }
    }

    /// <summary>
    /// Gets 停止按钮的提示：标出当前运行的所属功能，避免在别的页面停止时不知道停的是谁。
    /// </summary>
    public string? RunButtonToolTip
    {
        get
        {
            if (!IsOwnRunActive && !IsExternalSessionActivityActive)
            {
                return null;
            }

            var owner = Runtime.SessionService.CurrentRunOwner;
            if (string.IsNullOrWhiteSpace(owner))
            {
                return null;
            }

            var ownerName = ResolveRunOwnerBlockedDialogOwnerName(
                RootTexts,
                owner,
                Runtime.SessionService.CurrentRunOwnerDisplayName);
            return ownerName is null
                ? null
                : string.Format(
                    GetRootText("Common.Stop.CurrentTaskFormat", "Stop the running {0}"),
                    ownerName);
        }
    }

    public bool IsOwnRunActive => _isStartRequestActive
        || _isCoreQueueCleanupRequired
        || (CurrentSessionState is SessionState.Running or SessionState.Stopping
            && !IsRunOwnedByAnotherFeature);

    public bool IsExternalSessionActivityActive =>
        !_isStartRequestActive
        && (_connectionGameSharedState.IsSessionOperationActive || IsRunOwnedByAnotherFeature);

    public bool IsRunOwnedByAnotherFeature
    {
        get
        {
            if (CurrentSessionState is not (SessionState.Running or SessionState.Stopping))
            {
                return false;
            }

            var currentOwner = Runtime.SessionService.CurrentRunOwner;
            return !string.IsNullOrWhiteSpace(currentOwner)
                && !Runtime.SessionService.IsRunOwner(TaskQueueRunOwner);
        }
    }

    private string BuildSessionActivityBlockedMessage(string action)
    {
        var timerActive = _connectionGameSharedState.IsTimerSessionOperationActive;
        var key = $"TaskQueue.Error.SessionActivity.{(timerActive ? "Timer" : "Other")}.{action}";
        var fallback = action switch
        {
            "RunOnce" => timerActive
                ? "A timed task is active. Wait for it to finish before running a single task."
                : "Another session operation is active. Stop or wait for it before running a single task.",
            "AccountSwitch" => timerActive
                ? "A timed task is active. Wait for it to finish before switching accounts."
                : "Another session operation is active. Stop or wait for it before switching accounts.",
            _ => timerActive
                ? "A timed task is active. Wait for it to finish before starting tasks."
                : "Another session operation is active. Stop or wait for it before starting tasks.",
        };
        return Texts.GetOrDefault(key, fallback);
    }

    public bool HasBlockingConfigIssues
    {
        get => _hasBlockingConfigIssues;
        private set
        {
            if (SetProperty(ref _hasBlockingConfigIssues, value))
            {
                OnPropertyChanged(nameof(CanToggleRun));
            }
        }
    }

    public int BlockingConfigIssueCount
    {
        get => _blockingConfigIssueCount;
        private set => SetProperty(ref _blockingConfigIssueCount, value);
    }

    public bool IsCoreReady
    {
        get => _isCoreReady;
        private set
        {
            if (SetProperty(ref _isCoreReady, value))
            {
                OnPropertyChanged(nameof(CanToggleRun));
            }
        }
    }

    public bool RoguelikeInCombatAndShowWait =>
        CurrentSessionState == SessionState.Running
        && IsOwnRunActive
        && ShouldDelayStopUntilRoguelikeCombatComplete();

    public bool ShowWaitAndStopButton => RoguelikeInCombatAndShowWait && !IsWaitingForStop;

    public bool IsRunButtonVisible => !ShowWaitAndStopButton;

    public bool CanToggleRun =>
        CurrentSessionState != SessionState.Stopping
        && !_isStoppingExternalSessionActivity
        && (!IsWaitingForStop || (CurrentSessionState == SessionState.Running && IsOwnRunActive));

    public bool CanWaitAndStop =>
        !IsWaitingForStop
        && CurrentSessionState == SessionState.Running;

    private void SetStartRequestActive(bool value)
    {
        if (_isStartRequestActive == value)
        {
            return;
        }

        _isStartRequestActive = value;
        OnPropertyChanged(nameof(IsStartRequestActive));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanEditSelectedTaskSettings));
        OnPropertyChanged(nameof(RunButtonText));
        OnPropertyChanged(nameof(IsRunOwnedByAnotherFeature));
        OnPropertyChanged(nameof(IsOwnRunActive));
        OnPropertyChanged(nameof(CanToggleRun));
    }

    private void SetCoreQueueCleanupRequired(bool value)
    {
        if (_isCoreQueueCleanupRequired == value)
        {
            return;
        }

        _isCoreQueueCleanupRequired = value;
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanEditSelectedTaskSettings));
        OnPropertyChanged(nameof(RunButtonText));
        OnPropertyChanged(nameof(IsRunOwnedByAnotherFeature));
        OnPropertyChanged(nameof(IsOwnRunActive));
        OnPropertyChanged(nameof(CanToggleRun));
    }

    public bool IsStartRequestActive => _isStartRequestActive;

    public void SetRunButtonHover(bool hovering)
    {
        if (hovering)
        {
            if (!IsOwnRunActive || _isRunButtonStopHovered)
            {
                return;
            }

            _isRunButtonStopHovered = true;
        }
        else
        {
            if (!_isRunButtonStopHovered)
            {
                return;
            }

            _isRunButtonStopHovered = false;
        }

        OnPropertyChanged(nameof(RunButtonText));
    }

    public bool IsWaitingForStop
    {
        get => _isWaitingForStop;
        private set
        {
            if (SetProperty(ref _isWaitingForStop, value))
            {
                OnPropertyChanged(nameof(CanToggleRun));
                OnPropertyChanged(nameof(CanWaitAndStop));
                OnPropertyChanged(nameof(WaitAndStopButtonText));
            }
        }
    }

    public string WaitAndStopButtonText => IsWaitingForStop
        ? RootTexts.GetOrDefault("TaskQueue.Root.Waiting", "Waiting...")
        : RootTexts.GetOrDefault("TaskQueue.Root.WaitAndStop", "Wait & Stop");

    public SelectionBatchMode SelectionBatchMode
    {
        get => _selectionBatchMode;
        private set
        {
            if (SetProperty(ref _selectionBatchMode, value))
            {
                OnPropertyChanged(nameof(BatchActionText));
                OnPropertyChanged(nameof(BatchToggleMenuText));
            }
        }
    }

    public bool ShowBatchModeToggle
    {
        get => _showBatchModeToggle;
        private set
        {
            if (SetProperty(ref _showBatchModeToggle, value))
            {
                OnPropertyChanged(nameof(BatchToggleMenuText));
            }
        }
    }

    public string BatchActionText => SelectionBatchMode == SelectionBatchMode.Inverse
        ? RootTexts.GetOrDefault("TaskQueue.Root.Inverse", "Inverse")
        : RootTexts.GetOrDefault("TaskQueue.Root.Clear", "Clear");

    public string BatchToggleMenuText
    {
        get
        {
            var targetText = SelectionBatchMode == SelectionBatchMode.Inverse
                ? RootTexts.GetOrDefault("TaskQueue.Root.Clear", "Clear")
                : RootTexts.GetOrDefault("TaskQueue.Root.Inverse", "Inverse");
            return string.Format(
                RootTexts.GetOrDefault("TaskQueue.Root.SwitchBatchMode", "Switch to {0}"),
                targetText);
        }
    }

    public string TaskListTitleText => RootTexts.GetOrDefault("TaskQueue.Root.TaskListTitle", "Task list");

    public string TaskConfigTitleText
    {
        get
        {
            var baseTitle = RootTexts.GetOrDefault("TaskQueue.Root.TaskConfigTitle", "Task config");
            var detailTitle = IsPostActionPanelSelected || IsPostActionTaskSelected
                ? PostActionActionTitle
                : SelectedTask?.DisplayName;

            return string.IsNullOrWhiteSpace(detailTitle)
                ? baseTitle
                : $"{baseTitle} - {detailTitle}";
        }
    }

    public string LogsTitleText => RootTexts.GetOrDefault("TaskQueue.Root.LogsTitle", "Logs");

    public string OverlayButtonText => RootTexts.GetOrDefault("TaskQueue.Root.OverlayButton", "Overlay");

    public string TaskMenuMoveUpText => RootTexts.GetOrDefault("TaskQueue.Root.MoveUp", "Move up");

    public string TaskMenuMoveDownText => RootTexts.GetOrDefault("TaskQueue.Root.MoveDown", "Move down");

    public string TaskMenuRenameText => RootTexts.GetOrDefault("TaskQueue.Root.Rename", "Rename");

    public string TaskMenuRunOnceText => RootTexts.GetOrDefault("TaskQueue.Root.RunTaskOnce", "Run once");

    public string TaskMenuDeleteText => RootTexts.GetOrDefault("TaskQueue.Root.Delete", "Delete");

    public string TaskMenuIconText => RootTexts.GetOrDefault("TaskQueue.Root.TaskMenuIcon", "⚙");

    public string AddTaskButtonText => RootTexts.GetOrDefault("TaskQueue.Root.AddTaskIcon", "+");

    public string SelectAllButtonText => RootTexts.GetOrDefault("TaskQueue.Root.SelectAll", "Select all");

    public string GeneralSettingsButtonText => RootTexts.GetOrDefault("TaskQueue.Root.GeneralSettings", "General settings");

    public string AdvancedSettingsButtonText => RootTexts.GetOrDefault("TaskQueue.Root.AdvancedSettings", "Advanced settings");

    public string DailyStageLabelText => RootTexts.GetOrDefault("TaskQueue.Root.DailyStageLabel", "Daily stage");

    public string DailyStageTooltipText => RootTexts.GetOrDefault("TaskQueue.Root.DailyStageTooltip", "Daily stage tooltip");

    public string AddTaskMenuStartUpText => ResolveModuleDisplayName(TaskModuleTypes.StartUp);

    public string AddTaskMenuFightText => ResolveModuleDisplayName(TaskModuleTypes.Fight);

    public string AddTaskMenuInfrastText => ResolveModuleDisplayName(TaskModuleTypes.Infrast);

    public string AddTaskMenuRecruitText => ResolveModuleDisplayName(TaskModuleTypes.Recruit);

    public string AddTaskMenuMallText => ResolveModuleDisplayName(TaskModuleTypes.Mall);

    public string AddTaskMenuAwardText => ResolveModuleDisplayName(TaskModuleTypes.Award);

    public string AddTaskMenuRoguelikeText => ResolveModuleDisplayName(TaskModuleTypes.Roguelike);

    public string AddTaskMenuReclamationText => ResolveModuleDisplayName(TaskModuleTypes.Reclamation);

    public string AddTaskMenuSwitchThemeText => ResolveModuleDisplayName(TaskModuleTypes.SwitchTheme);

    public string AddTaskMenuOperProgressText => ResolveModuleDisplayName(TaskModuleTypes.OperProgress);

    public string AddTaskMenuDepotMaintainText => ResolveModuleDisplayName(TaskModuleTypes.DepotMaintain);

    public string AddTaskMenuUserDataUpdateText => ResolveModuleDisplayName(TaskModuleTypes.UserDataUpdate);

    public string AddTaskMenuSingleStepText => ResolveModuleDisplayName(TaskModuleTypes.SingleStep);

    public string AddTaskMenuCustomText => ResolveModuleDisplayName(TaskModuleTypes.Custom);

    public bool ShowDebugTask => ResolveDebugTaskVisibility();

    public bool IsGeneralSettingsSelected
    {
        get => !_isAdvancedSettingsSelected;
        set
        {
            if (value)
            {
                SetAdvancedSettingsSelected(false);
            }
        }
    }

    internal static bool ShouldShowDebugTask(string baseDirectory, bool isDebugBuild)
    {
        if (isDebugBuild)
        {
            return true;
        }

        return File.Exists(Path.Combine(baseDirectory, "DEBUG"))
            || File.Exists(Path.Combine(baseDirectory, "DEBUG.txt"));
    }

    private static bool ResolveDebugTaskVisibility()
    {
        if (global::MAAUnified.Platform.MaaUnifiedBuildFlavor.ExposesDeveloperTools)
        {
            return true;
        }

        return ShouldShowDebugTask(
                   global::MAAUnified.Compat.Runtime.RuntimeLayout.ResolveRuntimeBaseDirectory(),
                   isDebugBuild: false)
            || ShouldShowDebugTask(AppContext.BaseDirectory, isDebugBuild: false)
            || ShouldShowDebugTask(Environment.CurrentDirectory, isDebugBuild: false);
    }

    public bool IsAdvancedSettingsSelected
    {
        get => _isAdvancedSettingsSelected;
        set => SetAdvancedSettingsSelected(value);
    }

    public bool CanUseAdvancedSettings =>
        IsFightTaskSelected
        || IsRecruitTaskSelected
        || IsInfrastTaskSelected
        || IsMallTaskSelected
        || IsRoguelikeTaskSelected
        || IsReclamationTaskSelected;

    public bool ShowSettingsModeSwitch =>
        !IsPostActionPanelSelected
        && !IsPostActionTaskSelected
        && SelectedTask is not null
        && !IsStartUpTaskSelected
        && !IsAwardTaskSelected
        && !IsSwitchThemeTaskSelected
        && !IsOperProgressTaskSelected
        && !IsDepotMaintainTaskSelected
        && !IsUserDataUpdateTaskSelected
        && !IsSingleStepTaskSelected;

    public bool ShowTaskConfigHint => !IsPostActionPanelSelected && IsNoTaskSelected;

    public bool ShowPostActionSettingsPanel => IsPostActionPanelSelected || IsPostActionTaskSelected;

    public object? SelectedTaskSettingsViewModel
    {
        get
        {
            if (_selectedTaskSettingsHostResetPending)
            {
                return null;
            }

            if (ShowPostActionSettingsPanel)
            {
                return PostActionModule;
            }

            if (SelectedTask is null)
            {
                return null;
            }

            return SelectedTaskPanel?.ModuleViewModel;
        }
    }

    public void SelectGeneralSettingsMode()
    {
        SetAdvancedSettingsSelected(false);
    }

    public void SelectAdvancedSettingsMode()
    {
        SetAdvancedSettingsSelected(true);
    }

    public void OpenPostActionPanel()
    {
        IsPostActionPanelSelected = true;
        SelectedTask = null;
    }

    public string PostActionActionTitle =>
        PostActionModule.Once
            ? string.Format(
                RootTexts.GetOrDefault("TaskQueue.Root.PostActionTitleWithOnce", "{0} ({1})"),
                RootTexts.GetOrDefault("TaskQueue.Root.PostActionTitle", "After Completion"),
                Texts.GetOrDefault("PostAction.Once", "Once"))
            : RootTexts.GetOrDefault("TaskQueue.Root.PostActionTitle", "After Completion");

    public string PostActionActionDescription
    {
        get
        {
            var actions = BuildPostActionActionLabels();
            if (actions.Count == 0)
            {
                return RootTexts.GetOrDefault("TaskQueue.Root.PostActionNone", "Do nothing");
            }

            var description = string.Join(" / ", actions);
            if (PostActionModule.SkipOnError)
            {
                // WPF cda1c3b07f: the skip flag is a modifier, not an action in the arrow chain.
                description += Environment.NewLine
                    + Texts.GetOrDefault("PostAction.SkipOnError", "Skip if any task failed");
            }

            return description;
        }
    }

    public string DailyStageHint
    {
        get => _dailyStageHint;
        set => SetProperty(ref _dailyStageHint, value);
    }

    public string OverlayStatusText
    {
        get => _overlayStatusText;
        set
        {
            if (SetProperty(ref _overlayStatusText, value))
            {
                OnPropertyChanged(nameof(OverlayButtonToolTip));
            }
        }
    }

    public OverlayTarget? SelectedOverlayTarget
    {
        get => _selectedOverlayTarget;
        set
        {
            if (!SetProperty(ref _selectedOverlayTarget, value))
            {
                return;
            }

            _overlaySharedState.SelectedTargetId = value?.Id ?? "preview";
            OnPropertyChanged(nameof(OverlayTargetSummaryText));
            OnPropertyChanged(nameof(OverlayButtonToolTip));
        }
    }

    public bool OverlayVisible
    {
        get => _overlayVisible;
        set
        {
            if (!SetProperty(ref _overlayVisible, value))
            {
                return;
            }

            _overlaySharedState.Visible = value;
        }
    }

    public OverlayRuntimeMode OverlayMode
    {
        get => _overlayMode;
        private set
        {
            if (!SetProperty(ref _overlayMode, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsOverlayHiddenMode));
            OnPropertyChanged(nameof(IsOverlayPreviewMode));
            OnPropertyChanged(nameof(IsOverlayNativeMode));
            OnPropertyChanged(nameof(OverlayButtonToolTip));
        }
    }

    public bool IsOverlayHiddenMode => OverlayMode == OverlayRuntimeMode.Hidden;

    public bool IsOverlayPreviewMode => OverlayMode == OverlayRuntimeMode.Preview;

    public bool IsOverlayNativeMode => OverlayMode == OverlayRuntimeMode.Native;

    public string OverlayTargetSummaryText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SelectedOverlayTarget?.DisplayName))
            {
                return SelectedOverlayTarget.DisplayName;
            }

            return string.Equals(_overlaySharedState.SelectedTargetId, "preview", StringComparison.OrdinalIgnoreCase)
                ? "Preview + Logs"
                : _overlaySharedState.SelectedTargetId;
        }
    }

    public string OverlayButtonToolTip =>
        $"{RootTexts.GetOrDefault("TaskQueue.Root.LeftClick", "Left click")}: {RootTexts.GetOrDefault("TaskQueue.Root.ToggleOverlay", "Toggle overlay")}{Environment.NewLine}" +
        $"{RootTexts.GetOrDefault("TaskQueue.Root.RightClick", "Right click")}: {RootTexts.GetOrDefault("TaskQueue.Root.PickTarget", "Pick target")}{Environment.NewLine}" +
        $"{OverlayStatusText}{Environment.NewLine}" +
        $"{RootTexts.GetOrDefault("TaskQueue.Root.PickTarget", "Pick target")}: {OverlayTargetSummaryText}";

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await InitializeFirstScreenAsync(cancellationToken);
        await InitializeDeferredStartupAsync(cancellationToken);
    }

    public async Task InitializeFirstScreenAsync(CancellationToken cancellationToken = default)
    {
        SetLanguage(ResolveLanguage());
        RefreshConfigValidationState(Runtime.ConfigurationService.CurrentValidationIssues);
        await ReloadTasksAsync(
            cancellationToken,
            preferProfileSelectedIndex: true,
            waitForPendingBinding: false,
            seedDefaultsWhenEmpty: true);

        ApplyGuiSettingsFromConfig();
        UpdatePostActionSummary();
    }

    public async Task InitializeDeferredStartupAsync(CancellationToken cancellationToken = default)
    {
        await WaitForPendingBindingAsync(cancellationToken);
        await ReloadTaskPanelPersistentConfigAsync(cancellationToken);
        RefreshStagePresentation();
        _ = RefreshStageActivityWebAsync(cancellationToken);
        await ReloadOverlayTargetsAsync(cancellationToken);
        await PostActionModule.InitializeAsync(cancellationToken);
        UpdatePostActionSummary();
    }

    public async Task ReloadConfigurationContextAsync(
        bool forceReloadStageOptions = false,
        CancellationToken cancellationToken = default)
    {
        PrepareForConfigurationContextSwitch();
        RefreshGuideStepFromConfig();
        await ReloadTasksAsync(
            cancellationToken,
            preferProfileSelectedIndex: true,
            waitForPendingBinding: false,
            seedDefaultsWhenEmpty: true);
        await ReloadTaskPanelPersistentConfigAsync(cancellationToken);
        ApplyGuiSettingsFromConfig();
        await PostActionModule.InitializeAsync(cancellationToken);

        RefreshStagePresentation(forceReloadStageOptions);
        UpdatePostActionSummary();
    }

    public bool OpenCurrentGuideStepTarget()
    {
        var sectionKey = GetGuideStepSettingsSectionKey(GuideStepIndex);
        if (sectionKey is null)
        {
            _isGuideSuspendedForTaskEditing = true;
            NotifyGuideStateChanged();
            return true;
        }

        if (_navigateToSettingsSection is null)
        {
            return false;
        }

        _navigateToSettingsSection(sectionKey);
        return true;
    }

    public void ResumeGuide()
    {
        if (!_isGuideSuspendedForTaskEditing)
        {
            return;
        }

        _isGuideSuspendedForTaskEditing = false;
        NotifyGuideStateChanged();
    }

    internal static string? GetGuideStepSettingsSectionKey(int stepIndex)
        => SettingsGuideStateMachine.GetSettingsSectionKey(stepIndex);

    public Task<bool> NextGuideStepAsync(CancellationToken cancellationToken = default)
    {
        if (!_guideState.TryGoNext())
        {
            return Task.FromResult(false);
        }

        _isGuideSuspendedForTaskEditing = false;
        NotifyGuideStateChanged();
        return SaveGuideStateAsync("Settings guide step saved.", cancellationToken);
    }

    public Task<bool> PreviousGuideStepAsync(CancellationToken cancellationToken = default)
    {
        if (!_guideState.TryGoPrevious())
        {
            return Task.FromResult(false);
        }

        _isGuideSuspendedForTaskEditing = false;
        NotifyGuideStateChanged();
        return SaveGuideStateAsync("Settings guide step saved.", cancellationToken);
    }

    public Task<bool> CompleteGuideAsync(CancellationToken cancellationToken = default)
    {
        if (!_guideState.Complete())
        {
            return Task.FromResult(false);
        }

        _isGuideSuspendedForTaskEditing = false;
        NotifyGuideStateChanged();
        return SaveGuideStateAsync("Settings guide completed.", cancellationToken);
    }

    /// <summary>
    /// Confirms the user agreement. Only valid while the agreement step is current; the
    /// confirmation itself is persisted independently of the step index.
    /// </summary>
    public Task<bool> ConfirmGuideAgreementAsync(CancellationToken cancellationToken = default)
    {
        if (!_guideState.ConfirmAgreement())
        {
            return Task.FromResult(false);
        }

        NotifyGuideStateChanged();
        return SaveGuideStateAsync("Settings guide agreement confirmed.", cancellationToken);
    }

    /// <summary>Jumps from the task demo back to the agreement step to confirm it.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether the step changed and the guide state was saved.</returns>
    public Task<bool> GoToGuideAgreementStepAsync(CancellationToken cancellationToken = default)
    {
        if (!_guideState.GoToStep(SettingsGuideStateMachine.AgreementStepIndex))
        {
            return Task.FromResult(false);
        }

        _isGuideSuspendedForTaskEditing = false;
        NotifyGuideStateChanged();
        return SaveGuideStateAsync("Settings guide agreement step opened.", cancellationToken);
    }

    /// <summary>
    /// Marks one simulated task-settings demo action complete. The demo is locked until the user
    /// agreement is confirmed, which is the second half of the agreement/demo interlock.
    /// </summary>
    /// <summary>
    /// 引导任务演示：先在真实任务队列上执行对应操作，再标记该 gate 完成，避免纯按钮演示。
    /// 操作失败（例如启动闸门拦截）仍允许标记完成，引导不应把用户卡死。
    /// </summary>
    /// <param name="action">演示动作。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>是否标记成功。</returns>
    public async Task<bool> ExecuteGuideDemoActionAsync(
        SettingsGuideDemoAction action,
        CancellationToken cancellationToken = default)
    {
        try
        {
            switch (action)
            {
                case SettingsGuideDemoAction.AddStartUp:
                    await AddTaskAsync(TaskModuleTypes.StartUp, cancellationToken);
                    break;
                case SettingsGuideDemoAction.AddFight:
                    await AddTaskAsync(TaskModuleTypes.Fight, cancellationToken);
                    break;
                case SettingsGuideDemoAction.RenameFight:
                    RenameTargetName = RootTexts.GetOrDefault("TaskQueue.Guide.Demo.FightName", "Guide Fight");
                    await RenameSelectedTaskAsync(cancellationToken);
                    break;
                case SettingsGuideDemoAction.SelectStage:
                    FightModule.Stage = "1-7";
                    break;
                case SettingsGuideDemoAction.ReorderFight:
                    await MoveSelectedTaskToAsync(0, cancellationToken);
                    break;
                case SettingsGuideDemoAction.EnableWeekly:
                    FightModule.UseWeeklySchedule = true;
                    break;
                case SettingsGuideDemoAction.AddSwitchTheme:
                    await AddTaskAsync(TaskModuleTypes.SwitchTheme, cancellationToken);
                    SwitchThemeModule.ThemesText = "night";
                    break;
                case SettingsGuideDemoAction.ReorderTheme:
                    await MoveSelectedTaskToAsync(Tasks.Count - 1, cancellationToken);
                    break;
                case SettingsGuideDemoAction.AddNightTheme:
                    SwitchThemeModule.ThemesText = AppendTheme(SwitchThemeModule.ThemesText, "night");
                    break;
            }
        }
        catch (Exception ex)
        {
            await RecordErrorAsync("TaskQueue.Guide.DemoAction", "Guide demo action failed.", ex);
        }

        return CompleteGuideDemoAction(action);
    }

    private static string AppendTheme(string text, string theme)
    {
        var themes = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (!themes.Contains(theme, StringComparer.OrdinalIgnoreCase))
        {
            themes.Add(theme);
        }

        return string.Join(Environment.NewLine, themes);
    }

    public bool CompleteGuideDemoAction(SettingsGuideDemoAction action)
    {
        if (!_guideState.CompleteDemoAction(action))
        {
            return false;
        }

        NotifyGuideStateChanged();
        return true;
    }

    /// <summary>
    /// Skips the guide, records the step that was skipped and completes the guide.
    /// </summary>
    public Task<bool> SkipGuideAsync(CancellationToken cancellationToken = default)
    {
        var skippedAtStep = GuideStepIndex;
        if (!_guideState.Skip())
        {
            return Task.FromResult(false);
        }

        _isGuideSuspendedForTaskEditing = false;
        Runtime.LogService.Info($"Settings guide skipped at step {skippedAtStep}.");
        NotifyGuideStateChanged();
        return SaveGuideStateAsync("Settings guide skipped.", cancellationToken);
    }

    /// <summary>
    /// Re-enters the guide from the first step. The persisted agreement confirmation is kept,
    /// while the simulated demo progress is reset so every adjusted step can be replayed.
    /// </summary>
    public Task<bool> RestartGuideAsync(CancellationToken cancellationToken = default)
    {
        _guideState.Restart();
        _isGuideSuspendedForTaskEditing = false;
        NotifyGuideStateChanged();
        return SaveGuideStateAsync("Settings guide restarted.", cancellationToken);
    }

    private void NotifyGuideStateChanged()
    {
        OnPropertyChanged(nameof(GuideStepIndex));
        OnPropertyChanged(nameof(IsGuideVisible));
        OnPropertyChanged(nameof(IsTaskQueueContentVisible));
        OnPropertyChanged(nameof(CanResumeGuide));
        OnPropertyChanged(nameof(IsGuideNextVisible));
        OnPropertyChanged(nameof(IsGuideDoneVisible));
        OnPropertyChanged(nameof(CanGoToPreviousGuideStep));
        OnPropertyChanged(nameof(GuideStepProgressText));
        OnPropertyChanged(nameof(IsGuideAgreementConfirmed));
        OnPropertyChanged(nameof(IsGuideAgreementUnconfirmed));
        OnPropertyChanged(nameof(IsGuideAgreementStep));
        OnPropertyChanged(nameof(IsGuideTaskDemoStep));
        OnPropertyChanged(nameof(CanConfirmGuideAgreement));
        OnPropertyChanged(nameof(IsGuideAgreementRequiredForDemo));
        OnPropertyChanged(nameof(GuideAgreementBadgeVisible));
        OnPropertyChanged(nameof(IsGuideAgreementTipVisible));
        OnPropertyChanged(nameof(GuideNextGateTip));
        OnPropertyChanged(nameof(GuideNextGateTipVisible));
        OnPropertyChanged(nameof(IsGuideNextEnabled));
        OnPropertyChanged(nameof(IsGuideSkipVisible));
        OnPropertyChanged(nameof(GuideDemoProgressText));
        OnPropertyChanged(nameof(IsGuideDemoComplete));
        OnPropertyChanged(nameof(IsGuideDemoLocked));
        OnPropertyChanged(nameof(IsGuideStep0Visible));
        OnPropertyChanged(nameof(IsGuideStep1Visible));
        OnPropertyChanged(nameof(IsGuideStep2Visible));
        OnPropertyChanged(nameof(IsGuideStep3Visible));
        OnPropertyChanged(nameof(IsGuideStep4Visible));
        OnPropertyChanged(nameof(IsGuideStep5Visible));
        OnPropertyChanged(nameof(IsGuideStep6Visible));
        OnPropertyChanged(nameof(IsGuideStep0Current));
        OnPropertyChanged(nameof(IsGuideStep1Current));
        OnPropertyChanged(nameof(IsGuideStep2Current));
        OnPropertyChanged(nameof(IsGuideStep3Current));
        OnPropertyChanged(nameof(IsGuideStep4Current));
        OnPropertyChanged(nameof(IsGuideStep5Current));
        OnPropertyChanged(nameof(IsGuideStep6Current));
    }

    private SettingsGuideStateMachine CreateGuideState(UnifiedConfig config)
    {
        var snapshot = ReadGuideState(config);
        return new SettingsGuideStateMachine(
            snapshot.Step,
            snapshot.AgreementConfirmed,
            snapshot.Skipped,
            snapshot.SkippedAtStep,
            key => RootTexts.GetOrDefault(key, key));
    }

    private GuideStateSnapshot ReadGuideState(UnifiedConfig config)
    {
        var rawStep = TryReadGlobalInt(config.GlobalValues, ConfigurationKeys.GuideStepIndex, 0);
        var stepOrderVersion = TryReadGlobalInt(
            config.GlobalValues,
            ConfigurationKeys.GuideStepOrderVersion,
            0);
        var step = SettingsGuideStateMachine.ResolvePersistedStep(rawStep, stepOrderVersion);
        if (stepOrderVersion < SettingsGuideStateMachine.StepOrderVersion)
        {
            // Mark the migrated index in memory so a later configuration save is idempotent.
            // Without the version marker, repeated loads would keep translating the already
            // translated index (v6.3.7 step 3 -> dev-v2 step 5 -> dev-v2 step 6).
            config.GlobalValues[ConfigurationKeys.GuideStepIndex] = JsonValue.Create(step);
            config.GlobalValues[ConfigurationKeys.GuideStepOrderVersion] =
                JsonValue.Create(SettingsGuideStateMachine.StepOrderVersion);
        }

        return new GuideStateSnapshot(
            step,
            TryReadGlobalBool(config.GlobalValues, ConfigurationKeys.GuideAgreementConfirmed, false),
            TryReadGlobalBool(config.GlobalValues, ConfigurationKeys.GuideSkipped, false),
            TryReadGlobalInt(config.GlobalValues, ConfigurationKeys.GuideSkippedAtStep, 0));
    }

    private void WriteGuideStateToConfig()
    {
        var config = Runtime.ConfigurationService.CurrentConfig;
        config.GlobalValues[ConfigurationKeys.GuideStepIndex] = JsonValue.Create(GuideStepIndex);
        config.GlobalValues[ConfigurationKeys.GuideStepOrderVersion] =
            JsonValue.Create(SettingsGuideStateMachine.StepOrderVersion);
        config.GlobalValues[ConfigurationKeys.GuideAgreementConfirmed] =
            JsonValue.Create(_guideState.AgreementConfirmed);
        if (_guideState.WasSkipped)
        {
            config.GlobalValues[ConfigurationKeys.GuideSkipped] = JsonValue.Create(true);
            config.GlobalValues[ConfigurationKeys.GuideSkippedAtStep] =
                JsonValue.Create(_guideState.SkippedAtStep);
        }
        else
        {
            config.GlobalValues.Remove(ConfigurationKeys.GuideSkipped);
            config.GlobalValues.Remove(ConfigurationKeys.GuideSkippedAtStep);
        }
    }

    private Task<bool> SaveGuideStateAsync(string successMessage, CancellationToken cancellationToken)
    {
        WriteGuideStateToConfig();
        return RunTrackedConfigurationSaveAsync(
            "TaskQueue.Guide",
            RootTexts.GetOrDefault("TaskQueue.Guide.Title", "Settings guide"),
            GuideSaveScope,
            async ct =>
            {
                await Runtime.ConfigurationService.SaveAsync(ct);
                return UiOperationResult.Ok(successMessage);
            },
            cancellationToken);
    }

    private void RefreshGuideStepFromConfig()
    {
        var snapshot = ReadGuideState(Runtime.ConfigurationService.CurrentConfig);
        if (_guideState.Matches(
                snapshot.Step,
                snapshot.AgreementConfirmed,
                snapshot.Skipped,
                snapshot.SkippedAtStep))
        {
            return;
        }

        _guideState.ApplyPersisted(
            snapshot.Step,
            snapshot.AgreementConfirmed,
            snapshot.Skipped,
            snapshot.SkippedAtStep);
        _isGuideSuspendedForTaskEditing = false;
        NotifyGuideStateChanged();
    }

    private readonly record struct GuideStateSnapshot(
        int Step,
        bool AgreementConfirmed,
        bool Skipped,
        int SkippedAtStep);

    public void SetLanguage(string language)
    {
        var normalized = UiLanguageCatalog.Normalize(language);
        if (string.Equals(Texts.Language, normalized, StringComparison.OrdinalIgnoreCase)
            && string.Equals(RootTexts.Language, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Texts.Language = normalized;
        RootTexts.Language = normalized;
        OnPropertyChanged(nameof(Texts));
        OnPropertyChanged(nameof(RootTexts));
        _guideState.RefreshLocalization();
        NotifyGuideStateChanged();

        DailyStageHint = FightTaskModuleViewModel.BuildDailyResourceHint(
            Texts.Language,
            _connectionGameSharedState.ClientType,
            Runtime.ConfigurationService.CurrentConfig,
            Runtime.StageManagerFeatureService.GetStageActivityState(_connectionGameSharedState.ClientType));
        NoTaskSelectedHint = RootTexts.GetOrDefault(
            "TaskQueue.SelectionHint",
            "Select a task from the left list to edit its settings.");
        OverlayStatusText = string.IsNullOrWhiteSpace(_overlaySharedState.StatusMessage)
            ? Texts.GetOrDefault("TaskQueue.OverlayDisconnected", "Overlay disconnected")
            : _overlaySharedState.StatusMessage;

        RefreshFightStageOptions(_connectionGameSharedState.ClientType);
        RebuildTaskModuleOptions();
        RefreshTaskItemsLocalization();

        UpdatePostActionSummary();
        RefreshSelectedTaskValidationSummaryLocalization();
        NotifyRootChromeTextChanged();
        RaiseSelectedTaskProjectionChanged();

        if (SelectedTask is not null || ShowPostActionSettingsPanel)
        {
            ResetSelectedTaskSettingsHost();
        }

        OnPropertyChanged(nameof(RunButtonText));
        OnPropertyChanged(nameof(WaitAndStopButtonText));
        OnPropertyChanged(nameof(BatchActionText));
        OnPropertyChanged(nameof(BatchToggleMenuText));
        OnPropertyChanged(nameof(OverlayMode));
        OnPropertyChanged(nameof(IsOverlayHiddenMode));
        OnPropertyChanged(nameof(IsOverlayPreviewMode));
        OnPropertyChanged(nameof(IsOverlayNativeMode));
        OnPropertyChanged(nameof(OverlayTargetSummaryText));
        OnPropertyChanged(nameof(OverlayButtonToolTip));
        OnPropertyChanged(string.Empty);
        _ = RefreshOverlayStatusTextAsync();
    }

    private void NotifyRootChromeTextChanged()
    {
        OnPropertyChanged(nameof(TaskListTitleText));
        OnPropertyChanged(nameof(TaskConfigTitleText));
        OnPropertyChanged(nameof(LogsTitleText));
        OnPropertyChanged(nameof(OverlayButtonText));
        OnPropertyChanged(nameof(TaskMenuMoveUpText));
        OnPropertyChanged(nameof(TaskMenuMoveDownText));
        OnPropertyChanged(nameof(TaskMenuRenameText));
        OnPropertyChanged(nameof(TaskMenuRunOnceText));
        OnPropertyChanged(nameof(TaskMenuDeleteText));
        OnPropertyChanged(nameof(TaskMenuIconText));
        OnPropertyChanged(nameof(AddTaskButtonText));
        OnPropertyChanged(nameof(SelectAllButtonText));
        OnPropertyChanged(nameof(GeneralSettingsButtonText));
        OnPropertyChanged(nameof(AdvancedSettingsButtonText));
        OnPropertyChanged(nameof(DailyStageLabelText));
        OnPropertyChanged(nameof(DailyStageTooltipText));
        OnPropertyChanged(nameof(AddTaskMenuStartUpText));
        OnPropertyChanged(nameof(AddTaskMenuFightText));
        OnPropertyChanged(nameof(AddTaskMenuInfrastText));
        OnPropertyChanged(nameof(AddTaskMenuRecruitText));
        OnPropertyChanged(nameof(AddTaskMenuMallText));
        OnPropertyChanged(nameof(AddTaskMenuAwardText));
        OnPropertyChanged(nameof(AddTaskMenuRoguelikeText));
        OnPropertyChanged(nameof(AddTaskMenuDepotMaintainText));
        OnPropertyChanged(nameof(AddTaskMenuReclamationText));
        OnPropertyChanged(nameof(AddTaskMenuUserDataUpdateText));
        OnPropertyChanged(nameof(AddTaskMenuSingleStepText));
        OnPropertyChanged(nameof(AddTaskMenuCustomText));
    }

    private DialogChromeCatalog CreateTaskQueueDialogChrome(Func<RootLocalizationTextMap, DialogChromeSnapshot> snapshotFactory)
    {
        return DialogTextCatalog.CreateRootCatalog(
            Texts.Language,
            "Root.Localization.TaskQueue",
            snapshotFactory,
            _localizationFallbackReporter);
    }

    public void ApplyGuiSettingsPreview(GuiSettingsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        _logTimestampFormat = NormalizeLogTimestampFormat(snapshot.LogItemDateFormatString);
        _useSystemNotifications = snapshot.UseNotify;
        UseCardLog = snapshot.UseCardLog;
        ApplySelectionBatchMode(snapshot.InverseClearMode);
        RefreshRoguelikeGuiDependentOptions();
    }

    public void SetCoreAvailability(bool isReady, string? message = null)
    {
        IsCoreReady = isReady;
        CoreInitializationMessage = isReady ? string.Empty : (message?.Trim() ?? string.Empty);
        // WPF parity (Bootstrapper.TryGetTaskBlockReason): core readiness feeds the unified
        // start gate so non-task-queue entries (Copilot/Toolbox/remote/tray) are blocked the
        // same way while Core is still warming up.
        Runtime.SetCoreReady(isReady, message);
    }

    public void RefreshStagePresentation(bool forceReloadStageOptions = false)
    {
        RefreshFightStageOptions(_connectionGameSharedState.ClientType, forceReloadStageOptions);
        DailyStageHint = FightTaskModuleViewModel.BuildDailyResourceHint(
            Texts.Language,
            _connectionGameSharedState.ClientType,
            Runtime.ConfigurationService.CurrentConfig,
            Runtime.StageManagerFeatureService.GetStageActivityState(
                _connectionGameSharedState.ClientType,
                forceReloadStageOptions));
    }

    public void RefreshStagePresentationForClock(DateTime utcNow)
    {
        var clientType = _connectionGameSharedState.ClientType;
        var yjNow = MallDailyResetHelper.GetYjDateTime(utcNow, clientType);
        var slot = $"{yjNow:yyyyMMdd}:{(yjNow.Hour < 12 ? 0 : 1)}";
        if (string.Equals(slot, _lastStageRefreshSlot, StringComparison.Ordinal))
        {
            return;
        }

        _lastStageRefreshSlot = slot;
        RefreshStagePresentation(forceReloadStageOptions: true);
        _ = RefreshStageActivityWebAsync();
    }

    private async Task RefreshStageActivityWebAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _stageActivityWebRefreshInProgress, 1) == 1)
        {
            return;
        }

        try
        {
            var clientType = _connectionGameSharedState.ClientType;
            var result = await Runtime.StageManagerFeatureService
                .RefreshStageActivityWebAsync(clientType, cancellationToken);
            if (!result.Success || result.Value is null)
            {
                Runtime.LogService.Warn($"[stage] {result.Message}");
                return;
            }

            RefreshStagePresentation(forceReloadStageOptions: true);
            if (!result.Value.ResourceTasksUpdated)
            {
                return;
            }

            var reload = await Runtime.SessionService.ReloadResourceWhenIdleAsync(
                clientType,
                waitTimeout: TimeSpan.FromSeconds(30),
                cancellationToken,
                isStillRequested: () => string.Equals(
                    _connectionGameSharedState.ClientType,
                    clientType,
                    StringComparison.OrdinalIgnoreCase));
            if (!reload.Success
                && reload.Error?.Code is not CoreErrorCode.NotInitialized
                    and not CoreErrorCode.NotSupported
                    and not CoreErrorCode.Disposed)
            {
                Runtime.LogService.Warn($"[stage] Cached activity task resources were not reloaded: {reload.Error?.Message}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Startup cancellation should not surface a stale stage refresh error.
        }
        catch (Exception ex)
        {
            Runtime.LogService.Warn($"[stage] Failed to refresh stage activity resources: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _stageActivityWebRefreshInProgress, 0);
        }
    }

    private void OnConnectionGameSharedStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConnectionGameSharedStateViewModel.IsSessionOperationActive)
            or nameof(ConnectionGameSharedStateViewModel.IsSessionOperationExclusiveActive)
            or nameof(ConnectionGameSharedStateViewModel.IsScreenshotTestActive)
            or nameof(ConnectionGameSharedStateViewModel.IsTimerSessionOperationActive))
        {
            OnPropertyChanged(nameof(IsExternalSessionActivityActive));
            OnPropertyChanged(nameof(CanToggleRun));
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanWaitAndStop));
            OnPropertyChanged(nameof(RunButtonText));
            return;
        }

        if (!string.Equals(e.PropertyName, nameof(ConnectionGameSharedStateViewModel.ClientType), StringComparison.Ordinal))
        {
            return;
        }

        _lastStageRefreshSlot = string.Empty;
        RefreshStagePresentation();
        _ = RefreshStageActivityWebAsync();
    }

    private void RebuildTaskModuleOptions()
    {
        var currentType = TaskModuleTypes.Normalize(_selectedTaskModule);
        var options = AddableTaskModules
            .Select(moduleType => new TaskModuleOption(moduleType, ResolveModuleDisplayName(moduleType)))
            .ToArray();

        TaskModules.Clear();
        foreach (var option in options)
        {
            TaskModules.Add(option);
        }

        var next = options.FirstOrDefault(
                       option => option is not null
                                 && string.Equals(option.Type, currentType, StringComparison.OrdinalIgnoreCase))
                   ?? options.FirstOrDefault();
        _selectedTaskModuleOption = next;
        _selectedTaskModule = next?.Type ?? TaskModuleTypes.StartUp;
        OnPropertyChanged(nameof(SelectedTaskModuleOption));
        OnPropertyChanged(nameof(SelectedTaskModule));
    }

    private string ResolveModuleDisplayName(string moduleType)
    {
        var normalized = TaskModuleTypes.Normalize(moduleType);
        var key = $"TaskQueue.Module.{normalized}";
        return RootTexts.GetOrDefault(key, normalized);
    }

    private string ResolveStatusDisplayName(string status)
    {
        return status switch
        {
            TaskQueueItemStatus.Running => RootTexts.GetOrDefault("TaskQueue.Status.Running", "Running"),
            TaskQueueItemStatus.Success => RootTexts.GetOrDefault("TaskQueue.Status.Success", "Completed"),
            TaskQueueItemStatus.Error => RootTexts.GetOrDefault("TaskQueue.Status.Error", "Error"),
            TaskQueueItemStatus.Skipped => RootTexts.GetOrDefault("TaskQueue.Status.Skipped", "Skipped"),
            TaskQueueItemStatus.Idle => RootTexts.GetOrDefault("TaskQueue.Status.Idle", "Idle"),
            _ => RootTexts.GetOrDefault("TaskQueue.Status.Observed", status),
        };
    }

    private void RefreshTaskItemLocalization(TaskQueueItemViewModel item)
    {
        item.RefreshLocalizedText(ResolveModuleDisplayName, ResolveStatusDisplayName);
        item.DisplayName = ResolveTaskDisplayName(item);
        item.OneShotDisplayName = TaskQueueEnabledState.UsesInvertedNullSemantics(Runtime.ConfigurationService.CurrentConfig)
            ? RootTexts.GetOrDefault("TaskQueue.Status.TaskEnabled.SkipOnce", "Skip once")
            : RootTexts.GetOrDefault("TaskQueue.Status.TaskEnabled.Once", "Run once");
        item.RefreshToolTipText();
        if (ReferenceEquals(item, SelectedTask))
        {
            OnPropertyChanged(nameof(TaskConfigTitleText));
        }
    }

    private void RefreshTaskItemsLocalization()
    {
        // Take a snapshot to avoid enumeration invalidation when callbacks mutate Tasks.
        foreach (var task in Tasks.ToArray())
        {
            RefreshTaskItemLocalization(task);
        }
    }

    private string ResolveTaskDisplayName(TaskQueueItemViewModel item)
    {
        var moduleDisplay = ResolveModuleDisplayName(item.Type);
        var name = (item.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return moduleDisplay;
        }

        if (TryResolveLegacyLocalizedTaskTitle(name, item.Type, out var localizedTitle))
        {
            return localizedTitle;
        }

        if (IsDefaultTaskName(name, item.Type, moduleDisplay))
        {
            return moduleDisplay;
        }

        return name;
    }

    private static bool IsDefaultTaskName(string name, string moduleType, string localizedDisplayName)
    {
        var normalizedModuleType = TaskModuleTypes.Normalize(moduleType);
        if (string.Equals(name, normalizedModuleType, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, localizedDisplayName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return LegacyTaskNameAliases.TryGetValue(normalizedModuleType, out var aliases)
               && aliases.Any(alias => string.Equals(name, alias, StringComparison.OrdinalIgnoreCase));
    }

    private bool TryResolveLegacyLocalizedTaskTitle(string name, string moduleType, out string localizedTitle)
    {
        localizedTitle = string.Empty;
        var normalizedModuleType = TaskModuleTypes.Normalize(moduleType);
        if (!LegacyLocalizedTaskTitleKeys.TryGetValue(normalizedModuleType, out var keys))
        {
            return false;
        }

        foreach (var key in keys)
        {
            if (!IsLegacyLocalizedTaskTitleAlias(name, key))
            {
                continue;
            }

            localizedTitle = AchievementTextCatalog.GetString(key, Texts.Language, name);
            return true;
        }

        return false;
    }

    private static bool IsLegacyLocalizedTaskTitleAlias(string name, string key)
    {
        foreach (var language in UiLanguageCatalog.Ordered)
        {
            if (string.Equals(language, "pallas", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var alias = AchievementTextCatalog.GetString(key, language, key);
            if (string.Equals(name, alias, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void OnPostActionModulePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(PostActionModuleViewModel.StatusMessage), StringComparison.Ordinal)
            || string.Equals(e.PropertyName, nameof(PostActionModuleViewModel.LastErrorMessage), StringComparison.Ordinal))
        {
            return;
        }

        UpdatePostActionSummary();
    }

    private void UpdatePostActionSummary()
    {
        OnPropertyChanged(nameof(PostActionActionTitle));
        OnPropertyChanged(nameof(TaskConfigTitleText));
        OnPropertyChanged(nameof(PostActionActionDescription));
    }

    private List<string> BuildPostActionActionLabels()
    {
        var actions = new List<string>();
        if (PostActionModule.BackToAndroidHome)
        {
            actions.Add(Texts.GetOrDefault("PostAction.BackToHome", "Back to home"));
        }

        if (PostActionModule.ExitArknights)
        {
            actions.Add(Texts.GetOrDefault("PostAction.ExitArknights", "Exit Arknights"));
        }

        if (PostActionModule.ExitEmulator)
        {
            actions.Add(Texts.GetOrDefault("PostAction.ExitEmulator", "Exit emulator"));
        }

        if (PostActionModule.ExitPCClient)
        {
            actions.Add(Texts.GetOrDefault("PostAction.ExitPCClient", "Exit PC client"));
        }

        if (PostActionModule.ExitSelf)
        {
            actions.Add(Texts.GetOrDefault("PostAction.ExitSelf", "Exit MAA"));
        }

        if (PostActionModule.IfNoOtherMaa)
        {
            actions.Add(Texts.GetOrDefault("PostAction.IfNoOther", "Only when no other MAA"));
        }

        if (PostActionModule.LockScreen)
        {
            actions.Add(Texts.GetOrDefault("PostAction.LockScreen", "Lock screen"));
        }

        if (PostActionModule.Sleep)
        {
            actions.Add(Texts.GetOrDefault("PostAction.Sleep", "Sleep"));
        }

        if (PostActionModule.Hibernate)
        {
            actions.Add(Texts.GetOrDefault("PostAction.Hibernate", "Hibernate"));
        }

        if (PostActionModule.Shutdown)
        {
            actions.Add(Texts.GetOrDefault("PostAction.Shutdown", "Shutdown"));
        }

        return actions;
    }

    public async Task ReloadTasksAsync(
        CancellationToken cancellationToken = default,
        bool preferProfileSelectedIndex = false,
        bool waitForPendingBinding = true,
        bool seedDefaultsWhenEmpty = false)
    {
        var previousSelectedIndex = SelectedTask is null ? -1 : Tasks.IndexOf(SelectedTask);
        var tasks = await ApplyResultAsync(
            await Runtime.TaskQueueFeatureService.GetCurrentTaskQueueAsync(cancellationToken),
            "TaskQueue.Reload",
            cancellationToken);

        if (tasks is null)
        {
            return;
        }

        // WPF seeds the default queue only from TaskQueueViewModel.InitializeItems
        // (initial activation, i.e. process start, including the restart caused by
        // a profile switch). Explicit deletions that empty the queue keep it empty
        // until the next initialization, so seeding is opt-in per call site.
        var seededDefaults = false;
        if (tasks.Count == 0 && seedDefaultsWhenEmpty)
        {
            if (!await SeedDefaultTaskQueueAsync(cancellationToken))
            {
                return;
            }

            tasks = await ApplyResultAsync(
                await Runtime.TaskQueueFeatureService.GetCurrentTaskQueueAsync(cancellationToken),
                "TaskQueue.Reload",
                cancellationToken);
            if (tasks is null)
            {
                return;
            }

            seededDefaults = tasks.Count > 0;
        }

        foreach (var task in Tasks)
        {
            task.PropertyChanged -= OnTaskPropertyChanged;
        }

        _suppressTaskEnabledSync = true;
        try
        {
            Tasks.Clear();
            foreach (var task in tasks)
            {
                var item = TaskQueueItemViewModel.FromUnifiedTask(task);
                RefreshTaskItemLocalization(item);
                item.PropertyChanged += OnTaskPropertyChanged;
                Tasks.Add(item);
            }
        }
        finally
        {
            _suppressTaskEnabledSync = false;
        }

        await RebuildTaskPanelsAsync(cancellationToken);

        // WPF seeds defaults through sequential add notifications; each add moves
        // the settings selection to the newly added row, so the final seeded task
        // (Roguelike, last index) ends up selected and persisted.
        var reloadSelectionIndex = seededDefaults
            ? Tasks.Count - 1
            : ResolveReloadSelectionIndex(preferProfileSelectedIndex, previousSelectedIndex, Tasks.Count);
        if (reloadSelectionIndex.HasValue)
        {
            SelectedTask = Tasks[reloadSelectionIndex.Value];
        }
        else
        {
            SelectedTask = preferProfileSelectedIndex
                ? null
                : Tasks.FirstOrDefault();
        }

        if (waitForPendingBinding)
        {
            await WaitForPendingBindingAsync(cancellationToken);
        }
    }

    public async Task WaitForPendingBindingAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task pending;
            lock (_pendingBindingGate)
            {
                pending = _pendingBindingTask;
            }

            await pending.WaitAsync(cancellationToken);

            lock (_pendingBindingGate)
            {
                if (ReferenceEquals(pending, _pendingBindingTask))
                {
                    return;
                }
            }
        }
    }

    private async Task<bool> ExecuteQueueMutationAsync(
        string scope,
        Func<CancellationToken, Task<UiOperationResult>> mutationAsync,
        Func<CancellationToken, Task>? onSuccessAsync = null,
        bool resetBindingsBeforeReload = false,
        CancellationToken cancellationToken = default)
    {
        if (!await EnsureEditableAsync(scope, cancellationToken))
        {
            return false;
        }

        await _queueMutationLock.WaitAsync(cancellationToken);
        try
        {
            await WaitForPendingBindingAsync(cancellationToken);
            if (!await SaveBoundTaskModulesAsync(cancellationToken))
            {
                return false;
            }

            var result = await mutationAsync(cancellationToken);
            if (!await ApplyResultAsync(result, scope, cancellationToken))
            {
                return false;
            }

            if (resetBindingsBeforeReload)
            {
                ResetBindingsForStructuralQueueMutation();
            }

            await ReloadTasksAsync(cancellationToken);
            await WaitForPendingBindingAsync(cancellationToken);

            if (onSuccessAsync is not null)
            {
                await onSuccessAsync(cancellationToken);
                await WaitForPendingBindingAsync(cancellationToken);
            }

            RegisterTaskQueueSavePending();
            return true;
        }
        finally
        {
            _queueMutationLock.Release();
        }
    }

    private async Task SelectTaskByIndexAsync(int index, CancellationToken cancellationToken)
    {
        if (index < 0 || index >= Tasks.Count)
        {
            return;
        }

        SelectedTask = Tasks[index];
        await WaitForPendingBindingAsync(cancellationToken);
    }

    private async Task RebuildTaskPanelsAsync(CancellationToken cancellationToken)
    {
        ClearTaskPanels();
        for (var index = 0; index < Tasks.Count; index++)
        {
            var panel = await CreateTaskPanelAsync(Tasks[index], index, cancellationToken);
            TaskPanels.Add(panel);
        }

        ApplySettingsModeToTaskModules();
        UpdateSelectedTaskPanel();
        RaiseModuleProjectionPropertiesChanged();
    }

    private async Task<TaskQueueTaskPanelViewModel> CreateTaskPanelAsync(
        TaskQueueItemViewModel task,
        int index,
        CancellationToken cancellationToken)
    {
        var moduleType = TaskModuleTypes.Normalize(task.Type);
        var module = CreateTaskModuleViewModel(moduleType);
        if (module is INotifyPropertyChanged typedModule
            && module is not TaskModuleSettingsViewModelBase)
        {
            typedModule.PropertyChanged += OnTypedModulePropertyChanged;
        }

        var panel = new TaskQueueTaskPanelViewModel(task, index, moduleType, module);
        try
        {
            await BindTaskPanelAsync(panel, cancellationToken);
            await RefreshTaskPanelValidationSummaryAsync(panel, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            panel.ApplyLoadError(ex.Message);
            await RecordUnhandledExceptionAsync(
                "TaskQueue.PreloadTaskPanel",
                ex,
                UiErrorCode.TaskLoadFailed,
                "Preload task panel failed.");
        }

        return panel;
    }

    private IEnumerable<TModule> EnumeratePanelModules<TModule>()
        where TModule : class
    {
        return TaskPanels
            .Select(static panel => panel.ModuleViewModel)
            .OfType<TModule>();
    }

    private async Task ReloadTaskPanelPersistentConfigAsync(CancellationToken cancellationToken)
    {
        foreach (var module in EnumeratePanelModules<InfrastModuleViewModel>())
        {
            await module.ReloadPersistentConfigAsync(cancellationToken);
        }

        foreach (var module in EnumeratePanelModules<RoguelikeModuleViewModel>())
        {
            await module.ReloadPersistentConfigAsync(cancellationToken);
        }
    }

    private void RefreshFightStageOptions(string? clientType = null, bool forceReload = false)
    {
        _fallbackFightModule.RefreshStageOptions(clientType, forceReload);
        foreach (var module in EnumeratePanelModules<FightTaskModuleViewModel>())
        {
            module.RefreshStageOptions(clientType, forceReload);
        }
    }

    private void RefreshRoguelikeGuiDependentOptions()
    {
        _fallbackRoguelikeModule.RefreshGuiDependentOptions();
        foreach (var module in EnumeratePanelModules<RoguelikeModuleViewModel>())
        {
            module.RefreshGuiDependentOptions();
        }
    }

    private async Task<bool> ConfirmAllowUseStoneSaveAsync(
        WarningConfirmDialogRequest request,
        CancellationToken cancellationToken)
    {
        var result = await _dialogService.ShowWarningConfirmAsync(
            request,
            "TaskQueue.Fight.AllowUseStoneSave",
            cancellationToken);
        return result.Return == DialogReturnSemantic.Confirm;
    }

    private ITaskModulePanelViewModel CreateTaskModuleViewModel(string moduleType)
    {
        return moduleType switch
        {
            TaskModuleTypes.StartUp => new StartUpTaskModuleViewModel(
                Runtime,
                Texts,
                _connectionGameSharedState,
                RunAccountSwitchManualAsync),
            TaskModuleTypes.Fight => new FightTaskModuleViewModel(Runtime, Texts, ConfirmAllowUseStoneSaveAsync),
            TaskModuleTypes.Recruit => new RecruitTaskModuleViewModel(Runtime, Texts),
            TaskModuleTypes.Infrast => new InfrastModuleViewModel(Runtime, Texts),
            TaskModuleTypes.Mall => new MallModuleViewModel(Runtime, Texts),
            TaskModuleTypes.Award => new AwardModuleViewModel(Runtime, Texts),
            TaskModuleTypes.Roguelike => new RoguelikeModuleViewModel(Runtime, Texts),
            TaskModuleTypes.Reclamation => new ReclamationModuleViewModel(Runtime, Texts),
            TaskModuleTypes.SwitchTheme => new SwitchThemeModuleViewModel(Runtime, Texts),
            TaskModuleTypes.OperProgress => new OperProgressModuleViewModel(Runtime, Texts),
            TaskModuleTypes.DepotMaintain => new DepotMaintainModuleViewModel(Runtime, Texts),
            TaskModuleTypes.UserDataUpdate => new UserDataUpdateModuleViewModel(Runtime, Texts),
            TaskModuleTypes.SingleStep => new SingleStepModuleViewModel(Runtime, Texts),
            TaskModuleTypes.Custom => new CustomModuleViewModel(Runtime, Texts),
            _ => new CustomModuleViewModel(Runtime, Texts),
        };
    }

    private async Task BindTaskPanelAsync(TaskQueueTaskPanelViewModel panel, CancellationToken cancellationToken)
    {
        switch (panel.ModuleViewModel)
        {
            case StartUpTaskModuleViewModel startUp:
                await startUp.BindAsync(panel.TaskIndex, cancellationToken);
                break;
            case FightTaskModuleViewModel fight:
                await fight.BindAsync(panel.TaskIndex, cancellationToken);
                break;
            case RecruitTaskModuleViewModel recruit:
                await recruit.BindAsync(panel.TaskIndex, cancellationToken);
                break;
            case RoguelikeModuleViewModel roguelike:
                await roguelike.BindAsync(panel.TaskIndex, cancellationToken);
                break;
            case ReclamationModuleViewModel reclamation:
                await reclamation.BindAsync(panel.TaskIndex, cancellationToken);
                break;
            case CustomModuleViewModel custom:
                await custom.BindAsync(panel.TaskIndex, cancellationToken);
                break;
            case TaskModuleSettingsViewModelBase jsonModule:
                var paramsResult = await Runtime.TaskQueueFeatureService.GetTaskParamsAsync(panel.TaskIndex, cancellationToken);
                if (!paramsResult.Success || paramsResult.Value is null)
                {
                    LastErrorMessage = paramsResult.Message;
                    panel.ApplyLoadError(paramsResult.Message);
                    return;
                }

                await jsonModule.BindAsync(panel.TaskIndex, paramsResult.Value, cancellationToken);
                break;
        }
    }

    private async Task RefreshTaskPanelValidationSummaryAsync(
        TaskQueueTaskPanelViewModel panel,
        CancellationToken cancellationToken)
    {
        var result = await Runtime.TaskQueueFeatureService.ValidateTaskAsync(panel.TaskIndex, cancellationToken);
        if (!result.Success || result.Value is null)
        {
            panel.ApplyValidationLoadFailure(Texts, result.Message);
            LastErrorMessage = result.Message;
            return;
        }

        panel.ClearLoadError();
        panel.ApplyValidationReport(result.Value, Texts);
        if (ReferenceEquals(panel, SelectedTaskPanel))
        {
            ProjectSelectedTaskValidationSummary();
        }
    }

    private async void OnTaskPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is TaskQueueItemViewModel task
            && ReferenceEquals(task, SelectedTask)
            && (string.Equals(e.PropertyName, nameof(TaskQueueItemViewModel.DisplayName), StringComparison.Ordinal)
                || string.Equals(e.PropertyName, nameof(TaskQueueItemViewModel.Name), StringComparison.Ordinal)))
        {
            OnPropertyChanged(nameof(TaskConfigTitleText));
        }

        if (!string.Equals(e.PropertyName, nameof(TaskQueueItemViewModel.IsEnabled), StringComparison.Ordinal))
        {
            return;
        }

        if (sender is not TaskQueueItemViewModel changedTask || _suppressTaskEnabledSync)
        {
            return;
        }

        try
        {
            await PersistTaskEnabledStateAsync(changedTask);
        }
        catch (Exception ex)
        {
            await RecordUnhandledExceptionAsync(
                "TaskQueue.SetTaskEnabled",
                ex,
                UiErrorCode.UiOperationFailed,
                "Failed to persist task enabled state.");
        }
    }

    private async Task PersistTaskEnabledStateAsync(TaskQueueItemViewModel task, CancellationToken cancellationToken = default)
    {
        var desiredEnabled = task.IsEnabled;
        var revertEnabled = desiredEnabled is null ? (bool?)false : !desiredEnabled.Value;
        await PersistTaskEnabledStateAsync(task, revertEnabled, cancellationToken);
    }

    private async Task PersistTaskEnabledStateAsync(TaskQueueItemViewModel task, bool? revertEnabled, CancellationToken cancellationToken = default)
    {
        var desiredEnabled = task.IsEnabled;
        if (!await EnsureEditableAsync("TaskQueue.SetTaskEnabled", cancellationToken))
        {
            _suppressTaskEnabledSync = true;
            try
            {
                task.IsEnabled = revertEnabled;
            }
            finally
            {
                _suppressTaskEnabledSync = false;
            }

            return;
        }

        var index = Tasks.IndexOf(task);
        if (index < 0)
        {
            return;
        }

        await _queueMutationLock.WaitAsync(cancellationToken);
        try
        {
            await WaitForPendingBindingAsync(cancellationToken);
            if (!await SaveBoundTaskModulesAsync(cancellationToken))
            {
                _suppressTaskEnabledSync = true;
                try
                {
                    task.IsEnabled = revertEnabled;
                }
                finally
                {
                    _suppressTaskEnabledSync = false;
                }
                return;
            }

            var result = await Runtime.TaskQueueFeatureService.SetTaskEnabledAsync(index, desiredEnabled, cancellationToken);
            if (!await ApplyResultAsync(result, "TaskQueue.SetTaskEnabled", cancellationToken))
            {
                _suppressTaskEnabledSync = true;
                try
                {
                    task.IsEnabled = revertEnabled;
                }
                finally
                {
                    _suppressTaskEnabledSync = false;
                }
            }
            else
            {
                RegisterTaskQueueSavePending();
            }
        }
        finally
        {
            _queueMutationLock.Release();
        }
    }

    public async Task ToggleTaskEnabledOneShotAsync(TaskQueueItemViewModel task, CancellationToken cancellationToken = default)
    {
        var previousEnabled = task.IsEnabled;
        var nextEnabled = TaskQueueEnabledState.ToggleOneShotValue(previousEnabled);
        _suppressTaskEnabledSync = true;
        try
        {
            task.IsEnabled = nextEnabled;
        }
        finally
        {
            _suppressTaskEnabledSync = false;
        }

        await PersistTaskEnabledStateAsync(task, previousEnabled, cancellationToken);
    }

    public async Task AddTaskAsync(string? taskType = null, CancellationToken cancellationToken = default)
    {
        var normalizedTaskType = TaskModuleTypes.Normalize(taskType ?? SelectedTaskModuleOption?.Type ?? SelectedTaskModule);
        var taskName = ResolveModuleDisplayName(normalizedTaskType);
        await ExecuteQueueMutationAsync(
            "TaskQueue.AddTask",
            ct => Runtime.TaskQueueFeatureService.AddTaskAsync(normalizedTaskType, taskName, true, ct),
            resetBindingsBeforeReload: true,
            onSuccessAsync: async ct =>
            {
                _ = Runtime.AchievementTrackerService.Unlock("QueueExpansion");
                if (string.Equals(normalizedTaskType, TaskModuleTypes.Custom, StringComparison.OrdinalIgnoreCase))
                {
                    _ = Runtime.AchievementTrackerService.Unlock("MasterDirector");
                }

                await SelectTaskByIndexAsync(Tasks.Count - 1, ct);
            },
            cancellationToken: cancellationToken);
    }

    public async Task RemoveSelectedTaskAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedTask is null)
        {
            LastErrorMessage = Texts["TaskQueue.Error.SelectTaskToRemove"];
            return;
        }

        var index = Tasks.IndexOf(SelectedTask);
        if (index < 0)
        {
            LastErrorMessage = Texts["TaskQueue.Error.SelectTaskToRemove"];
            return;
        }

        await ExecuteQueueMutationAsync(
            "TaskQueue.RemoveTask",
            ct => Runtime.TaskQueueFeatureService.RemoveTaskAsync(index, ct),
            resetBindingsBeforeReload: true,
            onSuccessAsync: async ct =>
            {
                _ = Runtime.AchievementTrackerService.Unlock("QueueSimplifier");
                if (Tasks.Count > 0)
                {
                    await SelectTaskByIndexAsync(Math.Min(index, Tasks.Count - 1), ct);
                }
                else
                {
                    SelectedTask = null;
                }
            },
            cancellationToken: cancellationToken);
    }

    public async Task RemoveSelectedTaskWithConfirmationAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedTask is null)
        {
            await RemoveSelectedTaskAsync(cancellationToken);
            return;
        }

        var task = SelectedTask;
        var request = new WarningConfirmDialogRequest(
            RootTexts.GetOrDefault("TaskQueue.Root.DeleteConfirmTitle", "Delete task"),
            string.Format(RootTexts.GetOrDefault("TaskQueue.Root.DeleteConfirmMessage", "Delete task \"{0}\"?"), task.Name),
            ConfirmText: TaskMenuDeleteText,
            CancelText: RootTexts.GetOrDefault("Dialog.Common.Cancel", "Cancel"));
        var result = await _dialogService.ShowWarningConfirmAsync(request, "TaskQueue.RemoveTask.Dialog", cancellationToken);
        if (result.Return == DialogReturnSemantic.Confirm)
        {
            await RemoveSelectedTaskAsync(cancellationToken);
        }
    }

    public async Task RenameSelectedTaskAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedTask is null)
        {
            LastErrorMessage = Texts["TaskQueue.Error.SelectTaskToRename"];
            return;
        }

        var index = Tasks.IndexOf(SelectedTask);
        if (index < 0)
        {
            LastErrorMessage = Texts["TaskQueue.Error.SelectTaskToRename"];
            return;
        }

        await ExecuteQueueMutationAsync(
            "TaskQueue.RenameTask",
            ct => Runtime.TaskQueueFeatureService.RenameTaskAsync(index, RenameTargetName, ct),
            cancellationToken: cancellationToken);
    }

    public async Task RenameSelectedTaskWithDialogAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedTask is null)
        {
            LastErrorMessage = Texts["TaskQueue.Error.SelectTaskToRename"];
            return;
        }

        var index = Tasks.IndexOf(SelectedTask);
        if (index < 0)
        {
            LastErrorMessage = Texts["TaskQueue.Error.SelectTaskToRename"];
            return;
        }

        var chrome = CreateTaskQueueDialogChrome(
            texts => new DialogChromeSnapshot(
                title: string.Format(
                    texts.GetOrDefault("TaskQueue.Root.RenameDialogTitle", "Rename Task {0}"),
                    index + 1),
                confirmText: texts.GetOrDefault("TaskQueue.Root.RenameDialogConfirm", "Confirm"),
                cancelText: texts.GetOrDefault("TaskQueue.Root.RenameDialogCancel", "Cancel"),
                namedTexts: DialogTextCatalog.CreateNamedTexts(
                    (DialogTextCatalog.ChromeKeys.Prompt, texts.GetOrDefault("TaskQueue.Root.RenameDialogPrompt", "Rename task")))));
        var chromeSnapshot = chrome.GetSnapshot();
        var request = new TextDialogRequest(
            Title: chromeSnapshot.Title,
            Prompt: chromeSnapshot.GetNamedTextOrDefault(
                DialogTextCatalog.ChromeKeys.Prompt,
                RootTexts.GetOrDefault("TaskQueue.Root.RenameDialogPrompt", "Rename task")),
            DefaultText: SelectedTask.Name,
            MultiLine: false,
            ConfirmText: chromeSnapshot.ConfirmText ?? RootTexts.GetOrDefault("TaskQueue.Root.RenameDialogConfirm", "Confirm"),
            CancelText: chromeSnapshot.CancelText ?? RootTexts.GetOrDefault("TaskQueue.Root.RenameDialogCancel", "Cancel"),
            Chrome: chrome);
        var dialogResult = await _dialogService.ShowTextAsync(request, "TaskQueue.RenameTask.Dialog", cancellationToken);
        if (dialogResult.Return == DialogReturnSemantic.Confirm && dialogResult.Payload is not null)
        {
            var nextName = (dialogResult.Payload.Text ?? string.Empty).Trim();
            if (nextName.Length == 0)
            {
                LastErrorMessage = Texts.GetOrDefault("TaskQueue.Error.TaskNameMissingShort", "Task name cannot be empty.");
                return;
            }

            RenameTargetName = nextName;
            await RenameSelectedTaskAsync(cancellationToken);
            return;
        }

        StatusMessage = dialogResult.Return == DialogReturnSemantic.Cancel
            ? RootTexts.GetOrDefault("TaskQueue.Root.RenameDialogCancelStatus", "Rename cancelled.")
            : RootTexts.GetOrDefault("TaskQueue.Root.RenameDialogClosedStatus", "Rename dialog closed.");
    }

    public async Task MoveSelectedTaskAsync(int delta, CancellationToken cancellationToken = default)
    {
        if (SelectedTask is null)
        {
            LastErrorMessage = Texts["TaskQueue.Error.SelectTaskToMove"];
            return;
        }

        var from = Tasks.IndexOf(SelectedTask);
        if (from < 0)
        {
            return;
        }

        await MoveSelectedTaskToAsync(from + delta, cancellationToken);
    }

    public async Task MoveSelectedTaskToAsync(int targetIndex, CancellationToken cancellationToken = default)
    {
        if (SelectedTask is null)
        {
            LastErrorMessage = Texts["TaskQueue.Error.SelectTaskToMove"];
            return;
        }

        var from = Tasks.IndexOf(SelectedTask);
        var to = Math.Clamp(targetIndex, 0, Tasks.Count - 1);
        if (from < 0 || from == to)
        {
            return;
        }

        if (!await EnsureEditableAsync("TaskQueue.MoveTask", cancellationToken))
        {
            return;
        }

        await _queueMutationLock.WaitAsync(cancellationToken);
        try
        {
            await WaitForPendingBindingAsync(cancellationToken);
            if (!await SaveBoundTaskModulesAsync(cancellationToken))
            {
                return;
            }

            var result = await Runtime.TaskQueueFeatureService.MoveTaskAsync(from, to, cancellationToken);
            if (!await ApplyResultAsync(result, "TaskQueue.MoveTask", cancellationToken))
            {
                return;
            }

            _ = Runtime.AchievementTrackerService.Unlock("SortingMaster");
            ApplyLocalTaskMove(from, to);
            RegisterTaskQueueSavePending();

            if (SelectedTaskPanel is not null)
            {
                await RefreshTaskPanelValidationSummaryAsync(SelectedTaskPanel, cancellationToken);
            }
        }
        finally
        {
            _queueMutationLock.Release();
        }
    }

    private void ApplyLocalTaskMove(int from, int to)
    {
        if (from < 0 || to < 0 || from >= Tasks.Count || to >= Tasks.Count || from == to)
        {
            return;
        }

        Tasks.Move(from, to);

        if (from < TaskPanels.Count && to < TaskPanels.Count)
        {
            TaskPanels.Move(from, to);
            for (var index = 0; index < TaskPanels.Count; index++)
            {
                TaskPanels[index].RebindTaskIndex(index);
            }
        }

        RememberSelectedTaskIndex();
        UpdateSelectedTaskPanel();
        RaiseSelectedTaskProjectionChanged();
    }

    public async Task SelectAllAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await ExecuteTaskEnabledBatchAsync(
            "TaskQueue.SelectAll",
            ct => Runtime.TaskQueueFeatureService.SetAllTasksEnabledAsync(enabled, ct),
            _ => enabled,
            skipExcludedTaskTypes: enabled,
            cancellationToken: cancellationToken);
    }

    public async Task InverseSelectionAsync(CancellationToken cancellationToken = default)
    {
        await ExecuteTaskEnabledBatchAsync(
            "TaskQueue.InverseSelection",
            ct => Runtime.TaskQueueFeatureService.InvertTasksEnabledAsync(ct),
            current => !(current ?? true),
            skipExcludedTaskTypes: true,
            cancellationToken: cancellationToken);
    }

    private async Task<bool> ExecuteTaskEnabledBatchAsync(
        string scope,
        Func<CancellationToken, Task<UiOperationResult>> mutationAsync,
        Func<bool?, bool> resolveEnabled,
        bool skipExcludedTaskTypes,
        CancellationToken cancellationToken = default)
    {
        if (!await EnsureEditableAsync(scope, cancellationToken))
        {
            return false;
        }

        await _queueMutationLock.WaitAsync(cancellationToken);
        try
        {
            var result = await mutationAsync(cancellationToken);
            if (!await ApplyResultAsync(result, scope, cancellationToken))
            {
                return false;
            }

            ApplyLocalTaskEnabledBatch(resolveEnabled, skipExcludedTaskTypes);
            RegisterTaskQueueSavePending();
            return true;
        }
        finally
        {
            _queueMutationLock.Release();
        }
    }

    private void ApplyLocalTaskEnabledBatch(Func<bool?, bool> resolveEnabled, bool skipExcludedTaskTypes)
    {
        _suppressTaskEnabledSync = true;
        try
        {
            foreach (var task in Tasks)
            {
                if (skipExcludedTaskTypes && IsSkippedTaskType(task.Type))
                {
                    continue;
                }

                var next = resolveEnabled(task.IsEnabled);
                if (task.IsEnabled != next)
                {
                    task.IsEnabled = next;
                }
            }
        }
        finally
        {
            _suppressTaskEnabledSync = false;
        }
    }

    private static bool IsSkippedTaskType(string taskType)
    {
        var normalizedType = TaskModuleTypes.Normalize(taskType);
        return string.Equals(normalizedType, TaskModuleTypes.Roguelike, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedType, TaskModuleTypes.Reclamation, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedType, TaskModuleTypes.Custom, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyLocalOneShotTaskEnabledReset()
    {
        ApplyLocalOneShotTaskEnabledReset(TaskQueueEnabledState.ResetOneShotValue(Runtime.ConfigurationService.CurrentConfig));
    }

    private void ApplyLocalOneShotTaskEnabledReset(bool resetValue)
    {
        _suppressTaskEnabledSync = true;
        try
        {
            foreach (var task in Tasks)
            {
                if (task.IsEnabled is null)
                {
                    task.IsEnabled = resetValue;
                    RefreshTaskItemLocalization(task);
                }
            }
        }
        finally
        {
            _suppressTaskEnabledSync = false;
        }
    }

    private async Task ConsumeCompletedOneShotTaskEnabledStatesAsync()
    {
        CoreResult<int> result;
        try
        {
            result = await Runtime.TaskQueueFeatureService.ConsumeCompletedOneShotTaskEnabledStatesAsync();
        }
        catch (Exception ex)
        {
            await RecordErrorAsync(
                "TaskQueue.OneShotReset",
                "Failed to consume one-shot task enabled states after task queue completion.",
                ex);
            return;
        }

        if (!result.Success)
        {
            await RecordErrorAsync(
                "TaskQueue.OneShotReset",
                result.Error?.Message ?? "Failed to consume one-shot task enabled states after task queue completion.");
            return;
        }

        if (result.Value > 0)
        {
            ApplyLocalOneShotTaskEnabledReset();
        }
    }

    public async Task ExecuteBatchActionAsync(CancellationToken cancellationToken = default)
    {
        if (SelectionBatchMode == SelectionBatchMode.Inverse)
        {
            await InverseSelectionAsync(cancellationToken);
            return;
        }

        await SelectAllAsync(false, cancellationToken);
    }

    public async Task ToggleSelectionBatchModeAsync(CancellationToken cancellationToken = default)
    {
        if (!ShowBatchModeToggle)
        {
            return;
        }

        SelectionBatchMode = SelectionBatchMode == SelectionBatchMode.Inverse
            ? SelectionBatchMode.Clear
            : SelectionBatchMode.Inverse;
        await PersistSelectionBatchModeAsync(cancellationToken);
    }

    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        if (!await EnsureEditableAsync("TaskQueue.Save", cancellationToken))
        {
            return;
        }

        if (!await SaveBoundTaskModulesAsync(cancellationToken))
        {
            return;
        }

        _ = await SaveTaskQueueTrackedAsync(cancellationToken);
    }

    private async Task<bool> SeedDefaultTaskQueueAsync(CancellationToken cancellationToken)
    {
        foreach (var moduleType in WpfDefaultTaskOrder)
        {
            var addResult = await Runtime.TaskQueueFeatureService.AddTaskAsync(
                moduleType,
                ResolveModuleDisplayName(moduleType),
                enabled: true,
                cancellationToken);
            if (!await ApplyResultAsync(addResult, "TaskQueue.SeedDefaults.Add", cancellationToken))
            {
                return false;
            }
        }

        return await SaveTaskQueueTrackedAsync(cancellationToken, "TaskQueue.SeedDefaults.Save");
    }

    private bool IsSelectedTaskType(string moduleType)
    {
        return SelectedTask is not null
            && string.Equals(
                TaskModuleTypes.Normalize(SelectedTask.Type),
                moduleType,
                StringComparison.OrdinalIgnoreCase);
    }

    private TModule? ResolveModuleForProjection<TModule>()
        where TModule : class
    {
        if (SelectedTaskPanel?.ModuleViewModel is TModule selectedModule)
        {
            return selectedModule;
        }

        return TaskPanels
            .Select(static panel => panel.ModuleViewModel)
            .OfType<TModule>()
            .FirstOrDefault();
    }

    private void UpdateSelectedTaskPanel()
    {
        var next = SelectedTask is null
            ? null
            : TaskPanels.FirstOrDefault(panel => ReferenceEquals(panel.Task, SelectedTask));

        foreach (var panel in TaskPanels)
        {
            panel.IsSelected = ReferenceEquals(panel, next) && !IsPostActionPanelSelected;
        }

        SelectedTaskPanel = next;
    }

    private void RaiseModuleProjectionPropertiesChanged()
    {
        OnPropertyChanged(nameof(StartUpModule));
        OnPropertyChanged(nameof(FightModule));
        OnPropertyChanged(nameof(RecruitModule));
        OnPropertyChanged(nameof(InfrastModule));
        OnPropertyChanged(nameof(MallModule));
        OnPropertyChanged(nameof(AwardModule));
        OnPropertyChanged(nameof(RoguelikeModule));
        OnPropertyChanged(nameof(ReclamationModule));
        OnPropertyChanged(nameof(SwitchThemeModule));
        OnPropertyChanged(nameof(OperProgressModule));
        OnPropertyChanged(nameof(DepotMaintainModule));
        OnPropertyChanged(nameof(UserDataUpdateModule));
        OnPropertyChanged(nameof(SingleStepModule));
        OnPropertyChanged(nameof(CustomModule));
    }

    private void RaiseSelectedTaskProjectionChanged()
    {
        OnPropertyChanged(nameof(IsNoTaskSelected));
        OnPropertyChanged(nameof(ShowTaskConfigHint));
        OnPropertyChanged(nameof(TaskConfigTitleText));
        OnPropertyChanged(nameof(IsStartUpTaskSelected));
        OnPropertyChanged(nameof(IsFightTaskSelected));
        OnPropertyChanged(nameof(IsRecruitTaskSelected));
        OnPropertyChanged(nameof(IsInfrastTaskSelected));
        OnPropertyChanged(nameof(IsMallTaskSelected));
        OnPropertyChanged(nameof(IsAwardTaskSelected));
        OnPropertyChanged(nameof(IsRoguelikeTaskSelected));
        OnPropertyChanged(nameof(IsReclamationTaskSelected));
        OnPropertyChanged(nameof(IsSwitchThemeTaskSelected));
        OnPropertyChanged(nameof(IsOperProgressTaskSelected));
        OnPropertyChanged(nameof(IsDepotMaintainTaskSelected));
        OnPropertyChanged(nameof(IsUserDataUpdateTaskSelected));
        OnPropertyChanged(nameof(IsSingleStepTaskSelected));
        OnPropertyChanged(nameof(IsCustomTaskSelected));
        OnPropertyChanged(nameof(IsPostActionTaskSelected));
        OnPropertyChanged(nameof(ShowPostActionSettingsPanel));
        OnPropertyChanged(nameof(SelectedTaskPanel));
        OnPropertyChanged(nameof(SelectedTaskSettingsViewModel));
        OnPropertyChanged(nameof(CanUseAdvancedSettings));
        OnPropertyChanged(nameof(ShowSettingsModeSwitch));
    }

    private void ResetSelectedTaskSettingsHost()
    {
        if (_selectedTaskSettingsHostResetPending)
        {
            return;
        }

        _selectedTaskSettingsHostResetPending = true;
        OnPropertyChanged(nameof(SelectedTaskSettingsViewModel));
        Dispatcher.UIThread.Post(() =>
        {
            _selectedTaskSettingsHostResetPending = false;
            OnPropertyChanged(nameof(SelectedTaskSettingsViewModel));
        });
    }

    private void ResetSettingsModeForSelectedTask()
    {
        SetAdvancedSettingsSelected(false);
    }

    private void SetAdvancedSettingsSelected(bool selected)
    {
        var normalized = selected && CanUseAdvancedSettings;
        var changed = SetProperty(ref _isAdvancedSettingsSelected, normalized, nameof(IsAdvancedSettingsSelected));
        if (changed)
        {
            OnPropertyChanged(nameof(IsGeneralSettingsSelected));
        }

        ApplySettingsModeToTaskModules();
    }

    private void ApplySettingsModeToTaskModules()
    {
        _fallbackStartUpModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackFightModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackRecruitModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackInfrastModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackMallModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackAwardModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackRoguelikeModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackReclamationModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackSwitchThemeModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackOperProgressModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackDepotMaintainModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackUserDataUpdateModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackSingleStepModule.IsAdvancedMode = _isAdvancedSettingsSelected;
        _fallbackCustomModule.IsAdvancedMode = _isAdvancedSettingsSelected;

        foreach (var panel in TaskPanels)
        {
            panel.Module.IsAdvancedMode = _isAdvancedSettingsSelected;
        }
    }

    private void OnTypedModulePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressModuleAutoSave || !CanEdit || string.IsNullOrWhiteSpace(e.PropertyName))
        {
            return;
        }

        var shouldSave = sender switch
        {
            StartUpTaskModuleViewModel startUp => startUp.IsDirty,
            FightTaskModuleViewModel fight => fight.IsDirty,
            RecruitTaskModuleViewModel recruit => recruit.IsDirty,
            RoguelikeModuleViewModel roguelike => roguelike.IsDirty,
            ReclamationModuleViewModel reclamation => reclamation.IsDirty,
            CustomModuleViewModel custom => custom.IsDirty,
            _ => false,
        };
        if (!shouldSave
            || string.Equals(e.PropertyName, nameof(StartUpTaskModuleViewModel.StatusMessage), StringComparison.Ordinal)
            || string.Equals(e.PropertyName, nameof(StartUpTaskModuleViewModel.LastErrorMessage), StringComparison.Ordinal)
            || string.Equals(e.PropertyName, nameof(StartUpTaskModuleViewModel.IsTaskBound), StringComparison.Ordinal)
            || string.Equals(e.PropertyName, nameof(StartUpTaskModuleViewModel.IsDirty), StringComparison.Ordinal)
            || string.Equals(e.PropertyName, nameof(StartUpTaskModuleViewModel.HasValidationIssues), StringComparison.Ordinal))
        {
            return;
        }

        ScheduleTypedModuleAutoSave();
    }

    private void ScheduleTypedModuleAutoSave()
    {
        lock (_moduleAutoSaveGate)
        {
            ConfigurationSaveTracker.Instance.MarkPending(
                "TaskQueue.TypedModules",
                ResolveTypedModulesSaveDisplayName(),
                "TaskQueue.TypedModules.Flush",
                Runtime.DiagnosticsService,
                SaveBoundTaskModulesAsync);
            _moduleAutoSaveCts?.Cancel();
            _moduleAutoSaveCts?.Dispose();
            _moduleAutoSaveCts = new CancellationTokenSource();
            _ = PersistTypedModulesDebouncedAsync(_moduleAutoSaveCts.Token);
        }
    }

    private async Task PersistTypedModulesDebouncedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TaskQueueAutoSaveDelay, cancellationToken);
            await _queueMutationLock.WaitAsync(cancellationToken);
            try
            {
                await WaitForPendingBindingAsync(cancellationToken);
                if (!CanEdit)
                {
                    return;
                }

                _suppressModuleAutoSave = true;
                _ = await SaveTypedModulesTrackedAsync(cancellationToken);
            }
            finally
            {
                _suppressModuleAutoSave = false;
                _queueMutationLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Debounced autosave canceled by newer edits.
        }
        catch (Exception ex)
        {
            await RecordUnhandledExceptionAsync(
                "TaskQueue.AutoSave",
                ex,
                UiErrorCode.TaskParamFlushFailed,
                "TaskQueue autosave failed.");
        }
    }

    private async Task StopActiveSessionOperationAsync(CancellationToken cancellationToken)
    {
        if (_isStoppingExternalSessionActivity)
        {
            return;
        }

        if (_stopActiveSessionOperationAsync is null && IsRunOwnedByAnotherFeature)
        {
            var owner = Runtime.SessionService.CurrentRunOwner;
            if (!string.IsNullOrWhiteSpace(owner) && _stopRunOwnerAsync is not null)
            {
                await _stopRunOwnerAsync(owner, cancellationToken);
                return;
            }
        }

        if (_stopActiveSessionOperationAsync is null)
        {
            LastErrorMessage = BuildSessionActivityBlockedMessage("Start");
            await RecordFailedResultAsync(
                "TaskQueue.Stop.SessionActivity",
                UiOperationResult.Fail(UiErrorCode.OperationAlreadyRunning, LastErrorMessage),
                cancellationToken);
            return;
        }

        SetStoppingExternalSessionActivity(true);
        try
        {
            await _stopActiveSessionOperationAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await RecordUnhandledExceptionAsync(
                "TaskQueue.Stop.SessionActivity",
                ex,
                UiErrorCode.OperationAlreadyRunning,
                "Failed to stop the active session operation.");
        }
        finally
        {
            SetStoppingExternalSessionActivity(false);
        }
    }

    private void SetStoppingExternalSessionActivity(bool value)
    {
        if (_isStoppingExternalSessionActivity == value)
        {
            return;
        }

        _isStoppingExternalSessionActivity = value;
        OnPropertyChanged(nameof(CanToggleRun));
        OnPropertyChanged(nameof(RunButtonText));
    }

    public async Task ToggleRunAsync(CancellationToken cancellationToken = default)
    {
        CurrentSessionState = Runtime.SessionService.CurrentState;
        if (CurrentSessionState == SessionState.Stopping)
        {
            return;
        }

        if (_isStartRequestActive)
        {
            await StopStartRequestAsync(cancellationToken);
            return;
        }

        // A run owned by another feature stops directly through its owner. When a pending
        // core-queue cleanup flag is also set, the run-owner dialog must decide instead, so
        // the cleanup cannot bypass the confirmation below.
        if (IsExternalSessionActivityActive && (!IsRunOwnedByAnotherFeature || !_isCoreQueueCleanupRequired))
        {
            await StopActiveSessionOperationAsync(cancellationToken);
            return;
        }

        if (CurrentSessionState is SessionState.Running or SessionState.Stopping)
        {
            // Route by run ownership instead of IsOwnRunActive: a pending core-queue
            // cleanup flag also marks the run as "own", but it must not let a click
            // bypass the run-owner confirmation dialog (or silently stop another
            // feature's run) while that feature owns the running session.
            if (IsRunOwnedByAnotherFeature)
            {
                await ShowRunOwnerDialogAsync(cancellationToken);
                return;
            }

            await StopAsync(cancellationToken);
            return;
        }

        if (_isCoreQueueCleanupRequired)
        {
            await StopStartRequestAsync(cancellationToken);
            return;
        }

        await StartAsync(cancellationToken);
    }

    private async Task ShowRunOwnerDialogAsync(CancellationToken cancellationToken)
    {
        var owner = Runtime.SessionService.CurrentRunOwner;
        if (string.IsNullOrWhiteSpace(owner))
        {
            owner = TaskQueueRunOwner;
        }

        // The dialog is the TaskQueue start gate, not the Toolbox/Copilot one, so it
        // owns its own title, wording and buttons and never shows the raw run owner id.
        var ownerDisplayName = Runtime.SessionService.CurrentRunOwnerDisplayName;
        var message = BuildRunOwnerBlockedDialogMessage(RootTexts, owner, ownerDisplayName);

        var chrome = CreateRunOwnerDialogChrome(RootTexts.Language, owner, ownerDisplayName);
        var snapshot = chrome.GetSnapshot(RootTexts.Language);
        var request = new WarningConfirmDialogRequest(
            Title: snapshot.Title,
            Message: snapshot.GetNamedTextOrDefault(DialogTextCatalog.ChromeKeys.Prompt, message),
            ConfirmText: snapshot.ConfirmText ?? DialogTextCatalog.WarningDialogConfirmButton(RootTexts.Language),
            CancelText: snapshot.CancelText ?? RootTexts.GetOrDefault(
                "TaskQueue.RunOwnerBlockedDialog.StopButton",
                "Stop current task"),
            Language: RootTexts.Language,
            Chrome: chrome);

        var result = await _dialogService.ShowWarningConfirmAsync(request, "TaskQueue.RunOwnerBlocked.Dialog", cancellationToken);
        if (result.Return != DialogReturnSemantic.Cancel)
        {
            return;
        }

        if (_stopRunOwnerAsync is not null)
        {
            await _stopRunOwnerAsync(owner, cancellationToken);
            CurrentSessionState = Runtime.SessionService.CurrentState;
            return;
        }

        if (Runtime.SessionService.IsRunOwner(TaskQueueRunOwner))
        {
            await StopAsync(cancellationToken);
        }
    }

    private static DialogChromeCatalog CreateRunOwnerDialogChrome(
        string language,
        string owner,
        string? ownerDisplayName)
    {
        return DialogTextCatalog.CreateCatalog(
            language,
            nextLanguage =>
            {
                var texts = new RootLocalizationTextMap("Root.Localization.TaskQueue")
                {
                    Language = nextLanguage,
                };
                var title = texts.GetOrDefault("TaskQueue.RunOwnerBlockedDialog.Title", "Task start blocked");
                return new DialogChromeSnapshot(
                    title: title,
                    confirmText: texts.GetOrDefault("TaskQueue.RunOwnerBlockedDialog.ConfirmButton", "Cancel"),
                    cancelText: texts.GetOrDefault("TaskQueue.RunOwnerBlockedDialog.StopButton", "Stop current task"),
                    namedTexts: DialogTextCatalog.CreateNamedTexts(
                        (DialogTextCatalog.ChromeKeys.SectionTitle, title),
                        (DialogTextCatalog.ChromeKeys.DetailsButton, texts.GetOrDefault(
                            "TaskQueue.RunOwnerBlockedDialog.DetailsButton",
                            DialogTextCatalog.WarningDialogDetailsButton(nextLanguage))),
                        (DialogTextCatalog.ChromeKeys.Prompt, BuildRunOwnerBlockedDialogMessage(
                            texts,
                            owner,
                            ownerDisplayName))));
            });
    }

    private static string BuildRunOwnerBlockedDialogMessage(
        RootLocalizationTextMap texts,
        string owner,
        string? ownerDisplayName)
    {
        var displayName = ResolveRunOwnerBlockedDialogOwnerName(texts, owner, ownerDisplayName);
        if (displayName is null)
        {
            // An owner this page does not know about falls back to a generic
            // sentence instead of exposing the internal owner id.
            return texts.GetOrDefault(
                "TaskQueue.RunOwnerBlockedDialog.Message.Unknown",
                "Another feature is still running. Stop the current task before starting tasks.");
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            texts.GetOrDefault(
                "TaskQueue.RunOwnerBlockedDialog.Message",
                "{0} is still running. Stop the current task before starting tasks."),
            displayName);
    }

    private static string? ResolveRunOwnerBlockedDialogOwnerName(
        RootLocalizationTextMap texts,
        string owner,
        string? ownerDisplayName)
    {
        if (!string.IsNullOrWhiteSpace(ownerDisplayName)
            && !string.Equals(ownerDisplayName.Trim(), owner, StringComparison.Ordinal))
        {
            // Toolbox registers the human readable tool name as the run owner display
            // name, so an explicit display name already is a user facing name.
            return ownerDisplayName.Trim();
        }

        var ownerNameKey = owner switch
        {
            TaskQueueRunOwner => "TaskQueue.RunOwnerBlockedDialog.Owner.TaskQueue",
            CopilotRunOwnerId => "TaskQueue.RunOwnerBlockedDialog.Owner.Copilot",
            ToolboxRunOwnerId => "TaskQueue.RunOwnerBlockedDialog.Owner.Toolbox",
            WebApiRunOwnerId => "TaskQueue.RunOwnerBlockedDialog.Owner.WebApi",
            _ => null,
        };

        if (ownerNameKey is null)
        {
            return null;
        }

        return texts.GetOrDefault(
            ownerNameKey,
            owner switch
            {
                TaskQueueRunOwner => "Farming",
                CopilotRunOwnerId => "Copilot",
                ToolboxRunOwnerId => "Toolbox",
                _ => "Web API",
            });
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
        => StartAsyncCore(null, cancellationToken);

    internal Task StartAsyncUnderExclusiveSessionOperationAsync(
        IDisposable exclusiveSessionOperationLease,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exclusiveSessionOperationLease);
        return StartAsyncCore(exclusiveSessionOperationLease, cancellationToken);
    }

    /// <summary>
    /// WPF parity (Bootstrapper.TryGetTaskBlockReason, a413ff2cfd/2e0ff15edd/43965095df):
    /// every task start entry shares one gate with a fixed priority — resource broken &gt;
    /// restart required &gt; core not initialized. The gate also records the diagnostic reason
    /// so a blocked start is never silent.
    /// </summary>
    /// <param name="scope">Diagnostic scope of the entry being blocked.</param>
    /// <param name="block">Localized block reason and error code.</param>
    /// <returns><see langword="true"/> when the entry must not start a run.</returns>
    private bool TryGetTaskStartBlock(string scope, out TaskStartBlock block)
    {
        // MAAUnified 的 Core 预热由启动入口自身触发（延迟预热），因此 ｢内核未初始化｣ 交给
        // EnsureCoreReadyAsync 处理；资源破损 / 需重启仍是硬拦截。
        var current = Runtime.TryGetTaskStartBlock(
            scope,
            coreWarmupAvailable: _ensureCoreReadyForExecutionAsync is not null);
        if (current is null)
        {
            block = default;
            return false;
        }

        block = current.Value;
        LastErrorMessage = block.Message;
        AppendStartFailureLog(block.Message);
        return true;
    }

    private async Task StartAsyncCore(
        IDisposable? exclusiveSessionOperationLease,
        CancellationToken cancellationToken)
    {
        if (TryGetTaskStartBlock("TaskQueue.Start", out var startBlock))
        {
            await RecordFailedResultAsync(
                "TaskQueue.Start." + startBlock.Kind,
                UiOperationResult.Fail(startBlock.ErrorCode, startBlock.Message),
                cancellationToken);
            return;
        }

        if (exclusiveSessionOperationLease is not null
            && !_connectionGameSharedState.IsExclusiveSessionOperationLease(exclusiveSessionOperationLease))
        {
            LastErrorMessage = BuildSessionActivityBlockedMessage("Start");
            await RecordFailedResultAsync(
                "TaskQueue.Start.SessionActivity",
                UiOperationResult.Fail(UiErrorCode.OperationAlreadyRunning, LastErrorMessage),
                cancellationToken);
            return;
        }

        if (exclusiveSessionOperationLease is null && _connectionGameSharedState.IsSessionOperationActive)
        {
            LastErrorMessage = BuildSessionActivityBlockedMessage("Start");
            await RecordFailedResultAsync(
                "TaskQueue.Start.SessionActivity",
                UiOperationResult.Fail(UiErrorCode.OperationAlreadyRunning, LastErrorMessage),
                cancellationToken);
            return;
        }

        await _runTransitionLock.WaitAsync(cancellationToken);
        var ownsTaskStartActivity = exclusiveSessionOperationLease is null;
        if (ownsTaskStartActivity)
        {
            _connectionGameSharedState.TryBeginTaskStartRequest();
        }

        var runTransitionLockHeld = true;
        CancellationTokenSource? startRequestCts = null;
        RunOwnershipLease runLease = default;
        try
        {
            if (!Runtime.SessionService.TryAcquireRun(TaskQueueRunOwner, out runLease, out var currentOwner))
            {
                var owner = string.IsNullOrWhiteSpace(currentOwner) ? "Unknown" : currentOwner;
                var message = $"TaskQueue start blocked by active run owner `{owner}`.";
                LastErrorMessage = message;
                AppendStartFailureLog(LastErrorMessage);
                await RecordFailedResultAsync(
                    "TaskQueue.Start.RunOwner",
                    UiOperationResult.Fail(UiErrorCode.TaskQueueEditBlocked, message),
                    cancellationToken);
                // Release the transition lock before showing the run-owner dialog: confirming
                // "stop current task" routes back into StopAsync (directly or via the shell's
                // stopRunOwnerAsync), which waits on this same lock. Holding it here deadlocks
                // every subsequent run transition when the active owner is TaskQueue itself.
                // The visible runtime logs are intentionally left untouched so a rejected
                // start never clears the logs of the run that is still in progress.
                _runTransitionLock.Release();
                runTransitionLockHeld = false;
                await ShowRunOwnerDialogAsync(cancellationToken);
                return;
            }

            ClearVisibleRuntimeLogs();
            _activeRunLease = new ActiveRunLeaseSnapshot(runLease);
            // A forced roguelike delayed-stop request belongs to the run that was stopping;
            // a newly acquired run must start with a clean delayed-stop state instead of
            // inheriting a stale force flag.
            _roguelikeDelayStopForceRequested = false;
            _stopStartRequestTask = null;
            _runStartTime = DateTime.Now;
            var keepRunOwner = false;
            startRequestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _startRequestCts = startRequestCts;
            var startCancellationToken = startRequestCts.Token;
            SetStartRequestActive(true);
            // WPF parity (LinkStart): a new run restarts the main task progress counter.
            MainTasksCompletedCount = 0;
            Interlocked.Exchange(ref _resourceBrokenStopRequested, 0);
            try
            {
                if (_isCoreQueueCleanupRequired
                    && !await CleanupCoreQueueAfterFailedStartAsync("TaskQueue.Start.PendingCleanup"))
                {
                    // A previous failed start left queued core tasks behind and the cleanup
                    // retry failed; refuse to append new tasks onto the dirty queue. Keep the
                    // run owner so the run control stays recoverable via ToggleRun.
                    keepRunOwner = true;
                    return;
                }

                if (!await EnsureCoreReadyAsync("TaskQueue.Start.CoreWarmup", startCancellationToken))
                {
                    return;
                }

                await WaitForPendingBindingAsync(startCancellationToken);
                if (!await SaveBoundTaskModulesAsync(startCancellationToken))
                {
                    return;
                }

                RefreshConfigValidationState(Runtime.ConfigurationService.RevalidateCurrentConfig());
                if (HasBlockingConfigIssues)
                {
                    var first = Runtime.ConfigurationService.CurrentValidationIssues.FirstOrDefault(i => i.Blocking);
                    LastErrorMessage = first is null
                        ? "Config validation has blocking issues."
                        : $"{first.Scope}:{first.Code}:{first.Field}:{first.Message}";
                    await NavigateToFirstBlockingIssueAsync(first, startCancellationToken);
                    if (!string.IsNullOrWhiteSpace(SelectedTask?.Name)
                        && !LastErrorMessage.Contains(SelectedTask.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        LastErrorMessage = $"{LastErrorMessage} ({SelectedTask.Name})";
                    }

                    AppendStartFailureLog(LastErrorMessage);

                    await RecordConfigValidationFailureAsync(first, startCancellationToken);
                    return;
                }

                var startScriptResult = await Runtime.PostActionFeatureService.ExecuteStartScriptAsync(startCancellationToken);
                if (!startScriptResult.Success)
                {
                    await RecordEventAsync("TaskQueue.Start.StartsWithScript", startScriptResult.Message, startCancellationToken);
                }

                if (!await EnsureConnectedForLinkStartAsync("TaskQueue.Start", startCancellationToken))
                {
                    return;
                }

                _clearTaskStatusesWhenStopped = false;

                var precheckWarnings = await Runtime.TaskQueueFeatureService.GetStartPrecheckWarningsAsync(startCancellationToken);
                if (!precheckWarnings.Success)
                {
                    _ = await ApplyResultAsync(precheckWarnings, "TaskQueue.Start.Precheck", startCancellationToken);
                    return;
                }

                var warnings = precheckWarnings.Value ?? [];
                if (warnings.Count > 0)
                {
                    var warningMessage = string.Join(
                        " ",
                        warnings.Select(static warning => warning.Message));
                    await RecordEventAsync(
                        "TaskQueue.Start.PrecheckWarning",
                        warningMessage,
                        startCancellationToken);
                }

                if (warnings.Any(static warning => string.Equals(
                        warning.Code,
                        UiErrorCode.MallCreditFightDowngraded,
                        StringComparison.Ordinal)))
                {
                    var downgradeResult = await Runtime.TaskQueueFeatureService.ApplyStartPrecheckDowngradesAsync(startCancellationToken);
                    if (!downgradeResult.Success)
                    {
                        _ = await ApplyResultAsync(downgradeResult, "TaskQueue.Start.PrecheckApply", startCancellationToken);
                        return;
                    }
                }

                if (!await ValidateEnabledTasksBeforeStartAsync(startCancellationToken))
                {
                    return;
                }

                var appendResult = await Runtime.TaskQueueFeatureService.QueueEnabledTasksAndStartAsync(
                    Runtime.ConnectFeatureService,
                    startCancellationToken);
                if (!appendResult.Success)
                {
                    CurrentSessionState = Runtime.SessionService.CurrentState;
                    if (appendResult.Value <= 0
                        && appendResult.Error?.Message?.Contains(
                            "No runnable tasks",
                            StringComparison.OrdinalIgnoreCase) == true
                        && CurrentSessionState is not (SessionState.Running or SessionState.Stopping))
                    {
                        // All tasks were disabled/skipped: WPF LinkStart still stops the core
                        // so a residual queue from a previous attempt cannot leak into the
                        // next run, then reports the empty selection.
                        keepRunOwner = !await CleanupCoreQueueAfterFailedStartAsync("TaskQueue.Start.AppendEmpty");
                        LastErrorMessage = BuildLocalizedMessage(
                            "未选择任务，本次没有产生可执行的核心任务。",
                            "Unselected task: no runnable core task was queued this time.");
                        AppendStartFailureLog(LastErrorMessage);
                        await RecordFailedResultAsync(
                            "TaskQueue.Start.AppendEmpty",
                            UiOperationResult.Fail(UiErrorCode.TaskValidationFailed, LastErrorMessage),
                            startCancellationToken);
                        return;
                    }

                    // The session layer already stops the core and drops the queued tasks when the
                    // append batch itself fails; only a start failure that left mapped tasks (or a
                    // still-running session) needs the page-level cleanup stop.
                    if (Runtime.SessionService.CurrentAppendAttemptQueuedTaskCount > 0
                        || CurrentSessionState is SessionState.Running or SessionState.Stopping or SessionState.Idle)
                    {
                        keepRunOwner = !await CleanupCoreQueueAfterFailedStartAsync("TaskQueue.Append.Cleanup");
                    }

                    var error = UiOperationResult<int>.FromCore(appendResult, "Tasks queued.");
                    _ = await ApplyResultAsync(error, "TaskQueue.Append", startCancellationToken);
                    return;
                }

                // WPF parity: when no task is appended (all disabled or all skipped),
                // WPF logs "UnselectedTask", returns to idle and does not start the session.
                if (appendResult.Value <= 0)
                {
                    // An empty append still stops the core so a residual queue from a previous
                    // attempt cannot leak into the next run.
                    keepRunOwner = !await CleanupCoreQueueAfterFailedStartAsync("TaskQueue.Start.AppendEmpty");
                    LastErrorMessage = BuildLocalizedMessage(
                        "未选择任务，本次没有产生可执行的核心任务。",
                        "Unselected task: no runnable core task was queued this time.");
                    AppendStartFailureLog(LastErrorMessage);
                    await RecordFailedResultAsync(
                        "TaskQueue.Start.AppendEmpty",
                        UiOperationResult.Fail(UiErrorCode.TaskValidationFailed, LastErrorMessage),
                        startCancellationToken);
                    return;
                }

                ResetRecruitExpeditedOncePanels();

                ResetRuntimeLogState();
                ResetAllTaskStatuses();
                SyncTaskIdsFromSession();
                CurrentSessionState = Runtime.SessionService.CurrentState;
                _currentRunId = Guid.NewGuid().ToString("N");
                _lastPostActionRunId = string.Empty;
                // WPF cda1c3b07f: the failed-task snapshot lives for exactly one run.
                ClearFailedTasks();
                _taskQueueRunActive = true;
                Interlocked.Exchange(ref _stopScriptLaunched, 0);
                TrackAchievementsAfterStart(appendResult.Value);
                StartOrResetStallReminder();
                StartRunDurationLimitWatch();
                keepRunOwner = true;
                SetStartRequestActive(false);
            }
            catch (OperationCanceledException) when (startRequestCts.IsCancellationRequested)
            {
                keepRunOwner = !await FinishCanceledStartRequestAsync("TaskQueue.Start.CancelCleanup");
                CurrentSessionState = Runtime.SessionService.CurrentState;
            }
            catch (Exception ex)
            {
                // Never let a failed start escape StartAsync: callers reach this method from
                // async-void UI handlers, and any core tasks appended before the failure must
                // be cleaned up so they cannot leak into the next run.
                keepRunOwner = !await CleanupCoreQueueAfterFailedStartAsync("TaskQueue.Start.UnexpectedCleanup");
                CurrentSessionState = Runtime.SessionService.CurrentState;
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                await RecordErrorAsync(
                    "TaskQueue.Start",
                    "TaskQueue start failed unexpectedly.",
                    ex);
            }
            finally
            {
                if (!keepRunOwner)
                {
                    CompleteTaskQueueRunOwnership(runLease);
                }

                SetStartRequestActive(false);

                if (ReferenceEquals(_startRequestCts, startRequestCts))
                {
                    _startRequestCts = null;
                    _stopStartRequestTask = null;
                }
            }
        }
        finally
        {
            if (ownsTaskStartActivity)
            {
                _connectionGameSharedState.EndTaskStartRequest();
            }

            startRequestCts?.Dispose();
            if (runTransitionLockHeld)
            {
                _runTransitionLock.Release();
            }
        }
    }

    private async Task StopStartRequestAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sessionStateAtCancelRequest = Runtime.SessionService.CurrentState;
        var startRequestCts = _startRequestCts;
        // A pending core-queue cleanup must retry the core stop even when the session has
        // already fallen back to Idle; otherwise the cleanup flag can never be cleared and
        // the run control stays stuck in a non-editable "running" state forever.
        var shouldStopCore = _isCoreQueueCleanupRequired
            || sessionStateAtCancelRequest is SessionState.Connecting
                or SessionState.Running
                or SessionState.Stopping
            || Runtime.SessionService.CurrentAppendAttemptQueuedTaskCount > 0;
        Task<bool>? stopTask = null;
        if (shouldStopCore)
        {
            var stopCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            stopTask = stopCompletion.Task;
            _stopStartRequestTask = stopTask;
            _startRequestCts?.Cancel();
            _ = CompleteStopStartRequestAsync(
                stopCompletion,
                yieldBeforeStop: sessionStateAtCancelRequest == SessionState.Connecting,
                cancellationToken);
        }
        else
        {
            _startRequestCts?.Cancel();
        }
        _clearTaskStatusesWhenStopped = true;
        _ = Runtime.AchievementTrackerService.Unlock("TacticalRetreat");
        TryUnlockTaskStartCancelOnManualStop();

        CurrentSessionState = Runtime.SessionService.CurrentState;
        SetStartRequestActive(false);
        if (!shouldStopCore)
        {
            return;
        }

        if (startRequestCts is null)
        {
            var cleanupSucceeded = await stopTask!;
            ApplyCanceledStartCleanupResult(cleanupSucceeded);
            _stopStartRequestTask = null;
            return;
        }

        var settleWindow = Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        var settledTask = await Task.WhenAny(stopTask!, settleWindow);
        if (ReferenceEquals(settledTask, stopTask))
        {
            ApplyCanceledStartCleanupResult(await stopTask!);
        }
    }

    private async Task CompleteStopStartRequestAsync(
        TaskCompletionSource<bool> completion,
        bool yieldBeforeStop,
        CancellationToken cancellationToken)
    {
        try
        {
            if (yieldBeforeStop)
            {
                await Task.Yield();
            }

            completion.TrySetResult(await StopStartRequestCoreWithTimeoutAsync(cancellationToken));
        }
        catch (Exception ex)
        {
            completion.TrySetResult(false);
            await RecordErrorAsync(
                "TaskQueue.StopStartRequest",
                "Background stop completion failed.",
                ex);
        }
    }

    private async Task<bool> StopStartRequestCoreWithTimeoutAsync(CancellationToken cancellationToken)
    {
        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stopCts.CancelAfter(LinkStartCancelStopTimeout);
        return await StopStartRequestCoreAsync(stopCts.Token);
    }

    private async Task<bool> StopStartRequestCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var stopResult = await Runtime.ConnectFeatureService.StopAsync(cancellationToken);
            if (!stopResult.Success)
            {
                await RecordFailedResultAsync(
                    "TaskQueue.StopStartRequest",
                    stopResult,
                    CancellationToken.None);
            }

            return stopResult.Success;
        }
        catch (OperationCanceledException)
        {
            await RecordFailedResultAsync(
                "TaskQueue.StopStartRequest",
                UiOperationResult.Fail(
                    UiErrorCode.OperationAlreadyStopped,
                    $"Stop for canceled LinkStart did not settle within {LinkStartCancelStopTimeout.TotalSeconds:N0}s."),
                CancellationToken.None);
            return false;
        }
        catch (Exception ex)
        {
            await RecordErrorAsync(
                "TaskQueue.StopStartRequest",
                "Background stop for canceled LinkStart failed.",
                ex);
            return false;
        }
    }

    private async Task<bool> FinishCanceledStartRequestAsync(string cleanupScope)
    {
        var stopTask = _stopStartRequestTask;
        var cleanupSucceeded = stopTask is not null
            ? await stopTask
            : await CleanupCoreQueueAfterFailedStartAsync(cleanupScope);
        return ApplyCanceledStartCleanupResult(cleanupSucceeded);
    }

    private bool ApplyCanceledStartCleanupResult(bool cleanupSucceeded)
    {
        cleanupSucceeded = cleanupSucceeded
            || Runtime.SessionService.CurrentAppendAttemptQueuedTaskCount == 0;
        CurrentSessionState = Runtime.SessionService.CurrentState;
        SetCoreQueueCleanupRequired(!cleanupSucceeded);
        if (cleanupSucceeded)
        {
            Runtime.SessionService.ClearTaskQueueTaintAfterCleanup("TaskQueue.CanceledStart.Cleanup");
            SyncStoppedUiStateIfSessionNotActive();
        }

        return cleanupSucceeded;
    }

    private async Task<bool> EnsureCoreReadyAsync(string scope, CancellationToken cancellationToken)
    {
        if (IsCoreReady)
        {
            return true;
        }

        if (_ensureCoreReadyForExecutionAsync is not null)
        {
            var warmed = await _ensureCoreReadyForExecutionAsync(cancellationToken);
            if (warmed)
            {
                return true;
            }
        }

        LastErrorMessage = string.IsNullOrWhiteSpace(CoreInitializationMessage)
            ? BuildLocalizedMessage(
                "核心初始化尚未完成，请稍候重试。",
                "Core initialization is still in progress. Please wait a moment and try again.")
            : CoreInitializationMessage;
        AppendStartFailureLog(LastErrorMessage);
        await RecordFailedResultAsync(
            scope,
            UiOperationResult.Fail(UiErrorCode.SessionStateNotAllowed, LastErrorMessage),
            cancellationToken);
        return false;
    }

    private string BuildLinkStartStateNotAllowedMessage(SessionState state)
    {
        var zh = $"会话状态 `{state}` 不允许 LinkStart。请先前往“设置 > 连接设置”完成连接。";
        var en = $"Session state `{state}` does not allow LinkStart. Go to Settings > Connection and connect first.";
        return BuildLocalizedMessage(zh, en);
    }

    private void ResetRecruitExpeditedOncePanels()
    {
        foreach (var panel in TaskPanels)
        {
            if (panel.ModuleViewModel is RecruitTaskModuleViewModel { UseExpedited: null } recruit)
            {
                recruit.UseExpedited = false;
            }
        }
    }

    private async Task<bool> EnsureConnectedForLinkStartAsync(string scope, CancellationToken cancellationToken)
    {
        if (!await EnsureCoreReadyAsync(scope, cancellationToken))
        {
            return false;
        }

        CurrentSessionState = Runtime.SessionService.CurrentState;
        Runtime.LogService.Debug($"LinkStart precheck: state={CurrentSessionState}");
        CoreConnectionInfo? requiredConnection = null;
        if (CurrentSessionState == SessionState.Connected)
        {
            var currentConnection = BuildCurrentConnectionInfo();
            if (Runtime.SessionService.IsConnectedWith(currentConnection))
            {
                return true;
            }

            requiredConnection = currentConnection;
            Runtime.LogService.Info(
                $"LinkStart reconnect required because connection settings changed: current address={currentConnection.Address}, config={currentConnection.ConnectConfig}, adb={currentConnection.AdbPath ?? "<null>"}; previous address={Runtime.SessionService.LastSuccessfulConnectionInfo?.Address ?? "<null>"}, config={Runtime.SessionService.LastSuccessfulConnectionInfo?.ConnectConfig ?? "<null>"}, adb={Runtime.SessionService.LastSuccessfulConnectionInfo?.AdbPath ?? "<null>"}");
        }

        if (CurrentSessionState is SessionState.Running or SessionState.Stopping)
        {
            LastErrorMessage = BuildLinkStartStateNotAllowedMessage(CurrentSessionState);
            AppendStartFailureLog(LastErrorMessage);
            await RecordFailedResultAsync(
                scope,
                UiOperationResult.Fail(UiErrorCode.SessionStateNotAllowed, LastErrorMessage),
                cancellationToken);
            return false;
        }

        var connectResult = await TryConnectWithRetryAsync(cancellationToken, requiredConnection);
        CurrentSessionState = Runtime.SessionService.CurrentState;
        if (connectResult.Success && CurrentSessionState == SessionState.Connected)
        {
            return true;
        }

        // 用户在一次启动还没落地时点了停止（CancelStartRequest 取消本次启动令牌，并在
        // 连接阶段取消生命周期操作），在途 Connect 会以 superseded 的 ConnectTimeout 返回。
        // 这是预期内的手动停止，不该再弹连接失败框。
        if (cancellationToken.IsCancellationRequested)
        {
            Runtime.LogService.Info(
                $"LinkStart connect for `{scope}` ended because the start request was cancelled by the user; no error dialog is raised.");
            return false;
        }

        var connectMessage = string.Equals(connectResult.Error?.Code, UiErrorCode.OperationAlreadyRunning, StringComparison.Ordinal)
            ? connectResult.Message
            : BuildConnectFailureMessage(connectResult);
        LastErrorMessage = connectMessage;
        AppendStartFailureLog(LastErrorMessage);
        await Runtime.DialogFeatureService.ReportErrorAsync(
            scope,
            UiOperationResult.Fail(
                connectResult.Error?.Code ?? UiErrorCode.ConnectFailed,
                LastErrorMessage,
                connectResult.Error?.Details),
            cancellationToken);
        return false;
    }

    private CoreConnectionInfo BuildCurrentConnectionInfo()
    {
        var effectiveAdbPath = _connectionGameSharedState.ResolveEffectiveAdbPath(updateStateWhenResolved: true);
        return _connectionGameSharedState.BuildCoreConnectionInfo(effectiveAdbPath: effectiveAdbPath);
    }

    private async Task<UiOperationResult> TryConnectWithRetryAsync(
        CancellationToken cancellationToken,
        CoreConnectionInfo? requiredConnection = null)
    {
        using var retryCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        retryCts.CancelAfter(ConnectRetryTotalBudget);
        var retryToken = retryCts.Token;

        try
        {
            var connectResult = await TryConnectWithCurrentSettingsAsync(retryToken, requiredConnection);
            if (connectResult.Success)
            {
                return connectResult;
            }

            if (string.Equals(connectResult.Error?.Code, UiErrorCode.OperationAlreadyRunning, StringComparison.Ordinal))
            {
                return connectResult;
            }

            if (_connectionGameSharedState.IsAttachWindowMode)
            {
                // WPF parity (TaskQueueViewModel.ConnectToEmulator, freeze 23ddd27): when the PC
                // client window-binding mode fails, MAA logs the error and stops immediately
                // without trying emulator start / ADB reconnect / ADB restart fallbacks.
                return connectResult;
            }

            AdbCommandFailureInfo? lastAdbFailure = null;
            var address = (_connectionGameSharedState.ConnectAddress ?? string.Empty).Trim();
            var adbExecutableResult = await ResolveAdbExecutableForRecoveryAsync(retryToken);
            if (!adbExecutableResult.Success)
            {
                return BuildDiagnosticConnectFailureResult(adbExecutableResult);
            }

            var adbExecutable = adbExecutableResult.Message;

            if (_connectionGameSharedState.RetryOnDisconnected)
            {
                AppendConnectionRecoveryAttemptLog("正在尝试启动模拟器。", "Trying to start the emulator.");
                _ = await TryStartEmulatorForReconnectAsync(retryToken);
                connectResult = await TryConnectWithCurrentSettingsAsync(retryToken, requiredConnection);
                if (connectResult.Success)
                {
                    return connectResult;
                }
            }

            if (!string.IsNullOrWhiteSpace(address)
                && AppendConnectionRecoveryAttemptLog("正在尝试通过 ADB 重新连接。", "Trying to reconnect by ADB."))
            {
                var reconnect = await TryReconnectByAdbAsync(adbExecutable, address, retryToken);
                if (reconnect.Success)
                {
                    connectResult = await TryConnectWithCurrentSettingsAsync(retryToken, requiredConnection);
                    if (connectResult.Success)
                    {
                        return connectResult;
                    }
                }

                lastAdbFailure = reconnect.Failure ?? lastAdbFailure;
            }

            if (_connectionGameSharedState.AllowAdbRestart
                && AppendConnectionRecoveryAttemptLog("正在尝试重启 ADB。", "Trying to restart ADB."))
            {
                var restart = await TryRestartAdbServerAsync(adbExecutable, retryToken);
                if (restart.Success)
                {
                    connectResult = await TryConnectWithCurrentSettingsAsync(retryToken, requiredConnection);
                    if (connectResult.Success)
                    {
                        return connectResult;
                    }
                }

                lastAdbFailure = restart.Failure ?? lastAdbFailure;
            }

            if (_connectionGameSharedState.AllowAdbHardRestart
                && AppendConnectionRecoveryAttemptLog("正在尝试强制重启 ADB。", "Trying to hard-restart ADB."))
            {
                var hardRestart = await TryHardRestartAdbServerAsync(adbExecutable, retryToken);
                if (hardRestart.Success)
                {
                    connectResult = await TryConnectWithCurrentSettingsAsync(retryToken, requiredConnection);
                }

                lastAdbFailure = hardRestart.Failure ?? lastAdbFailure;
            }

            return lastAdbFailure is null
                ? connectResult
                : BuildDiagnosticConnectFailureResult(connectResult, adbCommandFailure: lastAdbFailure);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && retryCts.IsCancellationRequested)
        {
            return UiOperationResult.Fail(
                UiErrorCode.ConnectFailed,
                $"Connection attempts timed out after {ConnectRetryTotalBudget.TotalSeconds:N0}s.");
        }
    }

    private async Task<UiOperationResult> ResolveAdbExecutableForRecoveryAsync(CancellationToken cancellationToken)
    {
        var consent = await MacBundledAdbConsentService.EnsureAcceptedAsync(
            Runtime,
            _dialogService,
            _connectionGameSharedState.UseMacBundledAdbEffective,
            "TaskQueue.Recovery.MacBundledAdbConsent",
            Texts.Language,
            cancellationToken);
        if (!consent.Success)
        {
            return consent;
        }

        var effectiveAdbPath = _connectionGameSharedState.ResolveEffectiveAdbPath(updateStateWhenResolved: true);
        if (MacBundledAdbPolicy.IsSupportedPlatform)
        {
            Runtime.LogService.Debug(MacBundledAdbPolicy.BuildResolutionContext(
                _connectionGameSharedState.AdbPath,
                effectiveAdbPath,
                _connectionGameSharedState.UseMacBundledAdbEffective));
        }

        return UiOperationResult.Ok(string.IsNullOrWhiteSpace(effectiveAdbPath) ? "adb" : effectiveAdbPath);
    }

    private async Task<UiOperationResult> TryConnectWithCurrentSettingsAsync(
        CancellationToken cancellationToken,
        CoreConnectionInfo? requiredConnection = null)
    {
        using var candidateCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        candidateCts.CancelAfter(ConnectCandidateTotalBudget);
        var candidateToken = candidateCts.Token;

        try
        {
            var consent = await MacBundledAdbConsentService.EnsureAcceptedAsync(
                Runtime,
                _dialogService,
                _connectionGameSharedState.UseMacBundledAdbEffective,
                "TaskQueue.Connect.MacBundledAdbConsent",
                Texts.Language,
                candidateToken);
            if (!consent.Success)
            {
                return consent;
            }

            if (requiredConnection is not null)
            {
                Runtime.LogService.Debug(
                    $"TaskQueue connect required target prepared: address={requiredConnection.Address}, config={requiredConnection.ConnectConfig}, adb={requiredConnection.AdbPath ?? "<null>"}");
                return await Runtime.ConnectFeatureService.ConnectAsync(requiredConnection, candidateToken);
            }

            var effectiveAdbPath = _connectionGameSharedState.ResolveEffectiveAdbPath(updateStateWhenResolved: true);
            var candidatesResult = Runtime.ConnectFeatureService.BuildConnectionCandidates(
                _connectionGameSharedState.ConnectAddress,
                _connectionGameSharedState.ConnectConfig,
                effectiveAdbPath,
                _connectionGameSharedState.BuildCoreConnectionExtras(),
                _connectionGameSharedState.AutoDetect,
                _connectionGameSharedState.AlwaysAutoDetect,
                includeConfiguredAddress: true,
                timeout: ConnectCandidateTotalBudget);
            if (!candidatesResult.Success || candidatesResult.Value is null)
            {
                return UiOperationResult.Fail(
                    candidatesResult.Error?.Code ?? UiErrorCode.ConnectFailed,
                    candidatesResult.Message,
                    candidatesResult.Error?.Details);
            }

            var candidates = candidatesResult.Value;
            Runtime.LogService.Debug(
                $"TaskQueue connect candidates prepared: count={candidates.Count}, config={_connectionGameSharedState.ConnectConfig}, adb={effectiveAdbPath ?? "<null>"}");
            if (MacBundledAdbPolicy.IsSupportedPlatform)
            {
                Runtime.LogService.Debug(MacBundledAdbPolicy.BuildResolutionContext(
                    _connectionGameSharedState.AdbPath,
                    effectiveAdbPath,
                    _connectionGameSharedState.UseMacBundledAdbEffective));
            }

            var result = await Runtime.ConnectFeatureService.ConnectCandidatesAsync(candidates, candidateToken);
            if (result.Success)
            {
                Runtime.LogService.Debug($"TaskQueue connect succeeded: {result.SuccessfulAddress}");
                if (!string.IsNullOrWhiteSpace(result.SuccessfulAddress))
                {
                    _connectionGameSharedState.ConnectAddress = result.SuccessfulAddress;
                }

                if (_connectionGameSharedState.AutoDetect && !_connectionGameSharedState.AlwaysAutoDetect)
                {
                    _connectionGameSharedState.AutoDetect = false;
                }

                return result.Result;
            }

            if (string.Equals(result.Result.Error?.Code, UiErrorCode.OperationAlreadyRunning, StringComparison.Ordinal))
            {
                return result.Result;
            }

            var candidateFailures = result.CandidateFailures
                .Select(static failure => new ConnectionAttemptFailure(failure.Candidate, failure.Result))
                .ToList();
            return BuildDiagnosticConnectFailureResult(
                result.Result,
                candidateFailures);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && candidateCts.IsCancellationRequested)
        {
            return BuildDiagnosticConnectFailureResult(
                UiOperationResult.Fail(
                    UiErrorCode.ConnectFailed,
                    $"Connection candidates timed out after {ConnectCandidateTotalBudget.TotalSeconds:N0}s."));
        }
    }

    private UiOperationResult BuildDiagnosticConnectFailureResult(
        UiOperationResult connectResult,
        IReadOnlyList<ConnectionAttemptFailure>? candidateFailures = null,
        AdbCommandFailureInfo? adbCommandFailure = null)
    {
        var diagnostic = ConnectionFailureDiagnosticBuilder.Build(
            connectResult,
            _connectionGameSharedState,
            candidateFailures,
            adbCommandFailure,
            Texts.Language);
        return UiOperationResult.Fail(
            UiErrorCode.ConnectFailed,
            diagnostic.BuildDialogMessage(),
            diagnostic.Details);
    }

    private async Task<AdbRecoveryResult> TryReconnectByAdbAsync(
        string adbExecutable,
        string address,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return AdbRecoveryResult.Failed(null);
        }

        var disconnect = await RunProcessAsync(
            "adb disconnect",
            adbExecutable,
            $"disconnect {address}",
            cancellationToken,
            logDiagnostic: Runtime.LogService.Warn);
        if (!disconnect.Success && !IsBenignAdbDisconnectFailure(disconnect))
        {
            return AdbRecoveryResult.Failed(disconnect);
        }

        var connect = await RunProcessAsync(
            "adb connect",
            adbExecutable,
            $"connect {address}",
            cancellationToken,
            logDiagnostic: Runtime.LogService.Warn);
        return connect.Success
            ? AdbRecoveryResult.Ok()
            : AdbRecoveryResult.Failed(connect);
    }

    private static bool IsBenignAdbDisconnectFailure(AdbCommandFailureInfo failure)
    {
        if (!string.Equals(failure.CommandName, "adb disconnect", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var text = string.Join(
            "\n",
            failure.StandardError,
            failure.StandardOutput,
            failure.ExceptionMessage);
        return text.Contains("no such device", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<AdbRecoveryResult> TryRestartAdbServerAsync(string adbExecutable, CancellationToken cancellationToken)
    {
        var killServer = await RunProcessAsync(
            "adb kill-server",
            adbExecutable,
            "kill-server",
            cancellationToken,
            logDiagnostic: Runtime.LogService.Warn);
        if (!killServer.Success)
        {
            return AdbRecoveryResult.Failed(killServer);
        }

        var startServer = await RunProcessAsync(
            "adb start-server",
            adbExecutable,
            "start-server",
            cancellationToken,
            logDiagnostic: Runtime.LogService.Warn);
        return startServer.Success
            ? AdbRecoveryResult.Ok()
            : AdbRecoveryResult.Failed(startServer);
    }

    private async Task<AdbRecoveryResult> TryHardRestartAdbServerAsync(string adbExecutable, CancellationToken cancellationToken)
    {
        AdbCommandFailureInfo? taskkillFailure = null;
        if (OperatingSystem.IsWindows())
        {
            var taskkill = await RunProcessAsync(
                "taskkill adb.exe",
                "taskkill",
                "/F /IM adb.exe",
                cancellationToken,
                logDiagnostic: Runtime.LogService.Warn);
            if (!taskkill.Success)
            {
                taskkillFailure = taskkill;
            }
        }

        var restart = await TryRestartAdbServerAsync(adbExecutable, cancellationToken);
        return restart.Success
            ? new AdbRecoveryResult(true, taskkillFailure)
            : AdbRecoveryResult.Failed(restart.Failure ?? taskkillFailure);
    }

    internal Task<bool> TryStartEmulatorOnStartupAsync(CancellationToken cancellationToken = default)
        => TryStartEmulatorAsync("startup", requireAutoLaunchEnabled: true, cancellationToken);

    private Task<bool> TryStartEmulatorForReconnectAsync(CancellationToken cancellationToken)
        => TryStartEmulatorAsync("reconnect", requireAutoLaunchEnabled: false, cancellationToken);

    private async Task<bool> TryStartEmulatorAsync(string source, bool requireAutoLaunchEnabled, CancellationToken cancellationToken)
    {
        var config = Runtime.ConfigurationService.CurrentConfig;
        if (!TryResolveEmulatorStartRequest(
                config,
                requireAutoLaunchEnabled,
                out var emulatorPath,
                out var arguments,
                out var waitSeconds,
                out var skipReason))
        {
            Runtime.LogService.Warn($"Auto start emulator skipped during {source}: {skipReason}");
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = emulatorPath,
                Arguments = arguments,
                UseShellExecute = true,
            };

            Runtime.LogService.Debug($"Auto start emulator triggered from {source}: `{emulatorPath}`");
            _ = Process.Start(startInfo);

            if (waitSeconds > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds), cancellationToken);
            }

            return true;
        }
        catch (Exception ex)
        {
            Runtime.LogService.Warn($"Auto start emulator failed during {source}: {ex.Message}");
            return false;
        }
    }

    // WPF parity: StartSettingsUserControlModel.TryToStartEmulator gates on a non-empty existing
    // EmulatorPath, and additionally requires OpenEmulatorAfterLaunch only for the MAA-launch
    // (startup) path. The reconnect-after-disconnect path must not require OpenEmulatorAfterLaunch.
    internal static bool TryResolveEmulatorStartRequest(
        UnifiedConfig config,
        bool requireAutoLaunchEnabled,
        out string emulatorPath,
        out string arguments,
        out int waitSeconds,
        out string skipReason)
    {
        emulatorPath = string.Empty;
        arguments = string.Empty;
        waitSeconds = 0;
        skipReason = string.Empty;

        if (requireAutoLaunchEnabled && !TryReadProfileBool(config, ConfigurationKeys.StartEmulator, false))
        {
            skipReason = "OpenEmulatorAfterLaunch is disabled.";
            return false;
        }

        emulatorPath = TryReadProfileString(config, ConfigurationKeys.EmulatorPath, string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(emulatorPath))
        {
            skipReason = "emulator path is empty.";
            return false;
        }

        if (!File.Exists(emulatorPath))
        {
            skipReason = $"emulator path does not exist: `{emulatorPath}`.";
            return false;
        }

        arguments = TryReadProfileString(config, ConfigurationKeys.EmulatorAddCommand, string.Empty).Trim();
        waitSeconds = Math.Max(0, TryReadProfileInt(config, ConfigurationKeys.EmulatorWaitSeconds, 60));
        return true;
    }

    internal static Task<AdbCommandFailureInfo> RunAdbRecoveryProcessForTestAsync(
        string commandName,
        string fileName,
        string arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        return RunProcessAsync(commandName, fileName, arguments, cancellationToken, timeout);
    }

    private static async Task<AdbCommandFailureInfo> RunProcessAsync(
        string commandName,
        string fileName,
        string arguments,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        Action<string>? logDiagnostic = null)
    {
        var effectiveTimeout = timeout ?? AdbRecoveryCommandTimeout;
        var resolutionDiagnosticContext = MacBundledAdbPolicy.IsSupportedPlatform
            ? MacBundledAdbPolicy.BuildResolutionContext(fileName, fileName)
            : null;
        AdbCommandFailureInfo BuildFailure(
            int? exitCode,
            string? standardError,
            string? standardOutput,
            string? exceptionMessage)
        {
            var failure = new AdbCommandFailureInfo(
                commandName,
                fileName,
                arguments,
                exitCode,
                standardError,
                standardOutput,
                exceptionMessage,
                resolutionDiagnosticContext);
            logDiagnostic?.Invoke(
                $"ADB recovery command `{commandName}` failed: file=`{fileName}`, args=`{arguments}`, timeout={effectiveTimeout.TotalSeconds:N1}s, exitCode={exitCode?.ToString() ?? "<null>"}, error={standardError ?? "<null>"}, output={standardOutput ?? "<null>"}, exception={exceptionMessage ?? "<null>"}, adbResolution={resolutionDiagnosticContext ?? "<not-macos>"}");
            return failure;
        }

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                },
            };

            if (!process.Start())
            {
                return BuildFailure(null, null, null, $"Failed to start process `{fileName}`.");
            }

            var errorTask = process.StandardError.ReadToEndAsync();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                var killDiagnostic = TryKillProcessTree(process);
                return BuildFailure(
                    null,
                    null,
                    null,
                    $"Process timed out after {effectiveTimeout.TotalSeconds:N1}s and was killed. {killDiagnostic}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                var killDiagnostic = TryKillProcessTree(process);
                return BuildFailure(null, null, null, $"Process was canceled and killed. {killDiagnostic}");
            }

            var error = await errorTask;
            var output = await outputTask;
            if (process.ExitCode == 0)
            {
                return new AdbCommandFailureInfo(
                    commandName,
                    fileName,
                    arguments,
                    process.ExitCode,
                    error,
                    output,
                    ResolutionDiagnosticContext: resolutionDiagnosticContext);
            }

            return BuildFailure(process.ExitCode, error, output, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BuildFailure(null, null, null, ex.Message);
        }
    }

    private static string TryKillProcessTree(Process process)
    {
        try
        {
            if (process.HasExited)
            {
                return "Process had already exited before kill.";
            }

            process.Kill(entireProcessTree: true);
            var exited = process.WaitForExit(milliseconds: 1_000);
            return exited
                ? "Kill(entireProcessTree:true) completed."
                : "Kill(entireProcessTree:true) was requested, but the process did not exit within 1.0s.";
        }
        catch (Exception ex)
        {
            return $"Kill(entireProcessTree:true) failed: {ex.Message}";
        }
    }

    private void NavigateToConnectionSettingsIfAvailable()
    {
        _navigateToSettingsSection?.Invoke("Connect");
    }

    private sealed record AdbRecoveryResult(bool Success, AdbCommandFailureInfo? Failure)
    {
        public static AdbRecoveryResult Ok() => new(true, null);

        public static AdbRecoveryResult Failed(AdbCommandFailureInfo? failure) => new(false, failure);
    }

    private string BuildSessionAlreadyNonRunningMessage(SessionState state)
    {
        return BuildLocalizedMessage(
            $"会话状态 `{state}` 已处于非运行状态。",
            $"Session state `{state}` is already non-running.");
    }

    private string BuildConnectFailureMessage(UiOperationResult connectResult)
    {
        var genericHint = RootTexts.GetOrDefaultForLanguage(
            Texts.Language,
            "ConnectionFailure.Generic.Message",
            "连接失败。请“检查连接设置” -> “尝试重启模拟器与 ADB” -> “重启电脑”。");

        var segments = new List<string>();
        var hasDiagnosticMessage = HasSpecificConnectFailureDiagnostic(connectResult);
        if (hasDiagnosticMessage && !string.IsNullOrWhiteSpace(connectResult.Message))
        {
            segments.Add(connectResult.Message.Trim());
        }
        else
        {
            segments.Add(genericHint);
        }

        var settingsHint = _connectionGameSharedState.BuildConnectionSettingsHintMessage();
        if (!string.IsNullOrWhiteSpace(settingsHint))
        {
            segments.Add(settingsHint);
        }

        if (!hasDiagnosticMessage
            && !string.IsNullOrWhiteSpace(connectResult.Message)
            && !string.Equals(connectResult.Message, "Connection failed.", StringComparison.OrdinalIgnoreCase))
        {
            var callbackFormat = RootTexts.GetOrDefaultForLanguage(
                Texts.Language,
                "ConnectionFailure.Callback.MessageFormat",
                "连接回调：{0}");
            segments.Add(string.Format(CultureInfo.InvariantCulture, callbackFormat, connectResult.Message));
        }

        if (hasDiagnosticMessage && !segments.Contains(genericHint, StringComparer.Ordinal))
        {
            segments.Add(genericHint);
        }

        return string.Join(Environment.NewLine, segments);
    }

    private bool HasSpecificConnectFailureDiagnostic(UiOperationResult connectResult)
    {
        if (!string.Equals(connectResult.Error?.Code, UiErrorCode.ConnectFailed, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(connectResult.Message))
        {
            return false;
        }

        var localized = DialogTextCatalog.LocalizeErrorResult(Texts.Language, connectResult);
        var generic = DialogTextCatalog.LocalizeErrorResult(
            Texts.Language,
            UiOperationResult.Fail(UiErrorCode.ConnectFailed, "Connection failed."));
        return !string.Equals(localized.Message, generic.Message, StringComparison.Ordinal);
    }

    private string BuildRunOwnerBlockedMessage(string actionZh, string actionEn, string owner)
    {
        return BuildLocalizedMessage(
            $"当前运行所有者 `{owner}` 正在占用，会阻止{actionZh}。",
            $"Active run owner `{owner}` blocks {actionEn}.");
    }

    public async Task RunSelectedTaskOnceAsync(CancellationToken cancellationToken = default)
    {
        if (TryGetTaskStartBlock("TaskQueue.RunOnce", out var startBlock))
        {
            await RecordFailedResultAsync(
                "TaskQueue.RunOnce." + startBlock.Kind,
                UiOperationResult.Fail(startBlock.ErrorCode, startBlock.Message),
                cancellationToken);
            return;
        }

        using var runOnceActivity = _connectionGameSharedState.TryBeginSessionOperation(
            "TaskQueue.RunOnce",
            requireIdle: true);
        if (runOnceActivity is null)
        {
            LastErrorMessage = BuildSessionActivityBlockedMessage("RunOnce");
            await RecordFailedResultAsync(
                "TaskQueue.RunOnce.SessionActivity",
                UiOperationResult.Fail(UiErrorCode.OperationAlreadyRunning, LastErrorMessage),
                cancellationToken);
            return;
        }

        var requestedTask = SelectedTask;
        if (requestedTask is null)
        {
            LastErrorMessage = BuildLocalizedMessage(
                "请先选择要单次运行的任务。",
                "Select a task to run once.");
            return;
        }

        var selectedIndex = Tasks.IndexOf(requestedTask);
        if (selectedIndex < 0)
        {
            LastErrorMessage = BuildLocalizedMessage(
                "当前选中的任务不存在。",
                "The selected task no longer exists.");
            return;
        }

        await _runTransitionLock.WaitAsync(cancellationToken);
        CancellationTokenSource? startRequestCts = null;
        RunOwnershipLease runLease = default;
        try
        {
            if (!Runtime.SessionService.TryAcquireRun(TaskQueueRunOwner, out runLease, out var currentOwner))
            {
                var owner = string.IsNullOrWhiteSpace(currentOwner) ? "Unknown" : currentOwner;
                var message = BuildRunOwnerBlockedMessage("单次运行", "run-once", owner);
                LastErrorMessage = message;
                AppendStartFailureLog(LastErrorMessage);
                await RecordFailedResultAsync(
                    "TaskQueue.RunOnce.RunOwner",
                    UiOperationResult.Fail(UiErrorCode.TaskQueueEditBlocked, message),
                    cancellationToken);
                return;
            }

            // Clear the visible logs only after the run owner is acquired so a rejected
            // run-once never clears the logs of a run that is still in progress.
            ClearVisibleRuntimeLogs();
            _activeRunLease = new ActiveRunLeaseSnapshot(runLease);
            // A forced roguelike delayed-stop request belongs to the run that was stopping;
            // a newly acquired run must start with a clean delayed-stop state instead of
            // inheriting a stale force flag.
            _roguelikeDelayStopForceRequested = false;
            _stopStartRequestTask = null;
            _runStartTime = DateTime.Now;
            Interlocked.Exchange(ref _resourceBrokenStopRequested, 0);
            var keepRunOwner = false;
            startRequestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _startRequestCts = startRequestCts;
            var startCancellationToken = startRequestCts.Token;
            SetStartRequestActive(true);
            try
            {
                if (_isCoreQueueCleanupRequired
                    && !await CleanupCoreQueueAfterFailedStartAsync("TaskQueue.RunOnce.PendingCleanup"))
                {
                    keepRunOwner = true;
                    return;
                }

                if (!await EnsureCoreReadyAsync("TaskQueue.RunOnce.CoreWarmup", startCancellationToken))
                {
                    return;
                }

                if (!await EnsureConnectedForLinkStartAsync("TaskQueue.RunOnce", startCancellationToken))
                {
                    return;
                }

                await WaitForPendingBindingAsync(startCancellationToken);
                if (!await SaveBoundTaskModulesAsync(startCancellationToken))
                {
                    return;
                }

                selectedIndex = Tasks.IndexOf(requestedTask);
                if (selectedIndex < 0)
                {
                    LastErrorMessage = BuildLocalizedMessage(
                        "当前选中的任务不存在。",
                        "The selected task no longer exists.");
                    await RecordFailedResultAsync(
                        "TaskQueue.RunOnce.Task",
                        UiOperationResult.Fail(UiErrorCode.TaskNotFound, LastErrorMessage),
                        startCancellationToken);
                    return;
                }

                _clearTaskStatusesWhenStopped = false;

                var validationResult = await Runtime.TaskQueueFeatureService.ValidateTaskAsync(selectedIndex, startCancellationToken);
                if (!validationResult.Success || validationResult.Value is null)
                {
                    LastErrorMessage = validationResult.Message;
                    await SelectTaskByIndexAsync(selectedIndex, startCancellationToken);
                    AppendStartFailureLog(LastErrorMessage);
                    await RecordFailedResultAsync(
                        "TaskQueue.RunOnce.ValidateTask",
                        UiOperationResult.Fail(
                            validationResult.Error?.Code ?? UiErrorCode.TaskValidationFailed,
                            validationResult.Message,
                            validationResult.Error?.Details),
                        startCancellationToken);
                    return;
                }

                UpdateSelectedTaskValidationSummary(validationResult.Value);
                if (validationResult.Value.HasBlockingIssues)
                {
                    var firstBlocking = validationResult.Value.Issues.First(static issue => issue.Blocking);
                    var issueDetail = $"{firstBlocking.Code}:{firstBlocking.Field}:{firstBlocking.Message}";
                    LastErrorMessage = string.Format(
                        Texts.GetOrDefault(
                            "TaskQueue.Error.BlockingValidation",
                            "Task `{0}` blocked by validation: {1}"),
                        validationResult.Value.TaskName,
                        issueDetail);
                    await SelectTaskByIndexAsync(selectedIndex, startCancellationToken);
                    AppendStartFailureLog(LastErrorMessage);
                    await RecordFailedResultAsync(
                        "TaskQueue.RunOnce.ValidateTask",
                        UiOperationResult.Fail(UiErrorCode.TaskValidationFailed, LastErrorMessage, issueDetail),
                        startCancellationToken);
                    return;
                }

                RefreshConfigValidationState(Runtime.ConfigurationService.RevalidateCurrentConfig());
                if (HasBlockingConfigIssues)
                {
                    var first = Runtime.ConfigurationService.CurrentValidationIssues.FirstOrDefault(i => i.Blocking);
                    LastErrorMessage = first is null
                        ? "Config validation has blocking issues."
                        : $"{first.Scope}:{first.Code}:{first.Field}:{first.Message}";
                    await NavigateToFirstBlockingIssueAsync(first, startCancellationToken);
                    AppendStartFailureLog(LastErrorMessage);
                    await RecordConfigValidationFailureAsync(first, startCancellationToken);
                    return;
                }

                if (!Runtime.ConfigurationService.TryGetCurrentProfile(out var profile))
                {
                    LastErrorMessage = Texts.GetOrDefault("TaskQueue.Error.ProfileMissingShort", "Current profile is missing.");
                    await RecordFailedResultAsync(
                        "TaskQueue.RunOnce.Profile",
                        UiOperationResult.Fail(UiErrorCode.ProfileMissing, LastErrorMessage),
                        startCancellationToken);
                    return;
                }

                if (selectedIndex >= profile.TaskQueue.Count)
                {
                    LastErrorMessage = BuildLocalizedMessage(
                        "当前选中的任务不存在。",
                        "The selected task no longer exists.");
                    await RecordFailedResultAsync(
                        "TaskQueue.RunOnce.Task",
                        UiOperationResult.Fail(UiErrorCode.TaskNotFound, LastErrorMessage),
                        startCancellationToken);
                    return;
                }

                var appendResult = await TaskQueueEnableStateOverride.RunAsync(
                    Runtime.ConfigurationService,
                    profile,
                    () =>
                    {
                        for (var index = 0; index < profile.TaskQueue.Count; index++)
                        {
                            profile.TaskQueue[index].IsEnabled = index == selectedIndex;
                        }
                    },
                    () => Runtime.TaskQueueFeatureService.QueueEnabledTasksAndStartAsync(
                        Runtime.ConnectFeatureService,
                        cancellationToken),
                    Runtime.LogService,
                    "Run-once start");

                if (!appendResult.Success)
                {
                    CurrentSessionState = Runtime.SessionService.CurrentState;
                    // The session layer already stops the core for a failed profile append;
                    // only a start failure that left mapped tasks needs the page cleanup stop.
                    if (Runtime.SessionService.CurrentAppendAttemptQueuedTaskCount > 0
                        || CurrentSessionState is SessionState.Running or SessionState.Stopping or SessionState.Idle)
                    {
                        keepRunOwner = !await CleanupCoreQueueAfterFailedStartAsync("TaskQueue.RunOnce.Append.Cleanup");
                    }
                    else
                    {
                        // The session layer already stopped the core and cleared the queue, so
                        // the page only needs to drop the failed run's status projection.
                        ResetAllTaskStatuses();
                    }

                    var error = UiOperationResult<int>.FromCore(appendResult, "Task queued.");
                    _ = await ApplyResultAsync(error, "TaskQueue.RunOnce.Append", startCancellationToken);
                    return;
                }

                if (appendResult.Value <= 0)
                {
                    // Match WPF LinkStart / StartAsync: still stop the core so any residual
                    // queue left by a previous attempt cannot leak into the next run.
                    keepRunOwner = !await CleanupCoreQueueAfterFailedStartAsync("TaskQueue.RunOnce.AppendEmpty.Cleanup");
                    LastErrorMessage = BuildLocalizedMessage(
                        "当前任务本次没有产生可执行的核心任务。",
                        "The selected task did not produce any runnable core task this time.");
                    AppendStartFailureLog(LastErrorMessage);
                    await RecordFailedResultAsync(
                        "TaskQueue.RunOnce.AppendEmpty",
                        UiOperationResult.Fail(UiErrorCode.TaskValidationFailed, LastErrorMessage),
                        startCancellationToken);
                    return;
                }

                ResetRuntimeLogState();
                ResetAllTaskStatuses();
                CurrentSessionState = Runtime.SessionService.CurrentState;
                _currentRunId = Guid.NewGuid().ToString("N");
                _lastPostActionRunId = string.Empty;
                // WPF cda1c3b07f: the failed-task snapshot lives for exactly one run.
                ClearFailedTasks();
                _taskQueueRunActive = true;
                Interlocked.Exchange(ref _stopScriptLaunched, 0);
                StartOrResetStallReminder();
                TrackAchievementsAfterStart(appendResult.Value);
                keepRunOwner = true;
            }
            catch (OperationCanceledException) when (startRequestCts.IsCancellationRequested)
            {
                keepRunOwner = !await FinishCanceledStartRequestAsync("TaskQueue.RunOnce.CancelCleanup");
            }
            catch (Exception ex)
            {
                // Never let a failed run-once escape into async-void UI handlers, and clean up
                // any core tasks appended before the failure so they cannot leak into the
                // next run.
                keepRunOwner = !await CleanupCoreQueueAfterFailedStartAsync("TaskQueue.RunOnce.UnexpectedCleanup");
                CurrentSessionState = Runtime.SessionService.CurrentState;
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                await RecordErrorAsync(
                    "TaskQueue.RunOnce",
                    "Run-once failed unexpectedly.",
                    ex);
            }
            finally
            {
                if (!keepRunOwner)
                {
                    CompleteTaskQueueRunOwnership(runLease);
                }

                // A canceled or failed account switch never leaves a running session behind.
                // Release the owner even when the cleanup has to stay pending (the tainted
                // queue flag still blocks the next start until the retry succeeds), otherwise
                // the UI reports a phantom `TaskQueue` owner on an Idle/Connected session.
                if (!keepRunOwner
                    || CurrentSessionState is not (SessionState.Running or SessionState.Stopping))
                {
                    Runtime.SessionService.EndRun(TaskQueueRunOwner);
                }

                SetStartRequestActive(false);
                if (ReferenceEquals(_startRequestCts, startRequestCts))
                {
                    _startRequestCts = null;
                    _stopStartRequestTask = null;
                }
            }
        }
        finally
        {
            startRequestCts?.Dispose();
            _runTransitionLock.Release();
        }
    }

    private async Task RunAccountSwitchManualAsync(CancellationToken cancellationToken)
    {
        if (TryGetTaskStartBlock("TaskQueue.AccountSwitch", out var startBlock))
        {
            await RecordFailedResultAsync(
                "TaskQueue.AccountSwitch." + startBlock.Kind,
                UiOperationResult.Fail(startBlock.ErrorCode, startBlock.Message),
                cancellationToken);
            return;
        }

        using var accountSwitchActivity = _connectionGameSharedState.TryBeginSessionOperation(
            "TaskQueue.AccountSwitch",
            requireIdle: true);
        if (accountSwitchActivity is null)
        {
            LastErrorMessage = BuildSessionActivityBlockedMessage("AccountSwitch");
            await RecordFailedResultAsync(
                "TaskQueue.AccountSwitch.SessionActivity",
                UiOperationResult.Fail(UiErrorCode.OperationAlreadyRunning, LastErrorMessage),
                cancellationToken);
            return;
        }

        await _runTransitionLock.WaitAsync(cancellationToken);
        CancellationTokenSource? startRequestCts = null;
        RunOwnershipLease runLease = default;
        try
        {
            if (!Runtime.SessionService.TryBeginRun(TaskQueueRunOwner, out var currentOwner))
            {
                var owner = string.IsNullOrWhiteSpace(currentOwner) ? "Unknown" : currentOwner;
                var message = BuildRunOwnerBlockedMessage("账号切换", "account switch", owner);
                LastErrorMessage = message;
                await RecordFailedResultAsync(
                    "TaskQueue.AccountSwitch.RunOwner",
                    UiOperationResult.Fail(UiErrorCode.TaskQueueEditBlocked, message),
                    cancellationToken);
                return;
            }

            _activeRunLease = new ActiveRunLeaseSnapshot(runLease);
            // A forced roguelike delayed-stop request belongs to the run that was stopping;
            // a newly acquired run must start with a clean delayed-stop state instead of
            // inheriting a stale force flag.
            _roguelikeDelayStopForceRequested = false;
            _stopStartRequestTask = null;
            _runStartTime = DateTime.Now;
            Interlocked.Exchange(ref _resourceBrokenStopRequested, 0);
            var keepRunOwner = false;
            startRequestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _startRequestCts = startRequestCts;
            var startCancellationToken = startRequestCts.Token;
            SetStartRequestActive(true);
            try
            {
                if (!await EnsureConnectedForLinkStartAsync("TaskQueue.AccountSwitch", cancellationToken))
                {
                    return;
                }

                await WaitForPendingBindingAsync(cancellationToken);
                if (!await SaveBoundTaskModulesAsync(cancellationToken))
                {
                    return;
                }

                if (!Runtime.ConfigurationService.TryGetCurrentProfile(out var profile))
                {
                    LastErrorMessage = Texts.GetOrDefault("TaskQueue.Error.ProfileMissingShort", "Current profile is missing.");
                    await RecordFailedResultAsync(
                        "TaskQueue.AccountSwitch.Profile",
                        UiOperationResult.Fail(UiErrorCode.ProfileMissing, LastErrorMessage),
                        startCancellationToken);
                    return;
                }

                var startupIndex = ResolveAccountSwitchStartUpIndex(profile);
                if (startupIndex < 0 || startupIndex >= profile.TaskQueue.Count)
                {
                    LastErrorMessage = BuildLocalizedMessage(
                        "账号切换所需的 StartUp 任务不存在。",
                        "StartUp task is missing for account switch.");
                    await RecordFailedResultAsync(
                        "TaskQueue.AccountSwitch.Task",
                        UiOperationResult.Fail(UiErrorCode.TaskNotFound, LastErrorMessage),
                        startCancellationToken);
                    return;
                }

                var appendResult = await TaskQueueEnableStateOverride.RunAsync(
                    Runtime.ConfigurationService,
                    profile,
                    () =>
                    {
                        for (var index = 0; index < profile.TaskQueue.Count; index++)
                        {
                            profile.TaskQueue[index].IsEnabled = index == startupIndex;
                        }
                    },
                    () => Runtime.TaskQueueFeatureService.QueueEnabledTasksAndStartAsync(
                        Runtime.ConnectFeatureService,
                        cancellationToken),
                    Runtime.LogService,
                    "Account switch start");
                if (!appendResult.Success)
                {
                    var error = UiOperationResult<int>.FromCore(appendResult, "Task queued.");
                    _ = await ApplyResultAsync(error, "TaskQueue.AccountSwitch.Append", cancellationToken);
                    return;
                }

                CurrentSessionState = Runtime.SessionService.CurrentState;
                _currentRunId = Guid.NewGuid().ToString("N");
                _lastPostActionRunId = string.Empty;
                // WPF cda1c3b07f: the failed-task snapshot lives for exactly one run.
                ClearFailedTasks();
                _taskQueueRunActive = true;
                Interlocked.Exchange(ref _stopScriptLaunched, 0);
                StartOrResetStallReminder();
                keepRunOwner = true;
            }
            catch (OperationCanceledException) when (startRequestCts.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            {
                keepRunOwner = !await FinishCanceledStartRequestAsync("TaskQueue.AccountSwitch.CancelCleanup");
            }
            catch (Exception ex)
            {
                // Never let a failed account switch escape into async-void UI handlers, and
                // clean up any core tasks appended before the failure so they cannot leak
                // into the next run.
                keepRunOwner = !await CleanupCoreQueueAfterFailedStartAsync("TaskQueue.AccountSwitch.UnexpectedCleanup");
                CurrentSessionState = Runtime.SessionService.CurrentState;
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                await RecordErrorAsync(
                    "TaskQueue.AccountSwitch",
                    "Account switch failed unexpectedly.",
                    ex);
            }
            finally
            {
                if (!keepRunOwner)
                {
                    CompleteTaskQueueRunOwnership(runLease);
                }

                // A canceled or failed account switch never leaves a running session behind;
                // release the owner even when cleanup has to stay pending (the tainted queue
                // flag still blocks the next start until the retry succeeds).
                if (CurrentSessionState is not (SessionState.Running or SessionState.Stopping))
                {
                    Runtime.SessionService.EndRun(TaskQueueRunOwner);
                }

                SetStartRequestActive(false);
                if (ReferenceEquals(_startRequestCts, startRequestCts))
                {
                    _startRequestCts = null;
                    _stopStartRequestTask = null;
                }
            }
        }
        finally
        {
            startRequestCts?.Dispose();
            _runTransitionLock.Release();
        }
    }

    private int ResolveAccountSwitchStartUpIndex(UnifiedProfile profile)
    {
        if (SelectedTask is not null)
        {
            var selectedIndex = Tasks.IndexOf(SelectedTask);
            if (selectedIndex >= 0
                && selectedIndex < profile.TaskQueue.Count
                && string.Equals(
                    TaskModuleTypes.Normalize(profile.TaskQueue[selectedIndex].Type),
                    TaskModuleTypes.StartUp,
                    StringComparison.OrdinalIgnoreCase))
            {
                return selectedIndex;
            }
        }

        for (var index = 0; index < profile.TaskQueue.Count; index++)
        {
            if (string.Equals(
                    TaskModuleTypes.Normalize(profile.TaskQueue[index].Type),
                    TaskModuleTypes.StartUp,
                    StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    private async Task<bool> CleanupCoreQueueAfterFailedStartAsync(string scope)
    {
        var queueMayBeDirty = Runtime.SessionService.CurrentAppendAttemptQueuedTaskCount > 0;
        var cleanupResult = await Runtime.ConnectFeatureService.StopAsync(CancellationToken.None);
        CurrentSessionState = Runtime.SessionService.CurrentState;
        ResetAllTaskStatuses();
        if (cleanupResult.Success)
        {
            SetCoreQueueCleanupRequired(false);
            Runtime.SessionService.ClearTaskQueueTaintAfterCleanup(scope);
            Runtime.LogService.Info($"{scope}: cleared queued Core tasks after start failure.");
            return true;
        }

        if (!queueMayBeDirty)
        {
            SetCoreQueueCleanupRequired(false);
            Runtime.SessionService.ClearTaskQueueTaintAfterCleanup(scope);
            Runtime.LogService.Info($"{scope}: no Core tasks were appended before cleanup was rejected.");
            return true;
        }

        SetCoreQueueCleanupRequired(true);
        // The page-level cleanup flag is now the authority that blocks TaskQueue starts;
        // the session-level taint would also block unrelated owners (Copilot/Toolbox/
        // WebApi) from using the connection, which the run-owner dialog is meant to handle.
        Runtime.SessionService.ClearTaskQueueTaintAfterCleanup(scope + ".Deferred");
        Runtime.LogService.Warn($"{scope}: failed to clear queued Core tasks: {cleanupResult.Message}");
        await RecordFailedResultAsync(scope, cleanupResult, CancellationToken.None);
        return false;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default, bool userInitiated = true)
    {
        // WPF parity: WPF's WaitUntilRoguelikeCombatComplete loop breaks on Stopping, so a
        // manual stop always forces the delayed stop to finish immediately. A repeated Stop
        // while the roguelike delayed stop below is still waiting must do the same, instead
        // of blocking behind the run-transition lock for up to 600 seconds.
        if (_roguelikeDelayStopWaiting)
        {
            // A stop that arrives while the delayed (roguelike combat) stop is waiting
            // forces that wait to finish immediately.
            _roguelikeDelayStopForceRequested = true;
        }

        await _runTransitionLock.WaitAsync(cancellationToken);
        try
        {
            CurrentSessionState = Runtime.SessionService.CurrentState;
            if (CurrentSessionState != SessionState.Running)
            {
                LastErrorMessage = BuildSessionAlreadyNonRunningMessage(CurrentSessionState);
                await RecordFailedResultAsync(
                    "TaskQueue.Stop",
                    UiOperationResult.Fail(UiErrorCode.OperationAlreadyStopped, LastErrorMessage),
                    cancellationToken);
                if (_isCoreQueueCleanupRequired)
                {
                    // A previous failed start left queued core tasks behind; retry the cleanup
                    // so a direct Stop (e.g. confirmed from the run-owner dialog) also clears
                    // the dirty queue instead of leaving the cleanup flag stuck forever.
                    await CleanupCoreQueueAfterFailedStartAsync("TaskQueue.Stop.PendingCleanup");
                }

                SyncStoppedUiStateIfSessionNotActive();

                return;
            }

            var currentOwner = Runtime.SessionService.CurrentRunOwner;
            if (!string.IsNullOrWhiteSpace(currentOwner) && !Runtime.SessionService.IsRunOwner(TaskQueueRunOwner))
            {
                var owner = currentOwner;
                LastErrorMessage = BuildRunOwnerBlockedMessage("停止任务", "task stop", owner);
                await RecordFailedResultAsync(
                    "TaskQueue.Stop.RunOwner",
                    UiOperationResult.Fail(UiErrorCode.TaskQueueEditBlocked, LastErrorMessage),
                    cancellationToken);
                return;
            }

            await WaitForPendingBindingAsync(cancellationToken);

            // WPF parity: WPF's Stop has no configuration-save precondition. A failed
            // flush must never abort the stop, otherwise a running queue becomes
            // unstoppable while the config store is failing.
            try
            {
                if (!await SaveBoundTaskModulesAsync(cancellationToken))
                {
                    Runtime.LogService.Warn(
                        "TaskQueue.Stop: saving bound task modules failed; continuing the stop so the running queue remains stoppable.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await RecordErrorAsync(
                    "TaskQueue.Stop.SaveModules",
                    "Saving bound task modules before stop failed unexpectedly; continuing the stop.",
                    ex);
            }

            // A TaskQueue-owned run defers the abort until the roguelike combat ends (WPF
            // TaskQueueViewModel.Stop). A session started outside TaskQueue (no TaskQueue run
            // owner) or a repeated stop skips the wait and stops immediately.
            if (ShouldDelayStopUntilRoguelikeCombatComplete()
                && Runtime.SessionService.IsRunOwner(TaskQueueRunOwner)
                && !_roguelikeDelayStopForceRequested)
            {
                _roguelikeDelayStopWaiting = true;
                try
                {
                    await WaitUntilRoguelikeCombatCompleteAsync(cancellationToken);
                }
                finally
                {
                    _roguelikeDelayStopWaiting = false;
                }

                CurrentSessionState = Runtime.SessionService.CurrentState;
                if (CurrentSessionState != SessionState.Running)
                {
                    SyncStoppedUiStateIfSessionNotActive();
                    return;
                }
            }

            _clearTaskStatusesWhenStopped = true;
            if (userInitiated)
            {
                _ = Runtime.AchievementTrackerService.Unlock("TacticalRetreat");
                TryUnlockTaskStartCancelOnManualStop();
            }

            // WPF TaskQueueViewModel.Stop() logs "Stopping" with a card split on both sides.
            AppendLogEntry(
                DateTimeOffset.Now,
                GetRootText("Stopping", "Stopping……"),
                "INFO",
                updateThumbnail: false,
                splitMode: LogCardSplitMode.Both);

            var stop = await RequestCoreStopWithTimeoutAsync("TaskQueue.Stop", cancellationToken);
            if (!stop.Settled)
            {
                // WPF parity: the timeout branch already force collected the UI and marked the
                // session as requires-restart; this stop attempt is finished.
                _clearTaskStatusesWhenStopped = false;
                return;
            }

            if (!await ApplyResultAsync(stop.Result!, "TaskQueue.Stop", cancellationToken))
            {
                CurrentSessionState = Runtime.SessionService.CurrentState;
                if (CurrentSessionState is SessionState.Running or SessionState.Stopping)
                {
                    _clearTaskStatusesWhenStopped = false;
                }
                SyncStoppedUiStateIfSessionNotActive();

                return;
            }

            await RunStopScriptOnceAsync(manualStop: true);
            _taskQueueRunActive = false;
            // A successful core stop clears the native task queue, so any pending
            // failed-start cleanup requirement is resolved as well.
            SetCoreQueueCleanupRequired(false);
            Runtime.SessionService.EndRun(TaskQueueRunOwner);
            ResetAllTaskStatuses();
            CurrentSessionState = Runtime.SessionService.CurrentState;
            SyncStoppedUiStateIfSessionNotActive();
        }
        finally
        {
            _runTransitionLock.Release();
        }
    }

    /// <summary>
    /// Requests a native stop and bounds the wait with <see cref="StopConfirmTimeout"/>
    /// (WPF <c>TaskQueueViewModel.Stop(int timeout = 60 * 1000)</c>). On timeout the session is
    /// force collected, marked requires-restart, and the UI returns to idle even when Core is
    /// hung; the late native result is only observed for diagnostics.
    /// </summary>
    /// <returns>
    /// <c>Settled = true</c> with the native stop result, or <c>Settled = false</c> when the
    /// wait window expired and the timeout recovery ran.
    /// </returns>
    private async Task<(bool Settled, UiOperationResult? Result)> RequestCoreStopWithTimeoutAsync(
        string scope,
        CancellationToken cancellationToken)
    {
        var stopTask = Runtime.ConnectFeatureService.StopAsync(cancellationToken);
        if (!stopTask.IsCompleted)
        {
            var timeoutTask = Task.Delay(StopConfirmTimeout, CancellationToken.None);
            var winner = await Task.WhenAny(stopTask, timeoutTask);
            if (!ReferenceEquals(winner, stopTask))
            {
                ObserveDetachedStop(stopTask, scope);
                await HandleStopTimeoutAsync(scope, cancellationToken);
                return (false, null);
            }
        }

        return (true, await stopTask);
    }

    private void ObserveDetachedStop(Task<UiOperationResult> stopTask, string scope)
    {
        _ = stopTask.ContinueWith(
            task => Runtime.LogService.Warn(
                $"{scope}: late stop result after timeout force collect: success={task.Result.Success}; message={task.Result.Message}"),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        _ = stopTask.ContinueWith(
            task => Runtime.LogService.Warn(
                $"{scope}: late stop faulted after timeout force collect: {task.Exception?.GetBaseException().Message}"),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task HandleStopTimeoutAsync(string scope, CancellationToken cancellationToken)
    {
        var message = GetRootText(
                          "StopTimeout",
                          "Stop timed out: Core did not respond to the stop request in time")
                      + Environment.NewLine
                      + GetRootText(
                          "RestartRecommendation",
                          "It is recommended to restart MAA to restore normal state");
        Runtime.LogService.Warn(
            $"{scope}: stop did not settle within {StopConfirmTimeout.TotalSeconds:0.###} s; force collecting the session.");
        // The requires-restart bit is shared with P1-15 (GpuDeviceRemoved): both leave Core in a
        // state that only a process restart can recover, so every later start is blocked.
        Runtime.MarkRequiresRestart(scope + ".StopTimeout");
        Runtime.SessionService.ForceCollectAfterStopTimeout(scope);
        CancelStallReminder();
        CancelRunDurationLimitWatch();
        _clearTaskStatusesWhenStopped = false;
        _taskQueueRunActive = false;
        _activeRunLease = null;
        SetCoreQueueCleanupRequired(false);
        Runtime.SessionService.EndRun(TaskQueueRunOwner);
        AppendLogEntry(
            DateTimeOffset.Now,
            message,
            "ERROR",
            updateThumbnail: false,
            notifyActivity: false,
            splitMode: LogCardSplitMode.Both);
        ResetAllTaskStatuses();
        CurrentSessionState = Runtime.SessionService.CurrentState;
        SyncStoppedUiStateIfSessionNotActive();
        await RecordFailedResultAsync(
            scope + ".Timeout",
            UiOperationResult.Fail(UiErrorCode.StopTimedOut, message),
            cancellationToken);
    }

    public async Task WaitAndStopAsync(CancellationToken cancellationToken = default)
    {
        await _runTransitionLock.WaitAsync(cancellationToken);
        try
        {
            if (IsWaitingForStop)
            {
                LastErrorMessage = BuildLocalizedMessage(
                    "等待并停止流程已在执行中。",
                    "WaitAndStop is already in progress.");
                await RecordFailedResultAsync(
                    "TaskQueue.WaitAndStop",
                    UiOperationResult.Fail(UiErrorCode.OperationAlreadyRunning, LastErrorMessage),
                    cancellationToken);
                return;
            }

            CurrentSessionState = Runtime.SessionService.CurrentState;
            if (CurrentSessionState != SessionState.Running)
            {
                LastErrorMessage = BuildSessionAlreadyNonRunningMessage(CurrentSessionState);
                await RecordFailedResultAsync(
                    "TaskQueue.WaitAndStop",
                    UiOperationResult.Fail(UiErrorCode.OperationAlreadyStopped, LastErrorMessage),
                    cancellationToken);
                SyncStoppedUiStateIfSessionNotActive();

                return;
            }

            var currentOwner = Runtime.SessionService.CurrentRunOwner;
            if (!string.IsNullOrWhiteSpace(currentOwner) && !Runtime.SessionService.IsRunOwner(TaskQueueRunOwner))
            {
                var owner = currentOwner;
                LastErrorMessage = BuildRunOwnerBlockedMessage("等待并停止", "wait-stop", owner);
                await RecordFailedResultAsync(
                    "TaskQueue.WaitAndStop.RunOwner",
                    UiOperationResult.Fail(UiErrorCode.TaskQueueEditBlocked, LastErrorMessage),
                    cancellationToken);
                return;
            }

            IsWaitingForStop = true;
            _clearTaskStatusesWhenStopped = true;

            // WPF TaskQueueViewModel.WaitAndStop() logs "Waiting" when the wait begins.
            AppendLogEntry(
                DateTimeOffset.Now,
                GetRootText("Waiting", "Waiting for the mission completion…"),
                "INFO",
                updateThumbnail: false);

            _roguelikeDelayStopWaiting = true;
            try
            {
                await WaitUntilRoguelikeCombatCompleteAsync(cancellationToken);
            }
            finally
            {
                _roguelikeDelayStopWaiting = false;
            }

            CurrentSessionState = Runtime.SessionService.CurrentState;
            if (CurrentSessionState is SessionState.Running or SessionState.Stopping)
            {
                var stop = await RequestCoreStopWithTimeoutAsync("TaskQueue.WaitAndStop", cancellationToken);
                if (!stop.Settled)
                {
                    _clearTaskStatusesWhenStopped = false;
                    return;
                }

                if (!await ApplyResultAsync(stop.Result!, "TaskQueue.WaitAndStop", cancellationToken))
                {
                    CurrentSessionState = Runtime.SessionService.CurrentState;
                    if (CurrentSessionState is SessionState.Running or SessionState.Stopping)
                    {
                        _clearTaskStatusesWhenStopped = false;
                    }
                    SyncStoppedUiStateIfSessionNotActive();

                    return;
                }

                await RunStopScriptOnceAsync(manualStop: true);
            }

            _taskQueueRunActive = false;

            ResetAllTaskStatuses();
            CurrentSessionState = Runtime.SessionService.CurrentState;
            SyncStoppedUiStateIfSessionNotActive();
        }
        finally
        {
            IsWaitingForStop = false;
            _runTransitionLock.Release();
        }
    }

    public async Task ReloadOverlayTargetsAsync(CancellationToken cancellationToken = default)
    {
        var targets = await ApplyResultAsync(
            await Runtime.OverlayFeatureService.GetOverlayTargetsAsync(cancellationToken),
            "Overlay.QueryTargets",
            cancellationToken);

        if (targets is null)
        {
            return;
        }

        OverlayTargets.Clear();
        foreach (var target in targets)
        {
            OverlayTargets.Add(target);
        }

        if (OverlayTargets.Count > 0)
        {
            var resolvedSelection = OverlayTargetPersistence.ResolveSelection(
                OverlayTargets,
                Runtime.ConfigurationService.CurrentConfig.GlobalValues,
                _overlaySharedState.SelectedTargetId);
            if (OverlayTargetPersistence.ShouldDefaultToPreview(
                Runtime.ConfigurationService.CurrentConfig.GlobalValues,
                _overlaySharedState.SelectedTargetId))
            {
                resolvedSelection = OverlayTargets.FirstOrDefault(t => string.Equals(t.Id, "preview", StringComparison.Ordinal))
                    ?? resolvedSelection;
            }

            SelectedOverlayTarget = resolvedSelection
                ?? OverlayTargets.FirstOrDefault(t => t.IsPrimary)
                ?? OverlayTargets[0];
        }

        if (!string.IsNullOrWhiteSpace(_overlaySharedState.StatusMessage))
        {
            OverlayStatusText = _overlaySharedState.StatusMessage;
        }
        else
        {
            var snapshotResult = await Runtime.PlatformCapabilityService.GetSnapshotAsync(cancellationToken);
            if (snapshotResult.Success && snapshotResult.Value is not null)
            {
                OverlayStatusText = BuildCapabilityLine(PlatformCapabilityId.Overlay, snapshotResult.Value.Overlay);
            }
            else
            {
                OverlayStatusText = PlatformCapabilityTextMap.FormatSnapshotUnavailable(
                    Texts.Language,
                    snapshotResult.Message,
                    _localizationFallbackReporter);
            }
        }

        SyncOverlayPresentationFromSharedState();
    }

    public async Task PickOverlayTargetWithDialogAsync(CancellationToken cancellationToken = default)
    {
        if (OverlayTargets.Count == 0)
        {
            await ReloadOverlayTargetsAsync(cancellationToken);
        }

        if (OverlayTargets.Count == 0)
        {
            LastErrorMessage = BuildLocalizedMessage("当前没有可用的 Overlay 目标。", "No overlay target is available.");
            return;
        }

        var chrome = CreateTaskQueueDialogChrome(
            texts => new DialogChromeSnapshot(
                title: texts.GetOrDefault("TaskQueue.Root.OverlayTargetPickerTitle", "Overlay Target Picker"),
                confirmText: texts.GetOrDefault("TaskQueue.Root.OverlayTargetPickerConfirm", "Select"),
                cancelText: texts.GetOrDefault("TaskQueue.Root.OverlayTargetPickerCancel", "Cancel"),
                namedTexts: DialogTextCatalog.CreateNamedTexts(
                    (DialogTextCatalog.ChromeKeys.RefreshButton, texts.GetOrDefault("TaskQueue.Root.OverlayTargetPickerRefresh", "Refresh")),
                    (DialogTextCatalog.ChromeKeys.RefreshingButton, texts.GetOrDefault("TaskQueue.Root.OverlayTargetPickerRefresh", "Refresh")),
                    (DialogTextCatalog.ChromeKeys.EmptyStateTitle, texts.GetOrDefault("TaskQueue.Root.OverlayTargetPickerEmptyTitle", "No running process found")),
                    (DialogTextCatalog.ChromeKeys.EmptyStateBody, texts.GetOrDefault("TaskQueue.Root.OverlayTargetPickerEmptyBody", "Refresh to scan again, or start the target app first.")))));
        var chromeSnapshot = chrome.GetSnapshot();
        var pickerItems = BuildOverlayPickerItems(OverlayTargets);
        var selectedPickerId = ResolveOverlayPickerSelectedId(SelectedOverlayTarget);
        var request = new ProcessPickerDialogRequest(
            Title: chromeSnapshot.Title,
            Items: pickerItems,
            SelectedId: selectedPickerId,
            ConfirmText: chromeSnapshot.ConfirmText ?? RootTexts.GetOrDefault("TaskQueue.Root.OverlayTargetPickerConfirm", "Select"),
            CancelText: chromeSnapshot.CancelText ?? RootTexts.GetOrDefault("TaskQueue.Root.OverlayTargetPickerCancel", "Cancel"),
            RefreshItemsAsync: RefreshOverlayPickerItemsAsync,
            Chrome: chrome);
        var dialogResult = await _dialogService.ShowProcessPickerAsync(request, "TaskQueue.Overlay.PickTarget", cancellationToken);
        if (dialogResult.Return != DialogReturnSemantic.Confirm || dialogResult.Payload is null)
        {
            StatusMessage = dialogResult.Return == DialogReturnSemantic.Cancel
                ? RootTexts.GetOrDefault("TaskQueue.Root.OverlayTargetPickerCancelStatus", "Overlay target selection cancelled.")
                : RootTexts.GetOrDefault("TaskQueue.Root.OverlayTargetPickerClosedStatus", "Overlay target picker closed.");
            return;
        }

        await ApplyOverlayTargetAsync(dialogResult.Payload.SelectedId, cancellationToken);
    }

    private async Task<IReadOnlyList<ProcessPickerItem>> RefreshOverlayPickerItemsAsync(CancellationToken cancellationToken)
    {
        await ReloadOverlayTargetsAsync(cancellationToken);
        return BuildOverlayPickerItems(OverlayTargets);
    }

    // WPF parity (ProcessPickerDialogViewModel, freeze 23ddd27): the target picker list is sorted by
    // process name, then window title (WPF OrderBy(ProcessName).ThenBy(Title)); targets whose process
    // name could not be resolved sort under "(unknown)" like WPF's fallback name.
    internal static IReadOnlyList<ProcessPickerItem> BuildOverlayPickerItems(IEnumerable<OverlayTarget> targets)
    {
        return targets
            .Where(target => !IsPreviewOverlayTarget(target))
            .OrderBy(target => string.IsNullOrEmpty(target.ProcessName) ? "(unknown)" : target.ProcessName)
            .ThenBy(target => target.WindowTitle ?? string.Empty)
            .Select(target => new ProcessPickerItem(target.Id, target.DisplayName, target.IsPrimary))
            .ToArray();
    }

    private static string? ResolveOverlayPickerSelectedId(OverlayTarget? target)
    {
        return target is null || IsPreviewOverlayTarget(target)
            ? null
            : target.Id;
    }

    private static bool IsPreviewOverlayTarget(OverlayTarget target)
    {
        return string.Equals(target.Id, "preview", StringComparison.OrdinalIgnoreCase);
    }

    public async Task ApplyOverlayTargetAsync(string targetId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(targetId))
        {
            LastErrorMessage = BuildLocalizedMessage("Overlay 目标 ID 为空。", "Overlay target id is missing.");
            return;
        }

        if (!await SelectAndPersistOverlayTargetAsync(targetId, cancellationToken))
        {
            return;
        }
    }

    public async Task ToggleOverlayAsync(CancellationToken cancellationToken = default)
    {
        // WPF parity (TaskQueueViewModel.EnableOverlay → OverlayViewModel.EnsureCreated → LoadConfig
        // → TryFindWindow, freeze 23ddd27): every enable re-enumerates windows and re-resolves the
        // persisted target identity, so a stale hwnd (e.g. after a game restart) is re-found
        // instead of aborting the toggle with OverlayTargetGone.
        if (!OverlayVisible)
        {
            await ReloadOverlayTargetsAsync(cancellationToken);
        }

        if (!await SelectAndPersistOverlayTargetAsync(SelectedOverlayTarget?.Id ?? "preview", cancellationToken, protectPersistedBinding: true))
        {
            return;
        }

        var requestedVisible = !OverlayVisible;
        var visibleResult = await Runtime.OverlayFeatureService.ToggleOverlayVisibilityAsync(requestedVisible, cancellationToken);
        if (!await ApplyResultAsync(visibleResult, "Overlay.Toggle", cancellationToken))
        {
            return;
        }

        OverlayVisible = requestedVisible;
    }

    private string BuildCapabilityLine(PlatformCapabilityId capability, PlatformCapabilityStatus status)
    {
        return PlatformCapabilityTextMap.FormatCapabilityLine(
            Texts.Language,
            capability,
            status,
            _localizationFallbackReporter);
    }

    private void RefreshConfigValidationState(IReadOnlyList<ConfigValidationIssue> issues)
    {
        BlockingConfigIssueCount = issues.Count(i => i.Blocking);
        HasBlockingConfigIssues = BlockingConfigIssueCount > 0;
    }

    private void AppendStartFailureLog(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        AppendLogEntry(
            timestamp: DateTimeOffset.Now,
            content: $"Link Start failed: {message}",
            level: "ERROR",
            updateThumbnail: false);
    }

    private void AppendConnectionInfoUserLog(CallbackPayload metadata)
    {
        // WPF parity (AsstProxy.ProcConnectInfo): surface known ConnectionInfo states in the
        // task queue log so connection failures are visible to the user.
        switch (metadata.What)
        {
            case "UnsupportedResolution":
                AppendSystemLog(
                    BuildLocalizedMessage(
                        "模拟器分辨率不支持，请设置为 720p 或更高，且为 16:9 比例，推荐使用 1280x720 或 1920x1080",
                        "Emulator resolution not supported. Set at least 1280x720 with a 16:9 aspect ratio; 1280x720 or 1920x1080 is recommended."),
                    "ERROR");
                break;
            case "ResolutionError":
                AppendSystemLog(
                    BuildLocalizedMessage(
                        "模拟器分辨率获取失败，建议重启模拟器与 ADB 或重启电脑，或更换模拟器后再次尝试",
                        "Failed to obtain emulator resolution. Try restarting the emulator and ADB, restarting the computer, or switching to another emulator."),
                    "ERROR");
                break;
            case "ResolutionChanged":
                {
                    // WPF dev-v2 f4d8fba923 (AsstProxy.ProcConnectInfo): a runtime resolution
                    // change kills the connection; report the new size and require a restart of
                    // the task so the new resolution is applied.
                    var baseMessage = GetRootText(
                        "ResolutionChanged",
                        "Emulator resolution has changed, connection closed. Please restart the task to apply the new resolution");
                    var width = GetIntValue(metadata.Details, "width") ?? 0;
                    var height = GetIntValue(metadata.Details, "height") ?? 0;
                    if (width > 0 && height > 0)
                    {
                        baseMessage = $"{baseMessage} ({string.Format(
                            GetRootText("ResolutionNotSupportedCurrentResolution", "Current resolution: {0}x{1}"),
                            width,
                            height)})";
                    }

                    AppendSystemLog(baseMessage, "ERROR");
                    break;
                }

            case "TouchModeNotAvailable":
                AppendSystemLog(
                    BuildLocalizedMessage(
                        "触控模式不可用，请在「设置 - 连接设置」中切换其他触控模式。",
                        "Touch mode is not available. Please switch to a different touch mode in Settings - Connection Settings."),
                    "ERROR");
                break;
            case "Disconnect":
                AppendSystemLog(
                    BuildLocalizedMessage("重连失败，连接断开！", "Reconnection failed. The connection is down!"),
                    "ERROR");
                break;
            case "ScreencapFailed":
                AppendSystemLog(
                    BuildLocalizedMessage(
                        "截图失败，如反复出现请尝试重启或更换模拟器！",
                        "Screencap failed. If it happens repeatedly, try to restart or change the emulator!"),
                    "ERROR");
                break;
            case "Reconnecting":
                var times = GetIntValue(metadata.Details, "times");
                var timesSuffix = times.HasValue ? $" ({times.Value + 1})" : string.Empty;
                AppendSystemLog(
                    BuildLocalizedMessage(
                        $"模拟器断开，正在尝试重连{timesSuffix}",
                        $"Emulator disconnected, trying to reconnect{timesSuffix}"),
                    "ERROR");
                break;
            case "Reconnected":
                AppendSystemLog(
                    BuildLocalizedMessage("重连成功，继续任务", "Reconnection succeeded. Continuing the task."),
                    "INFO");
                break;
        }
    }

    private bool AppendConnectionRecoveryAttemptLog(string zh, string en)
    {
        AppendSystemLog(
            BuildLocalizedMessage(
                $"连接失败，{zh}",
                $"Connection failed. {en}"),
            "WARN");
        return true;
    }

    private string BuildLocalizedMessage(string zh, string en)
    {
        return DialogTextCatalog.Select(Texts.Language, zh, en);
    }

    private void ResetSelectedTaskValidationSummary()
    {
        SelectedTaskValidationIssueCount = 0;
        SelectedTaskHasBlockingValidationIssues = false;
        SelectedTaskValidationSummary = string.Empty;
    }

    private void ProjectSelectedTaskValidationSummary()
    {
        if (SelectedTaskPanel is null)
        {
            ResetSelectedTaskValidationSummary();
            return;
        }

        SelectedTaskValidationIssueCount = SelectedTaskPanel.ValidationIssueCount;
        SelectedTaskHasBlockingValidationIssues = SelectedTaskPanel.HasBlockingValidationIssues;
        SelectedTaskValidationSummary = SelectedTaskPanel.ValidationSummary;
    }

    private async Task RefreshSelectedTaskValidationSummaryAsync(int index, CancellationToken cancellationToken)
    {
        var panel = TaskPanels.FirstOrDefault(candidate => candidate.TaskIndex == index);
        var result = await Runtime.TaskQueueFeatureService.ValidateTaskAsync(index, cancellationToken);
        if (!result.Success || result.Value is null)
        {
            if (panel is not null)
            {
                panel.ApplyValidationLoadFailure(Texts, result.Message);
            }

            LastErrorMessage = result.Message;
            ProjectSelectedTaskValidationSummary();
            return;
        }

        if (panel is not null)
        {
            panel.ApplyValidationReport(result.Value, Texts);
        }

        UpdateSelectedTaskValidationSummary(result.Value);
    }

    private void UpdateSelectedTaskValidationSummary(TaskValidationReport report)
    {
        var blockingCount = report.Issues.Count(i => i.Blocking);
        SelectedTaskPanel?.ApplyValidationReport(report, Texts);
        SelectedTaskValidationIssueCount = blockingCount;
        SelectedTaskHasBlockingValidationIssues = blockingCount > 0;

        if (blockingCount == 0)
        {
            SelectedTaskValidationSummary = string.Empty;
            return;
        }

        SelectedTaskValidationSummary = string.Format(
            Texts.GetOrDefault("TaskQueue.Validation.BlockingCount", "{0} blocking issue(s)."),
            blockingCount);
    }

    private void RefreshSelectedTaskValidationSummaryLocalization()
    {
        foreach (var panel in TaskPanels)
        {
            panel.RefreshValidationSummaryLocalization(Texts);
        }

        if (SelectedTaskValidationIssueCount > 0)
        {
            SelectedTaskValidationSummary = string.Format(
                Texts.GetOrDefault("TaskQueue.Validation.BlockingCount", "{0} blocking issue(s)."),
                SelectedTaskValidationIssueCount);
            return;
        }

        if (!string.IsNullOrWhiteSpace(SelectedTaskValidationSummary))
        {
            SelectedTaskValidationSummary = Texts.GetOrDefault(
                "TaskQueue.Validation.LoadFailed",
                "Failed to load validation report.");
        }
    }

    private async Task<bool> ValidateEnabledTasksBeforeStartAsync(CancellationToken cancellationToken)
    {
        for (var index = 0; index < Tasks.Count; index++)
        {
            if (!IsTaskEffectivelyEnabled(Tasks[index]))
            {
                continue;
            }

            var result = await Runtime.TaskQueueFeatureService.ValidateTaskAsync(index, cancellationToken);
            if (!result.Success || result.Value is null)
            {
                LastErrorMessage = result.Message;
                await SelectTaskByIndexAsync(index, cancellationToken);
                AppendStartFailureLog(LastErrorMessage);
                await RecordFailedResultAsync(
                    "TaskQueue.ValidateTask",
                    UiOperationResult.Fail(
                        result.Error?.Code ?? UiErrorCode.TaskValidationFailed,
                        result.Message,
                        result.Error?.Details),
                    cancellationToken);
                return false;
            }

            var report = result.Value;
            if (SelectedTask is not null && Tasks.IndexOf(SelectedTask) == index)
            {
                UpdateSelectedTaskValidationSummary(report);
            }

            if (!report.HasBlockingIssues)
            {
                continue;
            }

            var firstBlocking = report.Issues.First(i => i.Blocking);
            var issueDetail = $"{firstBlocking.Code}:{firstBlocking.Field}:{firstBlocking.Message}";
            LastErrorMessage = string.Format(
                Texts.GetOrDefault(
                    "TaskQueue.Error.BlockingValidation",
                    "Task `{0}` blocked by validation: {1}"),
                report.TaskName,
                issueDetail);
            await SelectTaskByIndexAsync(index, cancellationToken);
            AppendStartFailureLog(LastErrorMessage);
            await RecordFailedResultAsync(
                "TaskQueue.ValidateTask",
                UiOperationResult.Fail(
                    UiErrorCode.TaskValidationFailed,
                    LastErrorMessage,
                    issueDetail),
                cancellationToken);
            return false;
        }

        return true;
    }

    private async Task NavigateToFirstBlockingIssueAsync(
        ConfigValidationIssue? issue,
        CancellationToken cancellationToken)
    {
        if (issue?.TaskIndex is int taskIndex)
        {
            await SelectTaskByIndexAsync(taskIndex, cancellationToken);
            return;
        }

        if (!string.IsNullOrWhiteSpace(issue?.TaskName))
        {
            for (var index = 0; index < Tasks.Count; index++)
            {
                if (string.Equals(Tasks[index].Name, issue.TaskName, StringComparison.OrdinalIgnoreCase))
                {
                    await SelectTaskByIndexAsync(index, cancellationToken);
                    return;
                }
            }
        }

        for (var index = 0; index < Tasks.Count; index++)
        {
            if (!IsTaskEffectivelyEnabled(Tasks[index]))
            {
                continue;
            }

            var result = await Runtime.TaskQueueFeatureService.ValidateTaskAsync(index, cancellationToken);
            if (result.Success && result.Value?.HasBlockingIssues == true)
            {
                await SelectTaskByIndexAsync(index, cancellationToken);
                return;
            }
        }
    }

    private bool IsTaskEffectivelyEnabled(TaskQueueItemViewModel task)
    {
        return task.IsEnabled is true
            || (task.IsEnabled is null
                && !TaskQueueEnabledState.UsesInvertedNullSemantics(Runtime.ConfigurationService.CurrentConfig));
    }

    private async Task BindSelectedTaskAsync(CancellationToken cancellationToken = default)
    {
        IsSelectedTaskBindingPending = true;
        try
        {
            if (SelectedTaskPanel is not null)
            {
                await RefreshTaskPanelValidationSummaryAsync(SelectedTaskPanel, cancellationToken);
            }
            else
            {
                ResetSelectedTaskValidationSummary();
            }
        }
        finally
        {
            IsSelectedTaskBindingPending = false;
        }
    }

    private void ClearTaskModuleBindings()
    {
        ClearTaskPanels();
        _fallbackStartUpModule.ClearBinding();
        _fallbackFightModule.ClearBinding();
        _fallbackRecruitModule.ClearBinding();
        _fallbackInfrastModule.ClearBinding();
        _fallbackMallModule.ClearBinding();
        _fallbackAwardModule.ClearBinding();
        _fallbackRoguelikeModule.ClearBinding();
        _fallbackReclamationModule.ClearBinding();
        _fallbackSwitchThemeModule.ClearBinding();
        _fallbackOperProgressModule.ClearBinding();
        _fallbackDepotMaintainModule.ClearBinding();
        _fallbackUserDataUpdateModule.ClearBinding();
        _fallbackSingleStepModule.ClearBinding();
        _fallbackCustomModule.ClearBinding();
        ResetSelectedTaskValidationSummary();
    }

    private void ClearTaskPanels()
    {
        foreach (var panel in TaskPanels)
        {
            if (panel.ModuleViewModel is INotifyPropertyChanged typedModule
                && panel.ModuleViewModel is not TaskModuleSettingsViewModelBase)
            {
                typedModule.PropertyChanged -= OnTypedModulePropertyChanged;
            }

            panel.Module.ClearBinding();
        }

        TaskPanels.Clear();
        SelectedTaskPanel = null;
    }

    private void ResetBindingsForStructuralQueueMutation()
    {
        CancelTypedModuleAutoSave();
        CancelPendingBinding();
        ClearTaskModuleBindings();
    }

    private async Task<bool> SaveBoundTaskModulesAsync(CancellationToken cancellationToken = default)
    {
        var succeeded = true;
        var lastErrorMessage = string.Empty;

        foreach (var panel in TaskPanels)
        {
            if (await panel.Module.FlushPendingChangesAsync(cancellationToken))
            {
                continue;
            }

            succeeded = false;
            lastErrorMessage = panel.LastErrorMessage;
        }

        if (!await PostActionModule.FlushPendingChangesAsync(cancellationToken))
        {
            succeeded = false;
            lastErrorMessage = PostActionModule.LastErrorMessage;
        }

        if (succeeded)
        {
            var flushResult = await Runtime.TaskQueueFeatureService.FlushTaskParamWritesAsync(cancellationToken);
            if (!flushResult.Success)
            {
                LastErrorMessage = flushResult.Message;
                await RecordFailedResultAsync("TaskQueue.FlushParams", flushResult, cancellationToken);
                return false;
            }

            return true;
        }

        LastErrorMessage = lastErrorMessage;
        return false;
    }

    public Task<bool> FlushConfigurationSavesForCloseAsync(CancellationToken cancellationToken = default)
    {
        return FlushConfigurationSavesCoreAsync(forProfileSwitch: false, cancellationToken);
    }

    // WPF switches ConfigFactory.CurrentConfig before shutting down, so the exit
    // one-shot reset only runs against the new profile. The source profile's
    // one-shot (null) enabled state is omitted from the saved JSON
    // (DefaultIgnoreCondition.WhenWritingNull) and rehydrates to the
    // BaseTask.IsEnable initializer (true) on the next load, so a profile switch
    // settles pending one-shot states to enabled instead of disabled.
    public Task<bool> FlushConfigurationSavesForProfileSwitchAsync(CancellationToken cancellationToken = default)
    {
        return FlushConfigurationSavesCoreAsync(forProfileSwitch: true, cancellationToken);
    }

    private async Task<bool> FlushConfigurationSavesCoreAsync(bool forProfileSwitch, CancellationToken cancellationToken)
    {
        CancelTypedModuleAutoSave();
        CancelTaskQueueAutoSave();

        await _queueMutationLock.WaitAsync(cancellationToken);
        try
        {
            await WaitForPendingBindingAsync(cancellationToken);
            var oneShotScope = forProfileSwitch
                ? "TaskQueue.OneShotReset.ProfileSwitch"
                : "TaskQueue.OneShotReset.Close";
            var oneShotFailureMessage = forProfileSwitch
                ? "Failed to settle one-shot task enabled states before switching profiles."
                : "Failed to reset one-shot task enabled states before closing.";
            CoreResult<int> oneShotReset;
            try
            {
                oneShotReset = forProfileSwitch
                    ? await Runtime.TaskQueueFeatureService.RehydrateOneShotTaskEnabledStatesForProfileSwitchAsync(cancellationToken)
                    : await Runtime.TaskQueueFeatureService.ConsumeCompletedOneShotTaskEnabledStatesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                LastErrorMessage = oneShotFailureMessage;
                await RecordUnhandledExceptionAsync(
                    oneShotScope,
                    ex,
                    UiErrorCode.SettingsSaveFailed,
                    LastErrorMessage);
                return false;
            }

            if (!oneShotReset.Success)
            {
                LastErrorMessage = oneShotReset.Error?.Message ?? oneShotFailureMessage;
                await RecordErrorAsync(oneShotScope, LastErrorMessage);
                return false;
            }

            if (oneShotReset.Value > 0)
            {
                if (forProfileSwitch)
                {
                    ApplyLocalOneShotTaskEnabledReset(resetValue: true);
                }
                else
                {
                    ApplyLocalOneShotTaskEnabledReset();
                }
            }

            if (CanEdit)
            {
                _suppressModuleAutoSave = true;
                if (!await SaveTypedModulesTrackedAsync(cancellationToken))
                {
                    return false;
                }

                var failedNames = await ConfigurationSaveTracker.Instance.RetryPendingOrFailedAsync(
                    static key => key.StartsWith("TaskQueue.", StringComparison.Ordinal),
                    cancellationToken,
                    Runtime.DiagnosticsService);
                return failedNames.Count == 0;
            }

            ConfigurationSaveTracker.Instance.ClearPending("TaskQueue.TypedModules");
            ConfigurationSaveTracker.Instance.ClearFailure("TaskQueue.TypedModules");
            return true;
        }
        finally
        {
            _suppressModuleAutoSave = false;
            _queueMutationLock.Release();
        }
    }

    private Task<bool> SaveTypedModulesTrackedAsync(CancellationToken cancellationToken = default)
    {
        return ConfigurationSaveTracker.Instance.RunTrackedAsync(
            "TaskQueue.TypedModules",
            ResolveTypedModulesSaveDisplayName(),
            "TaskQueue.TypedModules.Flush",
            Runtime.DiagnosticsService,
            SaveBoundTaskModulesAsync,
            cancellationToken);
    }

    private static string ResolveTypedModulesSaveDisplayName()
    {
        return "一键长草设置";
    }

    private void RegisterTaskQueueSavePending()
    {
        lock (_taskQueueAutoSaveGate)
        {
            ConfigurationSaveTracker.Instance.MarkPending(
                TaskQueueSaveKey,
                ResolveTaskQueueSaveDisplayName(),
                "TaskQueue.Save",
                Runtime.DiagnosticsService,
                SaveTaskQueueCoreAsync);
            _taskQueueAutoSaveCts?.Cancel();
            _taskQueueAutoSaveCts?.Dispose();
            _taskQueueAutoSaveCts = new CancellationTokenSource();
            _ = PersistTaskQueueDebouncedAsync(_taskQueueAutoSaveCts.Token);
        }
    }

    private async Task PersistTaskQueueDebouncedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TaskQueueAutoSaveDelay, cancellationToken);
            await _queueMutationLock.WaitAsync(cancellationToken);
            try
            {
                if (CanEdit)
                {
                    _ = await SaveTaskQueueTrackedAsync(cancellationToken, "TaskQueue.AutoSave");
                }
            }
            finally
            {
                _queueMutationLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Debounced autosave canceled by newer queue changes or an explicit flush.
        }
        catch (Exception ex)
        {
            await RecordUnhandledExceptionAsync(
                "TaskQueue.AutoSave",
                ex,
                UiErrorCode.SettingsSaveFailed,
                "Failed to auto-save the task queue.");
        }
    }

    private Task<bool> SaveTaskQueueTrackedAsync(
        CancellationToken cancellationToken = default,
        string scope = "TaskQueue.Save")
    {
        return ConfigurationSaveTracker.Instance.RunTrackedAsync(
            TaskQueueSaveKey,
            ResolveTaskQueueSaveDisplayName(),
            scope,
            Runtime.DiagnosticsService,
            SaveTaskQueueCoreAsync,
            cancellationToken);
    }

    private async Task<bool> SaveTaskQueueCoreAsync(CancellationToken cancellationToken)
    {
        var result = await Runtime.TaskQueueFeatureService.SaveAsync(cancellationToken);
        if (!result.Success)
        {
            await RecordFailedResultAsync("TaskQueue.Save", result, cancellationToken);
            return false;
        }

        return true;
    }

    private static string ResolveTaskQueueSaveDisplayName()
    {
        return "一键长草";
    }

    private void UpdateDownloadLog(DateTimeOffset timestamp, string level, string message)
    {
        const string updatePrefix = "[update]";
        var isExplicitUpdateLog = message.StartsWith(updatePrefix, StringComparison.OrdinalIgnoreCase);
        if (isExplicitUpdateLog
            || message.Contains("download", StringComparison.OrdinalIgnoreCase)
            || message.Contains("下载", StringComparison.Ordinal))
        {
            var content = isExplicitUpdateLog
                ? message[updatePrefix.Length..].TrimStart()
                : message;
            DownloadLogEntry = new TaskQueueLogEntryViewModel(
                FormatLogTimestamp(timestamp),
                content,
                NormalizeLogLevel(level),
                "DownloadLogBrush");
        }
    }

    private void ClearVisibleRuntimeLogs()
    {
        foreach (var card in LogCards)
        {
            card.Thumbnail = null;
        }

        LogCards.Clear();
        OverlayLogs.Clear();
        NotificationDispatch.ClearHistory();
        NotificationFailureFeedback.ClearDedupe();

        DownloadLogEntry = new TaskQueueLogEntryViewModel(string.Empty, string.Empty, "INFO");
        LastRuntimeStatus = null;
    }

    public void AppendSystemLog(string message, string level = "INFO")
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        AppendLogEntry(
            DateTimeOffset.UtcNow,
            message,
            NormalizeLogLevel(level),
            updateThumbnail: false);
    }

    private string NormalizeLogLevel(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
        {
            return "INFO";
        }

        if (string.Equals(level, "WARN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(level, "WARNING", StringComparison.OrdinalIgnoreCase))
        {
            return "WARN";
        }

        if (string.Equals(level, "ERROR", StringComparison.OrdinalIgnoreCase))
        {
            return "ERROR";
        }

        if (string.Equals(level, "SUCCESS", StringComparison.OrdinalIgnoreCase))
        {
            return "SUCCESS";
        }

        return "INFO";
    }

    private void AppendLogEntry(
        DateTimeOffset timestamp,
        string content,
        string level,
        bool updateThumbnail,
        bool forceScreenshot = false,
        bool notifyActivity = true,
        string? color = null,
        string weight = "Regular",
        LogCardSplitMode splitMode = LogCardSplitMode.None,
        bool publishNotification = true)
    {
        if (notifyActivity)
        {
            // WPF parity (TaskQueueViewModel.AddLog -> RunningState.NotifyOutputActivity):
            // any visible output proves the task is not stalled.
            NotifyOutputActivity();
        }

        var logTime = FormatLogTimestamp(timestamp);
        if (string.IsNullOrWhiteSpace(content) && !updateThumbnail)
        {
            TrimLogCards();
            return;
        }

        var splitBefore = splitMode is LogCardSplitMode.Before or LogCardSplitMode.Both;
        var splitAfter = splitMode is LogCardSplitMode.After or LogCardSplitMode.Both;
        if (splitBefore)
        {
            CreateNewLogCard();
        }

        TaskQueueLogCardViewModel? card = null;
        if (!string.IsNullOrWhiteSpace(content))
        {
            var entry = new TaskQueueLogEntryViewModel(
                logTime,
                NormalizeLogContent(content, logTime),
                level,
                color,
                weight);

            // 每条日志独占一张卡片（8e94f8e ｢修复日志卡片黏连｣）：合并进上一张卡时，
            // 卡片左右两侧的起止时间是卡内首末条的，会与它并不属于的日志行视觉对齐。
            card = CreateNewLogCard();
            card.Append(entry);
            OverlayLogs.Add(entry);
            TrimOverlayLogs();
            if (publishNotification)
            {
                // WPF f9c14e0be1: every displayed line is published through
                // NotificationService.PublishLog, which owns the history and the log-count /
                // content-match delivery trigger. Event lines pass publishNotification: false
                // and are published once by the event dispatcher instead, so the same line can
                // never produce two deliveries.
                NotificationDispatch.PublishLog(
                    NotificationSource.TaskQueue,
                    content,
                    entry.Color ?? MapExternalLogColor(level),
                    timestamp);
            }
        }

        if (updateThumbnail)
        {
            var thumbnailCard = card ?? FindLatestNonEmptyLogCard();
            if (thumbnailCard is not null)
            {
                _ = AttachThumbnailToCardAsync(thumbnailCard, forceScreenshot);
            }
        }

        if (splitAfter)
        {
            CreateNewLogCard();
        }

        TrimLogCards();
    }

    /// <summary>
    /// Creates a fresh log card for the next entry, reusing a trailing empty card
    /// left by a split so split markers never produce blank cards.
    /// </summary>
    private TaskQueueLogCardViewModel CreateNewLogCard()
    {
        if (LogCards.Count > 0 && LogCards[^1].Items.Count == 0)
        {
            return LogCards[^1];
        }

        var card = new TaskQueueLogCardViewModel();
        LogCards.Add(card);
        return card;
    }

    /// <summary>
    /// Drops the oldest cards once the log holds more than <see cref="MaxLogCards"/> entries:
    /// one card per entry means card count grows with log volume, and the log list is not
    /// virtualized.
    /// </summary>
    private void TrimLogCards()
    {
        while (LogCards.Count > MaxLogCards)
        {
            LogCards.RemoveAt(0);
        }
    }

    private TaskQueueLogCardViewModel? FindLatestNonEmptyLogCard()
    {
        for (var i = LogCards.Count - 1; i >= 0; i--)
        {
            if (LogCards[i].Items.Count > 0)
            {
                return LogCards[i];
            }
        }

        return null;
    }

    /// <summary>
    /// Drops the oldest overlay entries once the overlay log holds more than
    /// <see cref="MaxOverlayLogs"/> lines; the overlay keeps a shorter tail than the
    /// main log because it is rendered on top of the game.
    /// </summary>
    private void TrimOverlayLogs()
    {
        while (OverlayLogs.Count > MaxOverlayLogs)
        {
            OverlayLogs.RemoveAt(0);
        }
    }

    private async Task<bool> SelectAndPersistOverlayTargetAsync(
        string targetId,
        CancellationToken cancellationToken,
        bool protectPersistedBinding = false)
    {
        var targetResult = await Runtime.OverlayFeatureService.SelectOverlayTargetAsync(targetId, cancellationToken);
        if (!await ApplyResultAsync(targetResult, "Overlay.Select", cancellationToken))
        {
            return false;
        }

        SelectedOverlayTarget = OverlayTargets.FirstOrDefault(t => string.Equals(t.Id, targetId, StringComparison.Ordinal))
                                ?? SelectedOverlayTarget
                                ?? new OverlayTarget(targetId, targetId, false);

        // WPF parity (freeze 23ddd27): the toggle path re-resolves the persisted identity like WPF
        // LoadConfig → SetTargetHwnd(found, persist:false), so an automatic fallback selection must
        // not overwrite a persisted native binding while the bound target is temporarily absent.
        // Explicit picks (ApplyOverlayTargetAsync) always persist like WPF ChooseOverlayTarget →
        // SetTargetHwnd(persist: true).
        if (!protectPersistedBinding
            || OverlayTargetPersistence.ShouldPersistResolvedSelection(
                SelectedOverlayTarget,
                Runtime.ConfigurationService.CurrentConfig.GlobalValues))
        {
            await PersistOverlayTargetSelectionBestEffortAsync(SelectedOverlayTarget, cancellationToken);
        }

        return true;
    }

    private async Task PersistOverlayTargetSelectionBestEffortAsync(
        OverlayTarget? selectedTarget,
        CancellationToken cancellationToken)
    {
        if (selectedTarget is null)
        {
            return;
        }

        _ = await RunTrackedConfigurationSaveAsync(
            "Overlay.TargetSelection",
            "悬浮窗目标",
            "Overlay.SaveTarget",
            ct => Runtime.SettingsFeatureService.SaveGlobalSettingsAsync(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ConfigurationKeys.OverlayTarget] = OverlayTargetPersistence.Serialize(selectedTarget),
                    [ConfigurationKeys.OverlayPreviewPinned] = OverlayTargetPersistence.SerializePreviewPreference(selectedTarget),
                },
                ct),
            cancellationToken);
    }

    private void OnOverlaySharedStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(OverlaySharedState.Visible), StringComparison.Ordinal)
            || string.Equals(e.PropertyName, nameof(OverlaySharedState.SelectedTargetId), StringComparison.Ordinal)
            || string.Equals(e.PropertyName, nameof(OverlaySharedState.Mode), StringComparison.Ordinal)
            || string.Equals(e.PropertyName, nameof(OverlaySharedState.StatusMessage), StringComparison.Ordinal))
        {
            if (Dispatcher.UIThread.CheckAccess() || Avalonia.Application.Current is null)
            {
                SyncOverlayPresentationFromSharedState();
                return;
            }

            Dispatcher.UIThread.Post(SyncOverlayPresentationFromSharedState);
        }
    }

    private void SyncOverlayPresentationFromSharedState()
    {
        if (_overlayVisible != _overlaySharedState.Visible)
        {
            _overlayVisible = _overlaySharedState.Visible;
            OnPropertyChanged(nameof(OverlayVisible));
        }

        if (_overlayMode != _overlaySharedState.Mode)
        {
            _overlayMode = _overlaySharedState.Mode;
            OnPropertyChanged(nameof(OverlayMode));
            OnPropertyChanged(nameof(IsOverlayHiddenMode));
            OnPropertyChanged(nameof(IsOverlayPreviewMode));
            OnPropertyChanged(nameof(IsOverlayNativeMode));
        }

        if (!string.IsNullOrWhiteSpace(_overlaySharedState.StatusMessage)
            && !string.Equals(_overlayStatusText, _overlaySharedState.StatusMessage, StringComparison.Ordinal))
        {
            _overlayStatusText = _overlaySharedState.StatusMessage;
            OnPropertyChanged(nameof(OverlayStatusText));
        }

        SyncSelectedOverlayTargetFromSharedState();
        OnPropertyChanged(nameof(OverlayTargetSummaryText));
        OnPropertyChanged(nameof(OverlayButtonToolTip));
    }

    private void SyncSelectedOverlayTargetFromSharedState()
    {
        if (OverlayTargets.Count == 0 || string.IsNullOrWhiteSpace(_overlaySharedState.SelectedTargetId))
        {
            OnPropertyChanged(nameof(OverlayTargetSummaryText));
            return;
        }

        var selected = OverlayTargets.FirstOrDefault(target =>
            string.Equals(target.Id, _overlaySharedState.SelectedTargetId, StringComparison.Ordinal));
        if (selected is null || Equals(_selectedOverlayTarget, selected))
        {
            OnPropertyChanged(nameof(OverlayTargetSummaryText));
            return;
        }

        _selectedOverlayTarget = selected;
        OnPropertyChanged(nameof(SelectedOverlayTarget));
        OnPropertyChanged(nameof(OverlayTargetSummaryText));
        OnPropertyChanged(nameof(OverlayButtonToolTip));
    }

    private static string NormalizeLogContent(string? content, string displayTime)
    {
        var text = string.IsNullOrWhiteSpace(content) ? "-" : content.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return "-";
        }

        if (text.StartsWith(displayTime, StringComparison.Ordinal))
        {
            text = text[displayTime.Length..].TrimStart();
        }

        return string.IsNullOrWhiteSpace(text) ? "-" : text;
    }

    private async Task AttachThumbnailToCardAsync(TaskQueueLogCardViewModel card, bool forceScreenshot)
    {
        if (!await _logThumbnailSemaphore.WaitAsync(100))
        {
            return;
        }

        try
        {
            var imageResult = await Runtime.CoreBridge.GetImageAsync();
            if (!imageResult.Success || imageResult.Value is null || imageResult.Value.Length == 0)
            {
                return;
            }

            using var stream = new MemoryStream(imageResult.Value, writable: false);
            var bitmap = new Bitmap(stream);
            if (Dispatcher.UIThread.CheckAccess())
            {
                if (!LogCards.Contains(card))
                {
                    bitmap.Dispose();
                    return;
                }

                card.Thumbnail = bitmap;
                TrimLogThumbnails();
            }
            else
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!LogCards.Contains(card))
                    {
                        bitmap.Dispose();
                        return;
                    }

                    card.Thumbnail = bitmap;
                    TrimLogThumbnails();
                });
            }
        }
        catch
        {
            if (forceScreenshot)
            {
                // Ignore screencap errors for log card UI.
            }
        }
        finally
        {
            _logThumbnailSemaphore.Release();
        }
    }

    private void TrimLogThumbnails()
    {
        // WPF parity (ConfigurationHelper.GetValue is profile-first with global fallback): honor
        // imported profile-scoped values even before a GUI save promotes them to global scope.
        var maxThumbnails = Math.Max(
            0,
            TryReadProfileInt(
                Runtime.ConfigurationService.CurrentConfig,
                MAAUnified.Compat.Constants.ConfigurationKeys.MaxNumberOfLogThumbnails,
                100));
        if (maxThumbnails == 0)
        {
            foreach (var card in LogCards)
            {
                card.Thumbnail = null;
            }

            return;
        }

        var cardsWithThumbnails = LogCards
            .Where(static card => card.Thumbnail is not null)
            .ToList();
        if (cardsWithThumbnails.Count <= maxThumbnails)
        {
            return;
        }

        for (var i = 0; i < cardsWithThumbnails.Count - maxThumbnails; i++)
        {
            cardsWithThumbnails[i].Thumbnail = null;
        }
    }

    /// <summary>
    /// Renders the Core callback log line.
    /// </summary>
    /// <param name="callback">Core callback.</param>
    /// <param name="payload">Parsed callback payload.</param>
    /// <param name="taskIndex">Resolved queue index.</param>
    /// <param name="publishNotification">
    /// False for lines that are also published as a notification event: the event dispatcher
    /// owns history and the delivery trigger, so the line must not enter the log pipeline twice
    /// (WPF f9c14e0be1 keeps <c>DisplayLog</c> presentation-only).
    /// </param>
    private void AppendWpfCallbackLog(
        CoreCallbackEvent callback,
        CallbackPayload payload,
        int? taskIndex,
        bool publishNotification = true)
    {
        if (IsSuppressedWpfTaskChainLog(callback.MsgName, payload.TaskChain))
        {
            return;
        }

        TaskQueueCallbackUserLog? log = callback.MsgName switch
        {
            "TaskChainStart" => BuildTaskChainStartLog(taskIndex, payload.TaskChain),
            "TaskChainCompleted" => BuildTaskChainCompletedLog(taskIndex, payload.TaskChain),
            "TaskChainError" => BuildTaskChainErrorLog(payload),
            "TaskChainExtraInfo" => BuildTaskChainExtraInfoLog(payload),
            "SubTaskError" => BuildSubTaskErrorLog(payload, taskIndex),
            "SubTaskStart" => BuildSubTaskStartLog(payload),
            "SubTaskCompleted" => BuildSubTaskCompletedLog(payload, taskIndex),
            "SubTaskExtraInfo" => BuildSubTaskExtraInfoLog(payload, taskIndex),
            _ => null,
        };

        if (!log.HasValue)
        {
            return;
        }

        var value = log.Value;
        if (string.IsNullOrWhiteSpace(value.Content) && !value.UpdateThumbnail)
        {
            return;
        }

        AppendLogEntry(
            timestamp: callback.Timestamp,
            content: value.Content,
            level: value.Level,
            updateThumbnail: value.UpdateThumbnail,
            forceScreenshot: value.ForceScreenshot,
            color: value.Color,
            weight: value.Weight,
            splitMode: value.SplitMode,
            publishNotification: publishNotification);
    }

    private static bool IsSuppressedWpfTaskChainLog(string? msgName, string? taskChain)
    {
        return !string.IsNullOrWhiteSpace(msgName)
            && (msgName.StartsWith("TaskChain", StringComparison.Ordinal)
                || string.Equals(msgName, "AllTasksCompleted", StringComparison.Ordinal))
            && string.Equals(TaskModuleTypes.Normalize(taskChain), "CloseDown", StringComparison.OrdinalIgnoreCase);
    }

    // WPF dev-v2 (AsstProxy.cs, 01184e2484): the post-battle drop node behaves exactly like the
    // in-battle one, so both stop the queue.
    private static bool IsOfflineConfirmTask(string? task)
    {
        return string.Equals(task, "OfflineConfirm", StringComparison.Ordinal)
               || string.Equals(task, "OfflineConfirmAfterBattle", StringComparison.Ordinal);
    }

    // WPF dev-v2 (e4897cd512): Core strips the `@` prefix from callback node names, so the
    // StartUp@OfflineConfirm reconnect node reports as a plain OfflineConfirm. Only the task
    // chain tells them apart, and StartUp must keep running instead of stopping the queue.
    private static bool IsStartUpTaskChain(string? taskChain)
    {
        return string.Equals(TaskModuleTypes.Normalize(taskChain), TaskModuleTypes.StartUp, StringComparison.OrdinalIgnoreCase);
    }

    private TaskQueueCallbackUserLog BuildTaskChainStartLog(int? taskIndex, string? taskChain)
    {
        return new(
            Content: GetRootText("StartTask", "Start task: ") + ResolveTaskLogName(taskIndex, taskChain),
            SplitMode: LogCardSplitMode.Before);
    }

    private TaskQueueCallbackUserLog BuildTaskChainCompletedLog(int? taskIndex, string? taskChain)
    {
        var content = GetRootText("CompleteTask", "Complete task: ") + ResolveTaskLogName(taskIndex, taskChain);
        if (string.Equals(TaskModuleTypes.Normalize(taskChain), TaskModuleTypes.Fight, StringComparison.OrdinalIgnoreCase)
            && _fightSanityCurrent.HasValue
            && _fightSanityMax.HasValue)
        {
            content += Environment.NewLine + string.Format(
                GetRootText("CurrentSanity", "Sanity: {0}/{1}  "),
                _fightSanityCurrent.Value,
                _fightSanityMax.Value);
        }

        if (taskIndex is int index
            && _taskChainStartedAt.Remove(index, out var startedAt))
        {
            // WPF 8a347797a9 的用时段；本次对齐只接了根文本，key 必须用五语言已有的点分键，
            // 旧的 ｢TaskTime｣ 在 resx 里不存在，会一直落到英文兜底。
            content += Environment.NewLine + string.Format(
                GetRootText("TaskQueue.TaskTime", "(in {0})"),
                Stopwatch.GetElapsedTime(startedAt).ToString(@"h\h\ m\m\ s\s"));
        }

        // WPF logs TaskChainCompleted with the default trace color and does not
        // refresh the card screenshot (AsstProxy.ProcTaskChainMsg); AddLog is called
        // without a split so the completion line stays on the task-start card.
        return new(content);
    }

    private TaskQueueCallbackUserLog BuildTaskChainErrorLog(CallbackPayload payload)
    {
        var taskChain = payload.TaskChain;
        var displayName = ResolveModuleDisplayName(taskChain ?? "TaskQueue");
        // Core reports the TaskExceptionKind of a crashed task chain in `details.error`
        // (Assistant.cpp task_exception_name); plain recognition failures have no such field.
        // WPF dev-v2 c3b21524ea / 75273dfca8 classify it into dedicated texts and mark the
        // session as restart-required for a removed DirectML device.
        switch (GetStringValue(payload.Details, "error"))
        {
            case "GpuDeviceRemoved":
                Runtime.MarkRequiresRestart("TaskChainError.GpuDeviceRemoved");
                return new(
                    Content: string.Format(
                        GetRootText(
                            "GpuDeviceRemovedRestartRequired",
                            "The {0} task stopped because the GPU inference device became unavailable, possibly after a graphics driver update or GPU reset. {key=RestartRecommendation}"),
                        displayName),
                    Level: "ERROR",
                    UpdateThumbnail: true,
                    ForceScreenshot: true);
            case "OutOfMemory":
                return new(
                    Content: string.Format(
                        GetRootText(
                            "OutOfMemoryError",
                            "The {0} task stopped due to insufficient memory. Close some programs or restart MAA and try again"),
                        displayName),
                    Level: "ERROR",
                    UpdateThumbnail: true,
                    ForceScreenshot: true);
            default:
                return new(
                    Content: GetRootText("TaskError", "Task error: ") + displayName,
                    Level: "ERROR",
                    UpdateThumbnail: true,
                    ForceScreenshot: true);
        }
    }

    private TaskQueueCallbackUserLog? BuildTaskChainExtraInfoLog(CallbackPayload payload)
    {
        if (!string.Equals(payload.What, "RoutingRestart", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!string.Equals(payload.Why, "TooManyBattlesAhead", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var cost = GetIntValue(payload.Root, "node_cost")?.ToString() ?? "?";
        return new(
            Content: string.Format(
                GetRootText("RoutingRestartTooManyBattles", "Too many battles ahead: {0}, restarting route"),
                cost),
            Level: "WARN");
    }

    /// <summary>
    /// WPF parity (AsstProxy AllTasksComplete + SettingsViewModel.DidYouBuyWine): when the main task
    /// queue completes and the current profile has an enabled Mall task whose buy-first list contains
    /// wine, unlock the Pallas language and switch to it (Avalonia applies the language live, so no
    /// WPF-style restart prompt is needed).
    /// </summary>
    private async Task TryTriggerPallasWineAsync(DateTimeOffset timestamp)
    {
        try
        {
            if (Runtime.UiLanguageCoordinator is not UiLanguageCoordinator coordinator)
            {
                return;
            }

            var config = Runtime.ConfigurationService.CurrentConfig;
            var clientType = TryReadProfileString(config, ConfigurationKeys.ClientType, string.Empty);
            if (!PallasLanguageState.DidYouBuyWine(config, clientType, timestamp.UtcDateTime))
            {
                return;
            }

            var result = await coordinator.DrinkWineAsync(clientType);
            if (result.Success)
            {
                _ = Runtime.AchievementTrackerService.Unlock("PallasCheers");
            }

            await RecordEventAsync(
                "TaskQueue.Pallas.DrinkWine",
                $"Pallas wine trigger: success={result.Success}; message={result.Message}");
        }
        catch (Exception ex)
        {
            await RecordErrorAsync("TaskQueue.Pallas.DrinkWine", "Pallas wine trigger failed.", ex);
        }
    }

    /// <summary>
    /// WPF parity (cda1c3b07f AddTaskCompletionLog): when the run had errors the headline is red
    /// and stands alone, while the sanity report stays in the following card so the whole card
    /// does not turn red. Both lines are presentation-only; the completion event publishes once.
    /// </summary>
    private void AppendTaskCompletionLog(DateTimeOffset timestamp, bool hasTaskErrors)
    {
        var content = BuildAllTasksCompletedLogText(timestamp, hasTaskErrors);
        if (!hasTaskErrors)
        {
            AppendLogEntry(
                timestamp,
                content,
                "INFO",
                updateThumbnail: false,
                splitMode: LogCardSplitMode.Both,
                publishNotification: false);
            return;
        }

        var (headline, extraContent) = SplitTaskCompletionLog(content);
        AppendLogEntry(
            timestamp,
            headline,
            "ERROR",
            updateThumbnail: false,
            splitMode: string.IsNullOrWhiteSpace(extraContent) ? LogCardSplitMode.Both : LogCardSplitMode.Before,
            publishNotification: false);
        if (!string.IsNullOrWhiteSpace(extraContent))
        {
            AppendLogEntry(
                timestamp,
                extraContent,
                "INFO",
                updateThumbnail: false,
                splitMode: LogCardSplitMode.After,
                publishNotification: false);
        }
    }

    private static (string Headline, string ExtraContent) SplitTaskCompletionLog(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return (string.Empty, string.Empty);
        }

        var firstLineEnd = content.IndexOf('\n');
        if (firstLineEnd < 0)
        {
            return (content, string.Empty);
        }

        var headline = content[..firstLineEnd].TrimEnd('\r');
        var extraContent = content[(firstLineEnd + 1)..].TrimStart('\r', '\n');
        return (headline, extraContent);
    }

    /// <summary>
    /// WPF parity (cda1c3b07f BuildTaskErrorSummaryLog): the failed task names snapshot reused by
    /// the completion log and the external notification body.
    /// </summary>
    private string BuildTaskErrorSummaryLog(IReadOnlyList<string> failedTaskNames)
    {
        if (failedTaskNames.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(GetRootText("TaskErrorSummaryTitle", "Errors occurred in this run:"));
        foreach (var taskName in failedTaskNames)
        {
            builder.AppendLine();
            builder.AppendFormat(GetRootText("TaskErrorSummaryItem", "{0}"), taskName);
        }

        return builder.ToString().TrimEnd();
    }

    private string BuildAllTasksCompletedLogText(DateTimeOffset timestamp, bool hasTaskErrors)
    {
        var content = BuildAllTasksCompletedTitle(timestamp, hasTaskErrors);
        var sanityReport = BuildSanityRecoveryReport(timestamp);
        if (!string.IsNullOrWhiteSpace(sanityReport))
        {
            content += Environment.NewLine + sanityReport;
        }

        return content;
    }

    private string BuildAllTasksCompletedTitle(DateTimeOffset timestamp, bool hasTaskErrors)
    {
        var startedAt = _runStartedAt ?? timestamp;
        var duration = timestamp.ToLocalTime() - startedAt.ToLocalTime();
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        // WPF cda1c3b07f: a run that had failed tasks reports the completion with a warning title.
        return string.Format(
            hasTaskErrors
                ? GetRootText("TaskCompletedWithErrors", "All task(s) completed with errors!\n(in {0})")
                : GetRootText("AllTasksComplete", "All task(s) completed!\n(in {0})"),
            duration.ToString(@"h\h\ m\m\ s\s"));
    }

    private string BuildAllTasksCompletedMessage(DateTimeOffset timestamp)
    {
        var startedAt = _runStartedAt ?? timestamp;
        var duration = timestamp.ToLocalTime() - startedAt.ToLocalTime();
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        return GetRootText(
                "AllTaskCompleteContent",
                "MAA has completed all tasks under the {Preset} configuration on {DateTime} (in {TimeDiff})")
            .Replace("{DateTime}", timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), StringComparison.Ordinal)
            .Replace("{Preset}", Runtime.ConfigurationService.CurrentConfig.CurrentProfile, StringComparison.Ordinal)
            .Replace("{TimeDiff}", duration.ToString(@"h\h\ m\m\ s\s"), StringComparison.Ordinal);
    }

    private string BuildAllTasksCompletedExternalMessage(
        DateTimeOffset timestamp,
        bool hasTaskErrors,
        IReadOnlyList<string> failedTaskNames)
    {
        var message = BuildAllTasksCompletedMessage(timestamp);
        if (hasTaskErrors)
        {
            // WPF cda1c3b07f: keep the completion context (time/profile) and append the error
            // list so the external body does not end up being only the failure names.
            message += Environment.NewLine + BuildTaskErrorSummaryLog(failedTaskNames);
        }

        // WPF f9c14e0be1: the delivery section decides how many earlier log lines travel with
        // the notification; the legacy ｢include details｣ flag maps to IncludePreviousLogs with
        // a 100-line cap (ExternalNotificationDeliveryPolicy.FromConfig).
        var sanityReport = BuildSanityRecoveryReport(timestamp);
        var body = new StringBuilder(message);
        if (!string.IsNullOrWhiteSpace(sanityReport))
        {
            body.AppendLine();
            body.Append(sanityReport);
        }

        return NotificationDispatch.BundleHistory(body.ToString(), timestamp);
    }

    private TaskQueueCallbackUserLog? BuildSubTaskErrorLog(CallbackPayload payload, int? taskIndex)
    {
        return payload.SubTask switch
        {
            "StartGameTask" => new(GetRootText("FailedToOpenClient", "Failed to open the client. Please check the configuration file"), "ERROR"),
            "StopGameTask" => new(GetRootText("CloseArknightsFailed", "Shutdown Arknights failed"), "ERROR"),
            "AutoRecruitTask" => new(
                $"{payload.Why ?? GetRootText("ErrorOccurred", "Error occurred")}, {GetRootText("HasReturned", "Has returned")}",
                "ERROR"),
            "RecognizeDrops" => new(GetRootText("DropRecognitionError", "Drops recognition error"), "ERROR"),
            "ReportToPenguinStats" => BuildPenguinUploadFailureLog(payload, taskIndex),
            "CheckStageValid" => new(GetRootText("TheEx", "No bonus stage, stopped"), "ERROR"),
            _ => null,
        };
    }

    /// <summary>
    /// WPF parity (2e0ff15edd, AsstProxy.ProcSubTaskError): <c>ProcessTask</c> reports
    /// <c>what = UnknownTask</c> when the recognition list references a task name that is not
    /// defined in the loaded resource. Resource and application version therefore disagree, so
    /// the run must stop and all new starts must be blocked until the resources are repaired.
    /// </summary>
    /// <param name="payload">Parsed SubTaskError payload.</param>
    /// <param name="unknownTasks">任务名列表（可能为空：details 缺失时仍按资源破损处理）。</param>
    /// <returns>是否为未定义任务回调。</returns>
    private static bool TryGetUnknownTaskNames(CallbackPayload payload, out IReadOnlyList<string> unknownTasks)
    {
        unknownTasks = [];
        if (!string.Equals(payload.What, "UnknownTask", StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(payload.SubTask)
            && !string.Equals(payload.SubTask, "ProcessTask", StringComparison.Ordinal))
        {
            return false;
        }

        if (payload.Details?["tasks"] is JsonArray tasks)
        {
            unknownTasks = tasks
                .Select(static node => node?.ToString().Trim() ?? string.Empty)
                .Where(static name => name.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        return true;
    }

    private async Task HandleUnknownTaskInChainAsync(
        CoreCallbackEvent callback,
        IReadOnlyList<string> unknownTasks)
    {
        var listed = unknownTasks.Count == 0 ? "<unknown>" : string.Join(", ", unknownTasks);
        var message = string.Format(
            CultureInfo.CurrentCulture,
            GetRootText(
                "UnknownTaskInChain",
                "The task chain references an undefined task ({0}). The resource may be damaged or mismatched with the application version. Tasks have been stopped."),
            listed);
        LastErrorMessage = message;

        var alreadyBroken = Runtime.IsResourceBroken;
        Runtime.MarkResourceBroken($"TaskQueue.SubTaskError.UnknownTask:{listed}");
        if (!alreadyBroken)
        {
            // WPF logs the formatted error, then shows the repair prompt. The queue panel gets
            // both the error and the repair guidance so the block is never silent.
            AppendLogEntry(callback.Timestamp, message, "ERROR", updateThumbnail: false);
            AppendLogEntry(
                callback.Timestamp,
                GetRootText(
                    "ResourceBrokenRepairGuidance",
                    "Go to Settings > Version update to check for a resource update (or download the full package again) and restart MAA. The block is lifted once the resources reload successfully."),
                "WARNING",
                updateThumbnail: false,
                notifyActivity: false);
        }

        await RecordFailedResultAsync(
            "TaskQueue.SubTaskError.UnknownTask",
            UiOperationResult.Fail(UiErrorCode.ResourceBroken, message),
            CancellationToken.None);

        // 只有主队列持有的运行才由本页停止：Copilot/工具箱的运行归各自页面收尾，
        // 这里只置资源破损位拦截后续启动（WPF 只有一个任务队列，故直接停止）。
        if (Interlocked.CompareExchange(ref _resourceBrokenStopRequested, 1, 0) == 0
            && Runtime.SessionService.IsRunOwner(TaskQueueRunOwner)
            && CurrentSessionState is SessionState.Running or SessionState.Stopping)
        {
            _ = StopAsync(userInitiated: false);
        }
    }

    private void QueueAutomaticNotifications(
        CoreCallbackEvent callback,
        CallbackPayload payload,
        int? taskIndex,
        string runId)
    {
        if (IsSuppressedWpfTaskChainLog(callback.MsgName, payload.TaskChain))
        {
            return;
        }

        if (string.Equals(callback.MsgName, "TaskChainError", StringComparison.Ordinal)
            && string.Equals(TaskModuleTypes.Normalize(payload.TaskChain), TaskModuleTypes.Recruit, StringComparison.OrdinalIgnoreCase))
        {
            // WPF f9c14e0be1 keeps the recruit recognition tips on the toast channel only; they
            // never select an external delivery switch.
            var recognitionError = NormalizeNotificationText(
                GetRootText("IdentifyTheMistakes", "Recognition error"),
                "Recognition error");
            QueueSystemNotificationOnly(new TaskQueueSystemNotification(
                recognitionError,
                string.Empty,
                "TaskQueue.Notification.RecruitRecognitionError",
                "recruit recognition failure"));
        }

        switch (callback.MsgName)
        {
            case "AllTasksCompleted":
                DispatchCompletionNotification(callback, runId);
                break;
            case "TaskChainError":
                DispatchTaskChainErrorNotification(callback, payload);
                break;
        }
    }

    /// <summary>
    /// WPF parity (AsstProxy.AllTasksCompleted + NotificationService.Notify): the completion event
    /// is published once per run, carries the pre-bundled completion body plus the error summary,
    /// and is the only owner of the completion toast/external delivery.
    /// </summary>
    private void DispatchCompletionNotification(CoreCallbackEvent callback, string runId)
    {
        var failedTaskNames = GetFailedTaskNames();
        var hasTaskErrors = failedTaskNames.Length > 0;
        var title = BuildAllTasksCompletedTitle(callback.Timestamp, hasTaskErrors);

        QueueEventNotification(
            new TaskQueueSystemNotification(
                NormalizeNotificationText(title, "All tasks completed"),
                BuildSanityRecoveryReport(callback.Timestamp) ?? string.Empty,
                "TaskQueue.Notification.Complete",
                "task completion",
                BuildAllTasksCompletedExternalMessage(callback.Timestamp, hasTaskErrors, failedTaskNames),
                NotificationKind.TaskComplete),
            BuildAllTasksCompletedLogText(callback.Timestamp, hasTaskErrors),
            callback.Timestamp,
            $"TaskQueue.AllTasksCompleted:{runId}",
            recordHistory: true,
            sendExternal: true);
    }

    /// <summary>
    /// WPF parity (f9c14e0be1 AsstProxy.TaskChainError): a task-queue chain error is a TaskError
    /// event, so the error switch and the system notification both fire from the same publish.
    /// </summary>
    private void DispatchTaskChainErrorNotification(CoreCallbackEvent callback, CallbackPayload payload)
    {
        var taskFailureLog = BuildTaskChainErrorLog(payload);
        var content = NormalizeNotificationText(taskFailureLog.Content, "Task failed");
        QueueEventNotification(
            new TaskQueueSystemNotification(
                content,
                string.Empty,
                "TaskQueue.Notification.Error",
                "task failure",
                content,
                NotificationKind.TaskError,
                "ERROR"),
            taskFailureLog.Content,
            callback.Timestamp,
            dedupeKey: null,
            recordHistory: true,
            sendExternal: true);
    }

    private void QueueSpecialCallbackNotification(string callbackName, CallbackPayload payload)
    {
        TaskQueueSystemNotification? notification = null;
        var sendExternal = false;
        string? displayContent = null;
        var logLevel = "INFO";
        if (string.Equals(callbackName, "SubTaskStart", StringComparison.Ordinal)
            && string.Equals(payload.SubTask, "ProcessTask", StringComparison.OrdinalIgnoreCase))
        {
            var task = GetStringValue(payload.Details, "task");
            if (string.Equals(task, "FightMissionFailedAndStop", StringComparison.Ordinal))
            {
                // WPF f9c14e0be1: fight failure is a TaskError event and feeds the error switch.
                var text = GetRootText("FightMissionFailedAndStop", "Proxy failed too many times, task stopped");
                notification = new(text, string.Empty, "TaskQueue.Notification.FightStopped", "fight mission failure", text, NotificationKind.TaskError, "ERROR");
                sendExternal = true;
            }
            else if (string.Equals(task, "CheckEncounter-Uncollected", StringComparison.Ordinal))
            {
                // WPF f9c14e0be1: the interactive-exhibition prompt is a TaskComplete event; the
                // display callback writes the warning line (this pipeline task has no log of its
                // own), so the completion switch sends a notification as a side effect.
                var title = GetRootText(
                    "Toolbox.MiniGame.InteractiveExhibition.UncollectedNotification.Title",
                    "Interactive Exhibition: Unrecorded Wonder Found");
                var content = GetRootText(
                    "Toolbox.MiniGame.InteractiveExhibition.UncollectedNotification.Content",
                    "MAA has stopped exploring. Return to the game and complete the battle manually.");
                notification = new(title, content, "TaskQueue.Notification.Uncollected", "interactive exhibition uncollected", content, NotificationKind.TaskComplete, "WARN");
                sendExternal = true;
                displayContent = content;
                logLevel = "WARN";
            }
            else if (IsOfflineConfirmTask(task) && !IsStartUpTaskChain(payload.TaskChain))
            {
                // WPF dev-v2 (01184e2484, e4897cd512): a dropped connection always stops the
                // queue; the removed restart-on-drop switch no longer gates the stop. StartUp
                // is exempt because it reconnects as part of its launch flow.
                var text = GetRootText("GameDrop", "Game disconnected, stopping tasks");
                notification = new(text, string.Empty, "TaskQueue.Notification.Offline", "game disconnect", text, NotificationKind.TaskError, "ERROR");
                sendExternal = true;
                _ = StopAsync(userInitiated: false);
            }
        }
        else if (string.Equals(callbackName, "SubTaskExtraInfo", StringComparison.Ordinal))
        {
            var title = GetRootText("RecruitingTips", "Recruiting Tips");
            switch (payload.What)
            {
                case "RecruitSpecialTag":
                    {
                        var specialTag = GetStringValue(payload.Details, "tag");

                        // WPF suppresses the toast for the support-machine tag when
                        // level-1 recruitment is still allowed (NotChooseLevel1 == false).
                        if (string.Equals(specialTag, "支援机械", StringComparison.Ordinal) && !RecruitModule.NotChooseLevel1)
                        {
                            break;
                        }

                        if (!string.IsNullOrWhiteSpace(specialTag))
                        {
                            notification = new(title, specialTag, "TaskQueue.Notification.RecruitTag", "recruitment tag");
                        }

                        break;
                    }

                case "RecruitPreservedTag":
                case "RecruitRobotTag":
                    var preservedTag = GetStringValue(payload.Details, "tag");
                    if (!string.IsNullOrWhiteSpace(preservedTag))
                    {
                        notification = new(title, preservedTag, "TaskQueue.Notification.RecruitTag", "recruitment tag");
                    }

                    break;
                case "RecruitResult":
                    var level = GetIntValue(payload.Details, "level") ?? 0;
                    if (level >= 5)
                    {
                        notification = new(
                            string.Format(GetRootText("RecruitmentOfStar", "{0}★ has been recruited!"), level),
                            new string('\u2605', level),
                            "TaskQueue.Notification.RecruitResult",
                            "high-rarity recruitment result");
                    }

                    break;
            }
        }

        if (!notification.HasValue)
        {
            return;
        }

        var value = notification.Value;
        if (displayContent is not null)
        {
            // The pipeline task itself logs nothing; the display callback owns the warning line
            // while the dispatcher owns history and delivery for the same publication.
            QueueEventNotification(
                value,
                value.Message,
                timestamp: null,
                dedupeKey: null,
                recordHistory: true,
                sendExternal: sendExternal,
                display: () => AppendLogEntry(
                    DateTimeOffset.Now,
                    displayContent,
                    logLevel,
                    updateThumbnail: true,
                    publishNotification: false));
            return;
        }

        if (sendExternal)
        {
            QueueEventNotification(value, value.ExternalMessage ?? value.Message, timestamp: null, dedupeKey: null, recordHistory: true, sendExternal: true);
            return;
        }

        QueueSystemNotificationOnly(value);
    }

    /// <summary>
    /// WPF parity (RunningState.NotifyOutputActivity / ResetStallTimer, 24639a0fdd): every log
    /// line is ｢output activity｣ and restarts the stall watch from the configured stall timeout.
    /// Only a run in progress is watched; logs during connect or post-actions never arm it.
    /// </summary>
    private void NotifyOutputActivity()
    {
        if (Runtime.SessionService.CurrentState is not (SessionState.Running or SessionState.Stopping))
        {
            return;
        }

        StartOrResetStallReminder();
    }

    private void StartOrResetStallReminder()
    {
        CancelStallReminder();
        _stallReminderCount = 0;
        var config = Runtime.ConfigurationService.CurrentConfig;
        if (!TryReadProfileBool(config, ConfigurationKeys.StallTimeoutEnabled, true))
        {
            return;
        }

        var stallMinutes = Math.Clamp(
            TryReadProfileInt(config, ConfigurationKeys.StallTimeoutMinutes, DefaultStallTimeoutMinutes),
            0,
            MaxTimeoutMinutes);
        if (stallMinutes <= 0)
        {
            return;
        }

        var reminderMinutes = Math.Clamp(
            TryReadProfileInt(config, ConfigurationKeys.ReminderIntervalMinutes, DefaultReminderIntervalMinutes),
            1,
            MaxTimeoutMinutes);
        _stallReminderCts = new CancellationTokenSource();
        _ = RunStallReminderLoopAsync(stallMinutes, reminderMinutes, _stallReminderCts.Token);
    }

    private async Task RunStallReminderLoopAsync(
        int stallMinutes,
        int reminderMinutes,
        CancellationToken cancellationToken)
    {
        try
        {
            // First fire uses the stall timeout; later fires use the reminder interval while the
            // accumulated minutes keep growing, exactly like WPF RunningState.StallTimer_Elapsed.
            await Task.Delay(ScaleMinutes(stallMinutes), cancellationToken);
            while (true)
            {
                if (Runtime.SessionService.CurrentState is not (SessionState.Running or SessionState.Stopping))
                {
                    return;
                }

                _stallReminderCount++;
                var accumulatedMinutes = stallMinutes + ((_stallReminderCount - 1) * reminderMinutes);
                var message = string.Format(
                    GetRootText(
                        "TaskQueue.Stall.Warning",
                        "The task has been running for over {0} minutes (currently {1} minutes). Manual intervention may be required."),
                    stallMinutes,
                    accumulatedMinutes);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    // A stalled notification is not output activity; re-arming would turn the
                    // reminder interval back into the full stall timeout.
                    var timestamp = DateTimeOffset.Now;
                    AppendLogEntry(
                        timestamp,
                        message,
                        "WARN",
                        updateThumbnail: false,
                        notifyActivity: false,
                        publishNotification: false);
                    // WPF f9c14e0be1: the stall reminder travels through both the system toast and
                    // the external channels; the dispatcher owns the single publication.
                    QueueEventNotification(
                        new TaskQueueSystemNotification(
                            message,
                            string.Empty,
                            "TaskQueue.Notification.Stalled",
                            "task output stalled",
                            NotificationDispatch.BundleHistory(string.Empty, timestamp),
                            NotificationKind.Stalled,
                            "WARN"),
                        message,
                        timestamp,
                        dedupeKey: null,
                        recordHistory: true,
                        sendExternal: true);
                });
                _ = Runtime.AchievementTrackerService.Unlock("LongTaskTimeout");

                await Task.Delay(ScaleMinutes(reminderMinutes), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private TimeSpan ScaleMinutes(int minutes)
        => TimeSpan.FromTicks(SettingsMinuteUnit.Ticks * Math.Max(0, minutes));

    private void CancelStallReminder()
    {
        _stallReminderCts?.Cancel();
        _stallReminderCts?.Dispose();
        _stallReminderCts = null;
    }

    /// <summary>
    /// WPF parity (RunningState.SetRunDeadline / TaskQueueViewModel.SetRunDeadlineFromSettings,
    /// 5a55fc8ac1): a run started by the main queue arms a single deadline timer. Reaching it
    /// behaves like a manual stop (roguelike combat wait, stop script gate, post actions).
    /// Runs started by another owner never arm it, which keeps scheduled/remote starts isolated.
    /// </summary>
    private void StartRunDurationLimitWatch()
    {
        CancelRunDurationLimitWatch();
        var config = Runtime.ConfigurationService.CurrentConfig;
        // 三态（WPF 5a55fc8ac1）：false 关闭；true 每轮生效；null 为 ｢仅本次｣，本轮同样计时，
        // 但结束后要写回 false。
        var enableRunDurationLimit = TryReadProfileNullableBool(
            config,
            ConfigurationKeys.EnableRunDurationLimit,
            false);
        if (enableRunDurationLimit is false)
        {
            return;
        }

        var limitMinutes = Math.Clamp(
            TryReadProfileInt(config, ConfigurationKeys.RunDurationLimitMinutes, DefaultRunDurationLimitMinutes),
            1,
            MaxTimeoutMinutes);
        var executePostActions = TryReadProfileBool(
            config,
            ConfigurationKeys.RunDurationLimitExecutePostActions,
            true);
        var runId = _currentRunId;
        var cts = new CancellationTokenSource();
        _runDurationLimitCts = cts;
        _runDurationLimitOnce = enableRunDurationLimit is null;
        _ = RunRunDurationLimitWatchAsync(limitMinutes, executePostActions, runId, cts.Token);
    }

    private async Task RunRunDurationLimitWatchAsync(
        int limitMinutes,
        bool executePostActions,
        string runId,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(ScaleMinutes(limitMinutes), cancellationToken);
            if (!string.Equals(runId, _currentRunId, StringComparison.Ordinal))
            {
                // The run this deadline belonged to already ended and a new one started.
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() => StopByRunDurationLimitAsync(limitMinutes, executePostActions));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task StopByRunDurationLimitAsync(int limitMinutes, bool executePostActions)
    {
        try
        {
            if (CurrentSessionState is not (SessionState.Running or SessionState.Stopping)
                || Runtime.SessionService.CurrentState is not (SessionState.Running or SessionState.Stopping))
            {
                return;
            }

            // WPF parity: a scheduled start or remote takeover may have claimed the run while
            // the wait window was open; only the run that armed this deadline is stopped here.
            var runId = _currentRunId;
            var message = string.Format(
                GetRootText(
                    "TaskQueue.RunDurationLimit.Reached",
                    "Run duration limit of {0} minutes reached, stopping the tasks."),
                limitMinutes);
            AppendLogEntry(DateTimeOffset.Now, message, "WARN", updateThumbnail: false);
            QueueSystemNotificationOnly(
                new TaskQueueSystemNotification(
                    message,
                    string.Empty,
                    "TaskQueue.Notification.RunDurationLimit",
                    "run duration limit reached"));

            await StopAsync(userInitiated: true);
            if (!executePostActions
                || !string.Equals(runId, _currentRunId, StringComparison.Ordinal)
                || Runtime.SessionService.CurrentState is SessionState.Running or SessionState.Stopping)
            {
                return;
            }

            await RunPostActionsAfterManualStopAsync();
        }
        catch (Exception ex)
        {
            await RecordErrorAsync(
                "TaskQueue.RunDurationLimit",
                "Stopping by the run duration limit failed unexpectedly.",
                ex);
        }
    }

    private void CancelRunDurationLimitWatch()
    {
        _runDurationLimitCts?.Cancel();
        _runDurationLimitCts?.Dispose();
        _runDurationLimitCts = null;
    }

    /// <summary>
    /// 本轮结束后清除 ｢仅本次｣ 的半选值（WPF <c>TaskQueueViewModel</c> 回到空闲时执行
    /// <c>EnableRunDurationLimit ??= false</c>）：只有在本次运行确实由半选值起计时时才写回，
    /// 用户设置的 ｢每轮生效｣ 不受影响。
    /// </summary>
    private void ClearRunDurationLimitOnceIfNeeded()
    {
        if (!_runDurationLimitOnce)
        {
            return;
        }

        _runDurationLimitOnce = false;
        _ = PersistRunDurationLimitOnceResetAsync();
    }

    private async Task PersistRunDurationLimitOnceResetAsync()
    {
        try
        {
            if (!Runtime.ConfigurationService.TryGetCurrentProfile(out var profile))
            {
                return;
            }

            // 与 WPF 的 ??= 一致：只有仍是半选（JSON null）时才写回，其它值保持原样。
            if (!profile.Values.TryGetValue(ConfigurationKeys.EnableRunDurationLimit, out var node) || node is not null)
            {
                return;
            }

            profile.Values[ConfigurationKeys.EnableRunDurationLimit] = JsonValue.Create(false);
            _ = await ConfigurationSaveTracker.Instance.RunTrackedAsync(
                "TaskQueue.RunDurationLimit.OnceReset",
                ResolveTaskQueueSaveDisplayName(),
                "TaskQueue.RunDurationLimit.OnceReset.Save",
                Runtime.DiagnosticsService,
                async cancellationToken =>
                {
                    await Runtime.ConfigurationService.SaveAsync(cancellationToken);
                    return true;
                },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            Runtime.LogService.Warn($"TaskQueue.RunDurationLimit.OnceReset: failed to clear the one-shot value: {ex.Message}");
        }
    }

    /// <summary>
    /// WPF parity (TaskQueueViewModel.RunStopScriptOnceAsync): the end script has exactly one
    /// launch per run. Manual stop and natural completion race on the same Interlocked slot;
    /// the flag is reset when the next run leaves idle.
    /// </summary>
    /// <param name="manualStop">Whether the end script is gated by ｢使用手动停止脚本｣.</param>
    /// <returns>The script execution result, or an informational result when nothing ran.</returns>
    public async Task<UiOperationResult> RunStopScriptOnceAsync(bool manualStop)
    {
        var config = Runtime.ConfigurationService.CurrentConfig;
        if (manualStop && !TryReadProfileBool(config, ConfigurationKeys.ManualStopWithScript, false))
        {
            return UiOperationResult.Ok("Manual stop script is disabled.");
        }

        if (string.IsNullOrWhiteSpace(TryReadProfileString(config, ConfigurationKeys.EndsWithScript, string.Empty)))
        {
            return UiOperationResult.Ok("End script is not configured.");
        }

        if (Interlocked.CompareExchange(ref _stopScriptLaunched, 1, 0) != 0)
        {
            return UiOperationResult.Ok("End script was already launched for this run.");
        }

        try
        {
            var result = await Runtime.PostActionFeatureService.ExecuteEndScriptAsync(manualStop);
            if (!result.Success)
            {
                await RecordEventAsync("TaskQueue.Stop.EndsWithScript", result.Message, CancellationToken.None);
            }

            return result;
        }
        catch (Exception ex)
        {
            try
            {
                await RecordEventAsync("TaskQueue.Stop.EndsWithScript", ex.Message, CancellationToken.None);
            }
            catch
            {
                // Best effort: end script failures must not break the stop flow.
            }

            return UiOperationResult.Fail(UiErrorCode.PostActionExecutionFailed, ex.Message);
        }
    }

    private void ScheduleSanityRecoveryReminder(DateTimeOffset now)
    {
        _sanityReminderCts?.Cancel();
        _sanityReminderCts?.Dispose();
        _sanityReminderCts = null;
        if (!_fightSanityReportTime.HasValue || !_fightSanityCurrent.HasValue || !_fightSanityMax.HasValue)
        {
            return;
        }

        var delay = CalculateSanityReminderDelay(
            _fightSanityReportTime.Value,
            _fightSanityCurrent.Value,
            _fightSanityMax.Value,
            now);
        if (!delay.HasValue)
        {
            return;
        }

        _sanityReminderCts = new CancellationTokenSource();
        _ = RunSanityRecoveryReminderAsync(delay.Value, _sanityReminderCts.Token);
    }

    internal static TimeSpan? CalculateSanityReminderDelay(
        DateTimeOffset reportTime,
        int currentSanity,
        int maxSanity,
        DateTimeOffset now)
    {
        var recoveryTime = reportTime.AddMinutes(Math.Max(0, maxSanity - currentSanity) * 6);
        var delay = recoveryTime - now.AddMinutes(6);
        return delay > TimeSpan.Zero ? delay : null;
    }

    private async Task RunSanityRecoveryReminderAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
            var report = BuildSanityRecoveryReport(DateTimeOffset.Now);
            if (!string.IsNullOrWhiteSpace(report))
            {
                QueueSystemNotificationOnly(
                    new TaskQueueSystemNotification(report, string.Empty, "TaskQueue.Notification.Sanity", "sanity recovery"));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    // WPF 9262180332/2b0ffbb455: record the notification content before dispatch so a
    // support bundle can tell what the user actually saw, even when delivery fails.
    private void RecordNotificationEvent(TaskQueueSystemNotification notification)
    {
        const int maxLength = 2000;
        var message = notification.Message.Length <= maxLength
            ? notification.Message
            : notification.Message[..maxLength] + "…";
        _ = RecordEventAsync(
            notification.Scope,
            $"notification title={notification.Title}; body={message}; external={notification.ExternalMessage?.Length ?? 0} chars");
    }

    private void QueueSystemNotificationOnly(TaskQueueSystemNotification notification)
    {
        RecordNotificationEvent(notification);
        // WPF parity (NotificationService.ProcessLog): an event notification still shows the
        // system toast when the kind has no external switch, without touching the delivery
        // trigger. Recruit tips/reminders keep their legacy toast-only behaviour.
        NotificationDispatch.Notify(
            NotificationSource.TaskQueue,
            new NotificationMessage(NotificationKind.TaskComplete, notification.Title, notification.Message),
            new NotificationDispatchOptions
            {
                Scope = notification.Scope,
                Reason = notification.Reason,
                ShowSystemNotification = true,
                SendExternal = false,
            });
    }

    private void QueueEventNotification(
        TaskQueueSystemNotification notification,
        string? logContent,
        DateTimeOffset? timestamp = null,
        string? dedupeKey = null,
        bool recordHistory = true,
        bool sendExternal = true,
        Action? display = null)
    {
        RecordNotificationEvent(notification);
        NotificationDispatch.Notify(
            NotificationSource.TaskQueue,
            new NotificationMessage(notification.Kind, notification.Title, notification.Message),
            new NotificationDispatchOptions
            {
                Scope = notification.Scope,
                Reason = notification.Reason,
                ExternalMessage = notification.ExternalMessage,
                LogContent = logContent,
                Color = MapExternalLogColor(notification.LogLevel),
                RecordHistory = recordHistory,
                SendExternal = sendExternal,
                Timestamp = timestamp,
                DedupeKey = dedupeKey,
                Display = display,
            });
    }

    private async Task HandleSystemNotificationFailureAsync(string scope, string message, Exception? exception)
    {
        await RecordErrorAsync(scope, message, exception);
    }

    /// <summary>
    /// Sends the pre-start notification through the existing system/external pipelines.
    /// WPF ba602828e6 keeps the desktop toast and external delivery independently switchable.
    /// </summary>
    /// <param name="title">Localized notification title.</param>
    /// <param name="message">Localized notification body.</param>
    /// <param name="sendSystemNotification">Whether to request the OS notification.</param>
    /// <param name="sendExternalNotification">Whether to dispatch through external providers.</param>
    internal void NotifyScheduledStart(
        string title,
        string message,
        bool sendSystemNotification,
        bool sendExternalNotification)
    {
        var notification = new TaskQueueSystemNotification(
            title,
            message,
            "TaskQueue.Notification.ScheduledStart",
            "scheduled start");
        NotificationDispatch.Notify(
            NotificationSource.TaskQueue,
            new NotificationMessage(NotificationKind.ScheduledStart, title, message),
            new NotificationDispatchOptions
            {
                Scope = "TaskQueue.Notification.ScheduledStart",
                Reason = "scheduled start",
                ShowSystemNotification = sendSystemNotification,
                SendExternal = sendExternalNotification,
                DedupeKey = "TaskQueue.ScheduledStart",
            });
    }

    private async Task HandleExternalNotificationFailureAsync(string scope, string message, Exception? exception)
    {
        // WPF 只弹轻提示且运行继续；这里同样只做非模态提示，模态错误框会堵住任务队列。
        await NotificationFailureFeedback.ReportAsync(scope, message, exception);
    }

    /// <summary>
    /// Records one failed main-queue task for the current run.
    /// <para>
    /// Only TaskQueue-owned runs are recorded: WPF cda1c3b07f filters on
    /// <c>RunOwner.TaskQueue</c> so Copilot/Toolbox failures never block the post actions. The page
    /// handler already drops callbacks while another owner holds the run; remote-control starts do
    /// not claim page ownership yet, so an unclaimed owner is attributed to the task queue.
    /// </para>
    /// </summary>
    private void RecordFailedTaskSnapshot(
        RunOwnershipLease? callbackRunLease,
        int? coreTaskId,
        int? taskIndex,
        string? taskChain)
    {
        var isTaskQueueOwned = _taskQueueRunActive
            || (callbackRunLease is { } lease
                && string.Equals(lease.Owner, TaskQueueRunOwner, StringComparison.Ordinal))
            || string.IsNullOrWhiteSpace(Runtime.SessionService.CurrentRunOwner);
        if (!isTaskQueueOwned)
        {
            return;
        }

        var name = ResolveTaskLogName(taskIndex, taskChain)
            + BuildMultiChainTaskNameSuffix(taskIndex, taskChain);
        var key = coreTaskId ?? (taskIndex.HasValue ? -(taskIndex.Value + 1) : -1);
        lock (_failedTasksGate)
        {
            if (!_failedTasks.ContainsKey(key))
            {
                _failedTaskOrder.Add(key);
            }

            // A later error for the same Core task only refreshes the display name; the snapshot
            // stays unique per task id.
            _failedTasks[key] = name;
        }
    }

    internal string[] GetFailedTaskNames()
    {
        lock (_failedTasksGate)
        {
            return _failedTaskOrder
                .Where(_failedTasks.ContainsKey)
                .Select(key => _failedTasks[key])
                .ToArray();
        }
    }

    private void ClearFailedTasks()
    {
        lock (_failedTasksGate)
        {
            _failedTasks.Clear();
            _failedTaskOrder.Clear();
        }
    }

    /// <summary>
    /// WPF cda1c3b07f <c>GetMultiChainTaskNameSuffix</c>: a UserDataUpdate entry expands into the
    /// OperBox/Depot chains, so the failure snapshot must say which chain failed.
    /// </summary>
    private string BuildMultiChainTaskNameSuffix(int? taskIndex, string? taskChain)
    {
        if (!IsValidTaskIndex(taskIndex, Tasks.Count)
            || !string.Equals(
                TaskModuleTypes.Normalize(Tasks[taskIndex!.Value].Type),
                TaskModuleTypes.UserDataUpdate,
                StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return TaskModuleTypes.Normalize(taskChain) switch
        {
            "OperBox" => $" ({GetRootText("Toolbox.Tab.OperBox", "Operator recognition")})",
            "Depot" => $" ({GetRootText("Toolbox.Tab.Depot", "Depot recognition")})",
            _ => string.Empty,
        };
    }

    /// <summary>
    /// True when a ProcessTask start node is also published as a notification event, so its log
    /// line must not enter the delivery pipeline a second time.
    /// </summary>
    private bool HasSubTaskStartNotificationEvent(CallbackPayload payload)
    {
        if (!string.Equals(payload.SubTask, "ProcessTask", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var task = GetStringValue(payload.Details, "task");
        if (string.Equals(task, "FightMissionFailedAndStop", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(task, "CheckEncounter-Uncollected", StringComparison.Ordinal))
        {
            return true;
        }

        return IsOfflineConfirmTask(task) && !IsStartUpTaskChain(payload.TaskChain);
    }

    internal static IReadOnlyList<NotificationProviderTestRequest> BuildAutomaticExternalNotificationRequests(
        string callbackName,
        TaskQueueSystemNotification notification,
        UnifiedConfig config)
    {
        // WPF f9c14e0be1 migration: the removed ｢Discord Webhook｣ channel becomes a Custom
        // Webhook channel with the saved URL and a {"content": "{content}"} body. The request
        // shape stays identical to the pre-unification helper.
        var kind = NotificationDispatchService.KindFromCallbackName(callbackName);
        if (kind is null)
        {
            return [];
        }

        return NotificationDispatchService.BuildExternalRequests(
            kind.Value,
            notification.Title,
            NormalizeExternalNotificationMessage(notification),
            config);
    }

    private static string NormalizeExternalNotificationMessage(TaskQueueSystemNotification notification)
    {
        if (!string.IsNullOrWhiteSpace(notification.ExternalMessage))
        {
            return notification.ExternalMessage;
        }

        return string.IsNullOrWhiteSpace(notification.Message)
            ? notification.Title
            : notification.Message;
    }

    private static string MapExternalLogColor(string level)
    {
        return level.ToUpperInvariant() switch
        {
            "ERROR" => "ErrorLogBrush",
            "WARN" or "WARNING" => "WarningLogBrush",

            // WPF stores the default TraceLogBrush on entries without an explicit
            // color, so colorless INFO entries map to Trace (AsstProxy external
            // notification details use the stored log color verbatim).
            "INFO" => "TraceLogBrush",
            "SUCCESS" => "SuccessLogBrush",
            "TRACE" => "TraceLogBrush",
            _ => "MessageLogBrush",
        };
    }

    private static string NormalizeNotificationText(string? text, string fallback)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        return text.Trim();
    }

    private TaskQueueCallbackUserLog BuildPenguinUploadFailureLog(CallbackPayload payload, int? taskIndex)
    {
        // WPF: the annihilation branch logs with the default trace color; only
        // non-annihilation failures use the warning color (AsstProxy.ProcSubTaskError).
        if (IsAnnihilationFightTask(taskIndex))
        {
            return new($"AnnihilationStage, {GetRootText("GiveUpUploadingPenguins", "Abort upload to Penguin Statistics")}");
        }

        var why = string.IsNullOrWhiteSpace(payload.Why)
            ? GetRootText("GiveUpUploadingPenguins", "Abort upload to Penguin Statistics")
            : payload.Why!;
        return new(
            $"{why}, {GetRootText("GiveUpUploadingPenguins", "Abort upload to Penguin Statistics")}",
            "WARN");
    }

    private TaskQueueCallbackUserLog? BuildSubTaskStartLog(CallbackPayload payload)
    {
        // WPF routes CombatRecordRecognitionTask messages to the Copilot log only;
        // MAAUnified mirrors that in CopilotPageViewModel, so nothing is logged here.
        if (!string.Equals(payload.SubTask, "ProcessTask", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var taskName = GetStringValue(payload.Details, "task");
        var execTimes = GetIntValue(payload.Details, "exec_times") ?? 0;
        return taskName switch
        {
            "StartButton2" or "AnnihilationConfirm" => new(
                BuildFightMissionStartLog(),
                Color: "InfoLogBrush",
                SplitMode: LogCardSplitMode.Before),
            "StoneConfirm" => BuildStoneUsedLog(execTimes),
            "AbandonAction" => new(GetRootText("ActingCommandError", "PRTS error"), "ERROR"),
            "FightMissionFailedAndStop" => new(GetRootText("FightMissionFailedAndStop", "Proxy failed too many times, task stopped"), "ERROR"),
            "RecruitRefreshConfirm" => new(GetRootText("LabelsRefreshed", "Labels refreshed"), Color: "InfoLogBrush"),
            "RecruitConfirm" => new(GetRootText("RecruitConfirm", "Recruit confirm"), Color: "InfoLogBrush"),
            "InfrastDormDoubleConfirmButton" => new(GetRootText("InfrastDormDoubleConfirmed", "Operator conflict"), "ERROR"),
            "ExitThenAbandon" => new(
                GetRootText("ExplorationAbandoned", "Abandoned this Exploration"),
                Color: "ExplorationAbandonedIS"),
            "MissionCompletedFlag" => new(
                GetRootText("FightCompleted", "Combat completed"),
                "SUCCESS",
                UpdateThumbnail: true,
                Color: "SuccessIS"),
            "MissionFailedFlag" => new(GetRootText("FightFailed", "Combat failed"), "ERROR", UpdateThumbnail: true),
            "StageTrader" => new(GetRootText("Trader", "Node: Rogue Trader"), Color: "TraderIS"),
            "StageSafeHouse" => new(GetRootText("SafeHouse", "Node: Safe House"), Color: "SafehouseIS"),
            "StageFilterTruth" => new(GetRootText("FilterTruth", "Node: Idea Filter"), Color: "TruthIS"),
            "StageCombatOps" => new(GetRootText("CombatOps", "Node: Combat Operation"), Color: "CombatIS"),
            "StageEmergencyOps" => new(GetRootText("EmergencyOps", "Stage: Emergency Operation"), Color: "EmergencyIS"),
            "StageDreadfulFoe" or "StageDreadfulFoe-5" => new(GetRootText("DreadfulFoe", "Stage: Dreadful Foe"), Color: "BossIS"),
            "StageTraderInvestSystemFull" => new(GetRootText("UpperLimit", "Investment limit reached"), Color: "InfoLogBrush"),
            // WPF dev-v2 (01184e2484, e4897cd512): both drop nodes log the same "stopping"
            // message; the StartUp chain is exempt so it stays silent like WPF's early break.
            "OfflineConfirm" or "OfflineConfirmAfterBattle" => IsStartUpTaskChain(payload.TaskChain)
                ? null
                : new(GetRootText("GameDrop", "Game disconnected, stopping tasks"), "WARN"),
            "GamePass" => new(GetRootText("RoguelikeGamePass", "Exploration completed! Congratulations!"), Color: "RareOperatorLogBrush"),
            "StageTraderSpecialShoppingAfterRefresh" => new(GetRootText("RoguelikeSpecialItemBought", "Special Item Purchased!"), Color: "RareOperatorLogBrush"),
            "DeepExplorationNotUnlockedComplain" => new(GetRootText("DeepExplorationNotUnlockedComplain", "Deep Investigation not unlocked yet"), "WARN"),
            "PNS-Resume" => new(GetRootText("ReclamationPnsModeError", "Current task mode does not support the current save."), "ERROR"),
            "PIS-Commence" => new(GetRootText("ReclamationPisModeError", "Current task mode requires a compatible save."), "ERROR"),
            _ => null,
        };
    }

    private TaskQueueCallbackUserLog BuildStoneUsedLog(int execTimes)
    {
        var displayTimes = execTimes > 0 ? execTimes : _stoneUsedTimes + 1;
        _stoneUsedTimes = Math.Max(_stoneUsedTimes + 1, displayTimes);
        return new(
            $"{GetRootText("StoneUsed", "Originite Prime used")} {displayTimes} {GetRootText("UnitTime", "times")}",
            Color: "InfoLogBrush");
    }

    private string BuildFightMissionStartLog()
    {
        var times = "???";
        var sanityCost = "???";
        if (_fightTimesFinished.HasValue && _fightSeries.HasValue && _fightSeries.Value > 0)
        {
            sanityCost = (_fightSanityCost ?? -1) >= 0 ? _fightSanityCost!.Value.ToString() : "???";
            times = _fightSeries.Value == 1
                ? (_fightTimesFinished.Value + 1).ToString()
                : $"{_fightTimesFinished.Value + 1}~{_fightTimesFinished.Value + _fightSeries.Value}";
        }

        var builder = new StringBuilder();
        builder.AppendLine(string.Format(
            GetRootText("MissionStart.FightTask", "Mission started {0} times (-{1} Sanity)"),
            times,
            sanityCost));
        if (_fightSanityCurrent.HasValue && _fightSanityMax.HasValue)
        {
            builder.AppendFormat(
                GetRootText("CurrentSanity", "Sanity: {0}/{1}  "),
                _fightSanityCurrent.Value,
                _fightSanityMax.Value);
        }

        if (_expiringMedicineUsedTimes > 0)
        {
            builder.AppendFormat(
                GetRootText("MedicineUsedTimesWithExpiring", "Medicine: {0},{1}(Expiring)  "),
                _medicineUsedTimes,
                _expiringMedicineUsedTimes);
        }
        else if (_medicineUsedTimes > 0)
        {
            builder.AppendFormat(
                GetRootText("MedicineUsedTimes", "Medicine: {0}  "),
                _medicineUsedTimes);
        }

        if (_stoneUsedTimes > 0)
        {
            builder.AppendFormat(
                GetRootText("StoneUsedTimes", "Stone: {0}  "),
                _stoneUsedTimes);
        }

        return builder.ToString().TrimEnd();
    }

    private TaskQueueCallbackUserLog? BuildSubTaskCompletedLog(CallbackPayload payload, int? taskIndex)
    {
        if (!string.Equals(payload.SubTask, "ProcessTask", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var taskName = GetStringValue(payload.Details, "task");
        var taskChain = TaskModuleTypes.Normalize(payload.TaskChain);
        var execTimes = GetIntValue(payload.Details, "exec_times") ?? 0;
        if (string.Equals(taskChain, TaskModuleTypes.Infrast, StringComparison.OrdinalIgnoreCase)
            && string.Equals(taskName, "UnlockClues", StringComparison.Ordinal))
        {
            return new(GetRootText("ClueExchangeUnlocked", "Clue Exchange Unlocked"));
        }

        if (string.Equals(taskChain, TaskModuleTypes.Roguelike, StringComparison.OrdinalIgnoreCase)
            && string.Equals(taskName, "StartExplore", StringComparison.Ordinal))
        {
            return new(
                $"{GetRootText("BegunToExplore", "Exploration started")} {execTimes} {GetRootText("UnitTime", "times")}",
                Color: "InfoLogBrush",
                SplitMode: LogCardSplitMode.Before);
        }

        if (!string.Equals(taskChain, TaskModuleTypes.Mall, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return taskName switch
        {
            "EndOfActionThenStop" => new(
                GetRootText("CompleteTask", "Complete task: ") + GetRootText("CreditFight", "Combat with Support to earn Credits")),
            "VisitLimited" or "VisitNextBlack" => new(
                GetRootText("CompleteTask", "Complete task: ") + GetRootText("Visiting", "Visit Friends")),
            _ => null,
        };
    }

    private TaskQueueCallbackUserLog? BuildSubTaskExtraInfoLog(CallbackPayload payload, int? taskIndex)
    {
        switch (payload.What)
        {
            case "SanityBeforeStage":
                UpdateFightSanityState(payload.Details);
                return null;
            case "FightTimes":
                return UpdateFightTimesState(payload.Details, taskIndex);
            case "UseMedicine":
                return UpdateMedicineUsageState(payload.Details);
            case "StageDrops":
                return BuildStageDropsLog(payload.Details);
            case "EnterFacility":
                return BuildEnterFacilityLog(payload.Details);
            case "ProductIncorrect":
                return new(GetRootText("ProductIncorrect", "Product does NOT match the configuration."), "ERROR");
            case "ProductUnknown":
                return new(GetRootText("ProductUnknown", "Unknown Product"), "ERROR");
            case "ProductChanged":
                return new(GetRootText("ProductChanged", "Product has changed"), Color: "InfoLogBrush");
            case "InfrastConfirmButton":
                return new(
                    string.Empty,
                    UpdateThumbnail: true,
                    ForceScreenshot: true);
            case "RecruitTagsDetected":
                return BuildRecruitTagsDetectedLog(payload.Details);
            case "RecruitResult":
                return BuildRecruitResultLog(payload.Details);
            case "RecruitSupportOperator":
                return BuildRecruitSupportOperatorLog(payload.Details);
            case "RecruitTagsSelected":
                return BuildRecruitTagsSelectedLog(payload.Details);
            case "RecruitTagsRefreshed":
                return new($"{GetRootText("Refreshed", "Refreshed")}{GetIntValue(payload.Details, "count") ?? 0}{GetRootText("UnitTime", "times")}");
            case "RecruitNoPermit":
                return new(GetRootText(
                    GetBoolValue(payload.Details, "continue") == true ? "ContinueRefresh" : "NoRecruitmentPermit",
                    GetBoolValue(payload.Details, "continue") == true
                        ? "No recruitment permit, trying to refresh Tags"
                        : "No recruitment permit, returned"));
            case "NotEnoughStaff":
                return new(GetRootText("NotEnoughStaff", "Insufficient Operators"), "ERROR");
            case "CreditFullOnlyBuyDiscount":
                return new(
                    $"{GetRootText("CreditFullOnlyBuyDiscount", "Remaining credits: ")}{GetIntValue(payload.Details, "credit") ?? 0}",
                    Color: "MessageLogBrush");
            case "StageInfo":
                return new(
                    $"{GetRootText("StartCombat", "Start combat: ")}{GetStringValue(payload.Details, "name") ?? string.Empty}");
            case "StageInfoError":
                // WPF attaches the latest cached screenshot here without forcing a
                // new capture (updateCardImage: true, fetchLatestImage: false).
                return new(
                    GetRootText("StageInfoError", "Stage recognition error"),
                    "ERROR",
                    UpdateThumbnail: true,
                    ForceScreenshot: false,
                    SplitMode: LogCardSplitMode.Both);
            case "CustomInfrastRoomGroupsMatch":
                return new($"{GetRootText("RoomGroupsMatch", "Match Group: ")}{GetStringValue(payload.Details, "group") ?? string.Empty}");
            case "CustomInfrastRoomGroupsMatchFailed":
                return BuildRoomGroupsMatchFailedLog(payload.Details);
            case "CustomInfrastRoomOperators":
                return BuildRoomOperatorsLog(payload.Details);
            case "InfrastTrainingIdle":
                return new(GetRootText("TrainingIdle", "Training room is vacant"));
            case "InfrastTrainingCompleted":
                return BuildTrainingCompletedLog(payload.Details);
            case "InfrastTrainingTimeLeft":
                return BuildTrainingTimeLeftLog(payload.Details);
            case "ReclamationReport":
                return BuildReclamationReportLog(payload.Details);
            case "ReclamationProcedureStart":
                return new(
                    $"{GetRootText("MissionStart", "Mission started")} {GetIntValue(payload.Details, "times") ?? -1} {GetRootText("UnitTime", "times")}",
                    Color: "InfoLogBrush");
            case "ReclamationSmeltGold":
                return new($"{GetRootText("AlgorithmDoneSmeltGold", "Forging Red Gold")} {GetIntValue(payload.Details, "times") ?? -1} {GetRootText("UnitTime", "times")}");
            case "StageQueueUnableToAgent":
                return new(
                    $"{GetRootText("StageQueue", "Stage Queue: ")} {GetStringValue(payload.Details, "stage_code")} {GetRootText("UnableToAgent", "Unable to use PRTS")}",
                    Color: "InfoLogBrush");
            case "StageQueueMissionCompleted":
                // WPF interpolates the raw stars token, which renders empty when missing.
                return new(
                    $"{GetRootText("StageQueue", "Stage Queue: ")} {GetStringValue(payload.Details, "stage_code")} - {GetIntValue(payload.Details, "stars")?.ToString(CultureInfo.InvariantCulture) ?? string.Empty} ★",
                    Color: "InfoLogBrush");
            default:
                return null;
        }
    }

    private void UpdateFightSanityState(JsonObject? details)
    {
        var current = GetIntValue(details, "current_sanity");
        var max = GetIntValue(details, "max_sanity");

        // WPF keeps SanityReport null unless max_sanity > 0 (AsstProxy SanityBeforeStage).
        if (!max.HasValue || max.Value <= 0)
        {
            _fightSanityCurrent = null;
            _fightSanityMax = null;
            _fightSanityReportTime = null;
            return;
        }

        _fightSanityCurrent = current;
        _fightSanityMax = max;
        var reportTime = GetStringValue(details, "report_time");
        if (DateTimeOffset.TryParse(reportTime, out var parsed))
        {
            _fightSanityReportTime = parsed;
        }
    }

    private TaskQueueCallbackUserLog? UpdateFightTimesState(JsonObject? details, int? taskIndex)
    {
        _fightSanityCost = GetIntValue(details, "sanity_cost");
        _fightSeries = GetIntValue(details, "series");
        _fightTimesFinished = GetIntValue(details, "times_finished");

        var finished = GetBoolValue(details, "finished") == true;
        if (!finished || !_fightTimesFinished.HasValue || !_fightSeries.HasValue)
        {
            return null;
        }

        // WPF gates this warning on the times-limit switch being enabled
        // (AsstProxy FightTimes: HasTimesLimited != false). With the limit off,
        // compiled params carry times=int.MaxValue, which would otherwise emit a
        // spurious "exceeds limit" warning for every finished battle.
        var taskParams = GetCurrentTaskParams(taskIndex);
        if (GetBoolValue(taskParams, "_ui_enable_times_limit") == false)
        {
            return null;
        }

        var maxTimes = GetIntValue(taskParams, "times");
        if (!maxTimes.HasValue || _fightTimesFinished.Value >= maxTimes.Value)
        {
            return null;
        }

        return new(
            string.Format(
                GetRootText(
                    "FightTimesUnused",
                    "Completed {0} battles, will execute {1} multiplier proxy next time, will complete {2} battles after entering, exceeds {3} limit, will not enter battle"),
                _fightTimesFinished.Value,
                _fightSeries.Value,
                _fightTimesFinished.Value + _fightSeries.Value,
                maxTimes.Value),
            "WARN");
    }

    private TaskQueueCallbackUserLog? UpdateMedicineUsageState(JsonObject? details)
    {
        var medicineCount = GetIntValue(details, "count");
        if (!medicineCount.HasValue || medicineCount.Value <= 0)
        {
            return null;
        }

        // WPF (AsstProxy UseMedicine): expiring medicine only increments
        // ExpiringMedicineUsedTimes; the regular counter stays untouched. Both
        // variants are logged with UiLogColor.Info.
        var isExpiring = GetBoolValue(details, "is_expiring") == true;
        string content;
        if (isExpiring)
        {
            _expiringMedicineUsedTimes += medicineCount.Value;
            content = $"{GetRootText("ExpiringMedicineUsed", "Expiring medicine used")} {_expiringMedicineUsedTimes}(+{medicineCount.Value})";
        }
        else
        {
            _medicineUsedTimes += medicineCount.Value;
            content = $"{GetRootText("MedicineUsed", "Medicine used")} {_medicineUsedTimes}(+{medicineCount.Value})";
        }

        return new(content, Color: "InfoLogBrush");
    }

    private TaskQueueCallbackUserLog? BuildStageDropsLog(JsonObject? details)
    {
        if (details is null)
        {
            return null;
        }

        var builder = new StringBuilder();
        var stats = GetArrayValue(details, "stats");
        if (stats is not null)
        {
            var drops = new List<(string Name, int Total, int Add)>();
            foreach (var itemNode in stats)
            {
                if (itemNode is not JsonObject item)
                {
                    continue;
                }

                var itemName = GetStringValue(item, "itemName") ?? string.Empty;
                if (string.Equals(itemName, "furni", StringComparison.OrdinalIgnoreCase))
                {
                    itemName = GetRootText("FurnitureDrop", "Furniture");
                }

                drops.Add((
                    itemName,
                    GetIntValue(item, "quantity") ?? 0,
                    GetIntValue(item, "addQuantity") ?? 0));
            }

            // WPF presents the newly acquired amount first, then the total.
            foreach (var drop in drops.OrderByDescending(static drop => drop.Add).ThenByDescending(static drop => drop.Total))
            {
                builder.Append(drop.Name);
                builder.Append(" : ");
                builder.Append(FormatWpfDropNumber(drop.Total));
                if (drop.Add > 0)
                {
                    builder.Append(" (+");
                    builder.Append(FormatWpfDropNumber(drop.Add));
                    builder.Append(')');
                }

                builder.AppendLine();
            }
        }

        var stage = GetObjectValue(details, "stage");
        var stageCode = GetStringValue(stage, "stageCode") ?? string.Empty;
        var dropText = builder.Length > 0 ? builder.ToString().TrimEnd() : GetRootText("NoDrop", "Nothing");
        var curTimes = GetIntValue(details, "cur_times");
        var content = new StringBuilder()
            .Append(stageCode)
            .Append(' ')
            .Append(GetRootText("TotalDrop", "Total Drops: "))
            .AppendLine()
            .Append(dropText);
        if (curTimes.HasValue && curTimes.Value >= 0)
        {
            content.AppendLine()
                .Append(GetRootText("CurTimes", "Current times"))
                .Append(" : ")
                .Append(curTimes.Value);
        }

        return new(
            content.ToString(),
            UpdateThumbnail: true);
    }

    private TaskQueueCallbackUserLog? BuildEnterFacilityLog(JsonObject? details)
    {
        if (details is null)
        {
            return null;
        }

        var facility = GetStringValue(details, "facility") ?? string.Empty;
        var facilityName = RootTexts.GetOrDefault(facility, facility);

        // WPF renders -1 when the index field is missing ((-2 + 1).ToString("D2")).
        var index = (GetIntValue(details, "index") ?? -2) + 1;
        return new(
            $"{GetRootText("ThisFacility", "Current Facility: ")}{facilityName} {index:D2}",
            SplitMode: LogCardSplitMode.Before);
    }

    private TaskQueueCallbackUserLog? BuildRecruitTagsDetectedLog(JsonObject? details)
    {
        var tags = GetArrayValue(details, "tags");
        if (tags is null)
        {
            return null;
        }

        var lines = tags
            .Select(tag => tag?.GetValue<string>() ?? string.Empty)
            .Where(static tag => !string.IsNullOrWhiteSpace(tag))
            .ToArray();
        // WPF falls back to the localized "Error" text when no tags were detected.
        var content = lines.Length == 0 ? GetRootText("Error", "Error") : string.Join(Environment.NewLine, lines);
        return new(
            $"{GetRootText("RecruitingResults", "Recruitment Results: ")}{Environment.NewLine}{content}",
            UpdateThumbnail: true,
            SplitMode: LogCardSplitMode.Before);
    }

    private TaskQueueCallbackUserLog? BuildRecruitResultLog(JsonObject? details)
    {
        var level = GetIntValue(details, "level");
        if (!level.HasValue || level.Value < 0)
        {
            return null;
        }

        // WPF logs a single star glyph regardless of level; the repeated star
        // glyphs only appear in the >=5 toast notification (already handled by
        // QueueSpecialCallbackNotification).
        var content = $"{level.Value} \u2605 Tags";
        return level.Value >= 5
            ? new(content, Color: "RareOperatorLogBrush", Weight: "Bold")
            : new(content, Color: "InfoLogBrush");
    }

    private static string FormatWpfDropNumber(int value)
    {
        return value switch
        {
            >= 1_000_000_000 => $"{value / 1_000_000_000.0:#.#}B",
            >= 1_000_000 => $"{value / 1_000_000.0:#.#}M",
            >= 10_000 => $"{value / 1_000.0:#.#}k",
            _ => value.ToString(CultureInfo.CurrentCulture),
        };
    }

    private TaskQueueCallbackUserLog? BuildRecruitSupportOperatorLog(JsonObject? details)
    {
        var name = GetStringValue(details, "name");
        return string.IsNullOrWhiteSpace(name)
            ? null
            : new(
                string.Format(GetRootText("RecruitSupportOperator", "Add support unit: {0}"), name),
                Color: "InfoLogBrush");
    }

    private TaskQueueCallbackUserLog? BuildRecruitTagsSelectedLog(JsonObject? details)
    {
        var tags = GetArrayValue(details, "tags");
        if (tags is null)
        {
            return null;
        }

        var selected = tags
            .Select(tag => tag?.GetValue<string>() ?? string.Empty)
            .Where(static tag => !string.IsNullOrWhiteSpace(tag))
            .ToArray();
        var content = selected.Length == 0 ? GetRootText("NoDrop", "Nothing") : string.Join(Environment.NewLine, selected);
        return new($"{GetRootText("Choose", "Choose")} Tags：{Environment.NewLine}{content}");
    }

    private TaskQueueCallbackUserLog? BuildRoomGroupsMatchFailedLog(JsonObject? details)
    {
        var groups = GetArrayValue(details, "groups");
        if (groups is null)
        {
            return null;
        }

        var content = string.Join(", ", groups.Select(group => group?.ToString()).Where(static group => !string.IsNullOrWhiteSpace(group)));
        return string.IsNullOrWhiteSpace(content)
            ? null
            : new($"{GetRootText("RoomGroupsMatchFailed", "Failed to match operator groups, group list: ")}{content}");
    }

    private TaskQueueCallbackUserLog? BuildRoomOperatorsLog(JsonObject? details)
    {
        var names = GetArrayValue(details, "names");
        if (names is null)
        {
            return null;
        }

        var content = string.Join(", ", names.Select(name => name?.ToString()).Where(static name => !string.IsNullOrWhiteSpace(name)));
        return string.IsNullOrWhiteSpace(content)
            ? null
            : new($"{GetRootText("RoomOperators", "Preferred Operators: ")}{content}");
    }

    private TaskQueueCallbackUserLog? BuildTrainingCompletedLog(JsonObject? details)
    {
        if (details is null)
        {
            return null;
        }

        var oper = GetStringValue(details, "operator") ?? "Unknown";
        var skill = GetStringValue(details, "skill") ?? "Unknown";
        var level = GetIntValue(details, "level") ?? -1;
        return new(
            $"[{oper}] {skill}{Environment.NewLine}{GetRootText("TrainingLevel", "Skill Rank")}: {level} {GetRootText("TrainingCompleted", "Training completed")}",
            Color: "InfoLogBrush");
    }

    private TaskQueueCallbackUserLog? BuildTrainingTimeLeftLog(JsonObject? details)
    {
        if (details is null)
        {
            return null;
        }

        var oper = GetStringValue(details, "operator") ?? "Unknown";
        var skill = GetStringValue(details, "skill") ?? "Unknown";
        var level = GetIntValue(details, "level") ?? -1;
        var time = GetStringValue(details, "time") ?? string.Empty;
        return new(
            $"[{oper}] {skill}{Environment.NewLine}{GetRootText("TrainingLevel", "Skill Rank")}: {level}{Environment.NewLine}{GetRootText("TrainingTimeLeft", "Remaining Time")}: {time}",
            Color: "InfoLogBrush");
    }

    private TaskQueueCallbackUserLog? BuildReclamationReportLog(JsonObject? details)
    {
        if (details is null)
        {
            return null;
        }

        return new(
            $"{GetRootText("AlgorithmFinish", "Algorithm Finish")}{Environment.NewLine}" +
            $"{GetRootText("AlgorithmBadge", "Algorithm Badge")}: {GetIntValue(details, "total_badges") ?? -1}(+{GetIntValue(details, "badges") ?? -1}){Environment.NewLine}" +
            $"{GetRootText("AlgorithmConstructionPoint", "Algorithm Construction Point")}: {GetIntValue(details, "total_construction_points") ?? -1}(+{GetIntValue(details, "construction_points") ?? -1})");
    }

    private string? BuildSanityRecoveryReport(DateTimeOffset timestamp)
    {
        if (!_fightSanityCurrent.HasValue || !_fightSanityMax.HasValue || !_fightSanityReportTime.HasValue)
        {
            return null;
        }

        var recoveryTime = _fightSanityReportTime.Value.AddMinutes(
            _fightSanityCurrent.Value < _fightSanityMax.Value
                ? (_fightSanityMax.Value - _fightSanityCurrent.Value) * 6
                : 0);
        var diff = recoveryTime - timestamp;
        if (diff < TimeSpan.Zero)
        {
            diff = TimeSpan.Zero;
        }

        return GetRootText("SanityReport", "Sanity will be full at {DateTime} (in {TimeDiff})")
            .Replace("{DateTime}", recoveryTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), StringComparison.Ordinal)
            .Replace("{TimeDiff}", diff.ToString(@"h\h\ m\m"), StringComparison.Ordinal);
    }

    private string ResolveTaskLogName(int? taskIndex, string? taskChain)
    {
        if (IsValidTaskIndex(taskIndex, Tasks.Count))
        {
            return ResolveTaskDisplayName(Tasks[taskIndex!.Value]);
        }

        return string.IsNullOrWhiteSpace(taskChain)
            ? "Task"
            : $"({ResolveModuleDisplayName(taskChain)})";
    }

    private void ResetRuntimeLogState()
    {
        _sanityReminderCts?.Cancel();
        _sanityReminderCts?.Dispose();
        _sanityReminderCts = null;
        _runStartedAt = DateTimeOffset.Now;
        _fightSanityReportTime = null;
        _fightSanityCurrent = null;
        _fightSanityMax = null;
        _fightSanityCost = null;
        _fightSeries = null;
        _fightTimesFinished = null;
        _medicineUsedTimes = 0;
        _expiringMedicineUsedTimes = 0;
        _stoneUsedTimes = 0;
    }

    private bool IsAnnihilationFightTask(int? taskIndex)
    {
        var taskParams = GetCurrentTaskParams(taskIndex);
        var stage = GetStringValue(taskParams, "stage");
        return string.Equals(stage, "Annihilation", StringComparison.OrdinalIgnoreCase);
    }

    private JsonObject? GetCurrentTaskParams(int? taskIndex)
    {
        if (!IsValidTaskIndex(taskIndex, Tasks.Count))
        {
            return null;
        }

        if (!Runtime.ConfigurationService.TryGetCurrentProfile(out var profile))
        {
            return null;
        }

        var index = taskIndex!.Value;
        if (index < 0 || index >= profile.TaskQueue.Count)
        {
            return null;
        }

        return profile.TaskQueue[index].Params;
    }

    private string GetRootText(string key, string fallback)
    {
        return RootTexts.GetOrDefault(key, fallback);
    }

    private static string? GetStringValue(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.TryGetValue(out string? text))
        {
            return text;
        }

        return node.ToString();
    }

    private static int? GetIntValue(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue(out int number))
            {
                return number;
            }

            if (value.TryGetValue(out string? text) && int.TryParse(text, out number))
            {
                return number;
            }
        }

        return null;
    }

    private static bool? GetBoolValue(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value)
        {
            if (value.TryGetValue(out bool flag))
            {
                return flag;
            }

            if (value.TryGetValue(out string? text) && bool.TryParse(text, out flag))
            {
                return flag;
            }
        }

        return null;
    }

    private static JsonObject? GetObjectValue(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node))
        {
            return null;
        }

        return node as JsonObject;
    }

    private static JsonArray? GetArrayValue(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node))
        {
            return null;
        }

        return node as JsonArray;
    }

    private static List<int> GetIntArrayValue(JsonObject? obj, string key)
    {
        var array = GetArrayValue(obj, key);
        if (array is null)
        {
            return [];
        }

        var values = new List<int>();
        foreach (var node in array)
        {
            if (TryReadIntValue(node, out var value))
            {
                values.Add(value);
            }
        }

        return values;
    }

    private static bool TryReadIntValue(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue(out int parsedInt))
        {
            value = parsedInt;
            return true;
        }

        if (jsonValue.TryGetValue(out string? raw) && int.TryParse(raw, out parsedInt))
        {
            value = parsedInt;
            return true;
        }

        return false;
    }

    private async Task HandleCallbackAsync(CoreCallbackEvent callback)
    {
        // Capture the active run lease on the callback pump thread (dispatch time), not when
        // the UI handler eventually executes: a stopped run's TaskChainStopped callback can
        // reach the UI thread after a new run already acquired its lease, and capturing at
        // execution time would release the new run's owner mid-run.
        var leaseSnapshot = _activeRunLease;
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => HandleCallbackCoreAsync(callback, leaseSnapshot?.Lease));
        }
        catch (Exception ex)
        {
            // The pump hands us fire-and-forget tasks, so an exception here would otherwise be
            // lost and leave the run without its terminal handling.
            await RecordErrorAsync(
                "TaskQueue.Callback.Handler",
                $"TaskQueue callback handler failed for {callback.MsgName}({callback.MsgId}).",
                ex);
        }
    }

    private async Task HandleCallbackCoreAsync(CoreCallbackEvent callback, RunOwnershipLease? callbackRunLease)
    {
        // 资源破损检测必须先于运行归属判定：未知任务说明资源与代码不匹配，无论当前运行
        // 由主队列还是 Copilot/工具箱发起，都要置资源破损态并阻止后续启动。
        if (string.Equals(callback.MsgName, "SubTaskError", StringComparison.Ordinal)
            && TryGetUnknownTaskNames(ParseCallbackPayload(callback.PayloadJson), out var unknownTasks))
        {
            await HandleUnknownTaskInChainAsync(callback, unknownTasks);
        }

        var currentOwner = Runtime.SessionService.CurrentRunOwner;
        if (!string.IsNullOrWhiteSpace(currentOwner) && !Runtime.SessionService.IsRunOwner(TaskQueueRunOwner))
        {
            return;
        }

        var metadata = ParseCallbackPayload(callback.PayloadJson);
        if (metadata.HasParseError)
        {
            var warning = $"msgId={callback.MsgId}; msgName={callback.MsgName}; {metadata.ParseError}";
            Runtime.LogService.Warn($"TaskQueue callback payload parse failed: {warning}");
            await RecordEventAsync("TaskQueue.Callback.Parse", warning);
        }

        // WPF returns immediately for CloseDown task-chain callbacks. They belong
        // to the post-action lifecycle rather than to a queue item or its logs.
        if (IsSuppressedWpfTaskChainLog(callback.MsgName, metadata.TaskChain))
        {
            return;
        }

        UpdateRoguelikeCombatState(callback.MsgName, metadata);

        var taskChain = metadata.TaskChain;
        var runId = ResolveRunId(metadata.RunId);
        var taskResolution = ResolveCallbackTaskIndex(
            metadata.TaskIndex,
            metadata.TaskId,
            taskChain,
            callback.MsgName);
        var taskIndex = taskResolution.TaskIndex;
        var resolveSource = taskResolution.ResolveSource;
        var module = ResolveCallbackModule(taskChain, taskIndex);
        await RecordTaskResolutionWarningIfNeededAsync(
            taskResolution,
            callback.MsgName,
            runId,
            taskChain,
            metadata.TaskIndex,
            metadata.TaskId);

        switch (callback.MsgName)
        {
            case "TaskChainStart":
                _currentRunId = runId;
                if (string.Equals(TaskModuleTypes.Normalize(taskChain), TaskModuleTypes.Roguelike, StringComparison.OrdinalIgnoreCase)
                    && RoguelikeModule.HasPallasStartingOper())
                {
                    _ = Runtime.AchievementTrackerService.Unlock("PallasStarter");
                }

                if (taskIndex is int startedIndex && startedIndex >= 0)
                {
                    _taskChainStartedAt[startedIndex] = Stopwatch.GetTimestamp();
                }

                UpdateTaskStatus(taskIndex, metadata.TaskId, taskChain, TaskQueueItemStatus.Running);
                AppendWpfCallbackLog(callback, metadata, taskIndex);
                await RecordRuntimeStatusAsync(
                    runId,
                    taskIndex,
                    module,
                    callback.MsgName,
                    TaskQueueItemStatus.Running,
                    callback.PayloadJson,
                    resolveSource: resolveSource);
                break;
            case "SubTaskStart":
                UpdateTaskStatus(taskIndex, metadata.TaskId, taskChain, TaskQueueItemStatus.Running);
                StatusMessage = $"{taskChain ?? "Task"}::{metadata.SubTask ?? "SubTask"} running.";
                // Event-bearing pipeline tasks publish through the notification dispatcher; their
                // log line is presentation-only so the same publication cannot trigger twice.
                AppendWpfCallbackLog(
                    callback,
                    metadata,
                    taskIndex,
                    publishNotification: !HasSubTaskStartNotificationEvent(metadata));
                QueueSpecialCallbackNotification(callback.MsgName, metadata);
                await RecordRuntimeStatusAsync(
                    runId,
                    taskIndex,
                    module,
                    callback.MsgName,
                    TaskQueueItemStatus.Running,
                    callback.PayloadJson,
                    resolveSource: resolveSource);
                break;
            case "SubTaskCompleted":
                UpdateTaskStatus(taskIndex, metadata.TaskId, taskChain, TaskQueueItemStatus.Running);
                StatusMessage = $"{taskChain ?? "Task"}::{metadata.SubTask ?? "SubTask"} completed.";
                await UpdateMallDailyExecutionMarkerAsync(metadata, taskIndex);
                TrackAchievementsFromCallback(metadata, callback.MsgName);
                AppendWpfCallbackLog(callback, metadata, taskIndex);
                await RecordRuntimeStatusAsync(
                    runId,
                    taskIndex,
                    module,
                    callback.MsgName,
                    TaskQueueItemStatus.Running,
                    callback.PayloadJson,
                    resolveSource: resolveSource);
                break;
            case "TaskChainCompleted":
                UpdateTaskStatus(taskIndex, metadata.TaskId, taskChain, TaskQueueItemStatus.Success);
                if (string.Equals(TaskModuleTypes.Normalize(taskChain), TaskModuleTypes.UserDataUpdate, StringComparison.OrdinalIgnoreCase)
                    && UserDataUpdateModule.UpdateOperBox
                    && UserDataUpdateModule.UpdateDepot)
                {
                    _ = Runtime.AchievementTrackerService.Unlock("DoubleSync");
                }

                // WPF parity (AsstProxy TaskChainCompleted -> UpdateMainTasksProgress).
                if (IsMainTaskChainForProgress(taskChain))
                {
                    UpdateMainTasksProgress();
                }

                ClearRoguelikeCombatStateIfTaskCompleted(taskChain);
                await ConsumeFightOneShotParamsAfterCompletionAsync(taskChain, taskIndex);
                await AdvanceInfrastCustomPlanAfterCompletionAsync(metadata, taskIndex);
                TrackAchievementsFromCallback(metadata, callback.MsgName);
                AppendWpfCallbackLog(callback, metadata, taskIndex);
                await RecordRuntimeStatusAsync(
                    runId,
                    taskIndex,
                    module,
                    callback.MsgName,
                    TaskQueueItemStatus.Success,
                    callback.PayloadJson,
                    resolveSource: resolveSource);
                break;
            case "SubTaskError":
                // WPF ProcSubTaskError (AsstProxy.cs:1394+) only emits per-subtask
                // error logs; it never changes task status or run state. Core treats
                // SubTaskError as recoverable (drop recognition, penguin upload, ...),
                // so the task status projection and run ownership stay untouched.
                AppendWpfCallbackLog(callback, metadata, taskIndex);
                await RecordRuntimeStatusAsync(
                    runId,
                    taskIndex,
                    module,
                    callback.MsgName,
                    TaskQueueItemStatus.Running,
                    callback.PayloadJson,
                    resolveSource: resolveSource);
                break;
            case "TaskChainError":
                UpdateTaskStatus(taskIndex, metadata.TaskId, taskChain, TaskQueueItemStatus.Error);
                ClearRoguelikeCombatStateIfTaskCompleted(taskChain);
                LastErrorMessage = $"{callback.MsgName}: {callback.PayloadJson}";
                AppendWpfCallbackLog(callback, metadata, taskIndex, publishNotification: false);
                RecordFailedTaskSnapshot(callbackRunLease, metadata.TaskId, taskIndex, taskChain);
                await RecordRuntimeStatusAsync(
                    runId,
                    taskIndex,
                    module,
                    callback.MsgName,
                    TaskQueueItemStatus.Error,
                    callback.PayloadJson,
                    UiErrorCode.TaskRuntimeCallbackError,
                    resolveSource);
                QueueAutomaticNotifications(callback, metadata, taskIndex, runId);
                break;
            case "TaskChainStopped":
                _taskQueueRunActive = false;
                CancelStallReminder();
                CancelRunDurationLimitWatch();
                ClearRunDurationLimitOnceIfNeeded();
                // WPF SetStopped() logs "Stopped" (split on both sides) when the
                // stop callback arrives. notifyActivity stays false so the stall
                // reminder cancelled above is not restarted by this final entry.
                AppendLogEntry(
                    callback.Timestamp,
                    GetRootText("Stopped", "Has stopped"),
                    "INFO",
                    updateThumbnail: false,
                    notifyActivity: false,
                    splitMode: LogCardSplitMode.Both);
                ResetAllTaskStatuses();
                _clearTaskStatusesWhenStopped = false;

                ClearRoguelikeCombatStateIfTaskCompleted(taskChain);

                await RecordRuntimeStatusAsync(
                    runId,
                    taskIndex,
                    module,
                    callback.MsgName,
                    TaskQueueItemStatus.Skipped,
                    callback.PayloadJson,
                    resolveSource: resolveSource);
                CompleteTaskQueueRunOwnership(callbackRunLease);
                break;
            case "AllTasksCompleted":
                // WPF parity (AsstProxy.AllTasksCompleted, baa0032f70/91cdccbb17): whether this
                // terminal callback is a main queue completion is decided by the run ownership
                // that started it, not by a task-type whitelist. The old whitelist skipped
                // completion for Custom/SingleStep/UserDataUpdate entries queued in the main
                // queue and misjudged residual entries from failed feature starts.
                // The watermarked state handler may already have released the owner before this
                // UI handler runs, so the page-level marker set when the run started is
                // authoritative (WPF takes the owner before SetIdle(true) clears it).
                var isTaskQueueOwnedRun = _taskQueueRunActive
                    || (callbackRunLease is { } terminalLease
                        && string.Equals(terminalLease.Owner, TaskQueueRunOwner, StringComparison.Ordinal));
                _taskQueueRunActive = false;
                ResetAllTaskStatuses();
                // A pure data-update chain (OperBox/Depot) only reports through
                // finished_tasks and never sends TaskChainCompleted, so project those ids
                // as completed instead of leaving them idle.
                if (!isTaskQueueOwnedRun)
                {
                    foreach (var finishedTaskId in metadata.FinishedTaskIds)
                    {
                        if (Runtime.SessionService.TryResolveTaskIndexByCoreTaskId(finishedTaskId, out var finishedIndex)
                            && IsValidTaskIndex(finishedIndex, Tasks.Count))
                        {
                            Tasks[finishedIndex].Status = TaskQueueItemStatus.Success;
                            RefreshTaskItemLocalization(Tasks[finishedIndex]);
                        }
                    }
                }

                await RecordRuntimeStatusAsync(
                    runId,
                    taskIndex,
                    module,
                    callback.MsgName,
                    TaskQueueItemStatus.Success,
                    callback.PayloadJson,
                    resolveSource: resolveSource);
                // WPF ResetAllTemporaryVariable resets every Fight task, including disabled ones.
                for (var index = 0; index < Tasks.Count; index++)
                {
                    if (string.Equals(TaskModuleTypes.Normalize(Tasks[index].Type), TaskModuleTypes.Fight, StringComparison.OrdinalIgnoreCase))
                    {
                        await ConsumeFightOneShotParamsAfterCompletionAsync(TaskModuleTypes.Fight, index);
                    }
                }
                await ConsumeCompletedOneShotTaskEnabledStatesAsync();
                // WPF parity: AsstProxy marks the run idle before firing
                // CheckAfterCompleted in the background, so a new run may start while
                // post actions (e.g. the power-action confirmation countdown) are still
                // running. Release the run owner before executing post actions.
                CompleteTaskQueueRunOwnership(callbackRunLease);
                if (isTaskQueueOwnedRun)
                {
                    // WPF cda1c3b07f: snapshot the failed task names before the completion is
                    // reported. They drive the warning title, the summary log and the external
                    // body, and decide whether the post actions are skipped.
                    var failedTaskNames = GetFailedTaskNames();
                    var hasTaskErrors = failedTaskNames.Length > 0;
                    AppendTaskCompletionLog(callback.Timestamp, hasTaskErrors);
                    QueueAutomaticNotifications(callback, metadata, taskIndex, runId);
                    if (hasTaskErrors)
                    {
                        AppendLogEntry(
                            callback.Timestamp,
                            BuildTaskErrorSummaryLog(failedTaskNames),
                            "ERROR",
                            updateThumbnail: false,
                            notifyActivity: false,
                            splitMode: LogCardSplitMode.Both);
                    }

                    ScheduleSanityRecoveryReminder(callback.Timestamp);
                    if (!string.Equals(_lastPostActionRunId, runId, StringComparison.Ordinal))
                    {
                        _lastPostActionRunId = runId;
                        await ExecutePostActionAfterCompletionAsync(
                            callback,
                            runId,
                            taskIndex,
                            hasTaskErrors,
                            failedTaskNames);
                    }

                    // WPF AsstProxy unlocks LogSupervisor when the main task queue finishes while
                    // the overlay window has been created (i.e. the overlay is currently enabled).
                    if (IsOverlayActiveForLogSupervisor())
                    {
                        _ = Runtime.AchievementTrackerService.Unlock("LogSupervisor");
                    }

                    await TryTriggerPallasWineAsync(callback.Timestamp);
                }
                CancelStallReminder();
                CancelRunDurationLimitWatch();
                ClearRunDurationLimitOnceIfNeeded();
                CompleteTaskQueueRunOwnership();

                break;
            case "TaskChainExtraInfo":
            case "SubTaskExtraInfo":
                TrackAchievementsFromCallback(metadata, callback.MsgName);
                AppendWpfCallbackLog(callback, metadata, taskIndex);
                QueueSpecialCallbackNotification(callback.MsgName, metadata);
                await RecordRuntimeStatusAsync(
                    runId,
                    taskIndex,
                    module,
                    callback.MsgName,
                    "Observed",
                    callback.PayloadJson,
                    resolveSource: resolveSource);
                break;
            case "ConnectionInfo":
                AppendConnectionInfoUserLog(metadata);
                await RecordRuntimeStatusAsync(
                    runId,
                    taskIndex,
                    module,
                    callback.MsgName,
                    "Observed",
                    callback.PayloadJson,
                    resolveSource: resolveSource);
                break;
            case "ReportRequest":
                // WPF AsstProxy.ProcReportRequest (fire-and-forget): the GUI executes the
                // core-requested Penguin Stats / Yituliu upload.
                await RecordRuntimeStatusAsync(
                    runId,
                    taskIndex,
                    module,
                    callback.MsgName,
                    "Observed",
                    callback.PayloadJson,
                    resolveSource: resolveSource);
                _reportRequestTask = ProcessReportRequestAsync(callback);
                break;
            default:
                await RecordRuntimeStatusAsync(
                    runId,
                    taskIndex,
                    module,
                    callback.MsgName,
                    "Observed",
                    callback.PayloadJson,
                    resolveSource: resolveSource);
                break;
        }
    }

    private async Task ProcessReportRequestAsync(CoreCallbackEvent callback)
    {
        // Frozen WPF reference: AsstProxy.ProcReportRequest + GameDataReportService.PostWithRetryAsync.
        JsonObject? root = null;
        try
        {
            root = JsonNode.Parse(callback.PayloadJson) as JsonObject;
        }
        catch (JsonException)
        {
            // Handled below as an empty-URL report request.
        }

        var url = root is null ? null : GetStringValue(root, "url");
        if (string.IsNullOrEmpty(url))
        {
            Runtime.LogService.Error("Report request received with empty URL.");
            return;
        }

        var subTask = root is null ? string.Empty : GetStringValue(root, "subtask") ?? string.Empty;

        // 企鹅物流不收集 txwy 客户端数据
        if (string.Equals(subTask, GameDataReportService.PenguinStatsSubtask, StringComparison.Ordinal)
            && Runtime.ConfigurationService.TryGetCurrentProfile(out var reportProfile)
            && string.Equals(ResolveProfileClientType(reportProfile), "txwy", StringComparison.OrdinalIgnoreCase))
        {
            Runtime.LogService.Info("PenguinStats report skipped for txwy client type.");
            return;
        }

        Dictionary<string, string> headers = [];
        if (root?["headers"] is JsonObject headersObj)
        {
            foreach (var property in headersObj)
            {
                headers[property.Key] = property.Value?.ToString() ?? string.Empty;
            }
        }

        var body = root is null ? null : GetStringValue(root, "body");
        if (string.IsNullOrEmpty(body))
        {
            Runtime.LogService.Error("Report request received with empty body.");
            return;
        }

        string? newPenguinId = null;
        bool success;
        try
        {
            success = await _gameDataReportService.PostWithRetryAsync(
                url,
                body,
                headers,
                subTask,
                penguinId => newPenguinId = penguinId);
        }
        catch (Exception ex)
        {
            Runtime.LogService.Warn($"Failed to report: {url}; {ex.Message}");
            success = false;
        }

        if (!string.IsNullOrEmpty(newPenguinId))
        {
            Runtime.LogService.Info($"New PenguinId got: {newPenguinId}");
            await PersistPenguinIdIfEmptyAsync(newPenguinId);
        }

        if (!success)
        {
            AppendLogEntry(
                timestamp: callback.Timestamp,
                content: "Failed to report, " + GetRootText("GiveUpUploadingPenguins", "Abort upload to Penguin Statistics"),
                level: "WARN",
                updateThumbnail: false,
                notifyActivity: false);
        }
    }

    private async Task PersistPenguinIdIfEmptyAsync(string penguinId)
    {
        if (!Runtime.ConfigurationService.TryGetCurrentProfile(out var profile))
        {
            return;
        }

        // WPF only writes the server-assigned id back when the configured PenguinId is empty.
        if (profile.Values.TryGetValue(ConfigurationKeys.PenguinId, out var existing)
            && existing is JsonValue existingValue
            && existingValue.TryGetValue(out string? existingId)
            && !string.IsNullOrWhiteSpace(existingId))
        {
            return;
        }

        profile.Values[ConfigurationKeys.PenguinId] = JsonValue.Create(penguinId);
        _ = await ConfigurationSaveTracker.Instance.RunTrackedAsync(
            "TaskQueue.ReportRequest.PenguinId",
            Texts.GetOrDefault("Settings.Game.PenguinId", "PenguinId"),
            "TaskQueue.ReportRequest.PenguinId.Save",
            Runtime.DiagnosticsService,
            async cancellationToken =>
            {
                await Runtime.ConfigurationService.SaveAsync(cancellationToken);
                return true;
            });
    }

    private async Task AdvanceInfrastCustomPlanAfterCompletionAsync(CallbackPayload payload, int? taskIndex)
    {
        if (!string.Equals(TaskModuleTypes.Normalize(payload.TaskChain), TaskModuleTypes.Infrast, StringComparison.OrdinalIgnoreCase)
            || !IsValidTaskIndex(taskIndex, Tasks.Count))
        {
            return;
        }

        var index = taskIndex!.Value;
        var result = await Runtime.TaskQueueFeatureService.AdvanceInfrastCustomPlanAsync(index);
        if (!result.Success)
        {
            await RecordFailedResultAsync("TaskQueue.Infrast.AdvancePlan", ToFailureResult(result));
            return;
        }

        if (!result.Value.HasValue)
        {
            return;
        }

        await RefreshInfrastTaskPanelAsync(index);
    }

    private async Task ConsumeFightOneShotParamsAfterCompletionAsync(string? taskChain, int? taskIndex)
    {
        if (!string.Equals(TaskModuleTypes.Normalize(taskChain), TaskModuleTypes.Fight, StringComparison.OrdinalIgnoreCase)
            || !IsValidTaskIndex(taskIndex, Tasks.Count))
        {
            return;
        }

        var index = taskIndex!.Value;
        var result = await Runtime.TaskQueueFeatureService.ConsumeCompletedFightOneShotParamsAsync(index);
        if (!result.Success)
        {
            await RecordErrorAsync(
                "TaskQueue.Fight.OneShotReset",
                result.Error?.Message ?? "Failed to consume one-shot fight parameters after completion.");
            return;
        }

        if (result.Value == 0)
        {
            return;
        }

        var panel = TaskPanels.FirstOrDefault(candidate => candidate.TaskIndex == index);
        if (panel?.ModuleViewModel is FightTaskModuleViewModel module)
        {
            var paramsResult = await Runtime.TaskQueueFeatureService.GetTaskParamsAsync(index);
            if (paramsResult.Success && paramsResult.Value is not null)
            {
                await module.BindAsync(index);
                await RefreshTaskPanelValidationSummaryAsync(panel, CancellationToken.None);
            }
        }
    }

    private async Task RefreshInfrastTaskPanelAsync(int taskIndex)
    {
        var panel = TaskPanels.FirstOrDefault(candidate => candidate.TaskIndex == taskIndex);
        if (panel?.ModuleViewModel is not InfrastModuleViewModel module)
        {
            return;
        }

        var paramsResult = await Runtime.TaskQueueFeatureService.GetTaskParamsAsync(taskIndex);
        if (!paramsResult.Success || paramsResult.Value is null)
        {
            LastErrorMessage = paramsResult.Message;
            panel.ApplyLoadError(paramsResult.Message);
            await RecordFailedResultAsync("TaskQueue.Infrast.RefreshPlan", ToFailureResult(paramsResult));
            return;
        }

        await module.BindAsync(taskIndex, paramsResult.Value);
        await RefreshTaskPanelValidationSummaryAsync(panel, CancellationToken.None);
        OnPropertyChanged(nameof(InfrastModule));
    }

    private static UiOperationResult ToFailureResult<T>(UiOperationResult<T> result)
    {
        return UiOperationResult.Fail(
            result.Error?.Code ?? UiErrorCode.UiOperationFailed,
            result.Message,
            result.Error?.Details);
    }

    private async Task UpdateMallDailyExecutionMarkerAsync(CallbackPayload payload, int? taskIndex)
    {
        if (!string.Equals(TaskModuleTypes.Normalize(payload.TaskChain), TaskModuleTypes.Mall, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!IsValidTaskIndex(taskIndex, Tasks.Count) || string.IsNullOrWhiteSpace(payload.SubTask))
        {
            return;
        }

        // Real Core SubTaskCompleted callbacks always report subtask as the C++
        // class name ("ProcessTask" for pipeline tasks); the pipeline task name
        // lives in details.task (frozen WPF AsstProxy.ProcSubTaskCompleted).
        if (!string.Equals(payload.SubTask, "ProcessTask", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var completedTaskName = GetStringValue(payload.Details, "task");
        var updateCreditFight = string.Equals(completedTaskName, "EndOfActionThenStop", StringComparison.Ordinal);
        var updateVisitFriends = string.Equals(completedTaskName, "VisitLimited", StringComparison.Ordinal)
                                 || string.Equals(completedTaskName, "VisitNextBlack", StringComparison.Ordinal);
        if (!updateCreditFight && !updateVisitFriends)
        {
            return;
        }

        if (!Runtime.ConfigurationService.TryGetCurrentProfile(out var profile))
        {
            return;
        }

        var index = taskIndex!.Value;
        if (index < 0 || index >= profile.TaskQueue.Count)
        {
            return;
        }

        var task = profile.TaskQueue[index];
        if (!string.Equals(TaskModuleTypes.Normalize(task.Type), TaskModuleTypes.Mall, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        task.Params ??= new JsonObject();
        var clientType = ResolveProfileClientType(profile);
        var mark = MallDailyResetHelper.GetCurrentYjDateString(DateTime.UtcNow, clientType);
        var updated = false;
        if (updateCreditFight)
        {
            task.Params[UiMallCreditFightLastTime] = mark;
            updated = true;
        }

        if (updateVisitFriends)
        {
            task.Params[UiMallVisitFriendsLastTime] = mark;
            updated = true;
        }

        if (!updated)
        {
            return;
        }

        _ = await ConfigurationSaveTracker.Instance.RunTrackedAsync(
            "TaskQueue.MallDailyMarker",
            Texts.GetOrDefault("Mall.Title", "信用收取"),
            "TaskQueue.MallDailyMarker.Save",
            Runtime.DiagnosticsService,
            async cancellationToken =>
            {
                await Runtime.ConfigurationService.SaveAsync(cancellationToken);
                return true;
            });
    }

    internal static bool ShouldUnlockTaskStartCancelOnManualStop(DateTime? runStartedAt, DateTime stoppedAt)
        => runStartedAt is { } started && stoppedAt - started < TaskStartCancelUnlockWindow;

    private void TryUnlockTaskStartCancelOnManualStop()
    {
        if (ShouldUnlockTaskStartCancelOnManualStop(_runStartTime, DateTime.Now))
        {
            _ = Runtime.AchievementTrackerService.Unlock("TaskStartCancel");
        }
    }

    private bool IsOverlayActiveForLogSupervisor()
        => OverlayVisible || _overlaySharedState.Visible;

    private void TrackAchievementsAfterStart(int enabledTaskCount)
    {
        if (enabledTaskCount > 0)
        {
            _ = Runtime.AchievementTrackerService.SetProgress("TaskChainKing", enabledTaskCount);
        }

        Runtime.AchievementTrackerService.MissionStartCountAdd();
        Runtime.AchievementTrackerService.UseDailyAdd();
    }

    private void TrackAchievementsFromCallback(CallbackPayload payload, string callbackName)
    {
        if (!string.Equals(callbackName, "SubTaskCompleted", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(callbackName, "TaskChainCompleted", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(callbackName, "SubTaskExtraInfo", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (string.Equals(callbackName, "SubTaskCompleted", StringComparison.OrdinalIgnoreCase)
            && string.Equals(payload.SubTask, "ProcessTask", StringComparison.OrdinalIgnoreCase))
        {
            var taskChain = TaskModuleTypes.Normalize(payload.TaskChain);
            var taskName = GetStringValue(payload.Details, "task");
            if (string.Equals(taskChain, TaskModuleTypes.Infrast, StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(taskName, "UnlockClues", StringComparison.Ordinal))
                {
                    _ = Runtime.AchievementTrackerService.AddProgressToGroup("ClueUse");
                    Runtime.AchievementTrackerService.ClueObsessionAdd();
                }
                else if (string.Equals(taskName, "SendClues", StringComparison.Ordinal))
                {
                    _ = Runtime.AchievementTrackerService.AddProgressToGroup("ClueSend");
                }
            }
        }
    }

    private static string ResolveProfileClientType(UnifiedProfile profile)
    {
        if (!profile.Values.TryGetValue("ClientType", out var node) || node is not JsonValue value)
        {
            return "Official";
        }

        if (!value.TryGetValue(out string? clientType) || string.IsNullOrWhiteSpace(clientType))
        {
            return "Official";
        }

        return clientType.Trim();
    }

    private async Task<bool> EnsureEditableAsync(string scope, CancellationToken cancellationToken = default)
    {
        if (CanEdit)
        {
            return true;
        }

        return await ApplyResultAsync(
            UiOperationResult.Fail(
                UiErrorCode.TaskQueueEditBlocked,
                Texts.GetOrDefault(
                    "TaskQueue.Error.EditBlockedWhileRunning",
                    "Task editing is blocked while running.")),
            scope,
            cancellationToken);
    }

    private static bool IsValidTaskIndex(int? taskIndex, int count)
    {
        return taskIndex.HasValue && taskIndex.Value >= 0 && taskIndex.Value < count;
    }

    private CallbackTaskResolution ResolveCallbackTaskIndex(
        int? callbackTaskIndex,
        int? callbackTaskId,
        string? taskChain,
        string action)
    {
        if (IsValidTaskIndex(callbackTaskIndex, Tasks.Count))
        {
            return new CallbackTaskResolution(callbackTaskIndex, "task_index");
        }

        if (callbackTaskId.HasValue
            && Runtime.SessionService.TryResolveTaskIndexByCoreTaskId(callbackTaskId.Value, out var mappedIndex)
            && IsValidTaskIndex(mappedIndex, Tasks.Count))
        {
            return new CallbackTaskResolution(mappedIndex, "task_id_map");
        }

        return ResolveCallbackTaskByChain(taskChain, action);
    }

    private CallbackTaskResolution ResolveCallbackTaskByChain(string? taskChain, string action)
    {
        var matchedIndices = FindTaskIndicesByChain(taskChain);
        if (matchedIndices.Count == 0)
        {
            return new CallbackTaskResolution(
                null,
                "unresolved",
                WarningDetail: $"taskChain={taskChain ?? "-"} action={action} reason=no-matching-task-chain");
        }

        if (matchedIndices.Count == 1)
        {
            return new CallbackTaskResolution(matchedIndices[0], "chain_unique");
        }

        int selectedIndex;
        var strategy = "fallback-min-index";
        if (ShouldPreferRunningTask(action))
        {
            if (TryFindIndexByStatus(matchedIndices, TaskQueueItemStatus.Running, out selectedIndex))
            {
                strategy = "prefer-running";
            }
            else
            {
                selectedIndex = matchedIndices[0];
            }
        }
        else if (ShouldPreferIdleTask(action))
        {
            if (TryFindIndexByStatus(matchedIndices, TaskQueueItemStatus.Idle, out selectedIndex))
            {
                strategy = "prefer-idle";
            }
            else
            {
                selectedIndex = matchedIndices[0];
            }
        }
        else
        {
            selectedIndex = matchedIndices[0];
        }

        return new CallbackTaskResolution(
            selectedIndex,
            "chain_heuristic",
            WarningDetail: $"taskChain={taskChain ?? "-"} action={action} candidates={string.Join(",", matchedIndices)} selected={selectedIndex} strategy={strategy}");
    }

    private static bool ShouldPreferRunningTask(string action)
    {
        return action is "TaskChainCompleted" or "TaskChainError" or "SubTaskError" or "TaskChainStopped";
    }

    private static bool ShouldPreferIdleTask(string action)
    {
        return action is "TaskChainStart" or "SubTaskStart" or "SubTaskCompleted";
    }

    private bool TryFindIndexByStatus(IReadOnlyList<int> candidateIndices, string expectedStatus, out int selectedIndex)
    {
        foreach (var index in candidateIndices)
        {
            var task = Tasks[index];
            if (string.Equals(expectedStatus, TaskQueueItemStatus.Idle, StringComparison.OrdinalIgnoreCase))
            {
                if (!task.IsStatusIdle)
                {
                    continue;
                }
            }
            else if (!string.Equals(task.Status, expectedStatus, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            selectedIndex = index;
            return true;
        }

        selectedIndex = -1;
        return false;
    }

    private List<int> FindTaskIndicesByChain(string? taskChain)
    {
        var matches = new List<int>();
        if (string.IsNullOrWhiteSpace(taskChain))
        {
            return matches;
        }

        for (var i = 0; i < Tasks.Count; i++)
        {
            if (string.Equals(
                    TaskModuleTypes.Normalize(Tasks[i].Type),
                    taskChain,
                    StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(i);
            }
        }

        return matches;
    }

    private async Task RecordTaskResolutionWarningIfNeededAsync(
        CallbackTaskResolution resolution,
        string action,
        string runId,
        string? taskChain,
        int? callbackTaskIndex,
        int? callbackTaskId)
    {
        if (resolution.ResolveSource is not ("chain_heuristic" or "unresolved"))
        {
            return;
        }

        var payload =
            $"runId={runId} action={action} taskChain={taskChain ?? "-"} " +
            $"taskIndex={callbackTaskIndex?.ToString() ?? "-"} taskId={callbackTaskId?.ToString() ?? "-"} " +
            $"resolveSource={resolution.ResolveSource} detail={resolution.WarningDetail ?? "-"}";
        await RecordEventAsync("TaskQueue.Callback.ResolveTask", payload);
    }

    private string ResolveCallbackModule(string? taskChain, int? taskIndex)
    {
        if (!string.IsNullOrWhiteSpace(taskChain))
        {
            return taskChain!;
        }

        if (IsValidTaskIndex(taskIndex, Tasks.Count))
        {
            return TaskModuleTypes.Normalize(Tasks[taskIndex!.Value].Type);
        }

        return "TaskQueue";
    }

    /// <summary>
    /// 回填本轮每个队列条目对应的 Core 任务 id（WPF dev-v2 9e846609aa：LinkStart 序列化
    /// 返回 id 后写入条目，执行结束清空）。一个条目可能对应多条链，逐链状态由回调按 id 推进。
    /// </summary>
    private void SyncTaskIdsFromSession()
    {
        for (var index = 0; index < Tasks.Count; index++)
        {
            Tasks[index].SetTaskIds(Runtime.SessionService.GetCoreTaskIdsForQueueIndex(index));
        }
    }

    private void UpdateTaskStatus(int? taskIndex, int? taskId, string? taskChain, string status)
    {
        if (!IsValidTaskIndex(taskIndex, Tasks.Count))
        {
            return;
        }

        var task = Tasks[taskIndex!.Value];

        // WPF dev-v2 (9e846609aa/caec74ff1f/be31b86dbd): one queue row may own several
        // core chains (UserDataUpdate 2, DepotMaintain 1+N). When the callback carries a
        // task id that belongs to this row, update only that chain and re-aggregate with
        // Error > InProgress > all Completed > Skipped > Idle; the last chain must not
        // overwrite the whole row. Rows without chain ids keep the single-chain behavior.
        if (taskId.HasValue && task.TryApplyChainStatus(taskId.Value, status))
        {
            RefreshTaskItemLocalization(task);
            return;
        }

        task.Status = status;
        RefreshTaskItemLocalization(task);
    }

    /// <summary>
    /// Runs the completion post actions for a run that ended through the run duration limit.
    /// The end script is not launched here: <see cref="StopAsync"/> already took the per-run
    /// launch slot as a manual stop.
    /// </summary>
    private async Task RunPostActionsAfterManualStopAsync()
    {
        var once = PostActionModule.Once;
        // Snapshot the connection-filtered exit targets before the first await
        // (WPF 3b4f06dd86) so a connection switch during teardown cannot retarget the action.
        var postActionConfig = PostActionModule.BuildRuntimeConfig();
        try
        {
            var result = await Runtime.PostActionFeatureService.ExecuteAfterCompletionAsync(
                new PostActionExecutionContext(
                    "RunDurationLimit",
                    WasSuccessfulTaskChain: true,
                    RunId: _currentRunId),
                postActionConfig);
            if (!result.Success)
            {
                LastErrorMessage = result.Message;
                await RecordFailedResultAsync("PostAction.Execute", result);
                return;
            }

            StatusMessage = result.Message;
        }
        finally
        {
            if (once)
            {
                await PostActionModule.ReloadPersistentConfigAsync();
            }
        }
    }

    private async Task ExecutePostActionAfterCompletionAsync(
        CoreCallbackEvent callback,
        string runId,
        int? taskIndex,
        bool hasTaskErrors,
        IReadOnlyList<string> failedTaskNames)
    {
        var once = PostActionModule.Once;
        // WPF parity (3b4f06dd86): read the filtered exit getters before any await — the end
        // script below is awaited first and the user may switch the connection meanwhile.
        var postActionConfig = PostActionModule.BuildRuntimeConfig();
        try
        {
            // WPF parity (TaskQueueViewModel.CheckAfterCompleted -> RunStopScriptOnceAsync):
            // natural completion shares the per-run launch slot with the manual stop path.
            await RunStopScriptOnceAsync(manualStop: false);

            if (postActionConfig.SkipOnError && hasTaskErrors)
            {
                // WPF cda1c3b07f: skip every action but still restore the ｢this run only｣
                // checkbox. The restore lives in the finally so the early return cannot skip it.
                var failedTasksText = string.Join(", ", failedTaskNames);
                AppendLogEntry(
                    callback.Timestamp,
                    string.Format(
                        GetRootText("PostAction.SkippedDueToError", "Post actions skipped, failed task(s): {0}"),
                        failedTasksText),
                    "WARN",
                    updateThumbnail: false);
                await RecordEventAsync(
                    "PostAction.SkipOnError",
                    $"Skipped post actions because the run failed: {failedTasksText}");
                return;
            }

            var result = await Runtime.PostActionFeatureService.ExecuteAfterCompletionAsync(
                new PostActionExecutionContext(
                    callback.MsgName,
                    WasSuccessfulTaskChain: !hasTaskErrors,
                    RunId: runId,
                    TaskIndex: taskIndex),
                postActionConfig);
            if (!result.Success)
            {
                LastErrorMessage = result.Message;
                await RecordFailedResultAsync("PostAction.Execute", result);
                return;
            }

            StatusMessage = result.Message;
        }
        finally
        {
            if (once)
            {
                await PostActionModule.ReloadPersistentConfigAsync();
            }
        }
    }

    private void MarkRunningTasks(string status)
    {
        foreach (var task in Tasks.Where(t => string.Equals(t.Status, TaskQueueItemStatus.Running, StringComparison.OrdinalIgnoreCase)))
        {
            // The run is over: drop the per-chain ids so a late callback of the same run
            // cannot re-aggregate the row back to Running.
            task.ClearTaskIds();
            task.Status = status;
            RefreshTaskItemLocalization(task);
        }
    }

    private void ResetAllTaskStatuses()
    {
        foreach (var task in Tasks)
        {
            // WPF dev-v2 (be31b86dbd): core task ids live for one run only; the next
            // LinkStart reassigns them after the append completes, so stale chain ids
            // from a previous run can never drive the row aggregation.
            task.ClearTaskIds();
            if (string.Equals(task.Status, TaskQueueItemStatus.Idle, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            task.Status = TaskQueueItemStatus.Idle;
            RefreshTaskItemLocalization(task);
        }
    }

    private void SyncStoppedUiStateIfSessionNotActive()
    {
        if (CurrentSessionState is SessionState.Running or SessionState.Stopping)
        {
            return;
        }

        if (_clearTaskStatusesWhenStopped)
        {
            ResetAllTaskStatuses();
            _clearTaskStatusesWhenStopped = false;
        }
        else
        {
            MarkRunningTasks(TaskQueueItemStatus.Skipped);
        }

        CompleteTaskQueueRunOwnership();
    }

    private void CompleteTaskQueueRunOwnership()
        => CompleteTaskQueueRunOwnership(_activeRunLease?.Lease);

    private void CompleteTaskQueueRunOwnership(RunOwnershipLease? expectedLease)
    {
        if (!expectedLease.HasValue || !Runtime.SessionService.EndRun(expectedLease.Value))
        {
            return;
        }

        var lease = expectedLease.Value;
        var activeSnapshot = _activeRunLease;
        if (activeSnapshot is not null && activeSnapshot.Lease == lease)
        {
            _activeRunLease = null;
        }

        // The run is over: any forced roguelike delayed-stop request is resolved with
        // it, so a later run starts with a clean delayed-stop state.
        _roguelikeDelayStopForceRequested = false;
    }

    private async Task RecordRuntimeStatusAsync(
        string runId,
        int? taskIndex,
        string module,
        string action,
        string status,
        string message,
        string? errorCode = null,
        string resolveSource = "unresolved")
    {
        LastRuntimeStatus = new TaskRuntimeStatusSnapshot(
            RunId: runId,
            TaskIndex: taskIndex,
            Module: module,
            Action: action,
            Status: status,
            Message: message,
            Timestamp: DateTimeOffset.UtcNow);

        var code = string.IsNullOrWhiteSpace(errorCode) ? "-" : errorCode;
        var payload =
            $"runId={runId} taskIndex={taskIndex?.ToString() ?? "-"} module={module} action={action} " +
            $"resolveSource={resolveSource} errorCode={code} message={message}";
        if (code == "-")
        {
            await RecordEventAsync("TaskQueue.Callback", payload);
        }
        else
        {
            await RecordFailedResultAsync(
                "TaskQueue.Callback",
                UiOperationResult.Fail(code, payload));
        }
    }

    private readonly record struct CallbackTaskResolution(int? TaskIndex, string ResolveSource, string? WarningDetail = null);

    internal readonly record struct TaskQueueSystemNotification(
        string Title,
        string Message,
        string Scope,
        string Reason,
        string? ExternalMessage = null,
        NotificationKind Kind = NotificationKind.TaskComplete,
        string LogLevel = "INFO");

    private string ResolveRunId(string? callbackRunId)
    {
        if (!string.IsNullOrWhiteSpace(callbackRunId))
        {
            return callbackRunId!;
        }

        if (string.IsNullOrWhiteSpace(_currentRunId) || _currentRunId == "-")
        {
            _currentRunId = Guid.NewGuid().ToString("N");
        }

        return _currentRunId;
    }

    private static CallbackPayload ParseCallbackPayload(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return CallbackPayload.Empty;
        }

        try
        {
            if (JsonNode.Parse(payloadJson) is not JsonObject root)
            {
                return new CallbackPayload(null, null, null, null, null, [], null, null, null, null, "payload is not a JSON object");
            }

            var taskChain = GetStringValue(root, "task_chain") ?? GetStringValue(root, "taskchain");
            var subTask = GetStringValue(root, "sub_task") ?? GetStringValue(root, "subtask");
            var runId = GetStringValue(root, "run_id")
                        ?? GetStringValue(root, "runid")
                        ?? GetStringValue(root, "uuid")
                        ?? GetStringValue(root, "id");
            var taskIndex = GetIntValue(root, "task_index") ?? GetIntValue(root, "taskindex");
            var taskId = GetIntValue(root, "task_id") ?? GetIntValue(root, "taskid");
            var finishedTaskIds = GetIntArrayValue(root, "finished_tasks");
            var what = GetStringValue(root, "what");
            var why = GetStringValue(root, "why");
            var details = GetObjectValue(root, "details");

            return new CallbackPayload(taskChain, subTask, runId, taskIndex, taskId, finishedTaskIds, what, why, details, root, null);
        }
        catch (JsonException ex)
        {
            return new CallbackPayload(null, null, null, null, null, [], null, null, null, null, $"payload parse failed: {ex.Message}");
        }
    }

    private readonly record struct CallbackPayload(
        string? TaskChain,
        string? SubTask,
        string? RunId,
        int? TaskIndex,
        int? TaskId,
        IReadOnlyList<int> FinishedTaskIds,
        string? What,
        string? Why,
        JsonObject? Details,
        JsonObject? Root,
        string? ParseError = null)
    {
        public static CallbackPayload Empty { get; } = new(null, null, null, null, null, [], null, null, null, null, null);

        public bool HasParseError => !string.IsNullOrWhiteSpace(ParseError);
    }

    private readonly record struct TaskQueueCallbackUserLog(
        string Content,
        string Level = "INFO",
        bool UpdateThumbnail = false,
        bool ForceScreenshot = false,
        string? Color = null,
        string Weight = "Regular",
        LogCardSplitMode SplitMode = LogCardSplitMode.None);

    private enum LogCardSplitMode
    {
        None,
        Before,
        After,
        Both,
    }

    private bool ShouldDelayStopUntilRoguelikeCombatComplete()
    {
        return _roguelikeInCombat && TryReadProfileBool(
            Runtime.ConfigurationService.CurrentConfig,
            ConfigurationKeys.RoguelikeDelayAbortUntilCombatComplete,
            false);
    }

    private async Task WaitUntilRoguelikeCombatCompleteAsync(CancellationToken cancellationToken)
    {
        const int MaxWaitSeconds = 600;
        var elapsed = 0;
        while (elapsed < MaxWaitSeconds && _roguelikeInCombat)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_roguelikeDelayStopForceRequested)
            {
                Runtime.LogService.Info("TaskQueue.Stop: roguelike delayed stop interrupted by a repeated stop request.");
                break;
            }

            var delayEnabled = TryReadProfileBool(
                Runtime.ConfigurationService.CurrentConfig,
                ConfigurationKeys.RoguelikeDelayAbortUntilCombatComplete,
                false);
            if (!delayEnabled)
            {
                break;
            }

            CurrentSessionState = Runtime.SessionService.CurrentState;
            if (CurrentSessionState != SessionState.Running)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            elapsed++;
        }
    }

    private void UpdateRoguelikeCombatState(string callbackName, CallbackPayload payload)
    {
        if (!string.Equals(callbackName, "SubTaskExtraInfo", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!string.Equals(
                TaskModuleTypes.Normalize(payload.TaskChain),
                TaskModuleTypes.Roguelike,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (string.Equals(payload.What, "RoguelikeCombatEnd", StringComparison.OrdinalIgnoreCase))
        {
            _roguelikeInCombat = false;
            return;
        }

        var delayEnabled = TryReadProfileBool(
            Runtime.ConfigurationService.CurrentConfig,
            ConfigurationKeys.RoguelikeDelayAbortUntilCombatComplete,
            false);
        if (!delayEnabled)
        {
            return;
        }

        if (string.Equals(payload.What, "StageInfo", StringComparison.OrdinalIgnoreCase))
        {
            _roguelikeInCombat = true;
        }
    }

    private void ClearRoguelikeCombatStateIfTaskCompleted(string? taskChain)
    {
        if (string.Equals(TaskModuleTypes.Normalize(taskChain), TaskModuleTypes.Roguelike, StringComparison.OrdinalIgnoreCase))
        {
            _roguelikeInCombat = false;
        }
    }

    private string ResolveLanguage()
    {
        if (Runtime.ConfigurationService.CurrentConfig.GlobalValues.TryGetValue(ConfigurationKeys.Localization, out var value)
            && value is JsonValue jsonValue
            && jsonValue.TryGetValue(out string? language)
            && !string.IsNullOrWhiteSpace(language))
        {
            return UiLanguageCatalog.Normalize(language);
        }

        return UiLanguageCatalog.Normalize(_uiLanguageCoordinator.CurrentLanguage);
    }

    private void OnUnifiedLanguageChanged(object? sender, UiLanguageChangedEventArgs e)
    {
        if (Avalonia.Application.Current is null)
        {
            SetLanguage(e.CurrentLanguage);
            return;
        }

        Dispatcher.UIThread.Post(() => SetLanguage(e.CurrentLanguage), DispatcherPriority.Send);
    }

    private void RefreshSelectionBatchModeFromConfig()
    {
        var config = Runtime.ConfigurationService.CurrentConfig;
        var inverseMode = TryReadProfileBool(config, ConfigurationKeys.MainFunctionInverseMode, false);
        ApplySelectionBatchMode(
            // WPF reads GUI.InverseClearMode via ConfigurationHelper.GetGlobalValue,
            // so the Clear/Inverse/ClearInverse mode is global, not profile-scoped.
            TryReadGlobalString(config.GlobalValues, ConfigurationKeys.InverseClearMode, "Clear"),
            inverseMode);
    }

    private async Task PersistSelectionBatchModeAsync(CancellationToken cancellationToken = default)
    {
        var config = Runtime.ConfigurationService.CurrentConfig;
        if (config.Profiles.TryGetValue(config.CurrentProfile, out var profile))
        {
            profile.Values[ConfigurationKeys.MainFunctionInverseMode] = JsonValue.Create(SelectionBatchMode == SelectionBatchMode.Inverse);
        }
        else
        {
            config.GlobalValues[ConfigurationKeys.MainFunctionInverseMode] = JsonValue.Create(SelectionBatchMode == SelectionBatchMode.Inverse);
        }

        if (ShowBatchModeToggle)
        {
            config.GlobalValues[ConfigurationKeys.InverseClearMode] = JsonValue.Create("ClearInverse");
            foreach (var profileEntry in config.Profiles.Values)
            {
                profileEntry.Values.Remove(ConfigurationKeys.InverseClearMode);
            }
        }

        _ = await ConfigurationSaveTracker.Instance.RunTrackedAsync(
            "TaskQueue.SelectionBatchMode",
            ResolveTaskQueueSaveDisplayName(),
            "TaskQueue.SelectionBatchMode.Save",
            Runtime.DiagnosticsService,
            async ct =>
            {
                await Runtime.ConfigurationService.SaveAsync(ct);
                return true;
            },
            cancellationToken);
    }

    private static string TryReadGlobalString(
        IReadOnlyDictionary<string, JsonNode?> values,
        string key,
        string fallback)
    {
        if (!values.TryGetValue(key, out var node) || node is null)
        {
            return fallback;
        }

        if (node is JsonValue jsonValue && jsonValue.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        return fallback;
    }

    private static bool TryReadGlobalBool(
        IReadOnlyDictionary<string, JsonNode?> values,
        string key,
        bool fallback)
    {
        if (!values.TryGetValue(key, out var node) || node is null)
        {
            return fallback;
        }

        if (node is JsonValue jsonValue)
        {
            if (jsonValue.TryGetValue(out bool parsedBool))
            {
                return parsedBool;
            }

            if (jsonValue.TryGetValue(out int parsedInt))
            {
                return parsedInt != 0;
            }

            if (jsonValue.TryGetValue(out string? text) && bool.TryParse(text, out parsedBool))
            {
                return parsedBool;
            }
        }

        return fallback;
    }

    private static int TryReadGlobalInt(
        IReadOnlyDictionary<string, JsonNode?> values,
        string key,
        int fallback)
    {
        if (!values.TryGetValue(key, out var node) || node is null)
        {
            return fallback;
        }

        if (node is JsonValue jsonValue)
        {
            if (jsonValue.TryGetValue(out int parsedInt))
            {
                return parsedInt;
            }

            if (jsonValue.TryGetValue(out string? text) && int.TryParse(text, out parsedInt))
            {
                return parsedInt;
            }
        }

        return fallback;
    }

    private static string TryReadProfileString(UnifiedConfig config, string key, string fallback)
    {
        if (TryGetProfileNode(config, key, out var node)
            && TryReadStringNode(node, out var value))
        {
            return value;
        }

        return TryReadGlobalString(config.GlobalValues, key, fallback);
    }

    private static bool TryReadProfileBool(UnifiedConfig config, string key, bool fallback)
    {
        if (TryGetProfileNode(config, key, out var node)
            && TryReadBoolNode(node, out var value))
        {
            return value;
        }

        return TryReadGlobalBool(config.GlobalValues, key, fallback);
    }

    /// <summary>
    /// 读取三态布尔（WPF dev-v2 <c>5a55fc8ac1</c> <c>RuntimeSettings.EnableRunDurationLimit</c>）。
    /// 档案里的 JSON null 是 ｢仅本次｣ 的有效取值，必须与缺键（回落全局/默认值）区分开。
    /// </summary>
    /// <param name="config">当前配置。</param>
    /// <param name="key">设置键。</param>
    /// <param name="fallback">键缺失或值不可解析时的默认值。</param>
    /// <returns>三态值。</returns>
    private static bool? TryReadProfileNullableBool(UnifiedConfig config, string key, bool? fallback)
    {
        if (!string.IsNullOrWhiteSpace(config.CurrentProfile)
            && config.Profiles.TryGetValue(config.CurrentProfile, out var profile)
            && profile.Values.TryGetValue(key, out var node))
        {
            if (node is null)
            {
                return null;
            }

            return TryReadBoolNode(node, out var value) ? value : fallback;
        }

        // 档案未配置时沿用既有读取顺序：先看全局同名键，再回落到默认值。
        if (config.GlobalValues.TryGetValue(key, out var globalNode) && globalNode is not null)
        {
            return TryReadBoolNode(globalNode, out var globalValue) ? globalValue : fallback;
        }

        return fallback;
    }

    private static int TryReadProfileInt(UnifiedConfig config, string key, int fallback)
    {
        if (TryGetProfileNode(config, key, out var node)
            && TryReadIntNode(node, out var value))
        {
            return value;
        }

        return TryReadGlobalInt(config.GlobalValues, key, fallback);
    }

    private static bool TryGetProfileNode(UnifiedConfig config, string key, out JsonNode? node)
    {
        if (!string.IsNullOrWhiteSpace(config.CurrentProfile)
            && config.Profiles.TryGetValue(config.CurrentProfile, out var profile)
            && profile.Values.TryGetValue(key, out node)
            && node is not null)
        {
            return true;
        }

        node = null;
        return false;
    }

    private static bool TryReadStringNode(JsonNode? node, out string value)
    {
        if (node is JsonValue jsonValue
            && jsonValue.TryGetValue(out string? text)
            && !string.IsNullOrWhiteSpace(text))
        {
            value = text.Trim();
            return true;
        }

        var raw = node?.ToString();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            value = raw.Trim();
            return true;
        }

        value = string.Empty;
        return false;
    }

    private void ApplyGuiSettingsFromConfig()
    {
        if (Runtime.ConfigurationService.TryGetCurrentProfile(out var profile))
        {
            ConnectionGameProfileSync.ReadFromProfile(profile, _connectionGameSharedState, tolerateMissing: true);
        }

        _logTimestampFormat = ResolveLogTimestampFormat();
        _useSystemNotifications = TryReadGlobalBool(
            Runtime.ConfigurationService.CurrentConfig.GlobalValues,
            ConfigurationKeys.UseNotify,
            fallback: true);
        // WPF parity (ConfigurationHelper.GetValue is profile-first with global fallback).
        UseCardLog = TryReadProfileBool(
            Runtime.ConfigurationService.CurrentConfig,
            ConfigurationKeys.UseCardLog,
            fallback: true);
        RefreshSelectionBatchModeFromConfig();
        RefreshRoguelikeGuiDependentOptions();
    }

    private void ApplySelectionBatchMode(string inverseClearMode, bool? persistedInverseMode = null)
    {
        var normalized = string.IsNullOrWhiteSpace(inverseClearMode)
            ? "Clear"
            : inverseClearMode.Trim();

        if (string.Equals(normalized, "Inverse", StringComparison.OrdinalIgnoreCase))
        {
            ShowBatchModeToggle = false;
            SelectionBatchMode = SelectionBatchMode.Inverse;
            return;
        }

        if (string.Equals(normalized, "ClearInverse", StringComparison.OrdinalIgnoreCase))
        {
            ShowBatchModeToggle = true;
            if (persistedInverseMode.HasValue)
            {
                SelectionBatchMode = persistedInverseMode.Value
                    ? SelectionBatchMode.Inverse
                    : SelectionBatchMode.Clear;
            }

            return;
        }

        ShowBatchModeToggle = false;
        SelectionBatchMode = SelectionBatchMode.Clear;
    }

    private string ResolveLogTimestampFormat()
    {
        return NormalizeLogTimestampFormat(
            TryReadGlobalString(
                Runtime.ConfigurationService.CurrentConfig.GlobalValues,
                ConfigurationKeys.LogItemDateFormat,
                DefaultLogItemDateFormat));
    }

    private string FormatLogTimestamp(DateTimeOffset timestamp)
    {
        try
        {
            return timestamp.ToLocalTime().ToString(_logTimestampFormat, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (FormatException)
        {
            return timestamp.ToLocalTime().ToString(DefaultLogItemDateFormat, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static string NormalizeLogTimestampFormat(string? format)
    {
        return string.IsNullOrWhiteSpace(format) ? DefaultLogItemDateFormat : format.Trim();
    }

    private static bool TryReadBoolNode(JsonNode? node, out bool value)
    {
        if (node is JsonValue jsonValue)
        {
            if (jsonValue.TryGetValue(out bool parsedBool))
            {
                value = parsedBool;
                return true;
            }

            if (jsonValue.TryGetValue(out int parsedInt))
            {
                value = parsedInt != 0;
                return true;
            }

            if (jsonValue.TryGetValue(out string? text))
            {
                if (bool.TryParse(text, out parsedBool))
                {
                    value = parsedBool;
                    return true;
                }

                if (int.TryParse(text, out parsedInt))
                {
                    value = parsedInt != 0;
                    return true;
                }
            }
        }

        value = false;
        return false;
    }

    private static bool TryReadIntNode(JsonNode? node, out int value)
    {
        if (node is JsonValue jsonValue)
        {
            if (jsonValue.TryGetValue(out int parsedInt))
            {
                value = parsedInt;
                return true;
            }

            if (jsonValue.TryGetValue(out bool parsedBool))
            {
                value = parsedBool ? 1 : 0;
                return true;
            }

            if (jsonValue.TryGetValue(out string? text) && int.TryParse(text, out parsedInt))
            {
                value = parsedInt;
                return true;
            }
        }

        value = 0;
        return false;
    }

    private void PrepareForConfigurationContextSwitch()
    {
        _guideState.ResetDemoProgress();
        CancelTypedModuleAutoSave();
        CancelTaskQueueAutoSave();
        CancelPendingBinding();
        ClearTaskModuleBindings();
    }

    private void CancelTypedModuleAutoSave()
    {
        lock (_moduleAutoSaveGate)
        {
            _moduleAutoSaveCts?.Cancel();
            _moduleAutoSaveCts?.Dispose();
            _moduleAutoSaveCts = null;
        }
    }

    private void CancelTaskQueueAutoSave()
    {
        lock (_taskQueueAutoSaveGate)
        {
            _taskQueueAutoSaveCts?.Cancel();
            _taskQueueAutoSaveCts?.Dispose();
            _taskQueueAutoSaveCts = null;
        }
    }

    private void CancelPendingBinding()
    {
        lock (_pendingBindingGate)
        {
            _pendingBindingTask = Task.CompletedTask;
        }

        IsSelectedTaskBindingPending = false;
    }

    private void RememberSelectedTaskIndex()
    {
        if (!Runtime.ConfigurationService.TryGetCurrentProfile(out var profile))
        {
            return;
        }

        var selectedIndex = _selectedTask is null ? -1 : Tasks.IndexOf(_selectedTask);
        profile.Values[TaskSelectedIndexConfigKey] = JsonValue.Create(selectedIndex);
        RegisterTaskQueueSavePending();
    }

    private int? ResolveReloadSelectionIndex(bool preferProfileSelectedIndex, int previousSelectedIndex, int taskCount)
    {
        if (taskCount <= 0)
        {
            return null;
        }

        if (preferProfileSelectedIndex)
        {
            // WPF SpecificConfig.TaskSelectedIndex defaults to -1 when the key is
            // absent, and InitializeItems falls back from an invalid index to the
            // first Fight task and then to the first task; it never reuses the
            // previous profile's numeric index.
            var persistedIndex = TryReadPersistedSelectedTaskIndex(out var storedIndex)
                ? storedIndex
                : -1;
            return persistedIndex >= 0 && persistedIndex < taskCount
                ? persistedIndex
                : ResolveFightTaskIndex();
        }

        if (previousSelectedIndex >= 0 && previousSelectedIndex < taskCount)
        {
            return previousSelectedIndex;
        }

        return 0;
    }

    private int ResolveFightTaskIndex()
    {
        for (var index = 0; index < Tasks.Count; index++)
        {
            if (string.Equals(
                    TaskModuleTypes.Normalize(Tasks[index].Type),
                    TaskModuleTypes.Fight,
                    StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return 0;
    }

    private bool TryReadPersistedSelectedTaskIndex(out int index)
    {
        index = -1;
        if (!TryGetProfileNode(Runtime.ConfigurationService.CurrentConfig, TaskSelectedIndexConfigKey, out var node)
            || node is null)
        {
            return false;
        }

        return TryReadIntNode(node, out index);
    }

    private async Task RefreshOverlayStatusTextAsync(CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(_overlaySharedState.StatusMessage))
        {
            OverlayStatusText = _overlaySharedState.StatusMessage;
            return;
        }

        var snapshotResult = await Runtime.PlatformCapabilityService.GetSnapshotAsync(cancellationToken);
        if (snapshotResult.Success && snapshotResult.Value is not null)
        {
            OverlayStatusText = BuildCapabilityLine(PlatformCapabilityId.Overlay, snapshotResult.Value.Overlay);
            return;
        }

        OverlayStatusText = PlatformCapabilityTextMap.FormatSnapshotUnavailable(
            Texts.Language,
            snapshotResult.Message,
            _localizationFallbackReporter);
    }

    private void OnSessionStateChanged(SessionState state)
    {
        void Apply(SessionState changedState)
        {
            var currentState = Runtime.SessionService.CurrentState;
            if (changedState != currentState)
            {
                return;
            }

            CurrentSessionState = changedState;
            OnPropertyChanged(nameof(IsRunOwnedByAnotherFeature));
            OnPropertyChanged(nameof(IsOwnRunActive));
            if (!IsOwnRunActive)
            {
                _isRunButtonStopHovered = false;
                OnPropertyChanged(nameof(RunButtonText));
                OnPropertyChanged(nameof(RunButtonToolTip));
            }

            if (changedState is SessionState.Running or SessionState.Stopping)
            {
                return;
            }

            if (_isStartRequestActive)
            {
                return;
            }

            if (changedState == SessionState.Connected
                && Runtime.SessionService.IsRunOwner(TaskQueueRunOwner))
            {
                return;
            }

            _roguelikeInCombat = false;
            IsWaitingForStop = false;
            // WPF parity (RunningState Idle -> UpdateMainTasksProgress(0)).
            UpdateMainTasksProgress(0);
            CancelStallReminder();
            CancelRunDurationLimitWatch();
            ClearRunDurationLimitOnceIfNeeded();
            SyncStoppedUiStateIfSessionNotActive();
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Apply(state);
            return;
        }

        Dispatcher.UIThread.Post(() => Apply(state));
    }
}
