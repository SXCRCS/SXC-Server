using Kean.Domain.Basic.Events;
using Kean.Domain.Basic.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Basic.EventHandlers
{
    /// <summary>
    /// 删除用户成功时，清理会话及相关缓存
    /// </summary>
    public sealed class DeleteUserSuccessEventHandler_Session(
        IUserRepository userRepository  // 用户仓库
    ) : EventHandler<DeleteUserSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(DeleteUserSuccessEvent @event, CancellationToken cancellationToken)
        {
            foreach (var item in @event.Id)
            {
                await userRepository.ClearSession(item);
            }
        }
    }
}
