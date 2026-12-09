using Kean.Domain.Kernel.Models;
using Kean.Infrastructure.Repository.Kernel;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;

namespace Kean.Infrastructure.Repository
{
    public sealed partial class AutoMapper
    {
        private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
        private static DateTime? Utc(DateTime? d) => d is DateTime x ? Utc(x) : null;

        private void ConfigureKernelMappings()
        {
            // 1. WCS_CELL（可空只读实体）-> KernelWcsCellModel
            // shk：源实体改为 KernelWcsCellSource，NULL 原样带到领域模型；作用逻辑：公共实体 WCS_CELL 为非空 int，读 NULL 会变 0【内核集成开发规格§1】
            CreateMap<KernelWcsCellSource, KernelWcsCellModel>()
                .ForMember(m => m.CellCode, o => o.MapFrom(e => e.cell_code))
                .ForMember(m => m.FZ, o => o.MapFrom(e => e.f_z))
                .ForMember(m => m.FX, o => o.MapFrom(e => e.f_x))
                .ForMember(m => m.FY, o => o.MapFrom(e => e.f_y))
                .ForMember(m => m.CellType, o => o.MapFrom(e => e.cell_type))
                .ForMember(m => m.DoubleFork, o => o.MapFrom(e => e.double_fork))
                .ForMember(m => m.GroupDirection, o => o.MapFrom(e => e.GroupDirection))
                .ForMember(m => m.GroupCell, o => o.MapFrom(e => e.group_cell))
                .ForMember(m => m.XSeer, o => o.MapFrom(e => e.x_seer))
                .ForMember(m => m.YSeer, o => o.MapFrom(e => e.y_seer))
                .ForMember(m => m.IsDelete, o => o.MapFrom(e => e.is_delete))
                .ForMember(m => m.CellCodeRms, o => o.MapFrom(e => e.cell_code_rms));

            // 2. sys_dict_data -> KernelDictModel
            CreateMap<sys_dict_data, KernelDictModel>()
                .ForMember(m => m.Code, o => o.MapFrom(e => e.code))
                .ForMember(m => m.Value, o => o.MapFrom(e => e.value));

            // 3. site_config <-> SiteConfigModel
            CreateMap<SiteConfigModel, site_config>()
                .ForMember(e => e.site_id, o => o.MapFrom(m => m.SiteId))
                .ForMember(e => e.config_version, o => o.MapFrom(m => m.ConfigVersion))
                .ForMember(e => e.build_id, o => o.MapFrom(m => m.BuildId))
                .ForMember(e => e.schema_version, o => o.MapFrom(m => m.SchemaVersion))
                .ForMember(e => e.width, o => o.MapFrom(m => m.Width))
                .ForMember(e => e.height, o => o.MapFrom(m => m.Height))
                .ForMember(e => e.tick_ms, o => o.MapFrom(m => m.TickMs))
                .ForMember(e => e.kernel_params_json, o => o.MapFrom(m => m.KernelParamsJson))
                .ForMember(e => e.evasion_params_json, o => o.MapFrom(m => m.EvasionParamsJson))
                .ForMember(e => e.layers_json, o => o.MapFrom(m => m.LayersJson))
                .ForMember(e => e.site_rules_json, o => o.MapFrom(m => m.SiteRulesJson))
                .ForMember(e => e.content_hash, o => o.MapFrom(m => m.ContentHash))
                .ForMember(e => e.published_at_utc, o => o.MapFrom(m => m.PublishedAtUtc))
                .ForMember(e => e.created_by, o => o.MapFrom(m => m.CreatedBy))
                .ReverseMap()
                .ForMember(m => m.PublishedAtUtc, o => o.MapFrom(e => Utc(e.published_at_utc)));

            // 4. cell <-> SiteCellModel
            CreateMap<SiteCellModel, cell>()
                .ForMember(e => e.site_id, o => o.MapFrom(m => m.SiteId))
                .ForMember(e => e.build_id, o => o.MapFrom(m => m.BuildId))
                .ForMember(e => e.layer, o => o.MapFrom(m => m.Layer))
                .ForMember(e => e.cell_idx, o => o.MapFrom(m => m.CellIdx))
                .ForMember(e => e.x, o => o.MapFrom(m => m.X))
                .ForMember(e => e.y, o => o.MapFrom(m => m.Y))
                .ForMember(e => e.cell_code, o => o.MapFrom(m => m.CellCode))
                .ForMember(e => e.cell_type, o => o.MapFrom(m => m.CellType))
                .ForMember(e => e.default_axis, o => o.MapFrom(m => m.DefaultAxis))
                .ForMember(e => e.scarcity_weight, o => o.MapFrom(m => m.ScarcityWeight))
                .ForMember(e => e.no_stop, o => o.MapFrom(m => m.NoStop))
                .ForMember(e => e.key_cell, o => o.MapFrom(m => m.KeyCell))
                .ForMember(e => e.group_code, o => o.MapFrom(m => m.GroupCode))
                .ForMember(e => e.loaded_no_entry, o => o.MapFrom(m => m.LoadedNoEntry))
                .ForMember(e => e.loaded_no_stop, o => o.MapFrom(m => m.LoadedNoStop))
                .ReverseMap();

            // 5. lane <-> SiteLaneModel
            CreateMap<SiteLaneModel, lane>()
                .ForMember(e => e.site_id, o => o.MapFrom(m => m.SiteId))
                .ForMember(e => e.build_id, o => o.MapFrom(m => m.BuildId))
                .ForMember(e => e.layer, o => o.MapFrom(m => m.Layer))
                .ForMember(e => e.lane_id, o => o.MapFrom(m => m.LaneId))
                .ForMember(e => e.axis, o => o.MapFrom(m => m.Axis))
                .ForMember(e => e.allowed_directions, o => o.MapFrom(m => m.AllowedDirections))
                .ForMember(e => e.dead_end, o => o.MapFrom(m => m.DeadEnd))
                .ReverseMap();

            // 6. lane_cell <-> SiteLaneCellModel
            CreateMap<SiteLaneCellModel, lane_cell>()
                .ForMember(e => e.site_id, o => o.MapFrom(m => m.SiteId))
                .ForMember(e => e.build_id, o => o.MapFrom(m => m.BuildId))
                .ForMember(e => e.layer, o => o.MapFrom(m => m.Layer))
                .ForMember(e => e.lane_id, o => o.MapFrom(m => m.LaneId))
                .ForMember(e => e.seq, o => o.MapFrom(m => m.Seq))
                .ForMember(e => e.cell_idx, o => o.MapFrom(m => m.CellIdx))
                .ReverseMap();

            // 7. resource_definition <-> SiteResourceModel
            CreateMap<SiteResourceModel, resource_definition>()
                .ForMember(e => e.site_id, o => o.MapFrom(m => m.SiteId))
                .ForMember(e => e.build_id, o => o.MapFrom(m => m.BuildId))
                .ForMember(e => e.layer, o => o.MapFrom(m => m.Layer))
                .ForMember(e => e.resource_id, o => o.MapFrom(m => m.ResourceId))
                .ForMember(e => e.resource_kind, o => o.MapFrom(m => m.ResourceKind))
                .ForMember(e => e.name, o => o.MapFrom(m => m.Name))
                .ForMember(e => e.policy, o => o.MapFrom(m => m.Policy))
                .ForMember(e => e.capacity, o => o.MapFrom(m => m.Capacity))
                .ForMember(e => e.cells_json, o => o.MapFrom(m => m.CellsJson))
                .ForMember(e => e.params_json, o => o.MapFrom(m => m.ParamsJson))
                .ReverseMap();

            // 8～18、20～23：内核行模型 ⇄ 实体的映射已删除（2026-12-09 合并两层映射，持久化直接使用实体；
            // 原映射经对拍证明是逐字段改名 + 读库标 UTC，见 outputs/ddd-evaluation/mapping-table.tsv 与 KernelEntityUtc）

            // 19. rms_tasks -> BusinessTask
            CreateMap<rms_tasks, BusinessTask>()
                .ConstructUsing(src => new BusinessTask(
                    src.Task_no,
                    src.Relative_task_no,
                    src.task_kind,
                    src.status,
                    src.Start_cell == null ? "" : src.Start_cell.Trim(),
                    src.End_Cell == null ? "" : src.End_Cell.Trim(),
                    src.pallet_barcode,
                    src.task_level,
                    src.create_time,
                    src.Rms_Id,
                    string.IsNullOrWhiteSpace(src.job_id) ? null : src.job_id.Trim()))
                .ForAllMembers(o => o.Ignore());

        }
    }
}
