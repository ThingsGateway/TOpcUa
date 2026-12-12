"""从正式负载目录展开缺失家族，所有维度进入运行身份，目录标签本身不代表通过验收。"""

from itertools import product
from pathlib import Path
import json
import xml.etree.ElementTree as ET


CATALOG = Path(__file__).resolve().parents[1] / "benchmarks/transport/Common/FamilyWorkloads.xml"
CASE_FIELDS = ("family", "workload", "batchSize", "scheme", "modelTypes", "modelCache", "modelDictionary", "security")


def base_workload(workload):
    """剥离已声明的故障和规模修饰，带点的聚合名称保持完整。"""
    workload = workload.removeprefix("Fault.")
    if workload.startswith("Fanout."):
        parts = workload.split(".")
        if len(parts) < 4 or not parts[-2].startswith("C") or not parts[-1].startswith("N"):
            raise ValueError("Invalid fanout workload dimensions.")
        return ".".join(parts[1:-2])
    return workload


def requires_session_transfer(workload):
    """故障注入及显式恢复负载会迁移原会话，匿名身份必须使用加密的安全通道。"""
    return workload.startswith("Fault.") or base_workload(workload) in {
        "SessionRecovery", "ReverseConnect", "ReverseConnectRecovery", "FoundationTcpRecovery",
        "ChannelFaultRecovery", "RecoveryNotifications", "ConditionRecovery", "HostingRecovery",
    }


def case_key(case):
    """运行记录中额外的指标不影响合同身份，模型、载体及安全维度不得丢失。"""
    return json.dumps({key: case[key] for key in CASE_FIELDS if key in case}, sort_keys=True, separators=(",", ":"))


def family_ids():
    """正式目录必须恰含一百六十七个不同家族，重复或空身份不能混入范围。"""
    names = [row.attrib["Id"] for row in ET.parse(CATALOG).getroot().findall("Family")]
    if len(names) != 167 or len(set(names)) != len(names) or any(not name for name in names):
        raise ValueError("The missing-family catalog must declare exactly 167 distinct family identities.")
    return names


def family_cases(selected, batch_workloads, supported):
    """按显式用例模板展开真实业务；未知入口、非法规模及重复合同直接拒绝。"""
    root = ET.parse(CATALOG).getroot()
    families = {row.attrib["Id"]: row for row in root.findall("Family")}
    profiles = {row.attrib["Name"]: row for row in root.findall("Profile")}
    if not selected or len(set(selected)) != len(selected) or set(selected) - set(family_ids()):
        raise ValueError("Select distinct family identities from the workload catalog.")
    result = []
    for name in selected:
        family = families[name]
        for template in profiles[family.attrib["Profile"]].findall("Case"):
            attributes = {**{key: value for key, value in family.attrib.items() if key not in ("Id", "Profile")}, **template.attrib}
            if attributes["Workloads"] == "$":
                attributes["Workloads"] = family.attrib["Workloads"]
            workloads = attributes["Workloads"].split(",")
            for workload in workloads:
                service = base_workload(workload)
                if service not in supported:
                    raise ValueError("A family selects an unimplemented workload: " + service)
                sizes = [int(value) for value in attributes.get("Batches", "1").split(",")] if service in batch_workloads else [1]
                topologies = attributes.get("Topologies", "1:1000").split(",")
                schemes = attributes.get("Schemes", "opc.tcp").split(",")
                model_types = attributes.get("ModelTypes", "5").split(",")
                caches = attributes.get("ModelCaches", "hot").split(",")
                policies = attributes.get("Policies", "None").split(",")
                for batch, topology, scheme, count, cache, policy in product(sizes, topologies, schemes, model_types, caches, policies):
                    clients, nodes = (int(value) for value in topology.split(":"))
                    if clients not in (1, 10, 100, 500) or nodes not in (1000, 10000, 100000) or clients * batch > nodes:
                        continue
                    if service in {"AuthenticationGeneration", "SecurityPermissions", "SecurityTrustReject"} and policy == "None":
                        raise ValueError("The selected workload requires an explicit protected policy: " + service)
                    modes = attributes.get("Modes", "Sign,SignAndEncrypt").split(",") if policy != "None" else ["None"]
                    identities = attributes.get("Identities", "Anonymous").split(",") if policy != "None" else ["Anonymous"]
                    for mode, identity in product(modes, identities):
                        # 匿名会话只能迁移到加密通道；Sign 仍保留具名身份的真实恢复覆盖。
                        if (attributes.get("Fault", "false") == "true" or requires_session_transfer(workload)) and mode == "Sign" and identity == "Anonymous":
                            continue
                        configured = workload
                        if topology != "1:1000":
                            configured = "Fanout." + service + f".C{clients}.N{nodes}"
                        if attributes.get("Fault", "false") == "true" or workload.startswith("Fault."):
                            configured = "Fault." + configured
                        item = {"family": name, "workload": configured, "batchSize": batch, "scheme": scheme,
                                "security": {"policy": policy, "mode": mode, "identity": identity,
                                             "policyUri": "http://opcfoundation.org/UA/SecurityPolicy#" + policy}}
                        if service.startswith("Model"):
                            item.update(modelTypes=int(count), modelCache=cache,
                                        modelDictionary="true" if service == "ModelDictionary103" else "false")
                        result.append(item)
    keys = [case_key(item) for item in result]
    if len(set(keys)) != len(keys) or {item["family"] for item in result} != set(selected):
        raise ValueError("The family catalog has duplicate cases or an empty family contract.")
    return result
