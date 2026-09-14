using Azure;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 修改单车状态
    /// </summary>
    public sealed class ManualForbiddenSingleVehiclesCommandHandler(
        ILogger<ManualForbiddenSingleVehiclesCommandHandler> logger,     // 日志
        IRmsvehiclesRepository rmsvehiclesRepository,
         ISocketConnection socketConnection,
         CGetInfo cGetInfo
    ) : CommandHandler<ManualForbiddenSingleVehiclesCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualForbiddenSingleVehiclesCommand command, CancellationToken cancellationToken)
        {
            //0禁用  1 自动
            //enable    disable
            if (command != null)
            {
                bool ifis =true;
                //0是可用
                int strValue = 0;

                if (command.Forbidden == "enable")
                {
                    //1是不可用
                    strValue = 1;
                    ifis=false;
                }
                if (command.Vehicle!=0)
                {
                    var re = await rmsvehiclesRepository.updateRmsvehicleSingleForbidden(command.Vehicle, strValue);
                    logger.LogInformation(1, "客户端触发所有车辆一键停用，触发值" + strValue + "***修改一键禁用***" + re.ToString());
                    if (re)
                    {
                       var deviceinfo =  cGetInfo.GetDeviceInfo(command.Vehicle);
                        var Raw = deviceinfo.ValuePre;
                        var loaded = deviceinfo.SplitByte_0;
                        var state = deviceinfo.FaultState;
                        var error = 0;
                        var instruction = deviceinfo.CommandID;

                        var data = new Data
                        {
                            Raw = Raw,
                            Loaded = loaded,
                            State = DeviceState.Offline,
                            Error = error,
                            Instruction = instruction
                        };
                        //if (command.Forbidden == "disabled")
                        //{
                        //    data = new Data
                        //    {
                        //        Raw = Raw,
                        //        Loaded = 0,
                        //        State = DeviceState.Offline,
                        //        Error = 0,
                        //        Instruction = 0
                        //    };
                        //}

                        data.Add("enabled", command.Forbidden);
                        //data.Add("enabled", ifis);


                        await socketConnection.Broadcast(command.Vehicle.ToString(), data);
                        logger.LogInformation(DomainParameter.LogEventId,
                   $"手动{(ifis ? "启用" : "停用")}：设备【{{Device}}】。",
                   command.Vehicle.ToString());

                        //await socketConnection.Broadcast(command.Vehicle.ToString(), new JObject() { ["raw"] = Raw,["loaded"]= loaded,["state"]= state,["enabled"] = command.Forbidden });
                    }
                }
               
            }
        }
    }
}
