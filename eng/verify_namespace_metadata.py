"""从冻结Part5模型独立核对元数据字段、占位身份及导出方法，仅使用标准声明。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def digest(path):
    """来源与本地声明均使用实际字节摘要，不能用文件名代替版本。"""
    return hashlib.sha256(path.read_bytes()).hexdigest()


def build_manifest(root):
    """完整对照七个必选和五个可选属性，逐项核对三套字段身份及标准文件合同。"""
    reference = root.parent / "opencode/UA-.NETStandard"
    design = reference / "tools/Opc.Ua.SourceGeneration.Core/Design"
    frozen = json.loads((root / "docs/baseline/protocol-data.json").read_text(encoding="utf-8"))
    expected = {item["path"].replace("\\", "/"): item["sha256"] for item in frozen["inputs"]}
    inputs = [design / "StandardTypes.xml", design / "StandardTypes.csv"]
    for path in inputs:
        if digest(path) != expected[path.relative_to(reference).as_posix()]:
            raise ValueError("A frozen namespace metadata source changed: " + str(path))
    ns = {"m": "http://opcfoundation.org/UA/ModelDesign.xsd"}
    standard = ET.parse(inputs[0]).getroot()
    metadata = standard.find("m:ObjectType[@SymbolicName='NamespaceMetadataType']", ns)
    namespace_type = standard.find("m:ObjectType[@SymbolicName='NamespacesType']", ns)
    declaration = root / "schema/NamespaceMetadata.xml"
    actual = ET.parse(declaration).getroot()
    if actual.tag != "NamespaceMetadata" or actual.attrib or len(actual.findall("Method")) != 1:
        raise ValueError("The namespace metadata declaration has an unknown root or method set.")
    fields = []
    for field in metadata.findall("m:Children/m:Property", ns):
        fields.append({"Name": field.get("SymbolicName"), "Type": field.get("DataType").split(":")[-1],
                       "Rank": "OneDimension" if field.get("ValueRank") == "Array" else "Scalar",
                       "Optional": str(field.get("ModellingRule") == "Optional").lower()})
    local = [{name: field.get(name) for name in ("Name", "Type", "Rank", "Optional")} for field in actual.findall("Field")]
    if local != fields or len(fields) != 12 or sum(field["Optional"] == "false" for field in fields) != 7:
        raise ValueError("A namespace metadata field type, rank, order or optionality differs from the standard.")
    if len(actual) != len(fields) + 1:
        raise ValueError("The namespace metadata declaration contains an unreviewed element.")
    placeholder = namespace_type.find("m:Children/m:Object[@SymbolicName='NamespaceIdentifier_Placeholder']", ns)
    if placeholder.get("TypeDefinition").split(":")[-1] != "NamespaceMetadataType" or placeholder.get("ModellingRule") != "OptionalPlaceholder":
        raise ValueError("The standard namespace directory placeholder changed.")
    file_node = metadata.find("m:Children/m:Object[@SymbolicName='NamespaceFile']", ns)
    file_type = standard.find("m:ObjectType[@SymbolicName='AddressSpaceFileType']", ns)
    method = file_type.find("m:Children/m:Method[@SymbolicName='ExportNamespace']", ns)
    if file_node.get("TypeDefinition") != "AddressSpaceFileType" or file_node.get("ModellingRule") != "Optional" or file_type.get("BaseType") != "FileType":
        raise ValueError("The namespace file type or modelling rule differs from the standard.")
    if method.get("ModellingRule") != "Optional" or method.findall("m:InputArguments/m:Argument", ns) or method.findall("m:OutputArguments/m:Argument", ns):
        raise ValueError("The namespace export method signature differs from the standard.")
    if actual.find("Method").attrib != {"Name": "ExportNamespace", "Inputs": "0", "Outputs": "0"}:
        raise ValueError("The local namespace export signature differs from the standard.")
    identities = {row[0]: int(row[1]) for row in csv.reader(inputs[1].read_text(encoding="utf-8-sig").splitlines())}
    catalog = {item.get("Name"): int(item.get("Value"), 0) for item in
               ET.parse(root / "schema/StandardIdentifiers.xml").getroot().find("Group[@Name='UaNodeIds']")}
    names = ["NamespaceMetadataType", "NamespacesType", "NamespacesType_NamespaceIdentifier_Placeholder", "Server_Namespaces",
             "OPCUANamespaceMetadata", "AddressSpaceFileType", "AddressSpaceFileType_ExportNamespace"]
    for field in fields:
        names.extend(prefix + "_" + field["Name"] for prefix in ("NamespaceMetadataType", "NamespacesType_NamespaceIdentifier_Placeholder", "OPCUANamespaceMetadata"))
    checked = {}
    for name in names:
        if catalog[name.replace("_", "")] != identities[name]:
            raise ValueError("A namespace metadata identity differs from the standard: " + name)
        checked[name] = identities[name]
    return {"referenceCommit": frozen["referenceCommit"], "codeImported": False,
            "inputs": [{"path": path.relative_to(reference).as_posix(), "sha256": digest(path)} for path in inputs],
            "declaration": declaration.relative_to(root).as_posix(), "declarationSha256": digest(declaration),
            "fields": fields, "namespaceFile": {"type": "AddressSpaceFileType", "optional": True},
            "exportMethod": {"name": "ExportNamespace", "inputs": [], "outputs": []}, "identities": checked}


def verify_namespace_metadata():
    """正常校验只读，显式更新才保存审核后的来源清单，不执行上游实现或任何性能测量。"""
    parser = argparse.ArgumentParser(description="Verify namespace metadata against frozen standard declarations.")
    parser.add_argument("--update", action="store_true", help="Write the reviewed namespace metadata manifest.")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    manifest = build_manifest(root)
    destination = root / "docs/baseline/namespace-metadata.json"
    if args.update:
        destination.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    elif not destination.exists() or json.loads(destination.read_text(encoding="utf-8")) != manifest:
        raise ValueError("The namespace metadata manifest is absent or stale; review before using --update.")
    print(f"Verified 7 mandatory and 5 optional fields, NamespaceFile, ExportNamespace and {len(manifest['identities'])} identities; codeImported=false.")


if __name__ == "__main__":
    verify_namespace_metadata()
