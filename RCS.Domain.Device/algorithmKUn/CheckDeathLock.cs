using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Domain.Device.algorithmKUn
{

    //算法中当前节点的定义   包括X，Y ，Z 方向 和当前点位 代表的意思  
    /// <summary>
    /// 优化版本  没用上呢
    /// </summary>
    public class CheckDeathLock
    {
        // 邻接表表示图，键是进程，值是它正在等待的进程列表
        private Dictionary<int, List<int>> adjList;

        public CheckDeathLock()
        {
            adjList = new Dictionary<int, List<int>>();
        }

        // 添加有向边，表示一个进程正在等待另一个进程
        public void AddEdge(int from, int to)
        {
            if (!adjList.ContainsKey(from))
            {
                adjList[from] = new List<int>();
            }
            adjList[from].Add(to);
        }

        // 检测图中是否存在环（死锁）
        public bool IsCyclic(List<int> outCycleNodes)
        {
            HashSet<int> visited = new HashSet<int>();
            Stack<int> recursionStack = new Stack<int>();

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
        private bool IsCyclicUtil(int node, HashSet<int> visited, Stack<int> recursionStack, List<int> outCycleNodes)
        {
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

