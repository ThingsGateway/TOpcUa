"""将标准字段、数值和服务编号整理为生成器输入，不读取或导入任何 C# 实现。"""

import csv
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def local_name(value):
    """数据声明中的 QName 只在已冻结的标准 UA 命名空间内解析。"""
    return value.split(":")[-1]


def model_kind(item, declarations):
    """按标准父链识别结构、枚举和标量别名，不从类型名字猜测线格式。"""
    parent = local_name(item.get("BaseType", ""))
    if item.get("IsOptionSet") == "true" or parent == "Enumeration":
        return "Enum"
    visited = set()
    while parent in declarations:
        if parent in visited:
            raise ValueError("Cyclic standard data type inheritance: " + parent)
        visited.add(parent)
        parent = local_name(declarations[parent].get("BaseType", ""))
    return "Type" if parent == "Structure" else "Alias"


def append_model_declaration(schema, item, declarations, namespace):
    """提取字段顺序、可选存在位和枚举位宽；不导入生成选项或任何实现文件。"""
    name = item.get("SymbolicName")
    parent = local_name(item.get("BaseType", ""))
    kind = model_kind(item, declarations)
    if kind == "Alias":
        ET.SubElement(schema, kind, {"Name": name, "Type": parent})
        return
    if kind == "Enum":
        attributes = {"Name": name, "Storage": "Int32" if parent == "Enumeration" else parent,
                      "Flags": item.get("IsOptionSet", "false")}
        target = ET.SubElement(schema, kind, attributes)
        for field in item.findall("m:Fields/m:Field", namespace):
            number = str(int(field.get("BitMask"), 16)) if field.get("BitMask") else field.get("Identifier")
            ET.SubElement(target, "Value", {"Name": field.get("Name"), "Number": number})
        return
    attributes = {"Name": name, "Kind": "Union" if name == "Union" else "Type", "Abstract": item.get("IsAbstract", "false")}
    if parent != "Structure":
        attributes["Base"] = parent
    target = ET.SubElement(schema, kind, attributes)
    for field in item.findall("m:Fields/m:Field", namespace):
        rank = field.get("ValueRank", "Scalar")
        if rank not in {"Scalar", "Array"}:
            raise ValueError("Unsupported standard field rank: " + name + "." + field.get("Name"))
        attributes = {"Name": field.get("Name"), "Type": local_name(field.get("DataType")),
                      "Array": str(rank == "Array").lower()}
        if field.get("IsOptional") == "true":
            attributes["Optional"] = "true"
        ET.SubElement(target, "Field", attributes)


def freeze_protocol_data():
    """保留标准线格式顺序，剔除 SDK 生成选项、文档模板及运行时代码。"""
    root = Path(__file__).resolve().parents[1]
    reference = root.parent / "opencode" / "UA-.NETStandard"
    design = reference / "tools" / "Opc.Ua.SourceGeneration.Core" / "Design"
    source = design / "UA Core Services.xml"
    standard = design / "StandardTypes.xml"
    builtin = design / "BuiltInTypes.xml"
    nodeset = reference / "src" / "Opc.Ua.Core" / "Schema" / "Opc.Ua.NodeSet.xml"
    identifiers = design / "StandardTypes.csv"
    document = ET.parse(source).getroot()
    ns = {"o": "http://opcfoundation.org/UA/TypeDictionary/"}
    schema = ET.Element("Protocol", {"Namespace": "http://opcfoundation.org/UA/", "Version": document.get("TargetVersion")})
    for item in document:
        kind = item.tag.rsplit("}", 1)[-1]
        name = item.get("Name")
        if kind == "TypeDeclaration":
            ET.SubElement(schema, "Alias", {"Name": name, "Type": item.get("SourceType").split(":")[-1]})
        elif kind == "EnumeratedType":
            enumeration = ET.SubElement(schema, "Enum", {"Name": name, "Storage": item.get("BaseType", "Int32").split(":")[-1], "Flags": item.get("IsOptionSet", "false")})
            for value in item.findall("o:Value", ns):
                number = str(int(value.get("BitMask"), 16)) if value.get("BitMask") else value.get("Value")
                ET.SubElement(enumeration, "Value", {"Name": value.get("Name"), "Number": number})
        elif kind in {"ComplexType", "ServiceType"}:
            definitions = [(name, item, "Type")] if kind == "ComplexType" else [
                (name + "Request", item.find("o:Request", ns), "Request"),
                (name + "Response", item.find("o:Response", ns), "Response")]
            for type_name, definition, category in definitions:
                attributes = {"Name": type_name, "Kind": category}
                if item.get("BaseType"):
                    attributes["Base"] = item.get("BaseType").split(":")[-1]
                model = ET.SubElement(schema, "Type", attributes)
                for field in definition:
                    if field.tag.rsplit("}", 1)[-1] not in {"Field", "Parameter"}:
                        continue
                    ET.SubElement(model, "Field", {"Name": field.get("Name"), "Type": field.get("DataType").split(":")[-1], "Array": str(field.get("ValueRank") == "0").lower()})
            if kind == "ServiceType":
                ET.SubElement(schema, "Service", {"Name": name})
    namespace = {"m": "http://opcfoundation.org/UA/ModelDesign.xsd"}
    standard_document = ET.parse(standard).getroot()
    standard_types = {item.get("SymbolicName"): item for item in standard_document.findall("m:DataType", namespace)}
    selected = {name for name, item in standard_types.items() if item.get("PartNo") != "14"}
    # 配置文件正文使用Part14定义的通用二进制外壳，其依赖属于Part12必需格式。
    selected.add("UABinaryFileDataType")
    pending = list(selected)
    while pending:
        item = standard_types[pending.pop()]
        dependencies = [local_name(item.get("BaseType", ""))] + [local_name(field.get("DataType", ""))
            for field in item.findall("m:Fields/m:Field", namespace)]
        for dependency in dependencies:
            if dependency in standard_types and dependency not in selected:
                selected.add(dependency)
                pending.append(dependency)
    builtin_document = ET.parse(builtin).getroot()
    for item in builtin_document.findall("m:DataType", namespace):
        name = item.get("SymbolicName")
        if name == "NamingRuleType":
            append_model_declaration(schema, item, {}, namespace)
        elif name in {"BaseDataType", "Number", "Integer", "UInteger", "Enumeration", "Structure", "Image", "Decimal"}:
            storage = {"BaseDataType": "Variant", "Number": "Variant", "Integer": "Variant", "UInteger": "Variant",
                       "Enumeration": "Int32", "Structure": "ExtensionObject", "Image": "ByteString", "Decimal": "DecimalDataType"}[name]
            ET.SubElement(schema, "Alias", {"Name": name, "Type": storage})
        else:
            ET.SubElement(schema, "Identity", {"Name": name})
    for name, item in standard_types.items():
        if name in selected:
            if item.get("NoEncodings") == "true":
                raise ValueError("A selected standard type has no standalone encoding: " + name)
            append_model_declaration(schema, item, standard_types, namespace)
    id_values = {row[0]: row[1] for row in csv.reader(identifiers.read_text(encoding="utf-8-sig").splitlines()) if len(row) >= 2}
    nodeset_document = ET.parse(nodeset).getroot()
    node_namespace = {"u": "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd"}
    standard_nodes = {item.get("NodeId"): item for item in nodeset_document.findall("u:UADataType", node_namespace)}
    for model in schema:
        name = model.get("Name")
        if model.tag == "Service":
            continue
        model.set("DataTypeId", id_values.get(name, "0"))
        node = standard_nodes.get("i=" + model.get("DataTypeId"))
        if node is not None:
            model.set("InAddressSpace", "true")
            model.set("Abstract", node.get("IsAbstract", "false"))
            parents = [reference.text for reference in node.findall("u:References/u:Reference", node_namespace)
                       if reference.get("ReferenceType") == "HasSubtype" and reference.get("IsForward") == "false"]
            if len(parents) > 1:
                raise ValueError("A standard data type has multiple parents: " + name)
            model.set("ParentId", parents[0].removeprefix("i=") if parents else "0")
            definition = node.find("u:Definition", node_namespace)
            if model.tag == "Enum" and definition is not None:
                model.set("Flags", definition.get("IsOptionSet", "false"))
                if definition.get("IsOptionSet") == "true":
                    storage_name = next(key for key, value in id_values.items() if value == model.get("ParentId"))
                    model.set("Storage", storage_name)
                for field in definition.findall("u:Field", node_namespace):
                    ET.SubElement(model, "NodeValue", {"Name": field.get("Name"), "Number": field.get("Value")})
        if model.tag == "Type":
            model.set("BinaryId", id_values.get(name + "_Encoding_DefaultBinary", "0"))
            model.set("XmlId", id_values.get(name + "_Encoding_DefaultXml", "0"))
    destination = root / "schema" / "ProtocolSchema.xml"
    destination.parent.mkdir(parents=True, exist_ok=True)
    ET.indent(schema, space="  ")
    ET.ElementTree(schema).write(destination, encoding="utf-8", xml_declaration=True)
    baseline = root / "docs" / "baseline"
    baseline.mkdir(parents=True, exist_ok=True)
    inventory = []
    for item in document:
        kind = item.tag.rsplit("}", 1)[-1]
        name = item.get("Name")
        if kind not in {"TypeDeclaration", "EnumeratedType", "ComplexType", "ServiceType"}:
            continue
        for type_name in [name + "Request", name + "Response"] if kind == "ServiceType" else [name]:
            inventory.append({"name": type_name, "source": source.name, "part": item.get("PartNo"),
                              "version": document.get("TargetVersion"), "included": True,
                              "kind": {"TypeDeclaration": "Alias", "EnumeratedType": "Enum"}.get(kind, "Type"),
                              "reason": "Core Client/Server service and value declarations", "baseType": local_name(item.get("BaseType", "")),
                              "dataTypeId": int(id_values[type_name]), "noEncodings": False})
    for source_path, source_document, items in [(builtin, builtin_document, builtin_document.findall("m:DataType", namespace)),
                                               (standard, standard_document, standard_types.values())]:
        for item in items:
            name = item.get("SymbolicName")
            included = source_path == builtin or name in selected
            inventory.append({"name": name, "source": source_path.name, "part": item.get("PartNo"),
                              "version": source_document.get("Version"), "included": included,
                              "kind": model_kind(item, standard_types) if source_path == standard or name == "NamingRuleType" else "BuiltIn",
                              "reason": "Client/ComplexTypes/Server or shared field dependency" if included else "Standalone Part 14 PubSub extension",
                              "baseType": local_name(item.get("BaseType", "")), "dataTypeId": int(id_values.get(name, "0")),
                              "noEncodings": item.get("NoEncodings") == "true"})
    (baseline / "standard-type-inventory.json").write_text(json.dumps(inventory, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    metadata = {"referenceCommit": "d6fa31bd32b222888396264408e3563f395b2603", "inputVersion": document.get("TargetVersion"),
                "standardVersion": standard_document.get("Version"),
                "inputs": [{"path": str(path.relative_to(reference)), "sha256": hashlib.sha256(path.read_bytes()).hexdigest()} for path in [source, standard, builtin, identifiers, nodeset]],
                "outputSha256": hashlib.sha256(destination.read_bytes()).hexdigest(), "codeImported": False}
    (baseline / "protocol-data.json").write_text(json.dumps(metadata, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    (baseline / "UPSTREAM-LICENSE.txt").write_bytes((reference / "LICENSE").read_bytes())
    print(f"Frozen {len(schema.findall('Type'))} structures, {len(schema.findall('Enum'))} enumerations, "
          f"{len(schema.findall('Alias'))} aliases and {len(schema.findall('Service'))} services; "
          f"{len(selected)}/{len(standard_types)} StandardTypes entries selected; no C# source imported.")


if __name__ == "__main__":
    freeze_protocol_data()
