using System.Threading.Tasks;

namespace Kean.Domain.Shared
{
    /// <summary>
    /// shk：旧人工入口转调内核的跨领域接口（由内核领域实现）：内核以 Active 挂载时，旧"禁用 / 启用单车、一键禁用、手动换层、指定车去某格"转到内核人工命令，
    /// shk："人工修改步骤、人工完成"直接拒绝（用户 2026-12-09 确认）。旧处理器只认本接口，不直接依赖内核的会话 / 执行器【迁移方案§2.3.12 E-4】
    /// </summary>
    public interface IKernelManualPort
    {
        /// <summary>shk：内核是否以 Active 挂载（Off / Shadow / 未启动为 false，旧入口照旧）</summary>
        bool IsActive { get; }

        /// <summary>内核会话是否已启动（Active 或 Shadow 均为 true，用于同步货位有货态等只读/内存同步）</summary>
        bool IsRunning => IsActive;

        /// <summary>shk：该车是否由内核管理（Active 且在内核的车辆链路里）；PLC 四向车等旧车返回 false，旧入口照旧</summary>
        bool Manages(int vehicle);

        /// <summary>
        /// shk：执行内核人工动作：action 取 Disable / Enable / Move / PauseDispatch / ResumeDispatch 等（同内核 KernelManualAction 名）；
        /// shk：cell 为格码；返回是否执行与说明
        /// </summary>
        Task<(bool Done, string Message)> Execute(string action, int? vehicle, string cell, string reason, string operatorId);
    }
}
