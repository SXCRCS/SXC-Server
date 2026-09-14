CREATE TABLE T_SYS_LOG (
	LOG_ID int PRIMARY KEY IDENTITY(1,1) NOT NULL,
	LOG_TIME datetime NOT NULL,
	LOG_MSG nvarchar(50) NOT NULL,
	LOG_USER int NULL,
	LOG_IP varchar(20) NULL,
	LOG_REQ varchar(100) NOT NULL,
	LOG_DATA ntext NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'系统操作日志' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_LOG';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'自增主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_LOG', @level2type=N'COLUMN',@level2name=N'LOG_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_LOG', @level2type=N'COLUMN',@level2name=N'LOG_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'消息' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_LOG', @level2type=N'COLUMN',@level2name=N'LOG_MSG';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'用户' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_LOG', @level2type=N'COLUMN',@level2name=N'LOG_USER';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'终端IP' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_LOG', @level2type=N'COLUMN',@level2name=N'LOG_IP';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'请求信息' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_LOG', @level2type=N'COLUMN',@level2name=N'LOG_REQ';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_LOG', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_LOG', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';