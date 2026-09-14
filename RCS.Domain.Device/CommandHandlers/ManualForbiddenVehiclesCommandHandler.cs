using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 修改货位状态
    /// </summary>
    public sealed class ManualForbiddenVehiclesCommandHandler(
        ILogger<ManualForbiddenVehiclesCommandHandler> logger,     // 日志
        IDictDataRepRepository dictDataRepRepository
    ) : CommandHandler<ManualForbiddenVehiclesCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualForbiddenVehiclesCommand command, CancellationToken cancellationToken)
        {
            if (command != null)
            {
                //0是可用
                string strValue = "0";

                if (!command.Forbidden)
                {
                    //1是不可用
                    strValue = "1";
                }
                var re = await dictDataRepRepository.UpdateForbiddenVehicle(strValue);
                logger.LogInformation(1, "客户端触发所有车辆一键停用，触发值"+ strValue+"***修改一键禁用***"+re.ToString());
                bool returnForbidden = command.Forbidden;
                
               command.ReturnForbidden= returnForbidden;
            }
        }
    }
}
