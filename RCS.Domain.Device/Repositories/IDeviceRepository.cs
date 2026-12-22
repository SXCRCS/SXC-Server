using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Repositories
{
    /// <summary>
    /// 表示设备仓库
    /// </summary>
    public interface IDeviceRepository
    {
        /// <summary>
        /// 获取设备信息
        /// </summary>
        /// <returns>设备信息</returns>
        Task<IEnumerable<Models.Device>> GetDevices();

        /// <summary>
        /// 获取设备信息
        /// </summary>
        /// <param name="enabled">启用</param>
        /// <returns>设备信息</returns>
        Task<IEnumerable<Models.Device>> GetDevices(bool enabled);

        /// <summary>
        /// 获取设备信息
        /// </summary>
        /// <param name="type">类型</param>
        /// <returns>设备信息</returns>
        Task<IEnumerable<Models.Device>> GetDevices(DeviceType type);

        /// <summary>
        /// 获取设备信息
        /// </summary>
        /// <param name="state">状态</param>
        /// <returns>设备信息</returns>
        Task<IEnumerable<Models.Device>> GetDevices(params DeviceState[] state);

        /// <summary>
        /// 获取设备信息
        /// </summary>
        /// <param name="id">设备号</param>
        /// <returns>设备信息</returns>
        Task<Models.Device> GetDevice(string id);

        /// <summary>
        /// 锁定设备
        /// </summary>
        /// <param name="id">设备号</param>
        /// <param name="instruction">指令</param>
        Task LockDevice(string id, params int[] instruction);

        /// <summary>
        /// 解锁设备
        /// </summary>
        /// <param name="id">设备号</param>
        /// <param name="instruction">指令</param>
        Task UnlockDevice(string id, params int[] instruction);

        /// <summary>
        /// 启用设备
        /// </summary>
        /// <param name="id">设备号</param>
        Task EnableDevice(string id);

        /// <summary>
        /// 停用设备
        /// </summary>
        /// <param name="id">设备号</param>
        Task DisableDevice(string id);

        /// <summary>
        /// 刷新设备数据
        /// </summary>
        /// <param name="id">设备号</param>
        /// <param name="data">数据</param>
        /// <param name="timestamp">时间戳</param>
        Task RefreshDevice(string id, Data data, DateTime? timestamp);

        /// <summary>
        /// 获取设备路径
        /// </summary>
        /// <returns>路径</returns>
        Task<IEnumerable<Route>> GetRoutes();

        /// <summary>
        /// 获取设备路径
        /// </summary>
        /// <param name="device">设备</param>
        /// <returns>路径</returns>
        Task<IEnumerable<Route>> GetRoutes(string device);

        /// <summary>
        /// 获取设备路径
        /// </summary>
        /// <param name="id">路径</param>
        /// <returns>路径</returns>
        Task<Route> GetRoute(int id);

        /// <summary>
        /// 获取设备路径
        /// </summary>
        /// <param name="start">起点</param>
        /// <param name="end">终点</param>
        /// <returns>路径</returns>
        Task<Route> GetRoute(string start, string end);

        /// <summary>
        /// 获取反向路径
        /// </summary>
        /// <param name="id">路径</param>
        /// <returns>反向路径</returns>
        Task<Route> GetOppositeRoute(int id);

        /// <summary>
        /// 更新路径负载
        /// </summary>
        /// <param name="id">路径</param>
        /// <param name="loading">负载增量</param>
        Task LoadRoute(int id, int loading);

        /// <summary>
        /// 更新路径健康状态
        /// </summary>
        /// <param name="id">路径</param>
        /// <param name="healthy">是否健康</param>
        Task UpdateRoute(int id, bool healthy);

        /// <summary>
        /// 更新路径健康状态（仅在健康值真正变化时写入最近一次变化记录）
        /// </summary>
        Task UpdateRoute(int id, bool healthy, string triggerDevice, string healthState, int? errorCode);

        /// <summary>
        /// 启用路径
        /// </summary>
        /// <param name="id">路径</param>
        Task EnableRoutes(params int[] id);

        /// <summary>
        /// 启用路径（仅在启停值真正变化时写入最近一次变化记录）
        /// </summary>
        Task EnableRoutes(int[] id, string source, string changedBy, string triggerDevice);

        /// <summary>
        /// 停用路径
        /// </summary>
        /// <param name="id">路径</param>
        Task DisableRoutes(params int[] id);

        /// <summary>
        /// 停用路径（仅在启停值真正变化时写入最近一次变化记录）
        /// </summary>
        Task DisableRoutes(int[] id, string source, string changedBy, string triggerDevice);

        /// <summary>
        /// 归档故障
        /// </summary>
        /// <param name="device">设备</param
        /// <param name="error">故障</param>
        /// <param name="start">开始时间</param>
        /// <param name="end">结束时间</param>
        Task ArchiveError(string device, int error, DateTime start, DateTime end, Instruction instruction = null, string location = null);
    }
}
