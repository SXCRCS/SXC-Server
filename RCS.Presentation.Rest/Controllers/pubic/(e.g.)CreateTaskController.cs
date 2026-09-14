/*
 * 这是一个例子，表示对外发布 WebApi 接口，路径为 http://xxxxx/public/...
 */

using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Kean.Domain.Device.algorithmKUn;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Utilities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers.Public
{
    [ApiController, Route("api/wcs")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class CreateTaskController :ControllerBase
    {
        private readonly ILogger<CreateTaskController> _logger;
        private readonly IInterfaceService _interfaceService;
        private readonly ICommandBus _commandBus;
        private readonly Application.Command.Interfaces.IDeviceService _deviceCommandService;
        private readonly Kean.Domain.Shared.IDeviceService _sdeviceCommandService;
        private readonly IConfiguration _configuration;

        private static readonly RateLimiter _rateLimiter = new RateLimiter(100);

        // 根据实际情况依赖注入  Application.Command.Interfaces.
        public CreateTaskController(
            ILogger<CreateTaskController> logger,
            IInterfaceService interfaceService,
            ICommandBus commandBus,
            Application.Command.Interfaces.IDeviceService deviceCommandService,
            Kean.Domain.Shared.IDeviceService sdeviceCommandService,
            IConfiguration configuration
           )
        {
            _logger = logger;
            _interfaceService = interfaceService;
            _commandBus = commandBus;
            _deviceCommandService = deviceCommandService;
            _sdeviceCommandService = sdeviceCommandService;
            _configuration = configuration;
        }






        /// <summary>
        /// 测试
        /// </summary>
        /// <returns></returns>
        [HttpPost("id"), Anonymous]
        public string Test() => "ok";


        /// <summary>
        /// 任务防重复锁
        /// </summary>
        private static readonly ConcurrentDictionary<string, bool> _processing = new();
        /// <summary>
        /// 3.2任务接收 [FromBody] string json
        /// </summary>
        /// <param name="json"></param>
        /// <returns></returns>
        [HttpPost("thirdParty/receiveWmsTask"), Anonymous]
        public async Task<string> CreateTask([FromBody] JToken body)
        {
            string json = body.ToString(Formatting.None);
            string whArea = _configuration["whArea"];
            var msg = string.Empty;
            if (!_rateLimiter.TryAcquire())
            {
                _logger.LogInformation(2, "CreateTask累了别叫了"); ;
                return JsonConvert.SerializeObject(new ReceiveModelReturn
                {
                    code = 1,
                    msg = "活满了，请稍后重试"
                });
            }


            _logger.LogInformation(2,$"anmai 调用除了下发任务接口(出库入库),对应内容:{body.ToString(Formatting.Indented)}");
            //查询下当前任务列表总数量   除去入库任务的其他任务的总数量  如果 是没执行的 限制个数量
           //  实现效果 15个任务 15个任务插入
            var selectTask = (await _interfaceService.Output("WCS", "GetTasksWhichWaiting", null, null, null, false)).Response as JArray;
            if (selectTask is  { }&& selectTask?.Count > 15)
            {
                return JsonConvert.SerializeObject(new ReceiveModelReturn
                {
                    code = 1,
                    msg = "流程控制部分任务数获取"
                });
            }

            // 配置：支持小驼峰
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true, // 忽略大小写匹配
                AllowTrailingCommas = true        // 允许末尾逗号 写多了
            };
            ReceiveModel rm = System.Text.Json.JsonSerializer.Deserialize<ReceiveModel>(json, options);
            var priority = rm.priority;
            foreach (Tasks task in rm.tasks ?? Array.Empty<Tasks>())
            {
               var fieldsToValidate = new (string FieldName, object Value)[]
               {
                   (nameof(task.taskType), task.taskType),
                   (nameof(task.taskId), task.taskId),
                   (nameof(task.containerCode), task.containerCode),
                   (nameof(task.startNode), task.startNode),
                   (nameof(task.endNode), task.endNode),
                   (nameof(task.batchNo), task.batchNo),
                   (nameof(task.materialCode), task.materialCode),
                   (nameof(task.materialName), task.materialName),
               };

                bool isValid = true;
             
                foreach (var field in fieldsToValidate)
                {
                    if (field.Value == null
                        || (field.Value is string str && string.IsNullOrEmpty(str)))
                    {
                        //await _commandBus.Notify(field.FieldName, $"字段 {field.FieldName} 不能为空");
                        msg = $"字段 {field.FieldName} 不能为空";
                        isValid = false;
                    }
                }

                if (!isValid)
                {
                    return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = msg });
                }

                if (!string.Equals(task.whArea, whArea))
                {
                    msg = $"库区 {task.whArea}匹配异常";
                    return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = msg });
                }


                if (task.taskType == 2 && !"12101,12106,12201,12206".Contains(task.endNode))
                {
                    msg = $"终点站台 {task.endNode}不存在";
                    return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = msg });
                }       

                //判断下当前任务在当前任务列表中有么有  有就不在插入了
                var selectTask1 =  (await _interfaceService.Output("WCS", "GetByManageId", null, null, task.taskId, false)).Response as JObject;
                if (selectTask1 is { })
                {
                    continue;
                }
                if (_processing.ContainsKey(task.taskId))
                {
                    continue;
                }


                int type = Convert.ToInt32(task.taskType);
                int warehouse = 1;
                DateTime timestamp = DateTime.Now;


                //string taskId = task.taskId;
                //string containerCode = task.containerCode;
                //int priority1 = priority;
                //string startNode = task.startNode;
                //string endNode = task.endNode;
                //string batchNo = task.batchNo;
                //string materialCode = task.materialCode;
                //string materialName = task.materialName;

                var startNodeTT = task.startNode.ToString().Trim();
                startNodeTT = startNodeTT is not null && startNodeTT.Length >= 6
                    ? $"{startNodeTT[^2..]:D2}-{startNodeTT[^4..^2]:D2}-{startNodeTT[^6..^4]:D2}"
                    : "";

                var endNodeT = task.endNode.ToString().Trim();
                if (task.taskType == 3)
                {
                    endNodeT = endNodeT is not null && endNodeT.Length >= 6
                   ? $"{endNodeT[^2..]:D2}-{endNodeT[^4..^2]:D2}-{endNodeT[^6..^4]:D2}"
                   : "";
                }

                var YYCheack = startNodeTT.Substring(6).ToString();
                int yyint = Convert.ToInt32(YYCheack);
                if (task.taskType == 2 && "12101,12106".Contains(task.endNode) && yyint > 19)
                {
                    msg = $"出库任务终点 {task.endNode}不能跨区出库";
                    return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = msg });
                }
                if (task.taskType == 2 && "12201,12206".Contains(task.endNode) && yyint < 19)
                {
                    msg = $"出库任务终点 {task.endNode}不能跨区出库";
                    return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = msg });
                }
              
                if (task.taskType == 3)
                {
                    var endYYCheack = endNodeT.Substring(6).ToString();
                    int endYint = Convert.ToInt32(endYYCheack);
                    if (yyint > 19 && endYint < 19)
                    {
                        msg = $"移库任务终点 {task.endNode}不能跨区移库";
                        return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = msg });
                    }
                    else if (yyint < 19 && endYint > 19)
                    {
                        msg = $"移库任务终点 {task.endNode}不能跨区移库";
                        return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = msg });
                    }

                }



                _processing.TryAdd(task.taskId, true);

                object obj = new
                {
                    taskId = task.taskId,
                    containerCode = task.containerCode,
                    priority = priority,
                    startNode = startNodeTT,
                    endNode = endNodeT,
                    batchNo = task.batchNo,
                    materialCode = task.materialCode,
                    materialName = task.materialName,
                };
                _logger.LogInformation(2, $"插入任务号{task.taskId}任务，内容信息{obj.ToString()}");
                // 统一使用 IInterfaceService.Input 方法，重点构造 data 参数
                // 具体业务在 Domain.Interface 中，根据这里传入的 "ERP"、"CreateTask" 等参数集中处理
                // 这个方法会返回一个 Failure，可以按照协议的应答格式反馈给调用者（例如 ERP）
                var (response,failure)=  await _interfaceService.Input(
                    scope: "anmai",                                                               // 与谁的接口
                    function: "CreateTask",                                                     // 接口的功能标识
                    unique: Guid.NewGuid().ToString(),                                          // 关键字，便于关联后续接口，可能由调用者传来，也可能是自己生成，也可以为空
                    message: JsonHelper.Serialize(obj),                                        // 原始报文，可记可不记
                    data: new Dictionary<string, Object>() { ["priority"] = priority, ["type"] = type, ["warehouse"] = warehouse, ["timestamp"] = timestamp },     // 接口数据，这个很重要
                    async: false                                                                 // 同步还是异步（同步就是直接处理业务，并反馈结果；异步就是先缓存到数据库里，另外线程处理，无法立即反馈结果）
                );
              _processing.TryRemove(task.taskId,out _);

                if (failure is { })
                {
                    _logger.LogInformation(2, $"插入任务号{task.taskId}任务失败，原因 {failure} ");
                }
                else
                {
                    _logger.LogInformation(2, $"插入任务号{task.taskId}任务成功，内容信息{obj}");
                }
            }
            //插入数据成功返回成功值 返回结构
            return JsonConvert.SerializeObject(new ReceiveModelReturn
            {
                code = 0,
                msg = msg
            });
        }

        /// <summary>
        /// 取消任务3.4 端口不一样
        /// </summary>
        /// <param name="json"></param>
        /// <returns></returns>
        [HttpPost("thirdParty/cancelWmsTask"), Anonymous]
        public async Task<string> CancelWmsTask([FromBody] JToken body)
        {
            string json = body.ToString(Formatting.None);
            var msg = string.Empty;
            if (!_rateLimiter.TryAcquire())
            {
                _logger.LogInformation(1, "CancelTask累了别叫了"); ;
                return JsonConvert.SerializeObject(new ReceiveModelReturn
                {
                    code = 1,
                    msg = "活满了，请稍后重试"
                });
            }

            _logger.LogInformation(2,$"anmai 调用取消任务接口啦！{body.ToString(Formatting.Indented)}");


            // 配置：支持小驼峰
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true, // 忽略大小写匹配
                AllowTrailingCommas = true        // 允许末尾逗号 写多了
            };
            CancelTask rm = System.Text.Json.JsonSerializer.Deserialize<CancelTask>(json, options);

            var selectTask1 = (await _interfaceService.Output("WCS", "GetByManageId", null, null, rm.taskId, false)).Response as JObject;

            if (selectTask1 is not { })
            {
                return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 0, msg = "" });
            }
            var intStatus = selectTask1.Value<int>("Status");
            var intId = selectTask1.Value<int>("Id");

            if (intStatus <7)
            {
                await _deviceCommandService.DeleteInstruction(-intId);
                _logger.LogInformation(2,$"安迈调用取消任务成功:{body.ToString(Formatting.Indented)}");
                return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 0, msg = "" });
            }

            return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = "当前任务已经执行了" });

        }




        /// <summary>
        /// 修改优先级3.5
        /// </summary>
        /// <param name="json"></param>
        /// <returns></returns>
        [HttpPost("thirdParty/changePriorityWmsTask"), Anonymous]
        public async Task<string> ChangePriority([FromBody] JToken body)
        {
            string json = body.ToString(Formatting.None);
            var msg = string.Empty;
            if (!_rateLimiter.TryAcquire())
            {
                _logger.LogInformation(1, "CancelTask累了别叫了"); ;
                return JsonConvert.SerializeObject(new ReceiveModelReturn
                {
                    code = 1,
                    msg = "活满了，请稍后重试"
                });
            }

            _logger.LogInformation($"anmai 调用提升优先级接口啦！{json}");


            // 配置：支持小驼峰
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true, // 忽略大小写匹配
                AllowTrailingCommas = true        // 允许末尾逗号 写多了
            };
            ChangePriority rm = System.Text.Json.JsonSerializer.Deserialize<ChangePriority>(json, options);

            var selectTask1 = (await _interfaceService.Output("WCS", "GetByManageId", null, null, rm.taskId, false)).Response as JObject;

            #region 注释
            //if (selectTask1 is { })
            //{
            //    var intStatus = selectTask1.Value<int>("Status");
            //    if (intStatus <= 0)
            //    {
            //        //更新IO_CONTROL 的优先级
            //        var resCP = (await _interfaceService.Output("WCS", "changePriorityWmsTask", rm.taskId, null, rm.priority.ToString(), false)).Response;
            //        if (resCP is not { } || Convert.ToInt32(resCP)==0)
            //        {
            //            return JsonConvert.SerializeObject(new ReceiveModelReturn
            //            {
            //                code = 1,
            //                msg = ""
            //            });

            //        }
            //        return JsonConvert.SerializeObject(new ReceiveModelReturn
            //        {
            //            code = 0,
            //            msg = "当前任务不能修改优先级"
            //        });
            //    }
            //    else
            //    {
            //        return JsonConvert.SerializeObject(new ReceiveModelReturn
            //        {
            //            code = 1,
            //            msg = "当前任务已经执行了"
            //        });
            //    }
            //}
            //else
            //{
            //    return JsonConvert.SerializeObject(new ReceiveModelReturn
            //    {
            //        code = 0,
            //        msg = ""
            //    });
            //}

            //if (selectTask1 is not { })
            //{
            //    return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 0, msg = "" });
            //}



            #endregion
            // 先取值

            var intStatus = selectTask1.Value<int>("Status");
            if (intStatus > 0)
            {
                return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = "当前任务已经执行了" });
            }
                
            var resCP = (await _interfaceService.Output("WCS", "changePriorityWmsTask", rm.taskId, null, rm.priority.ToString(), false)).Response;
            if (resCP is null || Convert.ToInt32(resCP) == 0)
            {
                return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = "当前任务不能修改优先级" });
            }
               

            return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 0, msg = "" });
        }








        /// <summary>
        /// AGV 可取可放 3.11
        /// </summary>
        /// <param name="json"></param>
        /// <returns></returns>
        [HttpPost("thirdParty/getStationStatus"), Anonymous]
        public async Task<string> GetStationStatus([FromBody] JToken body)
        {
            string json = body.ToString(Formatting.None);
            var msg = string.Empty;

            string whArea = _configuration["whArea"];
            _logger.LogInformation(2,$"anmai 调用AGV允许取放接口！{body.ToString(Formatting.Indented)}");
            if (string.IsNullOrWhiteSpace(json))
            {
                return JsonConvert.SerializeObject(new ReturnAGV
                {
                    code = 1,
                    msg = "",
                    data = null
                });
            }

            // 配置：支持小驼峰
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true, // 忽略大小写匹配
                AllowTrailingCommas = true        // 允许末尾逗号 写多了
            };
            GetStationStatusM rm = System.Text.Json.JsonSerializer.Deserialize<GetStationStatusM>(json, options);
            _logger.LogInformation(2, $"anmai 调用AGV允许取放接口返回！{json}");
            if (!_rateLimiter.TryAcquire())
            {
                _logger.LogInformation(1, "getStationStatus累了别叫了"); 
                return JsonConvert.SerializeObject(new ReturnAGV
                {
                    code = 0,
                    msg = "",
                    data = new
                    {
                        taskId = rm.taskId,
                        putStatus = 0
                    }
                });
            }
            var res = false;
            if (!string.Equals(rm.whArea, whArea))
            {
                msg = $"库区 {rm.whArea}匹配异常";
                return JsonConvert.SerializeObject(new ReturnAGV { code = 1, msg = msg });
            }

            if (!string.IsNullOrWhiteSpace(rm.toStation))
            {
                res =await _sdeviceCommandService.GetSplitBit(Convert.ToInt32(rm.toStation), rm.pickPut);
                int value = 0;
                if (res)
                {
                    value = 1;
                }
                int resCode =0;
                if (value ==1 && rm.pickPut ==2)
                {
                    var res1 = await _sdeviceCommandService.writeValue(Convert.ToInt32(rm.toStation), 10);
                    
                    if (!res1)
                    {
                        resCode = 1;
                    }
                }

                if (resCode == 1)
                {
                    _logger.LogInformation(2, $"anmai 调用AGV允许取放接口可取可放,siasun电气拒绝");
                    return JsonConvert.SerializeObject(new ReturnAGV
                    {
                        code = 1,
                        msg = "立库输送不允许",
                        data = new
                        {
                            taskId = rm.taskId,
                            putStatus = 0
                        }
                    });
                }
                _logger.LogInformation(2, $"anmai 调用AGV允许取放接口可取可放！{value}");
                return JsonConvert.SerializeObject(new ReturnAGV
                {
                    code =0,
                    msg = "",
                    data = new
                    {
                        taskId = rm.taskId,
                        putStatus = value
                    }
                });
            }

            return JsonConvert.SerializeObject(new ReturnAGV
            {
                code = 1,
                msg = "toStation 入参为null",
                data = new
                {
                    taskId = rm.taskId,
                    putStatus = 0
                }
            });
        }

       


        /// <summary>
        /// 3.12.	LCS返回AGV取放货状态给WCS
        /// </summary>
        /// <param name="json"></param>
        /// <returns></returns>
        [HttpPost("thirdParty/submitAgvStatus"), Anonymous]
        public async Task<string> SubmitAgvStatus([FromBody] JToken body)
        {
            string json = body.ToString(Formatting.None);
            string whArea = _configuration["whArea"];
            var msg = string.Empty;
            if (!_rateLimiter.TryAcquire())
            {
                _logger.LogInformation(2, $"SubmitAgvStatus累了别叫了{body.ToString(Formatting.Indented)}"); ;
                return JsonConvert.SerializeObject(new SubmitAgvStatusRe
                {
                    code = 1,
                    msg = "活满了，请稍后重试",
                    data =null
                });
            }

            _logger.LogInformation(2,$"anmai调用3.12.LCS返回AGV取放货状态给WCS接口啦！{json}");


            // 配置：支持小驼峰
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true, // 忽略大小写匹配
                AllowTrailingCommas = true        // 允许末尾逗号 写多了
            };
            SubmitAgvStatus rm = System.Text.Json.JsonSerializer.Deserialize<SubmitAgvStatus>(json, options);


            if (rm == null || rm.whArea ==null||rm.whArea != whArea)
            {
                return JsonConvert.SerializeObject(new AGVStatus
                {
                    code = 1,
                    msg = "库区不匹配或者出入值存在null",
                    data = new DataSB
                    {
                        taskId ="This word is null"
                    }
                });

            }
            var device = rm.toStation;
            int intStatus = rm.agvTaskStatus;

            _logger.LogInformation(2, $"anmai调用3.12.LCS返回AGV取放货状态！{json}");
            if (string.IsNullOrEmpty(device) || device.ToString().Length >5 || !"12101,12106,12111,12201,12206".Contains(device))//|| !.Contains()
            {
                return JsonConvert.SerializeObject(new AGVStatus
                {
                    code = 1,
                    msg = "没传toStation 或者 toStation 位置不对",
                    data = new DataSB
                    {
                        taskId = rm.taskId
                    }
                });

            }
            if (intStatus == 6) intStatus = 11;
            else if (intStatus == 5) intStatus = 12;

            _logger.LogInformation(2, $"anmai 调用AGV进入离开值！{intStatus}");
            var res =await _sdeviceCommandService.writeValue(Convert.ToInt32(device), intStatus);
            int resCode = 1;
            if (res)
            {
                resCode = 0;
            }
            _logger.LogInformation(2, $"anmai 调用AGV进入离开值！{intStatus}写给siasun电气成功0-失败1-{resCode}");
            return JsonConvert.SerializeObject(new AGVStatus
            {
                code = resCode,
                msg = "!!",
                data = new DataSB
                {
                    taskId = rm.taskId
                }
            });
        }



        /// <summary>
        /// 修改优先级3.26
        /// </summary>
        /// <param name="json"></param>
        /// <returns></returns>
        [HttpPost("thirdParty/updateStationModel"), Anonymous]
        public async Task<string> updateStationMode([FromBody] JToken body)
        {
            string json = body.ToString(Formatting.None);
            var msg = string.Empty;
            if (!_rateLimiter.TryAcquire())
            {
                _logger.LogInformation(1, "CancelTask累了别叫了"); ;
                return JsonConvert.SerializeObject(new ReceiveModelReturn
                {
                    code = 1,
                    msg = "活满了，请稍后重试"
                });
            }

            _logger.LogInformation($"anmai 调用提升优先级接口啦！{json}");


            // 配置：支持小驼峰
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true, // 忽略大小写匹配
                AllowTrailingCommas = true        // 允许末尾逗号 写多了
            };



            UpdateStationMode rm = System.Text.Json.JsonSerializer.Deserialize<UpdateStationMode>(json, options);


            if (rm !=null)
            {
                var resbool =  await _deviceCommandService.stationModeUpdate(rm.stationNode,rm.inOutModel,1,"my");
                if (resbool)
                {

                    return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 0, msg = "成功", data="" });
                }
              
            }
            return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = "更新模式失败", data = "" });
        }


        /// <summary>
        /// 3.28 申请选点反馈
        /// </summary>
        /// <param name="json"></param>
        /// <returns></returns>
        [HttpPost("thirdParty/updateTaskPointBack"), Anonymous]
        public async Task<string> updateTaskPointBack([FromBody] JToken body)
        {
            string json = body.ToString(Formatting.None);
            var msg = string.Empty;
            if (!_rateLimiter.TryAcquire())
            {
                _logger.LogInformation(1, "CancelTask累了别叫了"); ;
                return JsonConvert.SerializeObject(new ReceiveModelReturn
                {
                    code = 1,
                    msg = "活满了，请稍后重试"
                });
            }

            _logger.LogInformation(2,$"anmai 调用申请选点反馈{body.ToString(Formatting.Indented)}");


            // 配置：支持小驼峰
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true, // 忽略大小写匹配
                AllowTrailingCommas = true        // 允许末尾逗号 写多了
            };



            UpdateTaskPointBack rm = System.Text.Json.JsonSerializer.Deserialize<UpdateTaskPointBack>(json, options);


            if (rm != null)
            {
                var resbool = await _deviceCommandService.stationModeUpdate(rm.taskId, 2,2,rm.pointCode);
                if (resbool)
                {
                    _logger.LogInformation(2,$"anmai 调用申请选点反馈更新成功{body.ToString(Formatting.Indented)}");
                    return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 0, msg = "成功", data = "" });
                }

            }
            return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = "反馈失败", data = "" });
        }

    }
}
