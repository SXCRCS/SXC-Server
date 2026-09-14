using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.algorithmKUn;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Org.BouncyCastle.Pqc.Crypto.Lms;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Azure.Core.HttpHeader;

namespace Kean.Domain.Device.States
{
    /// <summary>
    /// 四向车对应的避让逻辑
    /// 1.去小黑屋
    /// </summary>
    public class CheckABBA
      (
        CommonOption com,
        IRmsvehiclesRepository rmsvehiclesRepository,
        ICellCommonRepository cellCommonRepository,
        IRMSTaskRepository irmstaskRepository
       )
    {
        //CommonOption com;
        //AStar astart;
        //private readonly ILogger<CommonOption> _logger;
        ////共给基础类
        //public AStarAlgorithmMapp aStarAlgorithmMapp;
        //public IRMSTaskRepository irmstaskRepository;
        //public IRmsvehiclesRepository rmsvehiclesRepository;
        //public ICellCommonRepository cellCommonRepository;
        //public IRmsInstructionsRepository irmInstructionsRepository;
        //public IDictDataRepRepository dictDataRepRepository;
        //public PLogicAlgorithm pLogicAlgorithm;



        //private static readonly SemaphoreSlim semaphore = new SemaphoreSlim(1, 1);

        /// <summary>
        ///  1.入库任务的找小黑屋货位
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<string> GetXiaoheiwuCellCode( int intlayer,string rmsCell)//RMSTasks task,
        {

           // await semaphore.WaitAsync();

            try
            {
                //取出小黑屋货位
                string strValue = "未知区域";
                Dictionary<int, string> layerMap = new Dictionary<int, string>
                                             {
                                                 {1, "小黑屋1"},
                                                 {2, "小黑屋2"},
                                                 {3, "小黑屋3"},
                                                 {4, "小黑屋4"}
                                             };



                if (layerMap.TryGetValue(intlayer, out string value))
                {
                    strValue = value;
                }
                //遍历货位 判断 1.有没有车在当前货位 2.有没有任务终点是这个货位的任务


                //根据层号取出对应的小黑屋货位
                var xiaoheiwuRukuCellCode = com.GetDictValue(strValue);
                var xiaoheiwuRukuCellCodeSplit = xiaoheiwuRukuCellCode.Split(';');
                string strReturnCell = string.Empty;

                //判断当前车就在小黑屋子  当前车就不动了
                if (xiaoheiwuRukuCellCodeSplit.Contains(rmsCell))
                {
                    
                    return null;
                }


                foreach (var cell in xiaoheiwuRukuCellCodeSplit)
                {
                    //1.有没有车在当前货位   
                    var ifHaveVehical = await rmsvehiclesRepository.GetCurrentCellRmsVehicle(cell);
                    if (ifHaveVehical?.Any() == true)
                    {
                        continue;
                    }
                    //2.当前货位被锁定没有
                    var ifCellLocke = await cellCommonRepository.SelectCellLocked(cell);
                    if (ifCellLocke?.Any() == true)
                    {
                        continue;
                    }
                    //3.判断有没有到当前终点的任务

                    var EndCellSame = await irmstaskRepository.SelectEndCellTasK(cell);
                    if (EndCellSame?.Any() == true)
                    {
                        continue;
                    }

                    strReturnCell = cell;
                    if (strReturnCell != null)
                    {
                        break;
                    }
                }


                return strReturnCell;
            }
            catch (Exception ex)
            {
                return null;
            }
            finally
            {
               // semaphore.Release();
            }
        }












    }
}
