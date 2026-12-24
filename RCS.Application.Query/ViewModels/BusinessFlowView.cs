#nullable enable
using System;
using System.Collections.Generic;

namespace Kean.Application.Query.ViewModels;

// 业务读模型和内核执行快照共享序列化形状，不依赖仿真会话或增加命令能力。
public sealed record BusinessFlowPage(DateTime GeneratedAtUtc, IReadOnlyList<BusinessFlow> Items)
{
    public string Mode => "Business";
}
public sealed record BusinessStep(
    string Id, string Title, string State, DateTime? BeganAtUtc,
    DateTime? FinishedAtUtc, string? Reason, string Evidence,
    string? BeganAtLocal = null, string? FinishedAtLocal = null,
    string? Category = null, int? TaskId = null);
/// <summary>
/// 控制单拆出来的一个子任务（固定设备段或四向车段），按执行顺序排列；属于它的步骤用 <see cref="BusinessStep.TaskId"/> 对应。
/// State 与步骤同一套取值；Error 是设备段的异常或受阻原因
/// </summary>
public sealed record BusinessFlowTask(
    int Id, string Kind, string? Type, string State, string? Start, string? End,
    string? JobId = null, int? Vehicle = null, string? Error = null,
    string? BeganAtLocal = null, string? FinishedAtLocal = null)
{
    public const string Device = "Device";
    public const string Shuttle = "Vehicle";
}
public sealed record BusinessEvent(DateTime AtUtc, string Type, string Message);
public sealed record BusinessEta(int? Seconds, string Reason, string? Target);
public sealed record BusinessRecovery(bool Allowed, string? Action, string Reason, string? Revision);
public sealed record BusinessFlow(
    string ControlId, int? ControlStatus, string OriginTable, string LinkState,
    string? CompletedAtLocal, string Kind, string Status, string? Source, string? Destination,
    string? JobId, string? ClaimVersion, int? AssignedVehicle, string? RequestId, string? RouteId,
    int? ConfirmedStep, int? GrantedStep, int? LastStep, DateTime? UpdatedAtUtc,
    IReadOnlyList<BusinessStep> Steps, IReadOnlyList<BusinessFlowTask> Tasks, IReadOnlyList<BusinessEvent> Events,
    string? Barcode = null, string? ManageId = null, string? MaterialName = null,
    string? BeganAtLocal = null, string? ErrorText = null,
    string? ScannedAtLocal = null, string? ScanDevice = null, string? FlowPattern = null)
{
    public string FlowId => "CTRL:" + ControlId;
    public string Scope => "Business";
    public string Origin => "AutomaticBusiness";
    public string? CurrentCell => null;
    public object? Blocker => null;
    public BusinessEta Eta => new(null, "管理单没有经确认的全程预约，无法推算出口时间", Destination);
    public BusinessRecovery Recovery => new(false, null, "管理任务追溯只读，不能由历史节点重发或恢复", null);
}
