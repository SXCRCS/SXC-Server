// 第五轮第 4 轮整体验证：真 SQL Server、真实仓储和桥接、内核；车、提升机、输送机 PLC 是假的，不连设备。
// 只在本机 SQL Server 上建 TMP_R5_ 开头的临时库，结构从 Database:Default 照抄，跑完删掉；原来的库只 SELECT。
//   dotnet run -c Release --project tests/KernelRestart.Tests -- migrate          照抄测试库结构，按正式迁移入口跑两遍
//   dotnet run -c Release --project tests/KernelRestart.Tests -- crash [并行数] [流程名，- 为全部] [同一处最多断几次]  每个流程在每一次提交的前、后断开，再核对账目
//   dotnet run -c Release --project tests/KernelRestart.Tests -- load [分钟]       大批量，接单、派车、收尾、人工操作、归档、清理同时跑
//   ... -- race    按作业号读指令和改指令同时跑，数死锁
//   ... -- crash-one 流程 提交名 第几次 怎么断    只跑一处；环境变量 VERBOSE=1 记下全部日志
//   ... -- clean   删掉中途被停、没来得及删的临时库
Console.OutputEncoding = new System.Text.UTF8Encoding(false);
return args switch
{
    ["migrate", ..] => await MigrateCheck.RunAsync(),
    ["migrate-run"] => MigrateCheck.Child(),
    ["crash", ..] => await Crash.RunAsync(args.Length > 1 ? int.Parse(args[1]) : 8, args.ElementAtOrDefault(2) is { Length: > 1 } f ? f : null, args.Length > 3 ? int.Parse(args[3]) : 2),
    ["crash-one", var f1, var t, var n, var how] => await Crash.SingleAsync(f1, t, int.Parse(n), Enum.Parse<Break>(how)),
    ["crash-run", ..] => await Crash.ChildAsync(args),
    ["load", ..] => await Load.RunAsync(args.Length > 1 ? double.Parse(args[1]) : 10),
    ["load-run", var m] => await Load.ChildAsync(double.Parse(m)),
    ["race"] => await Race.RunAsync(),
    ["race-run"] => await Race.ChildAsync(),
    ["clean"] => await TempDb.CleanAsync().ContinueWith(t => { t.GetAwaiter().GetResult(); return 0; }),
    _ => throw new ArgumentException("用法见文件开头"),
};
