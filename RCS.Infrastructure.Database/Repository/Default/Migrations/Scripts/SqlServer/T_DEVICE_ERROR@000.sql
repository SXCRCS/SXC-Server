CREATE TABLE T_DEVICE_ERROR (
	ERROR_ID int PRIMARY KEY IDENTITY(1,1) NOT NULL,
	ERROR_DEVICE varchar(10) NOT NULL,
	ERROR_CODE int NOT NULL,
	ERROR_START datetime NOT NULL,
	ERROR_END datetime NOT NULL,
	ERROR_DURATION AS datediff(second,ERROR_START,ERROR_END),
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'设备故障归档' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ERROR';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'自增主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ERROR', @level2type=N'COLUMN',@level2name=N'ERROR_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'设备' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ERROR', @level2type=N'COLUMN',@level2name=N'ERROR_DEVICE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'错误码' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ERROR', @level2type=N'COLUMN',@level2name=N'ERROR_CODE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'开始时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ERROR', @level2type=N'COLUMN',@level2name=N'ERROR_START';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'结束时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ERROR', @level2type=N'COLUMN',@level2name=N'ERROR_END';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'持续时长（秒）' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ERROR', @level2type=N'COLUMN',@level2name=N'ERROR_DURATION';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ERROR', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_DEVICE_ERROR', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';