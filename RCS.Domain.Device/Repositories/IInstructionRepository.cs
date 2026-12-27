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
        /// 发送指令：只有还是“待发”的才改成“已发送”并写上指令号
        /// </summary>
        /// <param name="id">标识</param>
        /// <param name="number">指令号</param>
        /// <returns>改到没有；没改到 = 已被取消、完成，或已经发过，不能再发</returns>
        Task<bool> SendInstruction(int id, int number);

        /// <summary>
        /// 优先指令
        /// </summary>
        /// <param name="task">任务号</param>
        /// <param name="priority">优先级</param>
        Task PrioritizeInstructions(int task, int priority);

        /// <summary>
        /// 更新状态：现在是 from 里的某个状态才改
        /// </summary>
        /// <param name="id">标识</param>
        /// <param name="state">状态</param>
        /// <param name="from">原来必须是什么状态</param>
        /// <param name="error">错误信息</param>
        /// <returns>改到没有；没改到的不能接着往下做</returns>
        Task<bool> UpdateState(int id, InstructionState state, InstructionState[] from, string error = null);

        /// <summary>
        /// 改终点：这张四向车单的四向车指令，终点跟着业务单一起改
        /// </summary>
        /// <param name="task">控制单号</param>
        /// <param name="number">指令号</param>
        /// <param name="cell">新终点货位</param>
        /// <param name="device">新终点巷道</param>
        Task ChangeDestination(int task, int number, string cell, string device);


        Task UpdateCurrentLocation(int id, string currentLocation);
    }
}
