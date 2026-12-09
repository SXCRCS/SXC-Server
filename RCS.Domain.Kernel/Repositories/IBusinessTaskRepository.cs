namespace Kean.Domain.Kernel.Repositories;

/// <summary>
/// shk：业务任务行（rms_tasks 的桥接所需投影，与旧表列一一对应）：TaskNo = Task_no（= T_DEVICE_TASK.TASK_NUMBER）；RelativeTaskNo = Relative_task_no（= IO_CONTROL id，自建任务 -1）；
/// shk：StartCell / EndCell = 格码"层-排-列"（= WCS_CELL.cell_code）；Status 取旧语义（0 待选车 / 1 去起点 / 2 取货 / 3 去终点 / 4 放货 / 600 改车 / 900 取消 / 999 完成）；
/// shk：作用逻辑：桥接只经本投影读写业务表，内核领域不引用 Domain.Device（反向会循环）【迁移方案§2.3.12 E-3】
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

/// <summary>
/// shk：业务桥接用的业务表仓储（rms_tasks / WCS_CELL / IO_CONTROL / T_DEVICE_TASK），实现在 Infrastructure.Repository（复用旧仓储与 IntermediateDbClient，不新写 WMS SQL）。
/// shk：作用逻辑：取代 Active 下被门控跳过的 AutoFinishRmsinstructions / AutoFinishRmsTask / RmsTaskSchedule 的业务回写部分；每个方法一个工作单元（失败整体回滚并抛出，桥接下一轮重试），
/// shk：所有写都按"条件更新 / 重复执行结果相同"设计，崩溃重放安全【迁移方案§2.3.12 E-3】
/// </summary>
public interface IBusinessTaskRepository
{
    /// <summary>shk：读出全部 rms_tasks 行（表里只有未完成任务，完成即物理删除；行数很少，整表读）</summary>
    Task<IReadOnlyList<BusinessTask>> ScanAsync();

    /// <summary>shk：入池回写作业号（条件：job_id 仍为空）；返回是否写入（false = 已被写过 / 行已不在）</summary>
    Task<bool> BindJobAsync(long taskNo, string jobId);

    /// <summary>shk：回写任务进度（status 与分配车 Rms_Id / Rms_no；status = 0 时清车号）；status 未变不写</summary>
    Task UpdateProgressAsync(long taskNo, int status, int rmsId);

    /// <summary>shk：取货完成的货位回写（起点 cell_status = 0；母轨 / 站台逻辑货位按旧规则恢复 is_delete）——同旧 AutoFinishRmsinstructions 取货分支</summary>
    Task PickedUpAsync(BusinessTask task);

    /// <summary>shk：放货完成回写（终点 cell_status = 1 + 条码；母轨 / 站台按旧规则置 is_delete；Relative_task_no &gt; 0 时通知 WMS VehicleComplete → IO_CONTROL = 12）；WMS 通知失败抛出</summary>
    Task DroppedAsync(BusinessTask task);

    /// <summary>shk：作业完成收尾（同旧 AutoFinishRmsTask：删 rms_instructions、删 rms_tasks 行（E-Q7 物理删除）；Relative_task_no != -1 时 T_DEVICE_TASK 本条 Completed、路由负载 -1、下一条 Ready，并 UpdateVehicle）</summary>
    Task FinishAsync(BusinessTask task, int rmsId);

    /// <summary>shk：业务取消收尾（同旧 RmsTaskSchedule.DealTaskWithStatus_Cancel：删 rms_instructions、删 rms_tasks 行；不回写 T_DEVICE_TASK / IO_CONTROL，旧行为一致）</summary>
    Task CancelledAsync(BusinessTask task);
}
