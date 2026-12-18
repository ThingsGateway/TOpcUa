"""执行独立驱动测试、示例或本机 NativeAOT 验收，保留每次运行的独立日志与摘要。"""

import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
import platform
from pathlib import Path
import socket
import signal
import shutil
import subprocess
import sys
import time
import uuid
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
from run_dotnet import task_root

# 示例策略集合只包含真实接入生产链路的实现，all逐项创建匹配私钥类型的身份。
SAMPLE_POLICIES = ("Basic256Sha256", "Aes128_Sha256_RsaOaep", "Aes256_Sha256_RsaPss", "Basic128Rsa15", "Basic256",
                   "ECC_nistP256", "ECC_nistP384", "ECC_brainpoolP256r1", "ECC_brainpoolP384r1")


def fingerprint(path):
    """记录实际输入与产物字节身份，路径和时间戳不能代替内容校验。"""
    return {"path": str(path), "sha256": hashlib.sha256(path.read_bytes()).hexdigest(), "bytes": path.stat().st_size}


def official_package_inputs(root, assets_path, runtime):
    """按还原清单定位官方包，核对统一版本、来源提交及 JIT 宿主实际复制的程序集。"""
    version = ET.parse(root / "PackageVersions.props").findtext(".//OpcUaOfficialVersion")
    assets = json.loads(assets_path.read_text(encoding="utf-8-sig"))
    commits = set()
    assemblies = []
    for identity, target in assets["targets"]["net10.0"].items():
        if not identity.startswith("OPCFoundation.NetStandard.Opc.Ua."):
            continue
        package, resolved = identity.split("/")
        if resolved != version:
            raise ValueError(f"Expected official package version {version}, got {identity}.")
        # 优先级与 NuGet 一致，隔离还原允许从已有包缓存解析依赖。
        relative = assets["libraries"][identity]["path"]
        folder = next(Path(base) / relative for base in assets["packageFolders"] if (Path(base) / relative).is_dir())
        repository = ET.parse(folder / (package.lower() + ".nuspec")).find(".//{*}repository")
        commits.add(repository.attrib["commit"])
        for path in target["runtime"]:
            original = fingerprint(folder / path)
            if runtime is not None and fingerprint(runtime / Path(path).name)["sha256"] != original["sha256"]:
                raise ValueError(f"The official host assembly differs from {identity}: {path}")
            assemblies.append(original)
    if len(commits) != 1 or not assemblies:
        raise ValueError("The official runtime packages must come from one reference commit.")
    return commits.pop(), assemblies


def source_inputs(root):
    """枚举源码、模型、夹具和传输宿主，结束时重新枚举以识别新增和删除。"""
    paths = {root / "TOpcUa.slnx", *root.glob("*.props"), *root.glob("*.targets")}
    for directory in ["src", "schema", "tests", "samples", "eng", "benchmarks/transport", "benchmarks/Generators"]:
        for path in (root / directory).rglob("*"):
            if path.suffix.lower() in {".cs", ".csproj", ".props", ".targets", ".xml", ".bsd", ".py", ".config", ".json", ".runsettings"} and not {"obj", "bin", "__pycache__"}.intersection(path.parts):
                paths.add(path)
    reference_schemas = root.parent / "opencode" / "UA-.NETStandard" / "src" / "Opc.Ua.Types" / "Schema"
    for name in ["UANodeSet.xsd", "OPCBinarySchema.xsd"]:
        schema = reference_schemas / name
        if schema.is_file():
            paths.add(schema)
    return [fingerprint(path) for path in sorted(paths)]


def archive_test_runtime(scratch, output, framework):
    """每个框架执行后保留本轮测试和产品 DLL，后续重建不能覆盖该轮产物证据。"""
    destination = output / "runtime" / framework
    destination.mkdir(parents=True)
    identities = []
    for name in ["TOpcUa", "TOpcUa.Tests"]:
        original = scratch / "artifacts" / "bin" / name / "Release" / framework / (name + ".dll")
        target = destination / original.name
        before = fingerprint(original)
        shutil.copyfile(original, target)
        after = fingerprint(target)
        if before["sha256"] != after["sha256"]:
            raise ValueError("A verification runtime changed while its evidence was archived.")
        identities.append({"original": before, "archived": after})
    return identities


def execute(root, command, log, timeout, environment=None):
    """仅等待当前步骤的自有子进程，超时或非零退出保留原始日志并终止验收。"""
    started = time.monotonic()
    with log.open("w", encoding="utf-8") as stream:
        process = subprocess.Popen(command, cwd=root, stdout=stream, stderr=subprocess.STDOUT, env=environment,
                                   creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if os.name == "nt" else 0,
                                   start_new_session=os.name != "nt")
        try:
            code = process.wait(timeout=timeout)
        except (subprocess.TimeoutExpired, KeyboardInterrupt):
            if process.poll() is None:
                if os.name == "nt":
                    subprocess.run(["taskkill", "/PID", str(process.pid), "/T", "/F"], stdout=stream, stderr=subprocess.STDOUT, timeout=15)
                else:
                    os.killpg(process.pid, signal.SIGKILL)
                process.wait(timeout=15)
            raise
    if code != 0:
        raise RuntimeError(f"Verification exited {code}; log: {log}")
    return {"command": command, "exitCode": code, "seconds": round(time.monotonic() - started, 3), "log": str(log)}


def endpoint():
    """短暂保留系统分配端口，仅由随后启动的当前验收服务器使用。"""
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return f"opc.tcp://127.0.0.1:{listener.getsockname()[1]}/verification"


def inspect_trx(path):
    """核对单次完整结果与测试定义身份，不把重复结果或定向执行累加成总覆盖。"""
    namespace = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    report = ET.parse(path).getroot()
    results = report.findall("t:Results/t:UnitTestResult", namespace)
    definitions = report.findall("t:TestDefinitions/t:UnitTest", namespace)
    ids = [result.attrib["testId"] for result in results]
    counters = report.find("t:ResultSummary/t:Counters", namespace).attrib
    if not results or len(ids) != len(set(ids)) or set(ids) != {item.attrib["id"] for item in definitions}:
        raise ValueError(f"TRX test identities are incomplete or duplicated: {path}")
    if int(counters["total"]) != len(results) or int(counters["passed"]) != len(results) or any(item.attrib["outcome"] != "Passed" for item in results):
        raise ValueError(f"TRX contains failed or unexecuted tests: {path}")
    return {"path": str(path), "passed": len(results), "failed": 0, "skipped": 0,
            "names": sorted(item.attrib["testName"] for item in results)}


def verify():
    """根据显式入口执行短验收，不隐式启动基准、长稳或任何 Gateway 宿主。"""
    parser = argparse.ArgumentParser(description="Run standalone OPC UA verification.")
    parser.add_argument("mode", choices=["tests", "samples", "aot"])
    parser.add_argument("--framework", nargs="+", choices=["net10.0"], default=["net10.0"])
    parser.add_argument("--sample", choices=["QuickStart", "Validation", "History"], default=None)
    parser.add_argument("--rid", default="win-x64")
    parser.add_argument("--security", choices=["None", "Sign", "SignAndEncrypt", "all"], default="None",
                        help="Run the QuickStart certificate-directory example with explicit message protection.")
    parser.add_argument("--policy", choices=[*SAMPLE_POLICIES, "all"],
                        default="Basic256Sha256", help="Select an implemented QuickStart security policy.")
    parser.add_argument("--identity", choices=["Anonymous", "UserName", "Certificate"], default="Anonymous",
                        help="Select the QuickStart session identity; username examples require explicit message protection.")
    args = parser.parse_args()
    if args.security != "None" and (args.mode == "tests" or args.sample in {"Validation", "History"}):
        parser.error("Explicit sample security applies to QuickStart execution, not the test runner or Validation alone.")
    if args.policy != "Basic256Sha256" and args.security == "None":
        parser.error("An explicit QuickStart policy requires Sign, SignAndEncrypt, or all message modes.")
    if args.identity != "Anonymous" and (args.security == "None" or args.mode == "tests" or args.sample in {"Validation", "History"}):
        parser.error("The username example requires QuickStart and Sign, SignAndEncrypt, or all message modes.")
    if args.mode == "aot" and (platform.system() != "Windows" or platform.machine().upper() not in {"AMD64", "X86_64"} or args.rid != "win-x64"):
        parser.error("This execution entry validates win-x64 on a Windows x64 host; other RID execution is not yet verified.")
    root = Path(__file__).resolve().parents[1]
    stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ") + "-" + uuid.uuid4().hex[:8]
    scratch = task_root()
    environment = os.environ.copy()
    environment["OPCUA_TASK_ROOT"] = str(scratch)
    output = scratch / "verification" / f"{args.mode}-{stamp}"
    output.mkdir(parents=True)
    command = [sys.executable, str(root / "eng" / "run_dotnet.py")]
    # 记录本次实际选用的 SDK，不依赖仓库内固定版本文件。
    sdk_version = subprocess.check_output(command + ["--version"], cwd=root, env=environment, text=True, timeout=60).strip()
    manifest = {"mode": args.mode, "security": args.security, "policy": args.policy, "identity": args.identity,
                "sdk": {"version": sdk_version}, "steps": [], "status": "running",
                "inputs": source_inputs(root)}
    print(f"Verification evidence: {output}", flush=True)
    try:
        names = None
        for framework in dict.fromkeys(args.framework):
            if args.mode == "tests":
                results = output / framework
                step = execute(root, command + ["test", "tests/TOpcUa.Tests/TOpcUa.Tests.csproj", "-c", "Release", "-f", framework,
                                               "--results-directory", str(results), "--logger", "trx"], output / f"{framework}-tests.log", 2400, environment)
                reports = list(results.glob("*.trx"))
                if len(reports) != 1:
                    raise ValueError("Expected exactly one TRX report for a framework.")
                step["result"] = inspect_trx(reports[0])
                step["result"]["report"] = fingerprint(reports[0])
                step["runtime"] = archive_test_runtime(scratch, output, framework)
                current = step["result"].pop("names")
                if names is not None and current != names:
                    raise ValueError("Target frameworks executed different test name sets.")
                names = current
                manifest["steps"].append(step)
                print(f"PASS: {framework}: {step['result']['passed']} tests.", flush=True)
                continue
            samples = [args.sample] if args.sample else (["QuickStart"] if args.mode == "samples" else ["Validation", "QuickStart", "History"])
            for sample in samples:
                project = f"samples/TOpcUa.{sample}/TOpcUa.{sample}.csproj"
                arguments = [endpoint()] if sample == "Validation" else ["roundtrip", endpoint()]
                identity = None
                if args.mode == "samples":
                    program = command + ["run", "--project", project, "-c", "Release", "-f", framework, "--"]
                else:
                    published = output / "publish" / sample / framework / args.rid
                    # 发布前核对实际工程求值，缺少开关的示例不能以普通apphost冒充原生成功。
                    property_log = output / f"{sample}-{framework}-aot-properties.json"
                    manifest["steps"].append(execute(root, command + ["msbuild", project, "-nologo", "-p:Configuration=Release",
                        "-p:TargetFramework=" + framework, "-p:RuntimeIdentifier=" + args.rid, "-p:UaNativePublish=true",
                        "-getProperty:PublishAot,TargetFramework,RuntimeIdentifier,OutputType"], property_log, 60, environment))
                    properties = json.loads(property_log.read_text(encoding="utf-8-sig"))["Properties"]
                    if (properties.get("PublishAot") != "true" or properties.get("TargetFramework") != framework
                        or properties.get("RuntimeIdentifier") != args.rid or properties.get("OutputType") != "Exe"):
                        raise ValueError("The sample project does not evaluate to the requested native executable contract: " + sample)
                    manifest["steps"].append(execute(root, command + ["publish", project, "-c", "Release", "-f", framework, "-r", args.rid,
                                                                    "-p:UaNativePublish=true", "-o", str(published)],
                                                     output / f"{sample}-{framework}-publish.log", 300, environment))
                    executable = published / f"TOpcUa.{sample}.exe"
                    program = [str(executable)]
                    identity = {"path": str(executable), "sha256": hashlib.sha256(executable.read_bytes()).hexdigest(), "bytes": executable.stat().st_size}
                runs = [("run", arguments)]
                if sample == "History":
                    journal = output / "history" / framework / "history.bin"
                    runs = [("write", ["write", str(journal), endpoint()]), ("read", ["read", str(journal), endpoint()])]
                if sample == "QuickStart" and args.security != "None":
                    modes = ["Sign", "SignAndEncrypt"] if args.security == "all" else [args.security]
                    policies = SAMPLE_POLICIES if args.policy == "all" else [args.policy]
                    sample_mode = "username-roundtrip" if args.identity == "UserName" else "certificate-roundtrip" if args.identity == "Certificate" else "secure-roundtrip"
                    runs = []
                    for policy in policies:
                        directory = output / "pki" / framework / policy
                        manifest["steps"].append(execute(root, program + ["security-pki", str(directory), policy],
                                                         output / f"{sample}-{framework}-{policy}-pki.log", 120, environment))
                        runs.extend((f"{policy}-{mode}-{args.identity}", [sample_mode, endpoint(), mode, str(directory), policy])
                                    for mode in modes)
                for name, arguments in runs:
                    step = execute(root, program + arguments, output / f"{sample}-{framework}-{name}.log", 120 if args.mode == "samples" else 40, environment)
                    if identity is not None:
                        step["executable"] = identity
                    manifest["steps"].append(step)
                    print(f"PASS: {sample} {framework}: {args.mode}/{name}.", flush=True)
        after = source_inputs(root)
        manifest["sourceStability"] = {"unchanged": after == manifest["inputs"], "inputsAfter": after}
        if not manifest["sourceStability"]["unchanged"]:
            raise ValueError("Verification source or build inputs changed during execution.")
        manifest["status"] = "passed"
    except Exception as error:
        manifest["status"] = "failed"
        manifest["error"] = str(error)
        raise
    finally:
        (output / "manifest.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    verify()
