using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 抽象输送线驱动
    /// </summary>
    public abstract class ConveyorAbstractDriver : IDriver
    {
        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.GenerateInstructions 方法
         * 2种写法 可以 用async 替代FromResult 
         * TASK_TYPE =》 Type
         * TASK_START_DEVICE =》OriginalDevice
         * TASK_START_COORD =》  OriginalCoordinate
         * TASK_END_DEVICE =》 DestinationDevice
         * TASK_END_COORD =》 DestinationCoordinate
         */
        public virtual Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward)
        {
            // shk：下一站是穿梭车时，由穿梭车用自身输送机对接取货（穿梭车驱动生成取货指令），输送机这里不再单独下"送出"。
            // 若现场 PLC 要求输送机也收到送出命令，在穿梭车参数里配 "conveyorSend": true。
            if (forward.Value?.Type == DeviceType.Rgv && forward.Value.Parameter?.Value<bool?>("conveyorSend") != true)
            {
                return Task.FromResult(Array.Empty<Instruction>());
            }
            return Task.FromResult(new Instruction[]
            {
                // 送出
                new()
                {
                    Type = InstructionType.ConveyorSend,
                    OriginalDevice = device.Value.Id,
                    OriginalCoordinate = string.Empty,
                    DestinationDevice = forward.Value.Id,
                    DestinationCoordinate = string.Empty
                }
            });
        }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.SendingInstruction 方法
         */
        public virtual Task<bool> SendingInstruction(Models.Device device, Instruction[] instructions, int index)
        {
            return Task.FromResult(true);
        }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.EncodeOutput 方法
         */
        public virtual Task<byte[]> EncodeOutput(Models.Device device, Instruction instruction, InstructionHeader header)
        {
            if (instruction == null)
            {
                return Task.FromResult(new byte[10] { (byte)header, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
            }
            else
            {
                var number = BitConverter.GetBytes((ushort)instruction.Number);
                var destination = BitConverter.GetBytes(uint.Parse(instruction.DestinationDevice));
                return Task.FromResult(new byte[]
                {
                    /* 00 标志位   */ (byte)header,
                    /* 01 指令     */ (byte)((int)instruction.Type % 10),
                    /* 02 指令号   */ number[1],
                    /* 03 指令号   */ number[0],
                    /* 04 目标设备 */ destination[3],
                    /* 05 目标设备 */ destination[2],
                    /* 06 目标设备 */ destination[1],
                    /* 07 目标设备 */ destination[0],
                    /* 08 备用     */ 0,
                    /* 09 备用     */ 0
                });
            }
        }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.DecodeInput 方法
         */
        public virtual Task<Data> DecodeInput(Models.Device device, byte[] data)
        {
            if (data.Length < 10)
            {
                return Task.FromResult<Data>(null);
            }
            var raw = new JObject
            {
                /* 00 标志位   */
                /* 01 设备状态 */ ["state"] = data[1],
                /* 02 指令号   */ ["instruction"] = BitConverter.ToInt16([data[3], data[2]]),
                /* 03 指令号   */
                /* 04 开关状态 */ ["sensor"] = data[4],
                /* 05 开关状态 */
                /* 06 运行方向 */ ["action"] = data[6],
                /* 07 备用     */
                /* 08 备用     */
                /* 09 备用     */
            };
            var state = data[1] switch { 0 => DeviceState.Idle, 1 => DeviceState.Running, 2 => DeviceState.Finished, _ => DeviceState.Error };
            return Task.FromResult(new Data
            {
                Raw = raw,
                Loaded = (data[4] & device.Parameter.Value<byte>("loadSensor")) > 0 ? 1 : 0,
                State = state,
                Error = state == DeviceState.Error ? data[1] : 0,   // 0～2 以外都是故障码，按电气报的原值
                Instruction = BitConverter.ToInt16([data[3], data[2]]),
                ["ack"] = new byte[10] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0 }
            });
        }

        public Task<byte[]> EncodeOutput(int device, object Data)
        {
            if (Data == null)
            {
                //return Task.FromResult(new byte[1]);
                return Task.FromResult(new byte[10] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
            }
            else
            {
                var dataValue = Data as byte[];
                //return Task.FromResult(new byte[]
                //{
                //  dataValue[0],
                //});
                return Task.FromResult(new byte[]
              {
                    /* 00 标志位   */ dataValue[0],
                    /* 01 指令     */ 0,
                    /* 02 指令号   */ 0,
                    /* 03 指令号   */ 0,
                    /* 04 目标设备 */ 0,
                    /* 05 目标设备 */ 0,
                    /* 06 目标设备 */ 0,
                    /* 07 目标设备 */ 0,
                    /* 08 备用     */ 0,
                    /* 09 备用     */ 0
              });
            }
        }

        public Task<Data> DecodeInput(WCSDEVICE device, byte[] data)
        {
            throw new NotImplementedException();
        }

        public Task<Instruction[]> GenerateInstructions(KeyValuePair<string, WCSDEVICE> device, KeyValuePair<string, WCSDEVICE> forward, object Data)
        {
            throw new NotImplementedException();
        }
    }
}
