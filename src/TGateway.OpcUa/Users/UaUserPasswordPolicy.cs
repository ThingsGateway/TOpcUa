using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>服务器公开的标准密码策略快照，字符长度保持Range的双精度线合同。</summary>
public sealed record UaUserPasswordPolicy(double MinimumLength, double MaximumLength, PasswordOptionsMask Options, UaLocalizedText Restrictions);

/// <summary>客户端一次取得的账户元数据和密码策略，数组由调用方独占。</summary>
public sealed record UaUserManagementConfiguration(UserManagementDataType[] Users, UaUserPasswordPolicy PasswordPolicy);
