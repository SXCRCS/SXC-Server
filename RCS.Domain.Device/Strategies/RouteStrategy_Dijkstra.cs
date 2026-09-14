using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Strategies
{
    /// <summary>
    /// 基于 Dijkstra 算法的路径策略 kkkkk
    /// 1.值判断健康得路径
    /// </summary>
    public sealed class RouteStrategy_Dijkstra(
        IDeviceRepository deviceRepository  // 设备仓库
    ) : RouteStrategy
    {
        /*
         * 实现 Kean.Domain.Device.Strategies.RouteStrategy.FindRoutes 方法
         */
        public override async Task<IEnumerable<Route>> FindRoutes(string original, string destination)
        {
            var route = new Dictionary<string, Route>();
            var graph = new Dictionary<string, List<(string Next, int Weight)>>();
            var flag = new Dictionary<string, bool>();
            var weight = new Dictionary<string, int>();
            var previous = new Dictionary<string, string>();
            //所有可用的路径
            var taskRoute = await deviceRepository.GetRoutes();
             // 构建地图
                foreach (var item in taskRoute)
                {
                    //if (item.Start == "12013")
                    //{

                    //}
                    ////if (item.End == "1802")
                    //{

                    //}
                    //所有的路径
                    route.Add($"{item.Start}-{item.End}", item);

                    // Route_Flag  路径可用不可用   路径禁用没有0
                    if (item.Enabled)
                    {
                        //Route_Status  监控状态
                        if (!item.Healthy)
                        {
                            item.Weight *= 10;
                        }


                        if (graph.TryGetValue(item.Start, out var edge))
                        {
                            //add  for KUn 3.0 新增补丁
                            //if (!edge.Exists(x => x.Next == item.End))
                            //{
                            // 如果已经有这个起点 → 把新的终点+权重，追加到它的路线列表里
                            edge.Add((item.End, item.Weight * (1 + item.Load)));
                            //}
                        }
                        else
                        {
                            // 如果没有这个起点 → 新建一个路线列表，把这条路线放进去
                            graph.Add(item.Start, [(item.End, item.Weight * (1 + item.Load))]);
                        }



                        if (flag.TryAdd(item.Start, false))
                        {
                            //Update KUn 2.0  int.MaxValue / 2 避免溢出  都是从无穷大开始
                            weight.Add(item.Start, int.MaxValue / 2);
                            previous.Add(item.Start, null);
                        }
                        if (flag.TryAdd(item.End, false))
                        {
                            weight.Add(item.End, int.MaxValue / 2);
                            previous.Add(item.End, null);
                        }
                    }


                }

          
          
            // 求最优路线
            if (!flag.ContainsKey(original) || !flag.ContainsKey(destination))
            {
                return [];
            }
            weight[original] = 0;
            while (flag.Values.Any(boolean => !boolean))
            {
                string node = null;
                var minWeight = int.MaxValue / 2;
                foreach (var item in graph.Keys)
                {
                    if (!flag[item] && weight[item] <= minWeight)
                    {
                        minWeight = weight[item];
                        node = item;
                    }
                }
                if (node == null)
                {
                    break;
                }
                flag[node] = true;
                foreach (var item in graph[node])
                {
                    if (!flag[item.Next] && weight[item.Next] > weight[node] + item.Weight)
                    {
                        weight[item.Next] = weight[node] + item.Weight;
                        previous[item.Next] = node;
                    }
                }
            }
            // 回溯路径
            var path = new Stack<Route>();
            while (previous[destination] != null)
            {
                path.Push(route[$"{previous[destination]}-{destination}"]);
                destination = previous[destination];
            }
            return [.. path];
        }
    }
}
