CREATE TABLE T_DEVICE_MAIN (
	DEVICE_ID varchar(10) PRIMARY KEY NOT NULL,
	DEVICE_TYPE varchar(20) NOT NULL,
	DEVICE_DRIVER varchar(50) NOT NULL,
	DEVICE_PARAMS varchar(1000) DEFAULT '{}' NOT NULL,
	DEVICE_ROUTES varchar(1000) DEFAULT '' NOT NULL,
	DEVICE_CAPACITY int DEFAULT 1 NOT NULL,
	DEVICE_LOADED int DEFAULT 0 NOT NULL,
	DEVICE_STATUS varchar(10) NOT NULL,
	DEVICE_STATUS_TIME datetime DEFAULT getdate() NOT NULL,
	DEVICE_ERROR int DEFAULT 0 NOT NULL,
	DEVICE_TASK int DEFAULT 0 NOT NULL,
	DEVICE_LOCK varchar(100) DEFAULT '' NOT NULL,
	DEVICE_DATA varchar(1000) DEFAULT '{}' NOT NULL,
	DEVICE_FLAG bit DEFAULT 1 NOT NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'设备主数据' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'主键（设备号）' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'类型' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_TYPE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'驱动' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_DRIVER';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'参数' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_PARAMS';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'所属路径（多个以逗号分隔）' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_ROUTES';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'容量（工位数）' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_CAPACITY';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'负载数' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_LOADED';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'状态' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_STATUS';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'状态时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_STATUS_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'错误码' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_ERROR';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'指令号' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_TASK';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'锁定指令（多个以逗号分隔）' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_LOCK';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'实时数据' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_DATA';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'标记' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'DEVICE_FLAG';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_MAIN', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';