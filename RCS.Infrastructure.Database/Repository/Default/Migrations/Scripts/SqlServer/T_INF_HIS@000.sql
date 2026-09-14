CREATE TABLE T_INF_HIS (
	INF_ID int PRIMARY KEY IDENTITY(1,1) NOT NULL,
	INF_TYPE varchar(10) NOT NULL,
	INF_SCOPE varchar(10) NOT NULL,
	INF_FUNC varchar(20) NOT NULL,
	INF_UNIQUE varchar(50) NULL,
	INF_MSG ntext NULL,
	INF_TIME datetime NOT NULL,
	LOG_TIME datetime NOT NULL,
	EXEC_INDEX int NOT NULL,
	EXEC_RESULT bit NOT NULL,
	EXEC_REMARK nvarchar(500) NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'接口历史记录' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'自增主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'INF_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'类型：Input/Output' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'INF_TYPE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'作用域' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'INF_SCOPE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'功能描述' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'INF_FUNC';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'唯一标识' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'INF_UNIQUE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'报文' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'INF_MSG';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'接口时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'INF_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'LOG_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'执行次数' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'EXEC_INDEX';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'执行结果' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'EXEC_RESULT';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'执行备注' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'EXEC_REMARK';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_HIS', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';