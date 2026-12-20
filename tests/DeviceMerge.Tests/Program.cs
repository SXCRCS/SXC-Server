// dotnet run --project tests/DeviceMerge.Tests
// WCS_DEVICE 并入 T_DEVICE_MAIN 的校验：车配置映射、车载号检查、设备列表拼装。不连数据库。
using AutoMapper;
using Kean.Application.Query;
using Kean.Application.Query.ViewModels;
using Kean.Domain.Device.Checks;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Newtonsoft.Json.Linq;

static void Check(bool ok, string what)
{
    if (!ok) throw new InvalidOperationException("未通过 " + what);
    Console.WriteLine("通过 " + what);
}
static bool Throws(Action action)
{
    try { action(); return false; } catch (Exception) { return true; }
}

static T_DEVICE_MAIN Row(string id, string type, string driver, string parameters = "{}", string status = "Idle", bool flag = true) => new()
{
    DEVICE_ID = id, DEVICE_TYPE = type, DEVICE_DRIVER = driver, DEVICE_PARAMS = parameters, DEVICE_ROUTES = "", DEVICE_STATUS = status,
    DEVICE_LOCK = "", DEVICE_DATA = "{}", DEVICE_FLAG = flag, DEVICE_CAPACITY = 1, DEVICE_STATUS_TIME = new DateTime(2026, 1, 1)
};
static T_DEVICE_MAIN Car(int no) => Row((1000 + no).ToString(), "FourWayVehicle", "FourWayVehicleGalaxisDriver",
    $"{{\"connection\":\"GalaxisTcpConnection\",\"tcpNo\":{no},\"server\":\"Galaxis\",\"swapXY\":true}}", "Offline");

// ---------- 车配置映射 ----------
var repository = new MapperConfiguration(c => c.AddProfile<Kean.Infrastructure.Repository.AutoMapper>()).CreateMapper();
var cars = Enumerable.Range(1, 13).Select(Car).Select(repository.Map<WCSDEVICE>).ToList();
Check(cars[0].DeviceId == 1001 && cars[12].DeviceId == 1013 && cars.All(c => c.Enabled), "设备号 1001~1013 映射为车号");
Check(cars.All(c => c.Driver == typeof(FourWayVehicleGalaxisDriver) && c.Parameter.Value<string>("connection") == "GalaxisTcpConnection"), "驱动和连接参数映射正确");
Check(Throws(() => repository.Map<WCSDEVICE>(Row("A1", "FourWayVehicle", "FourWayVehicleGalaxisDriver"))), "设备号不是数字时报错");
Check(repository.Map<Kean.Domain.Device.Models.Device>(Car(1)).Type == DeviceType.FourWayVehicle, "设备类型枚举认识 FourWayVehicle");

Check(DeviceListView.VehicleType == nameof(DeviceType.FourWayVehicle), "查询层的类型名与枚举一致");

// ---------- 车载号检查 ----------
Check(FourWayVehicleCheck.Problems(cars).Count == 0, "13 台车的车载号没有问题");
WCSDEVICE No(int id, int? tcpNo) => new() { DeviceId = id, DeviceNo = id, Parameter = tcpNo == null ? new JObject() : new JObject { ["tcpNo"] = tcpNo } };
Check(FourWayVehicleCheck.Problems([No(1001, 1), No(1002, 1)]).Single().Contains("1001、1002"), "车载号重复能查出是哪两台");
Check(FourWayVehicleCheck.Problems([No(1001, 0)]).Count == 1 && FourWayVehicleCheck.Problems([No(1001, 256)]).Count == 1, "车载号超出 1~255 能查出");
Check(FourWayVehicleCheck.Problems([No(1001, null)]).Count == 1, "漏配 tcpNo 时按设备号 1001，超范围能查出");

// ---------- 设备列表拼装 ----------
var query = new MapperConfiguration(c => c.AddProfile<Kean.Application.Query.AutoMapper>()).CreateMapper();
static rms_vehicles Live(int id, int status, int connected = 1, int charging = 0, int task = 0) =>
    new() { rms_id = id, rms_status = status, connected = connected, batteing = charging, task_no = task, update_time = new DateTime(2026, 2, 2) };
List<Kean.Application.Query.ViewModels.Device> List(params rms_vehicles[] live) =>
    [.. DeviceListView.Compose(query.Map<List<Kean.Application.Query.ViewModels.Device>>(new[]
    {
        Row("12001", "Conveyor", "ConveyorStandardDriver", "{\"a\":1}", "Error"), Row("11001", "Rgv", "RgvStandardDriver"), Car(1), Car(2), Car(3)
    }), live)];
var all = List(Live(1001, 2, task: 77), Live(1002, 30), Live(1021, 1));
Kean.Application.Query.ViewModels.Device Of(string id) => all.Single(d => d.Id == id);
Check(all.Count == 5 && all.All(d => d.Id != "1021"), "没登记的旧车不出现，登记的车都在");
Check(Of("12001") is { Type: "Conveyor", State: "Error", Parameter: "{\"a\":1}" } && Of("11001") is { Type: "Rgv", Driver: "RgvStandardDriver" }, "输送线和轨道穿梭车原样返回");
Check(Of("1001") is { Type: "Rgv", State: "Running", Error: 0, Instruction: 77, Enabled: true } && Of("1001").Timestamp == new DateTime(2026, 2, 2), "四向车显示为 Rgv，状态、任务号、时间取自车表");
Check(Of("1002") is { State: "Error", Error: 30 }, "车表状态 30 显示故障");
Check(Of("1003") is { State: "Offline", Enabled: false }, "车表里没有的车显示离线、不可用");
Check(DeviceListView.State(Live(1, 30, connected: 0)) == "Offline" && DeviceListView.State(Live(1, 1, charging: 1)) == "Charging"
    && DeviceListView.State(Live(1, 3)) == "Running" && DeviceListView.State(Live(1, 999)) == "Finished", "状态换算与原视图一致");
Check(Throws(() => List(Live(1001, 1), Live(1001, 1))), "车表同一车号两行时报错，不随便取一行");

// ---------- 筛选、排序、分页 ----------
string Ids(IEnumerable<Kean.Application.Query.ViewModels.Device> items) => string.Join(",", items.Select(d => d.Id));
Check(Ids(DeviceListView.SortAndPage(DeviceListView.Filter(all, null, "rgv", null), null, null, null)) == "1001,1002,1003,11001", "按类型筛选不分大小写，默认按设备号排");
Check(Ids(DeviceListView.Filter(all, null, null, "Error").OrderBy(d => d.Id)) == "1002,12001" && Ids(DeviceListView.Filter(all, "1001", null, null)) == "1001", "按状态、设备号筛选");
Check(Ids(DeviceListView.SortAndPage(all, "~id", 1, 2)) == "11001,1003", "倒序分页");
Check(Ids(DeviceListView.SortAndPage(all, "nope", null, 2)) == "1001,1002", "不认识的排序字段按设备号");

Console.WriteLine("全部通过");
