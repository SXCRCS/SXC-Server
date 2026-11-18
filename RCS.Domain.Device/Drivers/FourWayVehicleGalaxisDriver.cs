using Kean.Domain.Device.CommandHandlers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Utilities;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// GALAXIS 穿梭板驱动（自定义 TCP）
    /// </summary>
    /// <remarks>
    /// 本轮只接收并解析心跳；任务下发字段和四向车任务状态机的映射尚未确定，因此编码输出暂不开放。
    /// </remarks>
    public class FourWayVehicleGalaxisDriver : FourWayVehicleAbstractDriver
    {
        /*
         * 初始化 Kean.Domain.Device.Drivers.FourWayVehicleGalaxisDriver 类的新实例
         */
        public FourWayVehicleGalaxisDriver(IServiceProvider serviceProvider, ILogger<AutoReceiveCommandHandler> logger)
            : base(serviceProvider, logger) { }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.DecodeInput 方法
         * 解析凯乐士协议驱动
         */
        public override Task<Data> DecodeInput(WCSDEVICE device, byte[] data)
        {
            if (data == null || data.Length != 51)
            {
                return Task.FromResult<Data>(null);
            }

            int seqNo = data[4];
            int deviceType = data[5];
            int deviceNo = data[6];
            int taskNo = data[7];
            int taskResult = data[8];
            int curX = data[9];
            int curY = data[10];
            int curZ = data[11];
            long distance = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12, 4));
            long curBarcode = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16, 4));
            int carStatus = data[20];
            int palletStatus = data[21];
            int reserveStatus = data[22];
            int driveDirection = data[23];
            int hasRack = data[24];
            int electric = data[25];

            var errors = new List<int>();
            for (int byteIndex = 0; byteIndex < 15; byteIndex++)
            {
                byte value = data[26 + byteIndex];
                for (int bitIndex = 0; bitIndex < 8; bitIndex++)
                {
                    if ((value & (1 << bitIndex)) != 0)
                    {
                        errors.Add(byteIndex * 8 + bitIndex + 1);
                    }
                }
            }
            string errorList = string.Join(';', errors);
            bool hasError = errors.Count > 0;
            int firstError = hasError ? errors[0] : 0;

            var raw = new JObject
            {
                ["seqNo"] = seqNo,
                ["deviceType"] = deviceType,
                ["deviceNo"] = deviceNo,
                ["taskNo"] = taskNo,
                ["taskResult"] = taskResult,
                ["curX"] = curX,
                ["curY"] = curY,
                ["curZ"] = curZ,
                ["distance"] = distance,
                ["curBarcode"] = curBarcode,
                ["carStatus"] = carStatus,
                ["palletStatus"] = palletStatus,
                ["reserveStatus"] = reserveStatus,
                ["driveDirection"] = driveDirection,
                ["hasRack"] = hasRack,
                ["electric"] = electric,
                ["ErrorList"] = errorList
            };

            // 现有状态比较逻辑按 HeartBeat 排除心跳序号，避免 500 ms 心跳被当成业务变化。
            raw["HeartBeat"] = seqNo;

            DeviceState state = hasError || carStatus == 5
                ? DeviceState.Error
                : carStatus switch
                {
                    1 or 4 => DeviceState.Idle,
                    2 => DeviceState.Running,
                    3 => DeviceState.Charging,
                    6 => DeviceState.Hand,
                    _ => DeviceState.Error
                };

            var result = new Data
            {
                Raw = raw,
                Loaded = hasRack == 0 ? 1 : 0,
                State = state,
                Error = firstError,
                Instruction = taskNo
            };

            if (seqNo != 0)
            {
                //帧头(2) + 长度(2) + 数据区(17) + CRC(2) + 帧尾(2) = 25 字节
                //回写报文 不带7~20字节
                var ack = new byte[25];
                ack[4] = (byte)seqNo;       // 报文号原样回带
                ack[5] = (byte)deviceType;  // 设备类型
                ack[6] = (byte)deviceNo;    // 设备号
                FrameFormat.Galaxis.Seal(ack);
                result["ack"] = ack;
            }

            return Task.FromResult(result);
        }

        /*
         * 穿梭板下发帧的字段映射尚未确定，显式拒绝旧四向车协议的 110 字节输出，避免误发。
         */
        public override Task<byte[]> EncodeOutput(int device, object data) =>
            throw new NotSupportedException("穿梭板 TCP 暂未实现任务下发。");
    }
}
