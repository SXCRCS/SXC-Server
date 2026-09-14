using Azure;
using Elastic.CommonSchema;
using Kean.Application.Command.Interfaces;
using Kean.Domain;
using Kean.Domain.Device.Commands;
using Kean.Infrastructure.Hangfire;
using Kean.Infrastructure.Repository;
using Kean.Infrastructure.Utilities;
using Kean.Presentation.Rest.Controllers.Public;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Serilog.Core;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// WCS  上报任务状态接口 3.3
    /// Update KUn 3.0 
    /// </summary>
    public class WcsReportStatus(
        IInterfaceService interfaceService, // 接口服务
        INotification notification ,       // 总线通知
        ILogger<WcsReportStatus> logger,
        IConfiguration configuration
    ) : IRecurringJob
    {
        private static readonly ConcurrentQueue<JObject> _taskQueue = new();
        /*
         * 实现 Kean.Infrastructure.Hangfire.IRecurringJob.Execute 方法
         */
        [DisallowConcurrentExecution]
        public async Task Execute()
        {
            //这个是去到  Application 应用层（业务编排） 
            //取出接口的JSON 

            try
            {
                var updateStatusJOB = (await interfaceService.Output("WCS", "ReportStatusQuery", null, null, null, false)).Response as JArray;
                if (updateStatusJOB is { })
                {
                    //JArray arrayData = JArray.FromObject(updateStatusJOB);
                    JArray arrayData = updateStatusJOB;

                    if ( arrayData.Count > 0)
                    {
                        foreach (JObject task in arrayData)
                        {
                            bool exists = _taskQueue.Any(q => JToken.DeepEquals(q, task));
                            if (!exists)
                            {
                                _taskQueue.Enqueue(task);
                            }
                        }
                    }
                }
                while (_taskQueue.TryDequeue(out var currentTask))
                {
                    await ProcessTask(currentTask);
                }
            }
            catch (Exception ex)
            {
                logger.LogInformation($"上报状态接口异常WcsReportStatus**{ex.Message.ToString()}");
                //return;

            }



            #region

            //if ((await interfaceService.Output("WCS", "ReportStatusQuery", null, null, null, false)).Response is JArray array && array.Count > 0)
            //{
            //    foreach (var item in array)
            //    {
            //        //对应安迈的关系
            //        // siasun  7 获取   anmai 8接收成功
            //        // siasun  10 执行   anmai 1 任务开始
            //        // siasun  11 车执行   anmai 7 已经取货
            //        // siasun  12 车完成   anmai 1 任务开始
            //        // siasun  999 任务完成   anmai 2 任务结束
            //        // siasun  999 任务完成   anmai 9 任务异常结束
            //        int strStatus = Convert.ToInt32(item["Status"]) switch
            //        {
            //            7 => 8,
            //            10 => 1,
            //            11 => 7,
            //            12 => 1,
            //            999 => 2,
            //            _ => 0
            //        };
            //        //任务完成时候  出库任务要特殊校验  其他直接调接口更新状态 没更新成功当前任务就一直不执行
            //        if (strStatus == 2 && Convert.ToInt32(item["Type"]) == 2 && (String.IsNullOrWhiteSpace(item["INTERFACE1"].ToString()) || item["INTERFACE1"].ToString() == "0"))
            //        {
            //            return;
            //        }
            //        else if (strStatus == 2 && Convert.ToInt32(item["Type"]) == 2 && (!String.IsNullOrWhiteSpace(item["INTERFACE1"].ToString()) && item["INTERFACE1"].ToString() == "2"))
            //        {
            //            strStatus = 9;//异常完成
            //        }

            //        //调接口更新状态， 判断前序状态跟当前一样不  不一样更新，更新同时更新前序状态

            //        var upStatus = Convert.ToInt32(item["Status"]);
            //        var upPreStatus = Convert.ToInt32(item["PreStatus"]);
            //        //状态不相同 就上报状态给 anmai  Output 触发同步的 Output
            //        //taskId   => WmsId
            //        //taskStatus   => strStatus
            //        //startSpaceCode => Original
            //        //endSpaceCode => Destination
            //        //sendAgv => 1
            //        //reportTime => Time   datatime.now

            //        if (upStatus != upPreStatus)
            //        {
            //            var taskId = item.Value<string>("WmsId");
            //            object obj = new
            //            {
            //                TaskId = taskId,
            //                taskStatus = strStatus,
            //                StartSpaceCode = item.Value<string>("Original"),
            //                EndSpaceCode = item.Value<string>("Destination"),
            //                SendAgv = "1",
            //                ReportTime = item.Value<string>("Time")
            //            };
            //            string jsonStr = System.Text.Json.JsonSerializer.Serialize(obj);
            //            var strRes = (await interfaceService.Output("WCS", "upStatus", taskId, jsonStr, obj, false)).Response as string;
            //            if (string.IsNullOrWhiteSpace(strRes))
            //            {
            //                //如果是异常完成 需要把数据插入到IO_CONTROL_HIS
            //                //插入HIS 
            //                if (strStatus == 2)
            //                {
            //                    //查询出IO_CONTROL 所有数据
            //                    var arrayHis = (await interfaceService.Output("WCS", "GetControlHis", taskId, null, null, false)).Response as JArray;
            //                    foreach (var itemArray in arrayHis)
            //                    {
            //                        await interfaceService.Output("WCS", "InsertControlHis", null, null, itemArray, false);
            //                    }
            //                }

            //                //返回成功了  更新 PreStatus   如果是 strStatus 是 9或者2  直接完成 删除当前行
            //                if (strStatus == 9 || strStatus == 2)
            //                {
            //                    await interfaceService.Output("WCS", "IOControlDelete", taskId, null, null, false);
            //                }
            //                else
            //                {
            //                    await interfaceService.Output("WCS", "IOControlUpdate", taskId, null, upStatus.ToString(), false);
            //                }
            //            }
            //        }
            //    }
            //}
            #endregion


        }


        private async Task ProcessTask(JObject item)
        {

            try
            {
                //var a = item["Status"];
                string whArea = configuration["whArea"];
                var intStatusTempValue = item.Value<int>("Status").ToString()??"0";
                var intPreStatusTempValue = item.Value<int>("PreStatus").ToString()??"0";
                //对应安迈的关系
                // siasun  7 获取   anmai 8接收成功
                // siasun  10 执行   anmai 1 任务开始
                // siasun  11 车执行   anmai 1 已经取货
                // siasun  12 车完成   anmai 7 车返货成功
                // siasun  999 任务完成   anmai 2 任务结束
                // siasun  999 任务完成   anmai 9 任务异常结束
                //int strStatus = Convert.ToInt32(item["Status"]) switch
                //{
                //    7 => 8,
                //    10 => 1,
                //    11 => 7,
                //    12 => 1,
                //    999 => 2,
                //    _ => 0
                //};
                int strStatus = Convert.ToInt32(intStatusTempValue) switch
                {
                    7 => 8,
                    10 => 1,
                    11 => 1,
                    12 => 7,
                    999 => 2,
                    900 => 66,
                    _ => 0
                };
                var strControlId = item["Id"].ToString();
                var strAnmaiID = item["WmsId"].ToString();
                var strBarcode = item["Barcode"].ToString();
                var strOriginal = item["Original"].ToString();
                var strDestination = item["Destination"].ToString();
                var strBeginTime = item["Time"].ToString();
                //Update KUn 4.0 接口调试新增
                if ((strStatus == 2 || strStatus == 66) && ( Convert.ToInt32(item["Type"]) == 4 || Convert.ToInt32(item["Type"]) == 5 ))
                {
                    logger.LogInformation(2, $"删除IO_CONTROL表中WCS自己任务{strControlId}**安迈ID{strAnmaiID}***托盘条码***{strBarcode}***起点***{strOriginal}***终点***{strDestination}***任务开始时间***{strBeginTime}");
                    await interfaceService.Output("WMS", "DeleteIO", null, null, strControlId, false);
                    return;
                }

                if (strStatus == 66 &&Convert.ToInt32(item["Type"]) == 1 )
                {
                    logger.LogInformation(2, $" 人工删除IO_CONTROL表中WCS{strControlId}**安迈ID{strAnmaiID}***托盘条码***{strBarcode}***起点***{strOriginal}***终点***{strDestination}***任务开始时间***{strBeginTime}");
                    await interfaceService.Output("WMS", "DeleteIO", null, null, strControlId, false);
                    return;
                }

                //任务完成时候  出库任务要特殊校验  其他直接调接口更新状态 没更新成功当前任务就一直不执行
                if (strStatus == 2 && Convert.ToInt32(item["Type"]) == 2 && (String.IsNullOrWhiteSpace(item["INTERFACE1"].ToString()) || item["INTERFACE1"].ToString() == "0"))
                {
                    return;
                }
                else if (strStatus == 2 && Convert.ToInt32(item["Type"]) == 2 && (!String.IsNullOrWhiteSpace(item["INTERFACE1"].ToString()) && item["INTERFACE1"].ToString() == "2"))
                {
                    strStatus = 9;//异常完成
                }

                //调接口更新状态， 判断前序状态跟当前一样不  不一样更新，更新同时更新前序状态
                //var upStatus = Convert.ToInt32(item["Status"]);
                var upStatus = intStatusTempValue == null ? 0 : Convert.ToInt32(intStatusTempValue);
                //var upPreStatus = Convert.ToInt32(item["PreStatus"]);
                //var upPreStatus = item["PreStatus"] == null ? 0 : Convert.ToInt32(item["PreStatus"].ToString());
                var upPreStatus = intPreStatusTempValue == null ? 0 : Convert.ToInt32(intPreStatusTempValue);
                //状态不相同 就上报状态给 anmai  Output 触发同步的 Output
                //taskId   => WmsId
                //taskStatus   => strStatus
                //startSpaceCode => Original
                //endSpaceCode => Destination
                //sendAgv => 1
                //reportTime => Time   datatime.now

                if (upStatus != upPreStatus)
                {
                    var StartSpaceCode = item.Value<string>("Original");
                    var EndSpaceCode = item.Value<string>("Destination");
                    var taskIdt = item.Value<string>("WmsId");
                    if (Convert.ToInt32(item["Type"]) == 1)
                    {
                      
                        var pinJie = whArea +$"{EndSpaceCode.Substring(1,1)}A{EndSpaceCode.Substring(6):D2}{EndSpaceCode.Substring(3,2):D2}{EndSpaceCode.Substring(0,2):D2}";
                        EndSpaceCode = pinJie;
                    }
                    else if (Convert.ToInt32(item["Type"]) == 2)
                    {
                        var pinJie = whArea + $"{StartSpaceCode.Substring(1,1)}A{StartSpaceCode.Substring(6):D2}{StartSpaceCode.Substring(3,2):D2}{StartSpaceCode.Substring(0, 2):D2}";
                        StartSpaceCode = pinJie;
                    }
                    else if (Convert.ToInt32(item["Type"]) == 3)
                    {
                        var pinJie1 = whArea + $"{StartSpaceCode.Substring(1,1)}A{StartSpaceCode.Substring(6):D2}{StartSpaceCode.Substring(3,2):D2}{StartSpaceCode.Substring(0, 2):D2}";
                        StartSpaceCode = pinJie1;
                        var pinJie = whArea + $"{EndSpaceCode.Substring(1,1)}A{EndSpaceCode.Substring(6):D2}{EndSpaceCode.Substring(3,2):D2}{EndSpaceCode.Substring(0, 2):D2}";
                        EndSpaceCode = pinJie;
                    }
                    else
                    {

                        if ( strStatus == 2 || strStatus == 66)
                        {
                            await interfaceService.Output("WMS", "DeleteIO", null, null, strControlId, false);
                            logger.LogInformation(2, $"人工删除IO_CONTROL表中WCS自己任务{strControlId}**安迈ID{strAnmaiID}***托盘条码***{strBarcode}***起点***{strOriginal}***终点***{strDestination}***任务开始时间***{strBeginTime}");
                        }
                        return;
                    }

                        //StartSpaceCode = item.Value<string>("Original");
                        //EndSpaceCode = item.Value<string>("Destination");
                        //ReportTime = item.Value<string>("Time")
                        object obj = new
                        {
                            taskId = taskIdt,
                            taskStatus = strStatus.ToString(),
                            sendAgv = "1",
                            endSpaceCode = EndSpaceCode,
                            startSpaceCode = StartSpaceCode,
                            reportTime = item.Value<string>("Time")
                        };
                    string jsonStr = System.Text.Json.JsonSerializer.Serialize(obj);
                    var strRes = (await interfaceService.Output("WCS", "upStatus", taskIdt, jsonStr, obj, false)).Response as string;
                    if (string.IsNullOrWhiteSpace(strRes))
                    {
                        //如果是异常完成 需要把数据插入到IO_CONTROL_HIS
                        //插入HIS 
                        if (strStatus == 9)
                        {
                            //查询出IO_CONTROL 所有数据
                            var arrayHis = (await interfaceService.Output("WCS", "GetControlHis", taskIdt, null, strControlId, false)).Response ;
                            JArray jArray  = new JArray(arrayHis); 

                             //var arrayHis3 = (await interfaceService.Output("WCS", "GetControlHis", taskIdt, null, null, false)).Response as JArray;
                            foreach (var itemArray in jArray)
                            {
                                logger.LogInformation(2, $"更新异常完成任务的任务列表,任务号{taskIdt}");
                                await interfaceService.Output("WCS", "InsertControlHis", null, null, itemArray, false);
                            }
                        }




                        bool iftrue =false;

                        //返回成功了  更新 PreStatus   如果是 strStatus 是 9或者2  直接完成 删除当前行
                        if (strStatus == 9 || strStatus == 2)
                        {
                            await interfaceService.Output("WCS", "IOControlDelete", taskIdt, null, strControlId, false);

                            iftrue = true;
                        }
                        else
                        {
                            await interfaceService.Output("WCS", "IOControlUpdate", taskIdt, null, upStatus.ToString(), false);
                            iftrue = true;
                        }

                        // //controlremark
                        //areaCode 写死 
                        //taskId   mgid
                        // devType  2 
                        //devNum 
                        //startTime CONTROL_BEGIN_TIME
                        //endTime CONTROL_END_TIME
                        //msgTime  datetime.now
                        //上述信息拼接个串
                        if (iftrue)
                        {
                            var endTimet = item.Value<string>("CONTROL_END_TIME");
                            if (endTimet!=null)
                            {
                                var dendTime = DateTime.Parse(endTimet).ToString("yyyy-MM-dd HH:mm:ss");
                                var sttime = item.Value<string>("Time");
                                var dsttime = DateTime.Parse(sttime).ToString("yyyy-MM-dd HH:mm:ss");

                                object jO = new
                                {
                                    areaCode = "H1",
                                    taskId = item.Value<string>("WmsId"),
                                    devType = "2",
                                    devNum = item.Value<string>("Remark"),
                                    startTime = dsttime,
                                    endTime = dendTime,
                                    msgTime = DateTime.Now.ToString()
                                };
                                await interfaceService.Output("WCS", "upTime", null, null, jO, false);
                            }
                        }
                        


                    }

                }
            }
            catch (Exception ex)
            {
                logger.LogInformation($"上报状态接口业务处理异常WcsReportStatus**{ex.Message.ToString()}");
            }



        }





    }
}
