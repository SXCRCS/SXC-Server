using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
namespace Kean.Domain.Kernel.Models;

/// <summary>
/// shk：业务任务行（rms_tasks 的桥接所需投影，与旧表列一一对应）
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
    string? JobId);

