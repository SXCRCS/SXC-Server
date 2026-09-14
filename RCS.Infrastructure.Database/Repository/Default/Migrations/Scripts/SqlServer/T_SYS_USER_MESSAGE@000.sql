CREATE TABLE T_SYS_USER_MESSAGE (
	MESSAGE_ID int PRIMARY KEY IDENTITY(1,1) NOT NULL,
	MESSAGE_TIME datetime NOT NULL,
	MESSAGE_SOURCE int NOT NULL,
	MESSAGE_TARGET int NOT NULL,
	MESSAGE_SUBJECT nvarchar(100) NOT NULL,
	MESSAGE_CONTENT ntext NULL,
	MESSAGE_FLAG bit NOT NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'系统用户消息' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_MESSAGE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_MESSAGE', @level2type=N'COLUMN',@level2name=N'MESSAGE_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'源' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_MESSAGE', @level2type=N'COLUMN',@level2name=N'MESSAGE_SOURCE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'目标' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_MESSAGE', @level2type=N'COLUMN',@level2name=N'MESSAGE_TARGET';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'主题' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_MESSAGE', @level2type=N'COLUMN',@level2name=N'MESSAGE_SUBJECT';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'内容' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_MESSAGE', @level2type=N'COLUMN',@level2name=N'MESSAGE_CONTENT';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'标记' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_MESSAGE', @level2type=N'COLUMN',@level2name=N'MESSAGE_FLAG';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_MESSAGE', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_USER_MESSAGE', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';