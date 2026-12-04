"""独立核对冻结Part5角色声明与本地源生成输入，不读取或复制官方实现。"""

import argparse
import csv
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET


def digest(path):
    """来源和本地声明均记录真实字节摘要，不能用文件名代替版本。"""
    return hashlib.sha256(path.read_bytes()).hexdigest()


def build_manifest(root):
    """逐项核对六属性、八方法、十一Owner、能力类型声明和全部固定数字。"""
    reference = root.parent / "opencode/UA-.NETStandard"
    design = reference / "tools/Opc.Ua.SourceGeneration.Core/Design"
    frozen = json.loads((root / "docs/baseline/protocol-data.json").read_text(encoding="utf-8"))
    expected = {item["path"].replace("\\", "/"): item["sha256"] for item in frozen["inputs"]}
    inputs = [design / "StandardTypes.xml", design / "StandardTypes.csv"]
    for path in inputs:
        if digest(path) != expected[path.relative_to(reference).as_posix()]:
            raise ValueError("A frozen role model source changed: " + str(path))
    ns = {"m": "http://opcfoundation.org/UA/ModelDesign.xsd"}
    standard = ET.parse(inputs[0]).getroot()
    identities = {row[0]: int(row[1]) for row in csv.reader(inputs[1].read_text(encoding="utf-8-sig").splitlines())}
    declaration = root / "schema/RoleModel.xml"
    local = ET.parse(declaration).getroot()
    checked = {}

    def identity(name, value):
        """每个本地数字必须与独立冻结CSV的准确符号名一致。"""
        if int(value) != identities[name]:
            raise ValueError("A role identity differs from the standard: " + name)
        checked[name] = identities[name]

    roots = {"RoleSetType": "RoleSetType", "RoleSet": "Server_ServerCapabilities_RoleSet",
             "AuditType": "RoleMappingRuleChangedAuditEventType", "ServerTypeServerCapabilities": "ServerType_ServerCapabilities",
             "ServerTypeRoleSet": "ServerType_ServerCapabilities_RoleSet", "ServerCapabilitiesTypeRoleSet": "ServerCapabilitiesType_RoleSet"}
    if local.tag != "RoleModel" or set(local.attrib) != set(roots):
        raise ValueError("The role root contains unknown or missing identities.")
    for name, symbol in roots.items():
        identity(symbol, local.get(name))
    role = standard.find("m:ObjectType[@SymbolicName='RoleType']", ns)
    role_set = standard.find("m:ObjectType[@SymbolicName='RoleSetType']", ns)
    fields = [{"Name": item.get("SymbolicName"), "Type": item.get("DataType").split(":")[-1],
               "Rank": "OneDimension" if item.get("ValueRank") == "Array" else "Scalar",
               "Writable": str(item.get("AccessLevel") == "ReadWrite").lower(),
               "Optional": str(item.get("ModellingRule") == "Optional").lower()}
              for item in role.findall("m:Children/m:Property", ns)]
    if [item.attrib for item in local.findall("Field")] != fields or len(fields) != 6:
        raise ValueError("A role field type, rank, access level, optionality or order differs from the standard.")
    methods = []
    for method in local.findall("Method"):
        name = method.get("Name")
        owner = role_set if method.get("Owner") == "RoleSet" else role
        member = owner.find(f"m:Children/m:Method[@SymbolicName='{name}']", ns)
        if member is None or member.get("TypeDefinition") != name + "MethodType":
            raise ValueError("A role method is absent from its standard owner: " + name)
        kind = standard.find(f"m:Method[@SymbolicName='{name}MethodType']", ns)
        arguments = []
        for direction in ("Input", "Output"):
            arguments.extend((direction, {"Name": item.get("Name"), "Type": item.get("DataType").split(":")[-1]})
                             for item in kind.findall(f"m:{direction}Arguments/m:Argument", ns))
        if [(item.tag, item.attrib) for item in method] != arguments:
            raise ValueError("A role method has an incorrect ordered signature: " + name)
        identity(name + "MethodType", method.get("TypeId"))
        identity(name + "MethodType_InputArguments", method.get("InputId"))
        if any(direction == "Output" for direction, _ in arguments):
            identity(name + "MethodType_OutputArguments", method.get("OutputId"))
        if method.get("Owner") == "RoleSet":
            for attribute, prefix in (("DeclarationIds", "RoleSetType"), ("InstanceIds", "Server_ServerCapabilities_RoleSet"),
                                      ("ServerDeclarationIds", "ServerType_ServerCapabilities_RoleSet"),
                                      ("CapabilitiesDeclarationIds", "ServerCapabilitiesType_RoleSet")):
                symbols = [prefix + "_" + name, prefix + "_" + name + "_InputArguments"]
                if any(direction == "Output" for direction, _ in arguments):
                    symbols.append(prefix + "_" + name + "_OutputArguments")
                numbers = method.get(attribute).split(",")
                if len(numbers) != len(symbols):
                    raise ValueError("A RoleSet method identity list is incomplete.")
                for symbol, value in zip(symbols, numbers):
                    identity(symbol, value)
        if member.get("DefaultAccessRestrictions") is not None:
            raise ValueError("An unreviewed role access restriction encoding was found.")
        restriction = member.find("m:DefaultAccessRestrictions", ns)
        if restriction.text != ("SigningRequired" if method.get("Owner") == "RoleSet" else "EncryptionRequired"):
            raise ValueError("The role method channel requirement changed.")
        methods.append({"name": name, "owner": method.get("Owner"), "arguments": [{"direction": direction, **argument} for direction, argument in arguments],
                        "modellingRule": member.get("ModellingRule")})
    if len(methods) != 8:
        raise ValueError("The standard role method set is incomplete.")
    owners = local.findall("Owner")
    if len(owners) != 11 or len(local) != 6 + 8 + 11:
        raise ValueError("The standard role owner set is incomplete.")
    for owner in owners:
        prefix = owner.get("StandardName")
        symbols = [prefix] + [prefix + "_" + field["Name"] for field in fields]
        for method in methods:
            if method["owner"] == "Role":
                symbols.extend((prefix + "_" + method["name"], prefix + "_" + method["name"] + "_InputArguments"))
        numbers = owner.get("Ids").split(",")
        if len(numbers) != len(symbols):
            raise ValueError("A role owner identity list is incomplete.")
        for name, value in zip(symbols, numbers):
            identity(name, value)
    capabilities = standard.find("m:ObjectType[@SymbolicName='ServerCapabilitiesType']/m:Children/m:Object[@SymbolicName='RoleSet']", ns)
    if capabilities.get("TypeDefinition") != "RoleSetType" or capabilities.get("ModellingRule") != "Optional":
        raise ValueError("The optional RoleSet capability declaration changed.")
    audit = standard.find("m:ObjectType[@SymbolicName='RoleMappingRuleChangedAuditEventType']", ns)
    if audit.get("BaseType") != "AuditUpdateMethodEventType" or audit.get("IsAbstract") != "true":
        raise ValueError("The role audit event contract changed.")
    criteria = standard.find("m:DataType[@SymbolicName='IdentityCriteriaType']", ns)
    criterion_names = [item.get("Name") for item in criteria.findall("m:Fields/m:Field", ns)]
    if len(criterion_names) != 9:
        raise ValueError("The role identity criteria set changed.")
    return {"referenceCommit": frozen["referenceCommit"], "codeImported": False,
            "inputs": [{"path": path.relative_to(reference).as_posix(), "sha256": digest(path)} for path in inputs],
            "declaration": declaration.relative_to(root).as_posix(), "declarationSha256": digest(declaration),
            "fields": fields, "methods": methods, "criteria": criterion_names,
            "identities": checked, "applicationCriterionRequiresAnonymous": True}


def verify_roles():
    """正常模式只读，显式更新才保存经过冻结来源核对的角色清单。"""
    parser = argparse.ArgumentParser(description="Verify roles against frozen standard declarations.")
    parser.add_argument("--update", action="store_true", help="Write the reviewed role model manifest.")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    manifest = build_manifest(root)
    destination = root / "docs/baseline/role-model.json"
    if args.update:
        destination.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    elif not destination.exists() or json.loads(destination.read_text(encoding="utf-8")) != manifest:
        raise ValueError("The role model manifest is absent or stale; review before using --update.")
    print(f"Verified 6 role fields, 8 methods, 11 owners, 9 identity criteria and {len(manifest['identities'])} identities; codeImported=false.")


if __name__ == "__main__":
    verify_roles()
