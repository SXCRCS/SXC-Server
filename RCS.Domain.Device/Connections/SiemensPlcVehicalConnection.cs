using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Connections
{
    /// <summary>
    /// 表示与西门子 PLC 的通讯连接
    /// </summary>
    public abstract class SiemensPlcVehicalConnection : IDeviceConnection
    {
        IDictionary<string, JObject> IDeviceConnection.Device { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Device 属性
         */
        public IDictionary<string, Models.WCSDEVICE> Device { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public string ConnectionVehicalNo { get; set; }


        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Channel 属性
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
