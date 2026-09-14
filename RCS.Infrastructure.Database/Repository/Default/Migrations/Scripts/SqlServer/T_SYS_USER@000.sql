CREATE TABLE T_SYS_USER (
	USER_ID int PRIMARY KEY IDENTITY(1,1) NOT NULL,
	USER_NAME nvarchar(10) NULL,
	USER_ACCOUNT varchar(20) NULL,
	USER_PASSWORD nvarchar(64) NULL,
	USER_AVATAR text NULL,
	USER_PASSWORD_TIME datetime NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'系统用户' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER', @level2type=N'COLUMN',@level2name=N'USER_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'用户名' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER', @level2type=N'COLUMN',@level2name=N'USER_NAME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'账号' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER', @level2type=N'COLUMN',@level2name=N'USER_ACCOUNT';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'密码' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER', @level2type=N'COLUMN',@level2name=N'USER_PASSWORD';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'头像' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER', @level2type=N'COLUMN',@level2name=N'USER_AVATAR';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'密码设置时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER', @level2type=N'COLUMN',@level2name=N'USER_PASSWORD_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';
SET IDENTITY_INSERT T_SYS_USER ON;
INSERT INTO T_SYS_USER (USER_ID, USER_NAME, CREATE_TIME, UPDATE_TIME) VALUES (-1, N'系统', getdate(), getdate());
INSERT INTO T_SYS_USER (USER_ID, USER_NAME, CREATE_TIME, UPDATE_TIME) VALUES (0, N'超级用户', getdate(), getdate());
SET IDENTITY_INSERT T_SYS_USER OFF;