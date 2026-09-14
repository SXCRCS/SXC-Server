/*
 * 这是一个例子，表示 ERP 接口客户端
 * 这里仅是一个抽象，不关注接口的具体形式
 */
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.RemoteClients
{

    public interface IErpClient
    {

        /// <summary>
        /// 
        /// </summary>
        /// <param name="Unique">applyID </param>
        /// <param name="Data">Jarray 遍历的item</param>
        /// <param name="Message">string  信息</param>
        /// <param name="Timestamp">时间</param>
        /// <returns></returns>
        Task<string> Applyin(string Unique, object Data, string Message, DateTime Timestamp);

        /// <summary>
        /// 安迈 3.16 WCS 站台模式更新上报
        /// </summary>
        /// <param name="Unique"></param>
        /// <param name="Data"></param>
        /// <param name="Message"></param>
        /// <param name="Timestamp"></param>
        /// <returns></returns>
        Task<string> UpdateStationModelReport(string Unique, object Data, string Message, DateTime Timestamp);


        Task<string> ApplyUpdate(string Unique, object Data, string Message, DateTime Timestamp);

        Task<string> upStatus(string Unique, object Data, string Message, DateTime Timestamp);

        Task<string> upTime( object Data, DateTime Timestamp);

        Task<string> getDevDetail( object Data);
    }
}
