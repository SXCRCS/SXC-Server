using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Repositories
{
    /// <summary>
    /// 表示设备仓库
    /// </summary>
    public interface ICellCommonRepository
    {
        /// <summary>
        /// 获取所有的货位信息
        /// </summary>
        /// <returns>设备信息</returns>
        Task<List<WCSCELL>> GetCell();


        /// <summary>
        /// 检查要发送的指令，经过的坐标是否被其他车锁定
        /// </summary>
        /// <param name="intlayer"></param>
        /// <param name="willLockCell"></param>
        /// <param name="intVehicleNo"></param>
        /// <returns></returns>
        Task<List<WCSCELL>> GetCurLayerLockedCell(int intlayer,string willLockCell,int intVehicleNo);



        /// <summary>
        /// 货位编码查询当前货位信息Kevin
        /// </summary>
        /// <param name="cellCode"></param>
        /// <returns></returns>
        Task <WCSCELL> GetCellFromZXY(string cellCode);
        /// <summary>
        /// 货位编码查询当前货位信息 
        /// </summary>
        /// <param name="z层"></param>
        /// <param name="x排"></param>
        /// <param name="y列"></param>
        /// <returns></returns>
        Task<WCSCELL> GetCellFromZXY(int z, int x, int y);
        /// <summary>
        /// 货位组，同一组货位的标志
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        Task<List<WCSCELL>> GetGroupCell(WCSCELL cell);
        /// <summary>
        /// conveyor  是输送线配置 cell_code_wms WMS货位编码
        /// </summary>
        /// <param name="conveyor"></param>
        /// <returns></returns>
        Task<WCSCELL> GetCellFromConveyor(int conveyor);

        /// <summary>
        /// 查出同组货位的数量
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        Task<int> GetSameGroupCellCount(WCSCELL cell);
        /// <summary>
        /// 取出同组货位中除了当前货位的所有货位  返回字符串形式
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        Task<List<WCSCELL>> GetGroupCellExceptSelf(WCSCELL cell);




        /// <summary>
        /// 封装的Update方法 用来更新表中的数据  更新货位表中货位的状态
        /// 参数 1.货位 2.货位类型 3.货位状态  0 空闲  1 有货
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        Task<bool> UpdateAsyncCellStatus(string strCellCode,int intCellType,int intCellStatus);


        Task<bool> UpdateBarcode(string strCellCode,string barcode);


        /// <summary>
        /// 任务4 卸货完成时候更新当前位置有货
        /// 
        /// 解锁locked
        /// </summary>
        /// <param name="strCellCode"></param>
        /// <param name="cell_status"></param>
        /// <param name="run_status"></param>
        /// <returns></returns>
        Task<bool> UpdateCellStatusandRunStatus(string strCellCode,string cell_status, string run_status);

        
        /// <summary>
        /// 出库站台逻辑有货用
        /// </summary>
        /// <param name="strCellCode"></param>
        /// <param name="status"></param>
        /// <returns></returns>
        Task<bool> UpdateCellIsDelete(string strCellCode,bool status);

        /// <summary>
        /// 客户端清除逻辑有货
        /// </summary>
        /// <param name="device"></param>
        /// <param name="status"></param>
        /// <returns></returns>
        Task<bool> UpdateCellClearLogic(string  device , bool status);

        /// <summary>
        /// 订阅部分解锁锁定货位用的
        /// 订阅部分解Locked的
        /// </summary>
        /// <param name="intRunStatusRms"> 当前状态值</param>
        /// <param name="intDevice">当前车号</param>
        /// <param name="needReleaseCell">当前需要释放的货位</param>
        /// <returns></returns>
        Task<bool> UpdateRunStatusRms(int intRunStatusRms,int intDevice,string needReleaseCell, string OldGuid, string NewGuid);

        /// <summary>
        /// 修改RunRmsStatus  把车号锁定清零
        /// </summary>
        /// <param name="intRmsName"></param>
        /// <returns></returns>
        Task<bool> UpdateRunStatusRms(int intRmsName);

        Task<bool> UpdateRunStatusRmsKun(int intRmsName,string cell);



        /// <summary>
        /// 清除当前所有车的锁定
        /// </summary>
        /// <param name="intRmsName"></param>
        /// <param name="CurrentCell"></param>
        /// <param name="RealCell"></param>
        /// <returns></returns>
        Task<bool> UpdateRunStatusRmsCurrentCar(int intRmsName, string CurrentCell);//, string RealCell


        /// <summary>
        /// 货位锁   发送任务的时候清锁
        /// </summary>
        /// <param name="intRmsName"></param>
        /// <param name="CurrentCell"></param>
        /// <param name="locked"></param>
        /// <returns></returns>
        Task<bool> UpdateRunStatusRmsCurrentCarExceptWillLocked(int intRmsName, string CurrentCell,string locked);


        /// <summary>
        /// 给当前发送任务加锁 
        /// </summary>
        /// <param name="willLockCell"></param>
        /// <returns></returns>
        Task<bool> LockedRunStatusRmsCurrentCar(int DeviceNo, string willLockCell);


        /// <summary>
        /// 给当前货位加锁
        /// </summary>
        /// <param name="cellCode"></param>
        /// <param name="guid"></param>
        /// <param name="DeviceNo"></param>
        /// <returns></returns>
        Task<bool> LockedRunStatusRmsUpdate(string cellCode, string guid, int DeviceNo, string uniqueGuid);


        /// <summary>
        /// 利用层获取出当前货位状态信息
        /// Update KUn 2.0
        /// </summary>
        /// <param name="layer"></param>
        /// <returns></returns>
        Task<List<WCSCELL>> GetAllCurCell(int layer);



        /// <summary>
        /// 返回guid
        /// </summary>
        /// <param name="cellCode"></param>
        /// <returns></returns>
        Task<string> GetGuid(string cellCode,int vehical);


        /// <summary>
        /// 查询除了自己之外  车要经过的货位有货数量
        /// </summary>
        /// <param name="layer"></param>
        /// <returns></returns>
        Task<List<WCSCELL>> SelecthaveGoodCount(string checkGoodsCell,string StartCell);
        /// <summary>
        ///  判断新锁定部分是不是有被车锁定的货位  
        /// </summary>
        /// <param name="newInstrLockedCell"></param>
        /// <param name="RmsNo"></param>
        /// <returns></returns>
        Task<List<WCSCELL>> SelectnewRouteLockedCount(string newInstrLockedCell, int RmsNo);

        /// <summary>
        /// 判断当前货位被锁没被锁
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        Task<List<WCSCELL>> SelectCellLocked(string cell);

        Task<List<WCSCELL>> SelectCellLockedExceptSelf(int vehical);


        Task<WCSCELL> SelectCellByCellWMS(string cell);


        Task<WCSCELL> SelectCellIsdelete(string cell);


        /// <summary>
        /// 取出当前货位状态
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        Task<List<WCSCELL>> SelectCellStatus(string cell);



        /// <summary>
        /// 查出当前货位组是否有货
        /// Update KUn 2.0
        /// </summary>
        /// <param name="cellGroup"></param>
        /// <returns></returns>
        Task<List<WCSCELL>> isHaveStockSameGroup(string cellGroup);


        /// <summary>
        /// Update KUn 2.0
        /// 判断隔壁货位没货
        /// </summary>
        /// <param name="cellCode"></param>
        /// <returns></returns>
        Task<int> isHaveStockOrNoTask(params string[] cellCode);

    }
}
