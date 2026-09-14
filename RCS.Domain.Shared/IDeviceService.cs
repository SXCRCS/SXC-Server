using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Shared
{
    /// <summary>
    /// 表示设备域共享服务
    /// </summary>
    public interface IDeviceService
    {
        /// <summary>
        /// 获取路径权重
        /// </summary>
        /// <param name="original">起始位置</param>
        /// <param name="destination">目标位置</param>
        /// <returns>如果路径存在，返回权重；否则为 Null</returns>
        Task<int?> RouteWeight(string original, string destination);

        /// <summary>
        /// 是否允许删除任务
        /// </summary>
        /// <param name="task">任务号</param>
        /// <returns>如果允许，返回 True；否则为 False</returns>
        Task<bool> AllowDelete(int task);



        /// <summary>
        /// Update KUn 3.0 
        /// 根据小任务号取出当前对应的Device_Task
        /// </summary>
        /// <param name="taskNumber"></param>
        /// <returns></returns>
        Task<IEnumerable<JObject>> GetInstructions(int taskNumber);
       /// <summary>
       /// Update Kun 3.0  安迈接口
       /// 通过大任务号  更新当前入库任务 终点位置
       /// </summary>
       /// <param name="task"></param>
       /// <returns></returns>
       Task<bool> updateDeviceTaskDestiation(int task,string strEnd);

        /// <summary>
        /// 修改优先级
        /// </summary>
        /// <param name="task">任务号</param>
        /// <param name="value">优先级</param>
        Task ChangePriority(int task, int value);

        /// <summary>
        /// 手动指令
        /// </summary>
        /// <param name="device">设备</param>
        /// <param name="type">类型</param>
        /// <param name="forward">目标设备</param>
        /// <param name="original">起始点</param>
        /// <param name="destination">目标点</param>
        /// <param name="parameters">指令参数</param>
        /// <param name="barcode">条码</param>
        Task ManualInstruction(string device, string type, string forward, string original, string destination, string parameters, string barcode);

        /// <summary>
        /// 自定义指令
        /// </summary>
        /// <param name="device">设备号</param>
        /// <param name="parameters">指令参数</param>
        Task CustomizeInstruction(string device, string parameters);


        /// <summary>
        /// 取出开关状态
        /// Update KUn 3.0
        /// </summary>
        /// <param name="device"></param>
        /// <param name="value"></param>
        /// <returns></returns>
       Task<bool> GetSplitBit(int device, int value);

        Task<bool> writeValue(int device, int value);
    }
}
