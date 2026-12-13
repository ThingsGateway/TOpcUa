using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace TOpcUa.TransportBenchmarks;

/// <summary>双方共用模型文档和业务值，各自由原生模型系统完成导入、发现及编解码。</summary>
internal static class ModelContract
{
    /// <summary>独立模型命名空间用于校验导入后节点身份及缓存重建。</summary>
    internal const string NamespaceUri = "urn:topcua:transport:runtime-model";

    /// <summary>运行时变量存放真实复杂类型正文，读写必须经过网络编码。</summary>
    internal const string RuntimeVariable = "RuntimeModel.Value";

    /// <summary>结构中包含中文、补充平面字符及转义字符，禁止以只比较长度替代正文校验。</summary>
    internal const string Label = "模型😀<&\"";

    /// <summary>保留二进制、可选字段、子类型、模型发现和文本编码的独立入口。</summary>
    internal static bool IsWorkload(string workload) => workload is "ModelBinaryPrimitives" or "ModelNodeId"
        or "ModelMatrix" or "ModelOptionalStructure" or "ModelSubtypedFields" or "ModelEnumeration"
        or "ModelOptionSet" or "ModelNodeSet2" or "ModelDataTypeDefinition" or "ModelDictionary103"
        or "ModelStaticModels" or "ModelExportModel" or "ModelRuntimeValues" or "ModelUnknownExtension"
        or "ModelXmlJson" or "ModelCacheInvalidation" or "ModelUnion" or "ModelNested" or "ModelQuota";

    /// <summary>结构身份、编码身份和字段定义属于相同业务文档，不共享任何运行时执行代码。</summary>
    private const string BaseNodeSet = """
        <?xml version="1.0" encoding="utf-8"?>
        <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd" xmlns:uax="http://opcfoundation.org/UA/2008/02/Types.xsd">
          <NamespaceUris><Uri>urn:topcua:transport:runtime-model</Uri></NamespaceUris>
          <Models><Model ModelUri="urn:topcua:transport:runtime-model" Version="1.0.0" PublicationDate="2026-12-10T00:00:00Z" /></Models>
          <UADataType NodeId="ns=1;i=1001" BrowseName="1:Record">
            <DisplayName>Record</DisplayName>
            <References><Reference ReferenceType="i=45" IsForward="false">i=22</Reference><Reference ReferenceType="i=38">ns=1;i=2001</Reference><Reference ReferenceType="i=38">ns=1;i=3001</Reference></References>
            <Definition Name="1:Record"><Field Name="Number" DataType="i=6" /><Field Name="Label" DataType="i=12" /><Field Name="Samples" DataType="i=11" ValueRank="1" /></Definition>
          </UADataType>
          <UADataType NodeId="ns=1;i=1002" BrowseName="1:OptionalRecord">
            <DisplayName>OptionalRecord</DisplayName>
            <References><Reference ReferenceType="i=45" IsForward="false">i=22</Reference><Reference ReferenceType="i=38">ns=1;i=2002</Reference><Reference ReferenceType="i=38">ns=1;i=3002</Reference></References>
            <Definition Name="1:OptionalRecord"><Field Name="Number" DataType="i=6" /><Field Name="Label" DataType="i=12" IsOptional="true" /><Field Name="Samples" DataType="i=11" ValueRank="1" IsOptional="true" /></Definition>
          </UADataType>
          <UADataType NodeId="ns=1;i=1003" BrowseName="1:Container">
            <DisplayName>Container</DisplayName>
            <References><Reference ReferenceType="i=45" IsForward="false">i=22</Reference><Reference ReferenceType="i=38">ns=1;i=2003</Reference><Reference ReferenceType="i=38">ns=1;i=3003</Reference></References>
            <Definition Name="1:Container"><Field Name="Payload" DataType="i=22" AllowSubTypes="true" /></Definition>
          </UADataType>
          <UADataType NodeId="ns=1;i=1004" BrowseName="1:State">
            <DisplayName>State</DisplayName><References><Reference ReferenceType="i=45" IsForward="false">i=29</Reference></References>
            <Definition Name="1:State"><Field Name="Stopped" Value="0" /><Field Name="Running" Value="4" /><Field Name="Faulted" Value="9" /></Definition>
          </UADataType>
          <UADataType NodeId="ns=1;i=1005" BrowseName="1:Flags">
            <DisplayName>Flags</DisplayName><References><Reference ReferenceType="i=45" IsForward="false">i=12755</Reference><Reference ReferenceType="i=38">ns=1;i=2005</Reference><Reference ReferenceType="i=38">ns=1;i=3005</Reference></References>
            <Definition Name="1:Flags" IsOptionSet="true"><Field Name="Read" Value="0" /><Field Name="Write" Value="3" /><Field Name="Alarm" Value="7" /></Definition>
          </UADataType>
          <UAObject NodeId="ns=1;i=2001" BrowseName="0:Default Binary"><DisplayName>Default Binary</DisplayName><References><Reference ReferenceType="i=40">i=76</Reference></References></UAObject>
          <UAObject NodeId="ns=1;i=2002" BrowseName="0:Default Binary"><DisplayName>Default Binary</DisplayName><References><Reference ReferenceType="i=40">i=76</Reference></References></UAObject>
          <UAObject NodeId="ns=1;i=2003" BrowseName="0:Default Binary"><DisplayName>Default Binary</DisplayName><References><Reference ReferenceType="i=40">i=76</Reference></References></UAObject>
          <UAObject NodeId="ns=1;i=2005" BrowseName="0:Default Binary"><DisplayName>Default Binary</DisplayName><References><Reference ReferenceType="i=40">i=76</Reference></References></UAObject>
          <UAObject NodeId="ns=1;i=3001" BrowseName="0:Default XML"><DisplayName>Default XML</DisplayName><References><Reference ReferenceType="i=40">i=76</Reference></References></UAObject>
          <UAObject NodeId="ns=1;i=3002" BrowseName="0:Default XML"><DisplayName>Default XML</DisplayName><References><Reference ReferenceType="i=40">i=76</Reference></References></UAObject>
          <UAObject NodeId="ns=1;i=3003" BrowseName="0:Default XML"><DisplayName>Default XML</DisplayName><References><Reference ReferenceType="i=40">i=76</Reference></References></UAObject>
          <UAObject NodeId="ns=1;i=3005" BrowseName="0:Default XML"><DisplayName>Default XML</DisplayName><References><Reference ReferenceType="i=40">i=76</Reference></References></UAObject>
        </UANodeSet>
        """;

    /// <summary>类型规模由场景入口明确选择，两个宿主必须安装同样数量的真实类型。</summary>
    internal static int TypeCount { get; } = ReadTypeCount();

    /// <summary>旧字典场景隐藏适用类型的定义属性，强制装载器走线上描述链。</summary>
    internal static bool LegacyDictionary => Environment.GetEnvironmentVariable("OPCUA_TRANSPORT_MODEL_DICTIONARY") is "1" or "true";

    /// <summary>冷发现每次重建模型图，热发现复用已验证的原生缓存。</summary>
    internal static bool Cold => (Environment.GetEnvironmentVariable("OPCUA_TRANSPORT_MODEL_CACHE") ?? "cold") == "cold";

    /// <summary>模型图及字典正文在准备阶段生成，加载和发现成本仍归实际业务操作。</summary>
    internal static readonly byte[] NodeSet = CreateNodeSet();

    /// <summary>联合和嵌套模型使用独立字段布局，双方安装与导入同一份实际定义。</summary>
    private static readonly byte[] UnionNodeSet = CreateNodeSet("ModelUnion");

    /// <summary>嵌套字段采用内联结构及结构数组，保持类型总数与规模合同一致。</summary>
    private static readonly byte[] NestedNodeSet = CreateNodeSet("ModelNested");

    /// <summary>按工作负载选择共享模型，防止特殊入口退化成普通记录读写。</summary>
    internal static byte[] NodeSetFor(string workload) => workload switch
    {
        "ModelUnion" => UnionNodeSet,
        "ModelNested" => NestedNodeSet,
        _ => NodeSet
    };

    /// <summary>严格限制具名类型规模，防止遗漏维度被默认为五类型样本。</summary>
    private static int ReadTypeCount()
    {
        var value = Environment.GetEnvironmentVariable("OPCUA_TRANSPORT_MODEL_TYPES") ?? "5";
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count is not (5 or 100 or 1000))
            throw new ArgumentException("The model type count must be 5, 100 or 1000.");
        return count;
    }

    /// <summary>补充结构使用不同身份及字段定义，每个类型都能被独立发现、注册及导出。</summary>
    internal static string TypeName(int index) => index switch
    {
        1 => "Record",
        2 => "OptionalRecord",
        3 => "Container",
        4 => "State",
        5 => "Flags",
        _ => "Record" + index.ToString(CultureInfo.InvariantCulture)
    };

    /// <summary>从共同业务文档生成完整类型图及标准 BinarySchema 描述链。</summary>
    private static byte[] CreateNodeSet(string workload = "")
    {
        var document = XDocument.Parse(BaseNodeSet);
        var root = document.Root!;
        var ns = root.Name.Namespace;
        XNamespace uax = "http://opcfoundation.org/UA/2008/02/Types.xsd";
        if (workload is "ModelUnion" or "ModelNested")
        {
            var container = root.Elements(ns + "UADataType").Single(item => (string?)item.Attribute("NodeId") == "ns=1;i=1003");
            var definition = container.Element(ns + "Definition")!;
            definition.RemoveNodes();
            if (workload == "ModelUnion")
            {
                definition.SetAttributeValue("IsUnion", true);
                foreach (var field in root.Elements(ns + "UADataType").First().Element(ns + "Definition")!.Elements())
                    definition.Add(new XElement(field));
                container.Element(ns + "References")!.Elements(ns + "Reference")
                    .Single(item => (string?)item.Attribute("ReferenceType") == "i=45").Value = "i=12756";
            }
            else
            {
                definition.Add(new XElement(ns + "Field", new XAttribute("Name", "Payload"), new XAttribute("DataType", "ns=1;i=1001")),
                    new XElement(ns + "Field", new XAttribute("Name", "Items"), new XAttribute("DataType", "ns=1;i=1001"), new XAttribute("ValueRank", 1)));
            }
        }
        for (var index = 6; index <= TypeCount; index++)
        {
            var type = new XElement(root.Elements(ns + "UADataType").First());
            type.SetAttributeValue("NodeId", "ns=1;i=" + (1000 + index));
            type.SetAttributeValue("BrowseName", "1:" + TypeName(index));
            type.Element(ns + "DisplayName")!.Value = TypeName(index);
            type.Element(ns + "Definition")!.SetAttributeValue("Name", "1:" + TypeName(index));
            var encodings = type.Element(ns + "References")!.Elements(ns + "Reference").Where(item => (string?)item.Attribute("ReferenceType") == "i=38").ToArray();
            encodings[0].Value = "ns=1;i=" + (2000 + index);
            encodings[1].Value = "ns=1;i=" + (3000 + index);
            root.Add(type);
            foreach (var offset in new[] { 2000, 3000 })
            {
                var encoding = new XElement(root.Elements(ns + "UAObject").First(item => (string?)item.Attribute("NodeId") == "ns=1;i=" + (offset + 1)));
                encoding.SetAttributeValue("NodeId", "ns=1;i=" + (offset + index));
                root.Add(encoding);
            }
        }
        var dictionary = new XElement(ns + "UAVariable", new XAttribute("NodeId", "ns=1;i=5000"),
            new XAttribute("BrowseName", "1:RuntimeDictionary"), new XAttribute("DataType", "i=15"),
            new XElement(ns + "DisplayName", "RuntimeDictionary"),
            new XElement(ns + "References", new XElement(ns + "Reference", new XAttribute("ReferenceType", "i=47"),
                new XAttribute("IsForward", "false"), "i=93"), new XElement(ns + "Reference", new XAttribute("ReferenceType", "i=40"), "i=72")),
            new XElement(ns + "Value", new XElement(uax + "ByteString", Convert.ToBase64String(Dictionary))));
        root.Add(dictionary);
        for (var index = 1; index <= TypeCount; index++)
        {
            if (index is 2 or 3 or 5) continue;
            var type = root.Elements(ns + "UADataType").Single(item => (string?)item.Attribute("NodeId") == "ns=1;i=" + (1000 + index));
            if (LegacyDictionary && index != 4) type.Element(ns + "Definition")!.Remove();
            if (index == 4) continue;
            root.Add(new XElement(ns + "UAVariable", new XAttribute("NodeId", "ns=1;i=" + (6000 + index)),
                new XAttribute("BrowseName", "1:" + TypeName(index)), new XAttribute("DataType", "i=12"),
                new XElement(ns + "DisplayName", TypeName(index)),
                new XElement(ns + "References", new XElement(ns + "Reference", new XAttribute("ReferenceType", "i=47"),
                    new XAttribute("IsForward", "false"), "ns=1;i=5000"),
                    new XElement(ns + "Reference", new XAttribute("ReferenceType", "i=40"), "i=69")),
                new XElement(ns + "Value", new XElement(uax + "String", TypeName(index)))));
            var encoding = root.Elements(ns + "UAObject").Single(item => (string?)item.Attribute("NodeId") == "ns=1;i=" + (2000 + index));
            encoding.Element(ns + "References")!.Add(new XElement(ns + "Reference", new XAttribute("ReferenceType", "i=39"), "ns=1;i=" + (6000 + index)));
        }
        return Encoding.UTF8.GetBytes(document.ToString());
    }

    /// <summary>旧式字典使用完全相同的字段和显式编码身份，由双方原生字典装载器解释。</summary>
    private const string BaseDictionary = """
        <opc:TypeDictionary xmlns:opc="http://opcfoundation.org/BinarySchema/" xmlns:ua="http://opcfoundation.org/UA/" xmlns:tns="urn:topcua:transport:runtime-model" TargetNamespace="urn:topcua:transport:runtime-model" DefaultByteOrder="LittleEndian">
          <opc:Import Namespace="http://opcfoundation.org/UA/BuiltInTypes/" />
          <opc:StructuredType Name="Record"><opc:Field Name="Number" TypeName="opc:Int32" /><opc:Field Name="Label" TypeName="opc:String" /><opc:Field Name="NoOfSamples" TypeName="opc:Int32" /><opc:Field Name="Samples" TypeName="opc:Double" LengthField="NoOfSamples" /></opc:StructuredType>
          <opc:EnumeratedType Name="State" LengthInBits="32"><opc:EnumeratedValue Name="Stopped" Value="0" /><opc:EnumeratedValue Name="Running" Value="4" /><opc:EnumeratedValue Name="Faulted" Value="9" /></opc:EnumeratedType>
        </opc:TypeDictionary>
        """;

    /// <summary>字典扩容同样生成完整字段，规模不能仅通过重复访问一个类型代替。</summary>
    internal static byte[] Dictionary
    {
        get
        {
            var document = XDocument.Parse(BaseDictionary);
            var root = document.Root!;
            for (var index = 6; index <= TypeCount; index++)
            {
                var type = new XElement(root.Elements().First(item => item.Name.LocalName == "StructuredType"));
                type.SetAttributeValue("Name", TypeName(index));
                root.Add(type);
            }
            return Encoding.UTF8.GetBytes(document.ToString());
        }
    }

    /// <summary>矩阵及嵌套数组的所有元素随迭代变化，解码必须恢复完整内容。</summary>
    internal static double[] Samples(int iteration) => new[] { (double)iteration, iteration + .25, -iteration - .5, iteration + .75 };
}
