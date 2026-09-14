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
    public interface IDictDataRepRepository
    {
        /// <summary>
        /// 获取设备信息
        /// </summary>
        /// <returns>设备信息</returns>
        Task<IEnumerable<Models.DictDataRep>> GetDictionary();

        Task<Models.DictDataRep> GetDictionaryList();
        /// <summary>
        /// 更新小任务号   RMS指令号
        /// </summary>
        /// <param name="rmsInstructionNo"></param>
        /// <returns></returns>

        Task<int> UpdateAsyncDictDataValue(int rmsInstructionNo);

        Task<int> UpdateAsyncDictDataValueDoor(int rmsInstructionNo);

        /// <summary>
        /// 修改Ins 小任务号
        /// </summary>
        /// <param name="rmsInstructionNo"></param>
        /// <returns></returns>
        Task<int> UpdateAsyncDictDataValueInstructionNo(int rmsInstructionNo);
        /// <summary>
        /// 修改RMS任务号
        /// </summary>
        /// <param name="rmsInstructionNo"></param>
        /// <returns></returns>
        Task<int> UpdateAsyncDictDataValueRMSNo(int RmsNo);

        /// <summary>
        /// 修改值通用写法
        /// </summary>
        /// <param name="value"></param>
        /// <returns></returns>
        Task<int> UpdateValue(string value,string code);

        /// <summary>
        /// 修改车辆一键禁用
        /// </summary>
        /// <param name="value"></param>
        /// <returns></returns>
        Task<int> UpdateForbiddenVehicle(string value);

        Task<string> GetDictionaryValue(string code);


    }
}
