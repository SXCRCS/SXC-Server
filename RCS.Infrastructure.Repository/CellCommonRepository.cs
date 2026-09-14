using AutoMapper;
using Dapper;
using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.NoSql.Redis;
using Microsoft.Extensions.Logging;
using Mysqlx.Crud;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 对四向车货位表的查询操作
    /// </summary>
    public class CellCommonRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
        ILogger<CellCommonRepository> logger

    ) : Domain.Device.Repositories.ICellCommonRepository
    {
        //public static List<WCS_CELL> allCell = new List<WCS_CELL>();
        //public static int CellType_Cell = 1;
        public async Task<List<WCSCELL>> GetCell()
        {
            //数据库常用方法举例
            //var res = await database.From<WCS_CELL>().Where(i => i.cell_Id == 1).Select(i => new
            //{
            //    xxx = i.cell_Id,
            //    yyy = i.cell_code
            //});


            //var res = await database.From<WCS_CELL, WCSCELL>().Join(Join.Inner, (t1, t2) => t1.cell_Id == t2.cell_Id)
            //    .Where((t1, t2) => t1.cell_Id == 1)
            //    .Select((t1, t2) => new
            //    {
            //        xxx = t1.cell_Id
            //    });

            //var res = await database.From<WCS_CELL>().Where(i => i.cell_Id == 1).Single(i => new
            //{
            //    count = Function.Count(i.cell_Id)
            //});
            //foreach (var item in res.ToList())
            //{
            //    var cell_id = item.xxx;
            //}


            //var res = await database.From<WCS_CELL>().Where(i => i.cell_Id == 1).Select(i => new
            //{
            //    xxx = i.cell_Id
            //});
            //foreach (var item in res.ToList())
            //{
            //    var cell_id = item.xxx;
            //}

            //var res = await database.From<WCS_CELL>().Where(i => i.cell_Id == 1).Select(i => new
            //{
            //    xxx = i.cell_Id,
            //    yyy = i.cell_code
            //});

            //return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Select()).ToList();
            return mapper.Map<List<WCSCELL>>(await database.From<WCS_CELL>().Select());
        }

        /// <summary>
        /// //检查要发送的指令，经过的坐标是否被其他车锁定
        /// </summary>
        /// <param name="intlayer"></param>
        /// <param name="willLockCell"></param>
        /// <param name="intVehicleNo"></param>
        /// <returns></returns>
        public async Task<List<WCSCELL>> GetCurLayerLockedCell(int intlayer, string willLockCell, int intVehicleNo)
        {
            var uniqueCodes = new HashSet<string>(willLockCell.Split(';', StringSplitOptions.RemoveEmptyEntries));
            willLockCell = string.Join(";", uniqueCodes);
            var cellCodes = willLockCell.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            // var a = mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => cellCodes.Contains(a.cell_code)&& a.f_z == intlayer).Select()).ToList();&& a.run_status_rms != null
            //return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => cellCodes.Contains(a.cell_code) && (a.run_status_rms != 0 && a.run_status_rms != intVehicleNo) && a.f_z == intlayer).Select()).ToList();
            return mapper.Map<List<WCSCELL>>(await database.From<WCS_CELL>().Where(a => cellCodes.Contains(a.cell_code) && (a.run_status_rms != 0 && a.run_status_rms != intVehicleNo) && a.f_z == intlayer).Select());

        }


        /// <summary>
        /// Cell的配置信息  cell_code 对应的是WCS货位编码
        /// </summary>
        /// <param name="cellCode"></param>
        /// <returns></returns>
        public async Task<WCSCELL> GetCellFromZXY(string cellCode)
        {
            // return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Select()).ToList().Where(a => a.cell_code == cellCode).FirstOrDefault();
            //return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.cell_code == cellCode).Select()).FirstOrDefault();
            return mapper.Map<WCSCELL>(await database.From<WCS_CELL>().Where(a => a.cell_code == cellCode).Single());
        }
        /// <summary>
        /// 找出同组货位
        /// </summary>
        /// <param name="z"></param>
        /// <param name="x"></param>
        /// <param name="y"></param>
        /// <returns></returns>
        public async Task<WCSCELL> GetCellFromZXY(int z, int x, int y)
        {
            return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.f_z == z && a.f_x == x && a.f_y == y).Select()).FirstOrDefault(); ;
        }
        /// <summary>
        /// 返回同组货位的集合
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        public async Task<List<WCSCELL>> GetGroupCell(WCSCELL cell)
        {
            if (string.IsNullOrEmpty(cell.group_cell) == true)
            {
                var group = new List<WCSCELL>();
                group.Add(cell);
                return group;
            }
            //   var endSameGroup = mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Select()).ToList().Where(a => a.group_cell == cell.group_cell);
            //Update KUn 2.0
            //var endSameGroup = mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.group_cell == cell.group_cell).Select()).ToList();
            var endSameGroup = mapper.Map<List<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.group_cell == cell.group_cell).Select());
            if (endSameGroup.Any())
            {
                return endSameGroup.ToList();
            }
            else
            {
                return new List<WCSCELL>();
            }
        }

        public async Task<WCSCELL> GetCellFromConveyor(int conveyor)
        {
            //  return allCell.Where(a => a.CellCodeWms == conveyor.ToString()).FirstOrDefault();
            return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Select()).ToList().Where(a => a.cell_code_wms == conveyor.ToString()).FirstOrDefault();
        }

        /// <summary>
        /// kevin
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        public async Task<int> GetSameGroupCellCount(WCSCELL cell)
        {

            var sameGroup = mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.group_cell == cell.group_cell).Select()).ToList();
            if (sameGroup.Any())
            {
                return sameGroup.Count();
            }
            else
            {
                return 0;
            }

        }



        public async Task<List<WCSCELL>> GetGroupCellExceptSelf(WCSCELL cell)
        {
            //var sameGroup = mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Select()).ToList().Where(a => a.group_cell == cell.group_cell && a.cell_code != cell.cell_code && a.cell_type == 1); ;
            //Update KUn 2.0
            //var sameGroup = mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.group_cell == cell.group_cell && a.cell_code != cell.cell_code && a.cell_type == 1).Select()).ToList();
            var sameGroup = mapper.Map<List<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.group_cell == cell.group_cell && a.cell_code != cell.cell_code && a.cell_type == 1).Select());

            if (sameGroup?.Any() == true)
            {
                //Update KUn 2.0
                //return sameGroup.ToList();
                return sameGroup;
            }
            else
            {
                return new List<WCSCELL>();
            }

        }



        /// <summary>
        /// 保存方法加了  修改WCS_CELL 表对应的货位状态  有货
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<bool> UpdateAsyncCellStatus(string strCellCode, int intCellType, int intCellStatus)
        {

            var id = await database.From<WCS_CELL>()
                    .Where(d => d.cell_code == strCellCode && d.cell_type == 1 && d.cell_status != intCellStatus)
                    .Update(new
                    {
                        cell_status = intCellStatus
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



        public async Task<bool> UpdateBarcode(string strCellCode, string barcode)
        {

            var id = await database.From<WCS_CELL>()
                       .Where(d => d.cell_code == strCellCode && d.cell_type == 1)
                       .Update(new
                       {
                           pallet_barcode = barcode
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
        /// 修改货位表的 cell_status  和 run_status
        /// </summary>
        /// <param name="strCellCode"></param>
        /// <param name="cell_status"></param>
        /// <param name="run_status"></param>
        /// <returns></returns>
        public async Task<bool> UpdateCellStatusandRunStatus(string strCellCode, string cell_status, string run_status)
        {
            int intcell_status = Convert.ToInt32(cell_status);
            int intrun_status = Convert.ToInt32(run_status);

            var id = await database.From<WCS_CELL>()
                       .Where(d => d.cell_code == strCellCode && d.cell_status != intcell_status)
                       .Update(new
                       {
                           cell_status = intcell_status
                           // run_status = run_status
                           //run_status_rms = intrun_status

                       });
            //  database.Save();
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
        /// 修改逻辑有货状态
        /// </summary>
        /// <param name="strCellCode"></param>
        /// <param name="status"></param>
        /// <returns></returns>

        public async Task<bool> UpdateCellIsDelete(string strCellCode, bool status)
        {
            var id = await database.From<WCS_CELL>()
                          .Where(d => d.cell_code == strCellCode && d.is_delete != status)
                          .Update(new
                          {
                              is_delete = status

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



        public async Task<bool> UpdateCellClearLogic(string device, bool status)
        {

            var id = await database.From<WCS_CELL>()
                              .Where(d => d.cell_code_wms == device && d.is_delete != status)
                              .Update(new
                              {
                                  is_delete = status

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
        /// 订阅解锁走过货位的
        /// </summary>
        /// <param name="intRunStatusRms"></param>
        /// <param name="intDevice"></param>
        /// <param name="needReleaseCell"></param>
        /// <returns></returns>
        public async Task<bool> UpdateRunStatusRms(int intRunStatusRms, int intDevice, string needReleaseCell, string OldGuid, string NewGuid)
        {
            //var uniqueCodes = new HashSet<string>(needReleaseCell.Split(';', StringSplitOptions.RemoveEmptyEntries));

            //needReleaseCell = string.Join(";", uniqueCodes);
            //var cellCodes = needReleaseCell.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            logger.LogInformation(1, "UpdateRunStatusRms****订阅解锁进入****货位***" + needReleaseCell + "***设备***" + intDevice.ToString());
            if (string.IsNullOrEmpty(needReleaseCell) || string.IsNullOrEmpty(OldGuid))
            {
                return false;
            }
            //var cellCodes = new HashSet<string>(needReleaseCell.Split(';', StringSplitOptions.RemoveEmptyEntries)).ToList();

            //var id = await database.From<WCS_CELL>()
            //               .Where(d => d.run_status_rms == intDevice && cellCodes.Contains(d.cell_code)&& d.run_status_rms != intRunStatusRms && d.GuidNew == OldGuid)
            //               .Update(new
            //               {
            //                   run_status_rms = intRunStatusRms,
            //                   GuidNew = NewGuid

            //               });

            var id = await database.From<WCS_CELL>()
                          .Where(d => d.run_status_rms == intDevice && d.cell_code == needReleaseCell && d.run_status_rms != 0 && d.GuidNew == OldGuid)
                          .Update(new
                          {
                              run_status_rms = intRunStatusRms,
                              GuidNew = NewGuid

                          });
            logger.LogInformation(1, "UpdateRunStatusRms****订阅解锁****货位***" + needReleaseCell + "***设备***" + intDevice.ToString() + "***GuidNew***" + NewGuid + "***OldGuid***" + OldGuid + "***id***" + id.ToString());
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
        /// 把货位表 被车锁定的全部解锁      
        /// </summary>
        /// <param name="intRmsName"></param>
        /// <returns></returns>
        public async Task<bool> UpdateRunStatusRms(int intRmsName)
        {

            var id = await database.From<WCS_CELL>()
                        .Where(d => d.run_status_rms == intRmsName)
                        .Update(new
                        {
                            run_status_rms = 0,
                        });
            logger.LogInformation(1, "UpdateRunStatusRms***解锁车辆***" + intRmsName.ToString() + "***id***" + id.ToString());
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }


        }


        public async Task<bool> UpdateRunStatusRmsKun(int intRmsName, string cell)
        {
            var id = await database.From<WCS_CELL>()
                            .Where(d => d.run_status_rms == intRmsName && !cell.Contains(d.cell_code))
                            .Update(new
                            {
                                run_status_rms = 0,
                            });
            logger.LogInformation(1, "UpdateRunStatusRms***发送拐弯强行解锁车辆***" + intRmsName.ToString() + "***id***" + id.ToString());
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
        ///     发送命令前  用作将本车相关锁定的货位全部解锁   
        ///     , string RealCell
        /// </summary>
        /// <param name="intRmsName"></param>
        /// <returns></returns>
        public async Task<bool> UpdateRunStatusRmsCurrentCar(int intRmsName, string CurrentCell)
        {

            var id = await database.From<WCS_CELL>()
                        .Where(d => d.run_status_rms == intRmsName && d.cell_code != CurrentCell)
                        .Update(new
                        {
                            run_status_rms = 0,
                        });
            logger.LogInformation(1, "UpdateRunStatusRmsCurrentCar***解锁车辆***" + intRmsName.ToString() + "***id***" + id.ToString());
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
        /// 发送任务前清锁
        /// </summary>
        /// <param name="intRmsName"></param>
        /// <param name="CurrentCell"></param>
        /// <param name="locked"></param>
        /// <returns></returns>

        public async Task<bool> UpdateRunStatusRmsCurrentCarExceptWillLocked(int intRmsName, string CurrentCell, string locked)
        {
            //var uniqueCodes = new HashSet<string>(locked.Split(';', StringSplitOptions.RemoveEmptyEntries));

            //locked = string.Join(";", uniqueCodes);
            //var cellCodes = locked.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();

            var cellCodes = new HashSet<string>(locked.Split(';', StringSplitOptions.RemoveEmptyEntries)).ToList();

            var id = await database.From<WCS_CELL>()
                          .Where(d => d.run_status_rms == intRmsName && d.cell_code != CurrentCell && d.run_status_rms != 0 && cellCodes.Contains(d.cell_code))//&& !cellCodes.Contains(d.cell_code)
                          .Update(new
                          {
                              run_status_rms = 0,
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
        /// dapper 不能使用string  得用List<string>
        /// </summary>
        /// <param name="DeviceNo"></param>
        /// <param name="willLockCell"></param>
        /// <returns></returns>
        public async Task<bool> LockedRunStatusRmsCurrentCar(int DeviceNo, string willLockCell)
        {
            //var uniqueCodes = new HashSet<string>(willLockCell.Split(';', StringSplitOptions.RemoveEmptyEntries));

            //willLockCell = string.Join(";", uniqueCodes);
            //var cellCodes = willLockCell.Split(';', StringSplitOptions.RemoveEmptyEntries) .Distinct().ToList();


            var cellCodes = new HashSet<string>(willLockCell.Split(';', StringSplitOptions.RemoveEmptyEntries)).ToList();


            var id = await database.From<WCS_CELL>()
                        .Where(d => cellCodes.Contains(d.cell_code))//&& d.run_status_rms != DeviceNo
                        .Update(new
                        {
                            run_status_rms = DeviceNo,
                        });
            if (id > cellCodes.Count())
            {
                return true;
            }
            else
            {
                return false;
            }


        }

        public async Task<bool> LockedRunStatusRmsUpdate(string cellCode, string guid, int DeviceNo, string uniqueGuid)
        {
            logger.LogInformation(1, "LockedRunStatusRmsUpdate*****执行锁定1" + cellCode + "****cellCode***" + cellCode.ToString() + "****设备号***" + DeviceNo.ToString());
            var id = await database.From<WCS_CELL>()
                          .Where(d => d.cell_code == cellCode && d.GuidNew == guid && (d.run_status_rms == 0 || d.run_status_rms == DeviceNo))
                          .Update(new
                          {
                              run_status_rms = DeviceNo,
                              GuidNew = uniqueGuid
                          });
            logger.LogInformation(1, "LockedRunStatusRmsUpdate*****执行锁定2" + cellCode+ "****GuidNew***"+ uniqueGuid + "****结果***" + id.ToString());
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
        /// 利用当前层获取出所有货位信息
        /// Update  KUn 2.0 获取当前层的所有货位信息
        /// </summary>
        /// <param name="layer"></param>
        /// <returns></returns>
        public async Task<List<WCSCELL>> GetAllCurCell(int layer)
        {
            //var AllCell = mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.f_z == layer).Select());
            //return AllCell.ToList();
            return mapper.Map<List<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.f_z == layer).Select());
        }


        public async Task<string> GetGuid(string cellCode, int Vehical)
        {
            if (string.IsNullOrEmpty(cellCode))
            {
                return string.Empty;
            }

            //string wcsCell = (await database.From<WCS_CELL>().Where(a => a.cell_code == cellCode && (a.run_status_rms == 0 || a.run_status_rms == Vehical)).Single(a => new { a.GuidNew }))?.GuidNew;
            //var back = wcsCell ?? string.Empty;
            //return back;
            var wcsCell = await database.From<WCS_CELL>().Where(a => a.cell_code == cellCode && (a.run_status_rms == 0 || a.run_status_rms == Vehical)).Single(a => new { a.GuidNew });
            
            var guid = wcsCell?.GuidNew;
            var back = guid ?? string.Empty;
            return back;


            //var wcsCell = (await database.Context.QueryAsync<string>(@"SELECT GuidNew FROM WCS_CELL WITH (UPDLOCK, ROWLOCK)  
            //                                                         WHERE cell_code = @cellCode AND (run_status_rms = 0 OR run_status_rms = @Vehical)",
            //                                                       new { cellCode, Vehical }
            //                                                       , transaction: database.Context.Transaction
            //                                                         )).ToList();

            //var back = wcsCell.FirstOrDefault() ?? string.Empty;
            //return back;

        }




        /// <summary>
        /// 返回除了当前车所有经过货位是不是有货
        /// </summary>
        /// <param name="checkGoodsCell"></param>
        /// <param name="StartCell"></param>
        /// <returns></returns>

        public async Task<List<WCSCELL>> SelecthaveGoodCount(string checkGoodsCell, string StartCell)
        {
            if (string.IsNullOrEmpty(checkGoodsCell))
            {
                return new List<WCSCELL>();
            }
            var uniqueCodes = new HashSet<string>(checkGoodsCell.Split(';', StringSplitOptions.RemoveEmptyEntries));
            checkGoodsCell = string.Join(";", uniqueCodes);
            var cellCodes = checkGoodsCell.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            //Update KUn 2.0
            //return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => cellCodes.Contains(a.cell_code) && a.cell_status == 1 && a.cell_code != StartCell).Select()).ToList();
            return mapper.Map<List<WCSCELL>>(await database.From<WCS_CELL>().Where(a => cellCodes.Contains(a.cell_code) && a.cell_status == 1 && a.cell_code != StartCell).Select());

        }




        /// <summary>
        /// 判断新锁定的货位存在不存在被其他车锁定的位置 Kevin
        /// </summary>
        /// <param name="newInstrLockedCell">新说定位置</param>
        /// <param name="RmsNo">当前车号</param>
        /// <returns></returns>
        public async Task<List<WCSCELL>> SelectnewRouteLockedCount(string newInstrLockedCell, int RmsNo)
        {
            //var uniqueCodes = new HashSet<string>(newInstrLockedCell.Split(';', StringSplitOptions.RemoveEmptyEntries));
            //newInstrLockedCell = string.Join(";", uniqueCodes);
            //var cellCodes = newInstrLockedCell.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();//&& a.run_status_rms != null
            //return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => cellCodes.Contains(a.cell_code) && (a.run_status_rms != 0 && a.run_status_rms != RmsNo )).Select()).ToList();
            if (newInstrLockedCell == null)
            {
                newInstrLockedCell = "";
            }
            //logger.LogInformation(1, "SelectnewRouteLockedCount****newInstrLockedCell****" + newInstrLockedCell + "***RmsNo***" + RmsNo.ToString());
            var uniqueCodes = new HashSet<string>(newInstrLockedCell.Split(';', StringSplitOptions.RemoveEmptyEntries));
            newInstrLockedCell = uniqueCodes.Any() ? string.Join(";", uniqueCodes) : "";
            var cellCodes = uniqueCodes.ToList();

            if (!cellCodes.Any())
            {
                return new List<WCSCELL>();
            }
            //logger.LogInformation(1, "SelectnewRouteLockedCount2****newInstrLockedCell****" + newInstrLockedCell + "***RmsNo***" + RmsNo.ToString() + "***cellCodes**" + cellCodes);
            //Update KUn 2.0
            //var re = mapper.Map<IEnumerable<WCSCELL>>(
            //        await database.From<WCS_CELL>()
            //            .Where(a => a.run_status_rms != 0
            //                     && a.run_status_rms != RmsNo
            //                     && cellCodes.Contains(a.cell_code))
            //            .Select()
            //    ).ToList();
            var re = mapper.Map<List<WCSCELL>>(
                    await database.From<WCS_CELL>()
                        .Where(a => a.run_status_rms != 0
                                 && a.run_status_rms != RmsNo
                                 && cellCodes.Contains(a.cell_code))
                        .Select()
                );
            //logger.LogInformation(1, "SelectnewRouteLockedCount3****newInstrLockedCell****" + newInstrLockedCell + "***RmsNo***" + RmsNo.ToString() + "***cellCodes**" + cellCodes + "***re***" + re.Count().ToString());
            return re;

        }



        /// <summary>
        /// 判断当前货位被锁没被锁
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        public async Task<List<WCSCELL>> SelectCellLocked(string cell)
        {

            //return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.cell_code == cell && a.run_status_rms != 0).Select()).ToList();
            return mapper.Map<List<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.cell_code == cell && a.run_status_rms != 0).Select());

        }

        /// <summary>
        /// 取出自己车的所有锁
        /// </summary>
        /// <param name="vehical"></param>
        /// <returns></returns>
        public async Task<List<WCSCELL>> SelectCellLockedExceptSelf(int vehical)
        {

            //return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.run_status_rms == vehical).Select()).ToList();//&& a.run_status_rms != 0
            return mapper.Map<List<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.run_status_rms == vehical).Select());//&& a.run_status_rms != 0

        }





        /// <summary>
        /// Update KUn 3.0
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        public async Task<WCSCELL> SelectCellByCellWMS(string cell)
        {
            //return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.cell_code_wms == cell && a.is_delete == true).Select(a => a.cell_code)).FirstOrDefault();
           return mapper.Map<WCSCELL>(await database.From<WCS_CELL>().Where(a => a.cell_code_wms == cell && a.is_delete == true).Single(a => a.cell_code));
        }

       /// <summary>
       /// Update KUn 3.0
       /// </summary>
       /// <param name="cell"></param>
       /// <returns></returns>
        public async Task<WCSCELL> SelectCellIsdelete(string cell)
        {
            //return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.cell_code == cell && a.is_delete == true).Select(a => a.cell_code)).FirstOrDefault();
            return mapper.Map<WCSCELL>(await database.From<WCS_CELL>().Where(a => a.cell_code == cell && a.is_delete == true).Single(a => a.cell_code));
        }




        /// <summary>
        /// 取出当前货位状态
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        public async Task<List<WCSCELL>> SelectCellStatus(string cell)
        {

            //return mapper.Map<IEnumerable<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.cell_code == cell).Select()).ToList();
            return mapper.Map<List<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.cell_code == cell).Select());
        }



        /*
         * 查出当前货位组是否有货
         * Update KUn  2.0
         */
        public async Task <List<WCSCELL>> isHaveStockSameGroup(string cellGroup)
        {
            return mapper.Map<List<WCSCELL>>(await database.From<WCS_CELL>().Where(a => a.group_cell == cellGroup && a.cell_status !=0).Select());
        }


        /*
         * 取出当前货位是否有货
         * Update KUn 2.0
         */

        public async Task<int> isHaveStockOrNoTask(params string[] cellCode)
        {
            int intCount = 0;

            //防护性编程
            if (cellCode.Length == 0) return 0;

            var validCellCodes = cellCode.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().ToArray();
            if (validCellCodes.Length == 0) return 0;

            foreach (string cell in validCellCodes)
            {
                if (cell=="-")
                {
                    continue;
                }
                var getValue = await database.From<WCS_CELL>().Where(i => i.cell_code == cell && i.cell_status != 0).Single(i => new
                {
                    count = Function.Count(i.cell_Id)
                });

                intCount += getValue.count;
            }
            return intCount;

        }






    }
}
