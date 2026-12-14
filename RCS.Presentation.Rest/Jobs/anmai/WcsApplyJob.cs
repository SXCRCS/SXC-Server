using Elastic.CommonSchema;
using Kean.Application.Command.Interfaces;
using Kean.Domain;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Hangfire;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// WCS 申请处理作业
    /// Update KUn 3.0 
    /// 要控制在一个JOB 中  
    /// 1.一个循环周期操作 当前行数据读取处理  和删除
    /// 2.同时减少申请处理两个JOB 多个时间差 程序处理慢 
    /// 这个Job 时间别太快
    /// </summary>
    public class WcsApplyJob(
        IInterfaceService interfaceService, // 接口服务
        INotification notification ,         // 总线通知
        IInstructionRepository instructionRepository
    ) : IRecurringJob
    {
        /*
         * 实现 Kean.Infrastructure.Hangfire.IRecurringJob.Execute 方法
         */
        [DisallowConcurrentExecution]
        public async Task Execute()
        {
            //这个是去到  Application 应用层（业务编排） 
            //取出接口的JSON 
          
            //1.去查申请表中的数据 SyncOutputCommand
            if ((await interfaceService.Output("WCS", "ApplyQuery", null, null, null, false)).Response is JArray array && array.Count > 0)
            {
                //遍历数据 向  T_INF_INPUT 表插入数据
                foreach (var item in array)
                {
                    //["Unique"] = item.CONTROL_APPLY_ID,
                    //["Relative"] = item.CONTROL_ID ?? 0,
                    //["Type"] = int.TryParse(item.CONTROL_APPLY_TYPE, out var i) ? i : 0,
                    //["Warehouse"] = item.WAREHOUSE_CODE,
                    //["Device"] = item.DEVICE_CODE,
                    //["Barcode"] = item.STOCK_BARCODE,
                    //["Parameter"] = item.CONTROL_APPLY_PARAMETER,
                    //["weight"] = item.CONTROL_APPLY_PARA01,
                    //["RequestTHeight"] = item.CONTROL_APPLY_PARA02,
                    //["Timestamp"] = DateTime.TryParse(item.CREATE_TIME, out var dt) ? dt : DateTime.Now
                    // 触发到 AsyncInputCommand
                    //Initializing  Initializing 初始化 没有timeout 时间   这个是毫秒
                    //ApplyUpdate 层间线申请
                    string strFunction = Convert.ToInt32(item["Type"]) switch
                    {
                        1 => "ApplyIn",
                        5 => "ApplyUpdate",
                        _ => string.Empty
                    };

                    //Update KUn 6.0 校验发送任务的时序  防止因为异常时序导致任务号没更新就调用安迈接口
                    if (!string.IsNullOrEmpty(strFunction) && strFunction == "ApplyUpdate")
                    {
                        var ioControl = (await interfaceService.Output("WCS", "GetByManageId", null, null, item["weight"].ToString(), false)).Response as JObject;
                        var taskGroup = ioControl.Value<int>("Id");
                        var group = await instructionRepository.GetInstructions(("Task",taskGroup));
                        if (group.Any(i=>i.State ==InstructionState.ReadyAm))
                        {
                            var next = group.FirstOrDefault(i=>i.Type ==InstructionType.LanewayVirtual && i.State==InstructionState.ReadyAm && i.Number == 0);
                            if (next !=null)
                            {
                                continue;
                            }


                        }
                    }



                    //item["Warehouse"] Update KUn 4.0 库区 
                    //在这插入成功了（透传 ScanTime 保留 IO_CONTROL_APPLY.CREATE_TIME，避免 ApplyDelete 后丢失 PLC 扫码时间）
                    var scanTimeText = item.Value<DateTime?>("Timestamp")?.ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty;
                    await interfaceService.Input(
                        scope: "WCS",
                        function: strFunction,
                        unique: item.Value<string>("Unique"),
                        message: $"{{\"Type\":{item["Type"]},\"Warehouse\":\"{item["Warehouse"]}\",\"Device\":\"{item["Device"]}\",\"Barcode\":\"{item["Barcode"]}\",\"Parameter\":\"{item["Parameter"]}\",\"RequestTHeight\":\"{item["RequestTHeight"]}\",\"weight\":\"{item["weight"]}\",\"ScanTime\":\"{scanTimeText}\"}}",
                        data: item,
                        async: true,
                        timeout:1080000
                    ).ContinueWith(
                        _ => notification.Clear(),
                        TaskContinuationOptions.ExecuteSynchronously //原地立马执行 不能新开线程池
                    );


                    //触发删除当前插入到 T_INF_INPUT 后  对应IO_CONTROL_APPLY 表中的申请
                    // 利用 item.Value<string>("Unique"),  删除当前行
                    //用 outPut 删除
                    var unique = item.Value<string>("Unique");
                    var res = await interfaceService.Output("WCS", "ApplyDelete", unique, null, null, false);

                    //多此一举  防御性 编程
                    if (res.Failure is { })
                    {
                       await interfaceService.Output("WCS", "ApplyDelete", unique, null, null, false);
                    }

                }
            }

            //这要进行批量处理当前插入在 T_INF_INPUT 表中的申请
            //一个JOB 中正常刚加完就处理，不出异常亦不会 一个JOB 不处理完事 如果后续有报错情况发生 这样后续代码就不执行了  可以try  catch 但是这样事务
            //就不能返回错 自动重试了  不建议用 try catch
            // 这个是 AsyncInputCommand  对应Executing   配置Timeout
            //处理 接口表中申请 去调用 安迈接口  来做对应的业务处理
            await interfaceService.AsyncInputs("WCS");
        }
    }
}
