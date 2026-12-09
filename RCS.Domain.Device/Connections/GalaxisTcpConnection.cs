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
         * 数据推送通道：把某台车的状态/数据推给监控端（SignalR Broadcast）。
         * 委托签名：Func<string, byte[], Task> = 输入(设备ID, 数据) → 输出 Task；
         *  由上层（AutoConnectTcpCommandHandler）在 Open 之前注入实现；
         *  唯一调用点：PushData(deviceId, data)——PushData 已做空判断 + 异常兜底（只记日志不抛）。
         */
        public Func<string, byte[], Task> DataChannel { get; set; }

        /*
         * 实现 Kean.Domain.Device.Connections.IDeviceConnection.DataHandler 属性
         * 业务处理器（快路）：每收到一帧完整报文调用一次。
         * 委托签名：Func<string, byte[], Task<byte[]>> = 输入(设备ID, 原始帧字节) → 输出 Task<byte[]>；
         * 返回值是给车的心跳应答帧（ack），不需要应答时返回 null。
         * 由上层（AutoConnectTcpCommandHandler）注入：解码（driver.DecodeInput）→ 推监控 → 刷新内存设备状态 → 生成 ack。
         *  唯一调用点：Consume 线程（第 441 行）——拿到 ack 后 Write 回给车。
         */
        public Func<string, byte[], Task<byte[]>> DataHandler { get; set; }

        /*
         * 实现 Kean.Domain.Device.Connections.IDeviceConnection.Open 方法
         */
        public abstract Task Open();

        /// <summary>
        /// shk：是否正在监听（Open 完成后服务端在跑）；作用逻辑：端口被占 / 监听配置无效时 Open 只记日志不抛，内核启动靠它判断链路是否真的打开，
        /// shk：未监听就启动失败（fail-closed、按 StartRetrySec 重试），不再以"已启动、无车上报"运行。默认 true，旧实现不受影响【迁移方案§2.3.12 E-3 遗留】
        /// </summary>
        public virtual bool IsListening => true;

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
