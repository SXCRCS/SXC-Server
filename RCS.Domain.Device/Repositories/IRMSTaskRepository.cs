using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Repositories
{
    /// <summary>
    /// 表示设备仓库
    /// </summary>
    public interface IRMSTaskRepository
    {
        /// <summary>
        /// 取出所有任务  2.0
        /// Update KUn  
        /// 名字是彩蛋
        ///  正常因该起任务表
        /// </summary>
        /// <returns></returns>
        Task<IEnumerable<Models.RMSTasks>> GetDevices();



        /// <summary>
        /// 取出当前车避让和充电任务的
        /// </summary>
        /// <param name="rMSTasks"></param>
        /// <returns></returns>
        Task<IEnumerable<Models.RMSTasks>> GetAvoidtask(RMSTasks rMSTasks);

     
        /// <summary>
        /// 取出当前任务避让任务的原任务条码
        /// </summary>
        /// <param name="rmsTasks"></param>
        /// <returns></returns>
        Task<List<Models.RMSTasks>> GetAvoidtaskOrigin(RMSTasks rmsTasks);


        /// <summary>
        /// 取出当前货位组对应的起点终点的所有任务
        /// Update KUn 2.0
        /// </summary>
        /// <param name="strSameGroup"></param>
        /// <returns></returns>
        Task<List<RMSTasks>> GetAllTaskSameGroup(string strSameGroup);

        /// <summary>
        /// 取出当前货位组对应的起点终点的所有任务 除去自己的当前任务的
        /// Update KUn 2.0
        /// </summary>
        /// <param name="strSameGroup"></param>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<List<RMSTasks>> GetAllTaskSameGroupExceptSelf(string strSameGroup, RMSTasks task);


        /// <summary>
        /// 取出当前字符串中货位  对应的起点和终点的所有任务
        /// </summary>
        /// <param name="groupOtherCellsCode"></param>
        /// <returns></returns>
        Task<List<Models.RMSTasks>> GetAllTaskOtherCellHaveTask(string groupOtherCellsCode);

        /// <summary>
        /// 取出未分车的任务数
        /// </summary>
        /// <returns></returns>

        Task<IEnumerable<RMSTasks>> GetAllNotBusyTasK();



        /// <summary>
        /// 取出当前所有任务
        /// </summary>
        /// <returns></returns>
        Task<IEnumerable<RMSTasks>> GetAllOutTasK(int intlayer);
        Task<IEnumerable<RMSTasks>> GetAllOutTasKWaitCar(int intlayer);


        Task<IEnumerable<RMSTasks>> GetAllJustOutTasK(int intlayer);

        /// <summary>
        /// 取出所有入库任务
        /// </summary>
        /// <param name="intlayer"></param>
        /// <returns></returns>
        Task<IEnumerable<RMSTasks>> GetAllIntTasK(int intlayer);


        /// <summary>
        /// 取出所有充电位置
        /// </summary>
        /// <param name="charingStation"></param>
        /// <returns></returns>
        Task<List<RMSTasks>> SelectAllChargingTask(string charingStation);



        /// <summary>
        /// 取出所有已经分车的任务
        /// </summary>
        /// <returns></returns>
        Task<IEnumerable<RMSTasks>> GetAllBusyTasK(int intLayer);



        Task<IEnumerable<RMSTasks>> GetOriPalletTask(int intLayer);



        Task<List<RMSTasks>> GetTaskExceptSelf(int intRmsid ,long taskNo);


        /// <summary>
        /// 取出小于5的所有任务 当前层
        /// </summary>
        /// <returns></returns>
        Task<List<RMSTasks>> GetAllBusyTasKLittleThan5(int intLayer);


        /// <summary>
        /// 有没有任务终点是到这的任务
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        Task<IEnumerable<RMSTasks>> SelectEndCellTasK(string cell);


        /// <summary>
        /// 查询有没有当前条码的避让任务
        /// </summary>
        /// <param name="oriPallbarcode"></param>
        /// <returns></returns>
        Task<List<RMSTasks>> SelectAnotherAvoid(string oriPallbarcode);


        /// <summary>
        /// Update KUn 4.0 查出当前条码的所有任务
        /// </summary>
        /// <param name="Pallbarcode"></param>
        /// <returns></returns>
        Task<List<RMSTasks>> SelecTaskByPalletBarcode(string Pallbarcode);


        /// <summary>
        /// 取出RMS_Task 表中的所有任务
        /// </summary>
        /// <returns>设备信息</returns>
        Task <List<Models.RMSTasks>> GetDevicesList();


        Task <List<Models.RMSTasks>> GetTaskList();


        Task <List<Models.RMSTasks>> GetDevicesCompleteList();


        Task <List<Models.RMSTasks>> GetDevicesSelectRMSList();


        Task <List<Models.RMSTasks>> GetUpAndDownRMSList();


        /// <summary>
        /// 取出所有有避让任务的四向车
        /// </summary>
        /// <param name="thisLianRms"></param>
        /// <returns></returns>
        Task <List<Models.RMSTasks>> GetAllVehicalHas100(string thisLianRms);



        /// <summary>
        ///  Update KUn 取出当前车的所有任务  2.0
        /// </summary>
        /// <param name="intVehicleNo"></param>
        /// <returns></returns>
        Task<List<RMSTasks>> GetCurrentVehicleTask(int intVehicleNo);



        /// <summary>
        /// 当前任务没分车 =>查询出所有信息
        /// Update KUn 2.0 判断当前任务分车没
        /// </summary>
        /// <returns></returns>
        Task <List<Models.RMSTasks>> GetSpecialTaslList(long TaskNo);




        /// <summary>
        /// 封装的Update方法 用来更新表中的数据 Kevin
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<bool> UpdateAsyncRemark(RMSTasks task);


        /// <summary>
        /// 更新带版本号的remark
        /// Update KUn 2.0
        /// </summary>
        /// <param name="task"></param>
        /// <param name="Origuid"></param>
        /// <param name="newGuid"></param>
        /// <returns></returns>
        Task<bool> UpdateRmstaskRemark(RMSTasks task, string Origuid, string newGuid, string remark);


        /// <summary>
        /// 查询Remark表的remarkGuid字段
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<string> GetGuid(RMSTasks task);


        /// <summary>
        /// 修改避让次数
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<bool> UpdateBrBackCount(RMSTasks task);





        /// <summary>
        /// Update KUn 2.0  修改任务 修改异常任务标识  和 状态  提示当前任务异常
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<bool> UpdateRemarkAndErrorSplit(RMSTasks task);




        /// <summary>
        /// 只修改异常状态和备注
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<bool> UpdateRemarkAndErrorSplitOnly(RMSTasks task);






        /// <summary>
        /// 通过车号找出当前已经分车的任务  Kevin
        /// Update KUn 2.0 通过车号选出已经分车的任务
        /// </summary>
        /// <param name="rms"></param>
        /// <returns></returns>
        Task<List<Models.RMSTasks>> GetRmsTask(Rms_vehicles rms);

        /// <summary>
        /// Update KUn 2.0
        /// 取出当前车号对应的任务
        /// </summary>
        /// <param name="rms"></param>
        /// <returns></returns>
        Task<int> GeVehicleNumberTask(Rms_vehicles rms);


       /// <summary>
       /// 按任务号查出没分车的任务 2.0
       /// Update KUn
       /// </summary>
       /// <param name="longTaskNo">WCS任务号</param>
       /// <returns></returns>
        Task<List<Models.RMSTasks>> CheckVehical(long longTaskNo);


        /// <summary>
        /// RMS大任务的运行时间
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        Task RmsTaskRunInstruction(long longTaskNo);

        /// <summary>
        /// 取出当前大任务  通过大任务号
        /// Update KUn 2.0
        /// </summary>
        /// <param name="intTaskNo"></param>
        /// <returns></returns>
        Task<RMSTasks> GetRmsTaskByTaskNo(long intTaskNo);
        /// <summary>
        /// 修改updateRmsStatus
        /// </summary>
        /// <param name="taskId"></param>
        /// <param name="intUpdateNumberF"></param>
        /// <param name="intUpdateNumber2"></param>
        /// <returns></returns>
        Task<bool> updateRmsStatus(RMSTasks taskId, int intUpdateNumberF, int intUpdateNumber2);

        /// <summary>
        /// 测试跑货位用
        /// </summary>
        /// <param name="taskId"></param>
        /// <param name="strStart"></param>
        /// <param name="status"></param>
        /// <returns></returns>
        Task<bool> updateRmsStatusAndStartTesting(RMSTasks taskId, string  strStart, int status);

        /// <summary>
        /// 跑货位用
        /// </summary>
        /// <param name="taskId"></param>
        /// <param name="strStart"></param>
        /// <returns></returns>
        Task<bool> updateRmsStartTesting(RMSTasks taskId, string strStart);


        //Task<bool> updateRmsLastRmsHandleTime(RMSTasks task);

        // 2.同时修改对应大任务状态为 0  选中车号清 0
        /// <summary>
        /// 2.同时修改对应大任务状态为 0  选中车号清 0
        /// </summary>
        /// <param name="taskno"></param>
        /// <returns></returns>
        Task<bool> updateRmsStatusAndClearVehicalNo(long taskno);

      

        /// <summary>
        /// updateRmsStatus
        /// </summary>
        /// <param name="taskId"></param>
        /// <returns></returns>
        Task<bool> updateRmsStatus(RMSTasks taskId);


        /// <summary>
        ///手动删除
        /// </summary>
        /// <param name="taskId"></param>
        /// <returns></returns>
        Task<bool> updateRmsStatusBayHand(long taskId, int status);


        Task<bool> updateRmsStatusAndCancle(RMSTasks taskId);


        Task<bool> updateChangerLayerLockedOut(long taskNo);

        Task<bool> updateChangerLayerLockedIn(long taskNo);

        /// <summary>
        /// 更新任务状态 通过状态 条码  和 车号
        /// </summary>
        /// <param name="intStatus"></param>
        /// <param name="strPalletBarcode"></param>
        /// <param name="intRmsNo"></param>
        /// <returns></returns>
        Task<bool> updateRmsStatusByRmsNoAndBarcode(int intStatus,int intRmsNo);
        /// <summary>
        /// 更新当前大任务得开始时间
        /// </summary>
        /// <param name="taskId"></param>
        /// <returns></returns>
        Task<bool> updateRmsStartTime(int TaskNo, DateTime start_time);



        /// <summary>
        /// 修改任务的优先级
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<bool> UpdateAsyncTaskLevel(RMSTasks task);


        /// <summary>
        /// 修改错误标识 Kevin
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<bool> UpdatErrorSplitStatus(RMSTasks task);

        /// <summary>
        /// 修改任务优先级和备注
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<bool> UpdateAsyncTaskLevelAndReamrk(RMSTasks task);


        /// <summary>
        /// Update KUn 2.0 需要被替换的方法
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<bool> UpdateErrorAndReamrk(RMSTasks task);

        /// <summary>
        /// Update KUm 2.0 
        /// 统一时序更新错误信息和错误代码
        /// </summary>
        /// <param name="task"></param>
        /// <param name="oriGuid"></param>
        /// <param name="newGuid"></param>
        /// <returns></returns>
        Task<bool> UpdateRmstaskRemarkAndError(RMSTasks task, string oriGuid, string  newGuid, string remark);


        /// <summary>
        /// 主要更新RmSTask  1.任务状态  2. 车号ID 和NO  3.备注
        ///OOk Update KUn 2.0
        /// </summary>
        /// <param name="rMSTasks"></param>
        /// <returns></returns>
        Task<bool> AlreadSelectRmsUpdate(RMSTasks rMSTasks);

        /// <summary>
        /// Update KUn 3.0主要更新RmSTask  1.任务状态  2. 当前位置  3.备注
        /// </summary>
        /// <param name="rMSTasks"></param>
        /// <returns></returns>
        Task<bool> RmsUpdateCurrentL(RMSTasks rMSTasks);


        /// <summary>
        /// WmsFlag  修改RMSTask
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<bool> UpdateAsyncTaskFlag(RMSTasks task,int flag);



        /// <summary>
        /// 修改避让次数  更新过去  死锁里面增加的
        /// </summary>
        /// <param name="Task_id"></param>
        /// <param name="intBrCount"></param>
        /// <returns></returns>
        Task<bool> UpdateAsyncBrBack(long taskNo, int intBrCount);




        /// <summary>
        /// 修改车号和ID  和 remark
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<bool> UpdateAsyncRMSIDandNo(RMSTasks task);

        /// <summary>
        /// Update KUn 2.0 修改车步骤
        /// </summary>
        /// <param name="taskNo"></param>
        /// <param name="intStatus"></param>
        /// <returns></returns>
        Task<bool> UpdateRmstaskStep(long taskNo,int intStatus,int intVehicle);

        /// <summary>
        /// 利用任务号删除任务 Kevin
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
         Task <int>  DeleteRmsTask(RMSTasks task );

        /// <summary>
        /// 前端界面删除小任务
        /// </summary>
        /// <param name="taskNo"></param>
        /// <returns></returns>
         Task <int>  DeleteRmsTaskByTaskNo(long taskNo );

        /// <summary>
        /// 返回有没有当前终点的所有任务
        /// </summary>
        /// <param name="EndCell"></param>
        /// <returns></returns>
        Task<IEnumerable<RMSTasks>> GetRMSTasks(string EndCell);
        /// <summary>
        /// 判断有没有当前货位为起点的RMS任务  没分车的 kevin
        /// </summary>
        /// <param name="startCell"></param>
        /// <returns></returns>
        Task <RMSTasks> GetRMSTasksStart(string startCell);



        /// <summary>
        /// 查出没分车的起点是当前起点的任务Kevin
        /// </summary>
        /// <param name="startCell"></param>
        /// <returns></returns>
        Task<IEnumerable<RMSTasks>> GetRMSTasksStartCount(string startCell);
        /// <summary>
        /// 四向车有无避让任务
        /// </summary>
        /// <param name="startCell"></param>
        /// <returns></returns>
        Task<IEnumerable<RMSTasks>> GetRMSTaskAlreadyHaveAviod(string rmsNo);

        /// <summary>
        /// 通过当前任务号查询出对应的大任务 Kevin
        /// </summary>
        /// <param name="startCell"></param>
        /// <returns></returns>
        Task<IEnumerable<RMSTasks>> GetRMSTaskNoAlreadyExist(long rmsTaskNo);
        /// <summary>
        /// 通过当前任务号查询对应rms大任务
        /// </summary>
        /// <param name="rmsTaskNo"></param>
        /// <returns></returns>
        Task<RMSTasks> GetRMSTaskNo(long rmsTaskNo);


        /// <summary>
        /// 插入大避让任务
        /// </summary>
        /// <param name="rMSTasks"></param>
        /// <returns></returns>
        Task<bool> RMSInsertNewTask(RMSTasks rMSTasks);

        /// <summary>
        /// 从T_BASE_DEVICE 表中取出大任务插入
        /// </summary>
        /// <param name="rMSTasks"></param>
        /// <returns></returns>
        Task<bool> RMSInsertDeviceTask(RMSTasks rMSTasks);
        /// <summary>
        /// 通过车号寻找当前车的任务
        /// </summary>
        /// <param name="intRmsNo"></param>
        /// <returns></returns>
        Task<List<Models.RMSTasks>> GetRmsTaskFromNo(int intRmsNo);

        /// <summary>
        /// 找出当前车的避让任务  
        /// </summary>
        /// <param name="intRmsNo"></param>
        /// <returns></returns>
        Task<List<Models.RMSTasks>> GetRmsAvoidTaskByVheNO(int intRmsNo);

        /// <summary>
        /// 通过当前层获取当前层的全部出库任务
        /// </summary>
        /// <param name="intLayer"></param>
        /// <returns></returns>
        Task<List<Models.RMSTasks>> SelectTaskCountByLayer(int intLayer);


        /// <summary>
        /// 通过任务类型和层取出当前到达四项车部分的任务
        /// 优化后的方法
        /// Update KUn 2.0
        /// </summary>
        /// <param name="intLayer"></param>
        /// <returns></returns>
        Task<List<RMSTasks>> AllInboundTaskThroughLayers(int intLayer, int intTaskKind);

        /// <summary>
        /// 当前层已经选车的任务数量
        /// </summary>
        /// <param name="intLayer"></param>
        /// <param name="intTaskKind"></param>
        /// <returns></returns>
        Task<List<RMSTasks>> AllSelectCarTaskThroughLayers(int intLayer, int intTaskKind);

        /// <summary>
        /// Update KUn 2.0
        /// 有到当前终点的任务 并且任务步骤是3以上的
        /// </summary>
        /// <param name="endCell"></param>
        /// <returns></returns>
        Task<int> taskEndpointsArrHere(params string [] endCell);

        /// <summary>
        /// Update KUn 2.0
        /// 有执行到当前终点的任务步骤是小于3的
        /// </summary>
        /// <param name="endCell"></param>
        /// <returns></returns>
        Task<int> taskEndpointsArrHereUnderThree(params string [] endCell);
    }
}
