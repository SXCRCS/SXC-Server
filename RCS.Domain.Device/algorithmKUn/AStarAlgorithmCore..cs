using Kean.Domain.Device.Commands;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static Mysqlx.Expect.Open.Types.Condition.Types;

namespace Kean.Domain.Device.algorithmKUn
{
    public partial class Algorithm
        (ILogger<Algorithm> _logger)
    {

        #region  测试稳定版本
        //通过邻节点一个个找到终点  然后回溯回去
        /// <summary>
        /// 回溯算法  可升级 跳点JSP 算法
        /// </summary>
        /// <param name="start"></param>
        /// <param name="goal"></param>
        /// <returns></returns>
        public List<AStarNode> AStarSearch(AStarNode start, AStarNode goal)
        {
            List<AStarNode> openList = new List<AStarNode>();
            List<AStarNode> closeList = new List<AStarNode>();
            start.GScore = 0.0;
            //开放列表 kkkkk~~~~~~~~
            openList.Add(start);
            while (openList.Count() > 0)
            {
                //(先排序)从openList中选取优先级最高的节点
                //地图中所有可用点的排序
                //a.FScore < b.FScore compareTo 方法返回一个负数  一般为-1   X 应该在Y 前面
                //a.FScore = b.FScore CompareTo 方法返回0  表明 x 和 Y顺序可以随意
                //a.FScore > b.FScore CompareTo 方法返回 1 表明X 因该在Y 后面
                openList.Sort((AStarNode a, AStarNode b) => a.FScore.CompareTo(b.FScore));
                //开始点    从排序后的 openList 里取出 FScore 最小的节点，将其赋值给 aStarSearchNode
                //取出的是一行数据
                AStarNode aStarSearchNode = openList[0];
                //检查选取的节点aStarSearchNode  是否是目标节点 ，若是目标节点，就意味着找到从起点到目标节点的路径   接下来就进行回溯路径 
                //_logger.LogDebug($"算法回溯{aStarSearchNode.X}.{aStarSearchNode.Y}");
                if (aStarSearchNode == goal)
                {
                   
                    //如果节点为终点，则从终点开始逐步追踪parent节点，一直达到起点；
                    //定义上一节点是父节点   每次生成扩展的下一节点的时候，新生成的节点将当前节点设置为自己的父节点
                    //route 列表 用于存储回溯得到的路径节点
                    List<AStarNode> route = new List<AStarNode>();
                    while (aStarSearchNode != null)
                    {
                        route.Add(aStarSearchNode);
                        aStarSearchNode = aStarSearchNode.Parent;
                    }

                    route.Reverse();
                    return route;
                }

                //如果节点n不是终点,将节点n从openList中删除，并加入closeList中
                openList.Remove(aStarSearchNode);
                //关闭列表
                closeList.Add(aStarSearchNode);
                //遍历节点n所有的邻近节点
                List<AStarNode> neighbors = aStarSearchNode.Neighbors;
                foreach (AStarNode item in neighbors)
                {
                  
                    //选出最优节点增加到 开放列表
                    //如果邻近节点item不在closeList中
                    if (!closeList.Contains(item))
                    {
                        //aStarSearchNode.GScore：当前节点从起点到自身的实际代价。
                        //aStarSearchNode.GetCost(item)：从当前节点到邻近节点 item 的移动代价。
                        //num 表示从起点经过当前节点到邻近节点 item 的新的实际代价
                        //从起点经过当前节点到达邻节点item的预估实际代价
                        double num = aStarSearchNode.GScore + aStarSearchNode.GetCost(item);
                        if (!openList.Contains(item))
                        {
                            //_logger.LogDebug($"算法{item.X}.{item.Y}");
                            //如果邻近节点item也不在openList中,加入openList中
                            //开放列表不包含当前邻节点   给添加进去
                            openList.Add(item);
                        }
                        else if (num >= item.GScore)//当前路径到达邻节点的代价和 该邻节点的现有代价
                        {
                            continue;
                        }
                        //设置节点item的parent为节点aStarSearchNode
                        //父节点的作用是通过回溯节点的方式找到起点到目标节点的完整路径
                        item.Parent = aStarSearchNode;
                        //计算节点item的优先级  是从起点到当前节点的代价 
                        item.GScore = num;
                        item.Heuristic = item.GetHeuristic(goal);
                        item.FScore = item.GScore + item.Heuristic;
                    }
                }
            }

            return null;
        }

        #endregion



        /// <summary>
        /// 正常稳定版本  Update KUn 3.0  
        /// </summary>
        /// <param name="start"></param>
        /// <param name="goal"></param>
        /// <param name="locker"></param>
        /// <returns></returns>
        public List<AStarNode> AStarSearch(AStarNode start, AStarNode goal, Dictionary<string, int> locker)
        {
            List<AStarNode> openList = new List<AStarNode>();
            List<AStarNode> closeList = new List<AStarNode>();
            start.GScore = 0.0;
            openList.Add(start);

            while (openList.Count() > 0)
            {
                openList.Sort((AStarNode a, AStarNode b) => a.FScore.CompareTo(b.FScore));
                AStarNode aStarSearchNode = openList[0];

                //_logger.LogDebug($"算法回溯{aStarSearchNode.X}.{aStarSearchNode.Y}");
                if (aStarSearchNode == goal)
                {
                    List<AStarNode> route = new List<AStarNode>();
                    while (aStarSearchNode != null)
                    {
                        route.Add(aStarSearchNode);
                        aStarSearchNode = aStarSearchNode.Parent;
                    }

                    route.Reverse();
                    return route;
                }

                openList.Remove(aStarSearchNode);
                closeList.Add(aStarSearchNode);

                List<AStarNode> neighbors = aStarSearchNode.Neighbors;
                foreach (AStarNode item in neighbors)
                {
                    // 跳过自身节点（防止自己到自己的移动）
                    if (item.Equals(aStarSearchNode))
                        continue;

                    if (!closeList.Contains(item))
                    {
                        // 获取基础移动成本
                        double baseCost = aStarSearchNode.GetCost(item);

                        // 计算拥堵权重
                        //int congestionWeight = locker switch
                        //{
                        //    { Count: > 0 } => locker.TryGetValue(
                        //        $"{locker.First().Key[..2]}-{item.X}-{item.Y}",
                        //        out int value)
                        //            ? value
                        //            : 0,
                        //    _ => 0
                        //};



                        int congestionWeight = 0;
                        // 先判断locker是否不为空且包含元素
                        //if (locker != null && locker.Count() > 0)
                        //{
                        //    // 获取locker中第一个键的前两位字符（如"01-22-12"取"01"）
                        //    string prefix = locker.First().Key.Substring(0, 2);
                        //    // 拼接要查询的键（格式：前缀-X-Y）
                        //    string key = $"{prefix}-{item.X}-{item.Y}";
                        //    // 尝试从locker中获取对应的值，存在则赋值给congestionWeight
                        //    if (locker.TryGetValue(key, out int value))
                        //    {
                        //        congestionWeight = value;
                        //    }
                        //    else
                        //    {
                        //        congestionWeight = 0;
                        //    }
                        //}
                        if (locker != null && locker.Any())
                        {
                            // 获取第一个键并校验是否有效
                            var firstKey = locker.First().Key;
                            if (!string.IsNullOrEmpty(firstKey) && firstKey.Length >= 2)
                            {
                                // 提取前两位前缀
                                string prefix = firstKey.Substring(0, 2);
                                // 拼接查询键
                                string key = $"{prefix}-{item.X:D2}-{item.Y:D2}";
                                // 尝试获取值
                                //locker.TryGetValue(key, out int congestionWeight);
                                if (locker.TryGetValue(key, out int value))
                                {
                                    congestionWeight = value;
                                }
                            }
                        }
                        else
                        {
                            // 如果locker为空或没有元素，权重为0
                            congestionWeight = 0;
                        }



                        // 应用拥堵系数调整实际成本
                        double adjustedCost = baseCost * (1 + congestionWeight * 1);

                        //_logger.LogDebug($"算法验证{congestionWeight}###{adjustedCost}");

                        // 计算从起点经过当前节点到邻节点的总代价（包含拥堵因素）
                        double num = aStarSearchNode.GScore + adjustedCost;

                        if (!openList.Contains(item))
                        {
                            openList.Add(item);
                        }
                        else if (num >= item.GScore)
                        {
                            continue;
                        }

                        item.Parent = aStarSearchNode;
                        item.GScore = num;
                        if (goal ==null)
                        {
                            return null;
                        }
                        item.Heuristic = item.GetHeuristic(goal);
                        item.FScore = item.GScore + item.Heuristic;
                    }
                }
            }

            return null;
        }





        /// <summary>
        /// Update KUn 3.0  优化 将 locker 字典转成坐标哈希表，方便 O(1) 查找
        /// </summary>
        public Dictionary<(int x, int y), int> BuildCongestionMap(Dictionary<string, int> locker)
        {
            var congestionMap = new Dictionary<(int x, int y), int>();
            if (locker != null)
            {

                foreach (var kvp in locker)
                {
                    // "01-04-19" → ["01","04","19"]
                    string[] parts = kvp.Key.Split('-');
                    if (parts.Length == 3 &&
                        int.TryParse(parts[1], out int col) &&
                        int.TryParse(parts[2], out int depth))
                    {
                        var point = (col, depth);

                        // 如果同一个坐标有多个锁，累加权重
                        if (congestionMap.ContainsKey(point))
                            congestionMap[point] += kvp.Value;
                        else
                            congestionMap[point] = kvp.Value;
                    }
                }
            }
            return congestionMap;
        }

        public List<AStarNode> AStarSearch(AStarNode start,AStarNode goal, Dictionary<(int x, int y), int> congestionMap)  
        {
            if (goal==null || start==null)
            {
                return null;
            }
            List<AStarNode> openList = new List<AStarNode>();
            HashSet<AStarNode> closeList = new HashSet<AStarNode>();  
            start.GScore = 0.0;
            openList.Add(start);

            while (openList.Count > 0)
            {
                // 不排序，直接找最小值
                var aStarSearchNode = openList[0];
                int minIndex = 0;
                for (int i = 1; i < openList.Count; i++)
                {
                    if (openList[i].FScore < aStarSearchNode.FScore)
                    {
                        aStarSearchNode = openList[i];
                        minIndex = i;
                    }
                }
                openList.RemoveAt(minIndex);

                if (aStarSearchNode == goal)
                {
                    List<AStarNode> route = new List<AStarNode>();
                    while (aStarSearchNode != null)
                    {
                        route.Add(aStarSearchNode);
                        aStarSearchNode = aStarSearchNode.Parent;
                    }
                    route.Reverse();
                    return route;
                }

                closeList.Add(aStarSearchNode);

                foreach (var item in aStarSearchNode.Neighbors)
                {
                    if (item.Equals(aStarSearchNode))
                        continue;

                    if (closeList.Contains(item))
                        continue;

                    double baseCost = aStarSearchNode.GetCost(item);

                    int congestionWeight = 0;
                    congestionMap.TryGetValue((item.X, item.Y), out congestionWeight);

                    // 惩罚系数：每锁1次，成本 +50%  求稳改1
                    double adjustedCost = baseCost * (1 + congestionWeight *1);
                    //_logger.LogDebug($"算法验证{congestionWeight}###{adjustedCost}");

                    double num = aStarSearchNode.GScore + adjustedCost;

                    if (!openList.Contains(item))
                    {
                        openList.Add(item);
                    }
                    else if (num >= item.GScore)
                    {
                        continue;
                    }

                    item.Parent = aStarSearchNode;
                    item.GScore = num;
                    item.Heuristic = item.GetHeuristic(goal);
                    item.FScore = item.GScore + item.Heuristic;
                }
            }

            return null;
        }





        #region 优化算法  1. 下一版本 优化成JSP A*  测试过了
        /// <summary>
        /// 优化速度 替换原来逻辑
        /// 总体时间复杂度：从 O(n² log n) 降为 O(n log n)
        /// 快了 100*100 
        /// </summary>
        /// <param name="start"></param>
        /// <param name="goal"></param>
        /// <returns></returns>
        //public List<AStarNode> AStarSearch(AStarNode start, AStarNode goal)
        //{
        //    if (goal ==null || start == null)
        //    {
        //        return null;
        //    }
        //    // 开放列表（优先队列）：按FScore排序，O(log n)插入/删除
        //    var openSet = new SortedSet<AStarNode>(Comparer<AStarNode>.Create((a, b) =>
        //    {
        //        int fCompare = a.FScore.CompareTo(b.FScore);
        //        return fCompare != 0 ? fCompare : a.GetHashCode().CompareTo(b.GetHashCode()); // 用哈希值避免FScore相同的冲突
        //    }));

        //    // 关闭列表：快速查找已访问节点，O(1)查找
        //    var closedSet = new HashSet<AStarNode>();

        //    // 初始化起点
        //    start.GScore = 0;
        //    start.Heuristic = start.GetHeuristic(goal);
        //    start.FScore = start.GScore + start.Heuristic;
        //    openSet.Add(start);

        //    while (openSet.Count > 0)
        //    {
        //        // 获取FScore最小的节点（当前最优节点）
        //        AStarNode current = openSet.Min;

        //        // 找到目标节点，直接在当前方法内回溯路径
        //        if (current == goal)
        //        {
        //            List<AStarNode> path = new List<AStarNode>();
        //            AStarNode traceNode = current;
        //            while (traceNode != null)
        //            {
        //                path.Add(traceNode);
        //                traceNode = traceNode.Parent;
        //            }
        //            path.Reverse(); // 反转路径为从起点到终点
        //            return path;
        //        }

        //        // 从开放列表移除并加入关闭列表
        //        openSet.Remove(current);
        //        closedSet.Add(current);

        //        // 遍历所有邻居节点
        //        foreach (var neighbor in current.Neighbors)
        //        {
        //            // 跳过已访问的节点
        //            if (closedSet.Contains(neighbor))
        //                continue;

        //            // 计算新路径代价
        //            double tentativeGScore = current.GScore + current.GetCost(neighbor);
        //            bool isNewNode = !openSet.Contains(neighbor);

        //            // 新节点或更优路径时更新
        //            if (isNewNode || tentativeGScore < neighbor.GScore)
        //            {
        //                neighbor.Parent = current;
        //                neighbor.GScore = tentativeGScore;
        //                neighbor.Heuristic = neighbor.GetHeuristic(goal);
        //                neighbor.FScore = tentativeGScore + neighbor.Heuristic;

        //                // 新节点直接添加，已有节点先删后加（更新排序）
        //                if (isNewNode)
        //                    openSet.Add(neighbor);
        //                else
        //                {
        //                    openSet.Remove(neighbor);
        //                    openSet.Add(neighbor);
        //                }
        //            }
        //        }
        //    }

        //    // 未找到路径
        //    return null;
        //}

        #endregion

        #region  2.优化算法增加 优化版本 拥堵感知 A*
        public List<AStarNode> AStarSearchWithCongestion(AStarNode start, AStarNode goal, Dictionary<string, int> locker)
        {

         
                if (goal == null || start == null)
                {
                    return null;
                }

                if (start.Equals(goal))
                {
                    return new List<AStarNode>();
                }

                var openSet = new SortedSet<AStarNode>(Comparer<AStarNode>.Create((a, b) =>
                {
                    int fCompare = a.FScore.CompareTo(b.FScore);
                    return fCompare != 0 ? fCompare : a.GetHashCode().CompareTo(b.GetHashCode());
                }));

                var closedSet = new HashSet<AStarNode>();
                start.GScore = 0;
                start.Heuristic = start.GetHeuristic(goal);
                start.FScore = start.GScore + start.Heuristic;
                openSet.Add(start);

                while (openSet.Count() > 0)
                {
                    AStarNode current = openSet.Min;

                    //  if (current == goal)
                    if (current.Equals(goal))
                    {
                        List<AStarNode> path = new List<AStarNode>();
                        AStarNode traceNode = current;
                        HashSet<AStarNode> visitedNodes = new HashSet<AStarNode>(); //新增检测环
                        while (traceNode != null)
                        {

                            // 新增：检测路径中是否有重复节点（循环）
                            if (visitedNodes.Contains(traceNode))
                            {
                                // 发现循环，截断路径（保留到循环前的有效部分）
                                break;
                            }


                            path.Add(traceNode);
                            visitedNodes.Add(traceNode);
                            traceNode = traceNode.Parent;
                        }
                        path.Reverse(); // 反转路径为从起点到终点
                        return path;
                    }

                    openSet.Remove(current);
                    closedSet.Add(current);

                    foreach (var neighbor in current.Neighbors)
                    {
                        // 新增：跳过自身节点（防止自己到自己的移动）
                        if (neighbor.Equals(current))
                            continue;

                        if (closedSet.Contains(neighbor))
                            continue;

                        // 获取基础移动成本
                        double baseCost = current.GetCost(neighbor);

                        // 计算拥堵系数（0-1之间的值，表示拥堵程度）
                        //   double congestionFactor = CalculateCongestionFactor(neighbor);
                        //locker = new Dictionary<string, int>
                        //{
                        // { "01-22-12", 2 },
                        // { "01-20-26", 1 },
                        // { "01-18-26", 1 }
                        //};
                        //int congestionWeight = 0;

                        //if (locker?.Any() == true)
                        //{
                        //    string tempNeighbor = locker.First().Key.Substring(0,2)+"-"+ neighbor.X+"-"+ neighbor.Y;
                        //    if (locker.TryGetValue(tempNeighbor, out int value))
                        //    {
                        //        congestionWeight=value;
                        //    }

                        //}

                        //增加的货位 和 轨道  拥堵系数
                        int congestionWeight = locker switch
                        {
                            { Count: > 0 } => locker.TryGetValue(
                                $"{locker.First().Key[..2]}-{neighbor.X}-{neighbor.Y}",
                                out int value)
                                    ? value
                                    : 0,
                            _ => 0
                        };



                        // 应用拥堵系数调整实际成本  congestionWeight  避开拥堵 是 2-5  最短路径优先 0.5 -1
                        double adjustedCost = baseCost * (1 + congestionWeight * 1);

                        double tentativeGScore = current.GScore + adjustedCost;
                        bool isNewNode = !openSet.Contains(neighbor);

                        if (isNewNode || tentativeGScore < neighbor.GScore)
                        {
                            // 新增：确保父节点不会指向自身（双重保险）
                            if (!neighbor.Equals(current))
                            {
                                neighbor.Parent = current;
                            }

                            neighbor.Parent = current;
                            neighbor.GScore = tentativeGScore;
                            neighbor.Heuristic = neighbor.GetHeuristic(goal);
                            neighbor.FScore = tentativeGScore + neighbor.Heuristic;

                            if (isNewNode)
                                openSet.Add(neighbor);
                            else
                            {
                                openSet.Remove(neighbor);
                                openSet.Add(neighbor);
                            }
                        }
                    }
                }

                return null;
           
       
        }

   
        #endregion













    }
}
