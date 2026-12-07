"""从单次完整的冻结源码测量生成对照报告，保留全部场景与原始统计，不拼接多轮最佳值。"""

import argparse
import hashlib
import json
import math
from pathlib import Path


def digest(path):
    """记录报告所依据的原始文件身份，方便与当次测量清单交叉核对。"""
    return {"path": str(path), "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}


def metric(row):
    """提取纳秒、分配、GC 和各次采样，缺失或未完成的结果不能成为正式比较。"""
    statistics = row.get("Statistics")
    memory = row.get("Memory")
    if not statistics or not memory or not math.isfinite(statistics["Mean"]) or statistics["Mean"] <= 0:
        raise ValueError(f"Missing valid measured statistics: {row['FullName']}")
    actual = [item for item in row["Measurements"] if item["IterationMode"] == "Workload" and item["IterationStage"] == "Actual"]
    if not actual or any(item["Operations"] <= 0 for item in actual):
        raise ValueError("The report has no completed workload observations.")
    return {"statistics": statistics, "memory": memory,
            "gcPer1000Operations": {item["Descriptor"]["DisplayName"]: item["Value"] for item in row["Metrics"]
                                    if item["Descriptor"]["Id"] in {"Gen0Collects", "Gen1Collects", "Gen2Collects"}},
            "actualSampleCount": len(actual), "launches": sorted({item["LaunchIndex"] for item in actual})}


def duration(statistics):
    """按同一单位呈现均值与 BDN 置信区间半宽，不把单次分配或离散度换算成进程内存。"""
    mean = statistics["Mean"]
    margin = statistics["ConfidenceInterval"]["Margin"]
    scale, unit = (1000, "µs") if mean >= 1000 else (1, "ns")
    return f"{mean / scale:.3f} ± {margin / scale:.3f} {unit}"


def scenario_order(key):
    """数值规模保持数值顺序，策略 URI 等文字参数按原文排序，不把新增参数强制转成整数。"""
    kind, parameters, operation = key
    value = parameters.split("=", 1)[1] if "=" in parameters else ""
    parameter = (0, int(value)) if value.isdecimal() else (1, value)
    return kind, operation, parameter


def scenario_parameters(row):
    """显示列可能截断URI或自定义负载名，身份始终从完整名称还原并交给完整合同核对。"""
    if row["Type"] in {"BuiltInBinaryBenchmarks", "BuiltInTextBenchmarks"}:
        marker = "(Input: "
        if marker not in row["FullName"] or not row["FullName"].endswith(")"):
            raise ValueError("The built-in benchmark is missing its complete input identity.")
        value = row["FullName"].rsplit(marker, 1)[1][:-1]
        name = json.loads(value) if value.startswith('"') else value
        segments = 3 if row["Type"] == "BuiltInTextBenchmarks" else 2
        if not isinstance(name, str) or len(name.split(".")) != segments or any(not part.isascii() or not part.isalnum() for part in name.split(".")):
            raise ValueError("The built-in benchmark has an invalid semantic input identity.")
        return "Input=" + name
    if row["Type"] not in {"SecurityKeyDerivationBenchmarks", "UserNameValidationBenchmarks", "UserCertificateValidationBenchmarks"} or not row["Parameters"].startswith("PolicyUri="):
        return row["Parameters"]
    marker = "(PolicyUri: "
    if marker not in row["FullName"] or not row["FullName"].endswith(")"):
        raise ValueError("The security benchmark is missing its full policy identity.")
    values = row["FullName"].split(marker, 1)[1][:-1]
    policy, consumed = json.JSONDecoder().raw_decode(values)
    if not isinstance(policy, str) or not policy:
        raise ValueError("The security benchmark has an invalid policy identity.")
    remaining = values[consumed:]
    if row["Type"] == "UserNameValidationBenchmarks":
        prefix = ", PasswordLength: "
        if not remaining.startswith(prefix) or not remaining[len(prefix):].isdecimal():
            raise ValueError("The identity benchmark is missing its full password-length identity.")
        return "PolicyUri=" + policy + ", PasswordLength=" + remaining[len(prefix):]
    if row["Type"] == "UserCertificateValidationBenchmarks":
        prefix = ", KeySize: "
        if not remaining.startswith(prefix) or not remaining[len(prefix):].isdecimal():
            raise ValueError("The user certificate benchmark is missing its full RSA-key-size identity.")
        return "PolicyUri=" + policy + ", KeySize=" + remaining[len(prefix):]
    if remaining:
        raise ValueError("The security benchmark contains an unexpected parameter.")
    return "PolicyUri=" + policy


def report():
    """只接受已通过的非 Dry 单轮清单，要求每个参数组合都有完整的官方与新库配对。"""
    parser = argparse.ArgumentParser(description="Summarize one completed frozen-source benchmark run.")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if args.output.suffix.lower() != ".md":
        parser.error("The report output must use the .md suffix; its companion JSON is written separately.")
    evidence = args.evidence.resolve()
    manifest_path = evidence / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
    if manifest["status"] != "passed" or manifest["job"] == "Dry" or not manifest.get("measurement"):
        raise ValueError("Only a completed non-Dry measurement can produce a performance report.")
    if manifest["referenceAssembly"]["sha256"] != manifest["loadedReferenceAssembly"]["sha256"]:
        raise ValueError("The measured reference assembly did not match the frozen source build.")
    if "referenceCoreAssembly" in manifest and manifest["referenceCoreAssembly"]["sha256"] != manifest["loadedReferenceCoreAssembly"]["sha256"]:
        raise ValueError("The measured Core assembly did not match the frozen source build.")
    for component in ["Certificates", "CoreTypes"]:
        reference_key = "reference" + component + "Assembly"
        loaded_key = "loadedReference" + component + "Assembly"
        if reference_key in manifest and manifest[reference_key]["sha256"] != manifest[loaded_key]["sha256"]:
            raise ValueError("A measured identity component did not match the frozen source build.")
    candidate_assembly = manifest.get("frozenCandidateAssembly")
    if candidate_assembly and (candidate_assembly["sha256"] != manifest["candidateAssembly"]["sha256"]
                      or not manifest.get("sourceStability", {}).get("unchanged")):
        raise ValueError("The candidate identity or source inputs changed during the measured run.")
    files = sorted((evidence / "bdn").rglob("*-report-full-compressed.json"))
    groups = {}
    hosts = []
    for path in files:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        hosts.append(data["HostEnvironmentInfo"])
        for row in data["Benchmarks"]:
            method = row["Method"]
            owner = "official" if method.startswith("Official") else "candidate" if method.startswith("Foundation") else None
            if owner is None:
                raise ValueError(f"Unrecognized benchmark method: {method}")
            operation = method.removeprefix("Official").removeprefix("Foundation")
            key = row["Type"], scenario_parameters(row), operation
            pair = groups.setdefault(key, {})
            if owner in pair:
                raise ValueError("Duplicate benchmark result; do not combine multiple runs in one report.")
            pair[owner] = metric(row)
    expected = manifest.get("expectedComparisonCount")
    if expected is None:
        expected = {"numeric": 6, "datavalue": 6, "security": 1,
                    "all": 13 if "referenceCoreAssembly" in manifest else 12}.get(manifest["suite"])
    if type(expected) is not int or expected <= 0:
        raise ValueError("The benchmark manifest has an invalid comparison contract.")
    if len(groups) != expected or any(set(pair) != {"official", "candidate"} for pair in groups.values()):
        raise ValueError("The benchmark suite is incomplete or contains an unmatched scenario.")
    if "expectedComparisons" in manifest:
        contract = [(item["type"], item["parameters"], item["operation"]) for item in manifest["expectedComparisons"]]
        if len(contract) != expected or len(set(contract)) != expected or set(contract) != set(groups):
            raise ValueError("The measured parameter identities do not match the benchmark contract.")
    comparisons = []
    for (kind, parameters, operation), pair in sorted(groups.items(), key=lambda item: scenario_order(item[0])):
        official, candidate = pair["official"], pair["candidate"]
        ratio = candidate["statistics"]["Mean"] / official["statistics"]["Mean"]
        old_bytes = official["memory"]["BytesAllocatedPerOperation"]
        new_bytes = candidate["memory"]["BytesAllocatedPerOperation"]
        allocation_ratio = new_bytes / old_bytes if old_bytes else None
        comparisons.append({"type": kind, "parameters": parameters, "operation": operation, **pair,
                            "ratioOfMeans": ratio, "throughputRatio": 1 / ratio, "allocationRatio": allocation_ratio,
                            "meanMeetsB01Target": operation in {"Encode", "Decode"} and ratio <= 0.8,
                            "meanMeetsThroughputTarget": ratio <= 0.8,
                            "zeroAllocationEquivalent": old_bytes == 0 and new_bytes == 0,
                            "allocationMeetsTarget": old_bytes > 0 and new_bytes < old_bytes * 0.5})
    output = args.output.resolve()
    output.parent.mkdir(parents=True, exist_ok=True)
    summary = {"evidence": str(evidence), "referenceCommit": manifest["referenceCommit"], "job": manifest["job"],
               "referenceAssembly": manifest["referenceAssembly"], "reports": [digest(path) for path in files],
               "candidateAssembly": candidate_assembly, "sourceInputCount": len(manifest["inputs"]),
               "manifest": digest(manifest_path), "hostEnvironments": hosts, "comparisons": comparisons,
               "expectedComparisonCount": expected}
    if "referenceCoreAssembly" in manifest:
        summary["referenceCoreAssembly"] = manifest["referenceCoreAssembly"]
    output.with_suffix(".json").write_text(json.dumps(summary, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    lines = ["# 冻结源码性能对照", "", f"参考提交：`{manifest['referenceCommit']}`；作业：{manifest['job']}；单轮完整结果。",
             f"官方 DLL SHA256：`{manifest['referenceAssembly']['sha256']}`。", "",
             "本报告由 `eng/report_benchmarks.py` 从同一轮原始 JSON 生成。双方均为 net10.0 / JIT / Release，输入、配额和返回存储所有权一致；各 Setup 检查线字节、解码字段或双方派生字节，并校验实际加载的官方程序集。", "",
             "耗时比为新库 Mean / 官方 Mean，越小越快；均值后的 ± 为 BDN 原始置信区间半宽。它不同于 BDN Ratio 分布，不是进程延迟的 p99。分配为每操作累计托管字节，不能据此推导常驻或峰值内存。", ""]
    if manifest["job"] == "Quick":
        lines.extend(["Quick采用一个启动进程、三轮预热、五轮100毫秒测量，用于全参数开发反馈。它保留所有输入和双实现，不等同于Medium的统计精度；高离散度、置信区间重叠及退化继续保留，不据此宣称全量性能达标。", ""])
    if any(row["type"] == "BuiltInBinaryBenchmarks" for row in comparisons):
        lines.extend(["内置值分别对照标量、null数组、空数组、完整四值数组和二维矩阵；嵌套Variant只测合法数组形状，Null单独测标量。包含全部内置值类别的Unicode、整数极值、特殊浮点、四类节点身份、未知Binary/XML扩展正文和完整DataValue；每个Setup独立核对线字节、全部解码值和矩阵维度，再破坏输入缓冲检查返回存储所有权。LocalizedText的空语言与空文本由黄金字节独立校验；冻结官方公共模型将其归一为空值，未作为语义不同的配对性能样本。", ""])
    if any(row["type"] == "DiagnosticInfoBenchmarks" for row in comparisons):
        lines.extend(["DiagnosticInfo不属于合法Variant正文，单列缺失、空、七字段和四层嵌套诊断。双方逐字节及逐字段核对，包含来源缓冲破坏后的独立存储检查；缺失与空按规范零掩码归一进行校验。", ""])
    if candidate_assembly:
        lines.extend([f"新库固定 DLL SHA256：`{candidate_assembly['sha256']}`；{len(manifest['inputs'])} 个输入在运行结束时重新枚举且未变化。每个 Setup 同时核对双方实际加载 DLL 身份。", ""])
    if "referenceCoreAssembly" in manifest and any(row["type"] == "SecurityKeyDerivationBenchmarks" for row in comparisons):
        lines.extend([f"官方 Core DLL SHA256：`{manifest['referenceCoreAssembly']['sha256']}`。密钥派生直接调用冻结通道使用的 P_SHA256 入口，双方均包含所选策略两个方向的最终独占数组：Basic 每方向 80 B，Aes128 每方向 64 B，未参数化的历史负载为 Basic。它是原语测量，不是加密 TCP、会话或 Token 续期的端到端验收。", ""])
    if any(row["type"] == "UserNameValidationBenchmarks" for row in comparisons):
        lines.extend(["用户名场景让双方验证同一份官方生成密文、接收证书和会话 nonce；32 B 为传统 RSA 格式，1024 B 为 RSAEncryptedSecret。计量包含完整解密、格式/认证/挑战检查、精确凭据比较、短期明文清零及独立私钥句柄获取/释放，不包含 TCP、应用签名或完整 ActivateSession。", ""])
    if any(row["type"] == "UserCertificateValidationBenchmarks" for row in comparisons):
        lines.extend(["用户证书场景让双方验证相同的签名专用自签用户叶、BCL 独立签名、服务器证书原文与 nonce。三种策略和 RSA2048/4096 分别配对，计量包含每次 DER 解析、用户证明、用途、时间、显式叶信任、完整链签名与精确账户比较。官方使用公开 CertificateManager 的签名用途与单次 TrustScope，保持原始校验并禁用结果缓存和外部证书下载；新库使用实际生产 UaUserCertificateToken.Validate。此负载没有中间 CA/CRL、目录证书库、完整身份对象构造、TCP、会话或请求期间的凭据到期分支，不据此推定这些成本。", ""])
    for kind in sorted({item["type"] for item in comparisons}):
        lines.extend([f"## {kind}", "", "| 操作 | 规模 | 官方均值 ± 误差 | 新库均值 ± 误差 | 耗时比 | 官方/新库分配 | 分配比 |",
                      "| --- | ---: | ---: | ---: | ---: | ---: | ---: |"])
        for row in comparisons:
            if row["type"] != kind:
                continue
            old = row["official"]
            new = row["candidate"]
            allocation = "零分配等价" if row["zeroAllocationEquivalent"] else "无基线" if row["allocationRatio"] is None else f"{row['allocationRatio']:.3f}"
            scale = row["parameters"].split("=", 1)[1] if "=" in row["parameters"] else "双方各 80 B"
            lines.append(f"| {row['operation']} | {scale} | {duration(old['statistics'])} | {duration(new['statistics'])} | {row['ratioOfMeans']:.3f} | {old['memory']['BytesAllocatedPerOperation']:.3f} / {new['memory']['BytesAllocatedPerOperation']:.3f} B | {allocation} |")
        lines.append("")
    speed = sum(item["meanMeetsThroughputTarget"] for item in comparisons)
    allocation = sum(item["allocationMeetsTarget"] for item in comparisons)
    zero_allocation = sum(item["zeroAllocationEquivalent"] for item in comparisons)
    lines.extend([f"本轮 {len(comparisons)} 组配对中，观察均值达到 1.25 倍吞吐参照的有 {speed} 组，累计分配严格低于官方 50%的有 {allocation} 组，双方零分配等价的有 {zero_allocation} 组。零基线的比例未定义，零分配等价不计入低于50%的达标数量。原语结果不计作 B01/B02 主场景通过；此处未对比值作独立显著性判定，全部主矩阵尚未完成，整体性能与内存需求未通过验收。", "",
                  f"证据目录：`{evidence}`。同名 JSON 保存 Median、StdDev、完整置信区间、原始统计样本、GC 与原始报告摘要；完整逐迭代记录保留在该目录的 BDN 原始报告中。", "",
                  "本轮未包含的范围包括生成/动态业务复杂结构、JSON/XML映射、真实TCP、完整安全通道、订阅、历史、恢复和进程常驻/峰值内存；内置Binary与诊断范围仅按上方实际配对表认定。", ""])
    output.write_text("\n".join(lines), encoding="utf-8")
    print(f"Report: {output}; paired scenarios: {len(comparisons)}")


if __name__ == "__main__":
    report()
