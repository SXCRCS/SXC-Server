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
