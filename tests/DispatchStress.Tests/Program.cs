// 大任务量换层压测：dotnet run -c Release --project tests/DispatchStress.Tests -- 场景 [小时] [每层任务数] [种子] [Kernel:配置项=值 ...]
// 场景：even 各层任务同时下单；bylayer 一层一层下单；skew 集中在 3~5 层；arrive 边做边来；fault 同 even 再随机让车故障；map 只打印地图
// stations=秒：模拟出口的货平均多少秒才被取走（例 stations=60），同时启用站台放行、出口在途车数
// flip=0.1：每 30 秒一段，站台有 10% 的概率变得不能取、不能放（要和 stations 一起用）
// batch=N：同一条通道连着下几单；dup=1：同一货位可以同时有两张出库单（默认前一张做完才下后一张）
// dbfail=0.05：作业库 5% 的写失败、指令记录 5% 读不出来
// soc=N：开局电量 N~N+20（默认 55~99）；offline=N：每 N 分钟随机一台车断线 15 秒；manual=N：每 N 秒随机一次人工去充电、结束充电、停用 / 启用充电位、换层
// loss=0.1：下行指令、上行状态各有 10% 丢失，状态另有 10% 重复；cancel=N：每 N 秒随机取消或改车一张在做的单；kfail=0.05：内核存储、指令台账 5% 写失败
// hang=0.02：内核存储、指令台账 2% 的写卡住几秒才有结果；jhang=0.001：作业库、业务表 0.1% 的写卡住几秒（配正式的作业库，跑得慢，概率要小）
// cross=0.05：人为让 5% 的算路跨过一拍，看作废后在内核循环里重算要多久
// blank=0.05：行驶中每格 5% 扫不到码；misread=0.005：每格 0.5% 读成同层别的格，离开这一格才好
// liftbad=10：第 10 分钟起 1 号提升机一直报故障；liftstop=10：第 10 分钟人在页面上停用它（加 liftheld=1：等到有车占着它时再停用）；liftend=5：每 5 分钟人结束一次卡在它上面的换层；liftoff=1：停用着它启动
// cabfault=0.3：在轿厢里的车每 10 秒有 30% 的概率闪 5 秒故障
// 正式代码：地图构建、内核、车辆网关、提升机服务、派车执行器、充电、业务桥接。假的：车、PLC、业务表、时钟。
// 地图取自 site.json（2026-12-18 从 SSRCS_SXC_NEW_TEST 导出）。不连设备、不连数据库。
Console.OutputEncoding = new System.Text.UTF8Encoding(false);
var plain = args.Where(a => !a.Contains('=')).ToArray();
double Number(int i, double def) => plain.Length > i && double.TryParse(plain[i], out double v) ? v : def;
var extra = args.Where(a => a.Contains('=')).Select(a => a.Split('=', 2)).ToDictionary(a => a[0], a => (string?)a[1]);
return await new Stress(plain.FirstOrDefault() ?? "even", Number(1, 1), (int)Number(2, 300), (int)Number(3, 1), extra).RunAsync();
