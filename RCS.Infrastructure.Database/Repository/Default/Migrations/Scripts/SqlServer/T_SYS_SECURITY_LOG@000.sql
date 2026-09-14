CREATE TABLE T_SYS_SECURITY_LOG (
	LOG_ID int PRIMARY KEY IDENTITY(1,1) NOT NULL,
	LOG_TAG varchar(10) NOT NULL,
	LOG_TIME datetime NOT NULL,
	LOG_CONTENT varchar(1000) NOT NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'系统安全日志' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY_LOG';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'自增主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY_LOG', @level2type=N'COLUMN',@level2name=N'LOG_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'标签' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY_LOG', @level2type=N'COLUMN',@level2name=N'LOG_TAG';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY_LOG', @level2type=N'COLUMN',@level2name=N'LOG_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'内容' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY_LOG', @level2type=N'COLUMN',@level2name=N'LOG_CONTENT';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY_LOG', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY_LOG', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';