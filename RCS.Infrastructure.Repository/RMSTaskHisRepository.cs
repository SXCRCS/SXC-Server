using AutoMapper;
using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Ocsp;
using Org.BouncyCastle.Pqc.Crypto.Lms;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static System.Collections.Specialized.BitVector32;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 设备仓库
    /// </summary>
    public class RMSTaskHisRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库

    ) : Domain.Device.Repositories.IRMSTaskHisRepository
    {


        public async Task<bool> InsertRmsTask(RMSTasks bean)
        {

            var entity = mapper.Map<rms_tasks_his>(bean);
            entity.Task_no = bean.Task_no;
            entity.Relative_task_no = bean.Relative_task_no;
            entity.Start_Device = bean.Start_Device;
            entity.Start_cell = bean.Start_cell;
            entity.End_Device = bean.End_Device;
            entity.End_Cell = bean.End_Cell;
            entity.Current_Cell = bean.Current_Cell;
            entity.Rms_Id = bean.Rms_Id;
            entity.Rms_no = bean.Rms_no;
            entity.pallet_barcode = bean.pallet_barcode;
            entity.status = bean.status;
            entity.origin_pallet_barcode = bean.origin_pallet_barcode;
            entity.deal_flag = bean.deal_flag;
            entity.task_level = bean.task_level;
            entity.remark = bean.remark;
            entity.task_kind = bean.task_kind;
            entity.br_back = (int)bean.br_back;
            entity.start_time = bean.start_time;
            entity.end_time = bean.end_time;
            entity.create_time = (DateTime)bean.create_time;
            entity.update_time = (DateTime)bean.update_time;
            entity.wait_rms = bean.wait_rms;
            entity.suspend = bean.suspend;
            entity.wms_flag = bean.wms_flag;
            entity.Start_Z = bean.Start_Z;
            entity.End_Z = bean.End_Z;

            var id = await database.From<rms_tasks_his>().Add(entity);
          //  database.Save();
            if (id != null)
            {
                return true;
            }
            else
            {
                return false;
            }

        }




    }
}
