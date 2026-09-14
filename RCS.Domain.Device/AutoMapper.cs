using AutoMapper;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;

namespace Kean.Domain.Device
{
    /// <summary>
    /// 模型映射配置
    /// </summary>
    public sealed class AutoMapper : Profile
    {
        /// <summary>
        /// 初始化 Kean.Domain.Stock.AutoMapper 类的新实例
        /// </summary>
        public AutoMapper()
        {
            CreateMap<Instruction, AutoSendExecutingEvent>();
            CreateMap<Instruction, AutoSendSuccessEvent>();
        }
    }
}
