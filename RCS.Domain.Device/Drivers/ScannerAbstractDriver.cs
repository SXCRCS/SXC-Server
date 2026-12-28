using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 抽象扫码器驱动
    /// </summary>
    public abstract class ScannerAbstractDriver : IDriver
    {
        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.GenerateInstructions 方法
         */
        public virtual Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward)
        {
            throw new InvalidOperationException();
        }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.SendingInstruction 方法
         */
        public virtual Task<bool> SendingInstruction(Models.Device device, Instruction[] instructions, int index)
        {
            throw new InvalidOperationException();
        }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.EncodeOutput 方法
         */
        public virtual Task<byte[]> EncodeOutput(Models.Device device, Instruction instruction, InstructionHeader header)
        {
            if (instruction == null)
            {
                return Task.FromResult(new byte[30]);
            }
            else
            {
                var barcode = new byte[19];
                var parameters = Encoding.ASCII.GetBytes(instruction.Parameters?.Trim() ?? string.Empty);
                Array.Copy(parameters, 0, barcode, 0, Math.Min(parameters.Length, barcode.Length));
                return Task.FromResult(new byte[]
                {
                    /* 00 标志位 */ (byte)header,
                    /* 01 检尺   */ 0,
                    /* 02 重量   */ 0,
                    /* 03 重量   */ 0,
                    /* 04 重量   */ 0,
                    /* 05 重量   */ 0,
                    /* 06 条码   */ barcode[0],
                    /* 07 条码   */ barcode[1],
                    /* 08 条码   */ barcode[2],
                    /* 09 条码   */ barcode[3],
                    /* 10 条码   */ barcode[4],
                    /* 11 条码   */ barcode[5],
                    /* 12 条码   */ barcode[6],
                    /* 13 条码   */ barcode[7],
                    /* 14 条码   */ barcode[8],
                    /* 15 条码   */ barcode[9],
                    /* 16 条码   */ barcode[10],
                    /* 17 条码   */ barcode[11],
                    /* 18 条码   */ barcode[12],
                    /* 19 条码   */ barcode[13],
                    /* 20 条码   */ barcode[14],
                    /* 21 条码   */ barcode[15],
                    /* 22 条码   */ barcode[16],
                    /* 23 条码   */ barcode[17],
                    /* 24 条码   */ barcode[18],
                    /* 25 条码   */ barcode[19],
                    /* 26 条码   */ 
                    /* 27 预留   */ 0,
                    /* 28 预留   */ 0,
                    /* 29 预留   */ 0
                });
            }
        }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.DecodeInput 方法
         */
        public virtual Task<Data> DecodeInput(Models.Device device, byte[] data)
        {
            //if (device.Id == "17102")
            //{
                 
            //}

            if (data.Length < 30)
            {
                return Task.FromResult<Data>(null);
            }
            //byte[] weightBytes = new byte[] { data[2], data[3], data[4], data[5] };
            //float weight = BitConverter.ToSingle(weightBytes.Reverse().ToArray(), 0);

            //float weight = (data != null && data.Length >= 6)? BitConverter.ToSingle(new byte[] { data[5], data[4], data[3], data[2] }, 0): 0f;
            //float weight =  BitConverter.ToSingle(new byte[] { data[5], data[4], data[3], data[2] },0);
            int weight =  BitConverter.ToInt32(new byte[] { data[5], data[4], data[3], data[2] });
            //if (Math.Abs(weight) < 0.0001f)
            //{
            //    weight = 0f;
            //}
            //var a = Encoding.ASCII.GetString(data, 6, data.Length-9).Trim('\0');
            byte inKind = 7;
            //条码 从第7个字节开始
            var raw = new JObject
            {
                /* 00 标志位 */ ["flag"] = data[0],
                /* 01 检尺   */ ["size"] = data[1],
                /* 02 重量   */ ["weight"] = weight.ToString("0.0000"),
                /* 03 重量   */
                /* 04 重量   */
                /* 05 重量   */
                /* 06 条码   */ ["barcode"] = Encoding.ASCII.GetString(data, 6, data.Length - 9).Trim('\0'),
                /* 07 条码   */
                /* 08 条码   */
                /* 09 条码   */
                /* 10 条码   */
                /* 11 条码   */
                /* 12 条码   */
                /* 13 条码   */
                /* 14 条码   */
                /* 15 条码   */
                /* 16 条码   */
                /* 17 条码   */
                /* 18 条码   */
                /* 19 条码   */
                /* 20 条码   */
                /* 21 条码   */
                /* 22 条码   */
                /* 23 条码   */
                /* 24 条码   */
                /* 25 条码   */
                /* 26 条码   */
                /* 27 预留   */
                /* 28 预留   */
                /* 29 预留   */
                /* 30 预留   */["kind"] = inKind,
            };
            return Task.FromResult(new Data
            {
                Raw = raw,
                State = data.Skip(6).Any(b => b != 0x00) ? DeviceState.Running : DeviceState.Idle,
                Error = 0,
                ["ack"] = new byte[30] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }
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
