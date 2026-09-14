using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Repositories
{
    /// <summary>
    /// 表示指令仓库
    /// </summary>
    public interface IInstructionRepository
    {
        /// <summary>
        /// 获取指令
        /// </summary>
        /// <param name="filter">过滤项</param>
        /// <returns>指令</returns>
        Task<IEnumerable<Instruction>> GetInstructions(params (string property, object value)[] filter);

        /// <summary>
        /// 获取指令
        /// </summary>
        /// <param name="filter">过滤项</param>
        /// <returns>指令</returns>
        Task<Instruction> GetInstruction(params (string property, object value)[] filter);


        Task<Instruction> GetInstructionByDeviceID(string device);

        /// <summary>
        /// 判断除了自己之外的执行了的提升机任务
        /// </summary>
        /// <param name="device"></param>
        /// <param name="taskGroup"></param>
        /// <returns></returns>
        Task<IEnumerable<Instruction>> GetInstructionElevatorTask(string device, int taskGroup);
        /// <summary>
        /// 获取出所有四向车的任务 
        /// 任务状态都是
        /// </summary>
        /// <returns></returns>
        Task<IEnumerable<JObject>> GetFourVehicleInstruction();
        /// <summary>
        /// 创建指令
        /// </summary>
        /// <param name="instruction">指令</param>
        /// <returns>标识</returns>
        Task<int> CreateInstruction(Instruction instruction);

        /// <summary>
        /// 删除指令
        /// </summary>
        /// <param name="number">指令号</param>
        Task DeleteInstruction(params int[] id);

        /// <summary>
        /// 发送指令
        /// </summary>
        /// <param name="id">标识</param>
        /// <param name="number">指令号</param>
        Task SendInstruction(int id, int number);

        Task SendInstructionAM(int id, int number);

        /// <summary>
        /// 运行指令
        /// </summary>
        /// <param name="id">标识</param>
        Task RunInstruction(int id);

        /// <summary>
        /// 优先指令
        /// </summary>
        /// <param name="task">任务号</param>
        /// <param name="priority">优先级</param>
        Task PrioritizeInstructions(int task, int priority);

        /// <summary>
        /// 更新状态
        /// </summary>
        /// <param name="id">标识</param>
        /// <param name="state">状态</param>
        /// <param name="error">错误信息</param>
        Task UpdateState(int id, InstructionState state, string error = null);


        Task UpdateCurrentLocation(int id, string currentLocation);

        /// <summary>
        /// Update KUn 3.0 
        /// 更新任务状态和终点
        /// </summary>
        /// <param name="id"></param>
        /// <param name="state"></param>
        /// <param name="error"></param>
        /// <param name="strEnd"></param>
        /// <returns></returns>
        Task<bool> UpdateStateAndEnd(int id, InstructionState state, string strEnd ,string error = null);
    }
}
