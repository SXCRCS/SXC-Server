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
    public class RmsvehiclesRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库
    ) : Domain.Device.Repositories.IRmsvehiclesRepository
    {
        private async Task<List<Rms_vehicles>> FindAsync(Expression<Func<rms_vehicles, bool?>> where) =>
            mapper.Map<List<Rms_vehicles>>(await database.From<rms_vehicles>().Where(where).Select());

        /// <summary>改符合条件的行，返回改了几行</summary>
        private Task<int> UpdateAsync(Expression<Func<rms_vehicles, bool?>> where, object values) => database.From<rms_vehicles>().Where(where).Update(values);

        /// <summary>
        /// 查询车表中所有车的信息 2.0
        /// 全表查询  设计思路只在选车时候用
        /// 优化过了
        /// </summary>
        public async Task<IEnumerable<Rms_vehicles>> GetRMS()
        {
            return mapper.Map<IEnumerable<Rms_vehicles>>(await database.From<rms_vehicles>().Select());
        }

        /*
      * KUnWcs
      * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetDevicesList 方法
      * 取出所有车的集合
      * Update KUn 2.0  取出车表中所有车的信息
      */
        public async Task<List<Rms_vehicles>> GetRMSVehicleList()
        {
            //return mapper.Map<IEnumerable<Rms_vehicles>>(await database.From<rms_vehicles>().Select()).ToList();
            return mapper.Map<List<Rms_vehicles>>(await database.From<rms_vehicles>().Select());
        }

        /*
         * 取出当前车号的所有信息 2.0
         * Update KUn 2.0
         * 
         */
        public async Task<Rms_vehicles> GetRmsVehicle(int rmsNo)
        {
            //return mapper.Map<IEnumerable<Rms_vehicles>>(await database.From<rms_vehicles>().Where(a => a.rms_id == rmsNo).Select()).FirstOrDefault();
            return mapper.Map<Rms_vehicles>(await database.From<rms_vehicles>().Where(a => a.rms_id == rmsNo).Single());
        }

        /// <summary>
        /// 取出当前位置有没有车
        /// </summary>
        public async Task<IEnumerable<Rms_vehicles>> GetCurrentCellRmsVehicle(string currentCell)
        {
            var rmsVehicle = await database.From<rms_vehicles>().Where(p => p.current_cell == currentCell).Select();
            return mapper.Map<IEnumerable<Rms_vehicles>>(rmsVehicle);
        }

        /// <summary>
        /// 查出当前层中不是当前任务车的所有车的位置 rms_status  1 是待机  2 是运行  30以上是报警
        /// </summary>
        public async Task<List<string>> GetCurrentCellRmsVehicleExcptSelf(int currentLayer, int intVhicleNo)
        {
            var rmsVehicle = mapper.Map<IEnumerable<Rms_vehicles>>(await database.From<rms_vehicles>().Where(p => p.current_layer == currentLayer && p.rms_id != intVhicleNo && p.rms_status == 1).Select(p => new { current_cell = p.current_cell }));
            return rmsVehicle.Select(p => p.current_cell.ToString()).ToList() ?? new List<string>();
        }

        /// <summary>
        /// 获取出当前层所有的车
        /// </summary>
        public Task<List<Rms_vehicles>> GetCurrentLayerRmsVehicle(int Layer) =>
            FindAsync(p => p.current_layer == Layer);

        /// <summary>
        /// kevin   判断当前锁定货位有没有车
        /// </summary>
        public async Task<List<Rms_vehicles>> GetwaitOtherRmsNo(string willLockCell, int DeviceNo)
        {
            if (string.IsNullOrEmpty(willLockCell))
            {
                return new List<Rms_vehicles>();
            }

            var cellCodes = willLockCell.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();

            if (!cellCodes.Any())
            {
                return new List<Rms_vehicles>();
            }

            return await FindAsync(a => a.rms_id != DeviceNo  && cellCodes.Contains(a.current_cell));
        }

        /// <summary>
        /// 所有正在充电的车
        /// </summary>
        public Task<List<Rms_vehicles>> GetAllbatteing() =>
            FindAsync(a=>a.batteing == 1);

        /// <summary>
        /// 当前层所有禁用的车
        /// </summary>
        public async Task<int> GetAllForBiddenCar(int intLayer)
        {
           var entity = await database.From<rms_vehicles>().Where(a => a.connected == 0 && a.current_layer == intLayer).Single(a => new
           {
               count = Function.Count(a.rms_id)
           });
            return entity.count;
        }

        /// <summary>
        /// 修改车表中当前车表的信息
        /// </summary>
        /// <param name="rms_Vehicles"></param>
        /// <param name="intDevice"></param>
        /// <returns></returns>
        public async Task<bool> updateRmsvehicleTable(Rms_vehicles rms_Vehicles, int intDevice,string strCurrentCell)
        {
            //&& s.current_cell != rms_Vehicles.current_cell && s.battey != rms_Vehicles.battey && s.batteing != rms_Vehicles.batteing && s.rms_status != rms_Vehicles.rms_status
            //&& s.current_layer != rms_Vehicles.current_layer && s.task_no != rms_Vehicles.task_no
            var num = await database.From<rms_vehicles>().Where(s => s.rms_id == intDevice )
               .Update(new
               {
                   current_cell = rms_Vehicles.current_cell,
                   hand_status = rms_Vehicles.hand_status,
                   battey = rms_Vehicles.battey,
                   batteing = rms_Vehicles.batteing,
                   rms_status = rms_Vehicles.rms_status,
                   current_layer = rms_Vehicles.current_layer,
                   task_no = rms_Vehicles.task_no,
                   real_cell = strCurrentCell
                   //   previousTask_no = rms_Vehicles.previousTask_no
               });
            bool result = false;
            if (num != 0)
            {
                result = true;
            }
            return result;

        }
       /// <summary>
       /// 单车禁用和手动
       /// </summary>
        public async Task<bool> updateRmsvehicleSingleForbidden(int intRmsNo, int value)
        {
            return await UpdateAsync(s => s.rms_id == intRmsNo && s.auto != value ,
                new { auto = value, connected = value }) != 0;
        }
    }
}
