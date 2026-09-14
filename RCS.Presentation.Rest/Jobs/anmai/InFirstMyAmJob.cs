using Elastic.CommonSchema;
using Google.Protobuf.WellKnownTypes;
using Kean.Application.Command.Interfaces;
using Kean.Domain;
using Kean.Infrastructure.Hangfire;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// WCS getDevDetail 可用设备清单上报
    /// Update KUn 3.0 
    /// </summary>
    public class InFirstMyAmJob(
        IInterfaceService interfaceService, // 接口服务
        INotification notification ,         // 总线通知
        Application.Query.Interfaces.IDeviceService deviceService
    ) : IRecurringJob
    {


        private static bool _isExecuted = false;
        /*
         * 实现 Kean.Infrastructure.Hangfire.IRecurringJob.Execute 方法
         */
        [DisallowConcurrentExecution]
        public async Task Execute()
        {
            //这个是去到  Application 应用层（业务编排） 
            //取出接口的JSON 
            //areaCode
            //dvTotal
            //msgTime
            //devDetail
            //devNum
            //devType

            if (!_isExecuted)
            {
                var vehicle = await deviceService.GetVehiclesListAM();

                if (vehicle != null)
                {
                    int intdvTotal = (int)vehicle.Count();

                    // 自动生成 devDetail 数组
                    var devList = new List<object>();
                    for (int i = 1; i <= intdvTotal; i++)
                    {
                        int intNumber = 1020 + i;
                        devList.Add(new { devNum = $"{intNumber}", devType = 2 });
                    }

                    object jO = new
                    {
                        areaCode = "H1",
                        devTotal = intdvTotal,
                        msgTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                        devDetail = devList
                    };


                    await interfaceService.Output("WCS", "getDevDetail", null, null, jO , false);


                    _isExecuted = true;

                }
            }
                    
           





        }
    }
}
