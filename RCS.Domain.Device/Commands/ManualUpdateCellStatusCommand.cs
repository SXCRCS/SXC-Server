using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    ///监控界面修改货位状态
    /// </summary>
    public class ManualUpdateCellStatusCommand : ICommand
    {
    
        /// <summary>
        /// 货位号
        /// </summary>
        public string Id { get; set; }

       /// <summary>
       /// 货位状态
       /// </summary>
        public bool cellStatus { get; set; }

        /// <summary>
        /// 操作人账号（写进内核人工操作记录）
        /// </summary>
        public string Operator { get; set; }

    }
}
