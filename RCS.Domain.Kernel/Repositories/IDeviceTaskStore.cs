// shk：迁自 kernel-demo Scheduling.Adapters/DeviceTasks.cs（第 5-52 行）（693e0a4），命名空间改为 Kean.Domain.Kernel.Repositories，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Repositories;

// yzc: 段许可更新：设备任务（适配层）。车只能走直线、必须在拐点 B 停稳，硬件一次只收一条任务、上一条完成才收下一条。
// yzc: 段许可更新：内核许可是"步号区间"（可跨过拐点到 C），适配层下发给车前按拐点切成直线任务：A→B、B→C（以 B 处 Turn90 开头）。
// yzc: 段许可更新：任务一旦下发就不能延长（硬件约束），所以每条任务末端车都会停；许可提前到手只省掉"停稳后再问一次"的来回。
// yzc: 段许可更新：落库约定（先库后发）：任务先 SaveAsync(Sent) 成功，再下发给车；完成 / 作废时更新状态。
// yzc: 段许可更新：正式库表（SQL Server，与内核库同一套约定：UTC、NVARCHAR、枚举存字符串）：
// yzc:   CREATE TABLE dbo.device_task (
// yzc:       task_id      BIGINT        NOT NULL PRIMARY KEY,
// yzc:       rms_id       INT           NOT NULL,
// yzc:       route_id     NVARCHAR(64)  NOT NULL,
// yzc:       seq          INT           NOT NULL,          -- 本路线内第几条任务（从 1 起）
// yzc:       kind         NVARCHAR(12)  NOT NULL,          -- Straight / Wait / InPlace
// yzc:       from_step    INT           NOT NULL,          -- 起点步号（车当前停的步）
// yzc:       to_step      INT           NOT NULL,          -- 终点步号（含），车在这里停稳
// yzc:       from_cell    INT           NOT NULL,
// yzc:       to_cell      INT           NOT NULL,
// yzc:       axis         NVARCHAR(8)   NOT NULL,          -- 这条直线的行驶轴 Main / Cross
// yzc:       status       NVARCHAR(12)  NOT NULL,          -- Sent / Completed / Cancelled
// yzc:       created_utc  DATETIME2(3)  NOT NULL,
// yzc:       finished_utc DATETIME2(3)  NULL,
// yzc:       CONSTRAINT UQ_device_task_route_seq UNIQUE (route_id, seq));
// yzc:   CREATE INDEX IX_device_task_active ON dbo.device_task (rms_id, status) WHERE status = N'Sent';

/// <summary>yzc: 段许可更新：设备任务种类。Straight = 一条直线（可由 Turn90 / Turn180 开头，即在起点换向后直行）；
/// yzc: Wait = 规划安排的原地等待（适配层本地计时，不发给车）；InPlace = 取放货 / 换层等原地动作（单步）</summary>
public enum DeviceTaskKind { Straight, Wait, InPlace }

/// <summary>yzc: 段许可更新：设备任务状态。Sent = 已落库并下发；Completed = 车到达终点步停稳；Cancelled = 路线被替换 / 取消 / 人工接管作废</summary>
// shk：线 D 末尾追加 Accepted（车回执"收到 / 重复"，停止重发计时）与 Unknown（重发用尽仍无回执，结果不明，不自动换号再发）；
// shk：活动 = Sent / Accepted / Unknown（同车最多一条，库里筛选唯一索引兜底）。只加枚举值，原值序号不变【迁移方案§2.3.11 D-3】
public enum DeviceTaskStatus { Sent, Completed, Cancelled, Accepted, Unknown }

/// <summary>yzc: 段许可更新：一条设备任务（与 dbo.device_task 一行一一对应）。步号都是内核路线的绝对步号，便于与许可水位对账</summary>
// shk：线 D 追加 WireTaskNo = 协议任务号（Galaxis 1～255 循环，同号重发幂等）、Payload = 下发的整帧（十六进制），都可空：Wait 不发车、旧调用不受影响；
// shk：二者随 command_payload_json 落库（payload_hash 为帧的 SHA-256），重启对账按 WireTaskNo 认车上回报【迁移方案§2.3.11 D-3 / 第五节】
public sealed record DeviceTask(
    long TaskId, int RmsId, string RouteId, int Seq,
    DeviceTaskKind Kind, int FromStep, int ToStep,
    int FromCell, int ToCell, TravelAxis Axis,
    DeviceTaskStatus Status, DateTime CreatedUtc, DateTime? FinishedUtc = null,
    int? WireTaskNo = null, string? Payload = null) {
    /// <summary>shk：是否活动任务（Sent / Accepted / Unknown）；作用逻辑：活动任务占着"同车一条"的名额，重启后要对账【迁移方案§2.3.11 D-3】</summary>
    public bool IsActive => Status is DeviceTaskStatus.Sent or DeviceTaskStatus.Accepted or DeviceTaskStatus.Unknown;
}

/// <summary>yzc: 段许可更新：设备任务存储。demo 用内存实现；正式版换 SQL Server 实现（表结构见文件头）</summary>
public interface IDeviceTaskStore {
    /// <summary>yzc: 段许可更新：按 TaskId 插入或更新（单行写，天然原子）</summary>
    Task SaveAsync(DeviceTask task);
    /// <summary>yzc: 段许可更新：某车所有任务（按 TaskId 升序），对账 / 界面 / 测试用</summary>
    Task<IReadOnlyList<DeviceTask>> LoadByVehicleAsync(int rmsId);
    /// <summary>yzc: 段许可更新：所有未结束（Sent）的任务，适配层重启后据此恢复</summary>
    Task<IReadOnlyList<DeviceTask>> LoadActiveAsync();
    /// <summary>yzc: 段许可更新：清空（仿真 Reset 用）</summary>
    Task ClearAsync();
}

