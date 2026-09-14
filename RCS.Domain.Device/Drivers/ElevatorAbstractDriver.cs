using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 抽象提升机驱动
    /// </summary>
    public abstract class ElevatorAbstractDriver : IDriver
    {
        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.GenerateInstructions 方法
         */
        public virtual Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward)
        {


           
            var instructions = new List<Instruction>();
            var regex = new Regex("^\\d{2}-\\d{2}-\\d{2}$");
            string DestinationDeviceT = forward.Value.Id;


            if (regex.IsMatch(device.Key))
            {
                if (device.Key.ToString().Length > 5)
                {
                    var layer = Convert.ToInt32(device.Key.Substring(6));
                    DestinationDeviceT = device.Value.Parameter.Value<string>($"conveyor{layer}");
                }
                // 取货
                instructions.Add(new()
                {
                    Type = InstructionType.ElevatorPickup,
                    OriginalDevice = device.Value.Id,
                    OriginalCoordinate = device.Key,
                    //DestinationDevice = forward.Value.Id,
                    DestinationDevice = DestinationDeviceT,
                    DestinationCoordinate = string.Empty
                });
            }
            if (regex.IsMatch(forward.Key))
            {
                
                if (forward.Key.ToString().Length > 5)
                {
                    var layer = Convert.ToInt32(forward.Key.Substring(6));
                    DestinationDeviceT = forward.Value.Parameter.Value<string>($"conveyor{layer}");
                }
                // 送货
                instructions.Add(new()
                {
                    Type = InstructionType.ElevatorSend,
                    OriginalDevice = device.Value.Id,
                    OriginalCoordinate = string.Empty,
                    //DestinationDevice = forward.Value.Id,
                    DestinationDevice = DestinationDeviceT,
                    DestinationCoordinate = forward.Key
                });
            }
            return Task.FromResult(instructions.ToArray());




        }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.SendingInstruction 方法
         */
        public virtual Task<bool> SendingInstruction(Instruction[] instructions, int index)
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
                //特殊入车完成 头 写5 合并到这
                //if ((int)instruction.Type % 10==3)
                //{
                //    header = InstructionHeader.Flag5;
                //}



                var number = BitConverter.GetBytes((ushort)instruction.Number);
                //var destination = BitConverter.GetBytes(uint.Parse(instruction.Destination.Substring(0, 2)));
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

            //byte[] bytes = new byte[4] { data[4], data[5], data[6], data[7] };

            //// 小端模式转换为整数
            //uint value = BitConverter.ToUInt32(bytes, 0);
 
            //int faultCode1 =  data[8];
            //int[] bits1 = new int[8];
            //for (int i = 1; i < 8; i++)
            //{
            //    int shift = i;
            //    int mask = 1 << shift;
            //    bits1[i] = (faultCode1 & mask) != 0 ? 1 : 0;
            //}
            //if (Convert.ToInt32(device.Id) == 15101)
            //{
            //    string kk = "";
            //}


            var raw = new JObject
            {
                /* 00 标志位   */
                /* 01 设备状态 */ ["state"] = data[1],
                /* 02 指令号   */ ["instruction"] = BitConverter.ToInt16([data[3], data[2]]),
                /* 03 指令号   */
                /* 04 层信息   */ ["layer"] = data[4],
                /* 05 层信息   */
                /* 06 层信息   */
                /* 07 层信息   */
                /* 08 开关状态 */ ["sensor"] = data[8],
                /* 09 开关状态 */
            };
            return Task.FromResult(new Data
            {
                Raw = raw,
                //Loaded = (data[8] & device.Parameter.Value<byte>("loadSensor")) > 0 ? 1 : 0,
                Loaded = (data[8] & 1) == 1 ? 1 : 0,
                State = data[1] switch { 0 => DeviceState.Idle, 1 => DeviceState.Running, 2 => DeviceState.Finished, _ => DeviceState.Error },
                Error = data[1] >= 30 ? data[1] : 0,
                Instruction = BitConverter.ToInt16([data[3], data[2]]),
                ["ack"] = new byte[10] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0 }
            });
        }

        public Task<byte[]> EncodeOutput(int device, object Data)
        {
            throw new NotImplementedException();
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
