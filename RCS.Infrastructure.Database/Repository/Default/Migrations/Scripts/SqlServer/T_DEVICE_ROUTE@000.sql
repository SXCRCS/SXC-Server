CREATE TABLE T_DEVICE_ROUTE (
	ROUTE_ID int PRIMARY KEY NOT NULL,
	ROUTE_START varchar(10) NOT NULL,
	ROUTE_END varchar(10) NOT NULL,
	ROUTE_WEIGHT int DEFAULT 10 NOT NULL,
	ROUTE_LOAD int DEFAULT 0 NOT NULL,
	ROUTE_STATUS bit DEFAULT 1 NOT NULL,
	ROUTE_FLAG bit DEFAULT 1 NOT NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'设备间路径' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ROUTE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ROUTE', @level2type=N'COLUMN',@level2name=N'ROUTE_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'起点' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ROUTE', @level2type=N'COLUMN',@level2name=N'ROUTE_START';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'终点' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ROUTE', @level2type=N'COLUMN',@level2name=N'ROUTE_END';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'权值' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ROUTE', @level2type=N'COLUMN',@level2name=N'ROUTE_WEIGHT';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'负载' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ROUTE', @level2type=N'COLUMN',@level2name=N'ROUTE_LOAD';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'是否可用' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ROUTE', @level2type=N'COLUMN',@level2name=N'ROUTE_STATUS';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'标记' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ROUTE', @level2type=N'COLUMN',@level2name=N'ROUTE_FLAG';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ROUTE', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ROUTE', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';