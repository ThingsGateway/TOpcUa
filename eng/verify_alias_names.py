"""从冻结Part17标准声明独立核对别名方法、分类、结构和标准身份，不读取或复制上游实现。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def digest(path):
    """来源和本地声明均按实际字节固定，时间戳不代表已经核对的输入。"""
    return hashlib.sha256(path.read_bytes()).hexdigest()


def build_manifest(root):
    """反查标准方法类型的完整参数及分类组织关系，与手工声明及已有结构逐项比较。"""
    reference = root.parent / "opencode/UA-.NETStandard"
    design = reference / "tools/Opc.Ua.SourceGeneration.Core/Design"
    frozen = json.loads((root / "docs/baseline/protocol-data.json").read_text(encoding="utf-8"))
    hashes = {item["path"].replace("\\", "/"): item["sha256"] for item in frozen["inputs"]}
    inputs = [design / "StandardTypes.xml", design / "StandardTypes.csv"]
    for path in inputs:
        if digest(path) != hashes[path.relative_to(reference).as_posix()]:
            raise ValueError("A frozen alias declaration source changed: " + str(path))
    ns = {"m": "http://opcfoundation.org/UA/ModelDesign.xsd"}
    standard = ET.parse(inputs[0]).getroot()
    definitions = {item.get("SymbolicName"): item for item in standard.findall("m:Method", ns)}
    type_node = standard.find("m:ObjectType[@SymbolicName='AliasNameCategoryType']", ns)
    identities = {row[0]: int(row[1]) for row in csv.reader(inputs[1].read_text(encoding="utf-8-sig").splitlines())}
    catalog = {item.get("Name"): int(item.get("Value"), 0)
               for item in ET.parse(root / "schema/StandardIdentifiers.xml").getroot().find("Group[@Name='UaNodeIds']")}
    declaration = root / "schema/AliasNames.xml"
    actual = ET.parse(declaration).getroot()
    names = ("FindAlias", "FindAliasVerbose", "AddAliasesToCategory", "DeleteAliasesFromCategory")
    if actual.tag != "AliasNames" or actual.attrib or tuple(item.get("Name") for item in actual.findall("Method")) != names:
        raise ValueError("The alias declaration does not exactly cover the reviewed method set.")
    methods = []
    checked = {}
    for item in actual.findall("Method"):
        name = item.get("Name")
        model = type_node.find("m:Children/m:Method[@SymbolicName='" + name + "']", ns)
        definition = definitions[model.get("TypeDefinition")]
        parameters = []
        for direction in ("Input", "Output"):
            for argument in definition.findall("m:" + direction + "Arguments/m:Argument", ns):
                rank = argument.get("ValueRank", "Scalar")
                if rank not in {"Scalar", "Array"}:
                    raise ValueError("An unreviewed alias value rank requires explicit implementation.")
                parameters.append((direction, {"Name": argument.get("Name"), "Type": argument.get("DataType").split(":")[-1],
                    "Rank": "Scalar" if rank == "Scalar" else "OneDimension"}))
        if [(argument.tag, argument.attrib) for argument in item] != parameters or item.get("Result") != parameters[-1][1]["Type"]:
            raise ValueError("An alias method signature differs from the frozen standard: " + name)
        if set(item.attrib) != {"Name", "Result", "Description"} or not item.get("Description", "").strip():
            raise ValueError("An alias method has missing or unknown metadata: " + name)
        for prefix in ("AliasNameCategoryType", "AliasNameCategoryType_SubAliasNameCategories_Placeholder", "Aliases", "TagVariables", "Topics"):
            for suffix in ("", "_InputArguments", "_OutputArguments"):
                symbolic = prefix + "_" + name + suffix
                if catalog[symbolic.replace("_", "")] != identities[symbolic]:
                    raise ValueError("An alias method identity differs from the frozen standard: " + symbolic)
                checked[symbolic] = identities[symbolic]
        methods.append({"name": name, "methodType": model.get("TypeDefinition"), "modellingRule": model.get("ModellingRule"),
            "parameters": [{"direction": direction, **attributes} for direction, attributes in parameters]})
    categories = []
    if tuple(item.get("Name") for item in actual.findall("Category")) != ("Aliases", "TagVariables", "Topics") or len(actual) != len(names) + 3:
        raise ValueError("The standard alias category set contains missing, reordered or unknown declarations.")
    for item in actual.findall("Category"):
        name = item.get("Name")
        model = standard.find("m:Object[@SymbolicName='" + name + "']", ns)
        reference_node = model.find("m:References/m:Reference[@IsInverse='true']", ns)
        parent = reference_node.find("m:TargetId", ns).text.split(":")[-1]
        if item.attrib != {"Name": name, "Parent": parent}:
            raise ValueError("An alias category parent differs from the standard: " + name)
        categories.append({"name": name, "parent": parent, "typeDefinition": model.get("TypeDefinition")})
    protocol_path = root / "schema/ProtocolSchema.xml"
    protocol = ET.parse(protocol_path).getroot()
    structures = []
    for name in ("AliasNameDataType", "AliasNameVerboseDataType"):
        model = standard.find("m:DataType[@SymbolicName='" + name + "']", ns)
        fields = [{"Name": field.get("Name"), "Type": field.get("DataType").split(":")[-1],
            "Array": str(field.get("ValueRank") == "Array").lower()} for field in model.findall("m:Fields/m:Field", ns)]
        local = protocol.find("Type[@Name='" + name + "']")
        if [field.attrib for field in local.findall("Field")] != fields:
            raise ValueError("An alias wire structure differs from the standard: " + name)
        for attribute, suffix in (("DataTypeId", ""), ("BinaryId", "_Encoding_DefaultBinary"), ("XmlId", "_Encoding_DefaultXml")):
            if int(local.get(attribute)) != identities[name + suffix]:
                raise ValueError("An alias structure encoding identity differs from the standard: " + name)
        structures.append({"name": name, "fields": fields})
    for symbolic in ("AliasNameType", "AliasNameCategoryType", "AliasFor", "AliasNameCategoryType_Alias_Placeholder",
                     "AliasNameCategoryType_SubAliasNameCategories_Placeholder", "AliasNameCategoryType_SubAliasNameCategories_Placeholder_LastChange",
                     "AliasNameCategoryType_LastChange", "Aliases", "Aliases_LastChange", "TagVariables", "TagVariables_LastChange", "Topics", "Topics_LastChange"):
        if catalog[symbolic.replace("_", "")] != identities[symbolic]:
            raise ValueError("A standard alias identity differs: " + symbolic)
        checked[symbolic] = identities[symbolic]
    return {"referenceCommit": frozen["referenceCommit"], "codeImported": False,
        "inputs": [{"path": path.relative_to(reference).as_posix(), "sha256": digest(path)} for path in inputs],
        "declarations": declaration.relative_to(root).as_posix(), "declarationsSha256": digest(declaration),
        "protocolSha256": digest(protocol_path), "methods": methods, "categories": categories, "structures": structures, "identities": checked}


def verify_alias_names():
    """正常验证只比较已审核来源清单，显式更新才写入新的固定数据摘要。"""
    parser = argparse.ArgumentParser(description="Verify Part17 aliases against frozen standard declarations.")
    parser.add_argument("--update", action="store_true", help="Write the reviewed alias source manifest.")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    manifest = build_manifest(root)
    destination = root / "docs/baseline/alias-names.json"
    if args.update:
        destination.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    elif not destination.exists() or json.loads(destination.read_text(encoding="utf-8")) != manifest:
        raise ValueError("The alias source manifest is absent or stale; review changes before using --update.")
    print(f"Verified {len(manifest['methods'])} alias methods, {len(manifest['categories'])} categories and {len(manifest['identities'])} identities; codeImported=false.")


if __name__ == "__main__":
    verify_alias_names()
