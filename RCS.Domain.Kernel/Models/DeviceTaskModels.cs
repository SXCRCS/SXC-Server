using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
namespace Kean.Domain.Kernel.Models;

/// <summary>yzc: 段许可更新：设备任务种类。</summary>
public enum DeviceTaskKind { Straight, Wait, InPlace }

/// <summary>yzc: 段许可更新：设备任务状态。</summary>
public enum DeviceTaskStatus { Sent, Completed, Cancelled, Accepted, Unknown }

/// <summary>yzc: 段许可更新：一条设备任务（与 dbo.device_task 一行一一对应）。</summary>
public sealed record DeviceTask(
    long TaskId, int RmsId, string RouteId, int Seq,
    DeviceTaskKind Kind, int FromStep, int ToStep,
    int FromCell, int ToCell, TravelAxis Axis,
    DeviceTaskStatus Status, DateTime CreatedUtc, DateTime? FinishedUtc = null,
    int? WireTaskNo = null, string? Payload = null)
{
    /// <summary>shk：是否活动任务（Sent / Accepted / Unknown）</summary>
    public bool IsActive => Status is DeviceTaskStatus.Sent or DeviceTaskStatus.Accepted or DeviceTaskStatus.Unknown;
}

