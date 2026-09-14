CREATE TABLE T_SYS_MENU (
	MENU_ID int PRIMARY KEY NOT NULL,
	MENU_PARENT_ID int NOT NULL,
	MENU_TYPE varchar(5) NOT NULL,
	MENU_NAME nvarchar(50) NOT NULL,
	MENU_PARAM varchar(50) NULL,
	MENU_ICON varchar(30) NULL,
	MENU_MEDIA varchar(30) NULL,
	MENU_FLAG bit DEFAULT 1 NOT NULL,
	MENU_ORDER int NOT NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'系统菜单' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_MENU';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'编号' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_MENU', @level2type=N'COLUMN',@level2name=N'MENU_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'父级编号' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_MENU', @level2type=N'COLUMN',@level2name=N'MENU_PARENT_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'类型：Menu-菜单项；UI-界面项' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_MENU', @level2type=N'COLUMN',@level2name=N'MENU_TYPE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'名称，国际化需求为key' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_MENU', @level2type=N'COLUMN',@level2name=N'MENU_NAME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'参数：URI 或关键字' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_MENU', @level2type=N'COLUMN',@level2name=N'MENU_PARAM';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'图标' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_MENU', @level2type=N'COLUMN',@level2name=N'MENU_ICON';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'适用媒体（monitor，tablet，mobile）逗号分隔' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_MENU', @level2type=N'COLUMN',@level2name=N'MENU_MEDIA';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'启用标记' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_MENU', @level2type=N'COLUMN',@level2name=N'MENU_FLAG';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'排序，从小到大' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_MENU', @level2type=N'COLUMN',@level2name=N'MENU_ORDER';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_MENU', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_MENU', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';
INSERT INTO T_SYS_MENU VALUES (11, 0, N'Menu', N'routes.visual.scene.title', N'/visual', N'blur_on', N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (12, 0, N'Menu', N'navi.material', NULL, N'widgets', N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1201, 12, N'Menu', N'routes.material.main.title', N'/material', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1202, 12, N'Menu', N'routes.material.category.title', N'/material/category', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1203, 12, N'Menu', N'routes.material.safety.title', N'/material/safety', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (13, 0, N'Menu', N'navi.inbound', NULL, N'archive', N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1301, 13, N'Menu', N'routes.order.title.inbound', N'/order/todo/1', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1302, 13, N'Menu', N'routes.stock.inbound.title', N'/stock/inbound', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (14, 0, N'Menu', N'navi.stock', NULL, N'dns', N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1401, 14, N'Menu', N'navi.palletize', NULL, NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (140101, 1401, N'Menu', N'routes.stock.palletize.title', N'/stock/palletize', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (140102, 1401, N'Menu', N'routes.stock.depalletize.title', N'/stock/depalletize', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (140103, 1401, N'Menu', N'routes.stock.combine.title', N'/stock/combine', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1402, 14, N'Menu', N'routes.stock.block.title', N'/stock/block', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1403, 14, N'Menu', N'navi.inventory', NULL, NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (140301, 1403, N'Menu', N'routes.stock.inventory.title', N'/stock/inventory', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (15, 0, N'Menu', N'navi.outbound', NULL, N'unarchive', N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1501, 15, N'Menu', N'routes.order.title.outbound', N'/order/todo/2', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1502, 15, N'Menu', N'routes.stock.outbound.title', N'/stock/outbound', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1503, 15, N'Menu', N'routes.stock.picking.title', N'/stock/picking', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (16, 0, N'Menu', N'navi.asrs', NULL, N'domain', N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1601, 16, N'Menu', N'routes.device.monitor.title', N'/device/monitor', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1602, 16, N'Menu', N'routes.task.main.title', N'/task', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1603, 16, N'Menu', N'routes.device.instruction.title', N'/device/instruction', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1604, 16, N'Menu', N'routes.task.trigger.title', N'/task/trigger', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1605, 16, N'Menu', N'routes.task.pallet.title', N'/task/pallet', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1606, 16, N'Menu', N'routes.task.disablement.title', N'/task/disablement', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (17, 0, N'Menu', N'navi.dataview', NULL, N'search', N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1701, 17, N'Menu', N'routes.query.stock.title', N'/query/stock', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1702, 17, N'Menu', N'routes.query.overdue.title', N'/query/overdue', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1703, 17, N'Menu', N'routes.query.safety.title', N'/query/safety', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1704, 17, N'Menu', N'routes.query.blocking.title', N'/query/blocking', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1705, 17, N'Menu', N'routes.query.record.title', N'/query/record', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1706, 17, N'Menu', N'routes.query.order.title', N'/query/order', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1707, 17, N'Menu', N'routes.query.interface.title', N'/query/interface', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (18, 0, N'Menu', N'navi.setting', NULL, N'settings', N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1801, 18, N'Menu', N'routes.basic.role.title', N'/basic/role', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1802, 18, N'Menu', N'routes.basic.user.title', N'/basic/user', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());
INSERT INTO T_SYS_MENU VALUES (1803, 18, N'Menu', N'routes.basic.log.title', N'/basic/log', NULL, N'monitor,tablet,mobile', 1, 0, getdate(), getdate());