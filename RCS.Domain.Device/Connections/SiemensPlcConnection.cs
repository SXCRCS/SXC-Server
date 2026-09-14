using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Connections
{
    /// <summary>
    /// 表示与西门子 PLC 的通讯连接
    /// SiemensPlcConnection
    /// SiemensPlcConnection
    /// </summary>
    public abstract class SiemensPlcConnection : IDeviceConnection
    {
        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Device 属性
         */
        public IDictionary<string, JObject> Device { get; set; }

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.DataChannel 属性
         */
        public Func<string, byte[], Task> DataChannel { get; set; }

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.DataHandler 属性
         */
        public Func<string, byte[], Task<byte[]>> DataHandler { get; set; }

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Open 方法
         */
        public abstract Task Open();

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Close 方法
         */
        public abstract Task Close();

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Read 方法
         */
        public abstract Task<byte[]> Read(string device);

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Write 方法
         */
        public abstract Task Write(string device, byte[] data);
    }
}
