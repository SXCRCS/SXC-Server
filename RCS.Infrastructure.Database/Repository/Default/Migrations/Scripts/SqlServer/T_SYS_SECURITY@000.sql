CREATE TABLE T_SYS_SECURITY (
	SECURITY_ID int PRIMARY KEY IDENTITY(1,1) NOT NULL,
	SECURITY_TYPE varchar(10) NOT NULL,
	SECURITY_VALUE varchar(20) NOT NULL,
	SECURITY_STATUS int NOT NULL,
	SECURITY_TIMESTAMP datetime NOT NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'系统安全' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'自增主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY', @level2type=N'COLUMN',@level2name=N'SECURITY_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'类型' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY', @level2type=N'COLUMN',@level2name=N'SECURITY_TYPE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'值' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY', @level2type=N'COLUMN',@level2name=N'SECURITY_VALUE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'状态' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY', @level2type=N'COLUMN',@level2name=N'SECURITY_STATUS';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'时间戳' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY', @level2type=N'COLUMN',@level2name=N'SECURITY_TIMESTAMP';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_SECURITY', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';