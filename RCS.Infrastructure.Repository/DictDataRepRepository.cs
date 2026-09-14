using AutoMapper;
using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 设备仓库
    /// </summary>
    public class DictDataRepRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库
    ) : Domain.Device.Repositories.IDictDataRepRepository
    {
        /*
         * KUn WCS
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetDevices 方法
         */
        public async Task<IEnumerable<DictDataRep>> GetDictionary()
        {
           return mapper.Map<IEnumerable<DictDataRep>>(await database.From<sys_dict_data>().Select());
        }
        public async Task<DictDataRep> GetDictionaryList()
        {
            return mapper.Map<IEnumerable<DictDataRep>>(await database.From<sys_dict_data>().Select()).FirstOrDefault();
        }

        /// <summary>
        /// 更新data 表中的小任务号
        /// </summary>
        /// <param name="rmsInstructionNo"></param>
        /// <returns></returns>
        public async Task<int> UpdateAsyncDictDataValue(int rmsInstructionNo)
        {

            var id = await database.From<sys_dict_data>()
                    .Where(d => d.code == "MiniRMS指令号")
                    .Update(new
                    {
                        Value = rmsInstructionNo.ToString(),
                    });
            if (id > 0)
            {
                return 1;
            }
            else
            {
                return 0;
            }
        }


        public async Task<int> UpdateAsyncDictDataValueDoor(int rmsInstructionNo)
        {

            var id = await database.From<sys_dict_data>()
                        .Where(d => d.code == "MiniDoor指令号")
                        .Update(new
                        {
                            Value = rmsInstructionNo.ToString(),
                        });
            if (id > 0)
            {
                return 1;
            }
            else
            {
                return 0;
            }

        }







        /// <summary>
        /// 修改小任务号   RMS指令号
        /// </summary>
        /// <param name="rmsInstructionNo"></param>
        /// <returns></returns>
        public async Task<int> UpdateAsyncDictDataValueInstructionNo(int rmsInstructionNo)
        {

            var id = await database.From<sys_dict_data>()
                    .Where(d => d.code == "RMS指令号")
                    .Update(new
                    {
                        Value = rmsInstructionNo.ToString(),
                    });
            if (id > 0)
            {
                return 1;
            }
            else
            {
                return 0;
            }
        }

        public async Task<int> UpdateAsyncDictDataValueRMSNo(int RmsNo)
        {
            var id = await database.From<sys_dict_data>()
                      .Where(d => d.code == "RMS任务号")
                      .Update(new
                      {
                          Value = RmsNo.ToString(),
                      });
          //  database.Save();
            if (id > 0)
            {
                return 1;
            }
            else
            {
                return 0;
            }

        }
        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.UpdateValue 方法
         */
        public async Task<int> UpdateValue(string value, string code)
        {

            var id = await database.From<sys_dict_data>()
                         .Where(d => d.code == code)
                         .Update(new
                         {
                             Value = value,
                         });
            if (id > 0)
            {
                return 1;
            }
            else
            {
                return 0;
            }

        }

        public async Task<int> UpdateForbiddenVehicle(string value)
        {

            var id = await database.From<sys_dict_data>()
                          .Where(d => d.code == "一键禁用")
                          .Update(new
                          {
                              Value = value,
                          });
            if (id > 0)
            {
                return 1;
            }
            else
            {
                return 0;
            }


        }






        /// <summary>
        /// 取出基本WCS任务号
        /// </summary>
        /// <param name="code"></param>
        /// <returns></returns>
        public async Task<string> GetDictionaryValue(string code)
        {
            if (string.IsNullOrEmpty(code))
            {
                return null;
            }
               
            var ValueD = mapper.Map<IEnumerable<DictDataRep>>(await database.From<sys_dict_data>().Where(a => a.code == code).Select());//p => new { value = p.value }
            //var b = ValueD.AsQueryable().FirstOrDefault();
            //var c = b.value;
            return ValueD.FirstOrDefault()?.value;

        }



    }
}
