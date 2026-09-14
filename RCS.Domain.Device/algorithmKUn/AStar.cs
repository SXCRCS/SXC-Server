using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Microsoft.Extensions.DependencyInjection;
using Org.BouncyCastle.Asn1.X509;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.algorithmKUn
{
    public class AStar  
        (
        IServiceProvider serviceProvider,
        ICellCommonRepository CellCommonRepository,
        CommonOption commonOption,
        CellCommon cellCommon,
        Algorithm algorithm                             // Algorithm algorithm
        )
    {
        

        //public AStar()
        //{

        //}
        /// <summary>
        /// 算法的地图
        /// </summary>
        private AStarAlgorithmMapp ms;
        /// <summary>
        /// 根据X,Y坐标快速定位到aStarNodeChain中的AStarNode
        /// </summary>
        private int[,] fastFindChainNode;

        /// <summary>
        /// 数据结构，已处理好的节点，当前地图所有的点
        /// </summary>
        private List<AStarNode> aStarNodeChain = new();

       


        #region  将Cell转换为AStarNode
        /// <summary>
        /// 将一组Cell转换为AStarNode，包含节点类型和边的数据 
        /// </summary>
        public List<AStarNode> ChangeCellToAStarNode(List<WCSCELL> allNodes)
        {
            List<AStarNode> temp = new();
            foreach (var node in allNodes)
            {
                MapCellState mcs = MapCellState.None;
                if (node.cell_type == cellCommon.CellType_Road)
                {
                    mcs = MapCellState.Rode;
                }
                if (node.cell_type == cellCommon.CellType_Cell)
                {
                    mcs = MapCellState.Cell;
                }

                MapEdgeDirect med = MapEdgeDirect.None;
                if (node.GroupDirection != null)

                    //方向 在数据库中增加的一列
                System.Enum.TryParse<MapEdgeDirect>(node.GroupDirection, out MapEdgeDirect edge);
                {
                    System.Enum.TryParse<MapEdgeDirect>(node.GroupDirection, out MapEdgeDirect edge);

                    med = (MapEdgeDirect)edge;
                }

                // Update KUn 4.0 读取有货状态
                bool hasGoods = (node.cell_status == cellCommon.CellHaveGoodsFlag);




                //参数 X 是 排  Y 是列 货位状态  货位方向   当前的值存到算法属性中
                AStarNode a = new AStarNode((int)node.f_x, (int)node.f_y, mcs, med, hasGoods);
                temp.Add(a);
            }
            //返回AStarNode的算法中
            return temp;
        }


        /// <summary>
        /// 将Cell转换为AStarNode，包含节点类型和边的数据   入参是当前行货位 行数据 kkkkk
        /// 将货位表中的货位 封装出AStarNode 的属性 Kevin
        /// </summary>
        public AStarNode ChangeCellToAStarNode(WCSCELL node)
        {
            //当前货位的属性值  当前货位的方向  当前货位的 X 和 Y
            if (node == null)
            {
                return null;
            }
            //道路
            MapCellState mcs = MapCellState.None;
            if (node.cell_type == cellCommon.CellType_Road)
            {
                mcs = MapCellState.Rode;
            }
            if (node.cell_type == cellCommon.CellType_Cell)
            {
                mcs = MapCellState.Cell;
            }
            //方向  加载了2遍  需要优化 第一遍加载点属性的时候要判断当前方法不加载方向 

            MapEdgeDirect med = MapEdgeDirect.None;
            if (node.GroupDirection != null)
            {
                System.Enum.TryParse<MapEdgeDirect>(node.GroupDirection, out MapEdgeDirect edge);

                med = (MapEdgeDirect)edge;
            }

            // 多余
            //if (node?.GroupDirection is string direction &&
            //    System.Enum.TryParse(direction, out MapEdgeDirect edge))
            //{
            //    med = edge;
            //}
            
            //Update KUn 4.0 增加有货无货
            bool hasGoods = (node.cell_status == cellCommon.CellHaveGoodsFlag);
            //X 定义是排  Y定义是列  msc 货位属性  med 地图方向 考虑邻居想法的方向定义
            AStarNode temp = new AStarNode((int)node.f_x, (int)node.f_y, mcs, med, hasGoods);
            return temp;
        }

        #endregion
        /// <summary>
        /// 算法的线程锁  因为是操作货位表，这一瞬间取出的地图点，不能并行取
        /// </summary>
        private static readonly SemaphoreSlim semaphore = new SemaphoreSlim(1, 1);

        /// <summary>
        /// 调用此方法即可 设置地图货位状态和方向  X，Y
        /// 理解为加可用点
        /// allCell 从数据库中实时获取的所有货位
        /// startCellCode 起点坐标
        /// endCellCode 终点坐标
        /// emptyCar 空车/满载
        /// 优化 增加个特殊点从地图里剔除逻辑
        /// 1.有车货位剔除 
        /// 
        /// </summary>
        public async Task MakeMappNodeState(List<WCSCELL> allCells, string startCellCode, string endCellCode, bool emptyCar, List<WCSCELL> noRmsCell,bool ifSpecial,bool select = true,int vehical=888)
        {
            //ICellCommonRepository CellCommonRepository = serviceProvider.GetService<ICellCommonRepository>();
            await semaphore.WaitAsync();
            {
                //默认初始化个正方型
                if (ms == null)
                {
                    ms = new(35, 30);
                }
                else
                {
                    // Update KUn 200
                    ms.Reset();
                }

                #region 需要添加的点 1.轨道 2.起点坐标 对应通道的所有坐标 3.终点坐标  对应通道的所有坐标 4.找所有无货的当轨道 5.满载 移除起点有货的连接点 6.满载 移除 终点有货的链接点7.空车是所有轨道都能走
                //7.空车是所有货位都能走

                #region      1.添加所有轨道
                //1.添加所有轨道点**************
                //取出数据库中所有轨道的点
                //从当前层中所有的轨道点  包含子轨 和 母轨
                var allRoadCells = allCells.Where(a => a.cell_type == cellCommon.CellType_Road).ToList();
                //转换成AStarNode，包含节点类型和边的数据  返回的是AStarNode 的集合
                //将所有allRoadCells 路节点转换成AStarNode 对应的属性类型 
                var allRoadAStarNodes = ChangeCellToAStarNode(allRoadCells);
                //把属性点加大地图中  地图中增加了节点类型和方向 和 邻节点
                //x,y 和对应的属性
                ms.SetMappNodeState(allRoadAStarNodes);
                // 同步有货状态
                ms.SetGoodsState(allRoadAStarNodes);
                #endregion

                #region   2.起点和起点同组货位点
                //2.取出起点和同组货位点************
                //2.起点坐标，链接到轨道的所有路径  起点通道所有点加到地图中
                //返回当前起点对应货位信息数据库得行  用cell_code 对应的WCS货位编码
                var startCell = await CellCommonRepository.GetCellFromZXY(startCellCode);
                //当前货位的属性值  当前货位的方向  当前货位的 X 和 Y
                var startNode = ChangeCellToAStarNode(startCell);
                //group_cell 返回起点货位同组货位的集合
                var startGroupCells = await CellCommonRepository.GetGroupCell(startCell);
                var startGroupNodes = ChangeCellToAStarNode(startGroupCells);
                ms.SetMappNodeState(startGroupNodes);
                // 同步有货状态
                ms.SetGoodsState(startGroupNodes);
                #endregion

                #region   3.终点和终点对应的同组货位
                //3.取出终点货位组通道********************
                //3.终点坐标，链接到轨道的所有路径  终点坐标对应的通道的所有点加到地图中
                //通过终点坐标在cell 表中取出当前行
                var endCell = await CellCommonRepository.GetCellFromZXY(endCellCode);
                //将当前行转换成AStarNode  返回list集合  存的是终点货位的方向，货位状态
                var endNode = ChangeCellToAStarNode(endCell);
                var endGroupCells = await CellCommonRepository.GetGroupCell(endCell);//
                var endGroupNodes = ChangeCellToAStarNode(endGroupCells);
                ms.SetMappNodeState(endGroupNodes);
                // 同步有货状态
                ms.SetGoodsState(endGroupNodes);
                #endregion

                #region  当前层
                //  int layer = (int)startCell.f_z;
                int layer = startCell.f_z;
                #endregion

                #region  4.把所有空货位组增加进来
                //4.查找可当做轨道的货位组，添加
                //从字典中查询空货位组是否可以当成轨道
                //这个是预留一个选项  以后可以配置 目前就每次把空货位组加进来
                //让地图尽可能的大,算路的预估代价就是无限大的   方便后续  优化   跳点搜索（JPS）  和 D Lite*
                var emptyCellGroupIsRoadConfig = true;
                if (emptyCellGroupIsRoadConfig == true)
                {
                    //取出来的当前地图中 取出是货位类型的，并且是空货位的  按照货位组分组排序  结果就是同组货位里都无货的货位可以当作轨道 取出来加到地图里
                    var allCellIsRoad = allCells.GroupBy(a => a.group_cell)
                                    .Where(g => g.All(a => a.cell_type == cellCommon.CellType_Cell && a.cell_status == cellCommon.CellEmptyFlag))
                                    .Select(g => new { GroupCode = g.Key, Items = g.ToList() })
                                    .ToList();
                    foreach (var item in allCellIsRoad)
                    {
                        // var b =   item.GroupCode;
                        var group = item.Items;
                        foreach (var cell in group)
                        {
                            AStarNode cellNode = ChangeCellToAStarNode(cell);
                            ms.SetMappNodeState(cellNode);
                            // 特殊想法，还有优化空间 ，预约时机预约货位 空车随便走   但是满载的车想走货位，就得提前考虑当前货位会不会被占死 

                            //因为只有入库和移库任务存在 抢占货位  所以入库的和移库任务获取的时候 就给当前终点货位 预约锁加上，等当前位置取货完成就给解锁
                            if (!emptyCar)
                            {
                                if (cell.ReserveStorge ==1)
                                {
                                    ms.SetMappNodeState(cellNode, MapCellState.Wall);
                                }
                                   
                            }
                        }
                    }
                }
                #endregion

                #region   5.（满载）起点链接点有货点位移除，起点保留（实时）
                //5.（满载）起点链接点有货点位移除，起点保留（实时）
                //想法是起点货位组相邻节点有货的节点   有货的都变成墙  带货不能走
                if (emptyCar == false)
                {
                    //起点同组货位  把不正经的变更成墙
                    foreach (var otherNode in startGroupNodes)
                    {
                       
                        var otherNodeCell = allCells.Where(a => a.f_z == layer && a.f_x == otherNode.X && a.f_y == otherNode.Y).FirstOrDefault();
                        if (otherNodeCell != null && otherNodeCell.cell_code != startCellCode && otherNodeCell.cell_code !=endCellCode)
                        {
                            if (otherNodeCell.cell_status == cellCommon.CellHaveGoodsFlag)
                            {
                                ms.SetMappNodeState(otherNode, MapCellState.Wall);
                            }
                        }
                    }

                }
                #endregion

                #region  6.（满载）终点连接点有货点位移除，终点也移除（实时） 
                //6.（满载）终点连接点有货点位移除，终点也移除（实时） 
                if (emptyCar == false)
                {
                    foreach (var otherNode in endGroupNodes)
                    {
                        var otherNodeCell = allCells.Where(a => a.f_z == layer && a.f_x == otherNode.X && a.f_y == otherNode.Y).FirstOrDefault();
                        if (otherNodeCell != null)
                        {
                            if (otherNodeCell.cell_status == cellCommon.CellHaveGoodsFlag &&  otherNodeCell.cell_code != startCellCode)
                            {
                                ms.SetMappNodeState(otherNode, MapCellState.Wall);
                            }
                        }

                    }
                }
                #endregion

                #region 7.(空载)添加所有货位
                //7.（空载）添加所有点位   空车是所有货位都能走   空车需要增加 空载也不能走
                if (emptyCar == true)
                {
                    var emptyCarGoCellConfig = true; //从字典中查询空车是否可以走货位
                    if (emptyCarGoCellConfig)
                    {
                        var allCellNode = allCells.Where(a => a.cell_type == cellCommon.CellType_Cell).ToList();
                        var allCellAStarNodes = ChangeCellToAStarNode(allCellNode);
                        ms.SetMappNodeState(allCellAStarNodes);
                        // 同步有货状态
                        ms.SetGoodsState(allCellAStarNodes);
                    }
                }
                #endregion

                #endregion

                #region   8.需要移除的点 特殊规则里不能通行的点   预留功能 

                #region 8.1备用想法  预留代码   当作输入参数使用 特殊规则里，不能通行的点，移除 特殊规则里移除的点 cell_type 设置当前货位的属性值
                List<AStarNode> canNotNode = new List<AStarNode>();
                foreach (var otherNode in canNotNode)
                {
                    var otherNodeCell = allCells.Where(a => a.f_z == layer && a.f_x == otherNode.X && a.f_y == otherNode.Y).FirstOrDefault();
                    if (otherNodeCell != null)
                    {
                        ms.SetMappNodeState(otherNode, MapCellState.Wall);
                    }
                }
                #endregion

                #region     8.2 特殊规则里，（满载）不能通行的点，移除
                //8.2 特殊规则里，（满载）不能通行的点，移除
                // false 是满载
                if (emptyCar == false)
                {
                    #region 1.载货不能通行  空车能走  载货的不能走  在数据库中可以配置
                    List<AStarNode> canNotNode2 = new List<AStarNode>();
                    //获取字典中不允许走的货位
                    var canNotGoNodeConfig = commonOption.GetDictValue("载货不能通行");
                    var canNotGoNodeCellCodes = canNotGoNodeConfig.Split(';');

                    if (!string.IsNullOrEmpty(canNotGoNodeConfig))
                    {
                        foreach (var canNotGoNodeCellCode in canNotGoNodeCellCodes)
                        {
                            var canNotGoNodeCell = await CellCommonRepository.GetCellFromZXY(canNotGoNodeCellCode);

                            if (canNotGoNodeCell != null && canNotGoNodeCell.f_z == layer)
                            {
                                var canNotGoNode = ChangeCellToAStarNode(canNotGoNodeCell);
                                canNotNode2.Add(canNotGoNode);
                            }
                        }

                        foreach (var otherNode in canNotNode2)
                        {
                            var otherNodeCell = allCells.Where(a => a.f_z == layer && a.f_x == otherNode.X && a.f_y == otherNode.Y).FirstOrDefault();
                            if (otherNodeCell != null)
                            {
                                if (otherNodeCell.cell_status == cellCommon.CellHaveGoodsFlag)
                                {
                                    ms.SetMappNodeState(otherNode, MapCellState.Wall);
                                }
                            }
                        }
                    }


                    
                    #endregion

                    #region 2.空载不能通行   当前货位空车不能走    在数据库中配置  2个都不能走了的情况 这个货位就是禁用了
                    List<AStarNode> canNotNode3 = new List<AStarNode>();
                    var canNotGoNodeConfig2 = commonOption.GetDictValue("空载不能通行");
                    var canNotGoNodeCellCodes2 = canNotGoNodeConfig2.Split(';');
                    if (!string.IsNullOrEmpty(canNotGoNodeConfig2))
                    {
                        foreach (var canNotGoNodeCellCode in canNotGoNodeCellCodes2)
                        {
                            var canNotGoNodeCell = await CellCommonRepository.GetCellFromZXY(canNotGoNodeCellCode);
                            if (canNotGoNodeCell.f_z == layer)
                            {
                                var canNotGoNode = ChangeCellToAStarNode(canNotGoNodeCell);
                                canNotNode3.Add(canNotGoNode);
                            }
                        }

                        foreach (var otherNode in canNotNode3)
                        {
                            var otherNodeCell = allCells.Where(a => a.f_z == layer && a.f_x == otherNode.X && a.f_y == otherNode.Y).FirstOrDefault();
                            if (otherNodeCell != null)
                            {
                                //if (otherNodeCell.CellStatus == CellCommon.CellHaveGoodsFlag)
                                // {
                                ms.SetMappNodeState(otherNode, MapCellState.Wall);
                                // }
                            }
                        }
                    }
                   
                    #endregion
                }
                #endregion

                //8.3 其他车当前位置移除  因为 无任务车不锁定货位   
                //8.4 被预约的货位移除  上面实现了
                //8.5 其他车锁定的货位移除
                #region   8.5 （满载） 其他车锁定的货位移除  轨道不移除  (严苛的要求) 选车不进
                //剔除run_status_rms 有车的货位
                if (emptyCar == false && select)
                {
                   // var allCellNode = allCells.Where(a => a.run_status_rms != 0 && a.cell_type != 10 && a.task_status != cellCommon.TaskStatus_Finished).ToList();
                    //起点终点不能变成墙
                    var allCellNode = allCells.Where(a => a.run_status_rms != 0 && a.cell_type !=10 && a.run_status_rms !=vehical).ToList();
                  //  allCellNode.RemoveAll(a => a.cell_code.Contains(startCell.cell_code) && a.cell_code.Contains(endCell.cell_code));
                    // 修正后
                    allCellNode.RemoveAll(a => a.cell_code == startCell.cell_code || a.cell_code == endCell.cell_code);
                    //bug
                    //var allCellAStarNodes = ChangeCellToAStarNode(allRoadCells);
                    if (allCellNode?.Any() ==true)
                    {
                        var allCellAStarNodes = ChangeCellToAStarNode(allCellNode);
                        foreach (var cell in allCellAStarNodes)
                        {
                            
                          
                            var otherNodeCell = allCells.Where(a => a.f_z == layer && a.f_x == cell.X && a.f_y == cell.Y).FirstOrDefault();
                            if (otherNodeCell != null)
                            {
                                ms.SetMappNodeState(cell, MapCellState.Wall);
                            }
                        }
                    }
                }


                #endregion

                #region  预留作为 参数的剔除点规则
                //预留
                //如果车是空载   就不进行辇车操作了 剔除其他车占用的点  特殊想法！！！！！！！！！！！！！！
                //车当前位置， 被别人锁定的货位 
                if (emptyCar == true)
                {
                    //其他车的坐标，在货位里则认为不可通行
                    List<AStarNode> otherCarInCellNode = new List<AStarNode>();
                    foreach (var otherNode in otherCarInCellNode)
                    {
                        ms.SetMappNodeState(otherNode, MapCellState.Wall);
                    }
                }
                #endregion

                #region   8.6 空载轨道的车也不能通行  特殊想法
                //8.6 空载轨道的车也不能通行  特殊想法  这个轨道暂时不能用了
                if (emptyCar == true)
                {
                    List<AStarNode> canNotNode3 = new List<AStarNode>();
                    var canNotGoNodeConfig2 = commonOption.GetDictValue("空载轨道的其他车也不能通行");
                    var canNotGoNodeCellCodes2 = canNotGoNodeConfig2.Split(';');

                    if (!string.IsNullOrEmpty(canNotGoNodeConfig2))
                    {
                        foreach (var canNotGoNodeCellCode in canNotGoNodeCellCodes2)
                        {
                            var canNotGoNodeCell = await CellCommonRepository.GetCellFromZXY(canNotGoNodeCellCode);
                            if (canNotGoNodeCell != null && canNotGoNodeCell.f_z == layer)
                            {
                                var canNotGoNode = ChangeCellToAStarNode(canNotGoNodeCell);
                                canNotNode3.Add(canNotGoNode);
                            }
                        }

                        foreach (var otherNode in canNotNode3)
                        {
                            var otherNodeCell = allCells.Where(a => a.f_z == layer && a.f_x == otherNode.X && a.f_y == otherNode.Y).FirstOrDefault();
                            if (otherNodeCell != null)
                            {

                                {
                                    ms.SetMappNodeState(otherNode, MapCellState.Wall);
                                }
                            }
                        }
                    }
                 
                }
                #endregion

                #region  8.7特殊增加 剔除你想剔除的特殊点 地图定制化  起点不移除  终点移除
                //8.7特殊增加 有车的不能走，增加判 断强行走 需要避让  道路不算   货位排除
                if (ifSpecial == true)
                {
                    if (noRmsCell?.Any() == true)
                    {
                        var allSpecialNode = ChangeCellToAStarNode(noRmsCell);

                        foreach (var item in allSpecialNode)
                        {
                            var otherNodeCell = allCells.Where(a => a.f_x == item.X && a.f_y == item.Y).FirstOrDefault();// a.f_z == item.Z &&&& a.run_status_rms != vehical
                            if (otherNodeCell != null && item.MCS != MapCellState.Rode && item.MCS == MapCellState.Cell && otherNodeCell.cell_code != startCellCode)
                            {
                                ms.SetMappNodeState(item, MapCellState.Wall);
                            }
                        }
                    }
                }
                #endregion

                #endregion
            }
            semaphore.Release();
        }


        //private static readonly SemaphoreSlim semaphore1 = new SemaphoreSlim(1, 1);

        /// <summary>
        /// 在制作好地图节点后，调用此方法，制作地图节点的边方向
        /// 给点加属性和方向
        /// allCell 从数据库中实时获取的所有货位
        /// startCellCode 起点坐标
        /// endCellCode 终点坐标
        /// emptyCar 空车/满载
        /// </summary>
        public async Task MakeMappNodeEdge(List<WCSCELL> allCells, string startCellCode, string endCellCode, bool emptyCar)
        {
            //这个直接从容器中取数据库用  
           // ICellCommonRepository CellCommonRepository = serviceProvider.GetService<ICellCommonRepository>();
            //await semaphore1.WaitAsync();
            {
                //1.起点坐标，
                //起点坐标在货位表中的行取出了
                var startCell = await CellCommonRepository.GetCellFromZXY(startCellCode);
                var startNode = ChangeCellToAStarNode(startCell);

                //2.终点坐标，
                var endCell = await CellCommonRepository.GetCellFromZXY(endCellCode);
                var endNode = ChangeCellToAStarNode(endCell);

                //3.层
               // int layer = (int)startCell.f_z;
                int layer = startCell.f_z;

                //4.获取所有刚刚设置好的轨道或货位的节点，返回AStarNode格式
                //就是筛选出 所有路和货位的节点 AStarNode 的格式
                var curAStarAllNodeNoEdge = ms.GetAllRoadAndCellNode();

                #region 添加所有节点的边
                //5.给所有已添加的点，添加它们的默认边
                foreach (var anode in curAStarAllNodeNoEdge)
                {
                    var cellNode = allCells.Where(a =>  a.f_x == anode.X && a.f_y == anode.Y).FirstOrDefault();//a.f_z == anode.Z &&
                    if (cellNode != null)
                    {
                        var asNode = ChangeCellToAStarNode(cellNode);
                        ms.SetMappNodeEdge(asNode);
                    }
                }

                #region  6.特殊规则里，限制方向的边，覆盖掉默认的方向  预留的  比方说 某个轨道 就不能往上或者往某一个方向走  出库口可以用作参数传入 控制顺时针还是逆时针
                //预留  后续想动态控制这轨道的方向   比方某种特殊情况 这轨道就不能向左 或者  向右  走
                //6.特殊规则里，限制方向的边，覆盖掉默认的方向  预留的  比方说 某个轨道 就不能往上或者往某一个方向走
                List<AStarNode> needRemoveEdge = new List<AStarNode>();
                foreach (var otherNode in needRemoveEdge)
                {
                    ms.SetMappNodeEdge(otherNode);
                }
                #endregion
                #endregion


            }
            //semaphore1.Release();
        }



        /// <summary>
        /// 根据已经设置好的地图属性ms，生成AStarNode
        /// mapState, 已经处理好的地图节点数据
        /// mapEdge, 已经处理好的每个节点可前进的方向
        /// 添加邻节点
        /// 添加邻节点 重点是当前节点都有自己的方向 按照自己的方向添加邻节点*********
        /// 方向是他有对应方向的邻点  没有就是没有对应方向
        /// 方向是用来找下一个节点得  
        /// </summary>
        public List<AStarNode> GeneralNodeListAndEdge()
        {
            //货位属性状态
            MapCellState[,] mapState = ms.GetAllNodeState();
            //货位方向
            MapEdgeDirect[,] mapEdge = ms.GetAllNodeEdge();



            int height = ms.GetMapHeight();
            int width = ms.GetMapWidth();
            fastFindChainNode = new int[width, height];
            aStarNodeChain.Clear(); //每次生成节点列表时，先清空
            #region 先添加节点
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    if (mapState[x, y] == MapCellState.None || mapState[x, y] == MapCellState.Wall)
                    {
                        continue;
                    }


                    AStarNode node = new(x, y, mapState[x, y], mapEdge[x, y]);
                    aStarNodeChain.Add(node);
                    fastFindChainNode[x, y] = aStarNodeChain.Count();


                }
            }
            #endregion
            #region 添加邻边，必须添加完所有节点之后  这后面做个数据库配置选项
            foreach (var node in aStarNodeChain)
            {

                //if (node.X == 1 && node.Y == 28)
                //{
                //    string kk = "";
                //}
                // down AStarNode
                if ((node.MED & MapEdgeDirect.D) == MapEdgeDirect.D)
                {
                    if (node.Y + 1 >= 0)
                    {
                        var next = GetGraphNode(node.X, node.Y + 1);
                        if (next != null)
                        {
                            next.MED = mapEdge[next.X, next.Y];
                            node.Neighbors.Add(next);
                        }
                    }
                }
                // up AStarNode
                if ((node.MED & MapEdgeDirect.U) == MapEdgeDirect.U)
                {
                    if (node.Y - 1 < GetMapMaxHeight())
                    {
                        var next = GetGraphNode(node.X, node.Y - 1);
                        if (next != null)
                        {
                            next.MED = mapEdge[next.X, next.Y];
                            node.Neighbors.Add(next);
                        }
                    }
                }
                // Left AStarNode
                if ((node.MED & MapEdgeDirect.L) == MapEdgeDirect.L)
                {
                    if (node.X - 1 >= 0)
                    {
                        var next = GetGraphNode(node.X - 1, node.Y);
                        if (next != null)
                        {
                            next.MED = mapEdge[next.X, next.Y];
                            node.Neighbors.Add(next);
                        }
                    }
                }
                // right AStarNode
                if ((node.MED & MapEdgeDirect.R) == MapEdgeDirect.R)
                {
                    if (node.X + 1 < GetMapMaxWight())
                    {
                        var next = GetGraphNode(node.X + 1, node.Y);
                        if (next != null)
                        {
                            next.MED = mapEdge[next.X, next.Y];
                            node.Neighbors.Add(next);
                        }
                    }
                }


            }
            #endregion
            return aStarNodeChain;

        }





        private int GetMapMaxHeight()
        {
            return fastFindChainNode.GetLength(1);
        }
        private int GetMapMaxWight()
        {
            return fastFindChainNode.GetLength(0);
        }

        /// <summary>
        /// 正式使用时，参考此方法中的用法即可,返回可用路径的线段端点。
        /// FullOrEmpty  true 是空车  false 是满载 
        /// </summary>
        public List<Node> GetUsefulRouteNode(string startCellCode, string endCellCode,bool FullOrEmpty, Dictionary<string, int> locker, out int allNodeCount)
        {
            allNodeCount = 0;
            //3.计算所有AStarNode到达AStarNode.Name="1"的最短距离
            //Algorithm al = new();
            //找到路径上的所有的点   这时候还没判断出节点
            //GetGraphNode  是返回已经处理好的AStartNode的节点
            //返回算法找到的所有回溯节点  
            //标准的寻路算法  粗犷寻找最短路径
            //var route = algorithm.AStarSearch(GetGraphNode(startCellCode), GetGraphNode(endCellCode));
            //Update KUn 3.0 正常稳定
            //var route1 = algorithm.AStarSearch(GetGraphNode(startCellCode), GetGraphNode(endCellCode), locker);


            //Update KUn 4.0 新增尝试
            var congestionMap = algorithm.BuildCongestionMap(locker);
            var route = algorithm.AStarSearch(GetGraphNode(startCellCode), GetGraphNode(endCellCode), congestionMap);


            //增加拥堵感知的算法
            //var route = algorithm.AStarSearchWithCongestion(GetGraphNode(startCellCode), GetGraphNode(endCellCode), locker);
            if (route == null)
            {
                return null;
            }
            allNodeCount = route.Count;

            //4.去掉拐点
            //4.去掉拐点 弗洛一德 去除拐点
            //合并拐点用
            //转换三维坐标 适配RTU
            FloydAlgorithm floydAg = new();
            var v3Route = floydAg.AStartNodeToVector3(route);

            //作用是进行了 移除中间点和合并拐点了
            var v3Route2 = floydAg.Floyd1(v3Route, ms, FullOrEmpty, locker);
          //  return ChangeDataToAStarNode(v3Route2);
            return v3Route2;
        }





        //通过当前X，Y找出对应的AStar点
        /// <summary>
        /// 快速定位找到当前的Astar 点
        /// </summary>
        /// <param name="cellCode"></param>
        /// <returns></returns>
        public AStarNode GetGraphNode(string cellCode)
        {
            string[] zxy = cellCode.Split('-');
            int x = 0; int y = 0;
            if (zxy.Length >= 2)
            {
                //排
                x = int.Parse(zxy[1]);
                //列
                y = int.Parse(zxy[2]);
            }
            else
            {
                return null;
            }
            return GetGraphNode(x, y);
        }


       /// <summary>
       /// 快速寻找处理好的点AStarNode
       /// </summary>
       /// <param name="x"></param>
       /// <param name="y"></param>
       /// <returns></returns>
        public AStarNode GetGraphNode(int x, int y)
        {
            if (fastFindChainNode[x, y] == 0)
            {
                return null;
            }
            return aStarNodeChain[fastFindChainNode[x, y] - 1];
        }

    }
}
