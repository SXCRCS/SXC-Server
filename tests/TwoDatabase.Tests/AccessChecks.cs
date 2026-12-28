using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.NoSql.Redis;
using Kean.Infrastructure.NoSql.Repository.Default;
using Kean.Infrastructure.Repository;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;

/// <summary>系统参数、菜单权限在真库上的检查（第五轮 R9-17、R9-41）；Redis 是假的</summary>
static class AccessChecks
{
    public static async Task RunAsync(IServiceProvider sp, Action<bool, string> check)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IDefaultDb>();
        var redis = FakeRedis.Create();
        var now = DateTime.Now;

        // 只有页面能改的参数读得到
        foreach (var (key, value, valid) in new[] { ("super_user", "{}", null), ("default_password", "123456", null), ("free", "a", ""), ("limited", "b", "^b$") })
        {
            await db.From<T_SYS_PARAM>().Add(new() { PARAM_KEY = key, PARAM_VALUE = value, PARAM_VALID = valid, CREATE_TIME = now, UPDATE_TIME = now });
            await redis.Hash["param"].Set(key, value);
        }
        var app = new Kean.Application.Query.Implements.AppService(null, db, redis);
        // 旧代码没有 GetEditableParam，接口直接用 GetParam
        var read = app.GetType().GetMethod("GetEditableParam") ?? app.GetType().GetMethod("GetParam");
        var got = new List<string>();
        foreach (var key in new[] { "super_user", "default_password", "没有的", "free", "limited" }) got.Add(await (Task<string>)read!.Invoke(app, [key]) ?? "空");
        check(got.SequenceEqual(["空", "空", "空", "a", "b"]), $"参数：超级用户、默认密码读不出来，页面能改的照常读（{string.Join("、", got)}）");
        check(await app.GetParam("default_password") == "123456", "后端自己用的参数不受影响");

        // 收回全部菜单
        await redis.Hash["param"].Set("super_user", null);
        await db.From<T_SYS_MENU>().Add(new() { MENU_ID = 1, MENU_PARENT_ID = 0, MENU_TYPE = "Menu", MENU_NAME = "m", MENU_PARAM = "/device/monitor", MENU_FLAG = true, CREATE_TIME = now, UPDATE_TIME = now });
        await db.From<T_SYS_USER_ROLE>().Add(new() { USER_ID = 5, ROLE_ID = 6, CREATE_TIME = now, UPDATE_TIME = now });
        await db.From<T_SYS_ROLE_MENU>().Add(new() { ROLE_ID = 6, MENU_ID = 1, CREATE_TIME = now, UPDATE_TIME = now });
        var (users, sessions) = (new UserRepository(null, db, redis), new SessionRepository(redis));
        await redis.Hash["session:K"].Set("identity", "5");
        async Task<bool> Login() { await users.MenuPermission(5); return await sessions.HasPermission("K", System.Web.HttpUtility.UrlEncode("/device/monitor")) != null; }
        bool before = await Login();
        await db.From<T_SYS_ROLE_MENU>().Where(r => r.ROLE_ID == 6).Delete();
        bool after = await Login();
        await db.From<T_SYS_ROLE_MENU>().Add(new() { ROLE_ID = 6, MENU_ID = 1, CREATE_TIME = now, UPDATE_TIME = now });
        check(before && !after && await Login(), $"收回全部菜单后重新登录：旧权限不能用；再勾上又能用（收回前 {before}，收回后 {after}）");
        db.Save();
    }
}

/// <summary>放在内存里的 Redis，只有哈希和批量</summary>
public class FakeRedis : DispatchProxy
{
    private readonly Dictionary<(string, string), string> _values = [];
    private DefaultRedisScope<Hash, Hash.Value> _hash;

    public static IDefaultRedis Create()
    {
        var p = Create<IDefaultRedis, FakeRedis>();
        var me = (FakeRedis)(object)p;
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var hash = (Hash)Activator.CreateInstance(typeof(Hash), true)!;
        void On(string name, Delegate d) => typeof(Hash).GetEvent(name, Hidden)!.GetAddMethod(true)!.Invoke(hash, [d]);
        On("OnGet", (Func<string, string, Task<string>>)((h, k) => Task.FromResult(me._values.GetValueOrDefault((h, k)))));
        On("OnSet", (Func<string, string, string, Task>)((h, k, v) => { me._values[(h, k)] = v; return Task.CompletedTask; }));
        me._hash = (DefaultRedisScope<Hash, Hash.Value>)Activator.CreateInstance(typeof(DefaultRedisScope<Hash, Hash.Value>), Hidden, null, [hash], null)!;
        return p;
    }

    protected override object Invoke(MethodInfo m, object[] a) => m!.Name switch
    {
        "get_Hash" => _hash,
        "Batch" when !m.IsGenericMethod => ((Func<IBatch, Task>)a![0]!)(Create<IBatch, FakeBatch>()),
        _ => throw new NotSupportedException(m.Name),
    };
}

public class FakeBatch : DispatchProxy
{
    protected override object Invoke(MethodInfo m, object[] a) => m!.Name == "Execute" ? Task.WhenAll((Task[])a![0]!) : throw new NotSupportedException(m.Name);
}
