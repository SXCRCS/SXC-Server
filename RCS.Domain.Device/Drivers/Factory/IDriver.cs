using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 所有人的爹 
    /// 表示设备驱动程序 
    /// 1.实现IDriver 接口 规定了通信驱动必须实现的方法标签
    /// 2.每个设备类型实现抽象类  =>  抽象类中实现基本的virtual方法 和abstract 方法
    /// 3.新增特殊类型的需要 直接实现Class 去继承抽象类  这样就完全解耦了，每一个方法传入的参数 都是抽象类 或者Object 泛型
    /// 4.驱动使用Factory 类 通过反射实例化出对应的子类对象 => 就会根据新的派生类重写 override 或者 使用父类的virtual方法调用数据
    /// </summary>
    public interface IDriver
    {
        /// <summary>
        /// Kevin 拆分任务方法 四向车拆分任务
        /// </summary>
        /// <param name="device"></param>
        /// <param name="forward"></param>
        /// <param name="Data"></param>
        /// <returns></returns>

        Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.WCSDEVICE> device, KeyValuePair<string, Models.WCSDEVICE> forward, object Data);


        /// <summary>
        /// 生成指令 
        /// Update KUn 3.0
        /// 插入到 T_DEVICE_TASK
        /// 逻辑就是不同的驱动 生成不同的任务插入
        ///  KeyValuePair  是单挑 键值对
        /// </summary>
        /// <param name="device">设备</param>
        /// <param name="forward">目标</param>
        /// <returns>指令</returns>
        Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward);


        /// <summary>
        /// 发送指令   预留
        /// </summary>
        /// <param name="device">执行设备，载货和实时数据是发送前刚从下位机读的</param>
        /// <param name="instructions">指令组</param>
        /// <param name="index">序号</param>
        /// <returns>如果允许发送，为 True；否则为 False</returns>
        Task<bool> SendingInstruction(Models.Device device, Instruction[] instructions, int index);

        /// <summary>
        /// 编码输出
        /// </summary>
        /// <param name="device">设备</param>
        /// <param name="instruction">指令</param>
        /// <param name="header">指令头</param>
        /// <returns>输出报文</returns>
        Task<byte[]> EncodeOutput(Models.Device device, Instruction instruction, InstructionHeader header);

        /// <summary>
        /// 解码输入  WCS
        /// </summary>
        /// <param name="device">设备</param>
        /// <param name="data">数据</param>
        /// <returns>输入信息</returns>
        Task<Data> DecodeInput(Models.Device device, byte[] data);

        /// <summary>
        /// 编码输出 重写的 把所有的要的的数据拼接到这里了
        /// </summary>
        /// <param name="device">设备  当前设备号</param>
        /// <param name="instruction">指令</param>
        /// <param name="header">指令头</param>
        /// <returns>输出报文</returns>
        Task<byte[]> EncodeOutput(int device, object Data);

        /// <summary>
        /// 解码输入 Kevin  1. 输送机 ok   2.条码扫描 ok 3.四向车
        /// 四向车返回接口数据的
        /// </summary>
        /// <param name="device">设备</param>
        /// <param name="data">数据</param>
        /// <returns>输入信息</returns>
        Task<Data> DecodeInput(Models.WCSDEVICE device, byte[] data);
    }
}
