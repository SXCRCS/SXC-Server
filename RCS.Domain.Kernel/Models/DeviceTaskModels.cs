using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
namespace Kean.Domain.Kernel.Models;

/// <summary>设备任务种类。PickUp = 取货（顶升）、DropOff = 放货（放下）；InPlace 现在只用于换层，升级前的取放货记录也是它。</summary>
public enum DeviceTaskKind { Straight, Wait, InPlace, PickUp, DropOff }

/// <summary>设备任务状态。</summary>
public enum DeviceTaskStatus { Sent, Completed, Cancelled, Accepted, Unknown }

/// <summary>一条设备任务（与 dbo.device_task 一行一一对应）。</summary>
public sealed record DeviceTask(
    long TaskId, int RmsId, string RouteId, int Seq,
    DeviceTaskKind Kind, int FromStep, int ToStep,
    int FromCell, int ToCell, TravelAxis Axis,
    DeviceTaskStatus Status, DateTime CreatedUtc, DateTime? FinishedUtc = null,
    int? WireTaskNo = null, string? Payload = null)
{
    /// <summary>是否活动任务（Sent / Accepted / Unknown）</summary>
    public bool IsActive => Status is DeviceTaskStatus.Sent or DeviceTaskStatus.Accepted or DeviceTaskStatus.Unknown;

    /// <summary>车不换格的动作（取货、放货、换层）</summary>
    public bool IsInPlace => Kind is DeviceTaskKind.InPlace or DeviceTaskKind.PickUp or DeviceTaskKind.DropOff;

    /// <summary>写了库、没发给车就撤回的，不算发过</summary>
    public bool NeverSent => Status == DeviceTaskStatus.Cancelled && WireTaskNo is null;

    /// <summary>原地取放货的路线号；claim = 作业认领版本，人工单步取放没有作业、不带</summary>
    public static string ServiceRouteId(int rmsId, long taskId, long? claim) => $"SVC-{rmsId}-{taskId}" + (claim is long c ? $"-C{c}" : "");

    /// <summary>是不是这次认领下发的取 / 放货指令（认领换版本后，旧指令的结果不再作数）</summary>
    public bool IsServiceOf(DeviceTaskKind kind, long claim) => Kind == kind && !NeverSent && RouteId == ServiceRouteId(RmsId, TaskId, claim);
}

