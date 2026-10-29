using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Application.Command.Implements
{
    /// <summary>
    /// 设备命令服务实现
    /// </summary>
    public sealed class DeviceService(
        ICommandBus commandBus,     // 命令总线
        INotification notification  // 总线通知
    ) : IDeviceService
    {
        //public System.Threading.Tasks.Task InitClass1()
        //{
        //    return commandBus.Execute(new InitClass1Command()); 
        //} 
        public System.Threading.Tasks.Task InitDictDataRep()
        {
            return commandBus.Execute(new InitDictDataRepCommand()); 
        }



        /*
       * 实现 RmsTask 方法的job
       * 
       */
        public async System.Threading.Tasks.Task RmsTaskSchedule()
        {
            var command = new RmsTaskScheduleCommand();
            await commandBus.Execute(command);
        }

        /// <summary>
        /// 禁用单车
        /// </summary>
        /// <returns></returns>
        public async System.Threading.Tasks.Task ManualForbiddenSingleVehicles(int Vehicle,string strForbidden)
        {
            var command = new ManualForbiddenSingleVehiclesCommand();
            command.Vehicle = Vehicle;
            command.Forbidden = strForbidden;
            await commandBus.Execute(command);

        }

        /// <summary>
        /// DeleteRmsTask 
        /// </summary>
        /// <param name="id"></param>
        /// <param name="vehicles"></param>
        /// <returns></returns>
        public async System.Threading.Tasks.Task ManualRmsTaskDelete(long id, int? vehicles)
        {
            var command = new ManualDeleteRmsTaskCommand();
            command.id = id;
            command.rmsNo = vehicles;
            await commandBus.Execute(command);


        }

       /// <summary>
       /// 修改四项车步骤
       /// Update KUn 2.0
       /// </summary>
       /// <param name="id"></param>
       /// <param name="vehicles"></param>
       /// <param name="status"></param>
       /// <returns></returns>
        public async Task<Failure> ManualRmsTaskStep(long id, int vehicles, int status,int taskKind)
        {
            var command = new ManualUpdateStepCommand();
            command.Id = id;
            command.status = status;
            command.vehicles = vehicles;
            command.taskKind = taskKind;
            await commandBus.Execute(command);
            //return command.Returnbool;
            return notification.FirstOrDefault();

        }


        /// <summary>
        /// 自动换层
        /// </summary>
        /// <returns></returns>
        public async System.Threading.Tasks.Task TaskAutoChangeLayerTask()
        {

            var command = new AutoChangeLayerTaskCommand();
            await commandBus.Execute(command);

        }


        public async System.Threading.Tasks.Task TaskAutoCheckOtherRoute()
        {
            var command = new AutoCheckOtherRouteCommand();
            await commandBus.Execute(command);
        }



        /// <summary>
        /// 自动充电
        /// </summary>
        /// <returns></returns>
        public async System.Threading.Tasks.Task AutoBatteyTask()
        {
            var command = new AutoBatteyCommand();
            await commandBus.Execute(command);
        }


        public async System.Threading.Tasks.Task AutoSafeDoorTask()
        {
            var command = new AutoSafeDoorCommand();
            await commandBus.Execute(command);

        }






        public async System.Threading.Tasks.Task RmsUpToGetGoodsTask()
        {

            var command = new RmsUpToGetGoodsCommand();
            await commandBus.Execute(command);

        }





        /// <summary>
        /// 自动完成小任务
        /// </summary>
        /// <returns></returns>

        public async System.Threading.Tasks.Task AutoFinishInstructionTask()
        {
            var command = new AutoFinishRmsinstructionsCommand();
            await commandBus.Execute(command);

        }

        public async System.Threading.Tasks.Task AutoFinishRmsTask()
        {


            var command = new AutoFinishRmsTaskCommand();
            await commandBus.Execute(command);
        }


        public async System.Threading.Tasks.Task AutoDealSelectRmsTask()
        {

            var command = new AutoDealSelectRmsCommand();
            await commandBus.Execute(command);
        }




        /// <summary>
        /// 处理死锁
        /// </summary>
        /// <returns></returns>
        public async System.Threading.Tasks.Task AutoChechDeathLockTask()
        {
            var command = new AutoCheckDeathLockCommand();
            await commandBus.Execute(command);
        }


        /// <summary>
        /// 自动申请空托盘 给WMS
        /// </summary>
        /// <returns></returns>
        public async System.Threading.Tasks.Task AutoEmptyApplyTask()
        {

            var command = new AutoEmptyApplyCommand();
            await commandBus.Execute(command);

        }

        /// <summary>
        /// 监控界面修改设备状态
        /// </summary>
        /// <returns></returns>
        public async System.Threading.Tasks.Task ManualUpdateCellStatus(string id, bool loaded)
        {

            var command = new ManualUpdateCellStatusCommand( );
            command.Id = id;
            command.cellStatus = loaded;
            await commandBus.Execute(command);

        }

        public async System.Threading.Tasks.Task<bool> stationModeUpdate(string device, int mode,int number,string pointCode)
        {
            var command = new StationModeCommand();
            command.Device = device;
            command.Mode = mode;
            command.Number = number;
            command.pointCode = pointCode;
            await commandBus.Execute(command);
            return command.res;
        }









        /// <summary>
        /// 充电桩状态
        /// </summary>
        /// <param name="id"></param>
        /// <param name="loaded"></param>
        /// <returns></returns>
        public async System.Threading.Tasks.Task ManualUpdateChargeStation(string id, bool loaded)
        {

            var command = new ManualUpdateChargeStationCommand();
            command.Id = id;
            command.cellStatus = loaded;
            await commandBus.Execute(command);

        }

       /// <summary>
       /// 禁用所有车
       /// </summary>
       /// <param name="loaded"></param>
       /// <returns></returns>
        public async Task<bool> ManualForbiddenVehicles(bool loaded)
        {

            var command = new ManualForbiddenVehiclesCommand { };
            command.Forbidden = loaded;
            await commandBus.Execute(command);
            return command.ReturnForbidden;
        }



        /// <summary>
        /// 指令相关   发送任务处理部分 瞎几把发的  简易版本
        /// </summary>
        /// <returns></returns>
        public async System.Threading.Tasks.Task RmsInstructionsSchedule()
        {
            var command = new RmsInstructionsScheduleCommand();
            await commandBus.Execute(command);
        }




        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.AcceptConnection 方法
         */
        public async Task<JObject> AcceptConnection(string id, Func<JObject, System.Threading.Tasks.Task> broadcastHandler)
        {
            var command = new AutoConnectCommand { ConnectionId = id };
            await commandBus.Execute(command);
            command.SocketConnection.BroadcastHandler ??= e => broadcastHandler.Invoke(e).Wait();
            return command.Acknowledgement as JObject;
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.CreateConnection 方法
         */
        public async Task<Func<System.Threading.Tasks.Task>> CreateConnection(string type)
        {
            var command = new AutoConnectCommand { ConnectionType = type };
            await commandBus.Execute(command);
            await command.DeviceConnection.Open();
            return command.DeviceConnection.Close;
        }
        /// <summary>
        /// 四项车连接1
        /// </summary>
        /// <param name="type"></param>
        /// <returns></returns>
        public async Task<Func<System.Threading.Tasks.Task>> CreateConnectionFour(string type, string vehicalNo)
        {
            var command = new AutoConnectFourCommand { ConnectionType = type,VehicalNo = vehicalNo };
            await commandBus.Execute(command);
            await command.DeviceConnection.Open();
            return command.DeviceConnection.Close;
        }

        /// <summary>
        /// 建立 TCP 设备连接
        /// </summary>
        /// <param name="type"></param>
        /// <returns></returns>
        public async Task<Func<System.Threading.Tasks.Task>> CreateConnectionTcp(string type)
        {
            var command = new AutoConnectTcpCommand { ConnectionType = type };
            await commandBus.Execute(command);
            await command.DeviceConnection.Open();
            return command.DeviceConnection.Close;
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.GenerateInstruction 方法
         */
        public async System.Threading.Tasks.Task GenerateInstruction()
        {
            var command = new AutoGenerateCommand();
            await commandBus.Execute(command);
            while (command.Next != null)
            {
                command = command.Next;
                await commandBus.Execute(command);
                notification.Clear();
            }
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.SendInstruction 方法
         */
        public async System.Threading.Tasks.Task SendInstruction()
        {
            var command = new AutoSendCommand();
            await commandBus.Execute(command);
            while (command.Next != null)
            {
                command = command.Next;
                await commandBus.Execute(command);
                notification.Clear();
            }
        }






        /// <summary>
        /// 获取T_DEVICE_TASK任务 插入到rms_tasks  
        /// </summary>
        /// <returns></returns>
        public async System.Threading.Tasks.Task AutoGetManageTask()
        {
            var command = new AutoGetManageTaskCommand();
            await commandBus.Execute(command);
            while (command.Next != null)
            {
                command = command.Next;
                await commandBus.Execute(command);
            }



            //var command = new AutoGetManageTaskCommand();
            //await commandBus.Execute(command);
        }













        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.CompleteInstruction 方法
         */
        public async System.Threading.Tasks.Task CompleteInstruction()
        {
            var command = new AutoCompleteCommand();
            await commandBus.Execute(command);
            while (command.Next != null)
            {
                command = command.Next;
                await commandBus.Execute(command);
                notification.Clear();
            }
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.ManualInstruction 方法
         */
        public async Task<Failure> ManualInstruction(string device, string type, int? id, string forward, string original, string destination, string parameters, string barcode)
        {
            await commandBus.Execute(new ManualSendCommand
            {
                Id = id,
                Device = device,
                Type = Enum.TryParse<InstructionType>(type, out var result) ? result : default,
                Forward = forward,
                OriginalCoordinate = original,
                DestinationCoordinate = destination,
                Parameters = parameters,
                Barcode = barcode
            });
            return notification.FirstOrDefault();
        }

        /// <summary>
        /// 手动RMS大任务
        /// </summary>
        /// <param name="id"></param>
        /// <param name="device"></param>
        /// <param name="type"></param>
        /// <param name="forward"></param>
        /// <param name="OriginalCoordinate"></param>
        /// <param name="DestinationCoordinate"></param>
        /// <param name="status"></param>
        /// <param name="taskKind"></param>
        /// <param name="barcode"></param>
        /// <param name="parameters"></param>
        /// <returns></returns>
        public async Task<Failure> ManualRmsTask(long id, string device, string type, string forward, string OriginalCoordinate, string DestinationCoordinate, int status,
          int taskKind, string barcode, string parameters)
        {
            await commandBus.Execute(new ManualVehiclesSendCommand
            {
                Id = id,
                Device = device,
                //Type = Enum.TryParse<InstructionType>(type, out var result) ? result : default,
                Forward = forward,
                OriginalCoordinate = OriginalCoordinate,
                DestinationCoordinate = DestinationCoordinate,
                status = status,
                taskKind = taskKind,
                Barcode = barcode,
                Parameters = parameters
            });
            return notification.FirstOrDefault();
        }




        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.DeleteInstruction 方法
         */
        public async Task<Failure> DeleteInstruction(int id)
        {
            await commandBus.Execute(new ManualDeleteCommand { Id = id });
            return notification.FirstOrDefault();
        }
        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.UpdateRouteStatus 方法
         */

        public async Task<Failure> UpdateRouteStatus(int id, int intFlag, string status)
        {
            await commandBus.Execute(new ManualEnableRouteCommand { ID = id,flag = intFlag, Enabled  = status });
            return notification.FirstOrDefault();
        }




        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.DeleteInstruction 方法
         */
        public async Task<Failure> CompleteInstruction(int id)
        {
            await commandBus.Execute(new ManualCompleteCommand { Id = id });
            return notification.FirstOrDefault();
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.EnableDevice 方法
         */
        public async Task<Failure> EnableDevice(string id, bool enabled)
        {
            await commandBus.Execute(new ManualEnableCommand
            {
                Device = id,
                Enabled = enabled
            });
            return notification.FirstOrDefault();
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.AcknowledgeDevice 方法
         */
        public async Task<Failure> AcknowledgeDevice(string id)
        {
            await commandBus.Execute(new ManualAcknowledgeCommand { Device = id });
            return notification.FirstOrDefault();
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.ResetDevice 方法
         */
        public async Task<Failure> ResetDevice(string id)
        {
            await commandBus.Execute(new ManualResetCommand { Device = id });
            return notification.FirstOrDefault();
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.RefreshDevice 方法
         */
        public async Task<Failure> RefreshDevice(string id)
        {
            await commandBus.Execute(new ManualRefreshCommand { Device = id });
            return notification.FirstOrDefault();
        }
    }
}
