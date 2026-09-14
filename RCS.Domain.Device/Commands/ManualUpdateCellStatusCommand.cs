using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    ///监控界面修改货位状态
    /// </summary>
    public class ManualDeleteRmsTaskCommand : ICommand
    {
    
        /// <summary>
        /// TaskNo
        /// </summary>
        public long id { get; set; }

       /// <summary>
       /// rmsNo
       /// </summary>
        public int? rmsNo { get; set; }

    }
}
