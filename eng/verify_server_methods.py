"""从冻结标准声明独立核对服务器方法身份、参数名称、数值宽度及数组秩，不读取上游实现。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def digest(path):
    """固定声明文件实际字节，避免来源清单与当前输入漂移。"""
    return hashlib.sha256(path.read_bytes()).hexdigest()


def build_manifest(root):
    """从标准ServerType的MethodType反查参数，再分别比对类型与实例常量。"""
    reference = root.parent / "opencode/UA-.NETStandard"
    design = reference / "tools/Opc.Ua.SourceGeneration.Core/Design"
    frozen = json.loads((root / "docs/baseline/protocol-data.json").read_text(encoding="utf-8"))
    hashes = {item["path"].replace("\\", "/"): item["sha256"] for item in frozen["inputs"]}
    inputs = [design / "StandardTypes.xml", design / "StandardTypes.csv"]
    for path in inputs:
        if digest(path) != hashes[path.relative_to(reference).as_posix()]:
            raise ValueError("A frozen server-method source changed: " + str(path))
    ns = {"m": "http://opcfoundation.org/UA/ModelDesign.xsd"}
    standard = ET.parse(inputs[0]).getroot()
    definitions = {item.get("SymbolicName"): item for item in standard.findall("m:Method", ns)}
    type_node = standard.find("m:ObjectType[@SymbolicName='ServerType']", ns)
    identities = {row[0]: int(row[1]) for row in csv.reader(inputs[1].read_text(encoding="utf-8-sig").splitlines())}
    catalog = {item.get("Name"): int(item.get("Value"), 0)
               for item in ET.parse(root / "schema/StandardIdentifiers.xml").getroot().find("Group[@Name='UaNodeIds']")}
    declaration = root / "schema/ServerMethods.xml"
    actual = ET.parse(declaration).getroot()
    required = ("GetMonitoredItems", "ResendData", "SetSubscriptionDurable")
    if actual.tag != "ServerMethods" or actual.attrib or tuple(item.get("Name") for item in actual) != required:
        raise ValueError("The server-method declarations do not exactly cover the reviewed method set.")
    methods = []
    for item in actual:
        name = item.get("Name")
        model = type_node.find("m:Children/m:Method[@SymbolicName='" + name + "']", ns)
        if model is None:
            raise ValueError("The method is absent from the frozen ServerType: " + name)
        definition = definitions[model.get("TypeDefinition")]
        expected = {"Name": name}
        parameters = []
        for prefix, attribute in (("ServerType", "TypeId"), ("Server", "Id")):
            symbolic = prefix + "_" + name
            local = symbolic.replace("_", "")
            expected[attribute] = local
            if catalog[local] != identities[symbolic]:
                raise ValueError("A server method identity differs from the standard: " + local)
            for direction in ("Input", "Output"):
                arguments = definition.findall("m:" + direction + "Arguments/m:Argument", ns)
                if not arguments:
                    continue
                standard_id = symbolic + "_" + direction + "Arguments"
                local_id = standard_id.replace("_", "")
                expected[("Type" if prefix == "ServerType" else "") + direction + "Id"] = local_id
                if catalog[local_id] != identities[standard_id]:
                    raise ValueError("A server method parameter identity differs from the standard: " + local_id)
                if prefix != "ServerType":
                    continue
                for argument in arguments:
                    rank = argument.get("ValueRank", "Scalar")
                    if rank not in {"Scalar", "Array"}:
                        raise ValueError("An unreviewed server-method value rank requires explicit implementation.")
                    parameters.append((direction, {"Name": argument.get("Name"), "Type": argument.get("DataType").split(":")[-1],
                        "Rank": "Scalar" if rank == "Scalar" else "OneDimension"}))
        if item.tag != "Method" or item.attrib != expected or [(argument.tag, argument.attrib) for argument in item] != parameters:
            raise ValueError("A server method signature differs from the frozen standard: " + name)
        methods.append({"name": name, "methodType": model.get("TypeDefinition"), "modellingRule": model.get("ModellingRule"),
            "typeId": catalog[expected["TypeId"]], "id": catalog[expected["Id"]],
            "parameters": [{"direction": direction, **attributes} for direction, attributes in parameters]})
    return {"referenceCommit": frozen["referenceCommit"], "codeImported": False,
        "inputs": [{"path": path.relative_to(reference).as_posix(), "sha256": digest(path)} for path in inputs],
        "declarations": "schema/ServerMethods.xml", "declarationsSha256": digest(declaration), "methods": methods}


def verify_server_methods():
    """只有显式update才能更新来源清单，普通验证必须与已审核清单逐字节身份一致。"""
    parser = argparse.ArgumentParser(description="Verify standard server method declarations against frozen OPC UA data.")
    parser.add_argument("--update", action="store_true", help="Write the verified server-method source manifest.")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    manifest = build_manifest(root)
    destination = root / "docs/baseline/server-methods.json"
    if args.update:
        destination.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    elif not destination.exists() or json.loads(destination.read_text(encoding="utf-8")) != manifest:
        raise ValueError("The server-method source manifest is absent or stale; review changes before using --update.")
    print(f"Verified {len(manifest['methods'])} server methods against frozen standard declarations; codeImported=false.")


if __name__ == "__main__":
    verify_server_methods()
