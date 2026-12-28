using AutoMapper;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.Database.Repository.Wms.Entities;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 指令仓库
    /// </summary>
    public class InstructionRepository(
        IMapper mapper,                 // 模型映射
        IDefaultDb database,            // 默认数据库
        IRMSTaskRepository rmsTasks     // 四向车任务仓库
    ) : Domain.Device.Repositories.IInstructionRepository
    {
        /*
         * 实现 Kean.Domain.Device.Repositories.IInstructionRepository.GetInstructions 方法
         */
        public async Task<IEnumerable<Instruction>> GetInstructions(params (string property, object value)[] filter)
        {
            var schema = database.From<T_DEVICE_TASK>();
            foreach (var (property, value) in filter)
            {
                switch (property)
                {
                    case nameof(Instruction.Task):
                        var task = (int)value;
                        schema = schema.Where(t => t.TASK_GROUP == task);
                        break;
                    case nameof(Instruction.Route):
                        var route = (int)value;
                        schema = schema.Where(t => t.TASK_ROUTE == route);
                        break;
                    case nameof(Instruction.State):
                        var state = ((InstructionState)value).ToString();
                        schema = schema.Where(t => t.TASK_STATUS == state);
                        break;
                    case nameof(Instruction.Number):
                        var number = (int)value;
                        schema = schema.Where(t => t.TASK_NUMBER == number);
                        break;
                }
            }
            return mapper.Map<IEnumerable<Instruction>>(await schema.Select());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IInstructionRepository.GetInstruction 方法
         */
        public async Task<Instruction> GetInstruction(params (string property, object value)[] filter)
        {
            var schema = database.From<T_DEVICE_TASK>();
            foreach (var (property, value) in filter)
            {
                switch (property)
                {
                    case nameof(Instruction.Id):
                        var id = (int)value;
                        schema = schema.Where(t => t.TASK_ID == id);
                        break;
                    case nameof(Instruction.Number):
                        var number = (int)value;
                        schema = schema.Where(t => t.TASK_NUMBER == number);
                        break;
                }
            }
            return mapper.Map<Instruction>(await schema.Single());
        }

        public async Task<Instruction> GetInstructionByDeviceID(string device)
        {

            var schema = database.From<T_DEVICE_TASK>().Where(a=>a.TASK_START_DEVICE == device && a.TASK_TYPE == nameof(InstructionType.ConveyorSend));
            return mapper.Map<Instruction>(await schema.Single());
        }



        /// <summary>
        /// 获取JOBject类型的所有状态小于sent的T_DEVICE_TASK任务
        /// </summary>
        /// <returns></returns>
        public async Task<IEnumerable<JObject>> GetFourVehicleInstruction()
        {
            var re = mapper.Map<IEnumerable<T_DEVICE_TASK>>(await database.From<T_DEVICE_TASK>().Where(t => t.TASK_STATUS == nameof(InstructionState.Sent)&&t.TASK_TYPE == nameof(InstructionType.LanewayVirtual)).Select()).ToList();
            return re.Select(i => JObject.FromObject(i));
        }






        /*
         * 实现 Kean.Domain.Device.Repositories.IInstructionRepository.CreateInstruction 方法
         */
        public async Task<int> CreateInstruction(Instruction instruction)
        {
            var entity = mapper.Map<T_DEVICE_TASK>(instruction);
            entity.TASK_PARAMS = FitParams(entity.TASK_PARAMS);
            entity.UPDATE_TIME = entity.CREATE_TIME = DateTime.Now;
            return Convert.ToInt32(await database.From<T_DEVICE_TASK>().Add(entity));
        }

        /// <summary>
        /// 备注按 TASK_PARAMS 的列宽 varchar(100) 截断：汉字占两个字节，WMS 的备注能写 500 个字
        /// </summary>
        private static string FitParams(string text)
        {
            var bytes = 0;
            return text == null ? null : string.Concat(text.TakeWhile(c => (bytes += char.IsAscii(c) ? 1 : 2) <= 100));
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IInstructionRepository.DeleteInstruction 方法
         */
        public async Task DeleteInstruction(params int[] id)
        {
            if (id == null || id.Length == 0) return;
            await SnapshotBusinessFlowSegmentsAsync(id);
            foreach (int one in id)   // 一条一条按主键删，不扫别的单的行
            {
                await database.From<T_DEVICE_TASK>().Where(t => t.TASK_ID == one).Delete();
            }
        }

        private async Task SnapshotBusinessFlowSegmentsAsync(int[] ids)
        {
            foreach (int id in ids)
            {
                var task = await database.From<T_DEVICE_TASK>().Lock(Lock.Ulock).Where(t => t.TASK_ID == id && t.TASK_GROUP > 0).Single();
                if (task == null) continue;
                string jobId = null;
                if (task.TASK_NUMBER > 0 && task.TASK_TYPE == nameof(InstructionType.LanewayVirtual))
                {
                    // 四向车单做完就转历史，指令要等整组做完才删，所以两张表都要查
                    long number = task.TASK_NUMBER, group = task.TASK_GROUP;
                    jobId = (await rmsTasks.GetRmsTaskByTaskNo(number) is { } order && order.Relative_task_no == group ? order.job_id : null)
                        // 只取作业号：索引里就有，不读整行，不碰别的单正在写的历史
                        ?? (await database.From<rms_tasks_his>().Where(t => t.Relative_task_no == group && t.Task_no == number).Single(t => new { t.job_id }))?.job_id;
                }
                await database.From<business_flow_segment>().Where(s => s.control_id == task.TASK_GROUP && s.task_id == task.TASK_ID).Delete();
                await database.From<business_flow_segment>().Add(new()
                {
                    control_id = task.TASK_GROUP,
                    task_id = task.TASK_ID,
                    task_order = task.TASK_ORDER,
                    task_type = task.TASK_TYPE ?? "Unknown",
                    start_device = task.TASK_START_DEVICE,
                    end_device = task.TASK_END_DEVICE,
                    task_number = task.TASK_NUMBER,
                    job_id = jobId,
                    status = task.TASK_STATUS ?? "Unknown",
                    created_at_local = task.TASK_TIME,
                    started_at_local = task.START_TIME,
                    ended_at_local = task.END_TIME,
                    updated_at_utc = DateTime.UtcNow
                });
            }
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IInstructionRepository.SendInstruction 方法
         */
        public async Task<bool> SendInstruction(int id, int number)
        {
            return await database.From<T_DEVICE_TASK>()
                .Where(t => t.TASK_ID == id && t.TASK_STATUS == nameof(InstructionState.Ready))
                .Update(new
                {
                    TASK_NUMBER = number,
                    TASK_STATUS = InstructionState.Sent.ToString(),
                    TASK_ERROR = default(string),
                    UPDATE_TIME = DateTime.Now
                }) > 0;
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IInstructionRepository.PrioritizeInstructions 方法
         */
        public async Task PrioritizeInstructions(int task, int priority)
        {
            await database.From<T_DEVICE_TASK>()
                .Where(t => t.TASK_GROUP == task)
                .Update(new
                {
                    TASK_LEVEL = priority,
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IInstructionRepository.UpdateState 方法
         */
        public async Task<bool> UpdateState(int id, InstructionState state, InstructionState[] from, string error = null)
        {
            var now = DateTime.Now;
            var allowed = from.Select(s => s.ToString()).ToArray();
            var changed = await database.From<T_DEVICE_TASK>()
                .Where(t => t.TASK_ID == id && allowed.Contains(t.TASK_STATUS))
                .Update(new
                {
                    TASK_STATUS = state.ToString(),
                    TASK_ERROR = error,
                    END_TIME = state == InstructionState.Completed ? now : default(DateTime?),
                    UPDATE_TIME = now
                }) > 0;
            // 开始时间只记第一次
            if (changed && state == InstructionState.Running)
            {
                await database.From<T_DEVICE_TASK>()
                    .Where(t => t.TASK_ID == id && t.START_TIME == null)
                    .Update(new { START_TIME = now });
            }
            return changed;
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IInstructionRepository.ChangeDestination 方法
         */
        public async Task ChangeDestination(int task, int number, string cell, string device)
        {
            await database.From<T_DEVICE_TASK>()
                .Where(t => t.TASK_GROUP == task && t.TASK_NUMBER == number && t.TASK_TYPE == nameof(InstructionType.LanewayVirtual))
                .Update(new
                {
                    TASK_END = cell,
                    TASK_END_DEVICE = device,
                    TASK_END_COORD = cell,
                    UPDATE_TIME = DateTime.Now
                });
        }

        public async Task UpdateCurrentLocation(int id, string currentLocation)
        {

            await database.From<T_DEVICE_TASK>()
                    .Where(t => t.TASK_NUMBER == id)
                    .Update(new
                    {
                        CURRENT_LOCATION = currentLocation
                    });


        }
    }
}
