using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Domain.Device.algorithmKUn
{

    /// <summary>
    /// 佛洛依德路径平滑算法（可以用来去掉A*算法结果中的拐点），不要修改
    /// 合并拐点的优化
    /// </summary>
    public class FloydAlgorithm
    {
        //----------------------------------------弗洛伊德路径平滑--------------------------------------//
        //三维空间中的坐标  三维空间坐标
        public List<Node> AStartNodeToVector3(List<AStarNode> nodes)
        {
            List<Node> route = new List<Node>();
            foreach (var node in nodes)
            {
                Node v = new Node(node.X, node.Y, 1);
                route.Add(v);
            }
            return route;

        }

        /// <summary>
        /// 只判断XY的叉乘就行 
        /// </summary>
        public float CrossXY(Node lhs, Node rhs)
        {
            return lhs.X * rhs.Y - lhs.Y * rhs.X;
        }

        /// <summary>
        /// 移除线段的中间点  kkkk  kevin
        /// //移除同一条线上的中间点 
        ///判断三点共线 用的向量法
        ///原理  A，B,C 向量AB 向量AC  AB*AC = 0 说名他三共线
        ///结合实际业务当因为之前的点都是都是线段  所以如果叉积不是0  就是垂直
        /// </summary>
        public List<Node> RemoveMiddleNode(List<Node> path)
        {
            int len = path.Count();
            //去掉同一条线上的点。
            if (len > 2)
            {
                Node vector = path[len - 1] - path[len - 2];
                Node tempvector;
                for (int i = len - 3; i >= 0; i--)
                {
                    tempvector = path[i + 1] - path[i];

                    if (CrossXY(vector, tempvector) == 0f)
                    {
                        path.RemoveAt(i + 1);
                    }
                    else
                    {
                        vector = tempvector;
                    }

                }
            }
            return path;
        }

        #region  BUG 合并代码
        //public List<Node> MergeInflactPoint(List<Node> path, AStarAlgorithmMapp ms)
        //{
        //    //从起点开始隔两个点，寻找能否合并，从后往前遍历，方便删除节点
        //    // 从后往前遍历路径，每次处理连续4个节点（i, i+1, i+2, i+3）
        //    for (int i = path.Count - 4; i >= 0; i--)
        //    {
        //        //3个点以上的才有拐点 才需要合并
        //        var start = path[i];
        //        var end = path[i + 3];

        //        #region 如果起点或终点是货位，则不能合并   合并的点 不能包含起点通道组  也 不能包含终点的通道组

        //        if (ms.GetMappNodeState(start.X, start.Y) == MapCellState.Cell)
        //        {
        //            //包含货位的线段不能进行合并
        //            continue;
        //        }
        //        if (ms.GetMappNodeState(end.X, end.Y) == MapCellState.Cell)
        //        {
        //            //包含货位的线段不能进行合并
        //            continue;
        //        }
        //        //还需要增加起点通道 横向不能合并     终点通道横向不能合并
        //        #endregion


        //        #region 需要考虑x,y坐标的大小
        //        float startX, endX;
        //        if (start.X < end.X)
        //        {
        //            startX = start.X;
        //            endX = end.X;
        //        }
        //        else
        //        {
        //            startX = end.X;
        //            endX = start.X;
        //        }
        //        float startY, endY;
        //        if (start.Y < end.Y)
        //        {
        //            startY = start.Y;
        //            endY = end.Y;
        //        }
        //        else
        //        {
        //            startY = end.Y;
        //            endY = start.Y;
        //        }

        //        // 确定水平和垂直方向的起点和终点坐标（处理大小顺序）
        //        //简化写法
        //        //float startX = Math.Min(start.X, end.X);
        //        //float endX = Math.Max(start.X, end.X);
        //        //float startY = Math.Min(start.Y, end.Y);
        //        //float endY = Math.Max(start.Y, end.Y);







        //        #endregion
        //        //先以主轨为主
        //        // 尝试第一种矩形路径：先水平后垂直（┐或┌形状）
        //        bool xLineOk = true;
        //        //柱子的移除了
        //        // 检查水平线段是否无柱子
        //        for (float p = startX; p <= endX; p++)
        //        {
        //            if (ms.GetMappNodeState(p, start.Y) <= 0)
        //            {
        //                xLineOk = false;
        //                break;
        //            }
        //        }
        //        if (xLineOk)
        //        {
        //            bool yLineOk = true;
        //            for (float p = startY; p <= endY; p++)
        //            {
        //                if (ms.GetMappNodeState(end.X, p) <= 0)
        //                {
        //                    yLineOk = false;
        //                    break;
        //                }
        //            }
        //            if (yLineOk)
        //            {
        //                //移除中间的两个节点
        //                path.RemoveAt(i + 2);
        //                path.RemoveAt(i + 1);
        //                //插入矩形另一个顶点
        //                Node newV = new Node(end.X, start.Y, 1);
        //                path.Insert(i + 1, newV);
        //            }
        //        }
        //        else
        //        {
        //            // 尝试第二种矩形路径：先垂直后水平（┘或└形状）
        //            xLineOk = true;

        //            for (float q = startY; q <= endY; q++)
        //            {
        //                if (ms.GetMappNodeState(start.X, q) <= 0)
        //                {
        //                    xLineOk = false;
        //                    break;
        //                }
        //            }
        //            if (xLineOk)
        //            {
        //                bool yLineOk = true;
        //                for (float p = startX; p <= endX; p++)
        //                {
        //                    if (ms.GetMappNodeState(p, end.Y) <= 0)
        //                    {
        //                        yLineOk = false;
        //                        break;
        //                    }
        //                }
        //                if (yLineOk)
        //                {
        //                    path.RemoveAt(i + 2);
        //                    path.RemoveAt(i + 1);
        //                    Node newV = new Node(start.X, end.Y, 1);
        //                    path.Insert(i + 1, newV);
        //                }
        //            }
        //        }
        //    }

        //    return path;
        //}
        #endregion


        //合并拐点用的  思路是 因为地图里加的邻节点 货位是没有横向的，
        //所以第一回找出的涉及到货位和子轨的肯定都是最短路径的 并且移除了起点和终点货位的货位组 找出的矩形的
        //端点肯定也是一个垂直方向的  
        /// <summary>
        /// 因为现场 主轨道是 横向的 优先走主轨道，所以横向拐点优先合并
        /// 
        /// 空车合并 宽松逻辑  地图中点 垂直方向先走，横向Cell不让合并
        /// </summary>
        /// <param name="path"></param>
        /// <param name="ms"></param>
        /// <returns></returns>
        public List<Node> MergeInflactPoint(List<Node> path, AStarAlgorithmMapp ms)
        {
            for (int i = path.Count() - 4; i >= 0; i--)
            {
                var start = path[i];
                var end = path[i + 3];


                ////新增优化 共线 不进行过度合并
                //Node v1 = path[i + 1] - start;
                //Node v2 = end - path[i + 2];
                //if (CrossXY(v1, v2) == 0)  // 共线
                //    continue;  // 共线点用线段合并，不进行矩形合并


                //起点终点
                if (ms.GetMappNodeState(start.X, start.Y) == MapCellState.Cell ||
                    ms.GetMappNodeState(end.X, end.Y) == MapCellState.Cell)
                    continue;

                //矩形 对∠顶点
                float startX = Math.Min(start.X, end.X);
                float endX = Math.Max(start.X, end.X);
                float startY = Math.Min(start.Y, end.Y);
                float endY = Math.Max(start.Y, end.Y);

                // 优先尝试垂直方向合并（┘/└形状）
                bool verticalLineOk = true;

                // 检查垂直线段是否无障碍
                for (float q = startY; q <= endY; q++)
                {
                    //WAll 和 none
                    if (ms.GetMappNodeState(start.X, q) <= 0)
                    {
                        verticalLineOk = false;
                        break;
                    }
                }



                if (verticalLineOk)
                {

                    bool horizontalLineOk = true;

                    // 检查水平线段是否无障碍  且无货位
                    for (float p = startX; p <= endX; p++)
                    {
                        //增加货位水平方向限制  思路是出库区域  多大区域开始不合并 
                        //水平不能是货位
                        if (ms.GetMappNodeState(p, end.Y) <= 0 || ms.GetMappNodeState(p, end.Y) == MapCellState.Cell) // 只限制水平移动的货位 && Math.Abs(end.Y - start.Y) > 0
                        {
                            horizontalLineOk = false;
                            break;
                        }
                    }

                    if (horizontalLineOk)
                    {

                        //update KUn 2.0 先判断出合并后的2个点 是不是同向
                        var startF = path[i];
                        var startL = path[i + 3];

                        //Update KUn 2.0 判断垂直方向具备合并条件不
                        var a = ms.GetMappNodeEdge(startF.X, startF.Y);
                        var b = ms.GetMappNodeEdge(startL.X, startL.Y);
                        bool isHorOrVer = false;
                        if (startF.Y == startL.Y)
                        {
                            isHorOrVer = (a & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0 && (b & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0;
                        }
                        else
                        {
                            isHorOrVer = (a & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0 && (b & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0;
                        }
                        //判断是否有垂直方向 GetMappNodeEdge
                        if (isHorOrVer)
                        {
                            var MergeSinglePoint = new Node(start.X, end.Y, 1);
                            var aMergeSinglePoint = ms.GetMappNodeEdge(MergeSinglePoint.X, MergeSinglePoint.Y);
                            bool isHorOrVerM = false;
                            if (MergeSinglePoint.Y == startL.Y)
                            {
                                isHorOrVerM = (aMergeSinglePoint & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0 && (b & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0;
                            }
                            else
                            {
                                isHorOrVerM = (aMergeSinglePoint & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0 && (b & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0;
                            }
                            if (isHorOrVerM)
                            {  // 垂直合并成功
                                path.RemoveAt(i + 2);
                                path.RemoveAt(i + 1);
                                path.Insert(i + 1, new Node(start.X, end.Y, 1));

                            }
                          
                        }

                        //// 垂直合并成功
                        //path.RemoveAt(i + 2);
                        //path.RemoveAt(i + 1);
                        //path.Insert(i + 1, new Node(start.X, end.Y, 1));
                    }
                }
                else
                {
                    // 尝试水平方向合并（┐/┌形状）
                    bool horizontalLineOk = true;

                    // 检查水平线段是否无障碍
                    for (float p = startX; p <= endX; p++)
                    {
                        //增加货位水平方向限制  // 只限制水平移动的货位  &&Math.Abs(end.X - start.X) > 0
                        if (ms.GetMappNodeState(p, start.Y) <= 0 || ms.GetMappNodeState(p, start.Y) == MapCellState.Cell)

                        {
                            horizontalLineOk = false;
                            break;
                        }
                    }

                    if (horizontalLineOk)
                    {
                        bool innerVerticalLineOk = true;

                        // 检查垂直线段是否无障碍
                        for (float p = startY; p <= endY; p++)
                        {
                            if (ms.GetMappNodeState(end.X, p) <= 0)
                            {
                                innerVerticalLineOk = false;
                                break;
                            }
                        }

                        if (innerVerticalLineOk)
                        {
                            //update KUn 2.0 先判断出合并后的2个点 是不是同向
                            var startF = path[i];
                            var startL = path[i + 3];

                            //Update KUn 2.0 判断垂直方向具备合并条件不
                            var a = ms.GetMappNodeEdge(startF.X, startF.Y);
                            var b = ms.GetMappNodeEdge(startL.X, startL.Y);
                            bool isHorOrVer = false;
                            if (startF.Y == startL.Y)
                            {
                                isHorOrVer = (a & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0 && (b & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0;
                            }
                            else
                            {
                                isHorOrVer = (a & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0 && (b & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0;
                            }
                            //判断是否有垂直方向 GetMappNodeEdge
                            if (isHorOrVer)
                            {
                                var MergeSinglePoint = new Node(end.X, start.Y, 1);
                                var aMergeSinglePoint = ms.GetMappNodeEdge(MergeSinglePoint.X, MergeSinglePoint.Y);
                                bool isHorOrVerM = false;
                                if (MergeSinglePoint.Y == startL.Y)
                                {
                                    isHorOrVerM = (aMergeSinglePoint & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0 && (b & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0;
                                }
                                else
                                {
                                    isHorOrVerM = (aMergeSinglePoint & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0 && (b & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0;
                                }

                                if (isHorOrVerM)
                                {
                                    // 水平合并成功
                                    path.RemoveAt(i + 2);
                                    path.RemoveAt(i + 1);
                                    path.Insert(i + 1, new Node(end.X, start.Y, 1));
                                }

                                
                            }

                            //// 水平合并成功
                            //path.RemoveAt(i + 2);
                            //path.RemoveAt(i + 1);
                            //path.Insert(i + 1, new Node(end.X, start.Y, 1));
                        }
                    }
                }
            }

            return path;
        }


        #region 载货情况 有货必须走Road  X,Y都这样，X方向不能走货位
        /// <summary>
        /// 载货情况 有货必须走Road  X,Y都这样，X方向不能走货位
        /// 根据当前地图的
        /// Update KUn 3.0 垂直方向必须是路  载货得
        /// </summary>
        /// <param name="path"></param>
        /// <param name="ms"></param>
        /// <returns></returns>
        public List<Node> MergeInflactPointMustRoad(List<Node> path, AStarAlgorithmMapp ms)
        {
            for (int i = path.Count() - 4; i >= 0; i--)
            {
                var start = path[i];
                var end = path[i + 3];

                // 跳过包含货位的线段
                if (HasCellInSegment(start, end, ms))
                    continue;

                // 尝试垂直合并（优先走Road）
                bool verticalMergeOk = TryVerticalMerge(path, i, ms);
                if (verticalMergeOk)
                    continue;

                // 尝试水平合并（X方向禁止Cell）
                bool horizontalMergeOk = TryHorizontalMerge(path, i, ms);
                if (horizontalMergeOk)
                    continue;
            }

            return path;
        }

        /// <summary>
        /// 仅检查X方向（水平线段）是否包含货位 X方向严格禁止
        /// Y方向（垂直线段）的货位不检查（允许通过）
        /// </summary>
        /// <param name="start"></param>
        /// <param name="end"></param>
        /// <param name="ms"></param>
        /// <returns></returns>
        private bool HasCellInSegment(Node start, Node end, AStarAlgorithmMapp ms)
        {
            //// 检查线段上是否包含货位
            //if (start.X == end.X) // 垂直线段
            //{
            //    float minY = Math.Min(start.Y, end.Y);
            //    float maxY = Math.Max(start.Y, end.Y);
            //    for (float y = minY; y <= maxY; y++)
            //    {
            //        if (ms.GetMappNodeState(start.X, y) == MapCellState.Cell)
            //            return true;
            //    }
            //}
            //else // 水平线段
            //{
            //    float minX = Math.Min(start.X, end.X);
            //    float maxX = Math.Max(start.X, end.X);
            //    for (float x = minX; x <= maxX; x++)
            //    {
            //        if (ms.GetMappNodeState(x, start.Y) == MapCellState.Cell)
            //            return true;
            //    }
            //}

            //垂直方向不限制了 
            // 仅水平线段（X方向）需要检查货位
            if (start.X != end.X) // 水平线段判定
            {
                float minX = Math.Min(start.X, end.X);
                float maxX = Math.Max(start.X, end.X);
                for (float x = minX; x <= maxX; x++)
                {
                    // X方向只要有货位就禁止合并
                    if (ms.GetMappNodeState(x, start.Y) == MapCellState.Cell)
                        return true;
                }
            }
            else
            {
                // 垂直线段（Y方向）
                float minY = Math.Min(start.Y, end.Y);
                float maxY = Math.Max(start.Y, end.Y);
                for (float y = minY; y <= maxY; y++)
                {
                    var state = ms.GetMappNodeState(start.X, y);
                    // 仅允许Cell和Road，其他状态（如Wall、None）均视为非法
                    if (state != MapCellState.Cell && state != MapCellState.Rode)
                    {
                        return true; // Y方向存在非法状态，返回true
                    }
                }
            }
            // 垂直线段（Y方向）允许货位，直接返回false

            return false;
        }
        /// <summary>
        /// Update KUn 2.0  垂直合并时候要检测 X 方向 对应的方向是不是联通的
        /// </summary>
        /// <param name="path"></param>
        /// <param name="i"></param>
        /// <param name="ms"></param>
        /// <returns></returns>
        private bool TryVerticalMerge(List<Node> path, int i, AStarAlgorithmMapp ms)
        {

            var start = path[i];
            var end = path[i + 3];

            float startX = start.X;
            float endY = end.Y;

            // 检查垂直方向是否全是Road
            bool verticalRoad = true;
            float minY = Math.Min(start.Y, end.Y);
            float maxY = Math.Max(start.Y, end.Y);
            for (float y = minY; y <= maxY; y++)
            {
                //if (ms.GetMappNodeState(startX, y) != MapCellState.Rode)
                //{
                //    verticalRoad = false;
                //    break;
                //}
                ////垂直方向增加路和货位
                var state = ms.GetMappNodeState(startX, y);
                //// 除了Road和Cell之外的状态（如障碍物）都视为无效 && state != MapCellState.Cell
                //if (state != MapCellState.Rode )
                //{
                //    verticalRoad = false;
                //    break;
                //}

                // 原代码只判断 state != MapCellState.Rode，现在改为细分
                if (state == MapCellState.Rode)
                    continue;
                if (state == MapCellState.Cell)   
                {
                    // 如果是货位，检查是否有货
                    if (ms.GetGoodsState((int)startX, (int)y))
                    {
                        verticalRoad = false;   // 有货，禁止合并
                        break;
                    }
                   
                    continue;
                }
                else
                {
                    verticalRoad = false;   // 既不是Road也不是Cell（如Wall），禁止
                    break;
                }
            }

            if (!verticalRoad)
                return false;

            // 检查水平方向是否全是Road（X方向禁止Cell）
            bool horizontalRoad = true;
            float minX = Math.Min(start.X, end.X);
            float maxX = Math.Max(start.X, end.X);
            for (float x = minX; x <= maxX; x++)
            {
                if (ms.GetMappNodeState(x, endY) != MapCellState.Rode)
                {
                    horizontalRoad = false;
                    break;
                }

              
            }

            if (horizontalRoad)
            {

                //update KUn 2.0 先判断出合并后的2个点 是不是同向
                var startF = path[i];
                var startL = path[i + 3];

                //Update KUn 2.0 判断垂直方向具备合并条件不
                var a = ms.GetMappNodeEdge(startF.X, startF.Y);
                var b = ms.GetMappNodeEdge(startL.X, startL.Y);

                bool isHorOrVer =false;

                //判断合并后的点  是X  还是Y
                if (startF.Y == startL.Y)
                {
                    isHorOrVer = (a & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0 && (b & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0;
                }
                else
                {
                    isHorOrVer = (a & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0 && (b & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0;
                }

                //不包含 水平 & 为 0
                //bool isHorizontal = (a & (MapEdgeDirect.U | MapEdgeDirect.D)) == 0;
                //判断是否有垂直方向 GetMappNodeEdge
                if (isHorOrVer)
                {
                    var MergeSinglePoint = new Node(startX, endY, 1);
                    var aMergeSinglePoint = ms.GetMappNodeEdge(MergeSinglePoint.X, MergeSinglePoint.Y);
                    bool isHorOrVerM = false;
                    if (MergeSinglePoint.Y == startL.Y)
                    {
                        isHorOrVerM = (aMergeSinglePoint & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0 && (b & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0;
                    }
                    else
                    {
                        isHorOrVerM = (aMergeSinglePoint & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0 && (b & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0;
                    }
                    if (isHorOrVerM)
                    {
                        // 执行垂直合并
                        path.RemoveAt(i + 2);
                        path.RemoveAt(i + 1);
                        path.Insert(i + 1, new Node(startX, endY, 1));
                        return true;
                    }
                  
                }
            }

            return false;
        }

        private bool TryHorizontalMerge(List<Node> path, int i, AStarAlgorithmMapp ms)
        {
            var start = path[i];
            var end = path[i + 3];

         

            float endX = end.X;
            float startY = start.Y;

            // 检查水平方向是否全是Road（X方向禁止Cell）
            bool horizontalRoad = true;
            float minX = Math.Min(start.X, end.X);
            float maxX = Math.Max(start.X, end.X);
            for (float x = minX; x <= maxX; x++)
            {
                if (ms.GetMappNodeState(x, startY) != MapCellState.Rode)
                {
                    horizontalRoad = false;
                    break;
                }
            }

            if (!horizontalRoad)
                return false;

            // 检查垂直方向是否全是Road或Cell（Y方向允许Cell）
            bool verticalValid = true;
            float minY = Math.Min(start.Y, end.Y);
            float maxY = Math.Max(start.Y, end.Y);
            for (float y = minY; y <= maxY; y++)
            {
                var state = ms.GetMappNodeState(endX, y);
                if (state != MapCellState.Rode && state != MapCellState.Cell)
                {
                    verticalValid = false;
                    break;
                }
            }

            if (verticalValid)
            {
                //update KUn 2.0 先判断出合并后的2个点 是不是同向
                var startF = path[i];
                var startL = path[i+3];

                //Update KUn 2.0 判断垂直方向具备合并条件不
                var a = ms.GetMappNodeEdge(startF.X, startF.Y);
                var b = ms.GetMappNodeEdge(startL.X, startL.Y);
                bool isHorOrVer = false;
                if (startF.Y == startL.Y)
                {
                    isHorOrVer = (a & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0 && (b & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0;
                }
                else
                {
                    isHorOrVer = (a & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0 && (b & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0;
                }
                //判断是否有垂直方向 GetMappNodeEdge
                if (isHorOrVer)
                {
                    var MergeSinglePoint = new Node(endX, startY, 1);
                    var aMergeSinglePoint = ms.GetMappNodeEdge(MergeSinglePoint.X, MergeSinglePoint.Y);
                    bool isHorOrVerM = false;
                    if (MergeSinglePoint.Y == startL.Y)
                    {
                        isHorOrVerM = (aMergeSinglePoint & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0 && (b & (MapEdgeDirect.R | MapEdgeDirect.L)) != 0;
                    }
                    else
                    {
                        isHorOrVerM = (aMergeSinglePoint & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0 && (b & (MapEdgeDirect.U | MapEdgeDirect.D)) != 0;
                    }

                    if (isHorOrVerM)
                    {
                        // 执行水平合并
                        path.RemoveAt(i + 2);
                        path.RemoveAt(i + 1);
                        path.Insert(i + 1, new Node(endX, startY, 1));
                        return true;
                    }
                   
                }

            }

            return false;
        }

        #endregion







        //public List<Node> MergeInflactPointMustRoad(List<Node> path, AStarAlgorithmMapp ms)
        //{
        //    for (int i = path.Count - 4; i >= 0; i--)
        //    {
        //        var start = path[i];
        //        var end = path[i + 3];

        //        // 跳过起点或终点是货位的情况（避免从货位直接合并）
        //        if (ms.GetMappNodeState(start.X, start.Y) == MapCellState.Cell ||
        //            ms.GetMappNodeState(end.X, end.Y) == MapCellState.Cell)
        //            continue;

        //        float startX = Math.Min(start.X, end.X);
        //        float endX = Math.Max(start.X, end.X);
        //        float startY = Math.Min(start.Y, end.Y);
        //        float endY = Math.Max(start.Y, end.Y);

        //        // 垂直方向分层检查：先查Rode，再查Cell
        //        bool verticalLineOk = false;

        //        // 第一步：优先检查是否全为Rode（道路）
        //        bool isAllRode = true;
        //        for (float q = startY; q <= endY; q++)
        //        {
        //            // 只要有一个点不是Rode，就不满足全道路
        //            if (ms.GetMappNodeState(start.X, q) != MapCellState.Rode)
        //            {
        //                isAllRode = false;
        //                break;
        //            }
        //        }
        //        if (isAllRode)
        //        {
        //            verticalLineOk = true; // 全是道路，允许垂直合并
        //        }
        //        else
        //        {
        //            // 第二步：若没有全为Rode，检查是否全为Cell（货位）
        //            bool isAllCell = true;
        //            for (float q = startY; q <= endY; q++)
        //            {
        //                // 只要有一个点不是Cell，就不满足全货位
        //                if (ms.GetMappNodeState(start.X, q) != MapCellState.Cell)
        //                {
        //                    isAllCell = false;
        //                    break;
        //                }
        //            }
        //            // 只有全是Cell时，才允许垂直合并（此时无Rode，符合“没有Rode才走Cell”）
        //            verticalLineOk = isAllCell;
        //        }

        //        // 垂直方向可行（全Rode或全Cell），继续检查水平线段
        //        if (verticalLineOk)
        //        {
        //            bool horizontalLineOk = true;
        //            for (float p = startX; p <= endX; p++)
        //            {
        //                // 水平方向检查：避免障碍物和非法状态（保持原有逻辑）
        //                if (ms.GetMappNodeState(p, end.Y) <= 0 ||
        //                    (ms.GetMappNodeState(p, end.Y) == MapCellState.Cell && Math.Abs(end.X - start.X) > 0))
        //                {
        //                    horizontalLineOk = false;
        //                    break;
        //                }
        //            }

        //            if (horizontalLineOk)
        //            {
        //                // 垂直合并（优先Rode，其次Cell）
        //                path.RemoveAt(i + 2);
        //                path.RemoveAt(i + 1);
        //                path.Insert(i + 1, new Node(start.X, end.Y, 1));
        //            }
        //        }
        //        else
        //        {
        //            // 垂直方向不可行（既非全Rode也非全Cell），fallback到水平方向合并
        //            bool horizontalLineOk = true;
        //            for (float p = startX; p <= endX; p++)
        //            {
        //                if (ms.GetMappNodeState(p, start.Y) <= 0 ||
        //                    (ms.GetMappNodeState(p, start.Y) == MapCellState.Cell && Math.Abs(end.X - start.X) > 0))
        //                {
        //                    horizontalLineOk = false;
        //                    break;
        //                }
        //            }

        //            if (horizontalLineOk)
        //            {
        //                bool innerVerticalLineOk = true;
        //                for (float p = startY; p <= endY; p++)
        //                {
        //                    if (ms.GetMappNodeState(end.X, p) <= 0)
        //                    {
        //                        innerVerticalLineOk = false;
        //                        break;
        //                    }
        //                }

        //                if (innerVerticalLineOk)
        //                {
        //                    path.RemoveAt(i + 2);
        //                    path.RemoveAt(i + 1);
        //                    path.Insert(i + 1, new Node(end.X, start.Y, 1));
        //                }
        //            }
        //        }
        //    }

        //    return path;
        //}







        //写一个移除中间点只留下拐点  1.选车时候用这了  
        /// <summary>
        ///  合并拐点机制
        /// </summary>
        /// <param name="path"></param>
        /// <param name="ms"></param>
        /// <returns></returns>
        //public List<Node> Floyd1(List<Node> path, AStarAlgorithmMapp ms, bool FullOrEmpty)
        //{
        //    if (path == null)
        //    {
        //        return path;
        //    }

        //    int len = path.Count();
        //    //去除中间点 
        //    path = RemoveMiddleNode(path);

        //    //合并拐点   （选车时候 需要省略不）
        //    //因为当前地图 合并一遍不够  所以就来了2遍
        //    //合并拐点  合并的都是子轨和母轨
        //    //测试了长路径 > 100 的需要迭代 3- 5次
        //    //<100 的2次足够了
        //    if (FullOrEmpty)
        //    {
        //        path = MergeInflactPoint(path, ms);
        //        if (path.Count() > 2)
        //        {
        //            path = MergeInflactPoint(path, ms);
        //        }

        //    }
        //    else
        //    {
        //        //非空车的严格检验
        //        //矩形合并   带货不保留源路径
        //        path = MergeInflactPointMustRoad(path, ms);
        //        if (path.Count() > 2)
        //        {
        //            path = MergeInflactPointMustRoad(path, ms);
        //        }

        //    }
        //    //来两遍  
        //    path = RemoveMiddleNode(path);



        //    return path;
        //}

        // 反复计算拐点
        List<Node> RemoveMiddleNodeUntilStable(List<Node> path)
        {
            if (path == null || path.Count <= 2)
            {
                return path;
            }
            int oldCount;
            do
            {

                oldCount = path.Count;
                path = RemoveMiddleNode(path);
            } while (path.Count > 2 && path.Count < oldCount);
            return path;

        }













        public List<Node> Floyd1(List<Node> path, AStarAlgorithmMapp ms, bool FullOrEmpty, Dictionary<string, int> locker)
        {
            if (path == null || path.Count < 3) return path;

            // 先清除共线点
            //path = RemoveMiddleNode(path);
            //Update KUn 4.0 升级
            path = RemoveMiddleNodeUntilStable(path);

            bool allowCellWithGoods = FullOrEmpty; // true=空车，false=非空车

            bool changed = true;
            //Update KUn 4.0 宁德LJ3 因为门的问题特殊设计
            //if (FullOrEmpty)
            //{
            //    while (changed && path.Count > 2)
            //    {
            //        int oldCount = path.Count;
            //        path = MergeByLShape(path, ms, allowCellWithGoods, locker);
            //        //path = RemoveMiddleNode(path); // 合并后可能产生共线点（例如L形的一条边长度为0）
            //        path = RemoveMiddleNodeUntilStable(path);
            //        changed = (path.Count < oldCount);
            //    }

            //}
            //else
            //{
            //    path = RemoveMiddleNode(path);
            //}

            return path;
        }





        /// <summary>
        /// 转角点 corner 本身如果是 Cell，它在水平段检查中会被发现（因为水平段上任何 Cell 都非法），因此这种 L 形自动被拒绝“Cell 不能水平经过”的约束
        /// </summary>
        /// <param name="a"></param>
        /// <param name="corner"></param>
        /// <param name="b"></param>
        /// <param name="ms"></param>
        /// <param name="allowCellWithGoods"></param>
        /// <returns></returns>
        bool IsLShapeClear(Node a, Node corner, Node b, AStarAlgorithmMapp ms, bool allowCellWithGoods)
        {
            // 水平段 a -> corner
            if (!IsSegmentClear(a, corner, ms, allowCellWithGoods))
                return false;
            // 垂直段 corner -> b
            if (!IsSegmentClear(corner, b, ms, allowCellWithGoods))
                return false;
            return true;
        }


         bool IsSegementDirectionAllowed(Node p1, Node p2, AStarAlgorithmMapp ms)
        {

            int x = (int)p1.X, y = (int)p2.Y;
            int x2 = (int)p2.X, y2 = (int)p2.Y;
            int dx = Math.Sign(x2 - x);
            int dy = Math.Sign(y2 - y);
            if (dx != 0 && dy != 0)
            {
                return false;
            }
            while (x != x2 || y != y2)
            {
                var edge = ms.GetMappNodeEdge(x, y);
                if (dx > 0 && (edge & MapEdgeDirect.R) == 0)
                {
                    return false;
                }
                if (dx < 0 && (edge & MapEdgeDirect.L) == 0)
                {
                    return false;
                }
                if (dy > 0 && (edge & MapEdgeDirect.U) == 0)
                {
                    return false;
                }
                if (dy < 0 && (edge & MapEdgeDirect.D) == 0)
                {
                    return false;
                }

                x += dx;
                y += dy;
                var state = ms.GetMappNodeState(x, y);
                if (state == MapCellState.None || state == MapCellState.Wall)
                {
                    return true;
                }
               
            }
            return true;
        }



        /// <summary>
        /// 检查水平或垂直线段是否合法
        /// </summary>
        /// <param name="allowCellWithGoods">true=空车（垂直方向允许有货的Cell），false=非空车（垂直方向禁止有货的Cell）</param>
        bool IsSegmentClear(Node p1, Node p2, AStarAlgorithmMapp ms, bool allowCellWithGoods)
        {
            if (!IsSegementDirectionAllowed(p1,p2,ms))
            {
                return false;

            }


            // 只支持水平或垂直线段
            if (p1.X == p2.X) // 垂直线段
            {
                int x = (int)p1.X;
                int yMin = (int)Math.Min(p1.Y, p2.Y);
                int yMax = (int)Math.Max(p1.Y, p2.Y);
                if (yMin == yMax)
                {
                    return false;
                }
                        
                for (int y = yMin; y <= yMax; y++)
                {
                    // 跳过起点终点（它们已经 A* 验证过）
                    if ((x == (int)p1.X && y == (int)p1.Y) || (x == (int)p2.X && y == (int)p2.Y))
                        continue;
                  
                    var state = ms.GetMappNodeState(x, y);
                    if (state == MapCellState.Rode)
                        continue;
                    if (state == MapCellState.Cell)
                    {
                        // 垂直方向：空车允许任何Cell，非空车禁止有货的Cell
                        if (!allowCellWithGoods && ms.GetGoodsState(x, y))
                            return false;
                        continue;
                    }
                    return false; // 墙壁等不可走
                }
                return true;
            }
            else if (p1.Y == p2.Y) // 水平线段
            {
                int y = (int)p1.Y;
                int xMin = (int)Math.Min(p1.X, p2.X);
                int xMax = (int)Math.Max(p1.X, p2.X);
                if (Math.Abs(xMax -xMin)<=1)
                {
                    return false;
                }
                else
                {
                    for (int x = xMin; x <= xMax; x++)
                    {
                        if ((x == (int)p1.X && y == (int)p1.Y) || (x == (int)p2.X && y == (int)p2.Y))
                            continue;

                        var state = ms.GetMappNodeState(x, y);
                        // 水平方向：任何Cell（无论有货无货）都不允许
                        if (state == MapCellState.Cell)
                            return false;
                        if (state != MapCellState.Rode)
                            return false;
                    }

                    return true;

                }



            }
            else
            {
                return false; // 非水平非垂直线段，不应调用
            }
        }

        /// <summary>
        /// 贪婪双指针合并（一次合并多个点）
        ///  true:空车（垂直方向允许有货的货位）; false:非空车（垂直方向禁止有货的货位）
        /// </summary>
        /// <param name="path"></param>
        /// <param name="ms"></param>
        /// <param name="allowCellWithGoods"></param>
        /// <returns></returns>
        List<Node> MergeByLShape(List<Node> path, AStarAlgorithmMapp ms, bool allowCellWithGoods, Dictionary<string, int> locker)
        {
            // 如果路径点数少于3，无法进行L形合并（至少需要起点、拐点、终点），直接返回原路径
            if (path.Count < 3) return path;

            int i = 0;
            int logCountint = path.Count;
            while (i < path.Count - 2 )
            {

                // merged 标志位，记录本轮循环中是否成功进行了合并
                bool merged = false;

                // 收集当前起点 i 能到达的所有合法 (j, corner, cost)  新增权重
                var candidates = new List<(int j, Node corner, int cost)>();

                // 内层循环：从路径末尾向前寻找最远的点 j，使得 path[i] 能通过L形直接连接到 path[j]
                // j 至少要比 i 大2（即至少跳过中间一个点）
                // 从最远点开始尝试
                //for (int j = path.Count - 1; j >= i + 2; j--)
                for (int j = path.Count - 1; j >= i + 3; j--)
                {
                    // 起点 a = path[i]
                    Node a = path[i];
                    // 终点 b = path[j]
                    Node b = path[j];

                    // 两个可能的 L 形转角
                    // 第一种L形转角：先水平后垂直
                    // 转角点坐标为 (b.X, a.Y) —— 水平走到 b 的 X 坐标，再垂直走到 b 的 Y 坐标
                    Node cornerHorVer = new Node(b.X, a.Y, 1); // 先水平后垂直

                    //校验合并的拐点存在不
                    if (IsPointValid(cornerHorVer, ms))
                    {
                        (bool ok1, int cost1) = CheckLShapeWithCost(a, cornerHorVer, b, ms, allowCellWithGoods, locker);
                        if (ok1)
                        {
                            candidates.Add((j, cornerHorVer, cost1));
                        }
                    }



                    // 第二种L形转角：先垂直后水平
                    // 转角点坐标为 (a.X, b.Y) —— 垂直走到 b 的 Y 坐标，再水平走到 b 的 X 坐标
                    Node cornerVerHor = new Node(a.X, b.Y, 1); // 先垂直后水平

                    if (IsPointValid(cornerVerHor, ms))
                    {
                        (bool ok2, int cost2) = CheckLShapeWithCost(a, cornerVerHor, b, ms, allowCellWithGoods, locker);
                        if (ok2)
                        {
                            candidates.Add((j, cornerVerHor, cost2));
                        }
                    }

                    // 检查第一种L形（先水平后垂直）是否合法
                    //if (IsLShapeClear(a, cornerHorVer, b, ms, allowCellWithGoods))
                    //{
                    //    // 移除 i+1 到 j-1 的所有点，插入转角点
                    //    // 合法：删除从 i+1 到 j-1 的所有中间节点（共 j-i-1 个）
                    //    path.RemoveRange(i + 1, j - i - 1);
                    //    // 在 i+1 位置插入转角点 cornerHorVer，这样路径变成 a -> cornerHorVer -> b
                    //    path.Insert(i + 1, cornerHorVer);
                    //    merged = true;
                    //    break;
                    //}

                    //// 如果第一种不合法，检查第二种L形（先垂直后水平）
                    //if (IsLShapeClear(a, cornerVerHor, b, ms, allowCellWithGoods))
                    //{
                    //    path.RemoveRange(i + 1, j - i - 1);
                    //    path.Insert(i + 1, cornerVerHor);
                    //    merged = true;
                    //    break;
                    //}





                }
                if (candidates.Count > 0)
                {
                    // 选择代价最小的候选；若代价相同，选择 j 最大（跳得最远）的
                    var best = candidates
                        .OrderBy(c => c.cost)
                        .ThenByDescending(c => c.j)
                        .First();

                    // 执行合并：删除 i+1 到 best.j-1 的所有点，插入 best.corner
                    path.RemoveRange(i + 1, best.j - i - 1);
                    path.Insert(i + 1, best.corner);
                    merged = true;
                    if (best.j == i + 2)
                    {
                        i++;  
                    }
                    continue;
                    // 合并后不移动 i，继续尝试从同一起点合并更远的点
                }
                else
                {
                    i++;
                }

               



                //if (merged)
                //    // 保持 i 不变，继续尝试从同一个起点 i 出发，看能否与更远的点合并
                //    // （因为插入转角点后，新的路径可能允许跳得更远）
                //    continue; // 保持 i，尝试与新的下一个点继续合并
                //else
                //    i++;
            }
            return path;
        }






        /// <summary>
        /// 检查 L 形 (a -> corner -> b) 是否合法，并返回总锁定代价
        /// </summary>
        private (bool ok, int cost) CheckLShapeWithCost(Node a, Node corner, Node b, AStarAlgorithmMapp ms, bool allowCellWithGoods, Dictionary<string, int> locker)
        {
            
           
            // 合法性检查（水平段和垂直段都要通过）
            if (!IsSegmentClear(a, corner, ms, allowCellWithGoods)) return (false, 0);
            if (!IsSegmentClear(corner, b, ms, allowCellWithGoods)) return (false, 0);

            // 计算代价 = 水平段代价 + 垂直段代价
            int cost = GetSegmentLockCost(a, corner, ms, locker) + GetSegmentLockCost(corner, b, ms, locker);
            return (true, cost);
        }



      




        /// <summary>
        /// 校验当前点位地图中有没有
        /// </summary>
        /// <param name="corner"></param>
        /// <param name="ms"></param>
        /// <returns></returns>
        private bool IsPointValid(Node corner, AStarAlgorithmMapp ms)
        {
            if (ms.GetMappNodeState(corner)!= MapCellState.Rode && ms.GetMappNodeState(corner) != MapCellState.Cell)
            {
                return false;
            }
            return true;
        }



        /// <summary>
        /// 计算线段 p1->p2 上所有货位的锁定次数总和（水平段恒为0）
        /// </summary>
        private int GetSegmentLockCost(Node p1, Node p2, AStarAlgorithmMapp ms, Dictionary<string, int> locker)
        {
            //// 水平线段：根据业务规则，水平方向不允许任何 Cell，因此代价为 0
            //if (p1.Y == p2.Y) return 0;
             //locker = new Dictionary<string, int> { { "02-35-24", 1 } };
            if (locker == null || locker?.Count==0|| locker?.Keys.First() ==null )
            {
                return 0;
            }
            string zStr = locker.Keys.First()[0..2];
            int cost = 0;

            // 水平线段
            if (p1.Y == p2.Y)
            {
                int y = (int)p1.Y;
                int xMin = (int)Math.Min(p1.X, p2.X);
                int xMax = (int)Math.Max(p1.X, p2.X);
                for (int x = xMin; x <= xMax; x++)
                {
                    // 跳过端点（避免重复计数）
                    if ((x == (int)p1.X && y == (int)p1.Y) || (x == (int)p2.X && y == (int)p2.Y))
                        continue;
                    string gridCode = $"{zStr:D2}-{x:D2}-{y:D2}"; ;
                    if (locker.TryGetValue(gridCode, out int count))
                    {
                        cost += count;
                    }
                       
                }
            }else if(p1.X == p2.X)// 垂直线段
            {
                int x = (int)p1.X;
                int yMin = (int)Math.Min(p1.Y, p2.Y);
                int yMax = (int)Math.Max(p1.Y, p2.Y);
               
                for (int y = yMin; y <= yMax; y++)
                {
                    // 跳过端点（端点在原路径中已计数，避免重复）
                    if ((x == (int)p1.X && y == (int)p1.Y) || (x == (int)p2.X && y == (int)p2.Y))
                        continue;
                    if (ms.GetMappNodeState(x, y) == MapCellState.Cell)
                    {
                        string cellCode = $"{zStr:D2}-{x:D2}-{y:D2}";
                        if (locker.TryGetValue(cellCode, out int count))
                            cost += count;
                    }
                }
                return cost;
            }

            return 0; // 非水平非垂直线段，不应发生
        }


    }
}

