using Kean.Application.Command.ViewModels;
using Newtonsoft.Json.Linq;
using System;
using System.Threading.Tasks;

namespace Kean.Application.Command.Interfaces
{
    /// <summary>
    /// 表示设备命令服务
    /// </summary>
    public interface IDeviceService
    {

        /// <summary>
        /// KingKUn-R：设备指令生成作业  版本：2026-12-22
        /// </summary>
        System.Threading.Tasks.Task GenerateInstruction();



        /// <summary>
        /// 字典配置 sys_dict_data 的接口
        /// 
        /// </summary>
        /// <returns></returns>
        System.Threading.Tasks.Task InitDictDataRep();

        /// <summary>
        /// 接受连接
        /// </summary>
        /// <param name="id">连接 ID</param>
        /// <param name="broadcastHandler">广播处理程序</param>
        /// <returns>确认数据</returns>
        Task<JObject> AcceptConnection(string id, Func<JObject, System.Threading.Tasks.Task> broadcastHandler);

        /// <summary>
        /// 建立连接
        /// </summary>
        /// <param name="type">连接类型</param>
        /// <returns>终结器</returns>
        Task<Func<System.Threading.Tasks.Task>> CreateConnection(string type);



        /// <summary>
        /// 四向车连接
        /// </summary>
        /// <param name="type"></param>
        /// <returns></returns>
        Task<Func<System.Threading.Tasks.Task>> CreateConnectionFour(string type, string vehicalNo);

        /// <summary>
        /// 建立 TCP 设备连接
        /// </summary>
        /// <param name="type">连接类型</param>
        /// <returns>终结器</returns>
        Task<Func<System.Threading.Tasks.Task>> CreateConnectionTcp(string type);

   

        /// <summary>
        /// 发送指令
        /// </summary>
        System.Threading.Tasks.Task SendInstruction();

        /// <summary>
        /// 获取T_DEVICE_TASK任务
        /// </summary>
        /// <returns></returns>
        System.Threading.Tasks.Task AutoGetManageTask();
        /// <summary>
        /// 完成指令组
        /// </summary>
        System.Threading.Tasks.Task CompleteInstruction();

        /// <summary>
        /// 禁用单车
        /// </summary>
        /// <returns></returns>
        System.Threading.Tasks.Task ManualForbiddenSingleVehicles(int Vehicle, string strForbidden);


        /// <summary>
        /// 手动删除RMSTask大任务
        /// </summary>
        /// <param name="id"></param>
        /// <param name="vehicles"></param>
        /// <returns></returns>
        System.Threading.Tasks.Task ManualRmsTaskDelete(long id, int? vehicles);

        /// <summary>
        /// 手动修改四向车步骤
        /// Update KUn 2.0
        /// </summary>
        /// <param name="id"></param>
        /// <param name="vehicles"></param>
        /// <returns></returns>
        Task<Failure> ManualRmsTaskStep(long id, int vehicles,int status,int taskKind);

        /// <summary>
        /// 安全门
        /// </summary>
        /// <returns></returns>
        System.Threading.Tasks.Task AutoSafeDoorTask();

        /// <summary>
        /// 自动申请空托盘
        /// </summary>
        /// <returns></returns>
        System.Threading.Tasks.Task AutoEmptyApplyTask();

        /// <summary>
        /// 修改货位状态
        /// </summary>
        /// <returns></returns>
        System.Threading.Tasks.Task ManualUpdateCellStatus(string id,bool loaded);

        /// <summary>
        /// 修改站台模式 WMS调用切换
        /// </summary>
        /// <param name="device"></param>
        /// <param name="mode"></param>
        /// <returns></returns>
        System.Threading.Tasks.Task<bool> stationModeUpdate(string device, int mode);


        /// <summary>
        /// 禁用所有车辆
        /// </summary>
        /// <param name="loaded"></param>
        /// <returns></returns>
        Task<bool> ManualForbiddenVehicles(bool loaded);

        /// <summary>
        /// 手动指令
        /// </summary>
        /// <param name="device">设备</param>
        /// <param name="type">类型</param>
        /// <param name="id">指令标识</param>
        /// <param name="forward">目标设备</param>
        /// <param name="original">起始点</param>
        /// <param name="destination">目标点</param>
        /// <param name="parameters">指令参数</param>
        /// <param name="barcode">条码</param>
        /// <returns>失败信息；执行说明（手动换层是已下发还是排队，其他指令为空）</returns>
        Task<(Failure Failure, string Message)> ManualInstruction(string device, string type, int? id, string forward, string original, string destination, string parameters, string barcode);



        /// <summary>
        /// 四向车手动指令
        /// </summary>
        /// <param name="device"></param>
        /// <param name="type"></param>
        /// <param name="id"></param>
        /// <param name="forward"></param>
        /// <param name="original"></param>
        /// <param name="destination"></param>
        /// <param name="parameters"></param>
        /// <param name="barcode"></param>
        /// <returns></returns>
        Task<Failure> ManualRmsTask(  long id, string device, string type, string forward, string OriginalCoordinate, string DestinationCoordinate, int status,
            int taskKind, string barcode, string parameters);


        /// <summary>
        /// 删除指令
        /// </summary>
        /// <param name="id">指令标识</param>
        /// <param name="operator">取消人</param>
        /// <returns>失败信息；控制单号、条码、是否按整单取消（写操作日志用）</returns>
        Task<(Failure Failure, int Control, string Barcode, bool Whole)> DeleteInstruction(int id, string @operator);


        /// <summary>
        /// 修改路径状态
        /// intFlag 标识是1
        /// </summary>
        /// <param name="id"></param>
        /// <param name="intFlag"></param>
        /// <param name="status"></param>
        /// <returns></returns>
        Task<Failure> UpdateRouteStatus(int id, int intFlag, string status, string @operator = null);

        /// <summary>
        /// 完成指令
        /// </summary>
        /// <param name="id">指令标识</param>
        /// <param name="operator">完成人</param>
        /// <returns>失败信息</returns>
        Task<(Failure Failure, int Control, string Barcode, bool Whole)> CompleteInstruction(int id, string @operator);

        /// <summary>
        /// 启停设备
        /// </summary>
        /// <param name="id">设备号</param>
        /// <param name="enabled">可用性</param>
        /// <returns>失败信息</returns>
        Task<Failure> EnableDevice(string id, bool enabled, string @operator = null);

        /// <summary>
        /// 应答设备
        /// </summary>
        /// <param name="id">设备号</param>
        /// <returns>失败信息</returns>
        Task<Failure> AcknowledgeDevice(string id);

        /// <summary>
        /// 重置设备
        /// </summary>
        /// <param name="id">设备号</param>
        /// <returns>失败信息</returns>
        Task<Failure> ResetDevice(string id);

        /// <summary>
        /// 置位 / 清除站台逻辑有货（只改标记，不写 PLC）
        /// </summary>
        /// <param name="id">设备号</param>
        /// <param name="hasGoods">true = 置位，false = 清除</param>
        /// <returns>失败信息</returns>
        Task<Failure> SetLogicGoods(string id, bool hasGoods);

        /// <summary>
        /// 刷新设备
        /// </summary>
        /// <param name="id">设备号</param>
        /// <returns>失败信息</returns>
        Task<Failure> RefreshDevice(string id);
    }
}
