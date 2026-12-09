using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核单车整行快照（单一版本，v0.5）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// </summary>
    public class vehicle_runtime : IEntity
    {
        /// <summary>
        /// 场地
        /// </summary>
        [Identifier]
        public string site_id { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        [Identifier]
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
}
