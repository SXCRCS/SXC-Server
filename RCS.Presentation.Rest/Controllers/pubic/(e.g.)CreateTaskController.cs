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

                // 先占住单号再查有没有：先查后占的话，同一单同时推两次会建两张控制单
                // 同一单号的上一次还没处理完：这一次不能回成功，上一次要是没存成，WMS 就不会再发了
                if (!_processing.TryAdd(task.taskId, true)) return Reply(1, $"任务 {task.taskId} 正在处理，请稍后重发");
                try
                {
                    var (existing, unknown) = await _interfaceService.Output("WCS", "GetByManageId", null, null, task.taskId, false);
                    if (unknown is { }) return Reply(1, $"任务 {task.taskId} 保存失败，请重发");   // 查不了有没有建过，不能当没建过
                    if (existing is JObject) continue;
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
            if (!await Try("取消任务", rm.taskId, () => _sdeviceCommandService.CancelTask(id))) return Reply(1, "取消失败，请重试");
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
            // 已拆成指令、还没派车的，指令和四向车任务一起改
            if (!await Try("改优先级", rm.taskId, () => _sdeviceCommandService.ChangePriority(id, rm.taskId, rm.priority))) return Reply(1, "当前任务不能修改优先级");
            return Reply(0, "");
        }

        /// <summary>
        /// 执行一个操作：出错已整笔撤销，原因写日志，给 WMS 照常回失败
        /// </summary>
        private async Task<bool> Try(string what, string taskId, Func<Task<bool>> action)
        {
            try
            {
                return await action();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "WMS {What} {TaskId} 出错，已撤销。", what, taskId);
                return false;
            }
        }

        /// <summary>
        /// 取还没开始执行的任务：0 = 未拆指令，7 = 已拆指令、设备还没动
        /// </summary>
        /// <returns>任务号；不能操作时附原因</returns>
        private async Task<(int Id, string Reason)> FindWaiting(string taskId)
        {
            if (string.IsNullOrEmpty(taskId)) return (0, "字段 taskId 不能为空");
            var (found, failure) = await _interfaceService.Output("WCS", "GetByManageId", null, null, taskId, false);
            if (failure is { }) return (0, "查询任务失败，请重试");
            if (found is not JObject task)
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
                var resbool =  await _deviceCommandService.stationModeUpdate(rm.stationNode, rm.inOutModel);
                if (resbool)
                {

                    return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 0, msg = "成功", data="" });
                }
              
            }
            return JsonConvert.SerializeObject(new ReceiveModelReturn { code = 1, msg = "更新模式失败", data = "" });
        }
    }
}
