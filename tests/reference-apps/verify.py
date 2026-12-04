"""以未经修改的官方参考应用验证 None/匿名基础子集，分别保留两方向 JIT/AOT 证据。"""

import argparse
from datetime import datetime, timezone
import itertools
import json
import os
from pathlib import Path
import platform
import re
import shutil
import socket
import struct
import subprocess
import sys
import time
from urllib.parse import urlsplit
import uuid
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
# 复用任务级进程执行与来源检查，官方应用不经过辅助 OfficialHost。
ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "eng"))
from run_benchmarks import fingerprint
from run_dotnet import task_root
from verify import endpoint, execute
from verify_interop import interop_inputs, wait_ready

# 启动探测只协商 UA TCP；固定格式和有界配额不作为业务协议通过证据。
TCP_HEADER = struct.Struct("<4sI")
HELLO_FIELDS = struct.Struct("<IIIIIi")
ACK_FIELDS = struct.Struct("<IIIII")
PROTOCOL_VERSION = 0
PROBE_BUFFER_BYTES = 65535
MINIMUM_BUFFER_BYTES = 8192
PROBE_MESSAGE_BYTES = 4194304
PROBE_MAXIMUM_CHUNKS = 1024


def reference_state(reference, expected_commit):
    """官方源码只允许使用干净的冻结提交，开始与结束均检查，不执行 Git 写入。"""
    commit = subprocess.check_output(["git", "-C", str(reference), "rev-parse", "HEAD"], text=True).strip()
    changes = subprocess.check_output(["git", "-C", str(reference), "status", "--porcelain"], text=True)
    if commit != expected_commit or changes.strip():
        raise ValueError("The original reference applications require the clean frozen checkout.")
    return {"commit": commit, "clean": True}


def inputs():
    """增加原始应用验收宿主和脚本，结束时重新枚举以检测输入修改、增加或删除。"""
    paths = {Path(item["path"]) for item in interop_inputs(ROOT)}
    for path in Path(__file__).resolve().parent.rglob("*"):
        if path.suffix in {".py", ".cs", ".csproj"} and not {"bin", "obj", "__pycache__"}.intersection(path.parts):
            paths.add(path)
    return [fingerprint(path) for path in sorted(paths)]


def package_files(directory):
    """冻结完整运行包中的原有文件，运行后逐字节核对，新增证书和日志另归运行数据。"""
    return [fingerprint(path) for path in sorted(directory.rglob("*")) if path.is_file()]


def isolate_config(package, name, runtime, url):
    """只修改配置副本中的存储路径和单个服务地址，不替换官方模型、服务或安全实现。"""
    path = package / f"Quickstarts.Reference{name}.Config.xml"
    before = fingerprint(path)
    document = ET.parse(path)
    changes = []
    path_names = {"StorePath", "AuthoritiesStorePath", "ApplicationCertificatesStorePath", "BaseStorePath"}
    for element in document.iter():
        local = element.tag.rsplit("}", 1)[-1]
        original = element.text or ""
        target = None
        if local in path_names:
            if not original.startswith("%LocalApplicationData%/"):
                raise ValueError(f"Unrecognized official certificate store path: {original}")
            target = runtime / "local-data" / original.removeprefix("%LocalApplicationData%/")
            target.mkdir(parents=True, exist_ok=True)
        elif local == "OutputFilePath":
            target = runtime / "logs" / f"Reference{name}.log.txt"
            target.parent.mkdir(parents=True, exist_ok=True)
        elif local == "DatabaseStorePath":
            target = runtime / "data" / "gds.json"
            target.parent.mkdir(parents=True, exist_ok=True)
        if target is not None:
            if not target.resolve().is_relative_to(runtime.resolve()):
                raise ValueError("A reference application path escaped its owned runtime directory.")
            element.text = str(target)
            changes.append({"element": local, "before": original, "after": element.text})
        if name == "Server" and local in {"BaseAddresses", "AlternateBaseAddresses"}:
            changes.append({"element": local, "before": [item.text for item in element],
                            "after": [url] if local == "BaseAddresses" else []})
            element.clear()
            if local == "BaseAddresses":
                ET.SubElement(element, "{http://opcfoundation.org/UA/2008/02/Types.xsd}String").text = url
    if not any(item["element"] == "OutputFilePath" for item in changes):
        raise ValueError("The reference application trace path was not isolated.")
    document.write(path, encoding="utf-8", xml_declaration=True)
    return {"original": before, "runtime": fingerprint(path), "changes": changes}


def runtime_environment(environment, runtime):
    """所有环境调整只进入自有子进程，避免官方环境参数改变本轮明确的 CLI 合同。"""
    result = {key: value for key, value in environment.items()
              if not key.upper().startswith(("REFCLIENT", "REFSERVER"))}
    for variable, child in [("TEMP", "temp"), ("TMP", "temp"), ("LOCALAPPDATA", "local-data")]:
        directory = runtime / child
        directory.mkdir(parents=True, exist_ok=True)
        result[variable] = str(directory)
    result["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false"
    return result


def receive_exact(connection, length, deadline):
    """启动探测只读取已知长度，TCP 短读继续收集，提前关闭立即失败。"""
    result = bytearray()
    while len(result) < length:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError("The reference application transport startup budget was exhausted.")
        connection.settimeout(remaining)
        block = connection.recv(length - len(result))
        if not block:
            raise ConnectionError("The reference application closed before its transport acknowledgement.")
        result.extend(block)
    return bytes(result)


def wait_transport_ready(process, url, timeout):
    """端口监听后再等待独立 HEL/ACK，官方初始化未完成时不提前消耗业务请求期限。"""
    started = time.monotonic()
    address = ("127.0.0.1", urlsplit(url).port)
    wait_ready(process, address, timeout)
    remaining = timeout - (time.monotonic() - started)
    if remaining <= 0:
        raise TimeoutError("The reference application transport startup budget was exhausted.")
    encoded_url = url.encode("utf-8")
    body = HELLO_FIELDS.pack(PROTOCOL_VERSION, PROBE_BUFFER_BYTES, PROBE_BUFFER_BYTES,
                             PROBE_MESSAGE_BYTES, PROBE_MAXIMUM_CHUNKS, len(encoded_url)) + encoded_url
    with socket.create_connection(address, timeout=remaining) as connection:
        connection.sendall(TCP_HEADER.pack(b"HELF", TCP_HEADER.size + len(body)) + body)
        header = receive_exact(connection, TCP_HEADER.size, started + timeout)
        message_type, length = TCP_HEADER.unpack(header)
        if message_type != b"ACKF" or length != TCP_HEADER.size + ACK_FIELDS.size:
            raise ValueError("The reference application did not acknowledge its startup HEL with a complete ACK.")
        version, receive_buffer, send_buffer, message_limit, chunk_limit = ACK_FIELDS.unpack(receive_exact(connection, ACK_FIELDS.size, started + timeout))
        if (version != PROTOCOL_VERSION or min(receive_buffer, send_buffer) < MINIMUM_BUFFER_BYTES
                or max(receive_buffer, send_buffer) > PROBE_BUFFER_BYTES):
            raise ValueError("The reference application startup ACK contained invalid negotiated limits.")
    return {"mode": "independent-hello-ack", "seconds": round(time.monotonic() - started, 3), "protocolVersion": version,
            "receiveBuffer": receive_buffer, "sendBuffer": send_buffer, "maxMessageSize": message_limit, "maxChunkCount": chunk_limit}


def inspect_official_client(log):
    """进程完成后检查真实浏览输出和退出流程，日志不用于启动、同步或故障注入。"""
    content = log.read_text(encoding="utf-8")
    expected = {"Setpoint": ("Variable", "1:Setpoint"), "Measurement": ("Variable", "1:Measurement"),
                "Add": ("Method", "1:Add"), "Add.InputArguments": ("Variable", "InputArguments"),
                "Add.OutputArguments": ("Variable", "OutputArguments")}
    observed = []
    for node, (node_class, browse_name) in expected.items():
        matches = re.findall(r"NodeId ns=1;s=" + re.escape(node) + r" " + node_class + r" " + re.escape(browse_name) + r"(?=\r?$)",
                             content, flags=re.MULTILINE)
        if len(matches) != 1:
            raise ValueError(f"The original client did not browse the unique expected node: {node}")
        observed.append(matches[0])
    if not all(marker in content for marker in ["Browse the full address space.", "Client disconnected.", "Client stopped."]):
        raise ValueError("The original client did not complete its browse and disconnect path.")
    return {"nodes": observed, "normalDisconnect": True}


def validate_results(results, expected):
    """对运行前固定的身份和字段逐项检查，缺组、重复、错配、强退或客户端失败均拒绝。"""
    planned = {row["name"]: row for row in expected}
    actual = {row["name"]: row for row in results}
    if not planned or len(planned) != len(expected) or len(actual) != len(results) or planned.keys() != actual.keys():
        raise ValueError("The reference application matrix has missing, duplicated or unexpected identities.")
    for name, contract in planned.items():
        row = actual[name]
        if any(row.get(key) != value for key, value in contract.items()):
            raise ValueError(f"The reference application execution fields do not match: {name}")
        if (row.get("status") != "passed" or row.get("clientStep", {}).get("exitCode") != 0
                or row.get("serverExitCode") != 0 or row.get("forcedTermination") is not False
                or row.get("packageUnchanged") is not True or not row.get("behaviorEvidence")
                or row.get("transportReadiness", {}).get("mode") != "independent-hello-ack"):
            raise ValueError(f"The reference application protocol or cleanup did not complete: {name}")
    if len({row["endpoint"] for row in results}) != len(expected):
        raise ValueError("The reference application pairs reused an endpoint.")
    return {"expected": len(expected), "completed": len(results), "names": sorted(planned)}


def run_pair(output, contract, official_source, probe_source, environment, manifest):
    """每组使用完整独立包和新服务器，客户端断言及服务正常收尾共同决定结果。"""
    runtime = output / "runs" / contract["name"]
    runtime.mkdir(parents=True)
    url = endpoint()
    official_name = "Client" if contract["direction"] == "official-client" else "Server"
    official = runtime / "official"
    probe = runtime / "independent"
    shutil.copytree(official_source, official)
    shutil.copytree(probe_source, probe)
    row = {**contract, "endpoint": url, "status": "running"}
    manifest["directions"].append(row)
    row["configuration"] = isolate_config(official, official_name, runtime, url)
    row["packageInputs"] = package_files(official) + package_files(probe)
    env = runtime_environment(environment, runtime)
    native = contract["execution"] == "aot"
    independent = probe / ("IndependentAppProbe.exe" if native else "IndependentAppProbe.dll")
    independent_command = [str(independent)] if native else [shutil.which("dotnet"), str(independent)]
    if native:
        env["OPCUA_APP_EXECUTABLE_SHA256"] = fingerprint(independent)["sha256"]
    else:
        env["OPCUA_APP_CANDIDATE_SHA256"] = fingerprint(probe / "TGateway.OpcUa.dll")["sha256"]
    original = [shutil.which("dotnet"), str(official / f"ConsoleReference{official_name}.dll")]
    if official_name == "Client":
        server_command = independent_command + ["server", url]
        client_command = original + ["--nosecurity", "--browseall", "--verbose", "--console", "--log", "--timeout", "12", url]
    else:
        server_command = original + ["--console", "--log", "--timeout", "20"]
        client_command = independent_command + ["client", url]
    row["serverCommand"] = server_command
    process = None
    try:
        with (runtime / "server.log").open("w", encoding="utf-8") as stream:
            try:
                process = subprocess.Popen(server_command, cwd=official, env=env, stdin=subprocess.PIPE,
                                           stdout=stream, stderr=subprocess.STDOUT)
                row["serverPid"] = process.pid
                row["transportReadiness"] = wait_transport_ready(process, url, 45)
                row["clientStep"] = execute(official, client_command, runtime / "client.log", 60, env)
                if official_name == "Client":
                    row["behaviorEvidence"] = inspect_official_client(runtime / "client.log")
                else:
                    content = (runtime / "client.log").read_text(encoding="utf-8")
                    marker = "PASS: original reference server namespace, browse, exact Int32/UInt64 writes, rejected writes, unknown node and session recreation."
                    if content.count(marker) != 1:
                        raise ValueError("The independent client did not finish the reference server protocol assertions.")
                    row["behaviorEvidence"] = {"method": "IndependentAppProbe.Program.VerifyReferenceServerAsync", "completed": True}
            finally:
                if process is not None:
                    forced = False
                    if process.poll() is None:
                        process.stdin.close()
                        try:
                            process.wait(timeout=35)
                        except subprocess.TimeoutExpired:
                            process.kill()
                            process.wait(timeout=10)
                            forced = True
                    row["serverExitCode"] = process.returncode
                    row["forcedTermination"] = forced
        if row["serverExitCode"] != 0 or row["forcedTermination"]:
            raise RuntimeError("The reference application server did not stop normally.")
        row["packageUnchanged"] = all(fingerprint(Path(item["path"])) == item for item in row["packageInputs"])
        if not row["packageUnchanged"]:
            raise ValueError("An initial reference application runtime file changed during execution.")
        row["status"] = "passed"
        print(f"PASS: {contract['name']}; None/Anonymous; both processes exited normally.", flush=True)
    except Exception as error:
        row["status"] = "failed"
        row["error"] = str(error)
        raise


def main():
    """构建官方原始工程后顺序验证预登记矩阵，仅本机 Windows x64 执行可计入 AOT 证据。"""
    parser = argparse.ArgumentParser(description="Verify the original frozen reference Client/Server applications.")
    parser.add_argument("--direction", choices=["all", "official-client", "independent-client"], default="all")
    parser.add_argument("--framework", nargs="+", choices=["net10.0"], default=["net10.0"])
    parser.add_argument("--client-mode", choices=["jit", "aot", "all"], default="jit", help="Execution mode of the independent side in both directions.")
    args = parser.parse_args()
    if args.client_mode != "jit" and (platform.system() != "Windows" or platform.machine().upper() not in {"AMD64", "X86_64"}):
        parser.error("This entry executes NativeAOT only on a Windows x64 host.")
    reference = ROOT.parent / "opencode" / "UA-.NETStandard"
    frozen = json.loads((ROOT / "docs/baseline/protocol-data.json").read_text(encoding="utf-8"))["referenceCommit"]
    state = reference_state(reference, frozen)
    scratch = task_root()
    stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ") + "-" + uuid.uuid4().hex[:8]
    output = scratch / "verification" / f"reference-apps-{stamp}"
    output.mkdir(parents=True)
    environment = os.environ.copy()
    environment["OPCUA_TASK_ROOT"] = str(scratch)
    frameworks = list(dict.fromkeys(args.framework))
    modes = ["jit", "aot"] if args.client_mode == "all" else [args.client_mode]
    directions = ["official-client", "independent-client"] if args.direction == "all" else [args.direction]
    expected = [{"name": f"{direction}-{framework}-{mode}", "direction": direction, "framework": framework,
                 "execution": mode, "officialFramework": "net10.0", "officialExecution": "jit",
                 "securityPolicy": "None", "security": "None", "identity": "Anonymous"}
                for framework, mode, direction in itertools.product(frameworks, modes, directions)]
    manifest = {"status": "running", "reference": state, "expectedDirections": expected, "directions": [], "steps": []}
    command = [sys.executable, str(ROOT / "eng/run_dotnet.py")]
    project = "tests/reference-apps/IndependentAppProbe/IndependentAppProbe.csproj"
    print(f"Reference application evidence: {output}", flush=True)
    try:
        manifest["inputs"] = inputs()
        for item in manifest["inputs"]:
            target = output / "inputs" / Path(item["path"]).relative_to(ROOT)
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(item["path"], target)
            if fingerprint(target)["sha256"] != item["sha256"]:
                raise ValueError("A reference application input changed while copying its snapshot.")
        for name in ["Client", "Server"]:
            path = reference / f"samples/Reference/ConsoleReference{name}/ConsoleReference{name}.csproj"
            options = ["-p:AppTargetFrameWorks=net10.0", "-p:LibxTargetFrameworks=net10.0", "-p:HttpsTargetFrameworks=net10.0", "-p:PublishAot=false",
                       f"-p:DirectoryBuildPropsPath={ROOT / 'tests/interop-reference/ReferenceHost.props'}",
                       f"-p:DirectoryBuildTargetsPath={ROOT / 'tests/interop-reference/ReferenceHost.targets'}"]
            manifest["steps"].append(execute(ROOT, command + ["build", str(path), "-c", "Release", "-f", "net10.0", *options],
                                             output / f"official-{name.lower()}-build.log", 420, environment))
        if "jit" in modes:
            manifest["steps"].append(execute(ROOT, command + ["build", project, "-c", "Release"], output / "probe-build.log", 180, environment))
        for framework, mode in itertools.product(frameworks, modes):
            if mode == "aot":
                package = output / "publish" / framework / "win-x64"
                manifest["steps"].append(execute(ROOT, command + ["publish", project, "-c", "Release", "-f", framework, "-r", "win-x64",
                                                                 "-p:UaNativePublish=true", "-o", str(package)],
                                                 output / f"probe-{framework}-publish.log", 300, environment))
                managed = scratch / "artifacts/bin/IndependentAppProbe/Release" / framework / "win-x64"
                manifest.setdefault("nativePublishInputs", {})[framework] = {
                    "candidateAssembly": fingerprint(managed / "TGateway.OpcUa.dll"),
                    "executable": fingerprint(package / "IndependentAppProbe.exe")}
            else:
                package = scratch / "artifacts/bin/IndependentAppProbe/Release" / framework
                manifest.setdefault("candidateAssemblies", {})[framework] = fingerprint(package / "TGateway.OpcUa.dll")
            for contract in expected:
                if contract["framework"] == framework and contract["execution"] == mode:
                    name = "Client" if contract["direction"] == "official-client" else "Server"
                    official = scratch / f"reference/bin/ConsoleReference{name}/Release/net10.0"
                    run_pair(output, contract, official, package, environment, manifest)
        manifest["matrixValidation"] = validate_results(manifest["directions"], expected)
        manifest["sourceStability"] = {"unchanged": inputs() == manifest["inputs"], "reference": reference_state(reference, frozen)}
        if not manifest["sourceStability"]["unchanged"]:
            raise ValueError("A reference application validation input changed during the batch.")
        manifest["status"] = "passed"
    except Exception as error:
        manifest["status"] = "failed"
        manifest["error"] = str(error)
        raise
    finally:
        (output / "manifest.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
