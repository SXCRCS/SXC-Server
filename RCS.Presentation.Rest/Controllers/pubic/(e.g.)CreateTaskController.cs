/*
 * 这是一个例子，表示对外发布 WebApi 接口，路径为 http://xxxxx/public/...
 */

using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Kean.Domain;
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
using System.Linq;
using System.Text.Json;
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
            if (!TryRead(body, out ReceiveModel rm)) return Reply(1, BadBody);
            string whArea = _configuration["whArea"];
            if (!_rateLimiter.TryAcquire())
            {
                _logger.LogInformation(2, "CreateTask累了别叫了");
                return Reply(1, Busy);
            }

            _logger.LogInformation(2,$"anmai 调用除了下发任务接口(出库入库),对应内容:{body.ToString(Formatting.Indented)}");
            //查询下当前任务列表总数量   除去入库任务的其他任务的总数量  如果 是没执行的 限制个数量
           //  实现效果 15个任务 15个任务插入
            var selectTask = (await _interfaceService.Output("WCS", "GetTasksWhichWaiting", null, null, null, false)).Response as JArray;
            if (selectTask?.Count > 15)
            {
                return Reply(1, "流程控制部分任务数获取");
            }

            foreach (Tasks task in rm.tasks ?? Array.Empty<Tasks>())
            {
                foreach (var (name, value) in new (string, string)[]
                {
                    (nameof(task.taskId), task.taskId),
                    (nameof(task.containerCode), task.containerCode),
                    (nameof(task.startNode), task.startNode),
                    (nameof(task.endNode), task.endNode),
                    (nameof(task.batchNo), task.batchNo),
                    (nameof(task.materialCode), task.materialCode),
                    (nameof(task.materialName), task.materialName),
                })
                {
                    if (string.IsNullOrEmpty(value)) return Reply(1, $"字段 {name} 不能为空");
                }
                if (!string.Equals(task.whArea, whArea)) return Reply(1, $"库区 {task.whArea}匹配异常");

                // 起终点：1 入库 = 站台 → 货位，2 出库 = 货位 → 站台，3 移库 = 货位 → 货位
                if (task.taskType is not (1 or 2 or 3)) return Reply(1, $"任务类型 {task.taskType} 不支持");
                string start = task.startNode.Trim(), end = task.endNode.Trim();
                if (task.taskType != 1 && !TryCell(ref start)) return Reply(1, $"起点 {task.startNode} 不是 6 位货位编码");
                if (task.taskType != 2 && !TryCell(ref end)) return Reply(1, $"终点 {task.endNode} 不是 6 位货位编码");
                if (task.taskType == 3)
                {
                    int startRow = int.Parse(start[6..]), endRow = int.Parse(end[6..]);
                    if ((startRow > 19 && endRow < 19) || (startRow < 19 && endRow > 19))
                    {
                        return Reply(1, $"移库任务终点 {task.endNode}不能跨区移库");
                    }
                }
                if (await _sdeviceCommandService.CheckTransport(start, end) is { } reason) return Reply(1, reason);

                //判断下当前任务在当前任务列表中有么有  有就不在插入了
                if ((await _interfaceService.Output("WCS", "GetByManageId", null, null, task.taskId, false)).Response is JObject) continue;
                if (!_processing.TryAdd(task.taskId, true)) continue;
                try
                {
                    object obj = new
                    {
                        taskId = task.taskId,
                        containerCode = task.containerCode,
                        priority = rm.priority,
                        startNode = start,
                        endNode = end,
                        batchNo = task.batchNo,
                        materialCode = task.materialCode,
                        materialName = task.materialName,
                    };
                    // 统一使用 IInterfaceService.Input 方法，重点构造 data 参数
                    // 具体业务在 Domain.Interface 中，根据这里传入的 "ERP"、"CreateTask" 等参数集中处理
                    // 这个方法会返回一个 Failure，可以按照协议的应答格式反馈给调用者（例如 ERP）
                    var (_, failure) = await _interfaceService.Input(
                        scope: "anmai",                                                               // 与谁的接口
                        function: "CreateTask",                                                     // 接口的功能标识
                        unique: Guid.NewGuid().ToString(),                                          // 关键字，便于关联后续接口，可能由调用者传来，也可能是自己生成，也可以为空
                        message: JsonHelper.Serialize(obj),                                        // 原始报文，可记可不记
                        data: new Dictionary<string, Object>() { ["priority"] = rm.priority, ["type"] = task.taskType, ["warehouse"] = 1, ["timestamp"] = DateTime.Now },     // 接口数据，这个很重要
                        async: false                                                                 // 同步还是异步（同步就是直接处理业务，并反馈结果；异步就是先缓存到数据库里，另外线程处理，无法立即反馈结果）
                    );
                    if (failure is { })
                    {
                        _logger.LogInformation(2, $"插入任务号{task.taskId}任务失败，原因 {failure.ErrorMessage} ");
                        return Reply(1, $"任务 {task.taskId} 保存失败，请重发");
                    }
                    _logger.LogInformation(2, $"插入任务号{task.taskId}任务成功，内容信息{obj}");
                }
                finally
                {
                    _processing.TryRemove(task.taskId, out _);
                }
            }
            return Reply(0, "");
        }

        /// <summary>
        /// 取消任务3.4 端口不一样
        /// </summary>
        /// <param name="json"></param>
        /// <returns></returns>
        [HttpPost("thirdParty/cancelWmsTask"), Anonymous]
        public async Task<string> CancelWmsTask([FromBody] JToken body)
        {
            if (!TryRead(body, out CancelTask rm)) return Reply(1, BadBody);
            if (!_rateLimiter.TryAcquire())
            {
                _logger.LogInformation(1, "CancelTask累了别叫了");
                return Reply(1, Busy);
            }

            _logger.LogInformation(2,$"anmai 调用取消任务接口啦！{body.ToString(Formatting.Indented)}");
            var (id, reason) = await FindWaiting(rm.taskId);
            if (reason != null) return Reply(1, reason);
            if (!await _sdeviceCommandService.CancelTask(id)) return Reply(1, "取消失败，请重试");
            _logger.LogInformation(2,$"安迈调用取消任务成功:{body.ToString(Formatting.Indented)}");
            return Reply(0, "");
        }

        /// <summary>
        /// 修改优先级3.5
        /// </summary>
        /// <param name="json"></param>
        /// <returns></returns>
        [HttpPost("thirdParty/changePriorityWmsTask"), Anonymous]
        public async Task<string> ChangePriority([FromBody] JToken body)
        {
            if (!TryRead(body, out ChangePriority rm)) return Reply(1, BadBody);
            if (!_rateLimiter.TryAcquire())
            {
                _logger.LogInformation(1, "ChangePriority累了别叫了");
                return Reply(1, Busy);
            }

            _logger.LogInformation($"anmai 调用提升优先级接口啦！{body.ToString(Formatting.None)}");
            var (id, reason) = await FindWaiting(rm.taskId);
            if (reason != null) return Reply(1, reason);
            var resCP = (await _interfaceService.Output("WCS", "changePriorityWmsTask", rm.taskId, null, rm.priority.ToString(), false)).Response;
            if (resCP is null || Convert.ToInt32(resCP) == 0)
            {
                return Reply(1, "当前任务不能修改优先级");
            }
            // 已拆成指令、还没派车的，指令和四向车任务一起改
            await _sdeviceCommandService.ChangePriority(id, rm.priority);
            return Reply(0, "");
        }

        /// <summary>
        /// 取还没开始执行的任务：0 = 未拆指令，7 = 已拆指令、设备还没动
        /// </summary>
        /// <returns>任务号；不能操作时附原因</returns>
        private async Task<(int Id, string Reason)> FindWaiting(string taskId)
        {
            if (string.IsNullOrEmpty(taskId)) return (0, "字段 taskId 不能为空");
            if ((await _interfaceService.Output("WCS", "GetByManageId", null, null, taskId, false)).Response is not JObject task)
            {
                return (0, "任务不存在或已结束");
            }
            return task.Value<int>("Status") <= 7 ? (task.Value<int>("Id"), null) : (0, "当前任务已经执行了");
        }

        private const string Busy = "活满了，请稍后重试";
        private const string BadBody = "请求内容格式不对";

        private static readonly JsonSerializerOptions _jsonOptions = new()
        {
            PropertyNameCaseInsensitive = true, // 忽略大小写匹配
            AllowTrailingCommas = true        // 允许末尾逗号 写多了
        };

        private static string Reply(int code, string msg) => JsonConvert.SerializeObject(new ReceiveModelReturn { code = code, msg = msg });

        /// <summary>
        /// 请求体转模型：不是 JSON 对象、字段类型不对都返回 false
        /// </summary>
        private static bool TryRead<T>(JToken body, out T model) where T : class
        {
            model = null;
            if (body is not JObject) return false;
            try
            {
                model = System.Text.Json.JsonSerializer.Deserialize<T>(body.ToString(Formatting.None), _jsonOptions);
            }
            catch (System.Text.Json.JsonException)
            {
            }
            return model != null;
        }

        /// <summary>
        /// WMS 货位编码（6 位数字：排列层）转「层-列-排」
        /// </summary>
        private static bool TryCell(ref string node)
        {
            if (node.Length != 6 || !node.All(char.IsAsciiDigit)) return false;
            node = $"{node[4..]}-{node[2..4]}-{node[..2]}";
            return true;
        }

        /// <summary>
        /// AGV 可取可放 3.11
        /// </summary>
        /// <param name="json"></param>
        /// <returns></returns>
        [HttpPost("thirdParty/getStationStatus"), Anonymous]
        public async Task<string> GetStationStatus([FromBody] JToken body)
        {
            if (!TryRead(body, out GetStationStatusM rm)) return Reply(1, BadBody);
            string json = body.ToString(Formatting.None);
            var msg = string.Empty;

            string whArea = _configuration["whArea"];
            _logger.LogInformation(2,$"anmai 调用AGV允许取放接口！{body.ToString(Formatting.Indented)}");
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

            if (int.TryParse(rm.toStation, out int station))
            {
                res =await _sdeviceCommandService.GetSplitBit(station, rm.pickPut);
                int value = 0;
                if (res)
                {
                    value = 1;
                }
                int resCode =0;
                if (value ==1 && rm.pickPut ==2)
                {
                    var res1 = await _sdeviceCommandService.writeValue(station, 10);
                    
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
                msg = "toStation 没传或者不是站台号",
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
            if (!TryRead(body, out SubmitAgvStatus rm)) return Reply(1, BadBody);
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


            if (rm.whArea != whArea)
            {
                return JsonConvert.SerializeObject(new AGVStatus
                {
                    code = 1,
                    msg = $"库区 {rm.whArea}匹配异常",
                    data = new DataSB
                    {
                        taskId = rm.taskId
                    }
                });

            }
            var device = rm.toStation;
            int intStatus = rm.agvTaskStatus;

            _logger.LogInformation(2, $"anmai调用3.12.LCS返回AGV取放货状态！{json}");
            if (!"12101,12106,12111,12201,12206".Split(',').Contains(device))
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
                msg = res ? "" : "写入输送线失败",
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
            if (!TryRead(body, out UpdateStationMode rm)) return Reply(1, BadBody);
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
            if (!TryRead(body, out UpdateTaskPointBack rm)) return Reply(1, BadBody);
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
