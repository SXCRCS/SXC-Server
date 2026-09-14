CREATE TABLE T_SYS_ROLE_MENU (
	REL_ID int PRIMARY KEY IDENTITY(1,1) NOT NULL,
	ROLE_ID int NOT NULL,
	MENU_ID int NOT NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'系统角色菜单' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_ROLE_MENU';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_ROLE_MENU', @level2type=N'COLUMN',@level2name=N'REL_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'角色' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_ROLE_MENU', @level2type=N'COLUMN',@level2name=N'ROLE_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'菜单项' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_ROLE_MENU', @level2type=N'COLUMN',@level2name=N'MENU_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_ROLE_MENU', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_ROLE_MENU', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';