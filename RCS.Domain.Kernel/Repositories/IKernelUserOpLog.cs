namespace Kean.Domain.Kernel.Repositories;

/// <summary>
/// shk：一条人工操作记录（wcs_user_op 一行）：State = Done / Rejected；Evidence = 参数与结果的 JSON【迁移方案§2.3.12 E-4】
/// </summary>
public sealed record KernelUserOp(Guid OperationId, string SiteId, string OpType, string TargetType, string TargetId, string Operator,
                                  string Reason, string EvidenceJson, string State, DateTime RequestedUtc);

/// <summary>
/// shk：人工操作记录端口（实现在 Infrastructure.Repository，写 wcs_user_op）；作用逻辑：内核人工命令留痕，与 T_SYS_LOG 的接口日志互补（这里记的是内核侧的执行结果）【迁移方案§2.3.12 E-4】
/// </summary>
public interface IKernelUserOpLog
{
    /// <summary>shk：追加一条（同一 operation_id 重复写入忽略）</summary>
    Task AppendAsync(KernelUserOp op);
}
