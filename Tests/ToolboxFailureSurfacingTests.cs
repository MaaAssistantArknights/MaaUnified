using System.Text.Json.Nodes;
using MAAUnified.App.Features.Dialogs;
using MAAUnified.App.ViewModels.Toolbox;
using MAAUnified.Application.Models;
using MAAUnified.CoreBridge;

namespace MAAUnified.Tests;

/// <summary>
/// 工具箱失败反馈：识别阶段的 TaskChainError 必须落到小工具页自己的信息行并标红，
/// 而不是只在主界面弹框；执行历史里的工具名也要用本地化显示名。
/// </summary>
public sealed class ToolboxFailureSurfacingTests
{
    [Fact]
    public async Task TaskChainError_ShouldSurfaceLocalizedFailureOnOperBoxPage()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        await vm.StartOperBoxAsync();
        Assert.True(vm.IsOperBoxExecuting);
        Assert.False(vm.IsOperBoxInfoError);

        vm.ApplyRuntimeCallback(CreateCallback(
            "TaskChainError",
            new JsonObject
            {
                ["taskchain"] = "OperBox",
            }));

        var expected = string.Format(
            vm.Texts["Toolbox.Error.ToolFailed"],
            vm.Texts["Toolbox.ToolName.OperBox"]);
        Assert.Equal(ToolboxExecutionState.Failed, vm.ExecutionState);
        Assert.Equal(expected, vm.OperBoxInfo);
        Assert.True(vm.IsOperBoxInfoError);

        // 执行历史用本地化工具名，不再落成 OperBox 这类枚举名。
        var record = Assert.Single(vm.ExecutionHistory);
        Assert.False(record.Success);
        Assert.Equal(vm.Texts["Toolbox.ToolName.OperBox"], record.ToolName);
    }

    [Fact]
    public async Task TaskChainError_ShouldOnlyMarkTheFailedToolInfoRow()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        await vm.StartRecruitAsync();
        vm.ApplyRuntimeCallback(CreateCallback(
            "TaskChainError",
            new JsonObject
            {
                ["taskchain"] = "Recruit",
            }));

        Assert.True(vm.IsRecruitInfoError);
        Assert.False(vm.IsOperBoxInfoError);
        Assert.False(vm.IsDepotInfoError);
        Assert.Equal(
            vm.Texts["Toolbox.Error.RecruitFailed"],
            vm.RecruitInfo);
    }

    [Fact]
    public async Task ManualStop_ShouldNotMarkOperBoxInfoAsError()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        await vm.StartOperBoxAsync();
        await vm.StopActiveToolAsync();

        Assert.Equal(vm.Texts["Toolbox.Status.ManuallyStopped"], vm.OperBoxInfo);
        Assert.False(vm.IsOperBoxInfoError);
    }

    [Fact]
    public async Task ConnectSupersededByNewerOperation_ShouldBeCancelledNotReportedAsFailure()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var dialogErrors = new List<DialogErrorRaisedEvent>();
        fixture.Runtime.DialogFeatureService.ErrorRaised += (_, e) => dialogErrors.Add(e);
        fixture.Bridge.ForceConnectFailure = true;
        fixture.Bridge.ConnectFailureCode = CoreErrorCode.ConnectTimeout;
        fixture.Bridge.ConnectFailureMessage = "Connect was superseded by a newer operation.";

        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();
        await vm.StartOperBoxAsync();

        // 被别处发起的连接顶掉属于预期内取消：小工具页只提示接管，不弹错误框、不标红。
        Assert.Empty(dialogErrors);
        Assert.Equal(vm.Texts["Toolbox.Status.Superseded"], vm.OperBoxInfo);
        Assert.False(vm.IsOperBoxInfoError);
        var record = Assert.Single(vm.ExecutionHistory);
        Assert.Equal(UiErrorCode.ToolboxExecutionCancelled, record.ErrorCode);
        Assert.Equal(vm.Texts["Toolbox.ToolName.OperBox"], record.ToolName);
    }

    [Fact]
    public async Task PeepConnectFailure_ShouldSurfaceOnPeepPage()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        fixture.Bridge.ForceConnectFailure = true;
        fixture.Bridge.ConnectFailureCode = CoreErrorCode.ConnectFailed;
        fixture.Bridge.ConnectFailureMessage = "Connection command failed to exec";

        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();
        await vm.TogglePeepAsync();

        Assert.True(vm.IsPeepInfoError);
        Assert.Equal(vm.Texts["Toolbox.Error.ConnectionFailed"], vm.PeepStatusText);
    }

    [Fact]
    public async Task PixelPaintStartWithoutImage_ShouldSurfaceFailureOnPixelPaintPage()
    {
        await using var fixture = await ToolboxTestFixture.CreateAsync();
        var vm = new ToolboxPageViewModel(fixture.Runtime, fixture.ConnectionState);
        await vm.InitializeAsync();

        await vm.StartPixelPaintAsync();

        Assert.True(vm.PixelPaint.IsStatusError);
        Assert.Contains(vm.PixelPaint.NeedImageText, vm.PixelPaint.StatusText, StringComparison.Ordinal);
    }

    private static CoreCallbackEvent CreateCallback(string msgName, JsonObject payload)
    {
        return new CoreCallbackEvent(0, msgName, payload.ToJsonString(), DateTimeOffset.Now);
    }
}
