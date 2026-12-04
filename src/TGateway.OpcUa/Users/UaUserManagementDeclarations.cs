using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>一个标准属性的声明/实例身份及准确线形状，运行时与客户端共用源生成目录。</summary>
internal readonly record struct UaUserManagementField(string Name, UaNodeId DeclarationId, UaNodeId InstanceId, UaNodeId DataType, int Rank, bool Optional);

/// <summary>一个标准方法的独立类型、类型成员和实例身份，以及已经生成的有序输入签名。</summary>
internal readonly record struct UaUserManagementMethod(string Name, UaNodeId TypeId, UaNodeId InputTypeId, UaNodeId DeclarationId,
    UaNodeId InputDeclarationId, UaNodeId InstanceId, UaNodeId InputInstanceId, Argument[] Inputs);
