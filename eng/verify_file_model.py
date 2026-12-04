"""从冻结标准模型独立核对文件对象全部方法、参数与属性身份，不依赖本项目生成表或上游实现。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def digest(path):
    """以实际输入字节身份固定标准来源与项目声明。"""
    return hashlib.sha256(path.read_bytes()).hexdigest()


def build_manifest(root, reference, declarations):
    """按标准对象归属、BrowseName及方法类型反查全部参数，拒绝遗漏、增项和标量宽度或顺序变化。"""
    baseline = root / "docs/baseline"
    frozen = json.loads((baseline / "protocol-data.json").read_text(encoding="utf-8"))
    design = reference / "tools/Opc.Ua.SourceGeneration.Core/Design"
    inputs = [design / "StandardTypes.xml", design / "StandardTypes.csv"]
    frozen_hashes = {item["path"].replace("\\", "/"): item["sha256"] for item in frozen["inputs"]}
    for path in inputs:
        if digest(path) != frozen_hashes[path.relative_to(reference).as_posix()]:
            raise ValueError("A frozen file-model source changed: " + str(path))
    ns = {"m": "http://opcfoundation.org/UA/ModelDesign.xsd"}
    standard = ET.parse(inputs[0]).getroot()
    methods = {item.get("SymbolicName"): item for item in standard.findall("m:Method", ns)}
    identifiers = {row[0]: row[1] for row in csv.reader(inputs[1].read_text(encoding="utf-8-sig").splitlines())}
    catalog = {item.get("Name"): int(item.get("Value"), 0)
               for item in ET.parse(root / "schema/StandardIdentifiers.xml").getroot().find("Group[@Name='UaNodeIds']")}
    expected, entries, properties = [], [], []
    for owner in ("FileType", "FileDirectoryType", "TemporaryFileTransferType"):
        node = standard.find("m:ObjectType[@SymbolicName='" + owner + "']", ns)
        if node is None:
            raise ValueError("The frozen standard file type is missing: " + owner)
        if catalog[owner] != int(identifiers[owner]):
            raise ValueError("The generated file type identity differs from the standard: " + owner)
        for declaration in node.findall("m:Children/m:Method", ns):
            symbolic = owner + "_" + declaration.get("SymbolicName")
            method = ET.Element("Method", {"Type": owner, "Id": symbolic.replace("_", ""),
                "Name": declaration.findtext("m:BrowseName", declaration.get("SymbolicName"), ns)})
            definition = methods[declaration.get("TypeDefinition")]
            identities = [(method.get("Id"), symbolic)]
            parameters = []
            for direction in ("Input", "Output"):
                arguments = definition.findall("m:" + direction + "Arguments/m:Argument", ns)
                if arguments:
                    standard_id = symbolic + "_" + direction + "Arguments"
                    local_id = standard_id.replace("_", "")
                    method.set(direction + "Id", local_id)
                    identities.append((local_id, standard_id))
                for argument in arguments:
                    if argument.get("ValueRank", "Scalar") != "Scalar":
                        raise ValueError("A file parameter requires an explicitly reviewed non-scalar contract.")
                    value = {"Name": argument.get("Name"), "Type": argument.get("DataType").split(":")[-1]}
                    ET.SubElement(method, direction, value)
                    parameters.append({"direction": direction, **value})
            for local_id, standard_id in identities:
                if catalog[local_id] != int(identifiers[standard_id]):
                    raise ValueError("The file method or argument identity differs from the standard: " + local_id)
            expected.append(method)
            entries.append({"owner": owner, "method": method.get("Name"), "symbolicName": symbolic,
                "id": int(identifiers[symbolic]), "methodType": declaration.get("TypeDefinition"), "parameters": parameters})
        for item in node.findall("m:Children/m:Property", ns):
            symbolic = owner + "_" + item.get("SymbolicName")
            if catalog[symbolic.replace("_", "")] != int(identifiers[symbolic]):
                raise ValueError("The file property identity differs from the standard: " + symbolic)
            properties.append({"owner": owner, "name": item.get("SymbolicName"), "id": int(identifiers[symbolic]),
                "dataType": item.get("DataType").split(":")[-1], "valueRank": item.get("ValueRank", "Scalar"),
                "modellingRule": item.get("ModellingRule", "Mandatory")})
    actual = ET.parse(declarations).getroot()
    if actual.tag != "FileMethods" or actual.attrib or len(actual) != len(expected):
        raise ValueError("The file method declarations do not exactly cover the standard file types.")
    for actual_method, standard_method in zip(actual, expected):
        if actual_method.tag != standard_method.tag or actual_method.attrib != standard_method.attrib or [
            (item.tag, item.attrib) for item in actual_method] != [(item.tag, item.attrib) for item in standard_method]:
            raise ValueError("A file method differs from its frozen standard signature: " + str(actual_method.get("Id")))
    return {"referenceCommit": frozen["referenceCommit"], "codeImported": False,
        "inputs": [{"path": path.relative_to(reference).as_posix(), "sha256": digest(path)} for path in inputs],
        "declarations": "schema/FileMethods.xml", "declarationsSha256": digest(declarations),
        "methods": entries, "properties": properties}


def verify_file_model():
    """默认只校验来源清单，显式update才写入经独立标准比对后的声明摘要。"""
    parser = argparse.ArgumentParser(description="Verify standard file model declarations against frozen OPC UA data.")
    parser.add_argument("--update", action="store_true", help="Write the verified file-model source manifest.")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    manifest = build_manifest(root, root.parent / "opencode/UA-.NETStandard", root / "schema/FileMethods.xml")
    destination = root / "docs/baseline/file-model.json"
    if args.update:
        destination.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    elif not destination.exists() or json.loads(destination.read_text(encoding="utf-8")) != manifest:
        raise ValueError("The file-model source manifest is absent or stale; review changes before using --update.")
    print(f"Verified {len(manifest['methods'])} file methods and {len(manifest['properties'])} properties against frozen standard declarations; codeImported=false.")


if __name__ == "__main__":
    verify_file_model()
