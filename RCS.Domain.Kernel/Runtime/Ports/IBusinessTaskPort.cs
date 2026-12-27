using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>业务桥接端口（协调 rms_tasks / 货位 / WMS 同步 / 前端广播）</summary>
public interface IBusinessTaskPort
{
    Task<IReadOnlyList<BusinessTask>> ScanAsync();
    Task<bool> BindJobAsync(long taskNo, string jobId);
    /// <summary>写进度和车号。返回库里现在是不是这个进度了；false = 业务行没了，或业务已取消、人工完成</summary>
    Task<bool> UpdateProgressAsync(long taskNo, int status, int rmsId);
    /// <summary>业务任务首次开始执行：写开始时间并回告 WMS VehicleExecute（仅首次生效，幂等）。没成功就抛错，由桥接隔几秒重试，不挡取货</summary>
    Task StartedAsync(BusinessTask task);
    Task PickedUpAsync(BusinessTask task);
    Task DroppedAsync(BusinessTask task);
    /// <summary>把任务做不下去的原因写给 WMS（IO_CONTROL.ERROR_TEXT），不改任务状态；空串 = 清掉</summary>
    Task FailedAsync(BusinessTask task, string reason);
    /// <summary>人工取 / 放货后回写货位有货状态并推前端（不关联业务任务，不回告 WMS，不改条码与占用标记）</summary>
    Task SetCellLoadedAsync(string cellCode, bool loaded);
    Task FinishAsync(BusinessTask task, int rmsId);
    /// <summary>取消任务：归档删行，结束指令组并通知 WMS 取消；cancelledBy = 取消人，空 = 不是人工在内核取消的</summary>
    Task CancelledAsync(BusinessTask task, string? cancelledBy = null);
    /// <summary>WMS 已下发、四向车还没做完的控制单</summary>
    Task<IReadOnlyList<OpenControl>> OpenControlsAsync() => Task.FromResult<IReadOnlyList<OpenControl>>([]);
    /// <summary>批量写任务备注（等待原因的代码和参数；"-" = 没有）</summary>
    Task UpdateRemarksAsync(IReadOnlyList<(long TaskNo, string Remark)> items) => Task.CompletedTask;
    /// <summary>改终点：rms_tasks、WMS 控制单、四向车设备指令一起改</summary>
    Task ChangeEndAsync(BusinessTask task, string endCell) => Task.CompletedTask;
}
