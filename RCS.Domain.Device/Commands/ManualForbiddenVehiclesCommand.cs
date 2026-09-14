using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    ///监控界面修改货位状态
    /// </summary>
    public class ManualForbiddenVehiclesCommand : ICommand
    {
    
       /// <summary>
       /// 货位状态
       /// </summary>
        public bool Forbidden { get; set; }

        public bool ReturnForbidden { get; set; }

    }
}
