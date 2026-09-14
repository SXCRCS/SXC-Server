using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Domain.Device.algorithmKUn
{
    /// <summary>
    /// 算法用的基本属性类 
    /// </summary>
    /// <param name="cellCommonRepository"></param>
    public class CellCommon
        (
        ICellCommonRepository cellCommonRepository
        )
    {

        // 货位类型 cell type 是 10是道路
        public  int CellType_Road = 10;
        //货位类型 1是货位  -1是柱子
        public  int CellType_Cell = 1;
        public static string CellHaveGoods = "Have";
        public static string CellEmpty = "Empty";
        //当前货位有货 
        public  int CellHaveGoodsFlag = 1;
        //当前位置是空货位
        public  int CellEmptyFlag = 0;
        public static List<WCSCELL> allCell = new List<WCSCELL>();

        public async void InitAllCell()
        {
             allCell =await cellCommonRepository.GetCell();
        }

    }
}

