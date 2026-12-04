using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>一层标准配置文件模型，类型声明与实例分别保存准确身份。</summary>
internal readonly record struct UaConfigurationFileLayout(string Name, UaNodeId Id, UaConfigurationFileProperty[] Properties, UaConfigurationFileMethod[] Methods);
/// <summary>属性的准确数据类型及数组秩由编译期声明生成。</summary>
internal readonly record struct UaConfigurationFileProperty(string Name, UaNodeId Id, UaNodeId DataType, int ValueRank);
/// <summary>方法及参数节点共用同一静态签名，不在运行时解析XML。</summary>
internal readonly record struct UaConfigurationFileMethod(string Name, UaNodeId Id, UaNodeId InputId, UaNodeId OutputId, Argument[] Inputs, Argument[] Outputs);
