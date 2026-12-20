#nullable disable
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
using System;
using System.Collections.Generic;

namespace Kean.Domain.Kernel.Models
{
    // ===== 设备任务台账（IDeviceTaskRepository） =====

    /// <summary>
    /// 调度内核设备任务（同车最多一条 active）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// 对应表 device_task，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class DeviceTaskModel
    {
        /// <summary>
        /// 任务号
        /// </summary>
        public long task_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int rms_id { get; set; }

        /// <summary>
        /// 路线号
        /// </summary>
        public string route_id { get; set; }

        /// <summary>
        /// 本路线内第几条任务
        /// </summary>
        public int seq { get; set; }

        /// <summary>
        /// Straight/Wait/InPlace/PickUp/DropOff
        /// </summary>
        public string kind { get; set; }

        /// <summary>
        /// 起点步号
        /// </summary>
        public int from_step { get; set; }

        /// <summary>
        /// 终点步号（含）
        /// </summary>
        public int to_step { get; set; }

        /// <summary>
        /// 起点层
        /// </summary>
        public int from_layer { get; set; }

        /// <summary>
        /// 起点格
        /// </summary>
        public int from_cell_idx { get; set; }

        /// <summary>
        /// 终点层
        /// </summary>
        public int to_layer { get; set; }

        /// <summary>
        /// 终点格
        /// </summary>
        public int to_cell_idx { get; set; }

        /// <summary>
        /// 行驶轴
        /// </summary>
        public byte axis { get; set; }

        /// <summary>
        /// Sent/Completed/Cancelled
        /// </summary>
        public string state { get; set; }

        /// <summary>
        /// 未结束
        /// </summary>
        public bool active { get; set; }

        /// <summary>
        /// 下发命令幂等号
        /// </summary>
        public string wire_command_id { get; set; }

        /// <summary>
        /// 规范化命令 JSON
        /// </summary>
        public string command_payload_json { get; set; }

        /// <summary>
        /// 命令哈希
        /// </summary>
        public byte[] payload_hash { get; set; }

        /// <summary>
        /// 适配器代次
        /// </summary>
        public long adapter_generation { get; set; }

        /// <summary>
        /// 创建时间（UTC）
        /// </summary>
        public DateTime created_at_utc { get; set; }

        /// <summary>
        /// 所属作业
        /// </summary>
        public string? job_id { get; set; }

        /// <summary>
        /// 车确认接收、开始执行的时间（UTC）
        /// </summary>
        public DateTime? started_at_utc { get; set; }

        /// <summary>
        /// 结束时间（UTC）
        /// </summary>
        public DateTime? finished_at_utc { get; set; }

        /// <summary>
        /// 并发版本
        /// </summary>
        public long version { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }
    }

    // ===== 作业与出箱（IKernelJobRepository） =====

    /// <summary>
    /// 调度内核作业库真源（一个作业一行）
    /// shk：调度内核线 E 实体（类名 = 表名，与现有实体同风格；列按 Version_003 脚本）【迁移方案§2.3.12 E-2】
    /// 对应表 kernel_job，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class KernelJobModel
    {
        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 作业号
        /// </summary>
        public string job_id { get; set; }

        /// <summary>
        /// 作业种类
        /// </summary>
        public string kind { get; set; }

        /// <summary>
        /// 作业状态
        /// </summary>
        public string status { get; set; }

        /// <summary>
        /// 活动认领
        /// </summary>
        public bool active { get; set; }

        /// <summary>
        /// 优先级
        /// </summary>
        public int priority { get; set; }

        /// <summary>
        /// 下单时间（UTC）
        /// </summary>
        public DateTime order_time_utc { get; set; }

        /// <summary>
        /// 取货层
        /// </summary>
        public int pickup_layer { get; set; }

        /// <summary>
        /// 取货格（本层格号）
        /// </summary>
        public int pickup_cell_idx { get; set; }

        /// <summary>
        /// 取货允许轴
        /// </summary>
        public string pickup_axes { get; set; }

        /// <summary>
        /// 放货层
        /// </summary>
        public int dropoff_layer { get; set; }

        /// <summary>
        /// 放货格（本层格号）
        /// </summary>
        public int dropoff_cell_idx { get; set; }

        /// <summary>
        /// 放货允许轴
        /// </summary>
        public string dropoff_axes { get; set; }

        /// <summary>
        /// 车型要求 JSON
        /// </summary>
        public string requirement_json { get; set; }

        /// <summary>
        /// 服务点
        /// </summary>
        public string service_point_key { get; set; }

        /// <summary>
        /// 口
        /// </summary>
        public string port_key { get; set; }

        /// <summary>
        /// 巷道 JSON
        /// </summary>
        public string lane_json { get; set; }

        /// <summary>
        /// 充电位
        /// </summary>
        public string charger_code { get; set; }

        /// <summary>
        /// 可安全中止
        /// </summary>
        public bool abortable { get; set; }

        /// <summary>
        /// 业务前置条件满足
        /// </summary>
        public bool preconditions_met { get; set; }

        /// <summary>
        /// 业务期限（UTC）
        /// </summary>
        public DateTime? deadline_utc { get; set; }

        /// <summary>
        /// 作业版本
        /// </summary>
        public long job_version { get; set; }

        /// <summary>
        /// 认领版本
        /// </summary>
        public long claim_version { get; set; }

        /// <summary>
        /// 当前段
        /// </summary>
        public int segment { get; set; }

        /// <summary>
        /// 认领车号
        /// </summary>
        public int? claimed_by { get; set; }

        /// <summary>
        /// 当前段请求号
        /// </summary>
        public string request_id { get; set; }

        /// <summary>
        /// 进入当前状态时刻（UTC）
        /// </summary>
        public DateTime? status_since_utc { get; set; }

        /// <summary>
        /// 排队起始（UTC）
        /// </summary>
        public DateTime? queued_since_utc { get; set; }

        /// <summary>
        /// 结果未知起始（UTC）
        /// </summary>
        public DateTime? unknown_since_utc { get; set; }

        /// <summary>
        /// 请求丢失起始（UTC）
        /// </summary>
        public DateTime? lost_since_utc { get; set; }

        /// <summary>
        /// 创建时间（UTC）
        /// </summary>
        public DateTime created_at_utc { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }
    }

    /// <summary>
    /// 业务事件出箱
    /// shk：调度内核线 E 实体（类名 = 表名，与现有实体同风格；列按 Version_003 脚本）【迁移方案§2.3.12 E-2】
    /// 对应表 outbox_msg，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class OutboxMsgModel
    {
        /// <summary>
        /// 出箱号
        /// </summary>
        public Guid outbox_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 聚合类型
        /// </summary>
        public string aggregate_type { get; set; }

        /// <summary>
        /// 聚合号
        /// </summary>
        public string aggregate_id { get; set; }

        /// <summary>
        /// 事件类型
        /// </summary>
        public string event_type { get; set; }

        /// <summary>
        /// 事件内容 JSON
        /// </summary>
        public string payload_json { get; set; }

        /// <summary>
        /// 出箱顺序号
        /// </summary>
        public long seq { get; set; }

        /// <summary>
        /// 创建时间（UTC）
        /// </summary>
        public DateTime created_at_utc { get; set; }

        /// <summary>
        /// 已消费时刻（UTC）
        /// </summary>
        public DateTime? published_at_utc { get; set; }

        /// <summary>
        /// 下次重试（UTC）
        /// </summary>
        public DateTime? next_retry_utc { get; set; }

        /// <summary>
        /// 重试次数
        /// </summary>
        public int retry_count { get; set; }

        /// <summary>
        /// 版本
        /// </summary>
        public long version { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }
    }

    // ===== 审计与告警（IKernelAuditRepository） =====

    /// <summary>
    /// 调度内核审计（只追加）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// 对应表 kernel_audit，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class KernelAuditModel
    {
        /// <summary>
        /// 主键
        /// </summary>
        public Guid audit_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 操作号
        /// </summary>
        public Guid operation_id { get; set; }

        /// <summary>
        /// 人工操作号
        /// </summary>
        public long? user_op_id { get; set; }

        /// <summary>
        /// 操作者
        /// </summary>
        public string actor { get; set; }

        /// <summary>
        /// 审计种类
        /// </summary>
        public string kind { get; set; }

        /// <summary>
        /// 变化前 JSON
        /// </summary>
        public string before_json { get; set; }

        /// <summary>
        /// 变化后 JSON
        /// </summary>
        public string after_json { get; set; }

        /// <summary>
        /// 时间（UTC）
        /// </summary>
        public DateTime at_utc { get; set; }
    }

    /// <summary>
    /// 调度内核告警
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// 对应表 vehicle_alarm，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class VehicleAlarmModel
    {
        /// <summary>
        /// 主键
        /// </summary>
        public Guid alarm_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int? rms_id { get; set; }

        /// <summary>
        /// 级别
        /// </summary>
        public string level { get; set; }

        /// <summary>
        /// 类别
        /// </summary>
        public string kind { get; set; }

        /// <summary>
        /// 说明
        /// </summary>
        public string message { get; set; }

        /// <summary>
        /// 稳定告警标识（前端多语言键）
        /// </summary>
        public string code { get; set; }

        /// <summary>
        /// 结构化参数（JSON）
        /// </summary>
        public string params_json { get; set; }

        /// <summary>
        /// 层
        /// </summary>
        public int? layer { get; set; }

        /// <summary>
        /// 格
        /// </summary>
        public int? cell_idx { get; set; }

        /// <summary>
        /// 报警时所在格码
        /// </summary>
        public string? cell_code { get; set; }

        /// <summary>
        /// 报警时车体朝向所在轴（Main / Cross）
        /// </summary>
        public string? axis { get; set; }

        /// <summary>
        /// 报警时正在执行的车任务号（rms_tasks.Task_no）
        /// </summary>
        public long? task_no { get; set; }

        /// <summary>
        /// 该任务的托盘条码
        /// </summary>
        public string? barcode { get; set; }

        /// <summary>
        /// 路线号
        /// </summary>
        public string route_id { get; set; }

        /// <summary>
        /// 时间（UTC）
        /// </summary>
        public DateTime at_utc { get; set; }

        /// <summary>
        /// 确认人
        /// </summary>
        public string ack_by { get; set; }

        /// <summary>
        /// 确认时间（UTC）
        /// </summary>
        public DateTime? ack_at_utc { get; set; }

        /// <summary>
        /// 清除时间（UTC）
        /// </summary>
        public DateTime? cleared_at_utc { get; set; }

        /// <summary>
        /// 并发版本
        /// </summary>
        public long version { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }
    }

    /// <summary>
    /// 系统日志（对应表 T_SYS_LOG，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射）
    /// </summary>
    public class SysLogModel
    {
        /// <summary>
        /// 自增主键
        /// </summary>
        public int LOG_ID { get; set; }

        /// <summary>
        /// 时间
        /// </summary>
        public DateTime LOG_TIME { get; set; }

        /// <summary>
        /// 消息
        /// </summary>
        public string LOG_MSG { get; set; }

        /// <summary>
        /// 用户
        /// </summary>
        public int? LOG_USER { get; set; }

        /// <summary>
        /// 地址
        /// </summary>
        public string LOG_IP { get; set; }

        /// <summary>
        /// 请求
        /// </summary>
        public string LOG_REQ { get; set; }

        /// <summary>
        /// 数据
        /// </summary>
        public string LOG_DATA { get; set; }

        /// <summary>
        /// 创建时间
        /// </summary>
        public DateTime CREATE_TIME { get; set; }

        /// <summary>
        /// 更新时间
        /// </summary>
        public DateTime UPDATE_TIME { get; set; }
    }

    // ===== 投影（IKernelProjectionRepository） =====

    /// <summary>
    /// 车辆占用投影
    /// shk：调度内核线 E 实体（类名 = 表名，与现有实体同风格；列按 Version_003 脚本）【迁移方案§2.3.12 E-2】
    /// 对应表 vehicle_occupancy，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class VehicleOccupancyModel
    {
        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 地图版本
        /// </summary>
        public long build_id { get; set; }

        /// <summary>
        /// 层
        /// </summary>
        public int layer { get; set; }

        /// <summary>
        /// 本层格号
        /// </summary>
        public int cell_idx { get; set; }

        /// <summary>
        /// 占用车号
        /// </summary>
        public int owner_rms { get; set; }

        /// <summary>
        /// 来源
        /// </summary>
        public string source { get; set; }

        /// <summary>
        /// 来源引用
        /// </summary>
        public string source_ref { get; set; }

        /// <summary>
        /// 来源版本
        /// </summary>
        public long source_version { get; set; }

        /// <summary>
        /// 投影时刻（UTC）
        /// </summary>
        public DateTime projected_at_utc { get; set; }
    }

    // ===== 内核运行态（IKernelRuntimeRepository） =====

    /// <summary>
    /// 调度内核场地运行态（每场地一行，写权令牌）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// 对应表 site_runtime，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class SiteRuntimeModel
    {
        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 当前写权实例
        /// </summary>
        public string writer_instance_id { get; set; }

        /// <summary>
        /// 写权令牌（取写权原子加一，内核写事务都校验）
        /// </summary>
        public long fencing_token { get; set; }

        /// <summary>
        /// 写权心跳（UTC）
        /// </summary>
        public DateTime writer_heartbeat_utc { get; set; }

        /// <summary>
        /// 人工暂停
        /// </summary>
        public bool paused { get; set; }

        /// <summary>
        /// 暂停原因
        /// </summary>
        public string pause_reason { get; set; }

        /// <summary>
        /// 暂停操作号
        /// </summary>
        public Guid? pause_op_id { get; set; }

        /// <summary>
        /// 运行态 Recovering/Running/Paused
        /// </summary>
        public string run_state { get; set; }

        /// <summary>
        /// 当前地图版本
        /// </summary>
        public long build_id { get; set; }

        /// <summary>
        /// 当前配置版本
        /// </summary>
        public long config_version { get; set; }

        /// <summary>
        /// 当前启动纪元
        /// </summary>
        public long active_epoch_id { get; set; }

        /// <summary>
        /// 并发版本
        /// </summary>
        public long version { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }
    }

    /// <summary>
    /// 调度内核启动审计（只追加）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// 对应表 tick_epoch，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class TickEpochModel
    {
        /// <summary>
        /// 自增主键
        /// </summary>
        public long epoch_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 写权实例
        /// </summary>
        public string writer_instance_id { get; set; }

        /// <summary>
        /// 本次启动取得的写权令牌
        /// </summary>
        public long fencing_token { get; set; }

        /// <summary>
        /// 启动时间（UTC）
        /// </summary>
        public DateTime startup_utc { get; set; }

        /// <summary>
        /// 结束时间（UTC）
        /// </summary>
        public DateTime? ended_at_utc { get; set; }

        /// <summary>
        /// 拍长（毫秒）
        /// </summary>
        public decimal tick_ms { get; set; }

        /// <summary>
        /// 地图版本
        /// </summary>
        public long build_id { get; set; }

        /// <summary>
        /// 配置版本
        /// </summary>
        public long config_version { get; set; }

        /// <summary>
        /// 说明
        /// </summary>
        public string note { get; set; }
    }

    /// <summary>
    /// 调度内核单车整行快照（单一版本，v0.5）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// 对应表 vehicle_runtime，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class VehicleRuntimeModel
    {
        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int rms_id { get; set; }

        /// <summary>
        /// 车型
        /// </summary>
        public string model_id { get; set; }

        /// <summary>
        /// 车型安全几何解释版本
        /// </summary>
        public long model_version { get; set; }

        /// <summary>
        /// 耗时倍率
        /// </summary>
        public double timing_multiplier { get; set; }

        /// <summary>
        /// 对外状态投影
        /// </summary>
        public string vehicle_state { get; set; }

        /// <summary>
        /// 冻结前对外状态（只供展示）
        /// </summary>
        public string state_before_freeze { get; set; }

        /// <summary>
        /// 生命周期真值（NULL=无状态写组）
        /// </summary>
        public string vehicle_life { get; set; }

        /// <summary>
        /// 生命周期进入原因
        /// </summary>
        public string state_cause { get; set; }

        /// <summary>
        /// 生命周期进入时刻（UTC）
        /// </summary>
        public DateTime? state_since_utc { get; set; }

        /// <summary>
        /// 生命周期说明
        /// </summary>
        public string state_detail { get; set; }

        /// <summary>
        /// 人工迁移操作人
        /// </summary>
        public string state_operator { get; set; }

        /// <summary>
        /// 在线性最近变化时刻（UTC）
        /// </summary>
        public DateTime? online_since_utc { get; set; }

        /// <summary>
        /// 在线
        /// </summary>
        public bool online { get; set; }

        /// <summary>
        /// 顶升高度 0=Low/1=Mid/2=High
        /// </summary>
        public byte height_state { get; set; }

        /// <summary>
        /// 载货 0=Empty/1=Loaded
        /// </summary>
        public byte load_state { get; set; }

        /// <summary>
        /// 最后确认位姿：层
        /// </summary>
        public int last_layer { get; set; }

        /// <summary>
        /// 最后确认位姿：格
        /// </summary>
        public int last_cell_idx { get; set; }

        /// <summary>
        /// 最后确认位姿：轴
        /// </summary>
        public byte last_axis { get; set; }

        /// <summary>
        /// 最后确认时刻（UTC）
        /// </summary>
        public DateTime last_confirmed_at_utc { get; set; }

        /// <summary>
        /// 当前路线
        /// </summary>
        public string current_route_id { get; set; }

        /// <summary>
        /// 已确认步所属路线
        /// </summary>
        public string confirmed_route_id { get; set; }

        /// <summary>
        /// 已许可步所属路线
        /// </summary>
        public string granted_route_id { get; set; }

        /// <summary>
        /// 已确认步（无路线 -1）
        /// </summary>
        public int confirmed_step { get; set; }

        /// <summary>
        /// 已许可步（无路线 -1）
        /// </summary>
        public int granted_step { get; set; }

        /// <summary>
        /// 当前路线状态（无路线时为最近一条路线的终态）
        /// </summary>
        public string route_status { get; set; }

        /// <summary>
        /// 路线状态记录所属路线
        /// </summary>
        public string route_state_route_id { get; set; }

        /// <summary>
        /// 路线状态进入原因
        /// </summary>
        public string route_state_cause { get; set; }

        /// <summary>
        /// 收尾意图
        /// </summary>
        public string route_state_intent { get; set; }

        /// <summary>
        /// 已请求取消的方式
        /// </summary>
        public string route_cancel_mode { get; set; }

        /// <summary>
        /// 路线状态进入时刻（UTC）
        /// </summary>
        public DateTime? route_state_since_utc { get; set; }

        /// <summary>
        /// 路线状态说明
        /// </summary>
        public string route_state_detail { get; set; }

        /// <summary>
        /// 收尾中（冗余投影）
        /// </summary>
        public bool draining { get; set; }

        /// <summary>
        /// 已请求取消（冗余投影）
        /// </summary>
        public bool cancel_requested { get; set; }

        /// <summary>
        /// Completed 已先到、等终点确认
        /// </summary>
        public bool completion_seen { get; set; }

        /// <summary>
        /// 待发命令状态 None/Prepared/Sent/Accepted/Unknown
        /// </summary>
        public string dispatch_state { get; set; }

        /// <summary>
        /// 车辆级路线提交版本
        /// </summary>
        public long commit_version { get; set; }

        /// <summary>
        /// 待发命令幂等号
        /// </summary>
        public string dispatch_command_id { get; set; }

        /// <summary>
        /// 待发命令所属路线
        /// </summary>
        public string dispatch_route_id { get; set; }

        /// <summary>
        /// 待发命令提交版本
        /// </summary>
        public long? dispatch_commit_version { get; set; }

        /// <summary>
        /// 残余旧路线
        /// </summary>
        public string residual_route_id { get; set; }

        /// <summary>
        /// 残余已确认步
        /// </summary>
        public int? residual_confirmed { get; set; }

        /// <summary>
        /// 残余已许可步
        /// </summary>
        public int? residual_granted { get; set; }

        /// <summary>
        /// 车尾格 JSON
        /// </summary>
        public string tail_cells_json { get; set; }

        /// <summary>
        /// 附加冻结格 JSON
        /// </summary>
        public string extra_cells_json { get; set; }

        /// <summary>
        /// 当前活跃作业优先级
        /// </summary>
        public int priority { get; set; }

        /// <summary>
        /// 当前活跃作业定序时间（UTC）
        /// </summary>
        public DateTime? order_time_utc { get; set; }

        /// <summary>
        /// 当前活跃作业号
        /// </summary>
        public string job_id { get; set; }

        /// <summary>
        /// 当前路线请求号
        /// </summary>
        public string active_request_id { get; set; }

        /// <summary>
        /// 当前路线认领版本
        /// </summary>
        public long? claim_version { get; set; }

        /// <summary>
        /// 请求进展记账：请求号
        /// </summary>
        public string req_request_id { get; set; }

        /// <summary>
        /// 请求进展记账：原目标所在层（shk：v0.5 补列，Version_002；多层下目标格存本层格号）【迁移方案§2.3.10】
        /// </summary>
        public int? req_goal_layer { get; set; }

        /// <summary>
        /// 请求进展记账：原目标格
        /// </summary>
        public int? req_goal_cell_idx { get; set; }

        /// <summary>
        /// 请求进展记账：最好距离
        /// </summary>
        public int? req_best_distance { get; set; }

        /// <summary>
        /// 请求进展记账：无进展恢复次数
        /// </summary>
        public int? req_no_progress { get; set; }

        /// <summary>
        /// 请求进展记账：进入自动恢复时刻（UTC）
        /// </summary>
        public DateTime? req_recovery_since_utc { get; set; }

        /// <summary>
        /// 请求进展记账：已停止自动恢复
        /// </summary>
        public bool? req_exhausted { get; set; }

        /// <summary>
        /// 请求墓碑：最近已结束请求
        /// </summary>
        public string last_ended_request_id { get; set; }

        /// <summary>
        /// 请求墓碑：结局
        /// </summary>
        public string last_ended_outcome { get; set; }

        /// <summary>
        /// 请求墓碑：最近已完成请求
        /// </summary>
        public string last_completed_request_id { get; set; }

        /// <summary>
        /// 位置排序基准：会话号
        /// </summary>
        public string device_session_id { get; set; }

        /// <summary>
        /// 位置排序基准：序号
        /// </summary>
        public long? last_seq { get; set; }

        /// <summary>
        /// 位置排序基准：设备时间（UTC）
        /// </summary>
        public DateTime? last_device_utc { get; set; }

        /// <summary>
        /// 规划依据代次
        /// </summary>
        public long generation { get; set; }

        /// <summary>
        /// 整行快照版本
        /// </summary>
        public long version { get; set; }

        /// <summary>
        /// 最近安全写操作号（全零=尚无）
        /// </summary>
        public Guid last_operation_id { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }
    }

    /// <summary>
    /// 调度内核路线（不可变执行产物，不存拍窗）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// 对应表 route，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class RouteModel
    {
        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 路线号
        /// </summary>
        public string route_id { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int rms_id { get; set; }

        /// <summary>
        /// 地图版本
        /// </summary>
        public long build_id { get; set; }

        /// <summary>
        /// 配置版本
        /// </summary>
        public long config_version { get; set; }

        /// <summary>
        /// 车型
        /// </summary>
        public string model_id { get; set; }

        /// <summary>
        /// 车型版本
        /// </summary>
        public long model_version { get; set; }

        /// <summary>
        /// 请求号
        /// </summary>
        public string request_id { get; set; }

        /// <summary>
        /// 作业号
        /// </summary>
        public string job_id { get; set; }

        /// <summary>
        /// 认领版本
        /// </summary>
        public long? claim_version { get; set; }

        /// <summary>
        /// 作业定序键版本（NULL=无作业上下文）
        /// </summary>
        public long? job_key_version { get; set; }

        /// <summary>
        /// 用途
        /// </summary>
        public string purpose { get; set; }

        /// <summary>
        /// 可中止授权
        /// </summary>
        public bool abortable { get; set; }

        /// <summary>
        /// 优先级
        /// </summary>
        public int priority { get; set; }

        /// <summary>
        /// 定序时间（UTC）
        /// </summary>
        public DateTime order_time_utc { get; set; }

        /// <summary>
        /// 首次提交（UTC）
        /// </summary>
        public DateTime first_submitted_at_utc { get; set; }

        /// <summary>
        /// 末步下标
        /// </summary>
        public int last_step { get; set; }

        /// <summary>
        /// 计划总时长（秒）
        /// </summary>
        public double total_duration_seconds { get; set; }

        /// <summary>
        /// 搜索代价
        /// </summary>
        public double total_cost { get; set; }

        /// <summary>
        /// 原作业目标：层
        /// </summary>
        public int original_goal_layer { get; set; }

        /// <summary>
        /// 原作业目标：格
        /// </summary>
        public int original_goal_cell_idx { get; set; }

        /// <summary>
        /// 所在写组提交版本
        /// </summary>
        public long commit_version { get; set; }

        /// <summary>
        /// 临时退让续程链号
        /// </summary>
        public string continuation_id { get; set; }

        /// <summary>
        /// 步序内容 SHA-256
        /// </summary>
        public byte[] payload_hash { get; set; }

        /// <summary>
        /// 创建时间（UTC）
        /// </summary>
        public DateTime created_at_utc { get; set; }
    }

    /// <summary>
    /// 调度内核路线逐步内容
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// 对应表 route_step，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class RouteStepModel
    {
        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 路线号
        /// </summary>
        public string route_id { get; set; }

        /// <summary>
        /// 步号（下标）
        /// </summary>
        public int step { get; set; }

        /// <summary>
        /// 层
        /// </summary>
        public int layer { get; set; }

        /// <summary>
        /// 格
        /// </summary>
        public int cell_idx { get; set; }

        /// <summary>
        /// 轴
        /// </summary>
        public byte axis { get; set; }

        /// <summary>
        /// 动作（第 0 步为空）
        /// </summary>
        public byte? move_kind { get; set; }

        /// <summary>
        /// 动作起始轴
        /// </summary>
        public byte? from_axis { get; set; }

        /// <summary>
        /// 动作结束轴
        /// </summary>
        public byte? to_axis { get; set; }

        /// <summary>
        /// 动作起始高度
        /// </summary>
        public byte? from_height { get; set; }

        /// <summary>
        /// 动作结束高度
        /// </summary>
        public byte? to_height { get; set; }

        /// <summary>
        /// 动作起始载货
        /// </summary>
        public byte? from_load { get; set; }

        /// <summary>
        /// 动作结束载货
        /// </summary>
        public byte? to_load { get; set; }

        /// <summary>
        /// 动作结束停稳
        /// </summary>
        public bool stop_at_end { get; set; }

        /// <summary>
        /// 合法停点
        /// </summary>
        public bool legal_stop { get; set; }

        /// <summary>
        /// 本步动作占格 JSON
        /// </summary>
        public string footprint_json { get; set; }

        /// <summary>
        /// 本步资源需求 JSON
        /// </summary>
        public string resource_needs_json { get; set; }

        /// <summary>
        /// 动作固定耗时（秒，换层用；shk：v0.5 补列，Version_002）【迁移方案§2.3.10】
        /// </summary>
        public double? fixed_sec { get; set; }
    }

    /// <summary>
    /// 调度内核排队与续程意图（每车每种类一个 Active 槽）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// 对应表 vehicle_intent，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class VehicleIntentModel
    {
        /// <summary>
        /// 主键
        /// </summary>
        public Guid intent_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int rms_id { get; set; }

        /// <summary>
        /// Pending/Continuation
        /// </summary>
        public string intent_kind { get; set; }

        /// <summary>
        /// Active/Consumed/Cancelled
        /// </summary>
        public string state { get; set; }

        /// <summary>
        /// 目标层
        /// </summary>
        public int goal_layer { get; set; }

        /// <summary>
        /// 目标格
        /// </summary>
        public int goal_cell_idx { get; set; }

        /// <summary>
        /// 目标姿态
        /// </summary>
        public byte? goal_axis { get; set; }

        /// <summary>
        /// 优先级
        /// </summary>
        public int priority { get; set; }

        /// <summary>
        /// 定序时间（UTC）
        /// </summary>
        public DateTime order_time_utc { get; set; }

        /// <summary>
        /// 作业号
        /// </summary>
        public string job_id { get; set; }

        /// <summary>
        /// 请求号
        /// </summary>
        public string request_id { get; set; }

        /// <summary>
        /// 认领版本
        /// </summary>
        public long? claim_version { get; set; }

        /// <summary>
        /// 定序键版本
        /// </summary>
        public long job_key_version { get; set; }

        /// <summary>
        /// 临时退让路线
        /// </summary>
        public string temp_route_id { get; set; }

        /// <summary>
        /// 排队上次失败原因
        /// </summary>
        public string reason { get; set; }

        /// <summary>
        /// 排队重试成功后提交的路线用途
        /// </summary>
        public string purpose { get; set; }

        /// <summary>
        /// 定时重试次数
        /// </summary>
        public int timer_retries { get; set; }

        /// <summary>
        /// 已置待人工
        /// </summary>
        public bool manual_required { get; set; }

        /// <summary>
        /// 续程链号
        /// </summary>
        public string continuation_id { get; set; }

        /// <summary>
        /// 首次具备续程资格时刻（UTC）
        /// </summary>
        public DateTime? eligible_since_utc { get; set; }

        /// <summary>
        /// 排队请求被接受时刻（UTC）
        /// </summary>
        public DateTime? accepted_at_utc { get; set; }

        /// <summary>
        /// 提交时间（UTC）
        /// </summary>
        public DateTime submitted_at_utc { get; set; }

        /// <summary>
        /// 续程临时退让全程期限（UTC）
        /// </summary>
        public DateTime? queue_deadline_utc { get; set; }

        /// <summary>
        /// 并发版本
        /// </summary>
        public long version { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }
    }

    /// <summary>
    /// 调度内核安全写操作回执
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// 对应表 kernel_operation，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class KernelOperationModel
    {
        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 操作号
        /// </summary>
        public Guid operation_id { get; set; }

        /// <summary>
        /// 操作种类
        /// </summary>
        public string operation_kind { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int? rms_id { get; set; }

        /// <summary>
        /// 请求号
        /// </summary>
        public string request_id { get; set; }

        /// <summary>
        /// 内容哈希（同号异内容拒绝）
        /// </summary>
        public byte[] payload_hash { get; set; }

        /// <summary>
        /// 结果 JSON
        /// </summary>
        public string result_json { get; set; }

        /// <summary>
        /// 提交版本
        /// </summary>
        public long? committed_version { get; set; }

        /// <summary>
        /// 时间（UTC）
        /// </summary>
        public DateTime at_utc { get; set; }
    }

    /// <summary>
    /// 调度内核资源账本
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// 对应表 lease，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class LeaseModel
    {
        /// <summary>
        /// 主键
        /// </summary>
        public Guid lease_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 地图版本
        /// </summary>
        public long build_id { get; set; }

        /// <summary>
        /// 层
        /// </summary>
        public int layer { get; set; }

        /// <summary>
        /// 0=Cell/1=Lift/3=ChargingPoint/4=Lane
        /// </summary>
        public byte resource_kind { get; set; }

        /// <summary>
        /// Cell 为格号，其余为资源编码
        /// </summary>
        public int resource_id { get; set; }

        /// <summary>
        /// 持有车（人工隔离 -1）
        /// </summary>
        public int owner_rms { get; set; }

        /// <summary>
        /// 巷道方向
        /// </summary>
        public byte direction_mask { get; set; }

        /// <summary>
        /// 0=Held/1=Quarantined/2=Released
        /// </summary>
        public byte status { get; set; }

        /// <summary>
        /// 申请时间（UTC）
        /// </summary>
        public DateTime acquired_at_utc { get; set; }

        /// <summary>
        /// 释放时间（UTC）
        /// </summary>
        public DateTime? released_at_utc { get; set; }

        /// <summary>
        /// 申请 / 隔离原因
        /// </summary>
        public string reason { get; set; }

        /// <summary>
        /// 释放原因
        /// </summary>
        public string release_reason { get; set; }

        /// <summary>
        /// 释放操作号
        /// </summary>
        public Guid? release_op_id { get; set; }

        /// <summary>
        /// 申请时的路线号
        /// </summary>
        public string route_id { get; set; }

        /// <summary>
        /// 申请时的步号
        /// </summary>
        public int step { get; set; }

        /// <summary>
        /// 并发版本
        /// </summary>
        public long version { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }
    }

    // ===== 人工操作日志（IKernelUserOpRepository） =====

    /// <summary>
    /// 人工操作授权 / 请求记录
    /// shk：调度内核线 E 实体（类名 = 表名，与现有实体同风格；列按 Version_003 脚本）【迁移方案§2.3.12 E-2】
    /// 对应表 wcs_user_op，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射
    /// </summary>
    public class WcsUserOpModel
    {
        /// <summary>
        /// 操作序号
        /// </summary>
        public long op_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 操作号
        /// </summary>
        public Guid operation_id { get; set; }

        /// <summary>
        /// 操作类型
        /// </summary>
        public string op_type { get; set; }

        /// <summary>
        /// 目标类型
        /// </summary>
        public string target_type { get; set; }

        /// <summary>
        /// 目标号
        /// </summary>
        public string target_id { get; set; }

        /// <summary>
        /// 操作人
        /// </summary>
        public string operator_id { get; set; }

        /// <summary>
        /// 原因
        /// </summary>
        public string reason { get; set; }

        /// <summary>
        /// 证据 JSON
        /// </summary>
        public string evidence_json { get; set; }

        /// <summary>
        /// 授权状态
        /// </summary>
        public string authorization_state { get; set; }

        /// <summary>
        /// 请求时间（UTC）
        /// </summary>
        public DateTime requested_at_utc { get; set; }

        /// <summary>
        /// 版本
        /// </summary>
        public long version { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }
    }

    /// <summary>
    /// shk：【P0-A】移动请求账本行（对应表 move_request，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射）
    /// </summary>
    public class MoveRequestModel
    {
        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 请求号
        /// </summary>
        public string request_id { get; set; }

        /// <summary>
        /// 作业号（shk：【P0-A】可空：人工 / 避让等无认领的请求不带作业号）
        /// </summary>
        public string job_id { get; set; }

        /// <summary>
        /// 认领版本（shk：【P0-A】可空，无认领的请求为空）
        /// </summary>
        public long? claim_version { get; set; }

        /// <summary>
        /// 移动段
        /// </summary>
        public int segment { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int rms_id { get; set; }

        /// <summary>
        /// 业务用途
        /// </summary>
        public string purpose { get; set; }

        /// <summary>
        /// 可中止授权
        /// </summary>
        public bool abortable { get; set; }

        /// <summary>
        /// 目标层
        /// </summary>
        public int goal_layer { get; set; }

        /// <summary>
        /// 目标格
        /// </summary>
        public int goal_cell_idx { get; set; }

        /// <summary>
        /// 目标姿态
        /// </summary>
        public byte? goal_axis { get; set; }

        /// <summary>
        /// 优先级
        /// </summary>
        public int priority { get; set; }

        /// <summary>
        /// 定序时间（UTC）
        /// </summary>
        public DateTime order_time_utc { get; set; }

        /// <summary>
        /// 期望地图版本
        /// </summary>
        public long expected_build_id { get; set; }

        /// <summary>
        /// 期望配置版本
        /// </summary>
        public long expected_config_version { get; set; }

        /// <summary>
        /// 期望车辆代次
        /// </summary>
        public long expected_vehicle_generation { get; set; }

        /// <summary>
        /// 剩余移动 / 取放上下文 JSON
        /// </summary>
        public string remaining_intent_json { get; set; }

        /// <summary>
        /// 规范化业务载荷 JSON
        /// </summary>
        public string payload_json { get; set; }

        /// <summary>
        /// 载荷哈希
        /// </summary>
        public byte[] payload_hash { get; set; }

        /// <summary>
        /// Queued/Accepted/Completed/Rejected/Cancelled
        /// </summary>
        public string state { get; set; }

        /// <summary>
        /// 拒绝原因（shk：【P0-A】加宽到 400，存请求被拒 / 结束的原因文本）
        /// </summary>
        public string reject_reason { get; set; }

        /// <summary>
        /// 当前路线
        /// </summary>
        public string current_route_id { get; set; }

        /// <summary>
        /// 提交时间（UTC）
        /// </summary>
        public DateTime submitted_at_utc { get; set; }

        /// <summary>
        /// 排队期限（UTC）
        /// </summary>
        public DateTime? queue_deadline_utc { get; set; }

        /// <summary>
        /// 并发版本
        /// </summary>
        public long version { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }

        /// <summary>
        /// shk：【P0-A】结局（请求唯一出口结束后才有）
        /// </summary>
        public string outcome { get; set; }

        /// <summary>
        /// shk：【P0-A】是否已请求取消
        /// </summary>
        public bool cancel_requested { get; set; }

        /// <summary>
        /// shk：【P0-A】结局说明
        /// </summary>
        public string detail { get; set; }
    }

    /// <summary>
    /// shk：【P0-A】认领关闭 fence 行（对应表 claim_fence，字段与实体同名，经 Infrastructure.Repository.AutoMapper 映射）
    /// </summary>
    public class ClaimFenceModel
    {
        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 作业号
        /// </summary>
        public string job_id { get; set; }

        /// <summary>
        /// 认领版本
        /// </summary>
        public long claim_version { get; set; }

        /// <summary>
        /// 关闭时间（UTC）
        /// </summary>
        public DateTime closed_at_utc { get; set; }
    }

    // ===== 仓储聚合返回 =====

    /// <summary>
    /// 重启一致读返回的原始表行聚合
    /// </summary>
    public sealed record KernelRawSnapshotData(
        IReadOnlyList<VehicleRuntimeModel> Vehicles,
        IReadOnlyList<RouteModel> Routes,
        IReadOnlyList<RouteStepModel> Steps,
        IReadOnlyList<VehicleIntentModel> Intents,
        IReadOnlyList<LeaseModel> Leases);

    /// <summary>
    /// 取/放货后返回给领域层的前端货位状态广播提示（事务提交后由领域层推送）
    /// </summary>
    public sealed record CellBroadcastHint(bool ShouldBroadcast, string CellCode, int Loaded);
}
