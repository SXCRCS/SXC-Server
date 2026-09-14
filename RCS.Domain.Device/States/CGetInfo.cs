using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Domain.Device.States
{
    public class CGetInfo
        (
          ILogger<CGetInfo> _logger
        )
    {
        /// <summary>
        /// 所有设备信息   放到容器里了 
        /// </summary>
        public Dictionary<int, MDevice> _DeviceInfo;


        public Dictionary<int, MDeviceModify> _ModifyDeviceInfo;

        static System.Object lockThis = new System.Object();
        /// <summary>
        /// 通过设备索引反馈设备信息
        /// </summary>
        /// <param name="DeviceIndex">设备索引</param>
        /// <returns></returns>
        public MDevice GetDeviceInfo(int DeviceIndex)
        {

            lock (lockThis)
            {

                if (_DeviceInfo.ContainsKey(DeviceIndex) == true)
                {
                    return _DeviceInfo[DeviceIndex];
                }
                else
                {
                    return null;
                }
            }
        }




        public MDeviceModify GetModifyDeviceInfo(int DeviceIndex)
        {

            lock (lockThis)
            {

                if (_ModifyDeviceInfo.ContainsKey(DeviceIndex) == true)
                {
                    return _ModifyDeviceInfo[DeviceIndex];
                }
                else
                {
                    return null;
                }
            }
        }



        public void ModifySetDeviceInfo(MDeviceModify ModifyDeviceInfo)
        {

            try
            {
                lock (lockThis)
                {
                    _ModifyDeviceInfo[ModifyDeviceInfo.DeviceIndex].CheackLocked = ModifyDeviceInfo.CheackLocked;
                    _ModifyDeviceInfo[ModifyDeviceInfo.DeviceIndex].DeviceIndex = ModifyDeviceInfo.DeviceIndex;
                }
                
            }
            catch (Exception ex)
            {

                _logger.LogInformation(1, "SetDeviceInfo****修改内存方法异常" + ex);
            }
        
        
        }










        /// <summary>
        /// 更新内存中的设备可变信息：故障码，是否有物，运行状态，任务号，当前X、Y坐标，控制方式
        /// </summary>
        /// <param name="deviceinfo"></param>
        public  void SetDeviceInfo(MDevice deviceinfo)
        {
            try
            {
                lock (lockThis)
                {
                    //四向车的
                    _DeviceInfo[deviceinfo.DeviceIndex].SplitByte_0 = deviceinfo.SplitByte_0;
                    _DeviceInfo[deviceinfo.DeviceIndex].handStatus = deviceinfo.handStatus;
                    _DeviceInfo[deviceinfo.DeviceIndex].CommandType = deviceinfo.CommandType;
                    _DeviceInfo[deviceinfo.DeviceIndex].CommandID = deviceinfo.CommandID;
                    _DeviceInfo[deviceinfo.DeviceIndex].CommandState = deviceinfo.CommandState;
                    _DeviceInfo[deviceinfo.DeviceIndex].BufferCommandID = deviceinfo.BufferCommandID;
                    _DeviceInfo[deviceinfo.DeviceIndex].BufferCommandState = deviceinfo.BufferCommandState;
                    _DeviceInfo[deviceinfo.DeviceIndex].TaskID = deviceinfo.TaskID;
                    _DeviceInfo[deviceinfo.DeviceIndex].TaskFlag = deviceinfo.TaskFlag;
                    _DeviceInfo[deviceinfo.DeviceIndex].Bay = deviceinfo.Bay;
                    _DeviceInfo[deviceinfo.DeviceIndex].Row = deviceinfo.Row;
                    _DeviceInfo[deviceinfo.DeviceIndex].Tier = deviceinfo.Tier;
                    _DeviceInfo[deviceinfo.DeviceIndex].HighStatus = deviceinfo.HighStatus;
                    _DeviceInfo[deviceinfo.DeviceIndex].BatteryStatus = deviceinfo.BatteryStatus;
                    _DeviceInfo[deviceinfo.DeviceIndex].FaultState = deviceinfo.FaultState;
                    _DeviceInfo[deviceinfo.DeviceIndex].MotionStatus = deviceinfo.MotionStatus;
                    _DeviceInfo[deviceinfo.DeviceIndex].LowBattery = deviceinfo.LowBattery;
                    _DeviceInfo[deviceinfo.DeviceIndex].ChargeStatus = deviceinfo.ChargeStatus;
                    _DeviceInfo[deviceinfo.DeviceIndex].TowardX = deviceinfo.TowardX;
                    _DeviceInfo[deviceinfo.DeviceIndex].FullBattery = deviceinfo.FullBattery;
                    _DeviceInfo[deviceinfo.DeviceIndex].Speed = deviceinfo.Speed;
                    _DeviceInfo[deviceinfo.DeviceIndex].FaultCode1 = deviceinfo.FaultCode1;
                    _DeviceInfo[deviceinfo.DeviceIndex].FaultCode2 = deviceinfo.FaultCode2;
                    _DeviceInfo[deviceinfo.DeviceIndex].PalletID = deviceinfo.PalletID;
                    _DeviceInfo[deviceinfo.DeviceIndex].CurrentLocal = deviceinfo.CurrentLocal;




                    //输送机的 没写完  输送机不用内存  
                   _DeviceInfo[deviceinfo.DeviceIndex].ErrorCode = deviceinfo.ErrorCode;
                    _DeviceInfo[deviceinfo.DeviceIndex].HaveGoods = deviceinfo.HaveGoods;
                    _DeviceInfo[deviceinfo.DeviceIndex].RunState = deviceinfo.RunState;
                    _DeviceInfo[deviceinfo.DeviceIndex].TaskNo = deviceinfo.TaskNo;
                   // _DeviceInfo[deviceinfo.DeviceIndex].ZCoor= deviceinfo.ZCoor;
                    _DeviceInfo[deviceinfo.DeviceIndex].XCoor = deviceinfo.XCoor;
                    _DeviceInfo[deviceinfo.DeviceIndex].YCoor = deviceinfo.YCoor;
                    _DeviceInfo[deviceinfo.DeviceIndex].ControlMode = deviceinfo.ControlMode;
                    //_DeviceInfo[deviceinfo.DeviceIndex].PalletID = deviceinfo.PalletID;
                    _DeviceInfo[deviceinfo.DeviceIndex].ArrowLocation = deviceinfo.ArrowLocation;
                    //_DeviceInfo[deviceinfo.DeviceIndex].HaveGoods = deviceinfo.HaveGoods;
                    _DeviceInfo[deviceinfo.DeviceIndex].LogicHaveGoods = deviceinfo.LogicHaveGoods;
                   // _DeviceInfo[deviceinfo.DeviceIndex].SplitByte_0 = deviceinfo.SplitByte_0;
                   _DeviceInfo[deviceinfo.DeviceIndex].SplitByte_1 = deviceinfo.SplitByte_1;
                    _DeviceInfo[deviceinfo.DeviceIndex].SplitByte_2 = deviceinfo.SplitByte_2;
                    _DeviceInfo[deviceinfo.DeviceIndex].SplitByte_3 = deviceinfo.SplitByte_3;
                    _DeviceInfo[deviceinfo.DeviceIndex].SplitByte_4 = deviceinfo.SplitByte_4;
                    _DeviceInfo[deviceinfo.DeviceIndex].SplitByte_5 = deviceinfo.SplitByte_5;
                    _DeviceInfo[deviceinfo.DeviceIndex].SplitByte_6 = deviceinfo.SplitByte_6;
                    _DeviceInfo[deviceinfo.DeviceIndex].SplitByte_7 = deviceinfo.SplitByte_7;
                    _DeviceInfo[deviceinfo.DeviceIndex].Flag = deviceinfo.Flag;
                    _DeviceInfo[deviceinfo.DeviceIndex].Status = deviceinfo.Status;
                    //_DeviceInfo[deviceinfo.DeviceIndex].InOutMode = deviceinfo.InOutMode;
                    _DeviceInfo[deviceinfo.DeviceIndex].Weight = deviceinfo.Weight;
                    _DeviceInfo[deviceinfo.DeviceIndex].Height = deviceinfo.Height;
                    _DeviceInfo[deviceinfo.DeviceIndex].Codenumber = deviceinfo.Codenumber;
                    _DeviceInfo[deviceinfo.DeviceIndex].SendMessage = deviceinfo.SendMessage;
                    _DeviceInfo[deviceinfo.DeviceIndex].ReturnMessage = deviceinfo.ReturnMessage;



                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation(1, "SetDeviceInfo****内存方法异常"+ex);
            }
            finally
            {
            }

        }











    }
}
