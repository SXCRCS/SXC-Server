using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using Kean.Domain.Shared;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static System.Net.Mime.MediaTypeNames;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// 同步输出命令执行时，处理向 WMS 发送申请的接口
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wms_Apply(
        ICommandBus commandBus, // 命令总线
        IWmsClient wmsClient,    // WMS 接口
        IDeviceService deviceService
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// update KUn 3.0 增加与第三方接口对接流程
        /// 1.判断 data.Value<int>("Id"),  这个值 是大于等于33 的 是用来做条码报完成的 其他用来做条码申请
        /// 接口测试2
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WMS" && @event.Function == "Apply")
            {
                try
                {
                    var data = @event.Data as JObject;
                    //trigger 
                    var intRequestType = data.Value<int>("Id");

                    if (intRequestType < 33)
                    {
                        //正常申请  魔改下 
                        //历史新松部分
                        //await wmsClient.ApplyTask(
                        //data.Value<int>("Id"),
                        //data.Value<int>("Warehouse"),
                        //data.Value<string>("Device"),
                        //data.Value<JObject>("Parameter"),
                        //data.Value<DateTime>("Timestamp"));

                        #region  安迈接口注释
                        //为了安迈接口部分增加的  10个字段
                        //Id 	3.requestType   trigger 
                        //Warehouse  9.WAREHOUSE_CODE
                        //Device  conveyor 2.	startNode 
                        //Parameter  including =》flag  size  barcode  kind   =》  size 5.	requestHeight   CONTROL_APPLY_PARA02
                        //barcode  1.	containerCode    STOCK_BARCODE
                        //4.	requestTaskType  trigger2   =》 data.Value<JObject>("Parameter") parameter.Value<string>("size")
                        //var jparameter = data.Value<JObject>("Parameter");
                        //jparameter trigger2 4.	requestTaskType  CONTROL_APPLY_PARAMETER  请求类型
                        //10.	msgTime   Timestamp
                        #endregion
                      
                            await wmsClient.ApplyTask(
                          data.Value<int>("Id"),
                          data.Value<int>("requestTaskType"),
                          data.Value<int>("Warehouse"),
                          data.Value<string>("Device"),
                          data.Value<JObject>("Parameter"),
                          data.Value<DateTime>("Timestamp"));
                      




                            

                    }
                    else
                    {
                        //通过条码更新校验字段 INTERFACE1  var barcode = parameter.Value<string>("barcode") ?? "EmptyPallet";
                        var totalMessage = data.Value<JObject>("Parameter").Value<string>("barcode") ?? "EmptyPallet";
                        var taskNumberStr = data.Value<JObject>("Parameter").Value<string>("weight") ?? "0";
                        if (!string.IsNullOrWhiteSpace(totalMessage))
                        {
                            int intTaskNumber = 0;
                            if (double.TryParse(taskNumberStr, out double val))
                            {
                                intTaskNumber = Convert.ToInt32(val);
                            }
                            string barcode = totalMessage.ToString();
                            //var (taskNumber, barcode) = totalMessage.Split('@') switch
                            //{
                            //    [var t, var b] => (int.Parse(t), b.Trim().Replace(" ", "")),
                            //    _ => (0, string.Empty)
                            //};
                            //取出 taskNumber 对应的条码和任务号 GetInstructions   =》T_DEVICE_TASK
                            var deviceTask = await deviceService.GetInstructions(intTaskNumber);
                            //取出 task group 和TASK_BARCODE 
                            //1.先比对 条码一样不
                            var deviceTaskBarcode = deviceTask.FirstOrDefault()?.Value<string>("Barcode");
                            var deviceTaskId = deviceTask.FirstOrDefault()?.Value<int>("Task") ?? 0;
                            int intValue = 0;
                            if (deviceTaskId != 0)
                            {
                                if (string.Equals(deviceTaskBarcode, barcode, StringComparison.Ordinal))
                                {
                                    intValue = 1;
                                }
                                else
                                {
                                    intValue = 2;
                                }
                                //更新正常完成 INTERFACE1  字段 更新是1  异常是2
                                await wmsClient.UpdateInterfaceIoControl(deviceTaskId, intValue.ToString());
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    await commandBus.Notify(nameof(Exception), ErrorEnum.调用WMS接口失败, ex.Message,
                        cancellationToken: cancellationToken);
                }
            }
        }
    }
}
