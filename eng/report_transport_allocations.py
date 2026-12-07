"""从已完成的分配采集中生成类型和完整栈报告，不将采样权重冒充精确分配。"""

import argparse
from collections import defaultdict
import hashlib
import json
from pathlib import Path


def read_capture(folder, run, *, allow_incomplete=False):
    """核对进程和原始跟踪，显式允许的缺栈窗口仍保留未完成状态及全部未归因权重。"""
    capture = folder / f"{run['role']}-{run['workload']}-{run['batchSize']}-{run['owner']}"
    trace = capture / "allocations.nettrace"
    report_path = capture / "allocations.json"
    report = json.loads(report_path.read_text(encoding="utf-8"))
    incomplete = bool(run["eventsLost"] or run["missingStackSamples"])
    expected_status = "incomplete" if incomplete else "passed"
    if run["status"] != expected_status or incomplete and not allow_incomplete:
        raise ValueError("The allocation capture did not pass: " + str(capture))
    if (report["EventsLost"] != run["eventsLost"] or report["MissingStackSamples"] != run["missingStackSamples"]
            or report["ProcessId"] != run["profiledPid"]):
        raise ValueError("The allocation process identity or event completeness differs: " + str(capture))
    if Path(report["Source"]).resolve() != trace.resolve():
        raise ValueError("The allocation report belongs to a different trace: " + str(report_path))
    if hashlib.sha256(trace.read_bytes()).hexdigest() != run["traceSha256"]:
        raise ValueError("The raw allocation trace changed: " + str(trace))
    samples = report["Samples"]
    if not samples or sum(row["Samples"] for row in samples) != report["AllocationSamples"]:
        raise ValueError("The allocation sample counts are incomplete: " + str(report_path))
    weight = sum(row["EstimatedBytes"] for row in samples)
    if (weight <= 0 or weight != run["sampledEstimatedBytes"]
            or sum(row["Samples"] for row in samples if not row["Stack"]) != report["MissingStackSamples"]):
        raise ValueError("The allocation weights or stacks are incomplete: " + str(report_path))
    if "MissingStacks" in report and (len(report["MissingStacks"]) != report["MissingStackSamples"]
            or report["MissingStacks"] != run.get("missingStacks")):
        raise ValueError("The missing-stack event details disagree: " + str(report_path))
    types = defaultdict(lambda: {"estimatedBytes": 0, "samples": 0, "sampledObjectBytes": 0,
        "minimumObjectSize": None, "maximumObjectSize": 0, "largeSamples": 0})
    stacks = []
    for row in samples:
        target = types[row["Type"]]
        for source, name in (("EstimatedBytes", "estimatedBytes"), ("Samples", "samples"),
                ("SampledObjectBytes", "sampledObjectBytes"), ("LargeSamples", "largeSamples")):
            target[name] += row[source]
        current = target["minimumObjectSize"]
        target["minimumObjectSize"] = row["MinimumObjectSize"] if current is None else min(current, row["MinimumObjectSize"])
        target["maximumObjectSize"] = max(target["maximumObjectSize"], row["MaximumObjectSize"])
        stacks.append({**row, "WeightShare": row["EstimatedBytes"] / weight})
    ordered = sorted(({"type": name, **value, "weightShare": value["estimatedBytes"] / weight}
        for name, value in types.items()), key=lambda row: row["estimatedBytes"], reverse=True)
    result = {key: run[key] for key in ("role", "owner", "workload", "batchSize", "operations", "profiledPid",
        "profiledCommand", "measurementStartUtc", "measurementEndUtc", "traceSha256")}
    if "security" in run:
        result["security"] = run["security"]
    result.update(trace=str(trace), rawReport=str(report_path), allocationSamples=report["AllocationSamples"],
        eventsLost=report["EventsLost"], missingStackSamples=report["MissingStackSamples"],
        status=expected_status, sampledObjectAllocationEvents=report.get("SampledObjectAllocationEvents"),
        missingStacks=report.get("MissingStacks", []),
        collections=report["Collections"], heapHistory=report.get("HeapHistory", []),
        heapStatistics=report.get("HeapStatistics", []), globalHistory=report.get("GlobalHistory", []),
        estimatedBytes=weight, types=ordered, stacks=sorted(stacks, key=lambda row: row["EstimatedBytes"], reverse=True))
    return result


def summarize(manifest, *, allow_incomplete=False):
    """每个采集窗口单独聚合，两方不同负载或角色不会被拼成一个分配排名。"""
    record = json.loads(manifest.read_text(encoding="utf-8"))
    allowed_statuses = {"passed", "incomplete"} if allow_incomplete else {"passed"}
    if record["status"] not in allowed_statuses or record.get("diagnosticOnly") is not True or not record["runs"]:
        raise ValueError("Use the manifest of a completed allocation capture.")
    results = [read_capture(manifest.parent, run, allow_incomplete=allow_incomplete) for run in record["runs"]]
    expected_status = "incomplete" if any(row["status"] == "incomplete" for row in results) else "passed"
    if record["status"] != expected_status:
        raise ValueError("The diagnostic parent status disagrees with its window completeness.")
    identities = {(row["role"], row["owner"], row["workload"], row["batchSize"]) for row in results}
    if len(identities) != len(results):
        raise ValueError("The allocation manifest contains duplicate capture identities.")
    return {"source": str(manifest), "sourceSha256": hashlib.sha256(manifest.read_bytes()).hexdigest(),
        "diagnosticOnly": True, "status": expected_status,
        "limitations": "AllocationTick weights and sample counts do not represent exact type allocation bytes or total object counts.",
        "captures": results}


def cell(value):
    """类型名可能包含表格分隔符或换行，Markdown展示必须保持表格边界。"""
    return str(value).replace("|", "\\|").replace("\r", " ").replace("\n", " ")


def render(report, top):
    """摘要保留主要类型和完整业务栈；同名JSON包含所有类型和全部栈。"""
    lines = ["# 托管分配类型与调用栈", "",
        "以下仅用于定位。权重为 GCAllocationTick 的累计分配间隔估算；对象大小和样本数只表示实际命中的样本。",
        "权重占比不是精确类型分配占比，不能以采样权重除以操作数替代正式 B/op。完整类型和全部栈见同名 JSON。", ""]
    if any(capture["eventsLost"] or capture["missingStackSamples"] for capture in report["captures"]):
        lines += ["本报告含未完成的诊断窗口；缺栈与丢事件仍保留，不能作为完整归因或正式性能验收。", ""]
    for capture in report["captures"]:
        security = capture.get("security")
        if security is not None:
            lines += ["安全配置：" + cell(security["policy"] + "/" + security["mode"] + "/" + security["identity"]) + "。", ""]
        lines += [f"## {capture['workload']}/{capture['batchSize']} — {capture['role']} / {capture['owner']}", "",
            f"操作数 {capture['operations']}；分配样本 {capture['allocationSamples']}；丢事件 {capture['eventsLost']}；缺栈 {capture['missingStackSamples']}。",
            f"窗口 {capture['measurementStartUtc']} 至 {capture['measurementEndUtc']}。", "",
            "| 分配类型 | 样本 | 权重字节 | 权重占比 | 样本对象大小范围 | 大对象样本 |",
            "| --- | ---: | ---: | ---: | ---: | ---: |"]
        for row in capture["types"][:top]:
            lines.append(f"| {cell(row['type'])} | {row['samples']} | {row['estimatedBytes']} | {row['weightShare']:.2%} | "
                f"{row['minimumObjectSize']}–{row['maximumObjectSize']} | {row['largeSamples']} |")
        lines += ["", f"### 权重最高的 {min(top, len(capture['stacks']))} 条分配栈", "",
            "栈从分配点向调用者排列，保留异步状态机与框架帧；归因须结合真实调用链与样本对象大小。", ""]
        for index, row in enumerate(capture["stacks"][:top], 1):
            lines += [f"{index}. {cell(row['Type'])}：{row['Samples']} 个样本，权重 {row['EstimatedBytes']} B "
                f"（{row['WeightShare']:.2%}），对象 {row['MinimumObjectSize']}–{row['MaximumObjectSize']} B。", "",
                "```text", *(row["Stack"] or ["[未归因：原始分配事件没有可解析的调用栈]"]), "```", ""]
        if capture["eventsLost"] or capture["missingStackSamples"]:
            lines += ["诊断状态：未完成。未归因样本仍计入总权重和类型统计，不能据此声称全部热点已定位。", ""]
        if capture.get("missingStacks"):
            lines += ["### 缺栈事件", "", "| 跟踪起点后毫秒 | 线程 | 分配类型 | 对象字节 | 权重字节 |",
                "| ---: | ---: | --- | ---: | ---: |"]
            for missing in capture["missingStacks"]:
                lines.append(f"| {missing['TimeMilliseconds']:.3f} | {missing['ThreadId']} | {cell(missing['Type'])} | "
                    f"{missing['ObjectSize']} | {missing['EstimatedBytes']} |")
            lines.append("")
        if capture.get("heapHistory"):
            lines += ["### GC堆与判代证据", "",
                "存活量为各代回收后对象字节之和，分配采样权重不参与计算；完整逐代预算、晋升和全局GC事件保存在JSON。",
                "判代原因由对应事件版本解码，未知版本保留原始位域而不推测。", "",
                "| 跟踪起点后毫秒 | 堆 | 版本 | 判代原因 | 回收后存活字节 | 回收后碎片字节 |",
                "| ---: | ---: | --- | --- | ---: | ---: |"]
            for history in capture["heapHistory"]:
                known = history["VersionRecognized"]
                reasons = "; ".join(f"{item['Name']}={item['Value']}" for item in history["Reasons"]) or "无非零原因"
                live = sum(item["LiveAfter"] for item in history["Generations"]) if known else None
                fragmented = sum(item["Fragmentation"] for item in history["Generations"]) if known else None
                lines.append(f"| {history['TimeMilliseconds']:.3f} | {history['HeapIndex']} | {history['Version']}"
                    + ("" if known else "（未识别）") + f" | {cell(reasons) if known else '保留原位域'} | "
                    + (str(live) if known else "未知") + " | " + (str(fragmented) if known else "未知") + " |")
            lines.append("")
    return "\n".join(lines)


def main():
    """显式指定报告位置且拒绝覆盖，原始跟踪与历史报告保持不变。"""
    parser = argparse.ArgumentParser(description="Report allocation types and complete stacks from a successful transport capture.")
    parser.add_argument("--manifest", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True, help="New report stem; .json and .md are added.")
    parser.add_argument("--top", type=int, default=15)
    parser.add_argument("--include-incomplete", action="store_true",
        help="Render explicitly incomplete windows with missing-stack groups and quality status preserved.")
    args = parser.parse_args()
    if args.top <= 0:
        parser.error("--top must be positive.")
    output = args.output.resolve()
    targets = (output.with_suffix(".json"), output.with_suffix(".md"))
    if any(path.exists() for path in targets) or not output.parent.is_dir():
        parser.error("The report directory must exist and both output files must be new.")
    report = summarize(args.manifest.resolve(), allow_incomplete=args.include_incomplete)
    text = render(report, args.top)
    targets[0].write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    targets[1].write_text(text, encoding="utf-8")
    print(targets[1])


if __name__ == "__main__":
    main()
