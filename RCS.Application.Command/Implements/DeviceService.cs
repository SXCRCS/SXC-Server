using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Microsoft.Extensions.Logging;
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
        INotification notification,     // 总线通知
        ILogger<DeviceService> logger   // 日志
    ) : IDeviceService
    {
        /// <summary>
        /// 后台作业逐张处理：第一条命令取清单，后面一张一条命令。一张出错只影响它自己，记日志，接着做下一张
        /// </summary>
        private async System.Threading.Tasks.Task RunEach<T>(T command, Func<T, T> next, Func<T, string> failed = null) where T : class, ICommand
        {
            await commandBus.Execute(command);
            while ((command = next(command)) != null)
            {
                notification.Clear();   // 上一张的提示不能算到这一张头上
                try
                {
                    await commandBus.Execute(command);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "{Command} 有一张处理出错，已撤销，接着做下一张。{Note}", typeof(T).Name, failed?.Invoke(command));
                }
            }
        }


        /*
         *实现部分：获取任务 - [T_DEVICE_TASK] 表的任务指令生成作业
         */
        public System.Threading.Tasks.Task GenerateInstruction() => RunEach(new AutoGenerateCommand(), c => c.Next);


        //public System.Threading.Tasks.Task InitClass1()
        //{
        //    return commandBus.Execute(new InitClass1Command()); 
        //} 
        public System.Threading.Tasks.Task InitDictDataRep()
        {
            return commandBus.Execute(new InitDictDataRepCommand()); 
        }

        /// <summary>
        /// 禁用单车
        /// </summary>
        /// <returns></returns>
        public async Task<Failure> ManualForbiddenSingleVehicles(int Vehicle, string strForbidden, string @operator)
        {
            await commandBus.Execute(new ManualForbiddenSingleVehiclesCommand { Vehicle = Vehicle, Forbidden = strForbidden, Operator = @operator });
            return notification.FirstOrDefault();
        }

        public async System.Threading.Tasks.Task AutoSafeDoorTask()
        {
            var command = new AutoSafeDoorCommand();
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
        public async Task<Failure> ManualUpdateCellStatus(string id, bool loaded, string @operator)
        {
            await commandBus.Execute(new ManualUpdateCellStatusCommand { Id = id, cellStatus = loaded, Operator = @operator });
            return notification.FirstOrDefault();
        }

        public async System.Threading.Tasks.Task<bool> stationModeUpdate(string device, int mode)
        {
            var command = new StationModeCommand();
            command.Device = device;
            command.Mode = mode;
            await commandBus.Execute(command);
            return command.res;
        }









       /// <summary>
       /// 禁用所有车
       /// </summary>
       /// <param name="loaded"></param>
       /// <returns></returns>
        public async Task<(Failure Failure, bool Forbidden)> ManualForbiddenVehicles(bool loaded, string @operator)
        {
            var command = new ManualForbiddenVehiclesCommand { Forbidden = loaded, Operator = @operator };
            await commandBus.Execute(command);
            return (notification.FirstOrDefault(), command.ReturnForbidden);
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.AcceptConnection 方法
         */
        public async Task<JObject> AcceptConnection(string id, Func<JObject, System.Threading.Tasks.Task> broadcastHandler)
        {
            var command = new AutoConnectCommand { ConnectionId = id };
            await commandBus.Execute(command);
            command.SocketConnection.BroadcastHandler ??= broadcastHandler;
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
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.SendInstruction 方法
         */
        public System.Threading.Tasks.Task SendInstruction() => RunEach(new AutoSendCommand(), c => c.Next, c => c.Written
            ? $"指令 #{c.Parameter.Id} 撤销前已写给 PLC，PLC 可能已经收到（指令号【{c.Parameter.Number}】，设备【{c.Parameter.OriginalDevice}】）：一直发不出去时请到现场核对，做完了的人工点完成。" : null);






        /// <summary>
        /// 获取T_DEVICE_TASK任务 插入到rms_tasks  
        /// </summary>
        /// <returns></returns>
        public System.Threading.Tasks.Task AutoGetManageTask() => RunEach(new AutoGetManageTaskCommand(), c => c.Next);













        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.CompleteInstruction 方法
         */
        public System.Threading.Tasks.Task CompleteInstruction() => RunEach(new AutoCompleteCommand(), c => c.Next);

        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.ManualInstruction 方法
         */
        public async Task<(Failure Failure, string Message)> ManualInstruction(string device, string type, int? id, string forward, string original, string destination, string parameters, string barcode, string @operator)
        {
            var command = new ManualSendCommand
            {
                Id = id,
                Device = device,
                Type = Enum.TryParse<InstructionType>(type, out var result) ? result : default,
                Forward = forward,
                OriginalCoordinate = original,
                DestinationCoordinate = destination,
                Parameters = parameters,
                Barcode = barcode,
                Operator = @operator
            };
            await commandBus.Execute(command);
            return (notification.FirstOrDefault(), command.Message);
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
          int taskKind, string barcode, string parameters, string @operator)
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
                Parameters = parameters,
                Operator = @operator
            });
            return notification.FirstOrDefault();
        }




        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.DeleteInstruction 方法
         */
        public async Task<(Failure Failure, int Control, string Barcode, bool Whole)> DeleteInstruction(int id, string @operator)
        {
            var command = new ManualDeleteCommand { Id = id, Operator = @operator };
            await commandBus.Execute(command);
            return (notification.FirstOrDefault(), command.Control, command.Barcode, command.Whole);
        }
        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.UpdateRouteStatus 方法
         */

        public async Task<Failure> UpdateRouteStatus(int id, int intFlag, string status, string @operator = null)
        {
            await commandBus.Execute(new ManualEnableRouteCommand { ID = id, flag = intFlag, Enabled = status, Operator = @operator });
            return notification.FirstOrDefault();
        }




        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.DeleteInstruction 方法
         */
        public async Task<(Failure Failure, int Control, string Barcode, bool Whole)> CompleteInstruction(int id, string @operator)
        {
            var command = new ManualCompleteCommand { Id = id, Operator = @operator };
            await commandBus.Execute(command);
            return (notification.FirstOrDefault(), command.Control, command.Barcode, id < 0);
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.EnableDevice 方法
         */
        public async Task<Failure> EnableDevice(string id, bool enabled, string @operator = null)
        {
            await commandBus.Execute(new ManualEnableCommand
            {
                Device = id,
                Enabled = enabled,
                Operator = @operator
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
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.SetLogicGoods 方法
         */
        public async Task<Failure> SetLogicGoods(string id, bool hasGoods)
        {
            await commandBus.Execute(new ManualLogicGoodsCommand { Device = id, HasGoods = hasGoods });
            return notification.FirstOrDefault();
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IDeviceService.RefreshDevice 方法
         */
        public async Task<Failure> RefreshDevice(string id)
        {
            var command = new ManualRefreshCommand { Device = id };
            await commandBus.Execute(command);
            if (notification.FirstOrDefault() is { } refused)
            {
                return refused;
            }
            // 和正常收上报一样，提交以后写应答，不然设备一直停在“完成”、不接新指令
            if (command.Acknowledgment != null)
            {
                try
                {
                    await command.DeviceConnection.Write(id, command.Acknowledgment);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "设备【{Device}】刷新后写应答失败。", id);
                    return new Failure { PropertyName = nameof(Exception), ErrorMessage = Kean.Domain.Device.ErrorEnum.数据写入失败, AttemptedValue = ex.GetBaseException().Message };
                }
            }
            return null;
        }
    }
}
