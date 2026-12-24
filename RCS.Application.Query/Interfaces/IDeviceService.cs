using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Mysqlx.Crud;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces
{
    /// <summary>
    /// 表示设备信息查询服务
    /// </summary>
    public interface IDeviceService
    {
        /// <summary>
        /// 获取设备数量
        /// </summary>
        /// <param name="id">设备号</param>
        /// <param name="type">类型</param>
        /// <param name="state">状态</param>
        /// <returns>结果</returns>
        Task<int> GetDeviceCount(string id, string type, string state);

        /// <summary>
        /// 获取设备列表
        /// </summary>
        /// <param name="id">设备号</param>
        /// <param name="type">类型</param>
        /// <param name="state">状态</param>
        /// <param name="sort">排序</param>
        /// <param name="offset">偏移</param>
        /// <param name="limit">限制</param>
        /// <returns>结果视图</returns>
        Task<IEnumerable<Device>> GetDeviceList(string id, string type, string state, string sort, int? offset, int? limit);




        /// <summary>
        /// 四向车小任务列表
        /// </summary>
        /// <param name="TaskNo"></param>
        /// <param name="RelativeTaskNo"></param>
        /// <param name="rmsNo"></param>
        /// <param name="startCell"></param>
        /// <param name="endCell"></param>
        /// <param name="palletBarcode"></param>
        /// <param name="originPalletBarcode"></param>
        /// <param name="sort"></param>
        /// <param name="offset"></param>
        /// <param name="limit"></param>
        /// <returns></returns>
        Task<IEnumerable<V_RCSInstruction>> GetRMSinstrList(long? TaskNo, long? RelativeTaskNo, int? rmsNo,string startCell,string endCell,
            string palletBarcode, string sort, int? offset, int? limit);


        /// <summary>
        /// 
        /// </summary>
        /// <param name="ID"></param>
        /// <param name="start"></param>
        /// <param name="end"></param>
        /// <param name="flag"></param>
        /// <param name="Time"></param>
        /// <param name="sort"></param>
        /// <param name="offset"></param>
        /// <param name="limit"></param>
        /// <returns></returns>
        Task<IEnumerable<VRote>> GetRoutesList(int? ID, string start,string end, bool? flag, DateTime? Time, string sort, int? offset, int? limit);

        /// <summary>
        /// 查询VIOControl
        /// </summary>
        /// <param name="id"></param>
        /// <param name="relativeControlId"></param>
        /// <param name="manageId"></param>
        /// <param name="barcode"></param>
        /// <param name="type"></param>
        /// <param name="level"></param>
        /// <param name="startWarhouse"></param>
        /// <param name="startDeviceCode"></param>
        /// <param name="endWarhouse"></param>
        /// <param name="endDeviceCode"></param>
        /// <param name="preStatus"></param>
        /// <param name="status"></param>
        /// <param name="open">只要未完结的（不含已取消、已完成）</param>
        /// <param name="error"></param>
        /// <param name="beginTimeFrom"></param>
        /// <param name="beginTimeTo"></param>
        /// <param name="endTimeFrom"></param>
        /// <param name="endTimeTo"></param>
        /// <param name="remark"></param>
        /// <param name="sort"></param>
        /// <param name="offset"></param>
        /// <param name="limit"></param>
        /// <returns></returns>
        Task<IEnumerable<VIOControl>> GetControlList(int? id,  string barcode, int? type,  
             string startDeviceCode,  string endDeviceCode, int? status, bool open, string error, DateTime? beginTimeFrom, 
            DateTime? beginTimeTo, DateTime? endTimeFrom, DateTime? endTimeTo, string remark, string sort, int? offset, int? limit);


        Task<IEnumerable<VIOControlHis>> GetControlHisList(int? id, string barcode, int? type,
            string startDeviceCode, string endDeviceCode, int? status, string error, DateTime? beginTimeFrom,
           DateTime? beginTimeTo, DateTime? endTimeFrom, DateTime? endTimeTo, string remark, string sort, int? offset, int? limit);



        /// <summary>
        /// 扫码申请历史（IO_CONTROL_APPLY_HIS）；date：申请日期 yyyy-MM-dd，也可以只给 yyyy-MM 查整月
        /// </summary>
        Task<IEnumerable<VIOControlApplyHis>> GetApplyHisList(string barcode, string device, string date, string sort, int? offset, int? limit);

        /// <summary>
        /// 扫码申请历史条数
        /// </summary>
        Task<int> GetApplyHisCount(string barcode, string device, string date);

        /// <summary>
        /// 四向车工单历史（rms_tasks_his）；endTimeFrom / endTimeTo：结束时间范围（含起不含止）
        /// </summary>
        Task<IEnumerable<RmsTaskHis>> GetRmsTaskHisList(long? taskNo, long? relativeTaskNo, int? kind, int? rmsNo, string barcode, DateTime? endTimeFrom, DateTime? endTimeTo, string sort, int? offset, int? limit);

        /// <summary>
        /// 四向车工单历史条数
        /// </summary>
        Task<int> GetRmsTaskHisCount(long? taskNo, long? relativeTaskNo, int? kind, int? rmsNo, string barcode, DateTime? endTimeFrom, DateTime? endTimeTo);

        /// <summary>
        /// 扫码器最近一次申请；没有申请过返回 null
        /// </summary>
        Task<VIOControlApplyHis> GetScannerLastApply(string id);

        /// <summary>
        /// 站台现在是不是逻辑有货；设备不是站台（WCS_CELL 没有它的格）返回 null
        /// </summary>
        /// <param name="id">设备号</param>
        Task<bool?> GetLogicGoods(string id);

        Task<int> GetControlCount(int? id,  string barcode, int? type,  
            string startDeviceCode,  string endDeviceCode, int? status, bool open, string error, 
            DateTime? beginTimeFrom, DateTime? beginTimeTo, DateTime? endTimeFrom, DateTime? endTimeTo, string remark, string sort, int? offset, int? limit);

        Task<int> GetControlHisCount(int? id, string barcode, int? type,
           string startDeviceCode, string endDeviceCode, int? status, string error,
           DateTime? beginTimeFrom, DateTime? beginTimeTo, DateTime? endTimeFrom, DateTime? endTimeTo, string remark, string sort, int? offset, int? limit);


        /// <summary>
        /// 取出小任务
        /// </summary>
        /// <returns></returns>
        Task<IEnumerable<RCS_INSTRUCTIONS_TASK>> GetRMSinstrSendTaskNo(int intInstructionSend);


        /// <summary>
        /// 取出小任务的总行数
        /// </summary>
        /// <param name="TaskNo"></param>
        /// <param name="RelativeTaskNo"></param>
        /// <param name="rmsNo"></param>
        /// <param name="startCell"></param>
        /// <param name="endCell"></param>
        /// <param name="palletBarcode"></param>
        /// <param name="originPalletBarcode"></param>
        /// <returns></returns>
        Task<int> GetRmsInstrCount(long? TaskNo, long? RelativeTaskNo, int? rmsNo, string startCell, string endCell,
            string palletBarcode);


        Task<int> GetRouteCount(int? ID, string start, string end, bool? flag);
        /// <summary>
        /// 取V_WCSCELL状态
        /// </summary>
        /// <param name="cellCode">货位号</param>
        /// <param name="sort"></param>
        /// <param name="offset"></param>
        /// <param name="limit"></param>
        /// <returns></returns>
        Task<JArray> GetCellStatusList();


        Task<string> GetCellBarcodeList(string cellCode);





        /// <summary>
        /// 当前车辆禁用接受任务状态
        /// </summary>
        /// <returns></returns>
        Task<string> GetForbiddenVehicleList();



        /// <summary>
        /// 获取指令数量
        /// </summary>
        /// <param name="number">指令号</param>
        /// <param name="task">任务号</param>
        /// <param name="device">设备号</param>
        /// <param name="state">状态</param>
        /// <param name="barcode">条码</param>
        /// <param name="generatedFrom">时间头</param>
        /// <param name="generatedTo">时间尾</param>
        /// <param name="excludeVirtual">不要四向车虚段（LanewayVirtual）</param>
        /// <returns>结果</returns>
        Task<int> GetInstructionCount(int? number, int? task, string device, string state, string barcode, DateTime? generatedFrom, DateTime? generatedTo, bool excludeVirtual);


        /// <summary>
        /// 四向车大任务列表
        /// </summary>
        /// <param name="number"></param>
        /// <param name="task"></param>
        /// <param name="kind"></param>
        /// <param name="startDevice"></param>
        /// <param name="startCell"></param>
        /// <param name="endDevice"></param>
        /// <param name="endCell"></param>
        /// <param name="rmsNo"></param>
        /// <param name="state"></param>
        /// <param name="barcode"></param>
        /// <param name="orBarcode"></param>
        /// <param name="sort"></param>
        /// <param name="offset"></param>
        /// <param name="limit"></param>
        /// <returns></returns>
        Task<int> GetRmsTaskCount(long? number, long? task, int? kind, int? startDevice, string startCell, int? endDevice, string endCell, int? rmsNo, int? state,
            string barcode, string orBarcode, string sort, int? offset, int? limit);

        /// <summary>
        /// 获取指令列表
        /// </summary>
        /// <param name="number">指令号</param>
        /// <param name="task">任务号</param>
        /// <param name="device">设备号</param>
        /// <param name="state">状态</param>
        /// <param name="barcode">条码</param>
        /// <param name="generatedFrom">时间头</param>
        /// <param name="generatedTo">时间尾</param>
        /// <param name="sort">排序</param>
        /// <param name="offset">偏移</param>
        /// <param name="limit">限制</param>
        /// <param name="excludeVirtual">不要四向车虚段（LanewayVirtual）</param>
        /// <returns>结果视图</returns>
        Task<IEnumerable<Instruction>> GetInstructionList(int? number, int? task, string device, string state, string barcode, DateTime? generatedFrom, DateTime? generatedTo, string sort, int? offset, int? limit, bool excludeVirtual);
     
        
        
        
        /// <summary>
        /// 四向车大任务列表
        /// </summary>
        /// <param name="number"></param>
        /// <param name="task"></param>
        /// <param name="kind"></param>
        /// <param name="startDevice"></param>
        /// <param name="startCell"></param>
        /// <param name="endDevice"></param>
        /// <param name="endCell"></param>
        /// <param name="rmsNo"></param>
        /// <param name="state"></param>
        /// <param name="barcode"></param>
        /// <param name="orBarcode"></param>
        /// <param name="sort"></param>
        /// <param name="offset"></param>
        /// <param name="limit"></param>
        /// <returns></returns>
        Task<IEnumerable<RmsTask>> GetRMSTaskList(long? number, long? task, int? kind ,int? startDevice, string startCell,int? endDevice,string endCell,int? rmsNo,int? state, 
            string barcode, string orBarcode, string sort, int? offset, int? limit);




        /// <summary>
        /// 获取故障数量
        /// </summary>
        /// <param name="device">设备号</param>
        /// <param name="code">故障码</param>
        /// <param name="startFrom">发生时间头</param>
        /// <param name="startTo">发生时间尾</param>
        /// <param name="endFrom">消除时间头</param>
        /// <param name="endTo">消除时间尾</param>
        /// <returns>结果</returns>
        Task<int> GetErrorCount(string device, int? code, DateTime? startFrom, DateTime? startTo, DateTime? endFrom, DateTime? endTo);


        /// <summary>
        /// 车表
        /// </summary>
        /// <param name="rmsNo"></param>
        /// <param name="sort"></param>
        /// <param name="offset"></param>
        /// <param name="limit"></param>
        /// <returns></returns>
        Task<IEnumerable<Vehicles>> GetVehiclesList( int? rmsNo, string sort, int? offset, int? limit);


        Task<IEnumerable<Vehicles>> GetVehiclesListAM();


        /// <summary>
        /// 车表数量
        /// </summary>
        /// <param name="rmsNo"></param>
        /// <returns></returns>
        Task<int> GetVehiclesCount(int? rmsNo);

        /// <summary>
        /// 获取故障列表
        /// </summary>
        /// <param name="device">设备号</param>
        /// <param name="code">故障码</param>
        /// <param name="startFrom">发生时间头</param>
        /// <param name="startTo">发生时间尾</param>
        /// <param name="endFrom">消除时间头</param>
        /// <param name="endTo">消除时间尾</param>
        /// <param name="sort">排序</param>
        /// <param name="offset">偏移</param>
        /// <param name="limit">限制</param>
        /// <returns>结果视图</returns>
        Task<IEnumerable<Error>> GetErrorList(string device, int? code, DateTime? startFrom, DateTime? startTo, DateTime? endFrom, DateTime? endTo, string sort, int? offset, int? limit);
    }
}
