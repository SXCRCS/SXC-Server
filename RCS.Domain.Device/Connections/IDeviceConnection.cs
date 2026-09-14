using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Connections
{
    /// <summary>
    /// 表示设备通讯连接
    /// </summary>
    public interface IDeviceConnection
    {
        /// <summary>
        /// 设备信息
        /// </summary>
        IDictionary<string, JObject> Device { get; set; }

        /// <summary>
        /// 设备通道程序
        /// </summary>
        Func<string, byte[], Task> DataChannel { get; set; }

        /// <summary>
        /// 数据处理程序
        /// </summary>
        Func<string, byte[], Task<byte[]>> DataHandler { get; set; }

        /// <summary>
        /// 打开通讯连接
        /// </summary>
        Task Open();

        /// <summary>
        /// 关闭通讯连接
        /// </summary>
        Task Close();

        /// <summary>
        /// 读取设备数据
        /// </summary>
        /// <param name="device">设备</param>
        /// <returns>数据内容</returns>
        Task<byte[]> Read(string device);

        /// <summary>
        /// 写入设备数据
        /// </summary>
        /// <param name="device">设备</param>
        /// <param name="data">数据内容</param>
        Task Write(string device, byte[] data);
    }
}
