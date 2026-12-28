using Kean.Domain.Device.CommandHandlers;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Kean.Presentation.Rest;
using Kean.Presentation.Rest.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Reflection;
using static FifthRound3Tests;

/// <summary>第五轮第 5 轮第二批：接口的菜单校验、失败要回原因、操作人、条码、来源地址、停机顺序</summary>
static partial class FifthRound5Tests
{
    // ---------- R9-16、R9-17、R9-43 ----------

    /// <summary>对照表第一节的写接口要有菜单校验；其余没有菜单校验的，只能是对照表第二、三节写明不加的</summary>
    private static Task MenusAsync(Action<bool, string> check)
    {
        const string Monitor = "/device/monitor", Vehicles = "/device/vvehicles", Instruction = "/device/instruction", Dispatch = "/device/vtask", User = "/basic/user", Role = "/basic/role";
        var want = new Dictionary<string, string>
        {
            ["POST users"] = User, ["PUT users/{id}"] = User, ["POST users/batch"] = User, ["DELETE users/{id}/password"] = User,
            ["POST roles"] = Role, ["PUT roles/{id}"] = Role, ["POST roles/batch"] = Role, ["POST roles/{id}/menu"] = Role,
            ["POST params"] = "/basic/param", ["GET params"] = "/basic/param", ["POST devices/{id}/command"] = Monitor,
            ["PUT forbidden"] = $"{Monitor} {Vehicles}", ["PUT forbidden/{id}"] = $"{Monitor} {Vehicles}", ["PUT cells/{id}"] = Monitor, ["POST rmstask"] = Monitor,
            ["POST instructions"] = $"{Monitor} {Instruction}", ["DELETE instructions/{id}"] = $"{Instruction} {Dispatch}",
            ["PUT deviceroute/{routeId}"] = "/device/deviceroute", ["POST control"] = "/device/vcontrol",
        };
        string[] open = ["POST kernel/reset", "POST kernel/reset-login", "POST kernel/reset-logout", "PUT users/current/profile", "POST users/current/password", "PUT users/current/password", "POST users/current/messages/batch",
            "POST sessions", "DELETE sessions", "POST cells/barcode", "POST devices/scanner-barcode", "POST {resource}", "PUT {resource}/{id}", "DELETE {resource}/{id}", "POST {resource}/batch", "PUT control/{id}", "PUT controlhis/{controlID}"];
        var actions = typeof(MenuFilter).Assembly.GetTypes().Where(t => typeof(ControllerBase).IsAssignableFrom(t)).SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>().Select(h => (Name: $"{h.HttpMethods.Single()} {$"{t.GetCustomAttribute<RouteAttribute>()?.Template}/{h.Template}".Trim('/')}".Replace(" api/", " "), Menus: string.Join(" ", m.GetCustomAttribute<MenuAttribute>()?.Urls ?? []))))).ToList();
        var wrong = want.Where(w => actions.SingleOrDefault(a => a.Name == w.Key).Menus != w.Value).Select(w => w.Key).ToList();
        check(wrong.Count == 0, $"对照表里的写接口都按表加了菜单校验（不对的：{string.Join("、", wrong)}）");
        var bare = actions.Where(a => !a.Name.StartsWith("GET") && a.Menus == "" && !a.Name.Contains("wcs/") && !open.Contains(a.Name)).Select(a => a.Name).ToList();
        check(bare.Count == 0, $"别的写接口没有漏的（{string.Join("、", bare)}）");
        return Task.CompletedTask;
    }

    private static Task LogsAsync(Action<bool, string> check)
    {
        var bare = new[] { "Start", "Stop" }.Where(m => typeof(KernelController).GetMethod(m)!.GetCustomAttribute<LogAttribute>() is null).ToList();
        check(bare.Count == 0, $"启动、停止内核：记系统日志，带登录的人（没记的：{string.Join("、", bare)}）");
        return Task.CompletedTask;
    }

    // ---------- R9-18、R9-19、R9-43 ----------

    private static readonly Kean.Application.Query.Interfaces.IIdentityService Login = Fake<Kean.Application.Query.Interfaces.IIdentityService>((m, _) => m == "GetUser" ? Task.FromResult(new Kean.Application.Query.ViewModels.User { Account = "zhang" }) : throw new NotSupportedException(m));

    /// <summary>页面 + 真实的命令服务和处理程序；内核是假的，refuse 非空 = 内核没做成的原因</summary>
    private sealed class Page(string refuse, bool running = true, bool changed = true)
    {
        public readonly List<string> Told = [];
        public int Commits, Shown;

        public async Task<int> Call(Type controller, Type handler, string action, params object[] args)
        {
            var port = Fake<IKernelManualPort>((m, a) =>
            {
                if (m is "get_IsActive" or "get_IsRunning" or "Manages") return running;
                Told.Add(m == "Execute" ? $"{a[0]} {a[1]}{a[2]} {a[4]}" : $"{m} {a[0]} {a[3]}");
                return Task.FromResult((refuse is null, refuse ?? "好了"));
            });
            var (service, _) = Service(new Log(), _ => handler, () => Commits++, () => false, port,
                Fake<IDeviceRepository>((_, _) => Task.CompletedTask), Fake<IDictDataRepRepository>((_, _) => Task.FromResult(1)), Fake<ICellCommonRepository>((_, _) => Task.FromResult(changed)),
                Fake<ISocketConnection>((_, _) => { Shown++; return Task.CompletedTask; }));
            var page = New(controller, new Log(), service, Login);
            var method = controller.GetMethod(action)!;
            // 参数按个数给，改前、改后的写法都能调
            var result = await (Task<IActionResult>)method.Invoke(page, args.Append(7).Take(method.GetParameters().Length).ToArray())!;
            return result is ObjectResult o ? o.StatusCode ?? 0 : ((StatusCodeResult)result).StatusCode;
        }
    }

    /// <summary>停用、启用车辆：内核没做成要回失败，一起撤销</summary>
    private static async Task ForbiddenAsync(Action<bool, string> check)
    {
        foreach (bool one in new[] { true, false })
        {
            Task<int> Go(Page p) => one ? p.Call(typeof(ForbiddenVehiclesController), typeof(ManualForbiddenSingleVehiclesCommandHandler), "UpdateSingleVehicle", 1005, "disable")
                : p.Call(typeof(ForbiddenVehiclesController), typeof(ManualForbiddenVehiclesCommandHandler), "UpdateCellStatus", false);
            var (bad, good) = (new Page("车还没登记"), new Page(null));
            int no = await Go(bad), yes = await Go(good);
            check(no == 422 && bad.Commits == 0 && yes == 200 && good.Commits == 1, $"停用{(one ? "单车" : "所有车")}：内核没做成回 422，做成了回 200（{no}、{yes}）");
            check(good.Told.SequenceEqual([one ? "Disable 1005 zhang" : "PauseDispatch  zhang"]), $"停用{(one ? "单车" : "所有车")}：记登录账号（{string.Join("；", good.Told)}）");
        }
    }

    /// <summary>改货位有货无货：每次都告诉内核，内核没改到就回失败</summary>
    private static async Task CellGoodsAsync(Action<bool, string> check)
    {
        static Task<int> Go(Page p) => p.Call(typeof(RCSCellController), typeof(ManualUpdateCellStatusCommandHandler), "UpdateCellStatus", "01-05-18", true);
        var bad = new Page("测试：内核忙");
        int code = await Go(bad);
        check(code == 422 && bad.Commits == 0 && bad.Shown == 0, $"内核没改到：回失败，库里一起撤销，页面不刷成有货（{code}，提交 {bad.Commits} 次）");
        var again = new Page(null, changed: false);
        code = await Go(again);
        check(code == 200 && again.Told.SequenceEqual(["SetCellGoods 01-05-18 zhang"]), $"库里已经是有货，再点一次：照样告诉内核，记登录账号（{code}，{string.Join("；", again.Told)}）");
        var off = new Page(null, running: false);
        code = await Go(off);
        check(code == 200 && off.Told.Count == 0 && off.Commits == 1, $"内核没启动：只改库，回成功（{code}）");
    }

    /// <summary>监控页的旧入口移车、换层：也记登录账号</summary>
    private static async Task OperatorAsync(Action<bool, string> check)
    {
        var page = new Page(null);
        int code = await page.Call(typeof(InstructionsController), typeof(ManualSendCommandHandler), "ManualCreate", "1005", "ElevatorChangeLayer", 0, null, null, "4", null, null);
        check(code == 201 && page.Told.SequenceEqual(["MoveToLayer 1005 zhang"]), $"手动换层：记登录账号（{code}，{string.Join("；", page.Told)}）");
    }

    // ---------- R9-20 ----------

    private static async Task BarcodeAsync(Action<bool, string> check)
    {
        Kean.Domain.Device.Models.Trigger sent = null;
        var service = Fake<Kean.Application.Command.Interfaces.IInterfaceService>((_, a) =>
        {
            if ((string)a[1] == "Apply") sent = (Kean.Domain.Device.Models.Trigger)a.First(x => x is Kean.Domain.Device.Models.Trigger);
            return Task.FromResult(((object)new Newtonsoft.Json.Linq.JObject { ["WmsId"] = "W1", ["Destination"] = "12001" }, (Kean.Application.Command.ViewModels.Failure)null));
        });
        await new RmsIOControlController(null, service).ManualCreate("17102", "TP1", "");
        // 写申请表时取的是 barcode（IntermediateDbClient.ApplyTask），取不到就写成 111111
        check(((Newtonsoft.Json.Linq.JObject)sent.Parameter).Value<string>("barcode") == "TP1" && sent.Device == "12001", $"人工申请选点：报人填的条码；站台照旧报原单终点（{sent.Parameter}）");
    }

    // ---------- R9-36 ----------

    private static async Task AddressAsync(Action<bool, string> check)
    {
        foreach (var header in new[] { "X-Real-IP", "X-Forwarded-For" })
        {
            var asked = new List<string>();
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("::ffff:10.1.2.3");
            context.Request.Headers[header] = "1.1.1.1, 192.168.100.100, 192.168.100.101";
            await new BlacklistMiddleware(_ => Task.CompletedTask).InvokeAsync(context, Fake<Kean.Application.Query.Interfaces.IAppService>((_, a) => { asked.Add((string)a[0]); return Task.FromResult<Kean.Application.Query.ViewModels.Blacklist>(null); }));
            check((string)context.Items["ip"] == "10.1.2.3" && asked.SequenceEqual(["10.1.2.3"]), $"请求头 {header} 里自己填地址：不认，查黑名单、记日志都用连接地址（{context.Items["ip"]}）");
        }
    }

    // ---------- R9-42 ----------

    /// <summary>停机按登记的反顺序停：事件总线要最先登记，别的后台都停了才停它</summary>
    private static Task StopOrderAsync(Action<bool, string> check)
    {
        var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config).AddLogging();
        new Startup(config).ConfigureServices(services);
        var hosted = services.Where(s => s.ServiceType == typeof(IHostedService)).Select(s => s.ImplementationType?.Name ?? "工厂").ToList();
        check(hosted.Count > 1 && hosted[0] == nameof(Kean.Domain.EventBus), $"事件总线最先登记、最后停（{string.Join("、", hosted)}）");
        return Task.CompletedTask;
    }
}
