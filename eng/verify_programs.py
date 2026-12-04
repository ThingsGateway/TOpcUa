"""独立对照冻结标准声明及官方显式原因映射核对Programs合同，不导入或执行参考实现。"""

import argparse
import hashlib
import json
from pathlib import Path
import re
import xml.etree.ElementTree as ET

from verify_conditions import verify


def digest(path):
    """固定输入文件实际字节身份，避免仅以目录或参考提交标签推定来源一致。"""
    return hashlib.sha256(path.read_bytes()).hexdigest()


def check(root):
    """通用模型核对之后再验证五原型、九转换及八个方法原因，明确保留标准XML中的Reset冲突。"""
    model = verify(root)
    reference = root.parent / "opencode/UA-.NETStandard"
    design = reference / "tools/Opc.Ua.SourceGeneration.Core/Design/StandardTypes.xml"
    runtime = reference / "src/Opc.Ua.Core.Types/State/ProgramStateMachineState.cs"
    frozen_runtime = "709cb646f6beb501acf4b78ab091162322c185e0aebaead442bcc93d47efd33b"
    if digest(runtime) != frozen_runtime:
        raise ValueError("The frozen explicit program cause mapping source changed.")
    ns = {"m": "http://opcfoundation.org/UA/ModelDesign.xsd"}
    standard = ET.parse(design).getroot().find("m:ObjectType[@SymbolicName='ProgramStateMachineType']", ns)
    methods = {node.get("SymbolicName"): node for node in standard.findall("m:Children/m:Method", ns)}
    mapping_text = runtime.read_text(encoding="utf-8").split("protected override uint[,] CauseMappings", 1)[1].split("};", 1)[0]
    mappings = re.findall(r"Methods\.ProgramStateMachineType_(\w+)\s*,\s*Objects\.ProgramStateMachineType_(\w+)\s*,\s*Objects\.ProgramStateMachineType_(\w+)", mapping_text)
    if len(mappings) != 8 or len(set(mappings)) != 8:
        raise ValueError("The frozen explicit program mapping is incomplete or duplicated.")
    declared = {}
    for transition in standard.findall("m:Children/m:Object", ns):
        if transition.get("TypeDefinition", "").split(":")[-1] != "TransitionType":
            continue
        causes = []
        for link in transition.findall("m:References/m:Reference", ns):
            if link.find("m:ReferenceType", ns).text.split(":")[-1] == "HasCause":
                causes.append(link.find("m:TargetId", ns).text.removeprefix("ProgramStateMachineType_"))
        declared[transition.get("SymbolicName")] = causes
    path = root / "schema/ProgramMethods.xml"
    local = ET.parse(path).getroot()
    operations = []
    for item in local:
        name = item.get("Name")
        expected = methods.get(name)
        if expected is None or expected.get("ModellingRule") != "OptionalPlaceholder" \
                or expected.find("m:InputArguments", ns) is not None or expected.find("m:OutputArguments", ns) is not None:
            raise ValueError("A standard program method prototype differs: " + str(name))
        actual = set(item.get("Transitions").split())
        explicit = {transition for cause, _, transition in mappings if cause == name}
        if len(actual) != len(item.get("Transitions").split()) or actual != explicit:
            raise ValueError("A program runtime cause differs from the frozen mapping: " + name)
        if any(name not in declared[transition] for transition in actual):
            raise ValueError("A program runtime cause is absent from the standard graph: " + name)
        operations.append({"name": name, "transitions": item.get("Transitions").split(), "modellingRule": expected.get("ModellingRule")})
    if {item["name"] for item in operations} != {"Start", "Suspend", "Resume", "Halt", "Reset"} or len(operations) != 5:
        raise ValueError("The standard program controls are incomplete.")
    declared_pairs = {(cause, transition) for transition, causes in declared.items() for cause in causes}
    runtime_pairs = {(cause, transition) for cause, _, transition in mappings}
    if declared_pairs - runtime_pairs != {("Reset", "SuspendedToHalted")} or runtime_pairs - declared_pairs:
        raise ValueError("The reviewed standard program cause discrepancy changed.")
    return {"referenceCommit": model["referenceCommit"], "codeImported": False,
            "inputs": model["inputs"][:2] + [{"path": runtime.relative_to(reference).as_posix(), "sha256": frozen_runtime,
                "use": "Read eight symbolic cause mappings only; no source imported or executed"}],
            "declarations": [{"path": path.relative_to(root).as_posix(), "sha256": digest(path)},
                {"path": "schema/ConditionModel.xml", "sha256": digest(root / "schema/ConditionModel.xml")}],
            "operations": operations, "runtimeCauses": [{"method": method, "from": source, "transition": transition} for method, source, transition in mappings],
            "states": [item for item in model["states"] if item["name"].startswith("ProgramStateMachineType_")],
            "transitions": [item for item in model["transitions"] if item["name"].startswith("ProgramStateMachineType_")],
            "declaredCauseException": {"method": "Reset", "transition": "SuspendedToHalted", "preservedInModel": True,
                "runtimeChoice": "SuspendedToReady", "reason": "Explicit frozen runtime mapping disambiguates conflicting standard XML HasCause references"},
            "capacitySentinel": {"wireType": "UInt32", "unlimited": 4294967295, "recycleCountWireType": "Int32"}}


def main():
    """只有显式审核更新才写正式来源清单，普通运行拒绝过期基线。"""
    parser = argparse.ArgumentParser(description="Verify the standard Programs model and explicit causes.")
    parser.add_argument("--update", action="store_true")
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    manifest = check(root)
    path = root / "docs/baseline/programs.json"
    if args.update:
        path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    elif not path.exists() or json.loads(path.read_text(encoding="utf-8")) != manifest:
        raise ValueError("The program baseline is absent or stale; review before --update.")
    print("Verified 4 program states, 9 transitions, 5 controls and 8 explicit runtime causes; preserved 1 reviewed XML discrepancy; codeImported=false.")


if __name__ == "__main__":
    main()
