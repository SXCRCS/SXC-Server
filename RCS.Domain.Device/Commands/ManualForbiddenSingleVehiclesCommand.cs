using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    ///监控界面修改货位状态
    /// </summary>
    public class ManualForbiddenSingleVehiclesCommand : ICommand
    {
    
       /// <summary>
       /// 货位状态
       /// </summary>
        public string Forbidden { get; set; }

        public int Vehicle { get; set; }

        public bool ReturnForbidden { get; set; }

        /// <summary>
        /// 操作人账号（写进内核人工操作记录）
        /// </summary>
        public string Operator { get; set; }

    }
}
