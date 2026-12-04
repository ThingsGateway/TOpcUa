"""独立核对冻结标准声明的来源、完整范围、字段身份和实际 NodeSet 元数据，不运行生成器或导入上游实现。"""

import csv
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def verify_protocol_data():
    """从官方数据反向检查每一项冻结声明及排除理由，防止只核对总数掩盖类型缺漏。"""
    root = Path(__file__).resolve().parents[1]
    reference = root.parent / "opencode" / "UA-.NETStandard"
    baseline = root / "docs" / "baseline"
    manifest = json.loads((baseline / "protocol-data.json").read_text(encoding="utf-8"))
    if manifest["codeImported"] is not False:
        raise ValueError("Protocol input must contain data declarations only.")
    for item in manifest["inputs"]:
        if hashlib.sha256((reference / item["path"]).read_bytes()).hexdigest() != item["sha256"]:
            raise ValueError("The frozen reference input changed: " + item["path"])
    path = root / "schema" / "ProtocolSchema.xml"
    if hashlib.sha256(path.read_bytes()).hexdigest() != manifest["outputSha256"]:
        raise ValueError("The protocol schema is not the reviewed frozen output.")
    schema = ET.parse(path).getroot()
    declarations = {item.get("Name"): item for item in schema if item.tag != "Service"}
    if len(declarations) != len([item for item in schema if item.tag != "Service"]):
        raise ValueError("Duplicate protocol declarations.")
    inventory = json.loads((baseline / "standard-type-inventory.json").read_text(encoding="utf-8"))
    included = {item["name"] for item in inventory if item["included"]}
    if included != set(declarations) or len(included) != sum(item["included"] for item in inventory):
        raise ValueError("The per-type scope inventory does not exactly cover the protocol declarations.")
    design = reference / "tools" / "Opc.Ua.SourceGeneration.Core" / "Design"
    identifiers = {row[0]: row[1] for row in csv.reader((design / "StandardTypes.csv").read_text(encoding="utf-8-sig").splitlines())}
    namespace = {"m": "http://opcfoundation.org/UA/ModelDesign.xsd"}
    standard = {item.get("SymbolicName"): item for item in ET.parse(design / "StandardTypes.xml").getroot().findall("m:DataType", namespace)}
    builtin = {item.get("SymbolicName") for item in ET.parse(design / "BuiltInTypes.xml").getroot().findall("m:DataType", namespace)}
    if not builtin.issubset(included) or set(standard) != {item["name"] for item in inventory if item["source"] == "StandardTypes.xml"}:
        raise ValueError("The inventory omits a BuiltInTypes or StandardTypes declaration.")
    for name, item in standard.items():
        if item.get("PartNo") != "14" and name not in included:
            raise ValueError("A non-PubSub standard type is missing: " + name)
        if name not in included:
            continue
        dependencies = [item.get("BaseType", "").split(":")[-1]] + [field.get("DataType", "").split(":")[-1]
            for field in item.findall("m:Fields/m:Field", namespace)]
        if any(value in standard and value not in included for value in dependencies):
            raise ValueError("A shared standard field dependency is missing: " + name)
    node_namespace = {"u": "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd"}
    nodes = {item.get("NodeId"): item for item in ET.parse(reference / "src/Opc.Ua.Core/Schema/Opc.Ua.NodeSet.xml").getroot().findall("u:UADataType", node_namespace)}
    for name, item in declarations.items():
        if item.get("DataTypeId") != identifiers[name]:
            raise ValueError("Incorrect standard data type identity: " + name)
        if item.tag == "Type":
            for attribute, suffix in [("BinaryId", "_Encoding_DefaultBinary"), ("XmlId", "_Encoding_DefaultXml")]:
                if item.get(attribute) != identifiers[name + suffix]:
                    raise ValueError("Incorrect standard encoding identity: " + name + "." + attribute)
        node = nodes.get("i=" + identifiers[name])
        if (item.get("InAddressSpace") == "true") != (node is not None):
            raise ValueError("A namespace0 type was invented or omitted: " + name)
        if node is None:
            continue
        parents = [value.text[2:] for value in node.findall("u:References/u:Reference", node_namespace)
                   if value.get("ReferenceType") == "HasSubtype" and value.get("IsForward") == "false"]
        if item.get("ParentId") != (parents[0] if parents else "0") or item.get("Abstract") != node.get("IsAbstract", "false"):
            raise ValueError("Incorrect standard inheritance or abstract state: " + name)
        fields = node.findall("u:Definition/u:Field", node_namespace)
        if item.tag == "Type":
            expected = [(field.get("Name"), field.get("DataType", "i=" + identifiers["BaseDataType"]), field.get("ValueRank", "-1"), field.get("IsOptional", "false")) for field in fields]
            actual = [(field.get("Name"), "i=" + identifiers[{"Variant": "BaseDataType", "ExtensionObject": "Structure"}.get(field.get("Type"), field.get("Type"))],
                       "1" if field.get("Array") == "true" else "-1", field.get("Optional", "false")) for field in item.findall("Field")]
            if actual != expected:
                raise ValueError("Standard node fields differ from the generated wire declaration: " + name)
        elif item.tag == "Enum":
            if [(field.get("Name"), field.get("Value")) for field in fields] != [(value.get("Name"), value.get("Number")) for value in item.findall("NodeValue")]:
                raise ValueError("Incorrect enumeration values or option bit indexes: " + name)
    print(f"Verified {len(declarations)} declarations, {len(inventory)} inventory entries and "
          f"{sum(item.get('InAddressSpace') == 'true' for item in declarations.values())} namespace0 type nodes; no C# source imported.")


if __name__ == "__main__":
    verify_protocol_data()
