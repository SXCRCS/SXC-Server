# 路由工具 RouteTool 使用说明

作用：把 `docs/路线链路.txt` 里写的链路变成 T_DEVICE_ROUTE 的路由行，并用程序里真正的算路算法核对一遍，最后生成一个 SQL 文件。**工具本身只读数据库，不改库**，SQL 由你看过后自己执行。

## 文件夹里是什么

| 文件 / 文件夹 | 说明 |
|---|---|
| `Program.cs` | 工具源码 |
| `RouteTool.csproj` | 项目文件（引用 RCS.Domain.Device，算路用的就是程序里的 `RouteStrategy_Dijkstra`） |
| `bin\`、`obj\` | 编译生成的，不提交 git（已被 .gitignore 忽略），删了下次运行会自动重新生成 |
| `README.md` | 本说明 |

工具不在 RCS.sln 里，不影响主程序编译和发布。

## 第一次用之前

电脑上要有 .NET 8 SDK（这台已经装了）。检查：

```powershell
dotnet --version
```

显示 `8.x.x` 就行。

## 每次改路由的步骤

**1. 改链路文件** `docs/路线链路.txt`

一行一条完整链路，设备号用 `-` 连起来，第一个是起点、最后一个是终点：

```
12015-12020-11001-12004-{L}2033-18{LL}
```

- `{L}` = 层号 1~11，`{LL}` = 两位层号 01~11，按文件开头 `@layers 1-11` 展开成 11 条。
- `#` 后面是注释。
- 同一台设备在一条链里要出现两次时，第二次写成 `11001*`。

**2. 运行工具**

打开 PowerShell，进入后端仓库根目录（有 `RCS.sln` 的那个目录），执行：

```powershell
cd "D:\siasun工作\实施项目\新加坡-美光-2260056\新加坡镁光\newcode\StandCodeSXC\StandCodeSXC"
```

```powershell
dotnet run --project tools/RouteTool -- docs/路线链路.txt
```

第一次会先编译，要等几十秒；以后几秒钟。想看每条"同起终点有两种走法"的详细结果，末尾加 `--verbose`。

想看每条路线会拆出哪些 T_DEVICE_TASK（按库里当前的设备配置和程序里的驱动模拟，不写库），末尾加 `--split`，结果写到 `docs/拆分试算.txt`，看不对的地方会标"！"：

```powershell
dotnet run --project tools/RouteTool -- docs/路线链路.txt --split
```

**3. 看输出**，按顺序有四段：

| 输出 | 要看什么 |
|---|---|
| `链路 N 条（展开后），路由边 M 条` | 数量对不对 |
| `T_DEVICE_MAIN 里没有的设备` | 有的话先补设备，否则经过它的任务拆不出指令 |
| `库里现有路由 … 保留 / 删除 / 新增` | 这次会改掉多少条 |
| `试算结果：符合 X 条，不符合 Y 条` | **Y 必须是 0**；不符合的会列出"期望 / 算出"，按它改链路或权重 |

最后一行告诉你 SQL 生成在哪：`docs/路线链路.sql`。

**4. 执行 SQL**（二选一）

- SSMS：连接 `SONGHONGKUNPC`，打开 `docs/路线链路.sql`，上方数据库下拉框选 `SSRCS_SXC_NEW_TEST`，点"执行"。
- 命令行：

```powershell
sqlcmd -S SONGHONGKUNPC -U sa -P 1 -d SSRCS_SXC_NEW_TEST -C -b -f 65001 -i docs/路线链路.sql
```

SQL 做的事：先备份（`T_DEVICE_ROUTE_BAK_日期_时分`、`T_DEVICE_MAIN_ROUTES_BAK_日期_时分`）→ 库里已有的边**保留不动**（编号、权重、启用状态、ROUTE_CHECK、ROUTE_ACTION 都不变；链路文件里写了 `[动作]` 的边会更新 ROUTE_ACTION）→ 删掉链路里没有的边 → 插入新边 → 重算每台设备的 DEVICE_ROUTES。全部在一个事务里，出错整体回滚。

**5. 重启后端服务**（路由在内存里有缓存）。

## 配发送检测（ROUTE_CHECK）

在 SSMS 里直接改对应的边，例如车从 12020 取货、送到 12004：

```sql
UPDATE T_DEVICE_ROUTE SET ROUTE_CHECK = 'D12020.4.0;I12020'                WHERE ROUTE_START = '12020' AND ROUTE_END = '11001';
UPDATE T_DEVICE_ROUTE SET ROUTE_CHECK = 'J12004;L-12004;D-12033.4.0'      WHERE ROUTE_START = '11001' AND ROUTE_END = '12004';
```

写法见 `RCS.Domain.Device/Checks/SendCheck.cs` 开头注释或设计稿第六节。重跑工具不会冲掉这些配置。

## 改错了怎么回退

```sql
-- 把 日期_时分 换成执行时生成的备份表名
DELETE FROM T_DEVICE_ROUTE;
INSERT INTO T_DEVICE_ROUTE SELECT * FROM T_DEVICE_ROUTE_BAK_日期_时分;
UPDATE m SET m.DEVICE_ROUTES = b.DEVICE_ROUTES FROM T_DEVICE_MAIN m JOIN T_DEVICE_MAIN_ROUTES_BAK_日期_时分 b ON b.DEVICE_ID = m.DEVICE_ID;
```
