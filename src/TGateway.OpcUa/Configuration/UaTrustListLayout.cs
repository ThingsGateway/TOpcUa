using TGateway.OpcUa.Protocol;

namespace TGateway.OpcUa;

/// <summary>一个标准信任目录层级的完整属性及方法，实例与声明分别持有准确身份。</summary>
internal readonly record struct UaTrustListLayout(string Name, UaNodeId Id, UaTrustListProperty[] Properties, UaTrustListMethod[] Methods);
/// <summary>标准属性只读，类型由生成器的固定合同决定。</summary>
internal readonly record struct UaTrustListProperty(string Name, UaNodeId Id, UaNodeId DataType);
/// <summary>标准方法的身份和完整静态签名，运行时只绑定真实处理器。</summary>
internal readonly record struct UaTrustListMethod(string Name, UaNodeId Id, UaNodeId InputId, UaNodeId OutputId, Argument[] Inputs, Argument[] Outputs);
