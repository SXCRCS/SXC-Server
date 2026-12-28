using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Protocols;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 抽象提升机驱动（托盘库车换层协议，字段见 Protocols/ElevatorProtocol）
    /// shk：只给监控用：用协议层解码 DB2，供界面显示状态。驱动不编码任何命令，不写提升机 DB1；
    /// shk：提升机 DB1 只由提升机服务（LiftService）按字段写。旧任务路径不给提升机生成、下发指令。
    /// </summary>
    public abstract class ElevatorAbstractDriver : IDriver
    {

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.GenerateInstructions 方法
         * shk：旧任务路径不再给提升机拆指令
         */
        public virtual Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward)
        {
            return Task.FromResult(Array.Empty<Instruction>());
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
         * shk：驱动不编码提升机命令：返回空报文（连接对空报文不写），提升机 DB1 只由提升机服务写
         */
        public virtual Task<byte[]> EncodeOutput(Models.Device device, Instruction instruction, InstructionHeader header)
        {
            return Task.FromResult(Array.Empty<byte>());
        }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.DecodeInput 方法
         * shk：用协议层解码 DB2，只给监控显示；不附带应答
         */
        public virtual Task<Data> DecodeInput(Models.Device device, byte[] data)
        {
            var status = ElevatorProtocol.Decode(data);
            if (status == null)
            {
                return Task.FromResult<Data>(null);
            }
            var raw = new JObject
            {
                /* 01 设备状态 */ ["state"] = status.State,
                /* 02 任务号   */ ["instruction"] = status.TaskNo,
                /* 04 层号     */ ["layer"] = status.Layer,
                /* 08 开关状态 */ ["sensor"] = status.Sensor,
            };
            var result = new Data
            {
                Raw = raw,
                Loaded = status.CabinOccupied ? 1 : 0,
                State = status.Idle ? DeviceState.Idle : status.Running ? DeviceState.Running : status.Completed ? DeviceState.Finished : DeviceState.Error,
                Error = status.Faulted ? status.State : 0,
                Instruction = status.TaskNo
            };
            return Task.FromResult(result);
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
