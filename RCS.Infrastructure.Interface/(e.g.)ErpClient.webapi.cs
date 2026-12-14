/*
 * 这是一个例子，描述了对 WMS 调用外部接口的具体实现
 * 所有对与 WMS 调用接口的具体操作，都建议在这个项目中做
 */

using Google.Protobuf.WellKnownTypes;
using Kean.Domain;
using Kean.Domain.Interface.RemoteClients;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database.Repository.Wms;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Net.Http;
using System.Security.Policy;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Interface
{
    // 假设调用目标是 ERP。注意：Kean.Infrastructure.Interface.DependencyInjection 中定义了此类的依赖注入

    public partial class ErpClient(
   IWmsDb database, // 数据库连接
   IConfiguration configuration,
   IWmsClient wmsClient,
   IDeviceService deviceService,
   ILogger<ErpClient> logger
) : Domain.Interface.RemoteClients.IErpClient
    {
        // 构造函数略（根据实际情况注入）


        //// 接口调用的技术实现  例子
        //public async Task CompleteTask(string uid)
        //{
        //    // 调用对方的 WebApi 接口
        //    var httpClient = new HttpClient();
        //    var response = await httpClient.PostAsync("http://xxxxx", new StringContent("json格式的数据，例如：{uid:1}", Encoding.UTF8, "application/json"));
        //    response.EnsureSuccessStatusCode();
        //    var result = await response.Content.ReadAsStringAsync();
        //}

        //public async Task<string> GetMomtoken()
        //{

        //    using (var httpClient = new HttpClient())
        //    {
        //        string url = _configuration["momTokenUrl"];
        //        //return $"{{\r\n\t\"code\":10000,\r\n\t\"data\":{{\r\n\t\t\"expireIn\":7200,\r\n\t\t\"token\":\"eyJ0eXAiOiJKV1QiLCJhbGciOiJIUzI1NiJ9.eyJmdnQiOiJmdnQiLCJleHAiOjE3NjM0Mzc5MDV9.yEDw3bR9xHsy5d6Dun9taOEqF9Q6icLZEYLZNilbBSM\"\r\n\t}},\r\n\t\"message\":\"成功\"\r\n}}";
        //        HttpRequestMessage message = new HttpRequestMessage();
        //        message.RequestUri = new Uri($"{url}?client_id=fvt&client_secret=fvt");
        //        message.Method = HttpMethod.Get;
        //        var content = new StringContent("", System.Text.Encoding.UTF8, "application/json");
        //        message.Content = content;
        //        httpClient.Timeout = new TimeSpan(0, 0, 5); // 5s

        //        var response = await httpClient.SendAsync(message);
        //        string contentResult = await response.Content.ReadAsStringAsync();
        //        return contentResult;
        //    }
        //}


        /// <summary>
        /// Applyin  处理入库申请的接口 测试OK
        /// 3.1入库接口申请
        /// 接口测试5
        /// </summary>
        /// <param name="Unique"></param>
        /// <param name="Data"></param>
        /// <param name="Message"></param>
        /// <param name="Timestamp"></param>
        /// <returns></returns>
        public async Task<string> Applyin(string Unique, object Data, string Message, DateTime Timestamp)
        {
            string whArea = configuration["whArea"];
            //api 调用的接口地址
            string url = configuration["Applyin"];
            //拼接好要发送的串 
            //{
            //    "containerCode": "T0342432",
            //     "startNode": "12023",
            //     "requestType": 1,
            //     "requestTaskType": 1,
            //     "requestHeight": 1,
            //     "weight": 0,
            //      "whArea": "JN1D",
            //     "msgTime": "2024-09-26 17:48:44.207"
            // }
            // $"{{\"containerCode\":{item["Type"]},
            // \"startNode\":\"{item["Warehouse"]}\",
            // \"requestType\":\"{item["Device"]}\",
            // \"requestTaskType\":\"{item["Barcode"]}\",
            // \"requestHeight\":\"{item["Parameter"]}\",
            // \"weight\":\"{item["RequestTHeight"]}\",
            //\"whArea\":\"{item["RequestTHeight"]}\",
            //\"msgTime\":\"{item["RequestTHeight"]}\"
            // }}"
            //取出所有拼接串的值 Message.Value<string>("Unique");
            JToken jmsg;

            if (string.IsNullOrWhiteSpace(Message))
            {
                return "入参异常";
            }
            jmsg = JToken.Parse(Message);

            var strartNode1 = jmsg.Value<string>("Device");
            var plcScanTimeText = jmsg.Value<string>("ScanTime");
            var plcScanTime = DateTime.TryParse(plcScanTimeText, out var parsedScan) ? parsedScan : Timestamp;

            if (Convert.ToInt32(strartNode1) == 12111)
            {
                url = configuration["EmptyApply"];
                try
                {
                    var strwhArea = whArea;
                    var containerSize = "1100*1100";
                    var strartNode = jmsg.Value<string>("Device");
                    var strmsgTime = Timestamp.ToString();

                    var jsonin = $"{{\"whArea\":\"{strwhArea}\",\"endNode\":\"{strartNode}\",\"containerSize\":\"{containerSize}\",\"msgTime\":\"{strmsgTime}\"}}";

                    logger.LogInformation(2, $"空托申请开始{jsonin}");
                    // 调用对方的 WebApi 接口
                    var httpClient = new HttpClient();
                    httpClient.Timeout = TimeSpan.FromSeconds(3);
                    var response = await httpClient.PostAsync(url, new StringContent(jsonin, Encoding.UTF8, "application/json"));
                    //如果接口返回 400、401、404、500 等错误码，直接抛出异常，不让代码继续往下执行
                    response.EnsureSuccessStatusCode();

                    var result = await response.Content.ReadAsStringAsync();


                    //取出返回值，直接操作插入到 IO_Control
                    var jsonObj = string.IsNullOrWhiteSpace(result) ? new JObject() : JObject.Parse(result);
                    logger.LogInformation(2,$"空托申请返回{jsonObj}");
                    if (jsonObj is not { })
                    {
                        return "返回信息为空";
                    }


                    if (Convert.ToInt32(jsonObj["code"]) == 1)
                    {
                        return jsonObj["msg"].ToString();
                    }

                    var data = jsonObj["data"] as JObject ?? new JObject();
                    //CONTROL_ID 自增

                    if (data is { })
                    {
                        return "data返回信息为空";
                    }






                    //cONTROL_TASK_TYPE
                    var cONTROL_TASK_TYPE = data.Value<int?>("taskType") ?? 0;
                    var startDevice = data.Value<string>("startNode")?.Trim();
                    startDevice = startDevice is not null && startDevice.Length >= 6
                        ? $"{startDevice[^2..]:D2}-{startDevice[^4..^2]:D2}-{startDevice[^6..^4]:D2}"
                        : "";
                    var endDevice = data.Value<string>("endNode")?.Trim();
                    var taskId = data.Value<string>("taskId");
                    var barcode = data.Value<string>("containerCode");
                    var level = "100";
                    var batchNo = "-";
                    var materialCode = "-";
                    var materialName= "-";
                    JObject JData = new JObject
                    {
                        ["controlTaskType"] = cONTROL_TASK_TYPE,
                        ["startDevice"] = startDevice,
                        ["endDevice"] = endDevice,
                        ["taskId"] = taskId,
                        ["barcode"] = barcode,
                        ["level"] = level,
                        ["batchNo"] = batchNo,
                        ["materialCode"] = materialCode,
                        ["materialName"] = materialName,
                        ["_scanTime"] = plcScanTime.ToString("yyyy-MM-dd HH:mm:ss"),
                        ["_scanDevice"] = strartNode
                    };
                    if (cONTROL_TASK_TYPE == 0 || string.IsNullOrWhiteSpace(startDevice))
                    {
                        return "CONTROL_TASK_TYPE 或者Device返回信息值为空";
                    }
                  
                        //1入库 2出库 3移库 4 越库
                        var taskId1 = await wmsClient.InsertAMTask(
                                     cONTROL_TASK_TYPE,
                                     1,
                                     endDevice,
                                     JData,
                                     DateTime.Now);
                        var re = taskId1 == 0 ? "插入空托申请任务失败" : string.Empty;
                    logger.LogInformation(2, $"空托申请插入正常任务{re}-{JData}");
                    return re;
                }
                catch (HttpRequestException ex)
                {
                    // 网络/连接/超时/服务器不通 都会进这里
                    return $"请求异常:URL：{url}，错误：{ex.Message[..40]}";
                }
                catch (Exception ex)
                {
                    return $"请求异常：{ex.Message[..40]}";
                }

            }
            else
            {

                try
                {
                    //JToken jmsg;

                    //if (string.IsNullOrWhiteSpace(Message))
                    //{
                    //    return "入参异常";
                    //}
                    //jmsg = JToken.Parse(Message);
                    var strContainerCode = jmsg.Value<string>("Barcode");
                    var strartNode = jmsg.Value<string>("Device");
                    var strequestType = jmsg.Value<string>("Type");
                    var strrequestTaskType = jmsg.Value<string>("Parameter");
                    var strrequestHeight = jmsg.Value<string>("RequestTHeight");//检尺 异常
                    var strweight = jmsg.Value<string>("weight");
                    var containerSize = "1100*1100";
                    var strwhArea = whArea;
                    var strmsgTime = Timestamp.ToString();


                    if (int.TryParse(strrequestHeight, out int size) && size > 2)
                    {
                        url = configuration["exceptionContainerCodeReport"];
                        string errMsg = size switch
                        {
                            39 => "货物超高",
                            40 => "货物左侧超宽",
                            41 => "货物右侧超宽",
                            42 => "货物前超长",
                            43 => "货物后超长"
                        };

                        var jsonin = $"{{\"taskId\":\"{""}\",\"whArea\":\"{strwhArea}\",\"siteNo\":\"{strartNode}\",\"containerCode\":\"{strContainerCode}\",\"containerSize\":\"{containerSize}\",\"msgTime\":\"{strmsgTime}\",\"exceptionMessage\":\"{errMsg}\"}}";
                        logger.LogInformation(2,$"检尺异常上报{jsonin}");
                        var httpClient = new HttpClient();
                        httpClient.Timeout = TimeSpan.FromSeconds(3);
                        var response = await httpClient.PostAsync(url, new StringContent(jsonin, Encoding.UTF8, "application/json"));
                        //如果接口返回 400、401、404、500 等错误码，直接抛出异常，不让代码继续往下执行
                        response.EnsureSuccessStatusCode();

                        var result = await response.Content.ReadAsStringAsync();
                        var jsonObj = string.IsNullOrWhiteSpace(result) ? new JObject() : JObject.Parse(result);
                        logger.LogInformation(2,$"检尺异常上报返回{jsonObj}");
                        if (jsonObj is not { })
                        {
                            return "";
                            //return "返回信息为空";
                        }
                        if (Convert.ToInt32(jsonObj["code"]) == 1)
                        {
                            return "";
                            //return "安迈返回失败";

                        }
                        return "";
                    }
                    else 
                    {
                        #region  正常申请入库 测试ok
                        var jsonin = $"{{\"containerCode\":\"{strContainerCode}\",\"startNode\":\"{strartNode}\",\"requestType\":\"{strequestType}\",\"requestTaskType\":\"{strrequestTaskType}\",\"requestHeight\":\"{strrequestTaskType}\",\"containerSize\":\"{containerSize}\",\"weight\":\"{strweight}\",\"whArea\":\"{strwhArea}\",\"msgTime\":\"{strmsgTime}\"}}";
                        logger.LogInformation(2,$"正常入库申请{jsonin}");
                        // 调用对方的 WebApi 接口
                        var httpClient = new HttpClient();
                        httpClient.Timeout = TimeSpan.FromSeconds(3);
                        var response = await httpClient.PostAsync(url, new StringContent(jsonin, Encoding.UTF8, "application/json"));
                        //如果接口返回 400、401、404、500 等错误码，直接抛出异常，不让代码继续往下执行
                        response.EnsureSuccessStatusCode();

                        var result = await response.Content.ReadAsStringAsync();


                        //取出返回值，直接操作插入到 IO_Control
                        var jsonObj = string.IsNullOrWhiteSpace(result) ? new JObject() : JObject.Parse(result);
                        logger.LogInformation(2,$"正常入库申请返回{jsonObj}");
                        if (jsonObj is not { })
                        {
                            return "返回信息为空";
                        }

                        //增加回退 新松自己退 
                        if (Convert.ToInt32(jsonObj["code"]) == 1)
                        {
                            //特殊减
                            string endError = (Convert.ToInt32(strartNode) - 1).ToString();
                            //插IO_CONTROL  类型是4站台间移库
                            var timeError = DateTime.Now;
                            var dataError = new JObject
                                         {
                                             { "taskId", strartNode },
                                             { "containerCode", "1111111" },
                                             { "priority", "10" },
                                             { "startNode", strartNode },
                                             { "endNode", endError },
                                             { "batchNo", "mmb" },
                                             { "materialCode", "mmb" },
                                             { "materialName", "mmb" },
                                             { "_scanTime", plcScanTime.ToString("yyyy-MM-dd HH:mm:ss") },
                                             { "_scanDevice", strartNode }
                                         };


                            //1入库 2出库 3移库 4 越库
                            var errorCount = await wmsClient.InsertAMTask(
                                         4,
                                         1,
                                         strartNode,
                                         dataError,
                                        timeError);
                            logger.LogInformation(2,$"ApplyIn接口入库申请返回异常回退信息{jsonObj["msg"].ToString()}");
                            return errorCount != 0 ? string.Empty:"回退任务异常";
                        }




                        var data = jsonObj["data"] as JObject ?? new JObject();
                        //CONTROL_ID 自增

                        if (data is not{ })
                        {
                            return "data返回信息为空";
                        }

                        //cONTROL_TASK_TYPE
                        var cONTROL_TASK_TYPE = data.Value<int?>("taskType") ?? 0;
                        var Device = data.Value<string>("startNode")?.Trim();


                        if (cONTROL_TASK_TYPE == 0 || string.IsNullOrWhiteSpace(Device))
                        {
                            return "CONTROL_TASK_TYPE 或者Device返回信息值为空";
                        }
                        var endDevice = data.Value<string>("endNode")?.Trim();
                        string endD2 = endDevice is not null && endDevice.Length >= 6
                            ? $"{int.Parse(endDevice[^2..]):D2}-{int.Parse(endDevice[^4..^2]):D2}-{int.Parse(endDevice[^6..^4]):D2}"
                            : "";

                        data["endNode"] = endD2;
                        data["_scanTime"] = plcScanTime.ToString("yyyy-MM-dd HH:mm:ss");
                        data["_scanDevice"] = strartNode;
                        //安迈下重复任务号
                        //var MANAGE_ID = data.Value<string>("taskId");
                        //var counSBAM = await wmsClient.GetManageID(MANAGE_ID);
                        //var taskId = 1;
                        //if (counSBAM ==0)
                        //{
                            //1入库 2出库 3移库 4 越库
                          var  taskId = await wmsClient.InsertAMTask(
                                         cONTROL_TASK_TYPE,
                                         1,
                                         Device,
                                         data,
                                         data.Value<DateTime>("msgTime"));

                        //}
                        //else
                        //{
                        //    //特殊减
                        //    string endError = (Convert.ToInt32(strartNode) - 1).ToString();
                        //    //插IO_CONTROL  类型是4站台间移库
                        //    var timeError = DateTime.Now;
                        //    var dataError = new JObject
                        //                 {
                        //                     { "taskId", strartNode },
                        //                     { "containerCode", "1111111" },
                        //                     { "priority", "10" },
                        //                     { "startNode", strartNode },
                        //                     { "endNode", endError },
                        //                     { "batchNo", "mmb" },
                        //                     { "materialCode", "mmb" },
                        //                     { "materialName", "mmb" }
                        //                 };


                        //    //1入库 2出库 3移库 4 越库
                        //    var errorCount = await wmsClient.InsertAMTask(
                        //                 4,
                        //                 1,
                        //                 strartNode,
                        //                 dataError,
                        //                timeError);
                        //    logger.LogInformation(2, $"ApplyIn接口入库申请任务重复下发{MANAGE_ID}DSB");
                        //    return errorCount != 0 ? string.Empty : "回退任务异常";
                        //}


                        var re = taskId == 0 ? "插入任务失败" : string.Empty;
                        logger.LogInformation(2, $"正常任务返回{re}-安迈插入的任务：{data.ToString()}");
                        return re;
                        #endregion

                    }
                }
                catch (HttpRequestException ex)
                {
                    logger.LogInformation(2, $"ApplyIn接口返回异常{ex.Message[..40]}");
                    // 网络/连接/超时/服务器不通 都会进这里
                    return $"请求异常:URL：{url}，错误：{ex.Message[..40]}";
                }
                catch (Exception ex)
                {
                    logger.LogInformation(2, $"ApplyIn接口返回异常{ex.Message[..40]}");
                    return $"请求异常：{ex.Message[..40]}";
                }
            }



          
        }



        /// <summary>
        /// 3.16WCS站台模式更新上报
        /// </summary>
        /// <param name="Unique"></param>
        /// <param name="Data"></param>
        /// <param name="Message"></param>
        /// <param name="Timestamp"></param>
        /// <returns></returns>
        public async Task<string> UpdateStationModelReport(string Unique, object Data, string Message, DateTime Timestamp)
        {
            string url = configuration["UpdateStationModelReport"];

            try
            {
                var strwhArea = Unique;
                var stationNode = Data.ToString();
                var inOutModel = Convert.ToInt32(Message);
              

                var jsonin = $"{{\"whArea\":\"{strwhArea}\",\"stationNode\":\"{stationNode}\",\"inOutModel\":\"{inOutModel}\",\"pickAndUpModel\":\"{0}\"}}";
                logger.LogInformation(2, $"调用安迈接口站台模式上报【JSON】:{jsonin}");
                // 调用对方的 WebApi 接口
                var httpClient = new HttpClient();
                httpClient.Timeout = TimeSpan.FromSeconds(3);
                var response = await httpClient.PostAsync(url, new StringContent(jsonin, Encoding.UTF8, "application/json"));
                //如果接口返回 400、401、404、500 等错误码，直接抛出异常，不让代码继续往下执行
                response.EnsureSuccessStatusCode();

                var result = await response.Content.ReadAsStringAsync();
                var jsonObj = string.IsNullOrWhiteSpace(result) ? new JObject() : JObject.Parse(result);
                logger.LogInformation(2, $"调用安迈接口站台模式上报返回【JSON】:{jsonObj}");
                if (jsonObj is not { })
                {
                    return "返回信息为空";
                }
                return "SBX";
            }
            catch (HttpRequestException ex)
            {
                logger.LogInformation(2, $"调用安迈接口站台模式上报返回异常:{ex.Message[..40]}");
                // 网络/连接/超时/服务器不通 都会进这里
                return $"请求异常:URL：{url}，错误：{ex.Message[..40]}";
            }
            catch (Exception ex)
            {
                logger.LogInformation(2, $"调用安迈接口站台模式上报返回异常:{ex.Message[..40]}");
                return $"请求异常：{ex.Message[..40]}";
            }



        }








        /// <summary>
        /// 3.22接口 每次入库四向车取货的时候 调用安迈 3.22接口询问终点 更新
        /// </summary>
        /// <param name="Unique"></param>
        /// <param name="Data"></param>
        /// <param name="Message"></param>
        /// <param name="Timestamp"></param>
        /// <returns></returns>
        public async Task<string> ApplyUpdate(string Unique, object Data, string Message, DateTime Timestamp)
        {
            string whArea = configuration["whArea"];
            string url = configuration["ApplyUpdate"];
            try
            {
                //var jmsg = string.IsNullOrWhiteSpace(Message) ? "入参异常" : JToken.Parse(Message);
                JToken jmsg;

                if (string.IsNullOrWhiteSpace(Message))
                {
                    return "入参异常";
                }
                jmsg = JToken.Parse(Message);
                var strContainerCode = jmsg.Value<string>("Barcode");
                var strartNode = jmsg.Value<string>("Device");
                var strequestType = jmsg.Value<string>("Type");
                var taskId = jmsg.Value<string>("weight");
                var locationGroup = jmsg.Value<string>("size"); //第一次下的终点任务
                //var strwhArea = jmsg.Value<string>("Warehouse");
                var strwhArea = whArea;
                var strmsgTime = Timestamp.ToString();


                //var jsonin = $"{{\"taskId\":\"{taskId}\",\"locationGroup\":\"{""}\",\"whArea\":\"{whArea}\",\"msgTime\":\"{strmsgTime}\"}}";
                var jsonin = $"{{\"taskId\":\"{taskId}\",\"whArea\":\"{whArea}\"}}";

                logger.LogInformation(2, $"申请选点{jsonin}");

                // 调用对方的 WebApi 接口
                var httpClient = new HttpClient();
                //httpClient.Timeout = TimeSpan.FromSeconds(10);
                var response = await httpClient.PostAsync(url, new StringContent(jsonin, Encoding.UTF8, "application/json"));

                //如果接口返回 400、401、404、500 等错误码，直接抛出异常，不让代码继续往下执行
                response.EnsureSuccessStatusCode();


                var result = await response.Content.ReadAsStringAsync();
                //取出返回值，直接操作插入到 IO_Control
                var jsonObj = string.IsNullOrWhiteSpace(result) ? new JObject() : JObject.Parse(result);

                logger.LogInformation(2, $"申请选点反馈{jsonObj}");


                if (jsonObj is not { })
                {
                    return "返回信息为空";
                }
                if (Convert.ToInt32(jsonObj["code"]) == 1)
                {
                    logger.LogInformation(1,$"申请选点接口异常ApplyUpdate{jsonObj["msg"].ToString()}");
                    return jsonObj["msg"].ToString();
                }

                var data = jsonObj["data"] as JObject ?? new JObject();

                if (data is not { })
                {
                    return "data返回信息为空";
                }

                //cONTROL_TASK_TYPE
                var retaskId = data.Value<string>("taskId") ;
                var repointCode = data.Value<string>("pointCode")?.Trim();
                

                if (string.IsNullOrWhiteSpace(retaskId) || string.IsNullOrWhiteSpace(repointCode))
                {
                    return "retaskId 或者repointCode返回信息值为空";
                }
                //用返回值修改当前任务的终点   查出大任务号  再用大任务号查出
                string endD2 = repointCode is not null && repointCode.Length >= 6
                           ? $"{int.Parse(repointCode[^2..]):D2}-{int.Parse(repointCode[^4..^2]):D2}-{int.Parse(repointCode[^6..^4]):D2}"
                           : "";
                var reJobject =  await  wmsClient.GetTaskByManageId(retaskId);
                var taskGroup = reJobject.Value<int>("Id");
                var resUpdateApply = await deviceService.updateDeviceTaskDestiation(taskGroup, endD2);


                if (resUpdateApply)
                {
                    logger.LogInformation(2, $"申请选点接口返回点位ApplyUpdate1***终点***{endD2}*****安迈ID***{taskGroup}***siasun申请内容**{jmsg}");
                }
               

                var re = !resUpdateApply ? "ApplyUpdate接口修改终点失败" : string.Empty;
                logger.LogInformation(2, $"申请选点接口返回点位ApplyUpdate2***终点***{endD2}*****安迈ID***{taskGroup}***siasun申请内容**{jmsg}****返回****{re}");
                return re;
            }
            catch (HttpRequestException ex)
            {
                logger.LogInformation(2, $"申请选点反馈异常{ex.Message[..40]}");
                // 网络/连接/超时/服务器不通 都会进这里
                return $"请求异常:URL：{url}，错误：{ex.Message[..40]}";
            }
            catch (Exception ex)
            {
                logger.LogInformation(2, $"申请选点反馈异常{ex.Message[..40]}");
                return $"请求异常：{ex.Message[..40]}";
            }
        }



        /// <summary>
        /// 3.3 任务执行状态上报
        /// Update KUn 3.0
        /// </summary>
        /// <param name="Unique"></param>
        /// <param name="Data"></param>
        /// <param name="Message"></param>
        /// <param name="Timestamp"></param>
        /// <returns></returns>
        public async Task<string> upStatus(string Unique, object Data, string Message, DateTime Timestamp)
        {
            string url = configuration["upStatus"];
            try
            {
                //taskId   => WmsId
                //taskStatus   => strStatus
                //startSpaceCode => Original
                //endSpaceCode => Destination
                //sendAgv => 1
                //reportTime => Time   datatime.now
                JToken jmsg;
                if (string.IsNullOrWhiteSpace(Message))
                {
                    return "入参异常";
                }
                jmsg = JToken.Parse(Message);
                //var taskId = jmsg.Value<string>("taskId");
                //var taskStatus = jmsg.Value<string>("taskStatus");
                //var startSpaceCode = jmsg.Value<string>("startSpaceCode");
                //var endSpaceCode = jmsg.Value<string>("endSpaceCode");
                //var sendAgv = jmsg.Value<string>("sendAgv"); 
                //var reportTime = jmsg.Value<string>("reportTime");
                //var strmsgTime = Timestamp.ToString();

                logger.LogInformation(2, $"上报状态{jmsg}");

                // 调用对方的 WebApi 接口
                var httpClient = new HttpClient();
                //httpClient.Timeout = TimeSpan.FromSeconds(10);
                var response = await httpClient.PostAsync(url, new StringContent(Message, Encoding.UTF8, "application/json"));
                //如果接口返回 400、401、404、500 等错误码，直接抛出异常，不让代码继续往下执行
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadAsStringAsync();
                //取出返回值，直接操作插入到 IO_Control
                var jsonObj = string.IsNullOrWhiteSpace(result) ? new JObject() : JObject.Parse(result);

                logger.LogInformation(2, $"上报状态返回{jmsg}");

                if (jsonObj is not { })
                {
                    return "返回信息为空";
                }
                if (Convert.ToInt32(jsonObj["code"]) == 1)
                {
                    return jsonObj["msg"].ToString();
                }
                else
                {
                    return "";
                }
            }
            catch (HttpRequestException ex)
            {
                logger.LogInformation(2, $"上报状态异常{ex.Message[..40]}");
                // 网络/连接/超时/服务器不通 都会进这里
                return $"请求异常:URL：{url}，错误：{ex.Message[..40]}";
            }
            catch (Exception ex)
            {
                logger.LogInformation(2, $"上报状态异常{ex.Message[..40]}");
                return $"请求异常：{ex.Message[..40]}";
            }


        }





        public async Task<string> upTime(object Data, DateTime Timestamp)
        {
            string url = configuration["upTime"];

            try
            {
                //areaCode = "H1",
                //taskId = item.Value<string>("WmsId"),
                //devType = "3",
                //devNum = item.Value<string>("Remark"),
                //startTime = item.Value<string>("Time"),
                //endTime = item.Value<string>("CONTROL_END_TIME"),
                //msgTime = DateTime.Now.ToString()
                JToken jmsg;
                if (string.IsNullOrWhiteSpace(Data.ToString()))
                {
                    return "入参异常";
                }
                jmsg = JToken.Parse(Data.ToString());


                logger.LogInformation(2, $"上报时间{jmsg}");
                // 调用对方的 WebApi 接口
                var httpClient = new HttpClient();
                //httpClient.Timeout = TimeSpan.FromSeconds(10);
                var response = await httpClient.PostAsync(url, new StringContent(Data.ToString(), Encoding.UTF8, "application/json"));
                //如果接口返回 400、401、404、500 等错误码，直接抛出异常，不让代码继续往下执行
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadAsStringAsync();
                //取出返回值，直接操作插入到 IO_Control
                var jsonObj = string.IsNullOrWhiteSpace(result) ? new JObject() : JObject.Parse(result);
                logger.LogInformation(2, $"上报时间反馈{jsonObj}");

                if (jsonObj is not { })
                {
                    return "返回信息为空";
                }
                if (Convert.ToInt32(jsonObj["code"]) == 1)
                {
                    return jsonObj["msg"].ToString();
                }
                else
                {
                    return "";
                }
            }
            catch (HttpRequestException ex)
            {
                logger.LogInformation(2, $"上报时间反馈异常{ex.Message[..40]}");
                // 网络/连接/超时/服务器不通 都会进这里
                return $"请求异常:URL：{url}，错误：{ex.Message[..40]}";
            }
            catch (Exception ex)
            {
                logger.LogInformation(2, $"上报时间反馈异常{ex.Message[..40]}");
                return $"请求异常：{ex.Message[..40]}";
            }

        }

        //可用设备清单上报
        public async Task<string> getDevDetail(object Data)
        {
            string url = configuration["getDevDetail"];

            try
            {
                //areaCode
                //dvTotal
                //msgTime
                //devDetail
                //devNum
                //devType
                JToken jmsg;
                if (string.IsNullOrWhiteSpace(Data.ToString()))
                {
                    return "入参异常";
                }
                jmsg = JToken.Parse(Data.ToString());

                logger.LogInformation(2, $"可用设备清单上报{jmsg}");

                // 调用对方的 WebApi 接口
                var httpClient = new HttpClient();
                //httpClient.Timeout = TimeSpan.FromSeconds(10);
                var response = await httpClient.PostAsync(url, new StringContent(Data.ToString(), Encoding.UTF8, "application/json"));
                //如果接口返回 400、401、404、500 等错误码，直接抛出异常，不让代码继续往下执行
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadAsStringAsync();
                //取出返回值，直接操作插入到 IO_Control
                var jsonObj = string.IsNullOrWhiteSpace(result) ? new JObject() : JObject.Parse(result);
                logger.LogInformation(2, $"可用设备清单上报反馈{jmsg}");

                if (jsonObj is not { })
                {
                    return "返回信息为空";
                }
                if (Convert.ToInt32(jsonObj["code"]) == 1)
                {
                    return jsonObj["msg"].ToString();
                }
                else
                {
                    return "";
                }
            }
            catch (HttpRequestException ex)
            {
                logger.LogInformation(2, $"可用设备清单上报反馈异常{ex.Message[..40]}");
                // 网络/连接/超时/服务器不通 都会进这里
                return $"请求异常:URL：{url}，错误：{ex.Message[..40]}";
            }
            catch (Exception ex)
            {
                logger.LogInformation(2, $"可用设备清单上报反馈异常{ex.Message[..40]}");
                return $"请求异常：{ex.Message[..40]}";
            }
        }
    }
}
