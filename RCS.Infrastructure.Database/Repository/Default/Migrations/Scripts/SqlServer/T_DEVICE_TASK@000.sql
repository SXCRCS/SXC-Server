CREATE TABLE T_DEVICE_TASK (
	TASK_ID int PRIMARY KEY IDENTITY(1,1) NOT NULL,
	TASK_GROUP int NOT NULL,
	TASK_BARCODE varchar(50) NOT NULL,
	TASK_LEVEL int NOT NULL,
	TASK_ORDER int NOT NULL,
	TASK_TYPE varchar(20) NOT NULL,
	TASK_START varchar(20) NOT NULL,
	TASK_START_DEVICE varchar(10) NOT NULL,
	TASK_START_COORD varchar(20) NOT NULL,
	TASK_END varchar(20) NOT NULL,
	TASK_END_DEVICE varchar(10) NOT NULL,
	TASK_END_COORD varchar(20) NOT NULL,
	TASK_PARAMS varchar(100) NULL,
	TASK_ROUTE int NOT NULL,
	TASK_NUMBER int NOT NULL,
	TASK_TIME datetime NOT NULL,
	TASK_STATUS varchar(10) NOT NULL,
	TASK_ERROR nvarchar(100) NULL,
	START_TIME datetime NULL,
	END_TIME datetime NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'设备指令' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'自增主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'组（MANAGE_ID）' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_GROUP';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'条码' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_BARCODE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'优先级' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_LEVEL';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'任务顺序' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_ORDER';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'任务类型' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_TYPE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'起点' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_START';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'起点设备' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_START_DEVICE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'起点坐标' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_START_COORD';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'终点' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_END';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'终点设备' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_END_DEVICE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'终点坐标' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_END_COORD';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'任务参数' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_PARAMS';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'相关路径' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_ROUTE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'流水号' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_NUMBER';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'任务状态' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_STATUS';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'错误' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'TASK_ERROR';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'开始时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'START_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'结束时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'END_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_TASK', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';