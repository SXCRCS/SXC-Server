CREATE TABLE T_INF_OUTPUT (
	OUTPUT_ID int PRIMARY KEY IDENTITY(1,1) NOT NULL,
	OUTPUT_TIME datetime NOT NULL,
	OUTPUT_TIMEOUT int NULL,
	OUTPUT_TARGET varchar(10) NOT NULL,
	OUTPUT_FUNC varchar(20) NOT NULL,
	OUTPUT_UNIQUE varchar(50) NULL,
	OUTPUT_DATA ntext NULL,
	OUTPUT_MSG ntext NULL,
	EXEC_COUNT int NOT NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'接口输出缓冲' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_OUTPUT';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'自增主键' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_OUTPUT', @level2type=N'COLUMN',@level2name=N'OUTPUT_ID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'输出时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_OUTPUT', @level2type=N'COLUMN',@level2name=N'OUTPUT_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'超时时间（ms）' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_OUTPUT', @level2type=N'COLUMN',@level2name=N'OUTPUT_TIMEOUT';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'输出目标' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_OUTPUT', @level2type=N'COLUMN',@level2name=N'OUTPUT_TARGET';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'功能描述' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_OUTPUT', @level2type=N'COLUMN',@level2name=N'OUTPUT_FUNC';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'唯一标识' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_OUTPUT', @level2type=N'COLUMN',@level2name=N'OUTPUT_UNIQUE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'关键数据' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_OUTPUT', @level2type=N'COLUMN',@level2name=N'OUTPUT_DATA';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'报文' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_OUTPUT', @level2type=N'COLUMN',@level2name=N'OUTPUT_MSG';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'执行计数' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_OUTPUT', @level2type=N'COLUMN',@level2name=N'EXEC_COUNT';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_OUTPUT', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_INF_OUTPUT', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';