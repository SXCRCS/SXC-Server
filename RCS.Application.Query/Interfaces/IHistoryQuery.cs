#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces;

/// <summary>任务历史导出与充电统计（只读）。时间都是站点墙钟 yyyy-MM-ddTHH:mm:ss</summary>
public interface IHistoryQuery
{
    /// <summary>业务单据历史（IO_CONTROL_HIS），按结束日期</summary>
    Task<HistoryBatch<OrderHistory>> GetOrdersAsync(DateOnly from, DateOnly to, CancellationToken stop);
    /// <summary>车任务历史（rms_tasks_his），按完成日期</summary>
    Task<HistoryBatch<VehicleTaskHistory>> GetTasksAsync(DateOnly from, DateOnly to, CancellationToken stop);
    /// <summary>车任务的每一段（device_task），按下发日期</summary>
    Task<HistoryBatch<TaskSegment>> GetSegmentsAsync(string site, TimeZoneInfo zone, DateOnly from, DateOnly to, CancellationToken stop);
    /// <summary>充电次数、充到 100% 的次数与充电记录（vehicle_charge），按开始日期</summary>
    Task<ChargeStats> GetChargesAsync(string site, TimeZoneInfo zone, string period, DateOnly? date, DateTimeOffset now, CancellationToken stop);
}

public sealed record HistoryBatch<T>(bool Truncated, IReadOnlyList<T> Items);

public sealed class OrderHistory
{
    public int ControlId { get; set; }
    public string? ManageId { get; set; }
    public string? Barcode { get; set; }
    public int? Type { get; set; }
    public int? Status { get; set; }
    public string? StartCode { get; set; }
    public string? EndCode { get; set; }
    public string? BeginAt { get; set; }
    public string? EndAt { get; set; }
    public int? Seconds { get; set; }
    public string? Error { get; set; }
    public string? Remark { get; set; }
    public string? Device { get; set; }
    public string? Material { get; set; }
    public string? Batch { get; set; }
}

public sealed class VehicleTaskHistory
{
    public string? TaskNo { get; set; }
    public string? OrderId { get; set; }
    public int? RmsId { get; set; }
    public string? Barcode { get; set; }
    public string? StartCell { get; set; }
    public string? EndCell { get; set; }
    public int? Kind { get; set; }
    public string? CreatedAt { get; set; }
    public string? StartAt { get; set; }
    public string? EndAt { get; set; }
    public int? Seconds { get; set; }
    public string? JobId { get; set; }
    public int Segments { get; set; }
    public int MoveSeconds { get; set; }
}

public sealed class TaskSegment
{
    public string? TaskId { get; set; }
    public string? JobId { get; set; }
    public string? TaskNo { get; set; }
    public string? Barcode { get; set; }
    public int RmsId { get; set; }
    public int Seq { get; set; }
    public string? Kind { get; set; }
    public string? State { get; set; }
    public string? FromCell { get; set; }
    public string? ToCell { get; set; }
    public string? SentAt { get; set; }
    public string? StartAt { get; set; }
    public string? EndAt { get; set; }
    public int? Seconds { get; set; }
}

public sealed record ChargeStats(string Period, string SiteId, string SiteToday, string From, string Until,
    IReadOnlyList<VehicleCharge> Vehicles, IReadOnlyList<ChargeItem> Items, bool Truncated);

public sealed class VehicleCharge
{
    public int RmsId { get; set; }
    public int Charges { get; set; }
    public int FullCharges { get; set; }
    public int Minutes { get; set; }
    public string? LastChargeAt { get; set; }
    public string? LastFullAt { get; set; }
    public int? Battery { get; set; }
    public bool Charging { get; set; }
}

public sealed class ChargeItem
{
    public string? JobId { get; set; }
    public int RmsId { get; set; }
    public string? ChargerCode { get; set; }
    public string? StartAt { get; set; }
    public string? EndAt { get; set; }
    public int? StartSoc { get; set; }
    public int? EndSoc { get; set; }
    /// <summary>Finished 正常充完 / Interrupted 中途结束（被叫走、换桩、人工结束、取消、自己开走）/ Charging 还在充</summary>
    public string? Result { get; set; }
}
