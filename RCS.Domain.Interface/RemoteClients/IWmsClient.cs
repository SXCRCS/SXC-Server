using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.RemoteClients
{
    /// <summary>
    /// 表示 WMS 远程客户端
    /// </summary>
    public interface IWmsClient
    {
        /// <summary>
        /// 获取任务列表
        /// </summary>
        /// <returns>待执行任务列表</returns>
        Task<IEnumerable<JObject>> GetTasks();

        Task<IEnumerable<JObject>> GetTasksHis(string id);

        /// <summary>
        /// Update KUn 3.0 
        /// 取出IO_Control 表中 等待的除去任务类型是1的任务数量
        /// </summary>
        /// <returns></returns>
        Task<IEnumerable<JObject>> GetTasksWhichWaiting();

        /// <summary>
        /// Update KUn 3.0
        /// 取出IO_CONTROL 表中所有信息
        /// </summary>
        /// <returns></returns>
        //Task<IEnumerable<JObject>> GetTasksExceptZ();
        Task<JArray> GetTasksExceptZ();
        /// <summary>
        /// 获取申请表中的值
        /// Update KUn 3.0
        /// </summary>
        /// <returns>申请数据</returns>
        Task<JArray> GetApply();

        Task<IEnumerable<JObject>> GetTasksChangeLayer();

        Task<int> GetTasksInTask(string layer);

        /// <summary>
        /// Update KUn 3.0 
        /// 删除IO_CONTROL_APPLY 表中当前行
        /// </summary>
        /// <param name="unique"></param>
        /// <returns></returns>
        Task<int> ApplyDelete(string unique);

        /// <summary>
        /// Update KUn 3.0 
        /// 删除IO_CONTROL
        /// </summary>
        /// <param name="unique"></param>
        /// <returns></returns>
        Task<int> IODelete(string unique,int Id);


        Task<int> UpdateRemark(string unique,string message);

        /// <summary>
        /// Update KUn 3.0 
        /// 当前层正在换层的车数量
        /// </summary>
        /// <param name="layer"></param>
        /// <returns></returns>
        Task<int> GetTasksChangeLayer(string layer);
        /// <summary>
        /// 有没有到当前终点的任务
        /// </summary>
        /// <param name="station"></param>
        /// <returns></returns>
        Task<int> GetApplyTasks(string station);
        /// <summary>
        /// 换层任务数
        /// </summary>
        /// <param name="station"></param>
        /// <returns></returns>
        Task<int> GetChangeLayerTasks(string station);
        /// <summary>
        /// 获取Apply 表中有没有当前值
        /// </summary>
        /// <param name="station"></param>
        /// <returns></returns>
        Task<int> GetApplyTasksInsert(string station);

        /// <summary>
        /// 获取任务列表
        /// </summary>
        /// <returns>待执行任务列表</returns>
        Task<JObject> GetTask(int id);

       /// <summary>
       /// 通过manageId  取出当前大任务所有信息
       /// </summary>
       /// <param name="strManageId"></param>
       /// <returns></returns>
        Task<JObject> GetTaskByManageId(string strManageId);

        /// <summary>
        /// 通过条码取出 车的信息
        /// </summary>
        /// <param name="barcode"></param>
        /// <returns></returns>
        Task<JObject> GetTaskByBarcode(string barcode);


        /// <summary>
        /// 取出所有换层任务数
        /// </summary>
        /// <returns></returns>
        Task<int> GetCrossTask(string vehical);

        /// <summary>
        /// 跨层任务数
        /// </summary>
        /// <param name="vehical"></param>
        /// <returns></returns>
        Task<int> GetChangeLayerTask();
        Task<int> GetManageID(string manageID);
        /// <summary>
        /// 接受任务
        /// </summary>
        /// <param name="id">任务号</param>
        Task AcceptTask(int id);

        /// <summary>
        /// 执行任务
        /// </summary>
        /// <param name="id">任务号</param>
        Task ExecuteTask(int id);

        /// <summary>
        /// Update KUn 3.0 
        /// 修改当前preStatus
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        Task<int> IOControlUpdate(string  id ,string value);
        Task<int> IOControlApplyStation(int  id ,string value);



        /// <summary>
        /// Update KUn 3.0
        /// 修改当前优先级
        /// </summary>
        /// <param name="id"></param>
        /// <param name="value"></param>
        /// <returns></returns>
        Task<int> changePriorityWmsTask(string  id ,string value);

        /// <summary>
        /// Update KUn 3.0 
        /// 异常完成
        /// </summary>
        /// <param name="id"></param>
        /// <param name="value"></param>
        /// <returns></returns>
        Task<int> UpdateErrorComplete(int id, string value);



        Task<int> cheackBarcodeRemark(int id, string value);





        Task<int> DeleteIO(int id);

        /// <summary>
        /// 四向车执行
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        Task VehicleExecuteTask(int id);

        /// <summary>
        /// Update KUn 3.0
        /// 修改IO_C 表接口字段
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        Task UpdateInterfaceIoControl(int id,string value);



        Task VehicleCompleteTask(int id);

        /// <summary>
        /// 写任务做不下去的原因（不改状态；空串 = 清掉）
        /// </summary>
        /// <param name="id">任务号</param>
        /// <param name="reason">原因</param>
        Task FailTask(int id, string reason);

        /// <summary>
        /// 取消任务
        /// </summary>
        /// <param name="id">任务号</param>
        Task CancelTask(int id);

        /// <summary>
        /// 完成任务
        /// </summary>
        /// <param name="id">任务号</param>
        Task CompleteTask(int id);

        /// <summary>
        /// 申请任务
        /// </summary>
        /// <param name="type">类型</param>
        /// <param name="warehouse">库房</param>
        /// <param name="device">设备</param>
        /// <param name="parameter">参数</param>
        /// <param name="timestamp">时间戳</param>
        Task ApplyTask(int type, int warehouse, string device, JObject parameter, DateTime timestamp);



        /// <summary>
        /// 安迈申请任务类型
        /// </summary>
        /// <param name="type"></param>
        /// <param name="requestTaskType"></param>
        /// <param name="warehouse"></param>
        /// <param name="device"></param>
        /// <param name="parameter"></param>
        /// <param name="timestamp"></param>
        /// <returns></returns>
        Task ApplyTask(int type, int requestTaskType, int warehouse, string device, JObject parameter, DateTime timestamp);


        /// <summary>
        /// RCS换层插入任务
        /// </summary>
        /// <param name="type"></param>
        /// <param name="warehouse"></param>
        /// <param name="device"></param>
        /// <param name="parameter"></param>
        /// <param name="timestamp"></param>
        /// <returns></returns>
        Task InsertTask(int type, int warehouse, string device, JObject parameter, DateTime timestamp);




        /// <summary>
        /// 接口获取任务
        /// </summary>
        /// <param name="type"></param>
        /// <param name="warehouse"></param>
        /// <param name="device"></param>
        /// <param name="parameter"></param>
        /// <param name="timestamp"></param>
        /// <returns></returns>
        Task<int> InsertAMTask(int type, int warehouse, string device, JObject parameter, DateTime timestamp);


        Task<int> InsertIO_CONTROL_HIS( JObject parameter);
    }
}
