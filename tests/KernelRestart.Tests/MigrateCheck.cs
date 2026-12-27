using System.Diagnostics;

/// <summary>按测试库照抄结构的临时库，从现在的版本按正式迁移入口（Migrator.Build）升级，再跑第二遍；有重复任务号时应该挡住</summary>
static class MigrateCheck
{
    public static int Child()
    {
        try { Kean.Infrastructure.Database.Migrator.Build(); return 0; }
        catch (Exception ex) { Console.WriteLine("  " + ex.GetBaseException().Message); return 1; }
    }

    public static async Task<int> StartAsync(TempDb db, params string[] args)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
        foreach (var (k, v) in db.Env) info.Environment[k] = v;
        using var p = Process.Start(info)!;
        await p.WaitForExitAsync();
        return p.ExitCode;
    }

    public static async Task<int> RunAsync()
    {
        int failed = 0;
        void Check(bool ok, string what) { if (!ok) failed++; Console.WriteLine((ok ? "通过 " : "未通过 ") + what); }
        await using var db = await TempDb.CreateAsync("MIG", withHistory: true);
        const string Shape = """
            SELECT 'I', OBJECT_NAME(object_id), name, CONVERT(int, is_unique) FROM sys.indexes WHERE OBJECT_NAME(object_id) IN ('rms_tasks', 'rms_tasks_his') AND name IS NOT NULL
            UNION ALL SELECT 'C', TABLE_NAME, COLUMN_NAME, CHARACTER_MAXIMUM_LENGTH FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'T_DEVICE_TASK' AND COLUMN_NAME = 'TASK_ERROR' ORDER BY 1, 2, 3
            """;
        string Version() => db.TextAsync("SELECT Version FROM dbo.__VERSION ORDER BY Version").Result;
        string rows = "SELECT COUNT(*) FROM dbo.rms_tasks_his";
        Console.WriteLine($"迁移前：版本到 {Version().Split('；')[^1]}，{await db.TextAsync(Shape)}");
        long his = await db.CountAsync(rows);

        // 先放两张同号的单：026 应该报错、什么都不改
        var cols = (await db.RowsAsync("SELECT c.name, t.name FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id WHERE c.object_id = OBJECT_ID('dbo.rms_tasks') AND c.is_identity = 0 AND c.is_nullable = 0 AND c.default_object_id = 0 AND c.name <> 'Task_no'"))
            .Select(r => ((string)r[0], (string)r[1] is var t && (t.Contains("char") ? "N''" : t.Contains("date") ? "GETDATE()" : "0") is var v ? v : "0")).ToList();
        for (int i = 0; i < 2; i++) await db.RunAsync($"INSERT INTO dbo.rms_tasks (Task_no{string.Concat(cols.Select(c => $", [{c.Item1}]"))}) VALUES (88001{string.Concat(cols.Select(c => ", " + c.Item2))})");
        int code = await StartAsync(db, "migrate-run");
        Check(code != 0 && !Version().Contains("26"), $"有重复任务号：迁移报错、停在 25 版（{Version().Split('；')[^1]}）");
        await db.RunAsync("DELETE TOP (1) FROM dbo.rms_tasks WHERE Task_no = 88001");

        var clock = Stopwatch.StartNew();
        code = await StartAsync(db, "migrate-run");
        string first = await db.TextAsync(Shape);
        Check(code == 0 && Version().EndsWith("26；27；28"), $"第一遍：升到 28 版（{clock.Elapsed.TotalSeconds:F1} 秒）");
        Console.WriteLine("迁移后：" + first);
        Check(first.Contains("IX_rms_tasks_TaskNo 1") && first.Contains("IX_rms_tasks_his_order") && first.Contains("IX_rms_tasks_his_job") && first.Contains("TASK_ERROR 500"), "026 任务号唯一、027 两个历史索引、028 原因 500 字都在");
        Check(await db.CountAsync(rows) == his && await db.CountAsync("SELECT COUNT(*) FROM dbo.rms_tasks") == 1, $"数据没动（四向车任务历史 {his} 行）");
        code = await StartAsync(db, "migrate-run");
        Check(code == 0 && await db.TextAsync(Shape) == first, "第二遍：什么都不变");
        // 版本号丢了、脚本又从头跑一遍，也不出错
        await db.RunAsync("DELETE FROM dbo.__VERSION WHERE Version >= 26");
        code = await StartAsync(db, "migrate-run");
        Check(code == 0 && await db.TextAsync(Shape) == first && Version().EndsWith("26；27；28"), "026～028 的脚本真的重做一遍：结果一样");
        Console.WriteLine(failed == 0 ? "迁移检查通过。" : $"迁移检查 {failed} 条没过。");
        return failed;
    }
}
