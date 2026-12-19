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
        /// 校验搬运任务的起终点：货位要是 WCS_CELL 里的普通货位，两端设备之间要有可用路径
        /// </summary>
        /// <param name="original">起点（货位「层-列-排」或站台设备号）</param>
        /// <param name="destination">终点（同上）</param>
        /// <returns>不能搬运的原因；可以搬运返回 Null</returns>
        Task<string> CheckTransport(string original, string destination);

        /// <summary>
        /// 取消 WMS 任务：已拆成指令的删指令组（四向车任务一起撤销，任务转 900），还没拆的直接删任务
        /// </summary>
        /// <param name="task">任务号（IO_CONTROL.CONTROL_ID）</param>
        /// <returns>是否成功</returns>
        Task<bool> CancelTask(int task);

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
