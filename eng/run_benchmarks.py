"""从固定参考源码构建独立基准，记录输入、运行产物与原始报告，禁止以传递包代替冻结基线。"""

import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import uuid
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
from run_dotnet import task_root
from verify import execute
from report_benchmarks import scenario_parameters


# Variant的合法标量类型逐项声明，Null、嵌套Variant与DiagnosticInfo各有不同形状合同。
BUILT_IN_VALUE_TYPES = [
    "Boolean", "SByte", "Byte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64",
    "Float", "Double", "String", "DateTime", "Guid", "ByteString", "XmlElement", "NodeId",
    "ExpandedNodeId", "StatusCode", "QualifiedName", "LocalizedText", "ExtensionObject", "DataValue"
]

# 缺失、空、完整字段和嵌套诊断不能用Variant编码场景替代。
DIAGNOSTIC_SHAPES = ["Absent", "Empty", "Fields", "Nested"]

# 现代JSON模式与XML分别保留身份，不能以Binary结果替代文本分配和解析成本。
TEXT_FORMATS = ["JsonCompact", "JsonVerbose", "JsonRawData", "Xml"]


def fingerprint(path):
    """摘要按实际文件字节计算，不依赖版本标签或文件时间推断被测身份。"""
    return {"path": str(path), "sha256": hashlib.sha256(path.read_bytes()).hexdigest(), "bytes": path.stat().st_size}


def source_inputs(root):
    """覆盖运行时、生成器、负载和构建入口，结束时重新枚举以同时发现修改、增加与删除。"""
    paths = {root / "TGateway.OpcUa.slnx", *root.glob("*.props"), *root.glob("*.targets")}
    for directory in ["src", "schema", "benchmarks", "eng"]:
        for path in (root / directory).rglob("*"):
            if path.suffix in {".cs", ".csproj", ".props", ".targets", ".xml", ".py", ".config", ".json"} and not {"obj", "bin", "__pycache__"}.intersection(path.parts):
                paths.add(path)
    return [fingerprint(path) for path in sorted(paths)]


def comparison_contract(root, suite):
    """执行前固定完整配对身份，策略 URI 从实际生成输入读取，防止只核对总数漏掉某个参数。"""
    expected = []
    for name, kind, parameter, sizes in [
        ("numeric", "NumericArrayBenchmarks", "ElementCount", [1, 1024, 262144]),
        ("datavalue", "DataValueBenchmarks", "ValueCount", [1, 100, 1000])
    ]:
        if suite in {name, "all"}:
            expected.extend({"type": kind, "parameters": f"{parameter}={size}", "operation": operation}
                            for size in sizes for operation in ["Encode", "Decode"])
    if suite in {"builtin", "text", "all"}:
        inputs = ["Null.Scalar"]
        inputs.extend(kind + "." + shape for kind in BUILT_IN_VALUE_TYPES
                      for shape in ["Scalar", "NullArray", "EmptyArray", "Array", "Matrix"])
        inputs.extend("Variant." + shape for shape in ["NullArray", "EmptyArray", "Array", "Matrix"])
        if suite in {"builtin", "all"}:
            expected.extend({"type": "BuiltInBinaryBenchmarks", "parameters": "Input=" + name, "operation": operation}
                            for name in inputs for operation in ["Encode", "Decode"])
        if suite in {"text", "all"}:
            expected.extend({"type": "BuiltInTextBenchmarks", "parameters": "Input=" + format_name + "." + name, "operation": operation}
                            for format_name in TEXT_FORMATS for name in inputs for operation in ["Encode", "Decode"])
    if suite in {"diagnostic", "all"}:
        expected.extend({"type": "DiagnosticInfoBenchmarks", "parameters": "Shape=" + shape, "operation": operation}
                        for shape in DIAGNOSTIC_SHAPES for operation in ["Encode", "Decode"])
    if suite in {"security", "all"}:
        policies = ET.parse(root / "schema" / "SecurityPolicies.xml").getroot()
        for name in ["Basic256Sha256", "Aes128_Sha256_RsaOaep"]:
            policy = policies.find(f"Policy[@Name='{name}']")
            if policy is None or not policy.get("Uri"):
                raise ValueError("A benchmark policy is missing from the production generation input.")
            expected.append({"type": "SecurityKeyDerivationBenchmarks", "parameters": "PolicyUri=" + policy.get("Uri"),
                             "operation": "Derive"})
    if suite in {"identity", "all"}:
        policies = ET.parse(root / "schema" / "SecurityPolicies.xml").getroot()
        for name in ["Basic256Sha256", "Aes128_Sha256_RsaOaep", "Aes256_Sha256_RsaPss"]:
            policy = policies.find(f"Policy[@Name='{name}']")
            if policy is None or not policy.get("Uri"):
                raise ValueError("An identity benchmark policy is missing from the production generation input.")
            expected.extend({"type": "UserNameValidationBenchmarks", "parameters": "PolicyUri=" + policy.get("Uri") + f", PasswordLength={size}",
                             "operation": "Validate"} for size in [32, 1024])
    if suite in {"certificate", "all"}:
        policies = ET.parse(root / "schema" / "SecurityPolicies.xml").getroot()
        for name in ["Basic256Sha256", "Aes128_Sha256_RsaOaep", "Aes256_Sha256_RsaPss"]:
            policy = policies.find(f"Policy[@Name='{name}']")
            if policy is None or not policy.get("Uri"):
                raise ValueError("A user certificate benchmark policy is missing from the generation input.")
            expected.extend({"type": "UserCertificateValidationBenchmarks", "parameters": "PolicyUri=" + policy.get("Uri") + f", KeySize={size}",
                             "operation": "Validate"} for size in [2048, 4096])
    return expected


def validate_benchmark_cases(output, contract):
    """连 Dry 也要求全部参数和双实现身份逐项出现，不能由进程正常退出推定过滤范围完整。"""
    expected = {(item["type"], item["parameters"], item["operation"], owner)
                for item in contract for owner in ["official", "candidate"]}
    actual = []
    reports = []
    for path in sorted((output / "bdn").rglob("*-report-full-compressed.json")):
        reports.append(fingerprint(path))
        for row in json.loads(path.read_text(encoding="utf-8-sig"))["Benchmarks"]:
            method = row["Method"]
            owner = "official" if method.startswith("Official") else "candidate" if method.startswith("Foundation") else None
            if owner is None or not row.get("Statistics") or row["Statistics"]["N"] <= 0:
                raise ValueError("A benchmark case is unidentified or has no completed observations.")
            actual.append((row["Type"], scenario_parameters(row), method.removeprefix("Official").removeprefix("Foundation"), owner))
    if len(actual) != len(expected) or len(set(actual)) != len(actual) or set(actual) != expected:
        raise ValueError("Executed benchmark cases do not match the complete parameter and implementation contract.")
    return {"expectedCases": len(expected), "actualCases": len(actual), "uniqueCases": len(set(actual)), "reports": reports}


def run_benchmarks():
    """默认只做 Dry 正确性检查；显式 Short/Medium 才生成可解释的测量样本。"""
    parser = argparse.ArgumentParser(description="Run a frozen-source OPC UA benchmark comparison.")
    parser.add_argument("--suite", choices=["numeric", "datavalue", "builtin", "text", "diagnostic", "security", "identity", "certificate", "all"], default="all")
    parser.add_argument("--job", choices=["Dry", "Quick", "Short", "Medium"], default="Dry")
    parser.add_argument("--preflight-only", action="store_true", help="Validate every text input without running a performance job; requires --suite text.")
    parser.add_argument("--input", action="append", default=[], help="Run an explicitly named builtin/text input; the manifest retains this subset scope.")
    args = parser.parse_args()
    if args.preflight_only and args.suite != "text":
        parser.error("--preflight-only requires --suite text")
    if args.input and (args.suite not in {"builtin", "text"} or args.preflight_only):
        parser.error("--input requires a builtin/text measurement")
    root = Path(__file__).resolve().parents[1]
    reference = root.parent / "opencode" / "UA-.NETStandard"
    baseline = json.loads((root / "docs" / "baseline" / "protocol-data.json").read_text(encoding="utf-8"))
    commit = subprocess.check_output(["git", "-C", str(reference), "rev-parse", "HEAD"], text=True).strip()
    changes = subprocess.check_output(["git", "-C", str(reference), "status", "--porcelain"], text=True)
    if commit != baseline["referenceCommit"] or changes.strip():
        raise ValueError("The reference checkout is not the clean frozen commit; no benchmark was started.")
    for item in baseline["inputs"]:
        if fingerprint(reference / item["path"].replace("\\", "/"))["sha256"] != item["sha256"]:
            raise ValueError("Frozen protocol input bytes changed.")
    stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ") + "-" + uuid.uuid4().hex[:8]
    scratch = task_root()
    environment = os.environ.copy()
    environment["OPCUA_TASK_ROOT"] = str(scratch)
    output = scratch / "benchmarks" / f"{args.suite}-{args.job.lower()}-{stamp}"
    output.mkdir(parents=True)
    command = [sys.executable, str(root / "eng" / "run_dotnet.py")]
    contract = comparison_contract(root, args.suite)
    if args.input:
        known = {item["parameters"].removeprefix("Input=") for item in contract}
        if len(args.input) != len(set(args.input)) or not set(args.input) <= known:
            raise ValueError("The explicit input selection is missing, duplicated or unknown.")
        contract = [item for item in contract if item["parameters"].removeprefix("Input=") in args.input]
    manifest = {"referenceCommit": commit, "job": args.job, "suite": args.suite, "status": "running", "steps": [], "inputs": [],
                "expectedComparisonCount": len(contract), "expectedComparisons": contract, "selectedInputs": args.input,
                "preflightOnly": args.preflight_only,
                "securityPolicies": ["Basic256Sha256", "Aes128_Sha256_RsaOaep"] if args.suite in {"security", "all"} else []}
    print(f"Benchmark evidence: {output}", flush=True)
    try:
        manifest["steps"].append(execute(root, command + ["build", str(reference / "src" / "Opc.Ua.Core" / "Opc.Ua.Core.csproj"),
                                                        "-c", "Release", "-f", "net10.0",
                                                        "-p:DirectoryBuildPropsPath=" + str(root / "benchmarks" / "reference" / "Reference.props"),
                                                        "-p:DirectoryBuildTargetsPath=" + str(root / "benchmarks" / "reference" / "Reference.targets")],
                                         output / "reference-build.log", 900, environment))
        manifest["steps"].append(execute(root, command + ["build", "benchmarks/TGateway.OpcUa.Benchmarks.csproj", "-c", "Release",
                                                        "-p:OtherTargetFrameworks=net10.0", "-p:GeneratePackageOnBuild=false",
                                                        "-p:SmartAssemblyIsEnabled=false"],
                                         output / "benchmark-build.log", 180, environment))
        manifest["inputs"] = source_inputs(root)
        artifacts = scratch / "artifacts"
        original = scratch / "reference" / "bin" / "Opc.Ua.Types" / "Release" / "net10.0" / "Opc.Ua.Types.dll"
        executable = artifacts / "bin" / "TGateway.OpcUa.Benchmarks" / "Release" / "net10.0" / "TGateway.OpcUa.Benchmarks.dll"
        loaded = executable.parent / "Opc.Ua.Types.dll"
        manifest["referenceAssembly"] = fingerprint(original)
        manifest["loadedReferenceAssembly"] = fingerprint(loaded)
        manifest["benchmarkAssembly"] = fingerprint(executable)
        manifest["candidateAssembly"] = fingerprint(executable.parent / "TGateway.OpcUa.dll")
        environment["OPCUA_CANDIDATE_SHA256"] = manifest["candidateAssembly"]["sha256"]
        candidate = output / "runtime" / "TGateway.OpcUa.dll"
        # 保留运行时解析所需的完整输出，并让子进程逐项核对基础库与其依赖闭包。
        shutil.copytree(executable.parent, candidate.parent)
        manifest["frozenRuntimeFiles"] = [fingerprint(path) for path in sorted(candidate.parent.rglob("*")) if path.is_file()]
        manifest["frozenCandidateAssembly"] = fingerprint(candidate)
        if manifest["frozenCandidateAssembly"]["sha256"] != manifest["candidateAssembly"]["sha256"]:
            raise ValueError("The frozen candidate runtime copy does not match the completed build.")
        environment["OPCUA_CANDIDATE_ASSEMBLY"] = str(candidate)
        if manifest["referenceAssembly"]["sha256"] != manifest["loadedReferenceAssembly"]["sha256"]:
            raise ValueError("The benchmark output contains a different OPC UA reference assembly.")
        manifest["referenceCoreAssembly"] = fingerprint(scratch / "reference/bin/Opc.Ua.Core/Release/net10.0/Opc.Ua.Core.dll")
        manifest["loadedReferenceCoreAssembly"] = fingerprint(executable.parent / "Opc.Ua.Core.dll")
        if manifest["referenceCoreAssembly"]["sha256"] != manifest["loadedReferenceCoreAssembly"]["sha256"]:
            raise ValueError("The benchmark output contains a different OPC UA Core assembly.")
        certificates = scratch / "reference/bin/Opc.Ua.Security.Certificates/Release/net10.0/Opc.Ua.Security.Certificates.dll"
        manifest["referenceCertificatesAssembly"] = fingerprint(certificates)
        manifest["loadedReferenceCertificatesAssembly"] = fingerprint(executable.parent / certificates.name)
        if manifest["referenceCertificatesAssembly"]["sha256"] != manifest["loadedReferenceCertificatesAssembly"]["sha256"]:
            raise ValueError("The benchmark output contains a different OPC UA certificate assembly.")
        core_types = scratch / "reference/bin/Opc.Ua.Core.Types/Release/net10.0/Opc.Ua.Core.Types.dll"
        manifest["referenceCoreTypesAssembly"] = fingerprint(core_types)
        manifest["loadedReferenceCoreTypesAssembly"] = fingerprint(executable.parent / core_types.name)
        if manifest["referenceCoreTypesAssembly"]["sha256"] != manifest["loadedReferenceCoreTypesAssembly"]["sha256"]:
            raise ValueError("The benchmark output contains a different OPC UA Core Types assembly.")
        manifest["archivedAssemblies"] = [fingerprint(candidate.parent / assembly.name) for assembly in
                                         [original, scratch / "reference/bin/Opc.Ua.Core/Release/net10.0/Opc.Ua.Core.dll", core_types, certificates, executable]]
        if args.suite in {"builtin", "diagnostic", "all"}:
            manifest["correctnessPreflight"] = execute(root, command + ["exec", str(executable), "--validate-builtins"],
                                                       output / "correctness-preflight.log", 120, environment)
            preflight = (output / "correctness-preflight.log").read_text(encoding="utf-8-sig")
            expected_inputs = len(BUILT_IN_VALUE_TYPES) * 5 + 1 + 4 + len(DIAGNOSTIC_SHAPES)
            marker = f"PASS: {expected_inputs} built-in Binary input identities;"
            if preflight.count(marker) != 1 or preflight.count("BuiltinBaselineLimitation: LocalizedText.EmptyFields;") != 1:
                raise ValueError("The complete built-in equivalence and ownership preflight did not finish exactly once.")
            manifest["correctnessPreflight"]["inputCount"] = expected_inputs
        if args.suite in {"text", "all"}:
            manifest["textCorrectnessPreflight"] = execute(root, command + ["exec", str(executable), "--validate-text"],
                                                           output / "text-correctness-preflight.log", 180, environment)
            text_preflight = (output / "text-correctness-preflight.log").read_text(encoding="utf-8-sig")
            text_inputs = {item["parameters"].removeprefix("Input=") for item in comparison_contract(root, "text")}
            passed = [line.removeprefix("TextPreflight: PASS ") for line in text_preflight.splitlines() if line.startswith("TextPreflight: PASS ")]
            if len(passed) != len(text_inputs) or set(passed) != text_inputs:
                raise ValueError("The complete text equivalence and ownership preflight has missing or duplicate inputs.")
            manifest["textCorrectnessPreflight"]["inputCount"] = len(text_inputs)
        filters = {"numeric": "*NumericArrayBenchmarks*", "datavalue": "*DataValueBenchmarks*", "security": "*SecurityKeyDerivationBenchmarks*",
                   "builtin": "*BuiltInBinaryBenchmarks*", "diagnostic": "*DiagnosticInfoBenchmarks*",
                   "text": "*BuiltInTextBenchmarks*", "identity": "*UserNameValidationBenchmarks*",
                   "certificate": "*UserCertificateValidationBenchmarks*", "all": "*Benchmarks*"}
        job_arguments = ["--job", "Short" if args.job == "Quick" else args.job]
        if args.job == "Quick":
            job_arguments.extend(["--launchCount", "1", "--warmupCount", "3", "--iterationCount", "5", "--iterationTime", "100"])
        manifest["jobArguments"] = job_arguments
        # 根据实际用例数量保留完整作业预算；Quick缩短迭代窗口，不裁剪负载或把Dry当作采样。
        case_seconds = {"Dry": 3, "Quick": 6, "Short": 12, "Medium": 65}[args.job]
        benchmark_timeout = max(300, len(contract) * 2 * case_seconds + 180)
        manifest["benchmarkTimeoutSeconds"] = benchmark_timeout
        print(f"Running {args.suite} / {args.job}; reference SHA256={manifest['referenceAssembly']['sha256']}", flush=True)
        if not args.preflight_only:
            selected = [filters[args.suite]] if not args.input else [filters[args.suite] + name + "*" for name in args.input]
            manifest["steps"].append(execute(root, command + ["exec", str(executable), "--filter", *selected, *job_arguments,
                                                            "--artifacts", str(output / "bdn"), "--noOverwrite", "--exporters", "json"],
                                             output / "benchmark.log", benchmark_timeout, environment))
            manifest["executionValidation"] = validate_benchmark_cases(output, contract)
        after = source_inputs(root)
        manifest["sourceStability"] = {"unchanged": after == manifest["inputs"], "inputsAfter": after}
        if not manifest["sourceStability"]["unchanged"]:
            raise ValueError("Benchmark source or build inputs changed during execution; this run cannot validate performance.")
        if manifest["frozenRuntimeFiles"] != [fingerprint(path) for path in sorted(candidate.parent.rglob("*")) if path.is_file()]:
            raise ValueError("The frozen benchmark runtime changed during execution.")
        manifest["status"] = "passed"
        manifest["measurement"] = args.job != "Dry" and not args.preflight_only
        print("PASS: benchmark execution; Dry validates execution only." if args.job == "Dry" else "PASS: measurement completed; inspect every scenario before assessing performance.", flush=True)
    except Exception as error:
        manifest["status"] = "failed"
        manifest["error"] = str(error)
        raise
    finally:
        (output / "manifest.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    run_benchmarks()
