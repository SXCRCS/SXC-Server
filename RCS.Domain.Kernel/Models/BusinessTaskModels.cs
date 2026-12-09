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

/// <summary>取/放货后返回给领域层的前端货位状态广播提示（事务提交后由领域层推送）</summary>
public sealed record CellBroadcastHint(bool ShouldBroadcast, string CellCode, int Loaded);
