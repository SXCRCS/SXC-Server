using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// shk：抽象轨道穿梭车（RGV）驱动，协议见《通信协议/单工位穿梭车.xlsx》。
    ///
    /// 下行 DB1（PC->PLC）共 16 字节：
    ///   00 读/写标志：0 运行应答、1 新命令、2 完成应答、4 清除故障（发 4 前先发 0）
    ///   01 指令：2 取货、3 送货、7 运动
    ///   02~03 任务号（1~30000，高字节在前）
    ///   04~07 目标输送机号（4 字节，高字节在前）
    ///   08~14 备用
    ///   15 联机停车：0 紧急停车、1 取消紧急停车（该字节单独下达，不随任务下达）
    ///
    /// 上行 DB2（PLC->PC）共 16 字节：
    ///   00 读/写标志：1 写入数据、2 读出数据正确
    ///   01 设备状态：0 空闲、1 任务执行、2 任务完成、其它 = 故障码
    ///   02~03 任务号
    ///   04~07 当前 X 测距值/坐标（为 0 时调度认为设备离线）
    ///   08 开关状态：.0~.2 叉1~3 载货，.3~.5 叉1~3 中位，.6 联机停车（0 = 联机停车中，1 = 已取消）
    ///   09 开关状态（备用）
    ///   10~15 备用
    ///
    /// 注意：写标签若是 16 字节，每次写入（下任务/应答/清除）都会带上第 15 字节，
    /// 本驱动固定写 1（取消紧急停车），避免一下任务就把车急停；
    /// 如果现场要由 WCS 单独控制联机停车，把 writeTag 配成 15 字节（",b,15"），第 15 字节另用标签写。
    /// </summary>
    /// <remarks>
    /// DEVICE_PARAMS 示例：
    /// {
    ///     "connection": "SiemensPlcConnection",
    ///     "server": "S7 connection_1",
    ///     "readTag": "DB2.340,b,16",
    ///     "writeTag": "DB1.340,b,16",
    ///     "loadSensor": 7,                 第 8 字节中表示"车上有货"的位（默认 7 = 叉1~3 载货任一）
    ///     "zeroPositionOffline": true,     坐标为 0 视为离线（默认 true）
    /// }
    /// </remarks>
    public abstract class RgvAbstractDriver(IServiceProvider serviceProvider) : IDriver, IBackwardAwareDriver
    {
        /// <summary>
        /// 协议规定的报文长度
        /// </summary>
        protected const int FRAME_LENGTH = 16;

        /// <summary>
        /// 联机停车字节下标
        /// </summary>
        protected const int ONLINE_STOP_INDEX = 15;

        /// <summary>
        /// 联机停车状态位（上行第 8 字节 .6）
        /// </summary>
        protected const int ONLINE_STOP_BIT = 6;

        /// <summary>
        /// 避让指令标记（写在 TASK_PARAMS），见 AutoReceiveSuccessEventHandler_RgvPark
        /// </summary>
        public const string PARK_MARK = "park";

        #region 生成指令

        /*
         * 实现 Kean.Domain.Device.Drivers.IBackwardAwareDriver.GenerateInstructions 方法
         * 路径 A -> RGV -> B：取货（目标 A）+ 送货（目标 B）
         * 路径起点就是 RGV（RGV -> B）：车上有货则送货，否则运动到 B
         */
        public virtual async Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward, Models.Device backward)
        {
            if (forward.Value == null || forward.Value.Id == device.Value.Id)
            {
                return [];
            }
            var instructions = new List<Instruction>();
            if (backward != null && backward.Id != device.Value.Id)
            {
                instructions.Add(new()
                {
                    Type = InstructionType.RgvPickup,
                    OriginalDevice = device.Value.Id,
                    OriginalCoordinate = string.Empty,
                    DestinationDevice = backward.Id,
                    DestinationCoordinate = string.Empty
                });
                instructions.Add(new()
                {
                    Type = InstructionType.RgvSend,
                    OriginalDevice = device.Value.Id,
                    OriginalCoordinate = string.Empty,
                    DestinationDevice = forward.Value.Id,
                    DestinationCoordinate = string.Empty
                });
            }
            else
            {
                var self = await Repository.GetDevice(device.Value.Id);
                instructions.Add(new()
                {
                    Type = (self?.Loaded ?? device.Value.Loaded) > 0 ? InstructionType.RgvSend : InstructionType.RgvMove,
                    OriginalDevice = device.Value.Id,
                    OriginalCoordinate = string.Empty,
                    DestinationDevice = forward.Value.Id,
                    DestinationCoordinate = string.Empty
                });
            }
            return [.. instructions];
        }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.GenerateInstructions 方法（不知道上一站时）
         */
        public virtual Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward) =>
            GenerateInstructions(device, forward, null);

        public Task<Instruction[]> GenerateInstructions(KeyValuePair<string, WCSDEVICE> device, KeyValuePair<string, WCSDEVICE> forward, object Data)
        {
            throw new NotImplementedException();
        }

        #endregion

        #region 发送条件

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.SendingInstruction 方法
         * AutoSendCommandHandler 已经检查过车本身启用、未被别的任务预约、状态空闲，这里只补穿梭车特有的条件：
         *   取货：车不在联机停车、车上无货；取货站台、送货站台存在且启用
         *   送货：车不在联机停车、车上有货；送货站台存在且启用
         *   避让指令的作废也在这里做
         * 站台有货/空闲/逻辑有货由发送检测统一查（Checks/SendCheckRules），这条检测在驱动条件之前执行。
         * 条件不满足抛 SendingInstructionException，消息会进通知和 Device.Unsent。
         */
        public virtual async Task<bool> SendingInstruction(Models.Device device, Instruction[] instructions, int index)
        {
            var instruction = instructions.FirstOrDefault(i => i.Index == index);
            if (instruction == null)
            {
                return true;
            }
            // 避让：避让指令还没发出时来了新任务，避让作废，先做任务
            var others = (await Instructions.GetInstructions())
                .Where(i => i.OriginalDevice == instruction.OriginalDevice && i.Id != instruction.Id)
                .ToList();
            if (IsPark(instruction))
            {
                if (others.Any(i => i.Task > 0 && i.State is InstructionState.Ready or InstructionState.Created))
                {
                    await Instructions.DeleteInstruction(instruction.Id);
                    return false;
                }
            }
            else if (instruction.Task > 0)
            {
                var parks = others.Where(i => IsPark(i) && i.State == InstructionState.Ready).Select(i => i.Id).ToArray();
                if (parks.Length > 0)
                {
                    await Instructions.DeleteInstruction(parks);
                }
            }
            if (!uint.TryParse(instruction.DestinationDevice, out _))
            {
                throw new SendingInstructionException($"穿梭车{device.Id}指令目标【{instruction.DestinationDevice}】不是设备号，无法下发");
            }
            if (device.Data?.Value<bool?>("onlineStop") == true)
            {
                throw new SendingInstructionException($"穿梭车{device.Id}处于联机停车状态");
            }
            // 站台有货 / 空闲 / 逻辑有货等条件由发送检测统一处理（Checks/SendCheckRules，路由边可用 ROUTE_CHECK 改），这里只查车自己和站台是否启用
            switch (instruction.Type)
            {
                case InstructionType.RgvPickup:
                    if (device.Loaded > 0)
                    {
                        throw new SendingInstructionException($"穿梭车{device.Id}车上有货，不能取货");
                    }
                    await CheckEnabled(instruction.DestinationDevice, "取货");
                    var send = Checks.SendCheckRules.NextSend(instruction, instructions);
                    if (send != null)
                    {
                        await CheckEnabled(send.DestinationDevice, "送货");
                    }
                    break;
                case InstructionType.RgvSend:
                    if (device.Loaded <= 0)
                    {
                        throw new SendingInstructionException($"穿梭车{device.Id}车上没有货，不能送货");
                    }
                    await CheckEnabled(instruction.DestinationDevice, "送货");
                    break;
            }
            return true;
        }

        /// <summary>
        /// 站台存在且启用
        /// </summary>
        protected virtual async Task CheckEnabled(string id, string what)
        {
            var station = await Repository.GetDevice(id) ?? throw new SendingInstructionException($"{what}站台{id}不存在");
            if (!station.Enabled)
            {
                throw new SendingInstructionException($"{what}站台{id}未启用");
            }
        }

        #endregion

        #region 编码 / 解码

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.EncodeOutput 方法
         */
        public virtual Task<byte[]> EncodeOutput(Models.Device device, Instruction instruction, InstructionHeader header)
        {
            var frame = NewFrame(device, header);
            if (instruction != null)
            {
                var number = (ushort)instruction.Number;
                var destination = uint.Parse(instruction.DestinationDevice);
                /* 01 指令     */ frame[1] = (byte)((int)instruction.Type % 10);
                /* 02 任务号   */ frame[2] = (byte)(number >> 8);
                /* 03 任务号   */ frame[3] = (byte)number;
                /* 04 目标设备 */ frame[4] = (byte)(destination >> 24);
                /* 05 目标设备 */ frame[5] = (byte)(destination >> 16);
                /* 06 目标设备 */ frame[6] = (byte)(destination >> 8);
                /* 07 目标设备 */ frame[7] = (byte)destination;
            }
            return Task.FromResult(frame);
        }

        public Task<byte[]> EncodeOutput(int device, object Data)
        {
            throw new NotImplementedException();
        }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.DecodeInput 方法
         */
        public virtual Task<Data> DecodeInput(Models.Device device, byte[] data)
        {
            if (data == null || data.Length < 10)
            {
                return Task.FromResult<Data>(null);
            }
            var instruction = (data[2] << 8) | data[3];
            var position = (long)(((uint)data[4] << 24) | ((uint)data[5] << 16) | ((uint)data[6] << 8) | data[7]);
            var sensor = data[8];
            var loadMask = device.Parameter?.Value<byte?>("loadSensor") ?? 0x07;
            var offline = position == 0 && device.Parameter?.Value<bool?>("zeroPositionOffline") != false;
            var state = offline ? DeviceState.Offline : data[1] switch
            {
                0 => DeviceState.Idle,
                1 => DeviceState.Running,
                2 => DeviceState.Finished,
                _ => DeviceState.Error
            };
            var raw = new JObject
            {
                /* 00 标志位   */ ["flag"] = data[0],
                /* 01 设备状态 */ ["state"] = data[1],
                /* 02 任务号   */ ["instruction"] = instruction,
                /* 04 坐标     */ ["position"] = position,
                /* 08 开关状态 */ ["sensor"] = sensor,
                /* 09 开关状态 */ ["sensor2"] = data[9],
                ["fork1Loaded"] = (sensor & 0x01) != 0,
                ["fork2Loaded"] = (sensor & 0x02) != 0,
                ["fork3Loaded"] = (sensor & 0x04) != 0,
                ["fork1Middle"] = (sensor & 0x08) != 0,
                ["fork2Middle"] = (sensor & 0x10) != 0,
                ["fork3Middle"] = (sensor & 0x20) != 0,
                // .6 为 0 表示联机停车中
                ["onlineStop"] = (sensor & (1 << ONLINE_STOP_BIT)) == 0,
                // 原始字节，留给以后按"字节.位"通用检测用
                ["bytes"] = new JArray(data.Select(b => (int)b))
            };
            return Task.FromResult(new Data
            {
                Raw = raw,
                Loaded = (sensor & loadMask) != 0 ? 1 : 0,
                State = state,
                Error = state == DeviceState.Error ? data[1] : 0,
                Instruction = instruction,
                ["ack"] = NewFrame(device, InstructionHeader.Acknowledge)
            });
        }

        public Task<Data> DecodeInput(WCSDEVICE device, byte[] data)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// 新建下行报文：长度按写标签（",b,N"）定，默认 16；第 15 字节写 1（取消紧急停车）
        /// </summary>
        protected static byte[] NewFrame(Models.Device device, InstructionHeader header)
        {
            var frame = new byte[WriteLength(device)];
            frame[0] = (byte)header;
            if (frame.Length > ONLINE_STOP_INDEX)
            {
                frame[ONLINE_STOP_INDEX] = 1;
            }
            return frame;
        }

        /// <summary>
        /// 写标签长度
        /// </summary>
        protected static int WriteLength(Models.Device device)
        {
            var tag = device?.Parameter?.Value<string>("writeTag");
            if (!string.IsNullOrEmpty(tag))
            {
                var match = Regex.Match(tag, @",\s*b\s*,\s*(\d+)\s*$", RegexOptions.IgnoreCase);
                if (match.Success && int.TryParse(match.Groups[1].Value, out var length) && length >= 8)
                {
                    return length;
                }
            }
            return FRAME_LENGTH;
        }

        #endregion

        /// <summary>
        /// 是否避让指令
        /// </summary>
        protected static bool IsPark(Instruction instruction) =>
            instruction.Task <= 0 && instruction.Type == InstructionType.RgvMove && instruction.Parameters == PARK_MARK;

        /// <summary>
        /// 设备仓库
        /// </summary>
        protected IDeviceRepository Repository => serviceProvider.GetRequiredService<IDeviceRepository>();

        /// <summary>
        /// 指令仓库
        /// </summary>
        protected IInstructionRepository Instructions => serviceProvider.GetRequiredService<IInstructionRepository>();
    }
}
