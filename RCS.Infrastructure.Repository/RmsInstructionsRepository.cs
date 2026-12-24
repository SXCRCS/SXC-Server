using AutoMapper;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 设备仓库
    /// </summary>
    public class RmsInstructionsRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
          ILogger<RmsInstructionsRepository> _logger
    ) : Domain.Device.Repositories.IRmsInstructionsRepository
    {
        private async Task<List<Rms_instructions>> FindAsync(Expression<Func<rms_instructions, bool?>> where) =>
            mapper.Map<List<Rms_instructions>>(await database.From<rms_instructions>().Where(where).Select());

        /// <summary>改符合条件的行，返回改了几行</summary>
        private Task<int> UpdateAsync(Expression<Func<rms_instructions, bool?>> where, object values) => database.From<rms_instructions>().Where(where).Update(values);

        /*
         * KUn WCS
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetDevices 方法
         */
        public async Task<IEnumerable<Rms_instructions>> GetRMSInstructions()
        {
            return mapper.Map<IEnumerable<Rms_instructions>>(await database.From<rms_instructions>().Select());
        }
        /// <summary>
        /// 通过大任务号查出当前车对应的小任务
        /// </summary>
        public async Task<IEnumerable<Rms_instructions>> GetRMSInstructionsByTaskNo(long longTaskNo) =>
            await FindAsync(a => a.task_no == longTaskNo);

        /// <summary>
        /// 查出小任务数量
        /// </summary>
        public async Task<int> GetRMSInstructionsCountByTaskNo(long longTaskNo)
        {
            return (await database.From<rms_instructions>().Where(a => a.task_no == longTaskNo)
                .Single(a => new { Count = Function.Count(a.task_no) })).Count; ;
        }

        /// <summary>
        /// 返回当前车对应的小任务
        /// </summary>
        public async Task<IEnumerable<Rms_instructions>> GetRMSInstructionsByVehicalNo(int intVehicalNo) =>
            await FindAsync(a => a.rms_no == intVehicalNo);

        /// <summary>
        /// 通过车号取出当前小任务的数量
        /// </summary>
        public async Task<int> GetRMSInstructionTaskCounto(int intVehicalNo)
        {
            return (await database.From<rms_instructions>().Where(a => a.rms_no == intVehicalNo).Single(i => new { Count = Function.Count(i.task_no) })).Count;
        }

        public async Task<List<Rms_instructions>> GetRMSInstructionsList()
        {
            return mapper.Map<List<Rms_instructions>>(await database.From<rms_instructions>().Select());
        }

        public Task<List<Rms_instructions>> GetInstructionsByBarcode(string barcode) =>
            FindAsync(a => a.pallet_barcode == barcode);

        /// <summary>
        /// 任务完成
        /// </summary>
        public Task<List<Rms_instructions>> GetRMSInstructionscOMPLETEList() =>
            FindAsync(a => a.status == 999);
        /// <summary>
        /// 取出当前小任务号对应的任务
        /// </summary>
        public Task<List<Rms_instructions>> GetInstructionsNo(int rmsInstructionNo) =>
            FindAsync(a => a.instructions_no == rmsInstructionNo);

        /// <summary>
        /// 判断当前 命令 不能是3和4
        /// </summary>
        public Task<List<Rms_instructions>> GetTaskComand34(int rmsInstructionNo, int vehicle) =>
            FindAsync(a => (a.device_command_index == 3 || a.device_command_index == 4) && a.rms_no == vehicle && a.instructions_no != rmsInstructionNo);

        /// <summary>
        /// 取出所有LockedCell 不为空所有任务
        /// </summary>
        public async Task<List<Rms_instructions>> GetInstructionsListByLockedCell(int intLayer)
        {
            var layerPrefix = $"{intLayer:D2}-";
            return await FindAsync(a => a.locked_cell != null && a.start_cell.StartsWith(layerPrefix));
        }

        /// <summary>
        /// 通过remark 查询对应remark的所有任务
        /// </summary>
        public Task<List<Rms_instructions>> GetOnWayOtherCarInstructionsList(string remark) =>
            FindAsync(a => a.remark != null && a.remark != "" && a.remark.Contains(remark));

        /// <summary>
        /// 取出小任务的第一行
        /// </summary>
        public async Task<Rms_instructions> GetRMSInstructionsFirst(RMSTasks task)
        {
            return (await FindAsync(a => a.task_no == task.Task_no)).FirstOrDefault();
        }

        /// <summary>
        /// 创建新指令
        /// </summary>
        public async Task<bool> InsertInstructionsTask(Rms_instructions bean)
        {
            var entity = mapper.Map<rms_instructions>(bean);
            entity.task_no = bean.task_no;
            entity.instructions_no = bean.instructions_no;
            entity.task_kind = bean.task_kind;
            entity.instructions_level = bean.instructions_level;
            entity.rms_no = bean.rms_no;
            entity.remark = bean.remark;
            entity.device_command_index = bean.device_command_index;
            entity.status = bean.status;
            entity.start_cell = bean.start_cell;
            entity.end_cell = bean.end_cell;
            entity.current_cell = bean.current_cell;
            entity.locked_cell = bean.locked_cell;
            entity.pallet_barcode = bean.pallet_barcode;
            entity.create_time = bean.create_time;
            entity.CommandType = bean.CommandType;
            entity.Cache_end_cell = "-";
            entity.Cache_locked_cell = "-";
            entity.DoorClosingSign = "-";
            entity.IFPassDoor = "off";
            var id = await database.From<rms_instructions>().Add(entity);
            return id != null;
        }

        /// <summary>
        /// 插入小任务
        /// </summary>
        public async Task<bool> AStarInsertInstruction(Rms_instructions bean)
        {
            var entity = mapper.Map<rms_instructions>(bean);
            entity.instructions_no = bean.instructions_no;
            entity.task_no = bean.task_no;
            entity.task_kind = bean.task_kind;
            entity.instructions_level = bean.instructions_level;
            entity.rms_no = bean.rms_no;
            entity.status = bean.status;
            entity.start_cell = bean.start_cell;
            entity.end_cell = bean.end_cell;
            entity.current_cell = bean.current_cell;
            entity.locked_cell = bean.locked_cell;
            entity.device_command_index = bean.device_command_index;
            entity.pallet_barcode = bean.pallet_barcode;
            entity.send_count = bean.send_count;
            entity.create_time = bean.create_time;
            entity.CommandType = bean.CommandType;
            entity.instructions_no_send = bean.instructions_no_send;
            entity.Cache_end_cell = "-";
            entity.Cache_locked_cell = "-";
            entity.remark = "-";
            entity.orderIndex = bean.instructions_no_send;
            entity.DoorClosingSign = "-";
            entity.IFPassDoor = "off";
            var id = await database.From<rms_instructions>().Add(entity);
            return id != null;
        }

        /// <summary>
        /// 预发送 拆分
        /// </summary>
        public async Task<bool> InsertInstructionsTaskRD(Rms_instructions bean)
        {
            var entity = mapper.Map<rms_instructions>(bean);
            entity.instructions_no = bean.instructions_no;
            entity.task_no = bean.task_no;
            entity.instructions_level = bean.instructions_level;
            entity.status = bean.status;
            entity.task_kind = bean.task_kind;
            entity.rms_no = bean.rms_no;
            entity.device_command_index = bean.device_command_index;
            entity.locked_cell = bean.locked_cell;
            entity.start_cell = bean.start_cell;
            entity.end_cell = bean.end_cell;
            entity.current_cell = bean.current_cell;
            entity.pallet_barcode = bean.pallet_barcode;
            entity.run_fast = (int)bean.run_fast;
            entity.Cache_end_cell = "-";
            entity.Cache_locked_cell = "-";
            entity.remark = "-";
            entity.current_cell = "-";
            entity.create_time = DateTime.Now;
            entity.DoorClosingSign = "-";
            entity.IFPassDoor = "off";
            var id = await database.From<rms_instructions>().Add(entity);
            return id != null;
        }

        public async Task<bool> InsertInstructionsTaskDoor(Rms_instructions bean)
        {
            var entity = mapper.Map<rms_instructions>(bean);
            entity.instructions_no = bean.instructions_no;
            entity.task_no = bean.task_no;
            entity.instructions_level = bean.instructions_level;
            entity.status = bean.status;
            entity.task_kind = bean.task_kind;
            entity.rms_no = bean.rms_no;
            entity.device_command_index = bean.device_command_index;
            entity.locked_cell = bean.locked_cell;
            entity.start_cell = bean.start_cell;
            entity.end_cell = bean.end_cell;
            entity.current_cell = bean.current_cell;
            entity.pallet_barcode = bean.pallet_barcode;
            entity.run_fast = (int)bean.run_fast;
            entity.CommandType= bean.CommandType;
            entity.Cache_end_cell = "-";
            entity.Cache_locked_cell = "-";
            entity.remark = "-";
            entity.current_cell = "-";
            entity.create_time = DateTime.Now;
            entity.IFPassDoor = "on";
            entity.DoorClosingSign = bean.DoorClosingSign;
            var id = await database.From<rms_instructions>().Add(entity);
            return id != null;
        }

        /// <summary>
        /// 删除四向车表中的任务  通过任务号删除   删除的任务状态要小于0
        /// </summary>
        public async Task<int> DeleteInstructionsTask(RMSTasks task)
        {
            return await database.From<rms_instructions>().Where(p => p.task_no == task.Task_no && p.status <= 0).Delete();
        }

        /// <summary>
        /// 删除小任务
        /// </summary>
        public async Task<int> DeleteInstructionsFinshTask(RMSTasks task)
        {
            return await database.From<rms_instructions>().Where(p => p.task_no == task.Task_no).Delete();
        }

        /// <summary>
        /// 四向车任务完成  删除对应任务号的所有小任务
        /// </summary>
        public async Task<int> CompleteInstructionsTask(RMSTasks task)
        {
            return await database.From<rms_instructions>().Where(p => p.task_no == task.Task_no).Delete();
        }

        /// <summary>
        /// 找出当前车号对应的所有任务
        /// </summary>
        public Task<List<Rms_instructions>> GetRms_instructionsAsc(int rmsNo) =>
            FindAsync(a => a.rms_no == rmsNo);

        /// <summary>
        /// 修改小任务的备注  提示信息
        /// </summary>
        public async Task<bool> UpdateAsyncInstructionRemark(Rms_instructions instr)
        {
            // 处理remark默认值（避免null）
            var newRemark = string.IsNullOrEmpty(instr.remark) ? "-" : instr.remark;

            var id = await UpdateAsync(r => r.task_no == instr.task_no && r.instructions_no == instr.instructions_no && (r.remark != null && r.remark != newRemark),
                new { remark = newRemark });
            return id > 0;
        }

        public async Task<bool> UpdateCurrentCell(int intNoSend, string currentCell)
        {
            if (string.IsNullOrEmpty(currentCell))
            {
                return false;
            }

            var id = await database.From<rms_instructions>()
                        .Where(d => d.instructions_no_send == intNoSend && d.current_cell != currentCell)
                        .Update(new
                        {
                            current_cell = currentCell
                        });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }

        }

        /// <summary>
        /// 修改对应任务状态 的任务 的任务状态
        /// </summary>
        public async Task<bool> UpdateAsyncInstructionStatus(int intStatus, long longTaskNo, int orgintStatus)
        {
            return await UpdateAsync(d => d.task_no == longTaskNo && d.status == orgintStatus && d.status != intStatus,
                new { status = intStatus }) > 0;
        }

        /// <summary>
        /// 修改四向车小任务状态
        /// </summary>
        /// <param name="intStatus"></param>
        /// <param name="longTaskNo"></param>
        /// <returns></returns>
        public async Task<bool> UpdateInstructionStatus(int intStatus, int longTaskNo)
        {
            //  //CommandState  更新对应的任务状态 1：Received（接收成功）  2：CheckOk（校验成功）3：Executing（执行中）4：Finish（成功完成）5：CheckFailed（校验失败）
            //int intStatusT = 90;
            //if (intStatus == 3)
            //{
            //    //执行中
            //    intStatusT = 3;
            //}
            //else if (intStatus == 4)
            //{

            //    //完成
            //    intStatusT = 999;

            //}
            //else if (intStatus > 5)
            //{
            //    //完成
            //    intStatusT = 5;
            //}
            //3执行中   999 完成  
            int intStatusT = intStatus switch
            {
                1 => 2,              //校验成功
                3 => 3,           // 执行中
                4 => 999,         // 完成
                6 => 6,         // 执行失败  设备报警
                _ => 90           // 默认值
            };
            var id = 0;
            //世仓不知道逻辑  状态是6的时候不能报完成
            if (intStatus == 4)
            {
                //直行加直行的不能完成   0状态不能更新 有66 && d.status != 66 
                id = await database.From<rms_instructions>()
                                .Where(d => d.instructions_no_send == longTaskNo && d.status != 0 && d.status != 6 && d.status != intStatusT && d.status != -1)
                                .Update(new
                                {
                                    status = intStatusT
                                });
                _logger.LogInformation(1, "订阅任务完成***** " + id.ToString() + "****任务号****" + longTaskNo.ToString() + "****状态****" + intStatusT);

            }
            else
            {
                //直行加直行的不能完成   0状态不能更新 有66 && d.status != 66
                id = await database.From<rms_instructions>()
                                .Where(d => d.instructions_no_send == longTaskNo && d.status != 0 && d.status != -1 && d.status >= 1 && d.status != intStatusT && d.status != 999)
                                .Update(new
                                {
                                    status = intStatusT
                                });
                _logger.LogInformation(1, "订阅任务非完成状态***** " + id.ToString() + "****任务号****" + longTaskNo.ToString() + "****状态****" + intStatusT);

            }

            // database.Save();
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }


        }

        /// <summary>
        /// Update KUn 3.0
        /// 直行+直行 修改任务终点
        /// </summary>
        /// <param name="instr"></param>
        /// <param name="intTaskNo"></param>
        /// <returns></returns>
        public async Task<bool> UpdateInstructionRunAndRun(Rms_instructions instr, int intTaskNo, int intTaskNo2, string current_cell)
        {
            #region  上一版本旧代码
            //string combinedLockedCells = string.Join(";",new[] { instr.locked_cell, instr.Cache_locked_cell } .Where(s => !string.IsNullOrEmpty(s)));
            //if (instr == null)
            //{
            //    return false;
            //}

            //if (!string.IsNullOrEmpty(instr.locked_cell) && !string.IsNullOrEmpty(instr.current_cell))
            //{
            //    int pos = instr.locked_cell.IndexOf(instr.current_cell);
            //    if (pos >= 0 && pos < instr.locked_cell.Length) 
            //    {
            //        instr.locked_cell = instr.locked_cell.Substring(pos);
            //    }
            //    //if (pos != -1)
            //    //    instr.locked_cell = instr.locked_cell.Substring(pos);
            //}


            //// 拆分两个字段的所有项，过滤空值并去重
            //var allCells = new[] { instr.locked_cell, instr.Cache_locked_cell }
            //    .Where(s => !string.IsNullOrEmpty(s)) // 过滤空值
            //    .SelectMany(s => s.Split(';')) // 拆分所有项为单个元素
            //    .Distinct() // 去重
            //    .Where(cell => !string.IsNullOrEmpty(cell)); // 过滤拆分后可能的空项

            //// 重新拼接为字符串
            //string combinedLockedCells = string.Join(";", allCells);


            //_logger.LogInformation(1, "Dingyue1instr.end_cell***"+ instr.end_cell+ "****instr.Cache_end_cell****"+ instr.Cache_end_cell+ "****combinedLockedCells****"+ combinedLockedCells+ "****instr.Cache_locked_cell****"+ instr.Cache_locked_cell);
            //var start_cell = instr.end_cell;
            //var end_cell = instr.Cache_end_cell;
            //var locked_cell = combinedLockedCells;
            //var Cache_locked_cell = instr.Cache_locked_cell;


            //// string combinedLockedCells = $"{instr.locked_cell};{instr.Cache_locked_cell}".TrimEnd(';');
            ////直行加直行的不能完成   0状态不能更新 有66 && d.status != 66   //   Cache_locked_cell = "",
            //var id = await database.From<rms_instructions>()
            //                .Where(d =>( d.instructions_no_send == intTaskNo|| d.instructions_no_send == intTaskNo2) && d.status >=1 )
            //                .Update(new
            //                {
            //                    device_command_index = 1,
            //                    start_cell = start_cell,
            //                    end_cell = end_cell,
            //                    locked_cell = locked_cell,
            //                    Cache_end_cell = "-",
            //                    Cache_locked_cell = locked_cell,
            //                    status = 0

            //                });
            //_logger.LogInformation(1, "Dingyue2instr.end_cell***" + instr.end_cell + "****instr.Cache_end_cell****" + instr.Cache_end_cell + "****combinedLockedCells****" + combinedLockedCells + "****instr.Cache_locked_cell****" + instr.Cache_locked_cell+"***修改成功***"+ id.ToString());
            //if (id > 0)
            //{
            //    return true;
            //}
            //else
            //{
            //    return false;
            //}

            #endregion


            if (instr == null)
            {
                return false;
            }
            var lockcell = string.Empty;
            if (!string.IsNullOrEmpty(instr.Cache_locked_cell) && !string.IsNullOrWhiteSpace(instr.end_cell))
            {
                string searchText = ";" + instr.end_cell + ";";
                int pos = instr.Cache_locked_cell.IndexOf(searchText);
                if (pos >= 0 && pos < instr.Cache_locked_cell.Length)
                {
                    lockcell = instr.Cache_locked_cell.Substring(pos);
                }

                //int pos1 = lockcell.IndexOf(current_cell);
                //if (pos1 >= 0 )
                //{
                //    lockcell = lockcell.Substring(pos);
                //}





            }
            _logger.LogInformation(1, "Dingyue2instr.end_cell_KKKKUUUUUNNNN222***" + lockcell);
            int intMoreThan20Rec = instr.MoreThan20Rec + 1;

            // 重新拼接为字符串
            string combinedLockedCells = string.Join(";", lockcell);

            _logger.LogInformation(1, "Dingyue2instr.end_cell_KKKKUUUUUNNNN333***" + combinedLockedCells);

            _logger.LogInformation(1, "Dingyue1instr.end_cell***" + instr.end_cell + "****instr.Cache_end_cell****" + instr.Cache_end_cell + "****combinedLockedCells****" + combinedLockedCells + "****instr.Cache_locked_cell****" + instr.Cache_locked_cell);
            var start_cell = instr.end_cell;
            var end_cell = instr.Cache_end_cell_Last;
            var locked_cell = combinedLockedCells;
            var Cache_locked_cell = instr.Cache_locked_cell;

            var id = await database.From<rms_instructions>()
                            .Where(d => (d.instructions_no_send == intTaskNo || d.instructions_no_send == intTaskNo2) && d.status >= 1)
                            .Update(new
                            {
                                device_command_index = 1,
                                start_cell = start_cell,
                                end_cell = end_cell,
                                locked_cell = locked_cell,
                                Cache_end_cell = "-",
                                status = 0,
                                MoreThan20Rec = intMoreThan20Rec,
                                lastEndCell = instr.end_cell

                            });
            _logger.LogInformation(1, "Dingyue2instr.end_cell***" + instr.end_cell + "****instr.Cache_end_cell****" + instr.Cache_end_cell + "****combinedLockedCells****" + combinedLockedCells + "****instr.Cache_locked_cell****" + instr.Cache_locked_cell + "***修改成功KKKKuuuuuu***" + id.ToString());
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }


        }

        /// <summary>
        /// 更新  起点  锁定点   remark
        /// </summary>
        public async Task<bool> UpdateInstructionStartCellandLockCellandRemark(Rms_instructions instr)
        {
            if (instr == null)
            {
                return false;
            }
            if (string.IsNullOrEmpty(instr.start_cell) || string.IsNullOrEmpty(instr.locked_cell) || string.IsNullOrEmpty(instr.remark))
            {
                return false;
            }
            return await UpdateAsync(d => d.task_no == instr.task_no && d.instructions_no == instr.instructions_no && d.start_cell != instr.start_cell && d.locked_cell != instr.locked_cell,
                new { start_cell = instr.start_cell, locked_cell = instr.locked_cell }) > 0;
        }

        public async Task<bool> UpdateInstructionDStartCellandLockCellandRemark(Rms_instructions instr)
        {
            if (instr == null)
            {
                return false;
            }
            if (string.IsNullOrEmpty(instr.start_cell) || string.IsNullOrEmpty(instr.locked_cell) || string.IsNullOrEmpty(instr.remark))
            {
                return false;
            }
            return await UpdateAsync(d => d.task_no == instr.task_no && d.instructions_no == instr.instructions_no && d.start_cell != instr.start_cell && d.locked_cell != instr.locked_cell,
                new { device_command_index = 1, start_cell = instr.start_cell, locked_cell = instr.locked_cell, IFPassDoor = instr.ifPassDoor, DoorClosingSign = instr.DoorClosingSign }) > 0;
        }

        public async Task<bool> UpdateDoorFlag(int number, string openDoorFast)
        {
            return await UpdateAsync(d => d.instructions_no == number,
                new { IFPassDoor = openDoorFast }) > 0;
        }

        /// <summary>
        /// 根据任务号修改设备状态
        /// </summary>
        public async Task<bool> UpdateRmsInstrRemak(Rms_instructions instr, string remark)
        {
            return await UpdateAsync(d => d.task_no == instr.task_no && d.instructions_no == instr.instructions_no && d.remark != remark,
                new { remark = remark?.ToString() ?? "-" }) > 0;
        }

        public async Task<bool> UpdateLastLocked(Rms_instructions instr, string strLastLocked)
        {
            return await UpdateAsync(d => d.task_no == instr.task_no && d.instructions_no == instr.instructions_no,
                new { LastLocked = strLastLocked }) > 0;
        }

        public async Task<bool> UpdateLockedcell(Rms_instructions instr, string strLastLocked)
        {
            return await UpdateAsync(d => d.task_no == instr.task_no && d.instructions_no == instr.instructions_no,
                new { locked_cell = strLastLocked }) > 0;
        }

        /// <summary>
        /// 修改remark 和 status
        /// </summary>
        public async Task<bool> UpdateRmsInstrRemakAndStatus(Rms_instructions instr, string remark, int intStatus)
        {
            return await UpdateAsync(d => d.task_no == instr.task_no && d.instructions_no == instr.instructions_no && d.status != intStatus,
                new { status = intStatus, remark = remark?.ToString() ?? "-", send_time = DateTime.Now }) > 0;
        }

        /// <summary>
        /// 修改备注 和 状态
        /// </summary>
        public async Task<bool> UpdateRmsInstrStatusAndremark(Rms_instructions instr, string remark, int intStatus)
        {
            return await UpdateAsync(d => d.task_no == instr.task_no && d.instructions_no == instr.instructions_no,
                new { end_cell = instr.Cache_end_cell, remark = remark?.ToString() ?? "-", status = intStatus }) > 0;
        }

        /// <summary>
        /// 修改小任务状态  小任务需要修改的状态
        /// 1.status
        /// 2.send_count
        /// 3.current_cell
        /// 4.remark
        /// 5.send_time
        /// </summary>
        public async Task<bool> updateRmsStatusSending(Rms_instructions rms_Instructions)
        {
            if (rms_Instructions == null)
            {
                return false;
            }
            return await UpdateAsync(d => d.task_no == rms_Instructions.task_no && d.instructions_no == rms_Instructions.instructions_no && d.status != rms_Instructions.status,
                new { status = rms_Instructions.status, send_count = rms_Instructions.send_count, current_cell = rms_Instructions.current_cell, remark = rms_Instructions.remark?.ToString() ?? "-", send_time = rms_Instructions.send_time }) > 0;
        }

        public async Task<bool> updateRmsSendTime(Rms_instructions rms_Instructions)
        {
            return await UpdateAsync(d => d.task_no == rms_Instructions.task_no && d.instructions_no == rms_Instructions.instructions_no,
                new { send_time = rms_Instructions.send_time }) > 0;
        }

        public async Task<bool> updateInslastTime(Rms_instructions rms_Instructions)
        {
            return await UpdateAsync(d => d.task_no == rms_Instructions.task_no && d.instructions_no == rms_Instructions.instructions_no,
                new { LastHandleTime = rms_Instructions.LastHandleTime }) > 0;
        }

        /// <summary>
        /// 每次发送的时候更新 新的小任务号
        /// </summary>
        public async Task<bool> updateRmsSendinstructions_no_send(Rms_instructions rms_Instructions, int instructions_no_send)
        {
            return await UpdateAsync(d => d.task_no == rms_Instructions.task_no && d.instructions_no == rms_Instructions.instructions_no,
                new { instructions_no_send = instructions_no_send }) > 0;
        }

        /// <summary>
        /// 直行 + 直行修改标识
        /// </summary>
        public async Task<bool> updateForwardRunAndRun(int nextinstructions_no, int curinstructions_no)
        {
            return await UpdateAsync(d => d.instructions_no == nextinstructions_no,
                new { ForwardRunAndRun = curinstructions_no }) > 0;
        }

        /// <summary>
        /// 修改
        /// </summary>
        public async Task<bool> UpdateRmsInstrRemakAndTaskLevel(Rms_instructions instr)
        {
            return await UpdateAsync(d => d.task_no == instr.task_no && d.instructions_no == instr.instructions_no,
                new { remark = instr.remark?.ToString() ?? "-", instructions_level = instr.instructions_level }) > 0;
        }

        /// <summary>
        /// 通过任务号修改任务优先级
        /// </summary>
        public async Task<bool> UpdateRmsInstrTaskLevel(Rms_instructions instr, int intTaskLevel)
        {
            return await UpdateAsync(d => d.task_no == instr.task_no && d.instructions_no == instr.instructions_no,
                new { instructions_level = intTaskLevel }) > 0;
        }

        /// <summary>
        /// 修改当前小任务的命令字
        /// </summary>
        public async Task<bool> UpdateRmsInstrDeviceCommand(int intInstructionNo, int intCommand)
        {
            return await UpdateAsync(d => d.instructions_no == intInstructionNo,
                new { device_command_index = intCommand }) > 0;
        }

        /// <summary>
        /// 修改直行加直行
        /// 修改 当前任务的end_cell 和 locked_cell 和 Cache_end_cell  和 Cache_locked_cell
        /// 1.instr.end_cell 终点
        /// 2.remainingString 后面锁的
        /// 3.subsetString 前16个锁
        /// 4. endPoint 终点
        /// </summary>
        public async Task<bool> UpdateRmsInstrForwardAndForward(Rms_instructions instr, string remainingString, string subsetString, string endPoint)
        {
            _logger.LogInformation(1, "发送1**** Cache_locked_cell" + remainingString + "****Cache_end_cell****" + instr.end_cell);
            int intMoreThan20 = instr.MoreThan20 + 1;
            var id = await UpdateAsync(d => d.instructions_no == instr.instructions_no,
                new { Cache_end_cell = instr.end_cell, Cache_locked_cell = instr.locked_cell, locked_cell = subsetString, end_cell = endPoint, update_time = DateTime.UtcNow, MoreThan20 = intMoreThan20, Cache_end_cell_Last = instr.end_cell });
            _logger.LogInformation(1, "发送2**** Cache_locked_cell" + remainingString + "****Cache_end_cell****" + instr.end_cell + "****instrNo****" + instr.instructions_no + "****endpoint***" + endPoint);
            return id > 0;
        }

        /// <summary>
        /// UpdateRmsInstrForwardAndForwardMore(Rms_instructions instr, string remainingString, string subsetString, string endPoint) 方法实现
        /// </summary>
        public async Task<bool> UpdateRmsInstrForwardAndForwardMore(Rms_instructions instr, string remainingString, string subsetString, string endPoint)
        {
            _logger.LogInformation(1, "发送11**** Cache_locked_cell" + remainingString + "****Cache_end_cell****" + instr.end_cell);

            int intMoreThan20 = instr.MoreThan20 + 1;
            var id = await UpdateAsync(d => d.instructions_no == instr.instructions_no,
                new { locked_cell = subsetString, end_cell = endPoint, update_time = DateTime.UtcNow, MoreThan20 = intMoreThan20 });
            _logger.LogInformation(1, "发送22**** Cache_locked_cell" + remainingString + "****Cache_end_cell****" + instr.end_cell + "****instrNo****" + instr.instructions_no + "****endpoint***" + endPoint);
            return id > 0;
        }

        /// <summary>
        /// 通过大任务号 删除对应的小任务
        /// </summary>
        public async Task<int> DeleteInstructionTask(long intTaskNo)
        {
            return await database.From<rms_instructions>().Where(p => p.task_no == intTaskNo).Delete();
        }

        /// <summary>
        /// 通过小任务号 删除对应的小任务
        /// </summary>
        public async Task<int> DeleteInstructionTaskByInstructionNo(int intInstructionNo)
        {
            return await database.From<rms_instructions>().Where(p => p.instructions_no == intInstructionNo).Delete();
        }

        /// <summary>
        /// 修改任务状态为999
        /// </summary>
        public async Task<bool> CompleteInstructionTask(int intTaskNo, int intInsNo, string remark, int intStatus)
        {
            return await UpdateAsync(d => d.task_no == intTaskNo && d.instructions_no == intInsNo,
                new { remark = string.IsNullOrEmpty(remark.ToString()) ? "-" : remark, status = intStatus }) > 0;
        }

        /// <summary>
        /// 通过TaskNo 查询出当前的 4 小T C
        /// </summary>
        /// <param name="intTaskNo"></param>
        /// <returns></returns>
        public async Task<IEnumerable<Rms_instructions>> SelectByTaskNo(long intTaskNo)
        {

            return mapper.Map<IEnumerable<Rms_instructions>>(await database.From<rms_instructions>().Where(a => a.task_no == intTaskNo).Select());

        }

        public async Task<IEnumerable<Rms_instructions>> SelectByinstructions_no(int RouteHaveGood) =>
            await FindAsync(a => a.instructions_no == RouteHaveGood);

        /// <summary>
        /// 通过发送任务号找到对应小任务
        /// Update KUn 2.0
        /// </summary>
        /// <param name="intInstructions_no_send"></param>
        /// <returns></returns>
        public async Task<List<Rms_instructions>> SelectByinstructions_no_send(int intInstructions_no_send)
        {
            //return mapper.Map<IEnumerable<Rms_instructions>>(await database.From<rms_instructions>().Where(a => a.instructions_no_send == intInstructions_no_send && a.status <=6 && a.status !=-1).Select()).ToList();
            return mapper.Map<List<Rms_instructions>>(await database.From<rms_instructions>().Where(a => a.instructions_no_send == intInstructions_no_send && a.status <= 6 && a.status != -1).Select());
        }

        /// <summary>
        /// 返回送货到站台在途的任务
        /// </summary>
        public async Task<IEnumerable<Rms_instructions>> SelectByInstructionsLevel(int intInstructions_no) =>
            await FindAsync(a => a.instructions_level == intInstructions_no);

        /// <summary>
        /// 当前车号的任务已经发送过了 发送过了就不能在发
        /// 不能是充电任务
        /// </summary>
        public Task<List<Rms_instructions>> HasBeenSend(int intRmsNo) =>
            FindAsync(a => a.status > 0 && a.status != 999 && a.status != 900 && a.rms_no == intRmsNo && a.CommandType < 90);
        /// <summary>
        /// 判断当前任务状态是1的 已发送状态 没特么继续走的  就重发这个任务
        /// </summary>
        public Task<List<Rms_instructions>> InstructionsTaskStatus(int instructions_no) =>
            FindAsync(a => a.status > 0 && a.status == 1 && a.instructions_no == instructions_no);

        /// <summary>
        /// 取出当前小任务的所有信息
        /// </summary>
        public Task<List<Rms_instructions>> InstructionsAllInfo(int instructions_no) =>
            FindAsync(a => a.instructions_no == instructions_no);
    }
}
