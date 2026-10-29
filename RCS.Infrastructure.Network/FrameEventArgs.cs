using System;
using System.Net.Sockets;

namespace Kean.Infrastructure.Network
{
    /// <summary>
    /// 为帧解码事件提供数据
    /// </summary>
    public class FrameEventArgs : EventArgs
    {
        /// <summary>
        /// 获取或设置套接字（由 TcpServer、TcpClient 转发事件时填入，FrameDecoder 自身不设置）
        /// </summary>
        public Socket Socket { get; set; }

        /// <summary>
        /// 获取或设置被丢弃的原始字节
        /// </summary>
        public byte[] Data { get; set; }

        /// <summary>
        /// 获取或设置丢弃原因
        /// </summary>
        public string Reason { get; set; }
    }
}
