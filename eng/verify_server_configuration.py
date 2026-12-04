"""独立核对Part12配置的身份、参数、属性及事务诊断，不运行上游实现。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def digest(path):
    """以真实来源字节锁定冻结声明，避免仅凭目录名确定参考版本。"""
    return hashlib.sha256(path.read_bytes()).hexdigest()


def certificate_alarms(root, rows):
    """告警的每一列、路径、编号和节点类独立对照官方CSV，不借用本地生成器推导预期身份。"""
    groups = [
        ("Group", "CertificateGroupType", "CertificateGroupType"),
        ("ApplicationFolder", "DefaultApplicationGroupFolderDeclaration", "CertificateGroupFolderType_DefaultApplicationGroup"),
        ("HttpsFolder", "DefaultHttpsGroupFolderDeclaration", "CertificateGroupFolderType_DefaultHttpsGroup"),
        ("UserFolder", "DefaultUserTokenGroupFolderDeclaration", "CertificateGroupFolderType_DefaultUserTokenGroup"),
        ("ApplicationDeclaration", "DefaultApplicationGroupDeclaration", "ServerConfigurationType_CertificateGroups_DefaultApplicationGroup"),
        ("HttpsDeclaration", "DefaultHttpsGroupDeclaration", "ServerConfigurationType_CertificateGroups_DefaultHttpsGroup"),
        ("UserDeclaration", "DefaultUserTokenGroupDeclaration", "ServerConfigurationType_CertificateGroups_DefaultUserTokenGroup"),
        ("Application", "DefaultApplicationGroup", "ServerConfiguration_CertificateGroups_DefaultApplicationGroup"),
        ("Https", "DefaultHttpsGroup", "ServerConfiguration_CertificateGroups_DefaultHttpsGroup"),
        ("User", "DefaultUserTokenGroup", "ServerConfiguration_CertificateGroups_DefaultUserTokenGroup")]
    local = ET.parse(root / "schema/CertificateGroupAlarms.xml").getroot()
    layouts = local.findall("Layout")
    if [(item.get("Name"), item.get("Owner")) for item in layouts] != [(name, owner) for name, owner, _ in groups]:
        raise ValueError("The certificate alarm layout order or ownership differs from the standard.")
    result = {}
    for alarm in local.findall("Alarm"):
        name = alarm.get("Name")
        if name not in ("CertificateExpired", "TrustListOutOfDate") or name in result:
            raise ValueError("The certificate alarm kind is invalid or duplicated.")
        members = alarm.findall("Node")
        paths = [item.get("Path") for item in members]
        if len(set(paths)) != len(paths):
            raise ValueError("The certificate alarm contains duplicate paths.")
        checked = {}
        for index, (layout, _, prefix) in enumerate(groups):
            symbol = prefix + "_" + name
            expected = {key for key in rows if key == symbol or key.startswith(symbol + "_")}
            actual = set()
            for node in members:
                key = symbol + ("_" + node.get("Path").replace("/", "_") if node.get("Path") else "")
                values = node.get("Ids").split(",")
                if len(values) != len(groups) or key not in rows or rows[key] != (int(values[index]), node.get("Class")):
                    raise ValueError("A certificate alarm identity or node class differs from the standard: " + key)
                actual.add(key); checked[key] = rows[key][0]
            if actual != expected:
                raise ValueError("The certificate alarm identity set is incomplete: " + layout + name)
        result[name] = {"membersPerLayout": len(members), "identities": checked}
    if set(result) != {"CertificateExpired", "TrustListOutOfDate"}:
        raise ValueError("The certificate group alarm pair is incomplete.")
    return result


def build_manifest(root):
    """从独立标准XML与CSV对照全部本地配置项，保留未实现的可选能力。"""
    reference = root.parent / "opencode/UA-.NETStandard"
    design = reference / "tools/Opc.Ua.SourceGeneration.Core/Design"
    baselines = [json.loads((root / "docs/baseline" / name).read_text(encoding="utf-8"))
                 for name in ("protocol-data.json", "standard-identifiers.json")]
    if baselines[0]["referenceCommit"] != baselines[1]["referenceCommit"]:
        raise ValueError("The standard baselines identify different commits.")
    expected = {item["path"].replace("\\", "/"): item["sha256"] for baseline in baselines for item in baseline["inputs"]}
    sources = [design / name for name in ("StandardTypes.xml", "StandardTypes.csv", "Status Codes.csv")]
    for source in sources:
        if digest(source) != expected[source.relative_to(reference).as_posix()]:
            raise ValueError("A frozen server configuration source changed: " + str(source))
    ns = {"m": "http://opcfoundation.org/UA/ModelDesign.xsd"}
    standard = ET.parse(sources[0]).getroot()
    rows = {row[0]: (int(row[1]), row[2]) for row in csv.reader(sources[1].read_text(encoding="utf-8-sig").splitlines())}
    identities = {key: row[0] for key, row in rows.items()}
    declarations = [root / "schema" / name for name in ("ServerConfiguration.xml", "StandardIdentifiers.xml", "ProtocolSchema.xml", "CertificateGroupAlarms.xml")]
    local = ET.parse(declarations[0]).getroot()
    checked = {}

    def identity(symbol, value):
        """完整标准符号逐项绑定编号，不通过本地生成常量推导预期值。"""
        if int(value) != identities[symbol]:
            raise ValueError("A server configuration identity differs from the standard: " + symbol)
        checked[symbol] = identities[symbol]

    identity("ServerConfigurationType", local.get("TypeId"))
    identity("ServerConfiguration", local.get("InstanceId"))
    model = standard.find("m:ObjectType[@SymbolicName='ServerConfigurationType']", ns)
    properties = {item.get("SymbolicName"): item for item in model.findall("m:Children/m:Property", ns)}
    fields = []
    if {item.get("Name") for item in local.findall("Field")} != set(properties):
        raise ValueError("The server configuration property set is incomplete.")
    for field in local.findall("Field"):
        name = field.get("Name"); source = properties[name]
        contract = {"Name": name, "Type": source.get("DataType").split(":")[-1],
                    "Array": str(source.get("ValueRank") == "Array").lower(),
                    "Optional": str(source.get("ModellingRule") != "Mandatory").lower()}
        if {key: field.get(key) for key in contract} != contract:
            raise ValueError("A configuration property has the wrong contract: " + name)
        identity("ServerConfigurationType_" + name, field.get("DeclarationId"))
        identity("ServerConfiguration_" + name, field.get("InstanceId")); fields.append(contract)
    methods = []
    standard_methods = {item.get("SymbolicName"): item for item in model.findall("m:Children/m:Method", ns)}
    if {item.get("Name") for item in local.findall("Method")} != set(standard_methods):
        raise ValueError("The server configuration method set is incomplete.")
    for method in local.findall("Method"):
        name = method.get("Name"); source = standard_methods[name]
        method_type = source.get("TypeDefinition")
        signature = standard.find(f"m:Method[@SymbolicName='{method_type}']", ns) if method_type else source
        expected_arguments = []
        for direction in ("Input", "Output"):
            for argument in signature.findall("m:" + direction + "Arguments/m:Argument", ns):
                expected_arguments.append((direction, {"Name": argument.get("Name"), "Type": argument.get("DataType").split(":")[-1],
                                                       "Array": str(argument.get("ValueRank") == "Array").lower()}))
        if [(argument.tag, argument.attrib) for argument in method] != expected_arguments:
            raise ValueError("A configuration method has the wrong ordered signature: " + name)
        for level, prefix in (("Type", method_type), ("Declaration", "ServerConfigurationType_" + name), ("Instance", "ServerConfiguration_" + name)):
            for direction in ("", "Input", "Output"):
                attribute = (direction + level + "Id") if direction else level + "Id"
                symbol = prefix + ("_" + direction + "Arguments" if direction else "") if prefix else None
                exists = prefix and (not direction or any(item[0] == direction for item in expected_arguments))
                if exists: identity(symbol, method.get(attribute))
                elif int(method.get(attribute)) != 0: raise ValueError("An absent method argument identity is nonzero: " + name)
        encrypted = name in ("UpdateCertificate", "CreateSigningRequest")
        if method.get("Encrypted") != str(encrypted).lower():
            raise ValueError("The configuration method access declaration changed: " + name)
        methods.append({"name": name, "optional": source.get("ModellingRule") != "Mandatory", "encrypted": encrypted,
                        "arguments": [{"direction": direction, **argument} for direction, argument in expected_arguments]})
    diagnostic_type = standard.find("m:ObjectType[@SymbolicName='TransactionDiagnosticsType']", ns)
    diagnostic_fields = diagnostic_type.findall("m:Children/m:Property", ns)
    diagnostics = []
    for layout in local.findall("Diagnostics"):
        prefix = {"Type": "TransactionDiagnosticsType", "Declaration": "ServerConfigurationType_TransactionDiagnostics",
                  "Instance": "ServerConfiguration_TransactionDiagnostics"}[layout.get("Name")]
        identity(prefix, layout.get("Id"))
        if set(layout.attrib) != {"Name", "Id", *(item.get("SymbolicName") for item in diagnostic_fields)}:
            raise ValueError("A transaction diagnostics layout is incomplete.")
        for field in diagnostic_fields: identity(prefix + "_" + field.get("SymbolicName"), layout.get(field.get("SymbolicName")))
    for field in diagnostic_fields:
        diagnostics.append({"name": field.get("SymbolicName"), "type": field.get("DataType"), "array": field.get("ValueRank") == "Array",
                            "optional": field.get("ModellingRule") != "Mandatory"})
    prefixes = {"CertificateGroupsType": "CertificateGroupFolderType", "CertificateGroupType": "CertificateGroupType",
                "CertificateGroupsDeclaration": "ServerConfigurationType_CertificateGroups", "CertificateGroups": "ServerConfiguration_CertificateGroups",
                "DefaultApplicationGroupDeclaration": "ServerConfigurationType_CertificateGroups_DefaultApplicationGroup",
                "DefaultApplicationGroup": "ServerConfiguration_CertificateGroups_DefaultApplicationGroup",
                "CertificateTypesDeclaration": "ServerConfigurationType_CertificateGroups_DefaultApplicationGroup_CertificateTypes",
                "CertificateTypes": "ServerConfiguration_CertificateGroups_DefaultApplicationGroup_CertificateTypes",
                "CertificateTypesGroupDeclaration": "CertificateGroupType_CertificateTypes",
                "DefaultApplicationGroupFolderDeclaration": "CertificateGroupFolderType_DefaultApplicationGroup",
                "CertificateTypesFolderDeclaration": "CertificateGroupFolderType_DefaultApplicationGroup_CertificateTypes",
                "PurposeGroupDeclaration": "CertificateGroupType_Purpose", "PurposeFolderDeclaration": "CertificateGroupFolderType_DefaultApplicationGroup_Purpose",
                "PurposeDeclaration": "ServerConfigurationType_CertificateGroups_DefaultApplicationGroup_Purpose",
                "Purpose": "ServerConfiguration_CertificateGroups_DefaultApplicationGroup_Purpose",
                "DefaultUserTokenGroupFolderDeclaration": "CertificateGroupFolderType_DefaultUserTokenGroup",
                "DefaultUserTokenGroupDeclaration": "ServerConfigurationType_CertificateGroups_DefaultUserTokenGroup",
                "DefaultUserTokenGroup": "ServerConfiguration_CertificateGroups_DefaultUserTokenGroup",
                "UserCertificateTypesFolderDeclaration": "CertificateGroupFolderType_DefaultUserTokenGroup_CertificateTypes",
                "UserCertificateTypesDeclaration": "ServerConfigurationType_CertificateGroups_DefaultUserTokenGroup_CertificateTypes",
                "UserCertificateTypes": "ServerConfiguration_CertificateGroups_DefaultUserTokenGroup_CertificateTypes",
                "UserPurposeFolderDeclaration": "CertificateGroupFolderType_DefaultUserTokenGroup_Purpose",
                "UserPurposeDeclaration": "ServerConfigurationType_CertificateGroups_DefaultUserTokenGroup_Purpose",
                "UserPurpose": "ServerConfiguration_CertificateGroups_DefaultUserTokenGroup_Purpose",
                "DefaultHttpsGroupFolderDeclaration": "CertificateGroupFolderType_DefaultHttpsGroup",
                "DefaultHttpsGroupDeclaration": "ServerConfigurationType_CertificateGroups_DefaultHttpsGroup",
                "DefaultHttpsGroup": "ServerConfiguration_CertificateGroups_DefaultHttpsGroup",
                "HttpsCertificateTypesFolderDeclaration": "CertificateGroupFolderType_DefaultHttpsGroup_CertificateTypes",
                "HttpsCertificateTypesDeclaration": "ServerConfigurationType_CertificateGroups_DefaultHttpsGroup_CertificateTypes",
                "HttpsCertificateTypes": "ServerConfiguration_CertificateGroups_DefaultHttpsGroup_CertificateTypes",
                "HttpsPurposeFolderDeclaration": "CertificateGroupFolderType_DefaultHttpsGroup_Purpose",
                "HttpsPurposeDeclaration": "ServerConfigurationType_CertificateGroups_DefaultHttpsGroup_Purpose",
                "HttpsPurpose": "ServerConfiguration_CertificateGroups_DefaultHttpsGroup_Purpose"}
    for item in local.findall("Identifier"): identity(prefixes.get(item.get("Name"), item.get("Name")), item.get("Value"))
    group_method = standard.find("m:ObjectType[@SymbolicName='CertificateGroupType']/m:Children/m:Method[@SymbolicName='GetRejectedList']", ns)
    if group_method is None or group_method.get("TypeDefinition") != "GetRejectedListMethodType" or group_method.get("ModellingRule") != "Optional":
        raise ValueError("The certificate group rejected-list contract changed.")
    group_layouts = [("Group", "CertificateGroupType", "CertificateGroupType"),
                     ("Folder", "DefaultApplicationGroupFolderDeclaration", "CertificateGroupFolderType_DefaultApplicationGroup"),
                     ("Declaration", "DefaultApplicationGroupDeclaration", "ServerConfigurationType_CertificateGroups_DefaultApplicationGroup"),
                     ("Instance", "DefaultApplicationGroup", "ServerConfiguration_CertificateGroups_DefaultApplicationGroup"),
                     ("UserFolder", "DefaultUserTokenGroupFolderDeclaration", "CertificateGroupFolderType_DefaultUserTokenGroup"),
                     ("UserDeclaration", "DefaultUserTokenGroupDeclaration", "ServerConfigurationType_CertificateGroups_DefaultUserTokenGroup"),
                     ("UserInstance", "DefaultUserTokenGroup", "ServerConfiguration_CertificateGroups_DefaultUserTokenGroup"),
                     ("HttpsFolder", "DefaultHttpsGroupFolderDeclaration", "CertificateGroupFolderType_DefaultHttpsGroup"),
                     ("HttpsDeclaration", "DefaultHttpsGroupDeclaration", "ServerConfigurationType_CertificateGroups_DefaultHttpsGroup"),
                     ("HttpsInstance", "DefaultHttpsGroup", "ServerConfiguration_CertificateGroups_DefaultHttpsGroup")]
    if [item.get("Name") for item in local.findall("GroupRejected")] != [item[0] for item in group_layouts]:
        raise ValueError("The certificate group rejected-list layouts are incomplete.")
    group_rejected = []
    for item, (name, owner, symbol) in zip(local.findall("GroupRejected"), group_layouts):
        if set(item.attrib) != {"Name", "Owner", "MethodId", "OutputId"} or item.get("Owner") != owner:
            raise ValueError("A rejected-list method has the wrong group owner.")
        identity(symbol + "_GetRejectedList", item.get("MethodId")); identity(symbol + "_GetRejectedList_OutputArguments", item.get("OutputId"))
        group_rejected.append({"name": name, "owner": owner, "method": int(item.get("MethodId")), "output": int(item.get("OutputId"))})
    trust = ET.parse(root / "schema/TrustList.xml").getroot()
    trust_prefixes = {"Type": "TrustListType", "Group": "CertificateGroupType_TrustList",
                      "Folder": "CertificateGroupFolderType_DefaultApplicationGroup_TrustList",
                      "Declaration": "ServerConfigurationType_CertificateGroups_DefaultApplicationGroup_TrustList",
                      "Instance": "ServerConfiguration_CertificateGroups_DefaultApplicationGroup_TrustList",
                      "UserFolder": "CertificateGroupFolderType_DefaultUserTokenGroup_TrustList",
                      "UserDeclaration": "ServerConfigurationType_CertificateGroups_DefaultUserTokenGroup_TrustList",
                      "UserInstance": "ServerConfiguration_CertificateGroups_DefaultUserTokenGroup_TrustList",
                      "HttpsFolder": "CertificateGroupFolderType_DefaultHttpsGroup_TrustList",
                      "HttpsDeclaration": "ServerConfigurationType_CertificateGroups_DefaultHttpsGroup_TrustList",
                      "HttpsInstance": "ServerConfiguration_CertificateGroups_DefaultHttpsGroup_TrustList"}
    if [item.get("Name") for item in trust.findall("Layout")] != list(trust_prefixes):
        raise ValueError("The certificate group trust-list layouts are incomplete.")
    for layout in trust.findall("Layout"):
        prefix = trust_prefixes[layout.get("Name")]; identity(prefix, layout.get("Id"))
        for entry in layout.get("Properties").split(","):
            name, identifier = entry.split(":"); identity(prefix + "_" + name, identifier)
        for entry in layout.get("Methods").split(","):
            name, method, input_id, output_id = entry.split(":"); identity(prefix + "_" + name, method)
            identity(prefix + "_" + name + "_InputArguments", input_id)
            if output_id != "0": identity(prefix + "_" + name + "_OutputArguments", output_id)
    declarations.append(root / "schema/TrustList.xml")
    protocol = ET.parse(declarations[2]).getroot()
    structure = protocol.find("Type[@Name='TransactionErrorType']")
    source = standard.find("m:DataType[@SymbolicName='TransactionErrorType']", ns)
    error_fields = [{"Name": field.get("Name"), "Type": field.get("DataType").split(":")[-1], "Array": "false"}
                    for field in source.findall("m:Fields/m:Field", ns)]
    if [field.attrib for field in structure] != error_fields: raise ValueError("The transaction error structure differs from the standard.")
    for attribute, suffix in (("DataTypeId", ""), ("BinaryId", "_Encoding_DefaultBinary"), ("XmlId", "_Encoding_DefaultXml")):
        identity("TransactionErrorType" + suffix, structure.get(attribute))
    source_status = {row[0].replace("_", ""): int(row[1]) for row in csv.reader(sources[2].read_text(encoding="utf-8-sig").splitlines()) if row and row[1].isdigit()}
    catalog = ET.parse(declarations[1]).getroot(); statuses = {}
    for name in ("BadTransactionPending", "BadOutOfService", "BadRequestCancelledByRequest", "BadRequestCancelledByClient", "BadNothingToDo", "BadInvalidState", "BadSessionIdInvalid"):
        value = int(catalog.find("Group[@Name='UaStatusCodes']/Identifier[@Name='" + name + "']").get("Value"), 0)
        if value != (source_status[name] << 16) | 0x80000000: raise ValueError("A configuration status differs from the standard: " + name)
        statuses[name] = value
    alarms = certificate_alarms(root, rows)
    for alarm in alarms.values(): checked.update(alarm["identities"])
    return {"referenceCommit": baselines[0]["referenceCommit"], "codeImported": False,
            "inputs": [{"path": path.relative_to(reference).as_posix(), "sha256": digest(path)} for path in sources],
            "declarations": [{"path": path.relative_to(root).as_posix(), "sha256": digest(path)} for path in declarations],
            "fields": fields, "methods": methods, "diagnostics": diagnostics, "errorFields": error_fields,
            "identities": checked, "statuses": statuses, "groupRejected": group_rejected, "certificateAlarms": alarms}


def verify_server_configuration():
    """显式证据输出留在调用方目录，日常核对不恢复或覆盖已归档的正式清单。"""
    parser = argparse.ArgumentParser(description="Verify server configuration against frozen standard declarations.")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--update", action="store_true", help="Write the reviewed server configuration manifest.")
    mode.add_argument("--output", type=Path, help="Write verified evidence to an explicit task-owned file.")
    args = parser.parse_args(); root = Path(__file__).resolve().parents[1]; manifest = build_manifest(root)
    destination = args.output.resolve() if args.output else root / "docs/baseline/server-configuration.json"
    if args.update or args.output: destination.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    elif not destination.exists() or json.loads(destination.read_text(encoding="utf-8")) != manifest:
        raise ValueError("The server configuration manifest is absent or stale; review before using --update.")
    print(f"Verified {len(manifest['fields'])} fields, {len(manifest['methods'])} methods, 6 diagnostic fields, 7 statuses and {len(manifest['identities'])} identities; codeImported=false.")


if __name__ == "__main__":
    verify_server_configuration()
