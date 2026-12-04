"""独立对照冻结标准元数据核对条件类型、字段、方法和状态码，不读取或导入官方实现。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def digest(path):
    """来源和本地声明都记录实际字节摘要，路径和提交名不能替代内容身份。"""
    return hashlib.sha256(path.read_bytes()).hexdigest()


def verify(root):
    """沿模型继承及TypeDefinition解析真实合同，不能只比较本地生成结果与自身声明。"""
    reference = root.parent / "opencode/UA-.NETStandard"
    design = reference / "tools/Opc.Ua.SourceGeneration.Core/Design"
    baseline = json.loads((root / "docs/baseline/protocol-data.json").read_text(encoding="utf-8"))
    frozen = {item["path"].replace("\\", "/"): item["sha256"] for item in baseline["inputs"]}
    frozen["tools/Opc.Ua.SourceGeneration.Core/Design/Status Codes.csv"] = "26726cef7f227a901aad37fe29cb5ee219e9ec3c364d51458086eed3dc372afb"
    inputs = [design / "StandardTypes.xml", design / "StandardTypes.csv", design / "Status Codes.csv"]
    for source in inputs:
        if digest(source) != frozen[source.relative_to(reference).as_posix()]:
            raise ValueError("A frozen condition source changed: " + str(source))
    status_blob_sha256 = "00b7177f28e9e98423f4ee6fb03fae6770b032f937565f260e72fdcce79d1c16"
    if hashlib.sha256(inputs[2].read_bytes().replace(b"\r\n", b"\n")).hexdigest() != status_blob_sha256:
        raise ValueError("The condition status data differs from the frozen Git blob after CRLF normalization.")
    ns = {"m": "http://opcfoundation.org/UA/ModelDesign.xsd"}
    standard = ET.parse(inputs[0]).getroot()
    definitions = {item.get("SymbolicName"): item for item in standard if item.get("SymbolicName")}
    identities = {row[0]: int(row[1]) for row in csv.reader(inputs[1].read_text(encoding="utf-8-sig").splitlines())}
    statuses = {row[0].replace("_", ""): 0x80000000 | int(row[1]) << 16
                for row in csv.reader(inputs[2].read_text(encoding="utf-8-sig").splitlines()) if row[0].startswith("Bad_")}
    groups = ET.parse(root / "schema/StandardIdentifiers.xml").getroot()
    local_ids = {item.get("Name"): int(item.get("Value"), 0) for item in groups.find("Group[@Name='UaNodeIds']")}
    local_statuses = {item.get("Name"): int(item.get("Value"), 0) for item in groups.find("Group[@Name='UaStatusCodes']")}

    def name(value):
        """标准命名空间前缀仅影响XML写法，不改变本地具名常量身份。"""
        return value.split(":")[-1] if value else None

    def identity(symbolic):
        """节点的数字身份必须来自独立标准CSV，生成器不能自证编号正确。"""
        value = identities[symbolic]
        if local_ids.get(symbolic.replace("_", "")) != value:
            raise ValueError("A condition node identity differs from the standard: " + symbolic)
        return value

    def child(node, field, visited=None):
        """先找显式声明，再沿变量或对象类型及基类型查找继承字段，循环输入直接拒绝。"""
        visited = set() if visited is None else visited
        key = id(node)
        if key in visited:
            raise ValueError("A standard field inheritance cycle was encountered.")
        visited.add(key)
        found = node.find("m:Children/*[@SymbolicName='" + field + "']", ns)
        if found is not None:
            return found
        for ancestor in (name(node.get("TypeDefinition")), name(node.get("BaseType"))):
            if ancestor in definitions:
                found = child(definitions[ancestor], field, visited.copy())
                if found is not None:
                    return found
        return None

    def data_type(node):
        """变量未重复声明数据类型时从真实类型定义和基类型取得，不把缺失误认为BaseDataType。"""
        if node.get("DataType"):
            return {"UtcTime": "DateTime", "Duration": "Double", "IntegerId": "UInt32"}.get(name(node.get("DataType")), name(node.get("DataType")))
        for ancestor in (name(node.get("TypeDefinition")), name(node.get("BaseType"))):
            if ancestor in definitions:
                return data_type(definitions[ancestor])
        return "BaseDataType"

    model_path = root / "schema/ConditionModel.xml"
    model = ET.parse(model_path).getroot()
    reviewed_types = []
    reviewed_fields = []
    reviewed_states = []
    reviewed_transitions = []

    def fields(actual, standard_node, prefix):
        """嵌套字段同时核对名称、秩、数据类型与标准数字身份。"""
        for item in actual:
            if item.tag in {"State", "Transition"}:
                continue
            symbolic = prefix + "_" + item.get("Name")
            expected = child(standard_node, item.get("Name"))
            if expected is None:
                raise ValueError("A condition field is absent from the standard: " + symbolic)
            if item.get("TypeOnly", "false") == "true" and expected.get("ModellingRule") != "None" or symbolic == "ConditionType_SupportsFilteredRetain" and item.get("TypeOnly") != "true":
                raise ValueError("A type-only condition property disagrees with the standard modelling rule: " + symbolic)
            kind = expected.tag.split("}")[-1]
            if item.tag == "Object":
                if kind != "Object" or name(expected.get("TypeDefinition")) != item.get("TypeDefinition"):
                    raise ValueError("A condition object type differs: " + symbolic)
            else:
                rank = "OneDimension" if expected.get("ValueRank") == "Array" else "Scalar"
                actual_type = {"UtcTime": "DateTime", "Duration": "Double"}.get(item.get("Type"), item.get("Type"))
                if kind not in {"Property", "Variable"} or data_type(expected) != actual_type or item.get("Rank", "Scalar") != rank:
                    raise ValueError("A condition field signature differs: " + symbolic + " expected=" + str((kind, data_type(expected), rank)))
                expected_definition = name(expected.get("TypeDefinition")) or ("PropertyType" if kind == "Property" else "BaseDataVariableType")
                if item.get("TypeDefinition", "PropertyType") != expected_definition:
                    raise ValueError("A condition field type definition differs: " + symbolic)
            reviewed_fields.append({"name": symbolic, "id": identity(symbolic), "declaration": item.attrib})
            fields(item, expected, symbolic)

    for item in model:
        symbolic = item.get("Name")
        expected = definitions[symbolic]
        kind = expected.tag.split("}")[-1]
        parent = name(expected.get("BaseType")) or ("BaseObjectType" if kind == "ObjectType" else "BaseDataVariableType")
        if item.get("Class") != kind or item.get("Base") != parent or item.get("Abstract") != expected.get("IsAbstract", "false"):
            raise ValueError("A condition type inheritance or abstract flag differs: " + symbolic)
        if kind == "VariableType" and item.get("DataType") != data_type(expected):
            raise ValueError("A condition variable type differs: " + symbolic)
        reviewed_types.append({"name": symbolic, "id": identity(symbolic), "declaration": item.attrib})
        fields(item, expected, symbolic)
        for node in item:
            if node.tag not in {"State", "Transition"}:
                continue
            graph_symbol = symbolic + "_" + node.get("Name")
            graph_node = child(expected, node.get("Name"))
            state = node.tag == "State"
            definition = "StateType" if state else "TransitionType"
            property_name = "StateNumber" if state else "TransitionNumber"
            if graph_node is None or name(graph_node.get("TypeDefinition")) != definition:
                raise ValueError("A condition graph node differs from the standard: " + graph_symbol)
            number_node = child(graph_node, property_name)
            number_value = number_node.find("m:DefaultValue/*", ns) if number_node is not None else None
            if number_value is None or int(number_value.text) != int(node.get("Number")):
                raise ValueError("A condition graph number differs from the standard: " + graph_symbol)
            reviewed = {"name": graph_symbol, "id": identity(graph_symbol), "numberId": identity(graph_symbol + "_" + property_name), "declaration": node.attrib}
            if state:
                reviewed_states.append(reviewed)
                continue
            references = [(name(reference.find("m:ReferenceType", ns).text), reference.find("m:TargetId", ns).text)
                          for reference in graph_node.findall("m:References/m:Reference", ns)]
            actual_references = [("FromState", symbolic + "_" + node.get("From")), ("ToState", symbolic + "_" + node.get("To"))]
            actual_references.extend(("HasEffect", effect) for effect in node.get("Effects", "AlarmConditionType").split())
            actual_references.extend(("HasCause", symbolic + "_" + cause) for cause in node.get("Causes").split())
            if sorted(references) != sorted(actual_references):
                raise ValueError("A condition transition graph differs from the standard: " + graph_symbol)
            for reference_type, target in actual_references:
                identity(reference_type)
                identity(target)
            reviewed_transitions.append(reviewed)

    method_path = root / "schema/ConditionMethods.xml"
    methods = []
    for item in ET.parse(method_path).getroot():
        owner = item.get("Owner")
        method_name = item.get("Name")
        symbolic = owner + "_" + method_name
        expected = definitions[owner].find("m:Children/m:Method[@SymbolicName='" + method_name + "']", ns)
        if expected is None:
            raise ValueError("A condition method is absent from its declared owner: " + symbolic)
        signature = definitions.get(name(expected.get("TypeDefinition")), expected)
        parameters = []
        for direction in ("Input", "Output"):
            arguments = signature.findall("m:" + direction + "Arguments/m:Argument", ns)
            if arguments:
                identity(symbolic + "_" + direction + "Arguments")
            for argument in arguments:
                parameters.append((direction, {"Name": argument.get("Name"), "Type": data_type(argument),
                    "Rank": "OneDimension" if argument.get("ValueRank") == "Array" else "Scalar"}))
        if [(argument.tag, argument.attrib) for argument in item] != parameters:
            raise ValueError("A condition method parameter contract differs: " + symbolic)
        methods.append({"name": symbolic, "id": identity(symbolic), "parameters": [{"direction": d, **p} for d, p in parameters]})
    if len(methods) != 28 or len({item["name"] for item in methods}) != 28:
        raise ValueError("The reviewed condition operation set is incomplete or duplicated.")
    events_path = root / "schema/ConditionEvents.xml"
    event_columns = []
    for column in ET.parse(events_path).getroot():
        owner = column.get("Owner")
        path = column.get("Path")
        attribute = column.get("Attribute")
        current = definitions[owner]
        if attribute == "NodeId":
            if owner != "ConditionType" or path or column.get("Type") != "NodeId":
                raise ValueError("A condition identity selection has an invalid attribute contract.")
        else:
            for segment in path.split("/"):
                current = child(current, segment)
                if current is None:
                    raise ValueError("A condition event selection is absent from the standard: " + path)
            if attribute != "Value" or data_type(current) != column.get("Type"):
                raise ValueError("A condition event selection has a different scalar type: " + path)
        event_columns.append({"index": len(event_columns), **column.attrib})
    condition_statuses = ["BadRefreshInProgress", "BadConditionAlreadyDisabled", "BadConditionDisabled", "BadEventIdUnknown", "BadConditionAlreadyEnabled",
        "BadDialogNotActive", "BadDialogResponseInvalid", "BadConditionBranchAlreadyAcked", "BadConditionBranchAlreadyConfirmed",
        "BadConditionAlreadyShelved", "BadConditionNotShelved", "BadShelvingTimeOutOfRange"]
    for status in condition_statuses:
        if local_statuses.get(status) != statuses[status]:
            raise ValueError("A condition status code differs from the standard: " + status)
    return {"referenceCommit": baseline["referenceCommit"], "codeImported": False, "statusFrozenBlobSha256": status_blob_sha256,
        "inputs": [{"path": source.relative_to(reference).as_posix(), "sha256": digest(source)} for source in inputs],
        "declarations": [{"path": source.relative_to(root).as_posix(), "sha256": digest(source)} for source in (model_path, method_path, events_path)],
        "types": reviewed_types, "fields": reviewed_fields, "states": reviewed_states, "transitions": reviewed_transitions,
        "methods": methods, "eventColumns": event_columns, "statuses": {s: statuses[s] for s in condition_statuses}}


def main():
    """只有显式更新才写来源清单，普通检查要求当前声明与已审核证据完全一致。"""
    parser = argparse.ArgumentParser(description="Verify condition declarations against frozen OPC UA data.")
    parser.add_argument("--update", action="store_true")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    manifest = verify(root)
    path = root / "docs/baseline/conditions.json"
    if args.update:
        path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    elif not path.exists() or json.loads(path.read_text(encoding="utf-8")) != manifest:
        raise ValueError("The condition source manifest is absent or stale; review before using --update.")
    print(f"Verified {len(manifest['types'])} types, {len(manifest['fields'])} fields, {len(manifest['states'])} states, "
          f"{len(manifest['transitions'])} transitions, {len(manifest['methods'])} methods, {len(manifest['eventColumns'])} event columns and 12 statuses; codeImported=false.")


if __name__ == "__main__":
    main()
