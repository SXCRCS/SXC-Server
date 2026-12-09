namespace Kean.Domain.Kernel.Models;

/// <summary>
/// shk：一条人工操作记录（wcs_user_op 一行）：State = Done / Rejected；Evidence = 参数与结果的 JSON【迁移方案§2.3.12 E-4】
/// </summary>
public sealed record KernelUserOp(Guid OperationId, string SiteId, string OpType, string TargetType, string TargetId, string Operator,
                                  string Reason, string EvidenceJson, string State, DateTime RequestedUtc);

/// <summary>内核审计行领域模型（映射 kernel_audit）</summary>
public sealed class KernelAuditRowModel
{
    public Guid AuditId { get; set; }
    public string SiteId { get; set; } = "";
    public Guid OperationId { get; set; }
    public long? UserOpId { get; set; }
    public string Actor { get; set; } = "kernel";
    public string Kind { get; set; } = "";
    public string BeforeJson { get; set; } = "{}";
    public string AfterJson { get; set; } = "{}";
    public DateTime AtUtc { get; set; }
}

/// <summary>车辆告警行领域模型（映射 vehicle_alarm）</summary>
public sealed class VehicleAlarmRowModel
{
    public Guid AlarmId { get; set; }
    public string SiteId { get; set; } = "";
    public int? RmsId { get; set; }
    public string Level { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Message { get; set; } = "";
    public int? Layer { get; set; }
    public int? CellIdx { get; set; }
    public string? RouteId { get; set; }
    public DateTime AtUtc { get; set; }
    public string? AckBy { get; set; }
    public DateTime? AckAtUtc { get; set; }
    public DateTime? ClearedAtUtc { get; set; }
    public long Version { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>系统日志行领域模型（映射 T_SYS_LOG；注意 LOG_TIME/CREATE_TIME/UPDATE_TIME 必须为有效本地时间）</summary>
public sealed class KernelSysLogRowModel
{
    public DateTime LogTime { get; set; }
    public string LogMsg { get; set; } = "";
    public int? LogUser { get; set; }
    public string? LogIp { get; set; }
    public string LogReq { get; set; } = "";
    public string LogData { get; set; } = "";
    public DateTime CreateTime { get; set; }
    public DateTime UpdateTime { get; set; }
}

/// <summary>人工操作记录行领域模型（映射 wcs_user_op）</summary>
public sealed class KernelUserOpRowModel
{
    public long OpId { get; set; }
    public string SiteId { get; set; } = "";
    public Guid OperationId { get; set; }
    public string OpType { get; set; } = "";
    public string TargetType { get; set; } = "";
    public string TargetId { get; set; } = "";
    public string OperatorId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string EvidenceJson { get; set; } = "";
    public string AuthorizationState { get; set; } = "";
    public DateTime RequestedAtUtc { get; set; }
    public long Version { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
