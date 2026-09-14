CREATE TABLE T_SYS_USER_ROLE (
	REL_ID int PRIMARY KEY IDENTITY(1,1) NOT NULL,
	USER_ID int NOT NULL,
	ROLE_ID int NOT NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'系统用户角色' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_ROLE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'自增主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_ROLE', @level2type=N'COLUMN',@level2name=N'REL_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'用户' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_ROLE', @level2type=N'COLUMN',@level2name=N'USER_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'角色' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_ROLE', @level2type=N'COLUMN',@level2name=N'ROLE_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_ROLE', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_ROLE', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';