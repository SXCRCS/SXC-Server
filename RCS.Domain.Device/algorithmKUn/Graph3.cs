using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Domain.Device.algorithmKUn
{
    //有向图的死锁检测算法
    // 图的节点类，代表一个进程 
    /// <summary>
    /// 深度优先搜索（DFS）的死锁检测算法  Kevin 
    /// 自己修改版本的  适配四向车场景  不是完整算法
    /// </summary>
    public class Graph3
    {
        // 邻接表表示图，键是进程，值是它正在等待的进程列表
        private Dictionary<int, List<int>> adjList;

        public Graph3()
        {
            adjList = new Dictionary<int, List<int>>();
        }

        // 添加有向边，表示一个进程正在等待另一个进程
        /// <summary>
        /// 有向边   向图中添见边 Kevin
        /// </summary>
        /// <param name="from">边的起节点</param>
        /// <param name="to">边的终点节点</param>
        public void AddEdge(int from, int to)
        {
            if (!adjList.ContainsKey(from))
            {
                adjList[from] = new List<int>();
            }
            adjList[from].Add(to);
        }




        // 检测图中是否存在环（死锁）
        /// <summary>
        /// 有向图的环检测算法  检测图中是否存在循环依赖 
        /// 检测死锁全靠他  Kevin
        /// 判断有向图中是否存在环，并可通过输出参数 outCycleNodes 返回构成环的节点路径
        /// </summary>
        /// <param name="outCycleNodes"></param>
        /// <returns></returns>
        public bool IsCyclic(List<int> outCycleNodes)
        {
            HashSet<int> visited = new HashSet<int>(); // 空集合，记录已访问节点
            Stack<int> recursionStack = new Stack<int>(); // 空栈，记录当前路径

            foreach (var node in adjList.Keys)
            {
                if (IsCyclicUtil(node, visited, recursionStack, outCycleNodes))
                {
                    return true; // 发现环，存在死锁
                }
            }
            return false; // 没有发现环，不存在死锁
        }

        // 辅助DFS函数，检测环并找出环中的节点
        /// <summary>
        ///1. visited   记录已访问的节点
        ///2.recursionStack 记录当前 DFS 路径上的节点。若在递归过程中遇到已在栈中的节点，说明存在环
        /// </summary>
        /// <param name="node"></param>
        /// <param name="visited"></param>
        /// <param name="recursionStack"></param>
        /// <param name="outCycleNodes"></param>
        /// <returns></returns>
        private bool IsCyclicUtil(int node, HashSet<int> visited, Stack<int> recursionStack, List<int> outCycleNodes)
        {

           // 若当前节点 node 已在 recursionStack 中，说明发现环。此时从栈中提取环的节点序列（从 node 开始到 node 结束）
            if (recursionStack.Contains(node))
            {
                // 找到环的起始节点，将环中的节点添加到输出列表
                int current = node;
                do
                {
                    outCycleNodes.Add(current);
                    current = recursionStack.Pop();
                } while (current != node);

                return true; // 发现环
            }

            if (visited.Contains(node))
            {
                return false; // 如果已经访问过该节点，则不需要再次访问
            }

            visited.Add(node); // 标记当前节点为已访问
            recursionStack.Push(node); // 将当前节点推入递归栈

            List<int> children;
            if (adjList.TryGetValue(node, out children))
            {
                foreach (var child in children)
                {
                    if (IsCyclicUtil(child, visited, recursionStack, outCycleNodes))
                    {
                        return true; // 如果子节点存在环，则当前节点也存在环
                    }
                }
            }

            recursionStack.Pop(); // 从递归栈中弹出当前节点
            return false; // 当前节点及其子节点没有环
        }




    }
}

