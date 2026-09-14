using Kean.Domain.Identity.Events;
using Kean.Domain.Identity.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.EventHandlers
{
    /// <summary>
    /// 修改密码成功时，刷新缓存密码策略信息
    /// </summary>
    public sealed class ModifyPasswordSuccessEventHandler_Refesh(
        IUserRepository userRepository  // 用户仓库
    ) : EventHandler<ModifyPasswordSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ModifyPasswordSuccessEvent @event, CancellationToken cancellationToken)
        {
            await userRepository.PasswordExpired(@event.Id);
        }
    }
}
