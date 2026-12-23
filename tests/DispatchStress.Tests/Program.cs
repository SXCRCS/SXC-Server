// 大任务量换层压测：dotnet run -c Release --project tests/DispatchStress.Tests -- 场景 [小时] [每层任务数] [种子] [Kernel:配置项=值 ...]
// 场景：even 各层任务同时下单；bylayer 一层一层下单；skew 集中在 3~5 层；arrive 边做边来；fault 同 even 再随机让车故障；map 只打印地图
// stations=秒：模拟出口的货平均多少秒才被取走（例 stations=60），同时启用站台放行、出口在途车数
// batch=N：同一条通道连着下几单；dup=1：同一货位可以同时有两张出库单（默认前一张做完才下后一张）
// 正式代码：地图构建、内核、车辆网关、提升机服务、派车执行器、充电、业务桥接。假的：车、PLC、业务表、时钟。
// 地图取自 site.json（2026-12-18 从 SSRCS_SXC_NEW_TEST 导出）。不连设备、不连数据库。
Console.OutputEncoding = new System.Text.UTF8Encoding(false);
var plain = args.Where(a => !a.Contains('=')).ToArray();
double Number(int i, double def) => plain.Length > i && double.TryParse(plain[i], out double v) ? v : def;
var extra = args.Where(a => a.Contains('=')).Select(a => a.Split('=', 2)).ToDictionary(a => a[0], a => (string?)a[1]);
return await new Stress(plain.FirstOrDefault() ?? "even", Number(1, 1), (int)Number(2, 300), (int)Number(3, 1), extra).RunAsync();
