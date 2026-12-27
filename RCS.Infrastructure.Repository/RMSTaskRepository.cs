using AutoMapper;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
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
    public class RMSTaskRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库
    ) : Domain.Device.Repositories.IRMSTaskRepository
    {
        /// <summary>按分号拆成不重复的编码</summary>
        private static List<string> Codes(string text) => text.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();

        private async Task<List<RMSTasks>> FindAsync(Expression<Func<rms_tasks, bool?>> where) =>
            mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(where).Select());

        /// <summary>改符合条件的行，返回改了几行</summary>
        private Task<int> UpdateAsync(Expression<Func<rms_tasks, bool?>> where, object values) => database.From<rms_tasks>().Where(where).Update(values);

        private static readonly HashSet<string> EmptyStringHashSet = new HashSet<string>();

        public async Task<IEnumerable<RMSTasks>> GetDevices()
        {
            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Select());
        }

        /// <summary>
        /// 获取当前车有没有避让任务
        /// </summary>
        public async Task<IEnumerable<RMSTasks>> GetAvoidtask(RMSTasks rMSTasks) =>
            await FindAsync(a => ((a.pallet_barcode == rMSTasks.Rms_no.ToString() && a.Relative_task_no == -1) || (a.task_kind >= 90 && a.Rms_no == rMSTasks.Rms_no)) && a.Task_no != rMSTasks.Task_no);

        /// <summary>
        /// 取出避让任务的原任务
        /// </summary>
        public async Task<List<RMSTasks>> GetAvoidtaskOrigin(RMSTasks rmsTasks)
        {
            if (rmsTasks == null || string.IsNullOrEmpty(rmsTasks.origin_pallet_barcode))
            {
                return new List<RMSTasks>();
            }

            return await FindAsync(a => a.pallet_barcode == rmsTasks.origin_pallet_barcode);
        }

        /// <summary>
        /// 取出当前货位组对应的起点终点的所有任务
        /// </summary>
        public async Task<List<RMSTasks>> GetAllTaskSameGroup(string strSameGroup)
        {
            var cellCodeSet = string.IsNullOrWhiteSpace(strSameGroup) ? EmptyStringHashSet : new HashSet<string>(strSameGroup.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));

            return await FindAsync(a => cellCodeSet.Contains(a.Start_cell) || cellCodeSet.Contains(a.End_Cell));
        }

        /**
         * update KUn 2.0
         * 取出当前货位组对应的起点终点的所有任务 除去自己
         * 
         */
        public async Task<List<RMSTasks>> GetAllTaskSameGroupExceptSelf(string strSameGroup, RMSTasks task)
        {
            var cellCodeSet = string.IsNullOrWhiteSpace(strSameGroup) ? EmptyStringHashSet : new HashSet<string>(strSameGroup.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a =>( cellCodeSet.Contains(a.Start_cell) || cellCodeSet.Contains(a.End_Cell))&& a.Task_no != task.Task_no).Select());

        }

        /// <summary>
        /// 取出当前string 类型中对应的起点终点对应的所有任务
        /// </summary>
        public async Task<List<RMSTasks>> GetAllTaskOtherCellHaveTask(string groupOtherCellsCode)
        {
            var cellCodes = Codes(groupOtherCellsCode);
            return await FindAsync(a => cellCodes.Contains(a.Start_cell) || cellCodes.Contains(a.End_Cell));
        }

        /// <summary>
        /// 找出未分车的任务
        /// </summary>
        public async Task<IEnumerable<RMSTasks>> GetAllNotBusyTasK() =>
            await FindAsync(a => a.Rms_Id == 0);

        /// <summary>
        /// 取出当前层所有任务
        /// </summary>
        public async Task<IEnumerable<RMSTasks>> GetAllOutTasK(int intlayer) =>
            await FindAsync(a => a.Start_Z == intlayer);

        public async Task<IEnumerable<RMSTasks>> GetAllOutTasKWaitCar(int intlayer) =>
            await FindAsync(a => a.Start_Z == intlayer && a.Rms_Id == 0 && a.Rms_no == 0);
        public async Task<IEnumerable<RMSTasks>> GetAllJustOutTasK(int intlayer) =>
            await FindAsync(a => a.Start_Z == intlayer && a.task_kind != 1);

        public async Task<IEnumerable<RMSTasks>> GetAllIntTasK(int intlayer) =>
            await FindAsync(a => a.Start_Z == intlayer && a.task_kind == 1);

        /// <summary>
        /// 正在往当前充电位走的任务
        /// </summary>
        public async Task<List<RMSTasks>> SelectAllChargingTask(string charingStation)
        {
            var cellCodes = Codes(charingStation);
            return await FindAsync(a => cellCodes.Contains(a.End_Cell) || cellCodes.Contains(a.Start_cell));
        }

        /// <summary>
        /// 当前层被选中的车
        /// </summary>
        public async Task<IEnumerable<RMSTasks>> GetAllBusyTasK(int intLayer) =>
            await FindAsync(a => a.Rms_Id != 0 && a.Start_Z == intLayer);

        public async Task<IEnumerable<RMSTasks>> GetOriPalletTask(int intLayer) =>
            await FindAsync(a => a.Rms_Id != 0 && a.Start_Z == intLayer);

        public Task<List<RMSTasks>> GetTaskExceptSelf(int intRmsid, long taskNo) =>
            FindAsync(a => a.Rms_Id == intRmsid && a.Task_no != taskNo && (a.status == 3 || a.status == 4));

        /// <summary>
        /// 取出类型小于5的所有任务
        /// </summary>
        public Task<List<RMSTasks>> GetAllBusyTasKLittleThan5(int intLayer) =>
            FindAsync(a => a.task_kind <= 5 && a.Start_Z == intLayer);

        /// <summary>
        /// 有没有任务终点是到这的任务
        /// </summary>
        public async Task<IEnumerable<RMSTasks>> SelectEndCellTasK(string cell) =>
            await FindAsync(a => a.End_Cell == cell);

        public Task<List<RMSTasks>> SelectAnotherAvoid(string oriPallbarcode) =>
            FindAsync(a => a.origin_pallet_barcode == oriPallbarcode);

        public Task<List<RMSTasks>> SelecTaskByPalletBarcode(string Pallbarcode) =>
            FindAsync(a => a.pallet_barcode == Pallbarcode);

        /// <summary>
        /// 取出 RMS_Task 所有任务
        /// </summary>
        public async Task<List<RMSTasks>> GetDevicesList()
        {
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Select());
        }

        /// <summary>
        /// 任务状态
        /// 0- 任务初始化
        /// 2 - 小车取货
        /// 4 - 小车放货
        /// 5-已经生成放货指令
        /// 999 - 任务完成
        /// 取出下列任务
        ///  1- 小车导航去起点
        ///  3 - 小车导航去终点
        ///  600 - 未送货的任务 取消该车辆 重新进行分车
        ///  900 - 任务取消
        /// </summary>
        public Task<List<RMSTasks>> GetTaskList() =>
            FindAsync(a => a.status != 999 && a.status != 0 && a.status != 2 && a.status != 4);

        public Task<List<RMSTasks>> GetDevicesCompleteList() =>
            FindAsync(a => a.status == 999);

        /// <summary>
        /// 取出任务状态是0的所有任务
        /// </summary>
        public Task<List<RMSTasks>> GetDevicesSelectRMSList() =>
            FindAsync(a => a.status == 0);

        public Task<List<RMSTasks>> GetUpAndDownRMSList() =>
            FindAsync(a => a.status == 2 || a.status == 4);

        /// <summary>
        /// 取出所有有避让任务的四向车
        /// </summary>
        public async Task<List<RMSTasks>> GetAllVehicalHas100(string thisLianRms)
        {
            var Rmsno = Codes(thisLianRms);

            return await FindAsync(a => Rmsno.Contains(a.Rms_no.ToString()) && a.pallet_barcode == a.Rms_no.ToString());
        }

        /*
         * 获取当前车号任务得集合
         * Update KUn   2.0
         */
        public async Task<List<RMSTasks>> GetCurrentVehicleTask(int intVehicleNo)
        {

            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a=>a.Rms_Id == intVehicleNo || a.Rms_no == intVehicleNo).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Rms_Id == intVehicleNo || a.Rms_no == intVehicleNo).Select());

        }
        /// <summary>
        /// 取出当前任务   没分车的当前任务
        /// 取出当前没分车的任务
        /// </summary>
        public Task<List<RMSTasks>> GetSpecialTaslList(long TaskNo) =>
            FindAsync(a => a.Task_no == TaskNo && (a.Rms_no == 0 || a.Rms_no == 1000) && a.Rms_Id == 0);

        /// <summary>
        /// 通过车号找出当前已经分车的任务
        /// 通过车号选出已经分车的任务
        /// </summary>
        public async Task<List<RMSTasks>> GetRmsTask(Rms_vehicles rms)
        {
            return await FindAsync(a => a.Rms_no == rms.rms_id);
        }

        /// <summary>
        /// 取出当前车号对应的任务
        /// </summary>
        public async Task<int> GeVehicleNumberTask(Rms_vehicles rms)
        {
            return (await database.From<rms_tasks>().Where(a => a.Rms_no == rms.rms_id).Single(a => new { Count =Function.Count(a.Task_no)})).Count;
        }

        /// <summary>
        /// 根据当前任务号 查出没分车的任务信息  2.0
        /// </summary>
        /// <param name="longTaskNo">任务号（WCS的任务号）</param>
        public Task<List<RMSTasks>> CheckVehical(long longTaskNo) =>
            FindAsync(a => a.Task_no == longTaskNo && (a.Rms_no == 0 || a.Rms_no == 1000));

        /// <summary>
        /// 修改大任务发送时间
        /// </summary>
        /// <param name="longTaskNo"></param>
        /// <returns></returns>
        public async Task RmsTaskRunInstruction(long longTaskNo)
        {
            await database.From<rms_tasks>()
                .Where(t => t.Task_no == longTaskNo)
                .Update(new
                {
                    start_time = DateTime.Now
                });
        }

        /// <summary>
        /// 通过大任务号取出当前任务
        /// </summary>
        public async Task<RMSTasks> GetRmsTaskByTaskNo(long intTaskNo)
        {
            return mapper.Map<RMSTasks>(await database.From<rms_tasks>().Where(a => a.Task_no == intTaskNo).Single());
        }

        /// <summary>
        /// 修改任务状态和任务错误 执行逻辑
        /// </summary>
        public async Task<bool> updateRmsStatus(RMSTasks taskId, int intUpdateNumberF, int intUpdateNumber2)
        {
            return await UpdateAsync(s => s.Task_id == taskId.Task_id,
                new { status = intUpdateNumberF, Error_SplitStatus = intUpdateNumber2 }) != 0;
        }

        public async Task<bool> updateRmsStatusAndStartTesting(RMSTasks taskId, string strStart, int status)
        {
            return await UpdateAsync(s => s.Task_id == taskId.Task_id,
                new { Start_cell = strStart, status = status }) != 0;
        }

        public async Task<bool> updateRmsStartTesting(RMSTasks taskId, string strStart)
        {
            return await UpdateAsync(s => s.Task_id == taskId.Task_id,
                new { Start_cell = strStart}) != 0;
        }

        /// <summary>
        /// 通过TaskID修改任务状态
        /// </summary>
        public async Task<bool> updateRmsStatus(RMSTasks taskId)
        {
            return await UpdateAsync(s => s.Task_id == taskId.Task_id && s.status != taskId.status,
                new { status = taskId.status }) != 0;
        }

        public async Task<bool> updateRmsStatusBayHand(long taskId, int status, string remark = null)
        {
            var row = database.From<rms_tasks>().Where(s => s.Task_no == taskId);
            var num = remark == null
                ? await row.Update(new { status })
                : await row.Update(new { status, remark });
            return num != 0;
        }

        /// <summary>
        /// 删除任务
        /// 当前车号的避让任务 状态修改为900
        /// </summary>
        public async Task<bool> updateRmsStatusByRmsNoAndBarcode(int intStatus, int intRmsNo)
        {
            return await UpdateAsync(s => s.pallet_barcode == s.Rms_no.ToString() && s.Rms_no == intRmsNo,
                new { status = intStatus }) != 0;
        }

        /// <summary>
        /// 更新大任务的起始时间
        /// </summary>
        public async Task<bool> updateRmsStartTime(int TaskNo, DateTime start_time)
        {
            return await UpdateAsync(s => s.Task_no == TaskNo,
                new { start_time = start_time }) != 0;
        }

        /// <summary>
        /// 保存方法加了  修改任务提示备注
        /// </summary>
        public async Task<bool> UpdateAsyncRemark(RMSTasks task)
        {
            if (task == null)
            {
                return false;
            }
            var remarkValue = task.remark?.ToString() ?? "-";
            return await UpdateAsync(d => d.Task_no == task.Task_no && d.remark != task.remark,
                new { remark = remarkValue }) > 0;
        }

        /// <summary>
        /// 根据版本号更新rms_tasks 的 remark
        /// </summary>
        public async Task<bool> UpdateRmstaskRemark(RMSTasks task, string Origuid, string newGuid,string remark)
        {
            if (task == null)
            {
                return false;
            }
            var remarkValue = string.IsNullOrWhiteSpace(remark) ? "-" : remark.ToString();
            return await UpdateAsync(d => d.Task_no == task.Task_no && d.remark != remarkValue && d.remarkGuid == Origuid,
                new { remark = remarkValue, remarkGuid = newGuid }) > 0;
        }

        /*
         *  RmsTask中的remark的Guid
         *  Update Kun 2.0
         */
        public async Task<string> GetGuid(RMSTasks task)
        {
            if (task == null)
            {
                return string.Empty;
            }
            //var remarkGuid = (await database.From<rms_tasks>().Where(a => a.Task_no == task.Task_no).Select(a => new { a.remarkGuid })).Select(a => { string GuidNew = a.GuidNew; return GuidNew; });
            var remarkGuid = (await database.From<rms_tasks>().Where(a => a.Task_no == task.Task_no).Select(i => new
            {
                xxx = i.remarkGuid
            }));
            //var back = remarkGuid?.FirstOrDefault() ?? string.Empty;
            var back ="-";
            foreach (var item in remarkGuid)
            {
                back = item.xxx;
            }
            
            return back;
        }

        /// <summary>
        /// 更新避让次数
        /// </summary>
        public async Task<bool> UpdateBrBackCount(RMSTasks task)
        {
            return await UpdateAsync(d => d.Task_no == task.Task_no,
                new { br_back = task.br_back }) > 0;
        }

        /// <summary>
        /// 修改异常任务标识  和 状态  提示当前任务异常
        /// </summary>
        public async Task<bool> UpdateRemarkAndErrorSplit(RMSTasks task)
        {
            return await UpdateAsync(d => d.Task_no == task.Task_no,
                new { remark = task.remark?.ToString() ?? "-", status = task.status, Error_SplitStatus = task.Error_SplitStatus }) > 0;
        }

        public async Task<bool> UpdateRemarkAndErrorSplitOnly(RMSTasks task)
        {
            return await UpdateAsync(d => d.Task_no == task.Task_no,
                new { remark = task.remark?.ToString() ?? string.Empty, Error_SplitStatus = task.Error_SplitStatus }) > 0;
        }

        /// <summary>
        /// 修改任务的优先级
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<bool> UpdateAsyncTaskLevel(RMSTasks task)
        {
            var id = await database.From<rms_tasks>()
                       .Where(d => d.Task_no == task.Task_no)
                       .Update(new
                       {
                           task_level = task.task_level,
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
        /// 修改错误标识
        /// </summary>
        public async Task<bool> UpdatErrorSplitStatus(RMSTasks task)
        {
            return await UpdateAsync(d => d.Task_no == task.Task_no,
                new { Error_SplitStatus = task.Error_SplitStatus }) > 0;
        }

        public async Task<bool> UpdateAsyncTaskLevelAndReamrk(RMSTasks task)
        {
            return await UpdateAsync(d => d.Task_no == task.Task_no,
                new { task_level = task.task_level, remark = task.remark }) > 0;
        }

        /// <summary>
        /// 修改错误信息 和 备注
        /// </summary>
        public async Task<bool> UpdateErrorAndReamrk(RMSTasks task)
        {
            return await UpdateAsync(d => d.Task_no == task.Task_no,
                new { Error_SplitStatus = task.Error_SplitStatus, remark = task.remark }) > 0;
        }

        /// <summary>
        /// 统一更新提示信息和错误编码
        /// </summary>
        public async Task<bool> UpdateRmstaskRemarkAndError(RMSTasks task, string oriGuid, string newGuid,string remark)
        {
            return await UpdateAsync(d => d.Task_no == task.Task_no && d.remark != remark && d.remarkGuid == oriGuid,
                new { Error_SplitStatus = task.Error_SplitStatus, remark = remark, remarkGuid = newGuid }) > 0;
        }

        /// <summary>
        /// 选车完成 更新 状态 1  车号  备注
        /// 字段类型匹配对过了
        /// </summary>
        public async Task<bool> AlreadSelectRmsUpdate(RMSTasks rMSTasks)
        {
            return await UpdateAsync(d => d.Task_no == rMSTasks.Task_no,
                new { status = rMSTasks.status, Rms_Id = rMSTasks.Rms_Id, Rms_no = rMSTasks.Rms_no, remark = rMSTasks.remark, update_time = rMSTasks.update_time }) > 0;
        }

        /// <summary>
        /// 更新当前位置和状态 还有备注
        /// </summary>
        public async Task<bool> RmsUpdateCurrentL(RMSTasks rMSTasks)
        {
            return await UpdateAsync(d => d.Task_no == rMSTasks.Task_no,
                new { status = rMSTasks.status, Current_Cell = rMSTasks.Current_Cell, remark = rMSTasks.remark, update_time = rMSTasks.update_time }) > 0;
        }

        public async Task<bool> UpdateAsyncTaskFlag(RMSTasks task, int flag)
        {
            return await UpdateAsync(d => d.Task_no == task.Task_no,
                new { wms_flag = flag }) > 0;
        }

        /// <summary>
        /// 更新避让次数
        /// </summary>
        public async Task<bool> UpdateAsyncBrBack(long taskNo, int intBrCount)
        {
            return await UpdateAsync(d => d.Task_no == taskNo,
                new { br_back = intBrCount }) > 0;
        }

        /// <summary>
        /// 变更车辆更新当前任务的选车信息
        /// </summary>
        public async Task<bool> UpdateAsyncRMSIDandNo(RMSTasks task)
        {
            return await UpdateAsync(d => d.Task_no == task.Task_no,
                new { remark = task.remark, Rms_no = task.Rms_no, Rms_Id = task.Rms_Id }) > 0;
        }

        /// <summary>
        /// 修改车步骤
        /// </summary>
        public async Task<bool> UpdateRmstaskStep(long taskNo, int intStatus, int intVehicle)
        {
            string strRemark = "人工强制修改步骤,操作日志记录账号";
            var id = 0;
            if (intVehicle!=0)
            {
                id = await UpdateAsync(d => d.Task_no == taskNo,
                    new { remark = strRemark, status = intStatus });
            }
            else
            {
                 id = await UpdateAsync(d => d.Task_no == taskNo,
                     new { remark = strRemark, Rms_no = intVehicle, Rms_Id = intVehicle, status = intStatus });
            }
            return id > 0;
        }

        public async Task<int> DeleteRmsTask(RMSTasks task)
        {
            // 按主键删，只锁自己那一行；按任务号删，表小时会整表扫一遍，等别的单的锁
            var ids = (await database.From<rms_tasks>().Where(p => p.Task_no == task.Task_no).Select(p => new { p.Task_id })).Select(p => (long)p.Task_id).ToList();
            return ids.Count == 0 ? 0 : await database.From<rms_tasks>().Where(p => ids.Contains(p.Task_id)).Delete();
        }

        public async Task<int> DeleteRmsTaskByTaskNo(long taskNo)
        {
            return await database.From<rms_tasks>().Where(p => p.Task_no == taskNo).Delete();
        }

        /// <summary>
        /// 返回有没有当前终点的所有任务
        /// </summary>
        public async Task<IEnumerable<RMSTasks>> GetRMSTasks(string EndCell) =>
            await FindAsync(a => a.End_Cell == EndCell);
        /// <summary>
        /// 判断有没有当前起点的Rms的入库任务 并且  没有选车的
        /// </summary>
        public async Task<RMSTasks> GetRMSTasksStart(string startCell)
        {
            return (await FindAsync(a => a.Start_cell == startCell && (a.Rms_no == 0 || a.Rms_no == 1000) && a.Rms_Id == 0 && a.status == 0)).FirstOrDefault();
        }

        /// <summary>
        /// 查出起点是当前起点没分车的任务
        /// </summary>
        public async Task<IEnumerable<RMSTasks>> GetRMSTasksStartCount(string startCell) =>
            await FindAsync(a => a.Start_cell == startCell && (a.Rms_no == 0 || a.Rms_no == 1000) && a.Rms_Id == 0 && a.status == 0);

        /// <summary>
        /// 判断四向车是否有避让任务
        /// </summary>
        public async Task<IEnumerable<RMSTasks>> GetRMSTaskAlreadyHaveAviod(string rmsNo) =>
            await FindAsync(a => a.pallet_barcode == rmsNo);
        /// <summary>
        /// 通过大任务号查询出当前的大任务
        /// </summary>
        /// <param name="rmsTaskNo"></param>
        /// <returns></returns>

        public async Task<IEnumerable<RMSTasks>> GetRMSTaskNoAlreadyExist(long rmsTaskNo)
        {

            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Task_no == rmsTaskNo).Select());
        }

        /// <summary>
        /// Update KUn 3.0
        /// 需要测试？？？？？
        /// 通过大任务号 查询对应的任务
        /// </summary>
        /// <param name="rmsTaskNo"></param>
        /// <returns></returns>
        public async Task<RMSTasks> GetRMSTaskNo(long rmsTaskNo)
        {

            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Task_no == rmsTaskNo).Select()).FirstOrDefault();
            return mapper.Map<RMSTasks>(await database.From<rms_tasks>().Where(a => a.Task_no == rmsTaskNo).Single());
        }

        /// <summary>
        /// 创建新的RMS指令 Kevinn
        /// remarkGuid
        /// </summary>
        public async Task<bool> RMSInsertNewTask(RMSTasks rMSTasks)
        {
            try
            {
                var entity = mapper.Map<rms_tasks>(rMSTasks);
                entity.Task_no = rMSTasks.Task_no;
                entity.Relative_task_no = rMSTasks.Relative_task_no;
                entity.Start_Device = rMSTasks.Start_Device;
                entity.End_Device = rMSTasks.End_Device;
                entity.Start_cell = rMSTasks.Start_cell;
                entity.End_Cell = rMSTasks.End_Cell;
                entity.Current_Cell = rMSTasks.Current_Cell;
                entity.Rms_Id = rMSTasks.Rms_Id;
                entity.Rms_no = rMSTasks.Rms_no;
                entity.pallet_barcode = rMSTasks.pallet_barcode;
                entity.status = rMSTasks.status;
                entity.origin_pallet_barcode = rMSTasks.origin_pallet_barcode;
                entity.deal_flag = rMSTasks.deal_flag.ToString();
                entity.task_level = rMSTasks.task_level;
                entity.remark = rMSTasks.remark;
                entity.task_kind = rMSTasks.task_kind;
                entity.br_back = (int)rMSTasks.br_back;
                entity.create_time = rMSTasks.create_time;
                entity.Start_Z = rMSTasks.Start_Z;
                entity.End_Z = rMSTasks.End_Z;
                entity.Error_SplitStatus = rMSTasks.Error_SplitStatus;
                entity.remarkGuid = "-";

                var id = await database.From<rms_tasks>().Add(entity);
                return id != null;
            }
            catch (Exception ex)
            {
                throw;
            }
        }
        /// <summary>
        /// 从T_DEVICE_TASK 表中插入大任务
        /// </summary>
        /// <param name="rMSTasks"></param>
        /// <returns></returns>
        public async Task<bool> RMSInsertDeviceTask(RMSTasks rMSTasks)
        {
            var entity = mapper.Map<rms_tasks>(rMSTasks);
            entity.Task_no = rMSTasks.Task_no;
            entity.Relative_task_no = rMSTasks.Relative_task_no;
            entity.Start_Device = rMSTasks.Start_Device;
            entity.End_Device = rMSTasks.End_Device;
            entity.Start_cell = rMSTasks.Start_cell;
            entity.End_Cell = rMSTasks.End_Cell;
            entity.Current_Cell = rMSTasks.Current_Cell;
            entity.Rms_Id = rMSTasks.Rms_Id;
            entity.Rms_no = rMSTasks.Rms_no;
            entity.pallet_barcode = rMSTasks.pallet_barcode;
            entity.status = rMSTasks.status;
            entity.task_level = rMSTasks.task_level;
            entity.task_kind = rMSTasks.task_kind;
            entity.br_back = (int)rMSTasks.br_back;
            entity.create_time = (DateTime)rMSTasks.create_time;
            entity.Start_Z = rMSTasks.Start_Z;
            entity.End_Z = rMSTasks.End_Z;
            entity.Error_SplitStatus = rMSTasks.Error_SplitStatus;
            entity.remark = "-";
            entity.remarkGuid = "-";
            var id = await database.From<rms_tasks>().Add(entity);
            //database.Save();
            if (id != null)
            {
                return true;
            }
            else
            {
                return false;
            }


        }

        /// <summary>
        /// 通过车号找出当前已经分车的任务
        /// </summary>
        public async Task<List<RMSTasks>> GetRmsTaskFromNo(int intRmsNo)
        {
            return await FindAsync(a => a.Rms_no == intRmsNo);
        }

        /// <summary>
        /// 找出当前车的避让任务
        /// </summary>
        public Task<List<RMSTasks>> GetRmsAvoidTaskByVheNO(int intRmsNo) =>
            FindAsync(a => a.Rms_no == intRmsNo && a.task_kind == 100);

        /// <summary>
        /// 通过当前层获取当前层的所有出库任务
        /// </summary>
        public Task<List<RMSTasks>> SelectTaskCountByLayer(int intLayer) =>
            FindAsync(a => a.End_Z == intLayer && a.task_kind == 2);

        /// <summary>
        /// 通过层获取当前层 和 任务类型
        /// 取出对应到四向车的任务的集合
        /// </summary>
        public Task<List<RMSTasks>> AllInboundTaskThroughLayers(int intLayer, int intTaskKind) =>
            FindAsync(a => a.End_Z == intLayer && a.task_kind == intTaskKind);

        /// <summary>
        /// 当前层已经选车的任务
        /// 根据对应的任务类型  和  当前层
        /// </summary>
        public Task<List<RMSTasks>> AllSelectCarTaskThroughLayers(int intLayer, int intTaskKind) =>
            FindAsync(a => a.End_Z == intLayer && a.task_kind == intTaskKind && (a.Rms_Id != 0 || a.Rms_no != 0));

        /*
         * Update KUn 2.0
         * 到达当前终点的任务步骤执行大于等于3的数量
         */
        public async Task<int> taskEndpointsArrHere(params string[] endCell)
        {
            string joinedStr = string.Join(";", endCell);
            var taskCount = await database.From<rms_tasks>().Where(a => a.End_Cell.Contains(joinedStr) && a.status >= 3).Single(i => new
            {
                count = Function.Count(i.Task_no)
            });
            return taskCount.count??0;
        }

        /*
        * Update KUn 2.0
        * 到达当前终点的任务步骤执行小于3的数量
        */
        public async Task<int> taskEndpointsArrHereUnderThree(params string[] endCell)
        {
            string joinedStr = string.Join(";", endCell);
            var taskCount = await database.From<rms_tasks>().Where(a => a.End_Cell.Contains(joinedStr) && a.status <= 3).Single(i => new
            {
                count = Function.Count(i.Task_no)
            });
            return taskCount.count ?? 0;
        }
    }
}
