-- shk：调度内核线 C 索引（v0.4 §3.6）；每个索引先判断是否存在，脚本可以重复执行【迁移方案§2.3.9】
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.site_config') AND name = N'IX_site_config_build')
    CREATE INDEX IX_site_config_build ON dbo.site_config (site_id, build_id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.cell') AND name = N'UQ_cell_code')
    CREATE UNIQUE INDEX UQ_cell_code ON dbo.cell (site_id, build_id, layer, cell_code);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.lane_cell') AND name = N'UQ_lane_cell_cell')
    CREATE UNIQUE INDEX UQ_lane_cell_cell ON dbo.lane_cell (site_id, build_id, layer, lane_id, cell_idx);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.zone_cell') AND name = N'IX_zone_cell_cell')
    CREATE INDEX IX_zone_cell_cell ON dbo.zone_cell (site_id, build_id, layer, cell_idx);
