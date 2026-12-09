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

/// <summary>设备任务行领域模型（映射 device_task）</summary>
public sealed class DeviceTaskRowModel
{
    public long TaskId { get; set; }
    public string SiteId { get; set; } = "";
    public int RmsId { get; set; }
    public string RouteId { get; set; } = "";
    public int Seq { get; set; }
    public string Kind { get; set; } = "";
    public int FromStep { get; set; }
    public int ToStep { get; set; }
    public int FromLayer { get; set; }
    public int FromCellIdx { get; set; }
    public int ToLayer { get; set; }
    public int ToCellIdx { get; set; }
    public byte Axis { get; set; }
    public string State { get; set; } = "";
    public bool Active { get; set; }
    public string WireCommandId { get; set; } = "";
    public string CommandPayloadJson { get; set; } = "";
    public byte[] PayloadHash { get; set; } = Array.Empty<byte>();
    public long AdapterGeneration { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
    public long Version { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
