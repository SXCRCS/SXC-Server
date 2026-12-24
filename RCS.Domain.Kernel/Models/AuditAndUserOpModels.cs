using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
namespace Kean.Domain.Kernel.Models;

/// <summary>
/// 一条人工操作记录（wcs_user_op 一行）：State = Done / Rejected；Evidence = 参数与结果的 JSON
/// </summary>
public sealed record KernelUserOp(Guid OperationId, string SiteId, string OpType, string TargetType, string TargetId, string Operator,
                                  string Reason, string EvidenceJson, string State, DateTime RequestedUtc);

