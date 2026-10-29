using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Connections
{
    /// <summary>
    /// 表示与穿梭板（GALAXIS，自定义 TCP）的通讯连接
    /// </summary>
    /// <remarks>
    /// 车是客户端，RCS 是服务端：一个监听端口接入全部穿梭板，由连接实现按帧里的设备号区分是哪台车。
    /// </remarks>
    public abstract class GalaxisTcpConnection : IDeviceConnection
    {
        /*
         * 实现 Kean.Domain.Device.Connections.IDeviceConnection.Device 属性
         * 四向车体系的设备是 WCSDEVICE，这里只提供只读的参数视图，赋值请用 Device 属性
         */
        IDictionary<string, JObject> IDeviceConnection.Device
        {
            get => Device?.ToDictionary(d => d.Key, d => d.Value.Parameter);
            set => throw new NotSupportedException();
        }

        /// <summary>
        /// 设备信息（键为设备 ID）
        /// </summary>
        public IDictionary<string, Models.WCSDEVICE> Device { get; set; }

        /*
         * 实现 Kean.Domain.Device.Connections.IDeviceConnection.DataChannel 属性
         */
        public Func<string, byte[], Task> DataChannel { get; set; }

        /*
         * 实现 Kean.Domain.Device.Connections.IDeviceConnection.DataHandler 属性
         */
        public Func<string, byte[], Task<byte[]>> DataHandler { get; set; }

        /*
         * 实现 Kean.Domain.Device.Connections.IDeviceConnection.Open 方法
         */
        public abstract Task Open();

        /*
         * 实现 Kean.Domain.Device.Connections.IDeviceConnection.Close 方法
         */
        public abstract Task Close();

        /*
         * 实现 Kean.Domain.Device.Connections.IDeviceConnection.Read 方法
         */
        public abstract Task<byte[]> Read(string device);

        /*
         * 实现 Kean.Domain.Device.Connections.IDeviceConnection.Write 方法
         */
        public abstract Task Write(string device, byte[] data);
    }
}
