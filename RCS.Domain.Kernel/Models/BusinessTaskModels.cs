using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
namespace Kean.Domain.Kernel.Models;

/// <summary>
/// 业务任务行（rms_tasks 的桥接所需投影，与旧表列一一对应）
/// </summary>
public sealed record BusinessTask(
    long TaskNo,
    long RelativeTaskNo,
    int TaskKind,
    int Status,
    string StartCell,
    string EndCell,
    string? Barcode,
    int Level,
    DateTime? CreateTime,
    int RmsId,
    string? JobId,
    string? Remark = null)
{
    /// <summary>rms_tasks 主键，一直往上加，不会重复（任务号会循环使用）</summary>
    public long RowId { get; init; }

    /// <summary>备注里取消人的开头。取消人和 900 一起写进业务单，重启也不丢，收尾时照抄进历史</summary>
    public const string CancelNote = "取消人：";

    /// <summary>业务已要求结束：900 取消，901 人工完成；内核都是作废作业、归档删行</summary>
    public bool Ended => Status is 900 or 901;
}

/// <summary>WMS 已下发、四向车还没做完的控制单（含货还在输送线上、没变成四向车任务的）。格码不在库区的（站台）照样返回，由调用方按地图过滤</summary>
public sealed record OpenControl(long ControlId, string? Barcode, string? StartCell, string? EndCell);

