using System;
using System.Collections.Generic;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>调度内核场地运行态查询视图</summary>
    public sealed class KernelSiteRuntimeView
    {
        public string SiteId { get; set; }
        public string WriterInstanceId { get; set; }
        public long FencingToken { get; set; }
        public DateTime WriterHeartbeatUtc { get; set; }
        public bool Paused { get; set; }
        public string PauseReason { get; set; }
        public string RunState { get; set; }
        /// <summary>配置了但从没上报过位置的车，只在内核内存里，不落库</summary>
        public IReadOnlyList<int> Unreported { get; set; } = [];
        public long BuildId { get; set; }
        public long ConfigVersion { get; set; }
        public long Version { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
    }

    /// <summary>调度内核车辆运行态查询视图</summary>
    public sealed class KernelVehicleView
    {
        public string SiteId { get; set; }
        public int RmsId { get; set; }
        public string ModelId { get; set; }
        public string VehicleState { get; set; }
        public string VehicleLife { get; set; }
        public bool Online { get; set; }
        public byte LoadState { get; set; }
        public int LastLayer { get; set; }
        public int LastCellIdx { get; set; }
        /// <summary>当前位置格码（按站点当前地图还原）</summary>
        public string CurrentCell { get; set; }
        public string CurrentRouteId { get; set; }
        public int ConfirmedStep { get; set; }
        public int GrantedStep { get; set; }
        public string RouteStatus { get; set; }
        public string JobId { get; set; }
        public long Version { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
        /// <summary>写在车上的提示：code + cell，文字由前端翻译；只在内核内存里，由接口补上，没有为空</summary>
        public object Wait { get; set; }
    }

    /// <summary>调度内核当前路线查询视图（格码已按发布地图还原）</summary>
    public sealed class KernelRouteView
    {
        public string SiteId { get; set; }
        public int RmsId { get; set; }
        public string RouteId { get; set; }
        public string JobId { get; set; }
        public string Purpose { get; set; }
        public string RouteStatus { get; set; }
        public int LastStep { get; set; }
        public int ConfirmedStep { get; set; }
        public int GrantedStep { get; set; }
        public List<KernelRouteStepView> Steps { get; set; } = new();
    }

    /// <summary>调度内核路线的一步（layer + cell_idx 已换成前端地图格码）</summary>
    public sealed class KernelRouteStepView
    {
        public int Step { get; set; }
        public int Layer { get; set; }
        public int CellIdx { get; set; }
        public string CellCode { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int? MoveKind { get; set; }
        public bool LegalStop { get; set; }
        public bool StopAtEnd { get; set; }
    }

    /// <summary>调度内核作业查询视图</summary>
    public sealed class KernelJobView
    {
        public string SiteId { get; set; }
        public string JobId { get; set; }
        public string Kind { get; set; }
        public string Status { get; set; }
        public bool Active { get; set; }
        public int Priority { get; set; }
        public int PickupLayer { get; set; }
        public int PickupCellIdx { get; set; }
        /// <summary>取货格码（按站点当前地图还原）</summary>
        public string PickupCellCode { get; set; }
        public int DropoffLayer { get; set; }
        public int DropoffCellIdx { get; set; }
        /// <summary>放货格码（按站点当前地图还原）</summary>
        public string DropoffCellCode { get; set; }
        /// <summary>所属业务控制单号（经 rms_tasks.job_id 反查）</summary>
        public long? ControlId { get; set; }
        /// <summary>托盘条码（经 rms_tasks.job_id 反查）</summary>
        public string Barcode { get; set; }
        /// <summary>四向车工单号 Task_no（rms_tasks / rms_tasks_his；内核自生作业为空）</summary>
        public long? TaskNo { get; set; }
        /// <summary>业务单号 Relative_task_no（-1 表示无关联业务单）</summary>
        public long? RelativeTaskNo { get; set; }
        /// <summary>工单托盘条码 pallet_barcode</summary>
        public string PalletBarcode { get; set; }
        /// <summary>工单优先级 task_level</summary>
        public int? TaskLevel { get; set; }
        /// <summary>工单类型 task_kind：0 倒库 1 入库 2 出库 3 移库 4 站台移库 5 换层 97 开始充电 98 结束充电 99 前往充电 100 手工避让</summary>
        public int? TaskKind { get; set; }
        /// <summary>工单状态 rms_tasks.status：0 待派车 1 空车去起点 2 取货 3 载货去终点 4 放货；600 改车 900 取消 901 人工完成</summary>
        public int? TaskStatus { get; set; }
        /// <summary>现在不能执行的原因 rms_tasks.remark：JSON { code, cell, barcode, rmsId }，由前端按语言翻译；"-" = 没有</summary>
        public string Remark { get; set; }
        public int Segment { get; set; }
        public int? ClaimedBy { get; set; }
        public string RequestId { get; set; }
        public DateTime OrderTimeUtc { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
    }

    /// <summary>调度内核告警查询视图</summary>
    public sealed class KernelAlarmView
    {
        public Guid AlarmId { get; set; }
        public string SiteId { get; set; }
        public int? RmsId { get; set; }
        public string Level { get; set; }
        public string Kind { get; set; }
        public string Message { get; set; }
        /// <summary>稳定告警标识（前端多语言键；老数据为空时前端显示 Message）</summary>
        public string Code { get; set; }
        /// <summary>结构化参数（JSON，配合 Code 渲染多语言文案）</summary>
        public string ParamsJson { get; set; }
        public int? Layer { get; set; }
        public int? CellIdx { get; set; }
        public string RouteId { get; set; }
        public DateTime AtUtc { get; set; }
        public DateTime? ClearedAtUtc { get; set; }
    }

    /// <summary>避让热点：一个路段在所查日期内的合计</summary>
    public sealed class KernelEvasionView
    {
        public int Segment { get; set; }
        /// <summary>路段两头的格码；只有一格时两个相同</summary>
        public string From { get; set; }
        public string To { get; set; }
        public int Evades { get; set; }
        /// <summary>退让耽误、停等、排队的秒数，不重复算；总耽误 = 三项相加</summary>
        public double DelaySeconds { get; set; }
        public double HoldSeconds { get; set; }
        public double QueueSeconds { get; set; }
        public int HeadOn { get; set; }
        /// <summary>附近没有空位可退的次数</summary>
        public int NoSpot { get; set; }
        /// <summary>From → To 方向、反方向经过的车次；只对能设单向的路段记</summary>
        public int Forward { get; set; }
        public int Backward { get; set; }
        /// <summary>最近一天软单向是不是启用着</summary>
        public bool OneWay { get; set; }
        /// <summary>最近一天的建议："oneWay:起点>终点"、"stopped:起点>终点"、"reserve:格码"，分号隔开</summary>
        public string Advice { get; set; }
        /// <summary>每天总耽误的秒数，按日期先后</summary>
        public IEnumerable<KernelEvasionDay> Days { get; set; }
    }

    public sealed record KernelEvasionDay(DateTime Date, double Seconds);

    /// <summary>调度内核人工操作记录查询视图</summary>
    public sealed class KernelUserOpView
    {
        public long OpId { get; set; }
        public string SiteId { get; set; }
        public Guid OperationId { get; set; }
        public string OpType { get; set; }
        public string TargetType { get; set; }
        public string TargetId { get; set; }
        public string OperatorId { get; set; }
        public string Reason { get; set; }
        public string AuthorizationState { get; set; }
        /// <summary>目标格码（取自 evidence_json）</summary>
        public string Cell { get; set; }
        /// <summary>目标层（取自 evidence_json）</summary>
        public int? Layer { get; set; }
        /// <summary>执行结果或被拒原因（取自 evidence_json）</summary>
        public string Message { get; set; }
        public DateTime RequestedAtUtc { get; set; }
    }

    /// <summary>四向车设备指令（dbo.device_task / device_task_his）查询视图，格码按该帧所属路线的地图版本还原</summary>
    public sealed class KernelDeviceTaskView
    {
        /// <summary>帧号（雪花式 bigint，超出 JS 安全整数，按字符串输出）</summary>
        public string TaskId { get; set; }
        public int RmsId { get; set; }
        public string JobId { get; set; }
        public string RouteId { get; set; }
        public int Seq { get; set; }
        public string Kind { get; set; }
        public string State { get; set; }
        public bool Active { get; set; }
        public int FromStep { get; set; }
        public int ToStep { get; set; }
        public string FromCell { get; set; }
        public string ToCell { get; set; }
        /// <summary>所在轨：0 主轨 / 1 子轨</summary>
        public byte Axis { get; set; }
        /// <summary>下发 PLC 指令号</summary>
        public string WireCommandId { get; set; }
        public string TaskNo { get; set; }
        public string Barcode { get; set; }
        /// <summary>车确认接收、开始执行的时刻</summary>
        public DateTime? StartedAtUtc { get; set; }
        /// <summary>本段用时（秒）：开始执行 → 结束；没有开始时刻的按下发时刻算</summary>
        public int? Seconds { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime? FinishedAtUtc { get; set; }
    }
}
