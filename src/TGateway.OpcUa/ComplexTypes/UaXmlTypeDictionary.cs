using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;

namespace TGateway.OpcUa;

/// <summary>
/// 服务器公布的 XML 类型字典；只读取声明和提取文本，不编译远端 XSD、不解析外部地址。
/// </summary>
public sealed class UaXmlTypeDictionary
{
    /// <summary>
    /// W3C XML Schema 声明命名空间，与 UA Types 和节点模型 URI 分别保存。
    /// </summary>
    public const string SchemaNamespace = "http://www.w3.org/2001/XMLSchema";

    /// <summary>
    /// 原始正文和模型树均由当前不可变字典独占，调用方不能修改后继查询结果。
    /// </summary>
    private readonly byte[] _document;

    /// <summary>
    /// 模型树仅在字典生命周期内保留，不生成 CLR 类型或执行远端声明。
    /// </summary>
    private readonly XElement _root;

    /// <summary>
    /// XSD 类型和全局元素属于不同符号空间，同名元素与其类型可以并存。
    /// </summary>
    private readonly Dictionary<string, XElement> _types = new(StringComparer.Ordinal);

    /// <summary>
    /// 按全局元素名称查找描述节点对应的声明，不按 XML 前缀比较身份。
    /// </summary>
    private readonly Dictionary<string, XElement> _elements = new(StringComparer.Ordinal);

    /// <summary>
    /// 每次提取也受解析时的输出预算限制，不允许重复声明放大返回正文。
    /// </summary>
    private readonly UaEncodingLimits _limits;

    /// <summary>
    /// 接收已经完成边界检查的独占输入，目录集合只在构造期间填充。
    /// </summary>
    private UaXmlTypeDictionary(byte[] document, XElement root, UaEncodingLimits limits)
    {
        _document = document;
        _root = root;
        _limits = limits;
        NamespaceUri = root.Attribute("targetNamespace")?.Value ?? string.Empty;
        if (!Uri.TryCreate(NamespaceUri, UriKind.Absolute, out _))
            throw new UaException(UaStatusCodes.BadDecodingError, "XML type dictionary requires an absolute target namespace.");
        var imports = new List<UaXmlSchemaImport>();
        var importNames = new HashSet<string>(StringComparer.Ordinal);
        var declarations = 0;
        foreach (var item in root.Elements())
        {
            if (++declarations > limits.MaxArrayLength)
                throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "XML type dictionary declaration budget exceeded.");
            if (item.Name.NamespaceName != SchemaNamespace)
                continue;
            var local = item.Name.LocalName;
            if (local == "import")
            {
                var uri = item.Attribute("namespace")?.Value ?? string.Empty;
                if (!Uri.TryCreate(uri, UriKind.Absolute, out _) || !importNames.Add(uri))
                    throw new UaException(UaStatusCodes.BadDecodingError, "XML schema imports must have unique absolute namespace URIs.");
                imports.Add(new UaXmlSchemaImport(uri, item.Attribute("schemaLocation")?.Value));
            }
            if (local is not ("complexType" or "simpleType" or "element"))
                continue;
            var name = item.Attribute("name")?.Value;
            if (string.IsNullOrEmpty(name) || !(local == "element" ? _elements : _types).TryAdd(name, item))
                throw new UaException(UaStatusCodes.BadDecodingError, "XML type dictionary contains a missing or duplicate declaration name.");
            XmlConvert.VerifyNCName(name);
        }
        Imports = imports.AsReadOnly();
        TypeNames = new List<string>(_types.Keys).AsReadOnly();
        ElementNames = new List<string>(_elements.Keys).AsReadOnly();
    }

    /// <summary>
    /// XML schema 的 targetNamespace，可以不同于数据类型节点所在的 namespace URI。
    /// </summary>
    public string NamespaceUri { get; }

    /// <summary>
    /// 导入地址仅作为元数据保留，任何读取入口都不会下载或打开它。
    /// </summary>
    public ReadOnlyCollection<UaXmlSchemaImport> Imports { get; }

    /// <summary>
    /// 全局简单和复杂类型名称，保持服务器声明顺序。
    /// </summary>
    public ReadOnlyCollection<string> TypeNames { get; }

    /// <summary>
    /// 描述节点可引用的全局元素名称，与全局类型名称分别索引。
    /// </summary>
    public ReadOnlyCollection<string> ElementNames { get; }

    /// <summary>
    /// 在线描述绑定使用预建索引，逐描述匹配不再线性扫描整个声明目录。
    /// </summary>
    internal bool ContainsDeclaration(string name) => _elements.ContainsKey(name) || _types.ContainsKey(name);

    /// <summary>
    /// 在分配模型树前检查字节和深度；XSD reader 仅校验声明语法，不递归编译类型依赖。
    /// </summary>
    public static UaXmlTypeDictionary Parse(ReadOnlyMemory<byte> document, UaEncodingLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        limits ??= UaEncodingLimits.Default;
        if (document.Length > limits.MaxByteStringLength || document.Length > limits.MaxMessageLength)
            throw new UaException(UaStatusCodes.BadEncodingLimitsExceeded, "XML type dictionary byte budget exceeded.");
        try
        {
            var bytes = document.ToArray();
            var root = UaBinarySchema.ReadDocument(bytes, limits, cancellationToken);
            if (root.Name != XName.Get("schema", SchemaNamespace))
                throw new UaException(UaStatusCodes.BadDecodingError, "Expected an XML Schema type dictionary.");
            using var reader = root.CreateReader();
            XmlSchema.Read(reader, static (_, args) => throw new UaException(UaStatusCodes.BadDecodingError,
                "Invalid XML schema declaration.", args.Exception));
            cancellationToken.ThrowIfCancellationRequested();
            return new UaXmlTypeDictionary(bytes, root, limits);
        }
        catch (Exception exception) when (exception is XmlException or XmlSchemaException or ArgumentException)
        {
            throw new UaException(UaStatusCodes.BadDecodingError, "Invalid XML type dictionary.", exception);
        }
    }

    /// <summary>
    /// 返回原始正文的独占副本，或保留命名空间和导入的单项声明；未知名称返回 null。
    /// </summary>
    public byte[]? GetSchema(string? name = null)
    {
        if (name == null)
            return (byte[])_document.Clone();
        _elements.TryGetValue(name, out var element);
        _types.TryGetValue(name, out var type);
        if (element == null && type == null)
            return null;
        if (element != null)
            type = null;
        if (element?.Attribute("type") is { } reference)
        {
            var separator = reference.Value.IndexOf(':');
            var prefix = separator < 0 ? string.Empty : reference.Value[..separator];
            var uri = prefix.Length == 0 ? element.GetDefaultNamespace() : element.GetNamespaceOfPrefix(prefix);
            if (uri?.NamespaceName == NamespaceUri)
                _types.TryGetValue(reference.Value[(separator + 1)..], out type);
        }
        var extracted = new XElement(_root.Name, _root.Attributes());
        foreach (var item in _root.Elements())
            if (item.Name.NamespaceName == SchemaNamespace && item.Name.LocalName is "import" or "include" or "redefine")
                extracted.Add(new XElement(item));
        if (type != null)
            extracted.Add(new XElement(type));
        if (element != null)
            extracted.Add(new XElement(element));
        using var stream = new UaModelExportStream(_limits.MaxMessageLength);
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false, true), CloseOutput = false }))
            extracted.WriteTo(writer);
        return stream.ToArray();
    }
}

/// <summary>
/// XML schema 导入元数据；Location 只记录服务器声明，不构成允许访问的资源地址。
/// </summary>
public sealed record UaXmlSchemaImport(string NamespaceUri, string? Location);
