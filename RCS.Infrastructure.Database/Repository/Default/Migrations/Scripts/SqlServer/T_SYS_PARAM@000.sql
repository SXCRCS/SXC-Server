CREATE TABLE T_SYS_PARAM (
	PARAM_KEY varchar(50) PRIMARY KEY NOT NULL,
	PARAM_VALUE nvarchar(4000) NULL,
	PARAM_VALID varchar(50) NULL,
	PARAM_REMARK nvarchar(1000) NULL,
	CREATE_TIME datetime DEFAULT getdate() NOT NULL,
	UPDATE_TIME datetime DEFAULT getdate() NOT NULL
);
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'系统参数' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_PARAM';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'主键（参数名）' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_PARAM', @level2type=N'COLUMN',@level2name=N'PARAM_KEY';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'参数值' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_PARAM', @level2type=N'COLUMN',@level2name=N'PARAM_VALUE';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'用于限制VALUE的正则式：空表示不限，NULL表示不可用' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_PARAM', @level2type=N'COLUMN',@level2name=N'PARAM_VALID';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'备注' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_PARAM', @level2type=N'COLUMN',@level2name=N'PARAM_REMARK';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录创建时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_PARAM', @level2type=N'COLUMN',@level2name=N'CREATE_TIME';
EXEC sp_addextendedproperty @name=N'MS_Description', @value=N'记录更新时间' , @level0type=N'SCHEMA',@level0name=N'dbo', @level1type=N'TABLE',@level1name=N'T_SYS_PARAM', @level2type=N'COLUMN',@level2name=N'UPDATE_TIME';
INSERT INTO T_SYS_PARAM VALUES (N'account_security', N'0', NULL, N'账号安全性锁定次数，0表示不锁定', getdate(), getdate());
INSERT INTO T_SYS_PARAM VALUES (N'address_security', N'0', NULL, N'地址安全性锁定次数，0表示不锁定', getdate(), getdate());
INSERT INTO T_SYS_PARAM VALUES (N'default_password', N'000000', NULL, N'默认登陆密码', getdate(), getdate());
INSERT INTO T_SYS_PARAM VALUES (N'password_format', N'^\w+$', NULL, N'密码格式（正则式），空表示不限', getdate(), getdate());
INSERT INTO T_SYS_PARAM VALUES (N'password_initial', N'Enable', NULL, N'密码初始化要求：Enable/Disable', getdate(), getdate());
INSERT INTO T_SYS_PARAM VALUES (N'password_timeout', N'0', NULL, N'密码过期时间（天），0表示不过期', getdate(), getdate());
INSERT INTO T_SYS_PARAM VALUES (N'safety_value', N'9', NULL, N'安全参数', getdate(), getdate());
INSERT INTO T_SYS_PARAM VALUES (N'security_log', N'Disable', NULL, N'安全性日志：Enable/Disable', getdate(), getdate());
INSERT INTO T_SYS_PARAM VALUES (N'session_mode', N'Single', NULL, N'Session模式：Single或Multiple', getdate(), getdate());
INSERT INTO T_SYS_PARAM VALUES (N'session_timeout', N'480', NULL, N'Session过期时间（分），0表示不过期', getdate(), getdate());
INSERT INTO T_SYS_PARAM VALUES (N'super_user', N'{"USER_ID":0,"USER_NAME":"超级用户","USER_ACCOUNT":"super","USER_PASSWORD":"91B4D142823F7D20C5F08DF69122DE43F35F057A988D9619F6D3138485C9A203","USER_PASSWORD_TIME":null,"USER_AVATAR":null,"CREATE_TIME":"0001-01-01T00:00:00","UPDATE_TIME":"0001-01-01T00:00:00"}', NULL, N'超级用户', getdate(), getdate());