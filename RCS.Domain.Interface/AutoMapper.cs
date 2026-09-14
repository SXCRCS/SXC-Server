using AutoMapper;
using Kean.Domain.Interface.Commands;
using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.Models;

namespace Kean.Domain.Interface
{
    /// <summary>
    /// 模型映射配置
    /// </summary>
    public sealed class AutoMapper : Profile
    {
        /// <summary>
        /// 初始化 Kean.Domain.Interface.AutoMapper 类的新实例
        /// </summary>
        public AutoMapper()
        {
            CreateMap<AsyncInputCommand, Protocol>().ReverseMap();
            CreateMap<AsyncInputCommand, AsyncInputExecutingEvent>();
            CreateMap<AsyncInputCommand, AsyncInputExecutedEvent>();
            CreateMap<AsyncInputExecutedEvent, Protocol>();

            CreateMap<AsyncOutputCommand, Protocol>().ReverseMap();
            CreateMap<AsyncOutputCommand, AsyncOutputExecutingEvent>();
            CreateMap<AsyncOutputCommand, AsyncOutputExecutedEvent>();
            CreateMap<AsyncOutputExecutedEvent, Protocol>();

            CreateMap<SyncInputCommand, SyncInputExecutingEvent>();
            CreateMap<SyncInputCommand, SyncInputExecutedEvent>();
            CreateMap<SyncInputExecutedEvent, Protocol>();

            CreateMap<SyncOutputCommand, SyncOutputExecutingEvent>();
            CreateMap<SyncOutputCommand, SyncOutputExecutedEvent>();
            CreateMap<SyncOutputExecutedEvent, Protocol>();
        }
    }
}
