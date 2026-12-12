using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace TOpcUa;

/// <summary>
/// 已验证且不向外暴露可变 XML 树的 NodeSet2 文档，可重复绑定不同服务器的命名空间目录。
/// </summary>
public sealed class UaNodeSet
{
    /// <summary>
    /// 模型文件只识别标准 NodeSet2 命名空间，不根据前缀或本地名称猜测根身份。
    /// </summary>
    internal static readonly XNamespace Namespace = UaNodeSetExporter.NodeSetNamespace;

    /// <summary>
    /// 单文档节点数和别名数共同受编码数组预算限制，避免非类型节点绕过容量检查。
    /// </summary>
    private const int MaximumNodes = 100_000;

    /// <summary>
    /// 词法预检和建立 XML 树后不再借用输入缓冲，内部树仅供绑定器读取。
    /// </summary>
    internal XElement Root { get; }

    /// <summary>
    /// 读取时的不可变配额也约束后续值和属性绑定。
    /// </summary>
    internal UaEncodingLimits Limits { get; }

    /// <summary>
    /// 源文件索引零固定标准 URI，导入时按 URI 映射到目标服务器。
    /// </summary>
    public ReadOnlyCollection<string> NamespaceUris { get; }

    /// <summary>
    /// 文件的远程服务器 URI，首项对应源 ServerIndex 一，本地零索引由目标宿主提供。
    /// </summary>
    public ReadOnlyCollection<string> ServerUris { get; }

    /// <summary>
    /// 源文件声明的模型版本与依赖，节点身份尚未绑定到目标服务器。
    /// </summary>
    public ReadOnlyCollection<UaAddressSpaceModel> Models { get; }

    /// <summary>
    /// 固定已验证来源，所有外部集合以独占只读快照公布。
    /// </summary>
    private UaNodeSet(XElement root, UaEncodingLimits limits, List<string> namespaces, List<string> servers, List<UaAddressSpaceModel> models)
    {
        Root = root;
        Limits = limits;
        NamespaceUris = namespaces.AsReadOnly();
        ServerUris = servers.AsReadOnly();
        Models = models.AsReadOnly();
    }

    /// <summary>
    /// 先限制字节、深度、节点与引用数量并禁止 DTD，再取得独占树；错误或取消不触及任何地址空间。
    /// </summary>
    public static UaNodeSet Parse(ReadOnlyMemory<byte> input, UaEncodingLimits? limits = null, CancellationToken cancellationToken = default)
    {
        var budget = limits ?? UaEncodingLimits.Default;
        cancellationToken.ThrowIfCancellationRequested();
        if (input.IsEmpty || input.Length > budget.MaxMessageLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The NodeSet document exceeds its byte limit.");
        try
        {
            using var stream = new MemoryStream(input.ToArray(), false);
            var settings = UaXmlSyntaxValidator.Settings(budget);
            settings.CloseInput = false;
            var nodes = 0;
            var references = 0;
            using (var reader = XmlReader.Create(stream, settings))
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (reader.Depth + (reader.NodeType == XmlNodeType.Element ? 1 : 0) > budget.MaxDepth)
                        throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The NodeSet XML nesting limit was exceeded.");
                    if (reader.NodeType != XmlNodeType.Element) continue;
                    if (reader.Depth == 1 && reader.NamespaceURI == Namespace.NamespaceName && reader.LocalName.StartsWith("UA", StringComparison.Ordinal)
                        && ++nodes > Math.Min(MaximumNodes, budget.MaxArrayLength))
                        throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The NodeSet node count limit was exceeded.");
                    if (reader.LocalName is "Reference" or "Alias" or "Field" && ++references > budget.MaxArrayLength)
                        throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "The NodeSet declaration count limit was exceeded.");
                }
            stream.Position = 0;
            using var documentReader = XmlReader.Create(stream, settings);
            var root = XElement.Load(documentReader, LoadOptions.PreserveWhitespace);
            if (root.Name != Namespace + "UANodeSet")
                throw new UaException(UaStatusCodes.BadDecodingError, "Expected a standard UANodeSet root element.");
            foreach (var container in new[] { "NamespaceUris", "ServerUris", "Models", "Aliases" })
                if (root.Elements(Namespace + container).Take(2).Count() > 1)
                    throw new UaException(UaStatusCodes.BadDecodingError, "A NodeSet directory container is duplicated.");
            var namespaces = new List<string> { UaBinarySchema.UaNamespaceUri };
            var seen = new HashSet<string>(StringComparer.Ordinal) { UaBinarySchema.UaNamespaceUri };
            foreach (var uri in root.Element(Namespace + "NamespaceUris")?.Elements(Namespace + "Uri") ?? Enumerable.Empty<XElement>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(uri.Value) || !seen.Add(uri.Value) || namespaces.Count > ushort.MaxValue)
                    throw new UaException(UaStatusCodes.BadDecodingError, "The NodeSet namespace table contains an invalid or duplicate URI.");
                namespaces.Add(uri.Value);
            }
            var models = new List<UaAddressSpaceModel>();
            var servers = new List<string>();
            var serverSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var uri in root.Element(Namespace + "ServerUris")?.Elements(Namespace + "Uri") ?? Enumerable.Empty<XElement>())
            {
                if (string.IsNullOrWhiteSpace(uri.Value) || !serverSet.Add(uri.Value) || servers.Count >= budget.MaxArrayLength)
                    throw new UaException(UaStatusCodes.BadDecodingError, "The NodeSet server URI table is invalid or duplicated.");
                servers.Add(uri.Value);
            }
            var modelUris = new HashSet<string>(StringComparer.Ordinal);
            foreach (var model in root.Element(Namespace + "Models")?.Elements(Namespace + "Model") ?? Enumerable.Empty<XElement>())
            {
                var uri = Required(model, "ModelUri");
                if (!modelUris.Add(uri) || !seen.Contains(uri))
                    throw new UaException(UaStatusCodes.BadDecodingError, "A NodeSet model URI is duplicated or missing from NamespaceUris.");
                var required = model.Elements(Namespace + "RequiredModel").Select(static item => new UaModelRequirement(
                    Required(item, "ModelUri"), (string?)item.Attribute("Version"), Date(item, "PublicationDate"))).ToArray();
                if (required.Select(static item => item.ModelUri).Distinct(StringComparer.Ordinal).Count() != required.Length)
                    throw new UaException(UaStatusCodes.BadDecodingError, "A NodeSet model dependency is duplicated.");
                models.Add(new(uri, (string?)model.Attribute("Version") ?? string.Empty, Date(model, "PublicationDate"), required, Array.Empty<UaNodeId>()));
            }
            if (models.Count == 0)
                foreach (var uri in namespaces.Skip(1))
                    models.Add(new(uri, string.Empty, null, Array.Empty<UaModelRequirement>(), Array.Empty<UaNodeId>()));
            cancellationToken.ThrowIfCancellationRequested();
            return new(root, budget, namespaces, servers, models);
        }
        catch (Exception exception) when (exception is XmlException or FormatException or OverflowException or ArgumentException)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "The NodeSet document or metadata is invalid.", exception);
        }
    }

    /// <summary>
    /// 必填属性不能以空白代替身份或名称，错误保留 NodeSet 解码状态。
    /// </summary>
    internal static string Required(XElement element, string name) => (string?)element.Attribute(name) is { } value
        && !string.IsNullOrWhiteSpace(value) ? value : throw new UaException(UaStatusCodes.BadDecodingError, "A required NodeSet attribute is missing: " + name);

    /// <summary>
    /// 发布日期统一为 UTC，缺失日期不伪造最低版本约束。
    /// </summary>
    private static DateTime? Date(XElement element, string name) => element.Attribute(name) is { } value
        ? XmlConvert.ToDateTime(value.Value, XmlDateTimeSerializationMode.Utc) : null;
}
