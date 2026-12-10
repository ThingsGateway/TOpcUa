"""逐方向报告真实TCP延迟、吞吐和双方完整进程内存，不从执行通过推断整体性能达标。"""

import argparse
import hashlib
import json
import math
from pathlib import Path
import statistics

from run_transport_benchmarks import security_cases, validate_security


# 最终性能合同要求至少五个有效重复，单轮开发测量仍保留数值但不能作为最终达标。
REQUIRED_REPETITIONS = 5

def percentile(values, fraction):
    """采用最近秩法保留真实样本，报告不会插值虚构未观察到的尾延迟。"""
    ordered = sorted(values)
    return ordered[max(0, math.ceil(len(ordered) * fraction) - 1)]


def process_metrics(before, after, collected, closed, count, samples, owner):
    """累计分配使用完整进程差值，当前及回收后内存独立呈现；历史峰值不当作采样窗峰值。"""
    for snapshot in [collected, closed]:
        if (snapshot.get("lastGcIndex", 0) <= 0 or snapshot.get("lastGcLiveBytes", -1) <= 0
                or snapshot["lastGcFragmentedBytes"] < 0
                or snapshot["lastGcLiveBytes"] != snapshot["lastGcHeapSizeBytes"] - snapshot["lastGcFragmentedBytes"]):
            raise ValueError("Collected heap observations are missing or invalid; repeat measurement with the current collector.")
    return {
        "allocatedBytesPerOperation": (after["allocatedBytes"] - before["allocatedBytes"]) / count,
        "cpuMillisecondsPerOperation": (after["cpuTicks"] - before["cpuTicks"]) / (10000 * count),
        "collections": [after[name] - before[name] for name in ["gen0Collections", "gen1Collections", "gen2Collections"]],
        "collectionsPer1000Operations": [(after[name] - before[name]) * 1000 / count
                                          for name in ["gen0Collections", "gen1Collections", "gen2Collections"]],
        "managedBeforeBytes": before["managedBytes"], "managedAfterBytes": after["managedBytes"],
        "managedAfterCollectionBytes": collected["lastGcLiveBytes"], "managedClosedBytes": closed["lastGcLiveBytes"],
        "managedAfterCollectionEstimateBytes": collected["managedBytes"], "managedClosedEstimateBytes": closed["managedBytes"],
        "managedAfterCollectionHeapSizeBytes": collected["lastGcHeapSizeBytes"],
        "managedAfterCollectionFragmentedBytes": collected["lastGcFragmentedBytes"],
        "managedAfterCollectionGcIndex": collected["lastGcIndex"], "managedClosedGcIndex": closed["lastGcIndex"],
        "committedBeforeBytes": before["heapCommittedBytes"], "committedAfterBytes": after["heapCommittedBytes"],
        "committedAfterCollectionBytes": collected["heapCommittedBytes"], "committedClosedBytes": closed["heapCommittedBytes"],
        "privateBeforeBytes": before["privateBytes"], "privateAfterBytes": after["privateBytes"],
        "privateAfterCollectionBytes": collected["privateBytes"], "privateClosedBytes": closed["privateBytes"],
        "workingSetBeforeBytes": before["workingSetBytes"], "workingSetAfterBytes": after["workingSetBytes"],
        "workingSetAfterCollectionBytes": collected["workingSetBytes"], "workingSetClosedBytes": closed["workingSetBytes"],
        "lifetimePeakWorkingSetBytes": after["peakWorkingSetBytes"],
        "sampledWindowPeakPrivateBytes": max(point[owner]["privateBytes"] for point in samples),
        "sampledWindowPeakWorkingSetBytes": max(point[owner]["workingSetBytes"] for point in samples)
    }


def metrics(run):
    """只消费当前用例所属的结构化结果，避免再次扫描日志重复统计相同样本。"""
    result = run["result"]
    count = result["successfulOperations"]
    if run["status"] != "passed" or result["failure"] is not None or count != result["requestedOperations"] or count != result["attemptedOperations"]:
        raise ValueError("A failed or incomplete direction cannot be used for successful performance pairing.")
    samples = run["externalMemory"]["samples"]
    if len(result["latencyTicks"]) != count or count <= 0 or not samples:
        raise ValueError("The raw latency or memory observations are incomplete.")
    server = {item["kind"]: item for item in run["serverProcess"]["messages"]}
    client = {item["kind"]: item for item in run["clientProcess"]["messages"]}
    frequency = result["timestampFrequency"]
    milliseconds = [ticks * 1000 / frequency for ticks in result["latencyTicks"]]
    output = {name: run[name] for name in ["identity", "workload", "batchSize", "repetition", "client", "server", "runtime"]}
    output["security"] = run.get("security", security_cases("None", "None")[0])
    output.update(operations=count, elapsedSeconds=result["elapsedTicks"] / frequency,
                  serverStartupSeconds=run["serverStartupSeconds"], clientSetupAndWarmupSeconds=run["clientSetupAndWarmupSeconds"],
                  operationsPerSecond=count * frequency / result["elapsedTicks"],
                  p50Milliseconds=percentile(milliseconds, 0.50), p95Milliseconds=percentile(milliseconds, 0.95),
                  p99Milliseconds=percentile(milliseconds, 0.99), maximumMilliseconds=max(milliseconds))
    output["clientProcess"] = process_metrics(result["before"], result["after"], result["afterCollection"], client["client-closed"]["snapshot"],
                                                count, samples, "client")
    output["serverProcess"] = process_metrics(server["server-begin"]["snapshot"], server["server-end"]["snapshot"],
                                                server["server-end"]["afterCollection"], server["server-closed"]["snapshot"],
                                                count, samples, "server")
    # 两个 PID 由同一次外部采样依次读取。逐点相加，才能保留两端内存变化的对应关系。
    output["combinedProcess"] = {
        "sampledWindowPeakPrivateBytes": max(point["client"]["privateBytes"] + point["server"]["privateBytes"] for point in samples),
        "sampledWindowPeakWorkingSetBytes": max(point["client"]["workingSetBytes"] + point["server"]["workingSetBytes"] for point in samples)
    }
    return output


def comparison(rows, label, official_direction, candidate_direction, role):
    """按相同业务及重复轮次配对，固定对端和整栈比较分别报告，保留每轮原值。"""
    official = {row["repetition"]: row for row in rows if (row["client"], row["server"]) == official_direction}
    candidate = {row["repetition"]: row for row in rows if (row["client"], row["server"]) == candidate_direction}
    identities = {(row.get("security", {}).get("policy", "None"), row.get("security", {}).get("mode", "None"),
                   row.get("security", {}).get("identity", "Anonymous")) for row in rows}
    if len(identities) != 1 or len(official) != sum((row["client"], row["server"]) == official_direction for row in rows) \
            or len(candidate) != sum((row["client"], row["server"]) == candidate_direction for row in rows):
        raise ValueError("Transport comparisons must contain one security identity and one direction per repetition.")
    if not official or set(official) != set(candidate):
        raise ValueError("A transport performance comparison is missing a complete repetition.")
    observations = []
    for repetition in sorted(official):
        baseline = official[repetition]
        measured = candidate[repetition]
        baseline_cost = sum(baseline[name + "Process"]["allocatedBytesPerOperation"] for name in role)
        measured_cost = sum(measured[name + "Process"]["allocatedBytesPerOperation"] for name in role)
        observation = {"repetition": repetition, "official": baseline["identity"], "candidate": measured["identity"],
                       "throughputSpeedup": measured["operationsPerSecond"] / baseline["operationsPerSecond"],
                       "p99Ratio": measured["p99Milliseconds"] / baseline["p99Milliseconds"],
                       "allocatedBytesRatio": measured_cost / baseline_cost if baseline_cost else None,
                       "allocationBelowHalf": measured_cost < baseline_cost * 0.5 if baseline_cost else False}
        for name in ["managedAfterCollectionBytes", "privateAfterCollectionBytes", "workingSetAfterCollectionBytes"]:
            before = sum(baseline[owner + "Process"][name] for owner in role)
            after = sum(measured[owner + "Process"][name] for owner in role)
            observation[name + "Ratio"] = after / before if before else None
        peak_scope = "combinedProcess" if len(role) == 2 else role[0] + "Process"
        for name in ["sampledWindowPeakPrivateBytes", "sampledWindowPeakWorkingSetBytes"]:
            before = baseline[peak_scope][name]
            observation[name + "Ratio"] = measured[peak_scope][name] / before if before else None
        observations.append(observation)
    names = [name for name in observations[0] if name.endswith("Ratio") or name == "throughputSpeedup"]
    # 每一轮都须满足独立内存目标，不能用中位数掩盖某轮明显超限或缺失的指标。
    targets = {name: all(row[name] is not None and row[name] < 0.5 for row in observations)
               for name in names if name != "throughputSpeedup" and name != "p99Ratio"}
    targets["allocatedBytesRatio"] = all(row["allocationBelowHalf"] for row in observations)
    acceptance = {name: "target-not-met" if not passed else "insufficient-repetitions"
                  if len(observations) < REQUIRED_REPETITIONS else "met" for name, passed in targets.items()}
    return {"comparison": label, "processes": role, "observations": observations, "memoryBelowHalfEveryRepetition": targets,
            "requiredRepetitions": REQUIRED_REPETITIONS, "observedRepetitions": len(observations), "memoryAcceptance": acceptance,
            "median": {name: statistics.median(row[name] for row in observations) if all(row[name] is not None for row in observations) else None for name in names}}


def report(folder, destination):
    """核对完整声明集合后输出全部方向及配对；报告明确本负载尚未覆盖的传输、安全和并发维度。"""
    if destination.suffix.lower() != ".md" or destination.exists() or destination.with_suffix(".json").exists():
        raise ValueError("Use a new .md report path with no existing Markdown or JSON output.")
    manifest_path = folder / "manifest.json"
    manifest_bytes = manifest_path.read_bytes()
    manifest = json.loads(manifest_bytes)
    if manifest["status"] != "passed" or not manifest.get("sourceStable") or not manifest.get("runtimeStable"):
        raise ValueError("A transport report requires a completed run with stable source and runtime inputs.")
    securities = manifest.get("securityContract", security_cases("None", "None"))
    for security in securities:
        if security not in security_cases(security["policy"], security["mode"]):
            raise ValueError("The transport security contract contains an unsupported identity.")
    expected = {(case["workload"], case["batchSize"], repetition, client, server, security["policy"], security["mode"], security["identity"])
                for case in manifest["contract"] for repetition in range(1, manifest["repetitions"] + 1)
                for client, server in manifest["directions"] for security in securities}
    actual = [(run["workload"], run["batchSize"], run["repetition"], run["client"], run["server"],
               run.get("security", securities[0])["policy"], run.get("security", securities[0])["mode"],
               run.get("security", securities[0])["identity"]) for run in manifest["runs"]]
    if len(actual) != len(expected) or len(set(actual)) != len(actual) or set(actual) != expected:
        raise ValueError("The measured directions do not match the declared workload contract.")
    if "securityContract" in manifest:
        for run in manifest["runs"]:
            for role in ("client", "server"):
                validate_security(run[role + "Process"]["messages"][0], run["security"])
    rows = [metrics(run) for run in manifest["runs"]]
    aligned = manifest.get("serverDiagnostics") == "enabled-and-protocol-verified"
    pairs = []
    for case, security in [(case, security) for case in manifest["contract"] for security in securities]:
        selected = [row for row in rows if row["workload"] == case["workload"] and row["batchSize"] == case["batchSize"] and row["security"] == security]
        for label, official, candidate, role in [
                ("Client / official Server", ("official", "official"), ("candidate", "official"), ["client"]),
                ("Server / official Client", ("official", "official"), ("official", "candidate"), ["server"]),
                ("Client + Server", ("official", "official"), ("candidate", "candidate"), ["client", "server"])]:
            pair = {**case, "security": security, **comparison(selected, label, official, candidate, role)}
            if not aligned:
                pair["memoryAcceptance"] = {name: "configuration-not-aligned" for name in pair["memoryAcceptance"]}
            pairs.append(pair)
    lines = ["# TCP服务与完整进程性能", "", f"运行模式：双方 {manifest['runtime']}；参考提交 `{manifest['referenceCommit']}`。", "",
             "安全配置：" + "、".join(item["policy"] + "/" + item["mode"] + "/" + item["identity"] for item in securities) + "。",
             "范围为TCP、每客户端一个连接及基础Session；ReadConcurrent4/16在同一Session中并发发送4/16个读取，其它请求串行；SessionLifecycle额外创建并关闭另一个Session。服务图包含1000个可写Double及求和方法。",
             "本轮实际负载：" + "、".join(dict.fromkeys(case["workload"] for case in manifest["contract"])) + "。批量与全部方向见下表。",
             "并发读取的每个逻辑操作包含所有分支的请求构造、传输、完整响应校验及汇合；批量是每个分支的节点数。B/op与延迟均按这一完整逻辑操作计算，不能当作单次RPC。",
             "实时事件负载包含触发事件的Call、事件生成、完整Publish消费及可选Republish；过滤负载生成双倍高低严重度事件并核对全部匹配项，不能将这些数值解释成单独Publish的成本。",
             "诊断配置：" + ("双方均开启，客户端通过协议读取EnabledFlag核对。" if aligned else
                "旧版本未对齐：候选开启、官方关闭。下列数值仅保留历史观察，不用于功能对等的性能验收。"), "",
             "延迟包含请求构造、传输及完整结果校验。p50/p95/p99采用原始Stopwatch样本的最近秩法；全部请求、离群样本和重复轮次均保留。",
             "累计分配与CPU来自双方完整进程；GC、存活堆、Private Bytes和Working Set分别记录。回收及关闭快照在操作计时之外。",
             "GC后存活堆采用最近完整GC的HeapSizeBytes减FragmentedBytes；原始GetTotalMemory估计单独保留，负估计值不参与比值。提交堆来自最近GC的TotalCommittedBytes，并非当前瞬时提交量。",
             "外部内存以25毫秒周期读取两个自有PID，窗口包含阶段信号开销，不包含报告阶段强制GC和完整结果序列化；采样峰值可能漏掉更短的尖峰。",
             "BCL历史峰值自进程启动累计，不能当作请求窗口峰值。Server窗口保留少量控制消息和空闲后台成本，未作人为扣除。", "",
             "分配、GC后存活堆、Private、Working Set及两个采样峰值分别以低于官方50%为目标。每项必须在全部重复轮次满足才记为满足；GC原次数和每千逻辑操作次数单独保留，不与字节指标混合。", "",
             f"本轮每个方向重复{manifest['repetitions']}次；最终合同至少需要{REQUIRED_REPETITIONS}次有效重复。次数不足时，即使本轮比值低于0.5，也仅记为局部观察。", "",
             "本结果只覆盖上列真实执行的负载和参数。其它传输、保护模式、身份、并发及未列出的行为仍需独立测量，不能据此认定116项能力、389个场景族或B01～B09整体完成。",
             "连接与准备阶段不计入操作耗时，准备归档的HistoryUpdate不构成更新性能测量。", "",
             "## 相同业务的逐轮配对", "", "数值为各轮比值的中位数。吞吐倍数越大越好，其余为新实现/官方。整栈回收后内存取两端回收快照之和，整栈窗口峰值取同次采样两端之和的最大值。", "",
             "| 负载 | 批量 | 策略/模式/身份 | 对照方式 | 吞吐倍数 | p99比 | 分配比 | GC后托管比 | GC后Private比 | GC后WorkingSet比 | 窗口Private峰值比 | 窗口WorkingSet峰值比 |",
             "| --- | ---: | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"]
    for pair in pairs:
        value = pair["median"]
        values = [value[name] for name in ["throughputSpeedup", "p99Ratio", "allocatedBytesRatio", "managedAfterCollectionBytesRatio",
                                           "privateAfterCollectionBytesRatio", "workingSetAfterCollectionBytesRatio",
                                           "sampledWindowPeakPrivateBytesRatio", "sampledWindowPeakWorkingSetBytesRatio"]]
        security = pair["security"]
        lines.append(f"| {pair['workload']} | {pair['batchSize']} | {security['policy']}/{security['mode']}/{security['identity']} | {pair['comparison']} | " + " | ".join("未定义" if number is None else f"{number:.3f}" for number in values) + " |")
    lines.extend(["", "## 内存目标逐项判定", "", "每项独立判定，不用整栈、中位数或分配结果抵消另一个指标的未达标。对照为零时比例未定义，不能判为低于50%。", "",
                  "| 负载 | 批量 | 策略/模式/身份 | 对照方式 | 分配 | GC后托管 | GC后Private | GC后WorkingSet | 窗口Private峰值 | 窗口WorkingSet峰值 |",
                  "| --- | ---: | --- | --- | --- | --- | --- | --- | --- | --- |"])
    labels = {"met": "满足", "target-not-met": "未达", "insufficient-repetitions": "重复不足", "configuration-not-aligned": "配置不对等"}
    for pair in pairs:
        values = [labels[pair["memoryAcceptance"][name]] for name in ["allocatedBytesRatio", "managedAfterCollectionBytesRatio",
                  "privateAfterCollectionBytesRatio", "workingSetAfterCollectionBytesRatio",
                  "sampledWindowPeakPrivateBytesRatio", "sampledWindowPeakWorkingSetBytesRatio"]]
        security = pair["security"]
        lines.append(f"| {pair['workload']} | {pair['batchSize']} | {security['policy']}/{security['mode']}/{security['identity']} | {pair['comparison']} | " + " | ".join(values) + " |")
    lines.extend(["", "## 全部原始方向", "", "C表示新实现，O表示官方；每行分别保留客户端/服务器成本，B/op按完整逻辑操作计算。", "",
                  "| 负载 | 批量 | 策略/模式/身份 | 轮 | Client/Server | op/s | p50 ms | p95 ms | p99 ms | max ms | Client B/op | Server B/op | Client GC 0/1/2 | Server GC 0/1/2 |",
                  "| --- | ---: | --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |"])
    for row in rows:
        client, server = row["clientProcess"], row["serverProcess"]
        direction = ("C" if row["client"] == "candidate" else "O") + "/" + ("C" if row["server"] == "candidate" else "O")
        security = row["security"]
        lines.append(f"| {row['workload']} | {row['batchSize']} | {security['policy']}/{security['mode']}/{security['identity']} | {row['repetition']} | {direction} | {row['operationsPerSecond']:.1f} | "
                     f"{row['p50Milliseconds']:.4f} | {row['p95Milliseconds']:.4f} | {row['p99Milliseconds']:.4f} | {row['maximumMilliseconds']:.4f} | "
                     f"{client['allocatedBytesPerOperation']:.1f} | {server['allocatedBytesPerOperation']:.1f} | "
                     + "/".join(map(str, client["collections"])) + " | " + "/".join(map(str, server["collections"])) + " |")
    lines.extend(["", "各方向的全部自然/回收/关闭内存、CPU、分代GC、原始延迟和采样点见同名JSON及原始manifest。退化值保留在表中，不从报告筛除。", ""])
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_text("\n".join(lines), encoding="utf-8")
    destination.with_suffix(".json").write_text(json.dumps({"scope": manifest["scope"], "runtime": manifest["runtime"], "securityContract": securities, "configurationAligned": aligned,
                                                            "sourceManifest": {"path": str(manifest_path), "sha256": hashlib.sha256(manifest_bytes).hexdigest()},
                                                            "referenceCommit": manifest["referenceCommit"], "directions": rows,
                                                            "comparisons": pairs}, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"Reported {len(rows)} directions and {len(pairs)} complete comparisons: {destination}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="Report every measured TCP direction and complete process memory.")
    parser.add_argument("folder", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    options = parser.parse_args()
    report(options.folder.resolve(), options.output.resolve())
