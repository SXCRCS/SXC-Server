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
    public interface IRmsInstructionsRepository
    {
        /// <summary>
        /// 获取所有小任务
        /// </summary>
        /// <returns>设备信息</returns>
        Task<IEnumerable<Rms_instructions>> GetRMSInstructions();


        /// <summary>
        /// Update KUn 2.0 通过大任务号查出小任务
        /// </summary>
        /// <param name="longTaskNo"></param>
        /// <returns></returns>
        Task<IEnumerable<Rms_instructions>> GetRMSInstructionsByTaskNo(long longTaskNo);

        /// <summary>
        /// Update KUn 2.0 通过大任务号取出小任务的数量
        /// </summary>
        /// <param name="longTaskNo"></param>
        /// <returns></returns>
        Task<int> GetRMSInstructionsCountByTaskNo(long longTaskNo);



        /// <summary>
        /// 通过当前车号获取当前车号对应的小任务数量
        /// </summary>
        /// <param name="intVehicalNo"></param>
        /// <returns></returns>
        Task<IEnumerable<Models.Rms_instructions>> GetRMSInstructionsByVehicalNo(int intVehicalNo);


        /// <summary>
        /// Update KUn 2.0 
        /// 通过车号取出当前车号对应的小任务数量
        /// </summary>
        /// <param name="intVehicalNo"></param>
        /// <returns></returns>
        Task<int> GetRMSInstructionTaskCounto(int intVehicalNo);

        /// <summary>
        /// 获取设备信息List 集合
        /// Update KUn  2.0
        /// </summary>
        /// <returns>设备信息</returns>
        Task <List<Models.Rms_instructions>> GetRMSInstructionsList();


        Task <List<Rms_instructions>> GetInstructionsByBarcode(string barcode);



        Task <List<Models.Rms_instructions>> GetRMSInstructionscOMPLETEList();




        /// <summary>
        /// 取出当前小任务号对应的任务
        /// </summary>
        /// <param name="rmsInstructionNo"></param>
        /// <returns></returns>
        Task <List<Rms_instructions>> GetInstructionsNo(int rmsInstructionNo);





        Task <List<Rms_instructions>> GetTaskComand34(int rmsInstructionNo, int vehicle);





        /// <summary>
        /// 取出所有LockedCell 的 不为空的所有任务行 只要这个LockedCell 字段
        /// </summary>
        /// <returns></returns>
        Task <List<Rms_instructions>> GetInstructionsListByLockedCell(int intLayer);

        /// <summary>
        /// 路上有其他车的所有任务集合取出来  通过remark 查询对应remark的所有任务
        /// </summary>
        /// <param name="remark"></param>
        /// <returns></returns>
        Task<List<Rms_instructions>> GetOnWayOtherCarInstructionsList(string remark);


        /// <summary>
        /// 获取出当前任务号对应的小任务是存在
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task <Rms_instructions> GetRMSInstructionsFirst(RMSTasks task);

        /// <summary>
        /// 1.小任务号
        /// 2.WCS下发的大任务号
        /// 3.指令等级
        /// 4.执行状态
        /// 5.任务类型
        /// 6.四向车编号
        /// 7.设备指令
        /// 8.指令锁定的货位
        /// 9.终点货位
        /// 10.当前执行的货位
        /// 11.托盘条码
        /// </summary>
        /// <param name="bean"></param>
        /// <returns></returns>
        Task<bool> InsertInstructionsTask(Rms_instructions bean);

        /// <summary>
        /// 1.小任务号
        /// 2.WCS下发的大任务号
        /// 3.指令等级
        /// 4.执行状态
        /// 5.任务类型
        /// 6.四向车编号
        /// 7.设备指令
        /// 8.指令锁定的货位
        /// 9.终点货位
        /// 10.当前执行的货位
        /// 11.托盘条码
        /// </summary>
        /// <param name="bean"></param>

        Task<bool>  AStarInsertInstruction(Rms_instructions bean);
        /// <summary>
        //1.小任务号
        /// 2.WCS下发的大任务号
        /// 3.指令等级
        /// 4.执行状态
        /// 5.任务类型
        /// 6.四向车编号
        /// 7.设备指令
        /// 8.指令锁定的货位
        /// 起点货位
        /// 9.终点货位
        /// 10.当前执行的货位
        /// 11.托盘条码 
        /// 12.每条指令只能发一次 （就多个他）
        /// Kevin
        /// </summary>
        /// <param name="bean"></param>
        /// <returns></returns>
        Task<bool> InsertInstructionsTaskRD(Rms_instructions bean);

        //过安全门
        Task<bool> InsertInstructionsTaskDoor(Rms_instructions bean);
        /// <summary>
        ///  删除四向车表中的任务  通过任务号删除   删除的任务状态要小于0
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<int> DeleteInstructionsTask(RMSTasks task);

        Task<int> DeleteInstructionsFinshTask(RMSTasks task);


        /// <summary>
        ///  删除四向车表中的任务  完成时候删除所有任务
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<int> CompleteInstructionsTask(RMSTasks task);

        /// <summary>
        /// 找出当前车号对应的所有任务  按照小任务号进行升序排序
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<List<Rms_instructions>> GetRms_instructionsAsc(int rmsNo);


        /// <summary>
        ///封装的updateRemark 方法   修改小任务的remark
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<bool> UpdateAsyncInstructionRemark(Rms_instructions instr);

        /// <summary>
        /// /修改当前位置
        /// </summary>
        /// <param name="instr"></param>
        /// <param name="currentCell"></param>
        /// <returns></returns>
        Task<bool>  UpdateCurrentCell(int intNoSend, string currentCell);

         /// <summary>
         /// 通过大任务号 修改当前小任务的状态   对应的所有小任务的
         /// </summary>
         /// <param name="intStatus"></param>
         /// <param name="longTaskNo"></param>
         /// <param name="orgintStatus"></param>
         /// <returns></returns>
        Task<bool> UpdateAsyncInstructionStatus(int intStatus,long longTaskNo,int orgintStatus);


        /// <summary>
        /// 修改任务状态   订阅部分更新四向车任务状态的
        /// </summary>
        /// <param name="intStatus"></param>
        /// <param name="longTaskNo"></param>
        /// <returns></returns>
        Task<bool> UpdateInstructionStatus(int intStatus,int longTaskNo);



     
        /// <summary>
        /// 直行+ 直行修改任务 终点
        /// </summary>
        /// <param name="instr"></param>
        /// <param name="intTaskNo"></param>
        /// <returns></returns>

        Task<bool> UpdateInstructionRunAndRun(Rms_instructions instr,int intTaskNo,int intTaskNo2, string current_cell);
        /// <summary>
        /// 更新当前小任务的起点 锁定货位 和 备注
        /// </summary>
        /// <param name="instr"></param>
        /// <returns></returns>
        Task<bool> UpdateInstructionStartCellandLockCellandRemark(Rms_instructions instr);

        Task<bool> UpdateInstructionDStartCellandLockCellandRemark(Rms_instructions instr);

        Task<bool> UpdateDoorFlag(int number ,string openDoorFast);
        /// <summary>
        /// 根据任务号修改remark
        /// </summary>
        /// <param name="instr"></param>
        /// <param name="remark"></param>
        /// <returns></returns>
        Task<bool> UpdateRmsInstrRemak(Rms_instructions instr,string remark);

        Task<bool> UpdateLastLocked(Rms_instructions instr,string strLastLocked);

        Task<bool> UpdateLockedcell(Rms_instructions instr,string strLastLocked);

        /// <summary>
        /// 修改remark 和 status
        /// </summary>
        /// <param name="instr"></param>
        /// <param name="remark"></param>
        /// <returns></returns>
        Task<bool> UpdateRmsInstrRemakAndStatus(Rms_instructions instr,string remark,int intStatus);

        /// <summary>
        /// 修改备注和 状态
        /// </summary>
        /// <param name="instr"></param>
        /// <param name="remark"></param>
        /// <param name="intStatus"></param>
        /// <returns></returns>
        Task<bool> UpdateRmsInstrStatusAndremark(Rms_instructions instr,string remark,int intStatus);
        /// <summary>
        /// 修改已经发送的任务状态
        /// </summary>
        /// <param name="rms_Instructions"></param>
        /// <returns></returns>
        Task<bool> updateRmsStatusSending(Rms_instructions rms_Instructions);


       /// <summary>
       /// 修改发送任务的时间 
       /// </summary>
       /// <param name="rms_Instructions"></param>
       /// <returns></returns>
        Task<bool> updateRmsSendTime(Rms_instructions rms_Instructions);
        Task<bool> updateInslastTime(Rms_instructions rms_Instructions);

        /// <summary>
        /// 每次发送的时候 更新 新的小任务号
        /// </summary>
        /// <param name="rms_Instructions"></param>
        /// <returns></returns>
        Task<bool> updateRmsSendinstructions_no_send(Rms_instructions rms_Instructions,int instructions_no_send);




        //给下一条小任务加标识 标识是当前任务号

        Task<bool> updateForwardRunAndRun(int nextinstructions_no,int curinstructions_no);






        /// <summary>
        ///  修改remark 和 level
        /// </summary>
        /// <param name="instr"></param>
        /// <returns></returns>
        Task<bool> UpdateRmsInstrRemakAndTaskLevel(Rms_instructions instr);



        /// <summary>
        /// 修改任务优先级 通过小任务号
        /// </summary>
        /// <param name="instr"></param>
        /// <returns></returns>
        Task<bool> UpdateRmsInstrTaskLevel(Rms_instructions instr, int intTaskLevel);

        /// <summary>
        /// 更新当前小任务的命令字
        /// </summary>
        /// <param name="instr"></param>
        /// <param name="remark"></param>
        /// <param name="intStatus"></param>
        /// <returns></returns>
        Task<bool> UpdateRmsInstrDeviceCommand(int intInstructionNo,int intCommand);



        /// <summary>
        /// 直行加直行的修改
        /// 
        /// </summary>
        /// <param name="intInstructionNo"></param>
        /// <param name="intCommand"></param>
        /// <returns></returns>
        Task<bool> UpdateRmsInstrForwardAndForward(Rms_instructions instr, string remainingString, string subsetString, string endPoint);

       /// <summary>
       /// 循环直行+直行
       /// Update KUn 3.0
       /// </summary>
       /// <param name="instr"></param>
       /// <param name="remainingString"></param>
       /// <param name="subsetString"></param>
       /// <param name="endPoint"></param>
       /// <returns></returns>
        Task<bool> UpdateRmsInstrForwardAndForwardMore(Rms_instructions instr, string remainingString, string subsetString, string endPoint);
        /// <summary>
        /// 通过大任务号 删除对应的小任务
        /// </summary>
        /// <param name="instr"></param>
        /// <param name="remark"></param>
        /// <param name="intStatus"></param>
        /// <returns></returns>
        Task<int> DeleteInstructionTask(long intTaskNo);


        /// <summary>
        /// 删除对应的小任务
        /// </summary>
        /// <param name="intInstructionNo"></param>
        /// <returns></returns>
        Task<int> DeleteInstructionTaskByInstructionNo(int intInstructionNo);

        /// <summary>
        /// 报完成当前任务
        /// </summary>
        /// <param name="instr"></param>
        /// <param name="remark"></param>
        /// <param name="intStatus"></param>
        /// <returns></returns>
        Task<bool> CompleteInstructionTask(int intTaskNo,int intInsNo,string remark,int intStatus);
        /// <summary>
        /// 通过TaskNo查出时时当前小任务的数量
        /// </summary>
        /// <param name="intTaskNo"></param>
        /// <returns></returns>
        Task<IEnumerable<Rms_instructions> >SelectByTaskNo(long intTaskNo);

        /// <summary>
        /// 通过小任务号查出当前的小任务
        /// </summary>
        /// <param name="intTaskNo"></param>
        /// <returns></returns>
        Task<IEnumerable<Rms_instructions> > SelectByinstructions_no(int intInstructions_no);

        /// <summary>
        /// PLC上报的RCS下发的任务号  
        /// </summary>
        /// <param name="intInstructions_no_send"></param>
        /// <returns></returns>
        Task<List<Rms_instructions>> SelectByinstructions_no_send(int intInstructions_no_send);
        /// <summary>
        /// 通过优先级找出在途中有任务的
        /// </summary>
        /// <param name="RouteHaveGood"></param>
        /// <returns></returns>
        Task<IEnumerable<Rms_instructions> > SelectByInstructionsLevel(int RouteHaveGood);
       
        /// <summary>
        /// 当前小任务对应的车号对应的任务已经有发送过的了  有就不能再发
        /// </summary>
        /// <param name="intInstructions_no"></param>
        /// <returns></returns>
        Task<List<Rms_instructions>> HasBeenSend(int intRmsNo);



        Task<List<Rms_instructions>> InstructionsTaskStatus(int instructions_no);


        /// <summary>
        /// 取出当前小任务的所有信息
        /// </summary>
        /// <param name="instructions_no"></param>
        /// <returns></returns>
        Task<List<Rms_instructions>> InstructionsAllInfo(int instructions_no);



    }
}
