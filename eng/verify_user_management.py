"""独立核对冻结Part18声明、签名、权限、编码身份与状态，不读取或复制官方实现。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def digest(path):
    """以真实字节摘要锁定标准和本地声明，不用文件名冒充版本。"""
    return hashlib.sha256(path.read_bytes()).hexdigest()


def build_manifest(root):
    """完整对照四字段、四方法、两个位集合、结构及配置归属；所有编号来自独立冻结CSV。"""
    reference = root.parent / "opencode/UA-.NETStandard"
    design = reference / "tools/Opc.Ua.SourceGeneration.Core/Design"
    frozen = json.loads((root / "docs/baseline/protocol-data.json").read_text(encoding="utf-8"))
    identifier_baseline = json.loads((root / "docs/baseline/standard-identifiers.json").read_text(encoding="utf-8"))
    if frozen["referenceCommit"] != identifier_baseline["referenceCommit"]:
        raise ValueError("The user management standard baselines identify different reference commits.")
    expected = {item["path"].replace("\\", "/"): item["sha256"]
                for baseline in (frozen, identifier_baseline) for item in baseline["inputs"]}
    inputs = [design / "StandardTypes.xml", design / "StandardTypes.csv", design / "Status Codes.csv"]
    for path in inputs:
        if digest(path) != expected[path.relative_to(reference).as_posix()]:
            raise ValueError("A frozen user management source changed: " + str(path))
    ns = {"m": "http://opcfoundation.org/UA/ModelDesign.xsd"}
    standard = ET.parse(inputs[0]).getroot()
    identities = {row[0]: int(row[1]) for row in csv.reader(inputs[1].read_text(encoding="utf-8-sig").splitlines())}
    declarations = [root / "schema/UserManagement.xml", root / "schema/ProtocolSchema.xml", root / "schema/StandardIdentifiers.xml"]
    local = ET.parse(declarations[0]).getroot()
    protocol = ET.parse(declarations[1]).getroot()
    catalog = ET.parse(declarations[2]).getroot()
    checked = {}

    def identity(symbol, value):
        """每个本地编号都和冻结CSV中的完整符号名配对，遗漏或复用错误身份即失败。"""
        if int(value) != identities[symbol]:
            raise ValueError("A user management identity differs from the standard: " + symbol)
        checked[symbol] = identities[symbol]

    roots = {"TypeId": "UserManagementType", "InstanceId": "UserManagement",
             "ConfigurationTypeId": "ServerConfigurationType", "ConfigurationId": "ServerConfiguration"}
    if local.tag != "UserManagement" or set(local.attrib) != set(roots):
        raise ValueError("The user management declaration contains unknown or missing roots.")
    for attribute, symbol in roots.items():
        identity(symbol, local.get(attribute))
    model = standard.find("m:ObjectType[@SymbolicName='UserManagementType']", ns)
    instance = standard.find("m:Object[@SymbolicName='UserManagement']", ns)
    if model.get("BaseType") != "BaseObjectType" or model.get("PartNo") != "18" or instance.get("TypeDefinition") != "UserManagementType":
        raise ValueError("The standard user management type contract changed.")
    refs = instance.findall("m:References/m:Reference", ns)
    if len(refs) != 1 or refs[0].get("IsInverse") != "true" or refs[0].findtext("m:ReferenceType", namespaces=ns) != "HasComponent" or refs[0].findtext("m:TargetId", namespaces=ns) != "ServerConfiguration":
        raise ValueError("UserManagement must be the standard instance beneath ServerConfiguration.")
    if model.find("m:DefaultRolePermissions", ns).get("Name") != "SecurityAdminOrAnonymousWithCall":
        raise ValueError("The user management root permissions changed.")
    fields = []
    for member in model.findall("m:Children/m:Property", ns):
        fields.append({"Name": member.get("SymbolicName"), "Type": member.get("DataType").split(":")[-1],
                       "Rank": "OneDimension" if member.get("ValueRank") == "Array" else "Scalar",
                       "Optional": str(member.get("ModellingRule") == "Optional").lower()})
    actual_fields = local.findall("Field")
    if len(fields) != 4 or [{key: field.get(key) for key in ("Name", "Type", "Rank", "Optional")} for field in actual_fields] != fields:
        raise ValueError("A user management field differs in type, rank, order or optionality.")
    for field in actual_fields:
        if set(field.attrib) != {"Name", "Type", "Rank", "Optional", "DeclarationId", "InstanceId"} or len(field):
            raise ValueError("The user management field contains an unreviewed declaration.")
        identity("UserManagementType_" + field.get("Name"), field.get("DeclarationId"))
        identity("UserManagement_" + field.get("Name"), field.get("InstanceId"))
    users = model.find("m:Children/m:Property[@SymbolicName='Users']", ns)
    if users.find("m:DefaultRolePermissions", ns).get("Name") != "SecurityAdminOnly" or users.findtext("m:DefaultAccessRestrictions", namespaces=ns) != "EncryptionRequired":
        raise ValueError("The Users property requires encrypted SecurityAdmin access.")
    methods = []
    declared_methods = model.findall("m:Children/m:Method", ns)
    actual_methods = local.findall("Method")
    if len(declared_methods) != 4 or [item.get("Name") for item in actual_methods] != [item.get("SymbolicName") for item in declared_methods] or len(local) != 8:
        raise ValueError("The user management method set or order is incomplete.")
    for actual, declared in zip(actual_methods, declared_methods):
        name = actual.get("Name")
        kind = standard.find(f"m:Method[@SymbolicName='{name}MethodType']", ns)
        if declared.get("TypeDefinition") != name + "MethodType" or declared.get("ModellingRule") != "Mandatory":
            raise ValueError("A user management method has the wrong declaration: " + name)
        arguments = [{"Name": item.get("Name"), "Type": item.get("DataType").split(":")[-1]}
                     for item in kind.findall("m:InputArguments/m:Argument", ns)]
        if [(item.tag, item.attrib) for item in actual] != [("Input", item) for item in arguments] or kind.findall("m:OutputArguments/m:Argument", ns):
            raise ValueError("A user management method has an incorrect ordered signature: " + name)
        attributes = {"Name", "TypeId", "InputTypeId", "DeclarationId", "InputDeclarationId", "InstanceId", "InputInstanceId"}
        if set(actual.attrib) != attributes:
            raise ValueError("A user management method contains an unreviewed identity.")
        for id_attribute, input_attribute, prefix in (("TypeId", "InputTypeId", name + "MethodType"),
                ("DeclarationId", "InputDeclarationId", "UserManagementType_" + name),
                ("InstanceId", "InputInstanceId", "UserManagement_" + name)):
            identity(prefix, actual.get(id_attribute))
            identity(prefix + "_InputArguments", actual.get(input_attribute))
        permission = "SecurityAdminOrAnonymousWithCall" if name == "ChangePassword" else "SecurityAdminOnly"
        if declared.find("m:DefaultRolePermissions", ns).get("Name") != permission or declared.findtext("m:DefaultAccessRestrictions", namespaces=ns) != "EncryptionRequired":
            raise ValueError("A user management method has incorrect access requirements: " + name)
        methods.append({"name": name, "inputs": arguments, "outputs": [], "permission": permission, "encryptionRequired": True})
    masks = {}
    for name in ("PasswordOptionsMask", "UserConfigurationMask"):
        source = standard.find(f"m:DataType[@SymbolicName='{name}']", ns)
        actual = protocol.find(f"Enum[@Name='{name}']")
        values = [{"Name": item.get("Name"), "Number": str(int(item.get("BitMask"), 16))}
                  for item in source.findall("m:Fields/m:Field", ns)]
        bit_positions = [{"Name": item["Name"], "Number": str(int(item["Number"]).bit_length() - 1)} for item in values]
        if source.get("BaseType") != "UInt32" or source.get("IsOptionSet") != "true" or actual.get("Storage") != "UInt32" or actual.get("Flags") != "true" or [item.attrib for item in actual.findall("Value")] != values or [item.attrib for item in actual.findall("NodeValue")] != bit_positions:
            raise ValueError("A user management option set differs from the standard: " + name)
        identity(name, actual.get("DataTypeId"))
        masks[name] = values
    source = standard.find("m:DataType[@SymbolicName='UserManagementDataType']", ns)
    actual = protocol.find("Type[@Name='UserManagementDataType']")
    members = [{"Name": item.get("Name"), "Type": item.get("DataType").split(":")[-1], "Array": "false"}
               for item in source.findall("m:Fields/m:Field", ns)]
    if source.get("BaseType") != "Structure" or [item.attrib for item in actual.findall("Field")] != members:
        raise ValueError("The user metadata structure differs from the standard.")
    for attribute, symbol in (("DataTypeId", "UserManagementDataType"), ("BinaryId", "UserManagementDataType_Encoding_DefaultBinary"),
                              ("XmlId", "UserManagementDataType_Encoding_DefaultXml")):
        identity(symbol, actual.get(attribute))
    status_source = {row[0].replace("_", ""): row for row in csv.reader(inputs[2].read_text(encoding="utf-8-sig").splitlines())}
    status_catalog = {item.get("Name"): int(item.get("Value"), 0) for item in catalog.find("Group[@Name='UaStatusCodes']")}
    statuses = {}
    for name in ("GoodPasswordChangeRequired", "BadInvalidSelfReference", "BadConfigurationError"):
        row = status_source[name]
        expected_status = (int(row[1]) << 16) | ((1 << 31) if row[0].startswith("Bad_") else 0)
        if status_catalog[name] != expected_status:
            raise ValueError("A user management status differs from the standard: " + name)
        statuses[name] = expected_status
    return {"referenceCommit": frozen["referenceCommit"], "codeImported": False,
            "inputs": [{"path": path.relative_to(reference).as_posix(), "sha256": digest(path)} for path in inputs],
            "declarations": [{"path": path.relative_to(root).as_posix(), "sha256": digest(path)} for path in declarations],
            "fields": fields, "methods": methods, "masks": masks, "structure": members,
            "identities": checked, "statuses": statuses, "initialPasswordChangeOptional": True,
            "mustChangePasswordGrantsOnlyAnonymous": True}


def verify_user_management():
    """默认只读比对；显式更新才写入审核后的清单，不执行上游实现或性能测量。"""
    parser = argparse.ArgumentParser(description="Verify user management against frozen standard declarations.")
    parser.add_argument("--update", action="store_true", help="Write the reviewed user management manifest.")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    manifest = build_manifest(root)
    destination = root / "docs/baseline/user-management.json"
    if args.update:
        destination.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    elif not destination.exists() or json.loads(destination.read_text(encoding="utf-8")) != manifest:
        raise ValueError("The user management manifest is absent or stale; review before using --update.")
    print(f"Verified 4 user fields, 4 methods, 2 option sets, 1 structure, 3 statuses and {len(manifest['identities'])} identities; codeImported=false.")


if __name__ == "__main__":
    verify_user_management()
