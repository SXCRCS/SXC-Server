# -*- coding: utf-8 -*-
"""生成四向车设计方案汇总文档到桌面"""
from docx import Document
from docx.shared import Pt, Cm, RGBColor
from docx.enum.text import WD_ALIGN_PARAGRAPH
from docx.enum.table import WD_TABLE_ALIGNMENT
from docx.oxml.ns import qn
from docx.oxml import OxmlElement
import os

FONT = "微软雅黑"
NAVY = RGBColor(0x1F, 0x3A, 0x5F)
BLUE = RGBColor(0x2E, 0x75, 0xB6)
GRAY = RGBColor(0x55, 0x5F, 0x6B)
WHITE = RGBColor(0xFF, 0xFF, 0xFF)

doc = Document()
sec = doc.sections[0]
sec.page_width = Cm(21.0)
sec.page_height = Cm(29.7)
sec.top_margin = Cm(2.0)
sec.bottom_margin = Cm(2.0)
sec.left_margin = Cm(2.1)
sec.right_margin = Cm(2.0)

st = doc.styles['Normal']
st.font.name = FONT
st.font.size = Pt(10.5)
st.element.rPr.rFonts.set(qn('w:eastAsia'), FONT)


def set_run(run, size=10.5, bold=False, color=None):
    run.font.name = FONT
    run.font.size = Pt(size)
    run.font.bold = bold
    rPr = run._element.get_or_add_rPr()
    rFonts = rPr.find(qn('w:rFonts'))
    if rFonts is None:
        rFonts = OxmlElement('w:rFonts')
        rPr.append(rFonts)
    rFonts.set(qn('w:eastAsia'), FONT)
    if color is not None:
        run.font.color.rgb = color


def title(text, sub=None, meta=None):
    p = doc.add_paragraph()
    p.alignment = WD_ALIGN_PARAGRAPH.CENTER
    r = p.add_run(text)
    set_run(r, 20, True, NAVY)
    if sub:
        p2 = doc.add_paragraph()
        p2.alignment = WD_ALIGN_PARAGRAPH.CENTER
        r2 = p2.add_run(sub)
        set_run(r2, 10, False, BLUE)
    if meta:
        p3 = doc.add_paragraph()
        p3.alignment = WD_ALIGN_PARAGRAPH.CENTER
        r3 = p3.add_run(meta)
        set_run(r3, 9, False, GRAY)


def h1(text):
    p = doc.add_paragraph()
    p.paragraph_format.space_before = Pt(14)
    p.paragraph_format.space_after = Pt(6)
    r = p.add_run(text)
    set_run(r, 14, True, NAVY)


def h2(text):
    p = doc.add_paragraph()
    p.paragraph_format.space_before = Pt(9)
    p.paragraph_format.space_after = Pt(4)
    r = p.add_run(text)
    set_run(r, 11.5, True, BLUE)


def para(text, size=10.5):
    p = doc.add_paragraph()
    r = p.add_run(text)
    set_run(r, size)
    p.paragraph_format.space_after = Pt(3)
    p.paragraph_format.line_spacing = 1.25
    return p


def bullet(text, level=0):
    p = doc.add_paragraph(style='List Bullet' if level == 0 else 'List Bullet 2')
    r = p.add_run(text)
    set_run(r, 10.5)
    p.paragraph_format.space_after = Pt(2)
    p.paragraph_format.line_spacing = 1.2


def table(headers, rows, widths=None, header_size=10, body_size=9.5):
    t = doc.add_table(rows=1, cols=len(headers))
    t.style = 'Table Grid'
    t.alignment = WD_TABLE_ALIGNMENT.CENTER
    for i, h in enumerate(headers):
        cell = t.rows[0].cells[i]
        cell.text = ''
        p = cell.paragraphs[0]
        r = p.add_run(h)
        set_run(r, header_size, True, WHITE)
        tcPr = cell._tc.get_or_add_tcPr()
        shd = OxmlElement('w:shd')
        shd.set(qn('w:fill'), '1F3A5F')
        tcPr.append(shd)
    for row in rows:
        cells = t.add_row().cells
        for i, v in enumerate(row):
            cells[i].text = ''
            p = cells[i].paragraphs[0]
            r = p.add_run(str(v))
            set_run(r, body_size)
    if widths:
        t.autofit = False
        tblPr = t._tbl.tblPr
        layout = OxmlElement('w:tblLayout')
        layout.set(qn('w:type'), 'fixed')
        tblPr.append(layout)
        for i, w in enumerate(widths):
            t.columns[i].width = Cm(w)
            for row in t.rows:
                row.cells[i].width = Cm(w)
    # 表头跨页重复
    trPr = t.rows[0]._tr.get_or_add_trPr()
    tblHeader = OxmlElement('w:tblHeader')
    tblHeader.set(qn('w:val'), 'true')
    trPr.append(tblHeader)
    doc.add_paragraph().paragraph_format.space_after = Pt(2)


def note(text):
    p = doc.add_paragraph()
    r = p.add_run("提示：" + text)
    set_run(r, 9, False, GRAY)
    p.paragraph_format.space_after = Pt(6)


title("四向车调度系统设计方案汇总",
      "充电位选取 · 主轨（母轨）/子轨设置 · 提升机对接朝向 · 注意事项",
      "整理依据：StandCodeSXC 当前代码（RCS.Domain.Device / FourWayVehicle 系列）与设计文档 v0.6 / 表结构 v0.3")

h1("一、总体架构与关键概念")
para("四向车（穿梭板）在立体库中沿两根正交轴行走：主轨（母轨）方向与子轨（货位）方向。"
     "调度层的核心设计是把“计划、授权、物理占用”拆成三层，避免一张表承担全部语义。")
table(
    ["概念", "作用", "粒度 / 生命周期"],
    [
        ["reservation（软预约）", "规划期“我打算何时经过哪格”的时间窗承诺；给别的车算路时查看", "整条 Route 每格一行；一次性写入、不续期、过期可删除"],
        ["permit（段许可）", "已授权给某车、但车还没确认走完的段；防两车被许可进同一格", "整段每格一行（segment_seq + seq_in_segment）；签发前同步落盘、随确认滚动释放"],
        ["lease（硬租约）", "车当前物理压着的格，执行期唯一挡人判据", "Footprint 1~2 格；每拍续期、永不自动释放（Suspect/Quarantined 按占用）"],
    ],
    widths=[3.6, 7.3, 5.9])
para("关键语义：LastConfirmedCell（最后确认格，非实时位置）；失联必停（车走不出已许可段，失控边界 = 段长上限）；"
     "Suspect 转态只降级不释放，必须人工确认或位置自洽恢复。")

h1("二、充电位置选取")
h2("2.1 充电位配置与状态")
bullet("配置键 AllChargingPositions：分号分隔的格编码，例如 “01-02-18;02-02-18;03-02-18”（每层若干个充电桩）。")
bullet("充电位状态：空闲 / 被车占用（车辆 current_cell）/ 被预约（已有去充电任务）/ 被禁用（cell_status = 1）。")
bullet("充电位属于全局共享资源，设计上稀缺度权重 ScarcityWeight = 3.0，规划时倾向不在充电位附近 Wait。")
h2("2.2 选取顺序（AutoBettey.FindIdlecCharging 的现行逻辑）")
bullet("① 过滤禁用（cell_status = 1）、过滤已有车占用（正在充电车辆的 current_cell）、过滤已被去充电任务占用的格。")
bullet("② 本层优先：当前层空闲充电位 + 当前层低电量车（低于“不分配任务的电量”优先，其次低于“空闲车电量”）。")
bullet("③ 本层没有满足条件的车 → 跨层调度：电量 < 75% 且跨层充电开关开启时，从其他层选低电量车来充电。")
bullet("④ 没有空闲充电位 → 对已充电车辆生成“结束充电（98）”释放充电桩，再生成新车去充电（97/99）。")
bullet("⑤ 选车兜底：没有低电量车时，选当前层空闲、电量最低的车去充电。")
h2("2.3 电量阈值（代码注释中的策略值，需与现场配置核对）")
table(
    ["阈值", "策略动作"],
    [
        ["5%", "关机保护"],
        ["20%", "低电量保护：自动转手动模式，需遥控到充电位手动充电"],
        ["30%", "不再分配新任务；空闲车直接去充电；有任务车完成当前任务后立即充电"],
        ["60%", "工作电量：空闲 30s（低于 60%）/ 60s（高于 60%）后触发自动充电"],
        ["75%", "换层充电最小电量：≥75% 只支持同层充电；<75% 且跨层开关开启才允许跨层充电"],
        ["90%", "满电电量：配置为“满电自动离开充电桩”时自动断开充电并释放充电桩（否则充到 100%）"],
    ],
    widths=[2.0, 14.8])
bullet("代码 CheckBatteyUsefulStatus：充电中的车要高于“完全不分配任务的电量 + 10”才允许接任务；低于“完全不分配任务的电量”（默认 40）不分配任务。")
h2("2.4 充电相关任务类型")
bullet("97 = 开始充电（StartCharging）；98 = 结束充电（ChargingCompleted）；99 = 充电任务（Charging）。")
bullet("充电任务起点与终点相同（到达充电位任务完成后再单独发送充电命令），与换层（5）、避让（90）任务区分。")
h2("2.5 充电位选取注意事项")
bullet("充电位不要设在主通道咽喉、单巷道或路口——充电车长时间停靠会堵死通道（ScarcityWeight 3.0 的原因）。")
bullet("充电位终点格的硬租约不会自动释放：终点没有“下一格”，必须显式释放（车辆离开/覆盖式重发/人工）。")
bullet("跨层充电需要提升机资源，同一时刻只允许一台车换层；换层电量下限由“允许换层电量”配置。")
bullet("充电配置统一走 ChargingPolicy（SiteMap.ChargingPolicy），避免多模块各自读键——旧项目曾因同一处读错键导致“空闲车电量”配置永久失效。")

h1("三、主轨（母轨）与子轨设置")
h2("3.1 定义与代码对应")
table(
    ["概念", "含义", "代码 / 字段"],
    [
        ["主轨（母轨）", "车的主干道，轮系固有行走轴方向（通常横向 X）", "TravelAxis.Main；TowardX = 1 表示母轨（X 向）"],
        ["子轨", "与主轨正交的货位/支路方向（Y 向）", "TravelAxis.Cross；TowardX = 0 表示子轨（Y 向）"],
        ["格属性", "区分格是子轨还是母轨", "WCSCELL.double_fork：1 = 子轨（母轨为其他取值）"],
        ["任务起终点属性", "判断任务起点/终点是否在母轨", "RmsInstructionsScheduleCommand：startIsMu / endIsMu，1 = 子轨、2 = 母轨"],
        ["车体朝向（电气）", "0 = 子轨方向、1 = 母轨方向", "MDevice.TowardX；VehicleRuntimeStore.TowardX"],
        ["高度", "0 异常；1 低位（子轨内运行）；2 中位（子轨内载货运行）；3 高位（主轨运行 / 通道）", "调度发送任务时按轴与载货状态派生"],
    ],
    widths=[3.2, 6.6, 7.0])
h2("3.2 设置要点")
bullet("主轨用 Road / Lane 类型的格，子轨用货位通道格；cell_type 区分 Road / Lane / Cell / Inbound / Outbound。")
bullet("固定点位配置：“主轨固定起点”（主轨上任务起点）、“层间线固定起点”（层间线对接起点），避免每次算路起点漂移。")
bullet("母轨复用原则：发哪段任务锁哪段、边锁边释放——不要整条主轨锁死（代码注释明确：主轨是复用的）。")
bullet("主轨蠕动（PreProcessing）：任务发不出去且车在主轨时，允许小步蠕动一次，给后续车辆腾出空间。")
bullet("避让搜索：以最近母轨原点为基准，向上/向下最多 7 格、左右各 8 步找避让点；这些步数目前硬编码，建议参数化。")
bullet("入库任务不占用出库主轨（PLogicAlgorithm 里的约束），避免出入库流线互相挤占。")
h2("3.3 朝向与方向规则")
bullet("Heading 是车体朝向，不是行进方向：同轴反向属于 MoveStraight（声明 ReverseTravel 的四向车车体不转、无 Turn90）。")
bullet("异轴（Main ↔ Cross）才产生 Turn90；车体真 180° 旋转仅用于取放朝向要求，禁止用两次 Turn90 拼装。")
bullet("高度为派生量：主轨（Main）恒低位；子轨（Cross）空载中位、载货高位；载货在通道或子轨都必须中位。")
h2("3.4 主轨/子轨注意事项")
bullet("转弯点、路口格、装卸位、换层口一律强制断段——段边界就是安全复核点，不能把车停在路口中间。")
bullet("母轨避让搜索半径、最大步数、降级链必须配置化（设计文档要求不再写死 8/11/20），换场地不能改代码。")
bullet("主轨上行驶时，段尾必须是合法停点（普通 Road 格）；不能停在货位入口、不能停在正对提升机口的位置。")
bullet("入库口/出库口/层间线的“逻辑有货”标记不要写到母轨格上（母轨不改货位状态，避免逻辑占用误判）。")

h1("四、提升机对接")
h2("4.1 提升机模型与配置")
bullet("设备类型 DeviceType.Elevator；参数 coord{n} 保存该层坐标（每层一个码值），conveyor 保存站台号。")
bullet("换层口是地图的 SpecialPoint；提升机是独占资源（Resource），同一时刻只服务一台车，排队由资源租约自然处理。")
bullet("换层任务类型 = 5；提升机换层任务一次只允许走一辆（换层全局互斥）。")
h2("4.2 提升机信号位（sensor 字节按位解析）")
table(
    ["bit", "含义", "用途"],
    [
        ["bit0", "提升机内有货（1 = 有货）", "进车条件：必须为 0（无货）"],
        ["bit1", "楼层/层对准（1 = 已对准）", "进车、出车都必须为 1"],
        ["bit2", "允许四向车进入（1 = 允许）", "进车条件"],
        ["bit3", "允许四向车离开轿厢（1 = 允许）", "出车条件"],
    ],
    widths=[2.0, 7.8, 7.0])
h2("4.3 进车 / 出车条件（代码 SiteSignal 检查）")
bullet("进车：bit0 = 0（提升机无货）+ bit1 = 1（层对准）+ bit2 = 1（允许进入）+ 车当前层与任务层一致。")
bullet("出车：bit1 = 1（层对准目标层）+ bit3 = 1（允许离开）；目标输送机/站台空闲。")
bullet("车进入轿厢后，系统按“车在提升机内、层 = 1”的语义处理，出轿厢后恢复目标层。")
bullet("入车完成写信号 5、出车完成写信号 6（配合上下一条任务与提升机锁释放）。")
h2("4.4 对接朝向")
bullet("进轿厢：车体朝向必须与轿厢轨道方向一致（主轨/Main 轴）；层间线对接时车需处于层间线（主轨）方向。")
bullet("出轿厢：按目标层轨道方向重新判断朝向（TowardX 0 = 子轨/Y、1 = 母轨/X），需要换向则走 Turn90。")
bullet("配套配置：“入库层间线”“入库提升机编号”“层间线固定起点”，确保车在正确的层间线位置与朝向等待。")
h2("4.5 提升机对接注意事项")
bullet("同一时刻只允许一台车换层：换层任务全局互斥，已在换层中的车未完成前不再调度新的换层任务。")
bullet("提升机锁表 T_FORCECHANGELAYER：LockedLift（提升机锁）/ ChangeLayerLocked（车辆换层锁），进出车完成后必须正确释放。")
bullet("换层电量下限“允许换层电量”：低于该电量的车不参与换层；换层充电还需满足 75% 最小电量。")
bullet("换层中不切换、不取消：取消换层可能导致车卡在半层，必须等换层结束并落到目标层合法停点。")
bullet("提升机超时/卡住 → 停滞检测 → 租约转 Suspect（不释放）→ 告警/人工，不能自动清锁。")
bullet("进车前检查：输送线与提升机阻挡落下、层对准、无货无车、不超界；任一不满足只写 remark 等待，不发任务。")

h1("五、关键注意事项汇总（Checklist）")
bullet("配置化：AllChargingPositions、完全不分配任务的电量、空闲车电量、允许换层电量、主轨固定起点、层间线固定起点——全部走配置，不写死。")
bullet("安全边界：失联必停、段长上限 MaxSegmentCells、Suspect 不释放、终点格（充电位/出入口/换层口）显式释放。")
bullet("参数化：母轨搜索半径、避让步数、充电阈值、停滞阈值全部可配置（设计文档明确禁止 8/11/20 这类魔法数）。")
bullet("断段规则：转弯点、路口、装卸位、换层口强制断段；段尾必须是合法停点，不能停在路口中或轿厢内。")
bullet("通信层：心跳只用于在线判定，不参与拍长/调度；位置事件带 Seq 去重，位置只能前进不能回退。")
bullet("调试入口：日志与回放入口保留（BuildId、车态序号、租约持有者），便于定位“为什么这台车不让路/为什么没去充电”。")

h1("六、代码与文档索引")
table(
    ["主题", "代码位置", "设计文档"],
    [
        ["充电选取", "RCS.Domain.Device\\States\\AutoBettey.cs；CommandHandlers\\AutoBatteyCommandHandler.cs；States\\CommonOption.cs（CheckBatteyUsefulStatus）；Enums\\TaskMainType.cs", "通用调度内核 v0.6 §12（ChargingPolicy）；表结构 v0.3 §3.2"],
        ["主轨/子轨", "CommandHandlers\\RmsInstructionsScheduleCommandHandler.cs（startIsMu/endIsMu/TowardX/高度）；States\\PLogicAlgorithm.cs；States\\BiRang.cs；States\\PreProcessing.cs；algorithmKUn\\FloydAlgorithm.cs；Models\\WCSCELL.cs", "通用调度内核 v0.6 §3（Main/Cross、HeightProfile）、§7.4A、§17（可扩展性）；设备适配层 v0.6 §5"],
        ["提升机对接", "CommandHandlers\\RmsInstructionsScheduleCommandHandler.cs（SiteSignal 进/出车）；CommandHandlers\\AutoReceiveFourCommandHandler.cs（写 5/6、提升机锁）；CommandHandlers\\AutoChangeLayerTaskCommandHandler.cs；Repositories\\RmsChangeLayerRepository.cs；CommandHandlers\\AutoSendCommandHandler.cs", "通用调度内核 v0.6 §7.6、§20（换层统一搜索、提升机是资源）；设备适配层 v0.6 §6"],
        ["占用与租约", "docs\\数据库设计-表结构-v0.3.md（lease / permit / reservation）", "通用调度内核 v0.6 §8（ResourceLease）、§8.7A（段许可）"],
    ],
    widths=[2.4, 9.2, 5.2])

note("本文依据当前仓库代码与 v0.6 设计文档整理，部分阈值（电量策略、避让步数）在代码注释中仍为设计值，上线前请与现场配置逐项核对。")
note("建议后续动作：① 充电/换层/母轨搜索参数统一收敛到 SiteMap 配置；② 把 permit/lease 的内存缓存与异步落库补齐；③ 对主轨固定起点、层间线固定起点做配置校验。")

desktop = os.path.join(os.environ['USERPROFILE'], 'Desktop')
out = os.path.join(desktop, '四向车设计方案汇总-充电与轨道及提升机对接.docx')
doc.save(out)
print('SAVED:', out)

