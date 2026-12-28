using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 抽象巷道驱动
    /// </summary>
    public abstract class LanewayAbstractDriver : IDriver
    {
        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.GenerateInstructions 方法
         */
        public virtual Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward)
        {
            return Task.FromResult(new Instruction[]
            {
                // 虚拟指令，由四向车接管
                new()
                {
                    Type = InstructionType.LanewayVirtual,
                    OriginalDevice = device.Value.Id,
                    OriginalCoordinate = device.Key,
                    DestinationDevice = forward.Value.Id,
                    // shk：去接驳口时用四向车的放货格（dropCoordinate，没配用 coordinate）
                    DestinationCoordinate = forward.Value.Type == DeviceType.Laneway ? forward.Key : (StationCoordinate.Drop(forward.Value) ?? forward.Value.Parameter.Value<string>($"coord{device.Value.Id}"))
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
            throw new InvalidOperationException();
        }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.DecodeInput 方法
         */
        public virtual Task<Data> DecodeInput(Models.Device device, byte[] data)
        {
            throw new InvalidOperationException();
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
