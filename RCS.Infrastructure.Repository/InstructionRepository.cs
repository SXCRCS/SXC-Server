using AutoMapper;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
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
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库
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


        public async Task<IEnumerable<Instruction>> GetInstructionElevatorTask(string device,int taskGroup)
        {

            var schema = database.From<T_DEVICE_TASK>().Where(a => a.TASK_START_DEVICE == device &&( a.TASK_STATUS != nameof(InstructionState.Ready) && a.TASK_STATUS != nameof(InstructionState.Created)) && a.TASK_GROUP != taskGroup &&( a.TASK_TYPE == nameof(InstructionType.ElevatorPickup) || a.TASK_TYPE == nameof(InstructionType.ElevatorSend)));
            return mapper.Map<IEnumerable<Instruction>>(await schema.Select());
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
            entity.UPDATE_TIME = entity.CREATE_TIME = DateTime.Now;
            return Convert.ToInt32(await database.From<T_DEVICE_TASK>().Add(entity));
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IInstructionRepository.DeleteInstruction 方法
         */
        public async Task DeleteInstruction(params int[] id)
        {
            await database.From<T_DEVICE_TASK>()
                .Where(t => id.Contains(t.TASK_ID))
                .Delete();
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IInstructionRepository.SendInstruction 方法
         */
        public async Task SendInstruction(int id, int number)
        {
            await database.From<T_DEVICE_TASK>()
                .Where(t => t.TASK_ID == id)
                .Update(new
                {
                    TASK_NUMBER = number,
                    TASK_STATUS = InstructionState.Sent.ToString(),
                    TASK_ERROR = default(string),
                    UPDATE_TIME = DateTime.Now
                });
        }


        public async Task SendInstructionAM(int id, int number)
        {
            await database.From<T_DEVICE_TASK>()
                   .Where(t => t.TASK_ID == id )
                   .Update(new
                   {
                       TASK_NUMBER = number,
                       TASK_STATUS = InstructionState.ReadyAm.ToString(),
                       TASK_ERROR = default(string),
                       UPDATE_TIME = DateTime.Now
                   });
        }



        /*
         * 实现 Kean.Domain.Device.Repositories.IInstructionRepository.RunInstruction 方法
         */
        public async Task RunInstruction(int id)
        {
            await database.From<T_DEVICE_TASK>()
                .Where(t => t.TASK_ID == id)
                .Update(new
                {
                    TASK_STATUS = InstructionState.Running.ToString(),
                    TASK_ERROR = default(string),
                    START_TIME = DateTime.Now,
                    UPDATE_TIME = DateTime.Now
                });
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
        public async Task UpdateState(int id, InstructionState state, string error = null)
        {
            await database.From<T_DEVICE_TASK>()
                .Where(t => t.TASK_ID == id)
                .Update(new
                {
                    TASK_STATUS = state.ToString(),
                    TASK_ERROR = error,
                    END_TIME = state == InstructionState.Completed ? DateTime.Now : default(DateTime?),
                    UPDATE_TIME = DateTime.Now
                });
           // database.Save();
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









        /*
        * 实现 Kean.Domain.Device.Repositories.IInstructionRepository.UpdateStateAndEnd 方法
        */
        public async Task<bool> UpdateStateAndEnd(int id, InstructionState state, string strEnd, string error = null)
        {
            bool boolres = false;
           var res =  await database.From<T_DEVICE_TASK>()
                   .Where(t => t.TASK_ID == id)
                   .Update(new
                   {
                       TASK_STATUS = state.ToString(),
                       TASK_ERROR = error,
                       END_TIME = state == InstructionState.Completed ? DateTime.Now : default(DateTime?),
                       TASK_END = strEnd,
                       TASK_END_COORD = strEnd,
                       UPDATE_TIME = DateTime.Now
                   });
            if (res !=0)
            {
                boolres =true;
            }
            return boolres;
        }



    }
}
