CREATE TABLE T_INF_INPUT (
	INPUT_ID int PRIMARY KEY IDENTITY(1,1) NOT NULL,
	INPUT_TIME datetime NOT NULL,
	INPUT_TIMEOUT int NULL,
	INPUT_SOURCE varchar(10) NOT NULL,
	INPUT_FUNC varchar(20) NOT NULL,
	INPUT_UNIQUE varchar(50) NULL,
	INPUT_DATA ntext NULL,
	INPUT_MSG ntext NULL,
	EXEC_COUNT int NOT NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'接口输入缓冲' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_INPUT';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'自增主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_INPUT', @level2type=N'COLUMN',@level2name=N'INPUT_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'输入时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_INPUT', @level2type=N'COLUMN',@level2name=N'INPUT_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'超时时间（ms）' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_INPUT', @level2type=N'COLUMN',@level2name=N'INPUT_TIMEOUT';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'输入源' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_INPUT', @level2type=N'COLUMN',@level2name=N'INPUT_SOURCE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'功能描述' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_INPUT', @level2type=N'COLUMN',@level2name=N'INPUT_FUNC';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'唯一标识' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_INPUT', @level2type=N'COLUMN',@level2name=N'INPUT_UNIQUE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'关键数据' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_INPUT', @level2type=N'COLUMN',@level2name=N'INPUT_DATA';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'报文' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_INPUT', @level2type=N'COLUMN',@level2name=N'INPUT_MSG';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'执行计数' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_INPUT', @level2type=N'COLUMN',@level2name=N'EXEC_COUNT';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_INPUT', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_INPUT', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';