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
        public string CurrentRouteId { get; set; }
        public int ConfirmedStep { get; set; }
        public int GrantedStep { get; set; }
        public string RouteStatus { get; set; }
        public string JobId { get; set; }
        public long Version { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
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
        public int DropoffLayer { get; set; }
        public int DropoffCellIdx { get; set; }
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
        public DateTime RequestedAtUtc { get; set; }
    }
}
