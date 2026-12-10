"""以独立进程验证冻结官方库的双向互操作，所有构建、证书和服务资源均属于当前任务。"""

import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import platform
import shutil
import socket
import subprocess
import sys
import time
import uuid

sys.dont_write_bytecode = True
from run_dotnet import task_root
from verify import endpoint, execute, fingerprint


# NET10实测官方冷构建约七分钟，构建预算与每组协议请求期限分别管理。
REFERENCE_BUILD_TIMEOUT_SECONDS = 900


def wait_ready(process, address, timeout):
    """仅探测当前自有监听端口，启动失败或期限耗尽时保留日志并停止本次互操作。"""
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError("The verification server exited before accepting connections.")
        try:
            with socket.create_connection(address, timeout=0.2):
                return
        except OSError:
            time.sleep(0.05)
    raise TimeoutError("The verification server did not start within its startup budget.")


def interop_inputs(root):
    """枚举协议、生成器、两侧宿主及执行脚本，结束时同时检测输入修改、增删。"""
    paths = {root / "docs" / "baseline" / "protocol-data.json", *root.glob("*.props"), *root.glob("*.targets"),
             root / "eng" / "verify_interop.py", root / "eng" / "verify.py", root / "eng" / "run_dotnet.py",
             root / "benchmarks" / "reference" / "Reference.props", root / "benchmarks" / "reference" / "Reference.targets"}
    for directory in ["src", "schema", "tests/interop-reference", "tests/interop-independent", "samples/TOpcUa.QuickStart"]:
        for path in (root / directory).rglob("*"):
            if path.suffix in {".cs", ".csproj", ".props", ".targets", ".xml", ".bsd", ".py", ".config", ".json"} and not {"obj", "bin", "__pycache__"}.intersection(path.parts):
                paths.add(path)
    return [fingerprint(path) for path in sorted(paths)]


def identity_negative_cases(name, identity):
    """按实际路径固定必须完成的拒绝身份，高层 Session 保留合法身份流程，不据其它方向扩大覆盖。"""
    if identity == "Certificate" and not name.startswith("official-session-client"):
        return ["untrusted-user"] if name.startswith("independent-client") else ["wrong-algorithm", "wrong-signature", "replayed-signature"]
    if identity != "UserName" or name.startswith("official-session-client"):
        return []
    return ["wrong-password", "wrong-username"] if name.startswith("independent-client") else ["wrong-password", "wrong-algorithm", "replayed-secret"]


def expected_directions(direction, client_mode, security, policy, session_client, identity="Anonymous", session_recovery=False,
                        subscription_transfer=False, session_subscriptions=False, event_services=False, history_services=False,
                        node_management_services=False, query_services=False):
    """运行前固定方向、框架、执行模式和策略身份，结束时拒绝漏组或用其它组合替代。"""
    expected = []

    def add(name, client_framework, server_framework="net10.0", client_execution="jit", server_execution="jit",
            message_mode="None", policy_name="None", shutdown="stdin-and-stop"):
        """预期只描述公开合同；匿名Sign分别验证原始服务拒绝和高层Session重建，不冒充原会话恢复。"""
        anonymous_sign = session_recovery and identity == "Anonymous" and message_mode == "Sign"
        expected.append({"name": name, "clientFramework": client_framework, "serverFramework": server_framework,
                         "clientMode": client_execution, "serverMode": server_execution, "security": message_mode,
                         "securityPolicy": policy_name, "shutdownMode": shutdown, "identity": identity,
                         "identityNegativeCases": identity_negative_cases(name, identity),
                         "sharedChannelSessions": not name.startswith("official-session-client"),
                         "subscriptionServices": not name.startswith("official-session-client"),
                         "sessionRecovery": session_recovery and not anonymous_sign and name.startswith(("independent-client", "official-session-client")),
                         "anonymousSignRecoveryRejected": anonymous_sign and not name.startswith("official-session-client"),
                         "sessionRecreation": anonymous_sign and name.startswith("official-session-client"),
                         "subscriptionTransfer": subscription_transfer and not name.startswith("official-session-client"),
                         "subscriptionTransferIdentityRejection": subscription_transfer and identity != "Anonymous"
                                                                  and not name.startswith("official-session-client"),
                         "highLevelSubscription": session_subscriptions and name.startswith("official-session-client"),
                         "classicSubscription": session_subscriptions and name.startswith("official-session-client"),
                         "highLevelSubscriptionLifecycle": session_subscriptions and session_recovery and name.startswith("official-session-client"),
                         "classicSubscriptionLifecycle": session_subscriptions and session_recovery and name.startswith("official-session-client"),
                         "eventServices": event_services and not name.startswith("official-session-client"),
                         "historyServices": history_services and not name.startswith("official-session-client"),
                         "historyCalculations": history_services and not name.startswith("official-session-client"),
                         "historyEventServices": history_services and not name.startswith("official-session-client"),
                         "historyAggregateFunctions": 37 if history_services and not name.startswith("official-session-client") else 0,
                         "nodeManagementServices": node_management_services and not name.startswith("official-session-client"),
                         "queryServicesUnsupported": query_services and not name.startswith("official-session-client")})

    executions = ["jit", "aot"] if client_mode == "all" else [client_mode]
    if security == "None":
        if direction in {"all", "official-client"}:
            add("official-client-to-independent-server", "net10.0", shutdown="process-termination")
        if direction in {"all", "independent-client"}:
            for framework in ["net10.0"]:
                for execution in executions:
                    suffix = "-aot" if execution == "aot" else ""
                    add(f"independent-client-{framework}{suffix}-to-official-server", framework, client_execution=execution)
        return expected
    policies = ["Basic256Sha256", "Aes128_Sha256_RsaOaep", "Aes256_Sha256_RsaPss"] if policy == "all" else [policy]
    modes = ["Sign", "SignAndEncrypt"] if security == "all" else [security]
    for framework in ["net10.0"]:
        for execution in executions:
            for policy_name in policies:
                for mode in modes:
                    if direction in {"all", "official-client"}:
                        add(f"official-client-to-independent-server-{framework}-{execution}-{policy_name}-{mode}", "net10.0",
                            framework, server_execution=execution, message_mode=mode, policy_name=policy_name)
                    if session_client and direction in {"all", "official-client", "official-session-client"}:
                        add(f"official-session-client-to-independent-server-{framework}-{execution}-{policy_name}-{mode}", "net10.0",
                            framework, server_execution=execution, message_mode=mode, policy_name=policy_name)
                    if direction in {"all", "independent-client"}:
                        add(f"independent-client-{framework}-{execution}-{policy_name}-{mode}-to-official-server", framework,
                            client_execution=execution, message_mode=mode, policy_name=policy_name)
    return expected


def validate_directions(directions, expected):
    """精确核对组合身份、实际执行字段和客户端/服务端退出，零退出码不能掩盖缺失、重复或错配。"""
    planned = {item["name"]: item for item in expected}
    actual = {item["name"]: item for item in directions}
    if not planned or len(planned) != len(expected) or len(actual) != len(directions) or actual.keys() != planned.keys():
        raise ValueError("The interoperation direction identities are missing, duplicated or unexpected.")
    for name, contract in planned.items():
        result = actual[name]
        if any(result.get(key) != value for key, value in contract.items()):
            raise ValueError(f"An interoperation direction does not match its execution contract: {name}")
        if result.get("status") != "passed" or result.get("clientStep", {}).get("exitCode") != 0:
            raise ValueError(f"An interoperation client failed or did not complete: {name}")
        if contract["identity"] in {"UserName", "Certificate"} and (result.get("identityEvidence", {}).get("clientConfirmed") is not True
                                                    or result.get("identityEvidence", {}).get("serverConfirmed") is not True):
            raise ValueError(f"Explicit identity interoperation did not verify credentials at both peers: {name}")
        if contract["shutdownMode"] == "stdin-and-stop" and (result.get("serverCleanupExitCode") != 0 or result.get("forcedTermination") is not False):
            raise ValueError(f"An interoperation server did not stop normally: {name}")
    return {"expected": len(expected), "completed": len(directions), "names": sorted(planned)}


def run_direction(root, output, environment, command, manifest, name, server, server_arguments, client, client_arguments,
                  url, client_framework, graceful, client_mode="jit", server_mode="jit", security="None", server_framework="net10.0", policy="None"):
    """每个组合使用全新端点与模型状态，独立保存结果并只停止当前创建的服务进程。"""
    pair = {"name": name, "status": "running", "endpoint": url, "clientFramework": client_framework,
            "serverFramework": server_framework, "serverAssembly": fingerprint(server), "clientMode": client_mode, "serverMode": server_mode,
            "security": security, "securityPolicy": policy, "identity": manifest["identity"],
            "identityNegativeCases": [], "sharedChannelSessions": False, "subscriptionServices": False, "sessionRecovery": False,
            "anonymousSignRecoveryRejected": False, "sessionRecreation": False,
            "subscriptionTransfer": False, "subscriptionTransferIdentityRejection": False,
            "highLevelSubscription": False, "classicSubscription": False,
            "highLevelSubscriptionLifecycle": False, "classicSubscriptionLifecycle": False, "eventServices": False,
            "historyServices": False, "historyCalculations": False, "historyEventServices": False, "historyAggregateFunctions": 0,
            "nodeManagementServices": False,
            "queryServicesUnsupported": False,
            "shutdownMode": "stdin-and-stop" if graceful else "process-termination"}
    identity_key = "clientExecutable" if client_mode == "aot" else "clientAssembly"
    pair[identity_key] = fingerprint(client)
    manifest["directions"].append(pair)
    process = None
    try:
        port = int(url.split(":")[2].split("/")[0])
        with (output / f"{name}-server.log").open("w", encoding="utf-8") as stream:
            try:
                server_command = [str(server), *server_arguments] if server_mode == "aot" else [shutil.which("dotnet"), str(server), *server_arguments]
                pair["serverCommand"] = server_command
                process = subprocess.Popen(server_command, cwd=root, env=environment, stdout=stream, stderr=subprocess.STDOUT,
                                           stdin=subprocess.PIPE if graceful else subprocess.DEVNULL)
                pair["serverPid"] = process.pid
                wait_ready(process, ("127.0.0.1", port), 30)
                client_command = [str(client), *client_arguments] if client_mode == "aot" else command + ["exec", str(client), *client_arguments]
                pair["clientStep"] = execute(root, client_command,
                                             output / f"{name}-client.log", 40, environment)
                manifest["steps"].append(pair["clientStep"])
            finally:
                if process is not None:
                    forced = False
                    if process.poll() is None:
                        if graceful:
                            process.stdin.close()
                        else:
                            process.terminate()
                            forced = True
                        try:
                            process.wait(timeout=15)
                        except subprocess.TimeoutExpired:
                            process.kill()
                            process.wait(timeout=10)
                            forced = True
                    pair["serverCleanupExitCode"] = process.returncode
                    pair["forcedTermination"] = forced
        if graceful and (pair["serverCleanupExitCode"] != 0 or pair["forcedTermination"]):
            raise RuntimeError("The official server did not stop normally after the client completed.")
        if fingerprint(client) != pair[identity_key] or fingerprint(server) != pair["serverAssembly"]:
            raise RuntimeError("An interoperation binary changed during its execution.")
        if not name.startswith("official-session-client"):
            client_log = (output / f"{name}-client.log").read_text(encoding="utf-8-sig", errors="strict")
            role = "independent" if name.startswith("independent-client") else "official"
            marker = f"SharedChannelSessionVerification: {role} client; independent close preserved Double 44.5."
            if marker not in client_log:
                raise RuntimeError("The interoperation client did not complete shared-channel session verification.")
            pair["sharedChannelSessions"] = True
            subscription_marker = (f"SubscriptionServiceVerification: {role} client; monitoring, triggering, publish, republish, "
                                   "acknowledgement and deletion passed.")
            if subscription_marker not in client_log:
                raise RuntimeError("The interoperation client did not complete subscription service verification.")
            pair["subscriptionServices"] = True
            if manifest["nodeManagementServicesRequested"]:
                node_management_marker = (f"NodeManagementVerification: {role} client; partial creation, exact attributes, writes, "
                                          "directed references, registration and deletion passed.")
                if client_log.count(node_management_marker) != 1:
                    raise RuntimeError("The interoperation client did not uniquely complete node management verification.")
                pair["nodeManagementServices"] = True
            if manifest["queryServicesRequested"]:
                query_marker = (f"QueryServiceVerification: {role} client; QueryFirst, QueryNext and cursor release returned "
                                "BadServiceUnsupported; same-session reads preserved Double 44.5.")
                if client_log.count(query_marker) != 1:
                    raise RuntimeError("The interoperation client did not uniquely complete exact query rejection verification.")
                pair["queryServicesUnsupported"] = True
            if manifest["historyServicesRequested"]:
                # 每个历史子范围必须有独立完成标记，服务级成功或普通数据历史不得替代计算与事件。
                history_markers = {
                    "historyServices": (f"HistoryServiceVerification: {role} client; update errors, raw and reverse paging, cursor release, "
                                        "prior modified value and deletion passed."),
                    "historyCalculations": (f"HistoryCalculationVerification: {role} client; ordered duplicate at-time interpolation "
                                            "and two-window average calculations passed."),
                    "historyEventServices": (f"HistoryEventVerification: {role} client; exact fields, filtering, pagination, partial replacement, "
                                             "cursor release and deletion passed."),
                    "historyAggregateFunctions": (f"HistoryAggregateVerification: {role} client; all 37 functions retained exact values, types, "
                                                  "qualities, timestamps and mixed invalid-function isolation.")}
                for field, marker in history_markers.items():
                    if marker not in client_log:
                        raise RuntimeError(f"The interoperation client did not complete the requested history verification: {field}.")
                    pair[field] = 37 if field == "historyAggregateFunctions" else True
            if manifest["eventServicesRequested"]:
                event_marker = (f"EventServiceVerification: {role} client; selection, filtering, filter modification, event identities, "
                                "replay and acknowledgement passed.")
                if event_marker not in client_log:
                    raise RuntimeError("The interoperation client did not complete event service verification.")
                pair["eventServices"] = True
            if manifest["subscriptionTransferRequested"]:
                transfer_marker = (f"SubscriptionTransferVerification: {role} client; live and retained transfer, ownership, replay, "
                                   "initial values and future changes passed.")
                if transfer_marker not in client_log:
                    raise RuntimeError("The interoperation client did not complete subscription transfer verification.")
                pair["subscriptionTransfer"] = True
                if manifest["identity"] != "Anonymous":
                    rejection_marker = (f"SubscriptionTransferIdentityVerification: {role} client; distinct valid identity refused "
                                        "and original subscription preserved.")
                    if rejection_marker not in client_log:
                        raise RuntimeError("The interoperation client did not complete subscription transfer identity rejection verification.")
                    pair["subscriptionTransferIdentityRejection"] = True
        if manifest["highLevelSubscriptionRequested"] and name.startswith("official-session-client"):
            client_log = (output / f"{name}-client.log").read_text(encoding="utf-8-sig", errors="strict")
            high_level_marker = ("HighLevelSubscriptionVerification: official high-level Session; automatic publish, pooled dispatch, "
                                 "acknowledgement, keepalive and deletion passed.")
            if high_level_marker not in client_log:
                raise RuntimeError("The official high-level client did not complete automatic subscription consumption verification.")
            pair["highLevelSubscription"] = True
            classic_marker = ("ClassicSubscriptionVerification: official high-level Session; automatic publish, dispatch, "
                              "acknowledgement, keepalive and deletion passed.")
            if classic_marker not in client_log:
                raise RuntimeError("The official Classic client did not complete automatic subscription consumption verification.")
            pair["classicSubscription"] = True
            if manifest["sessionRecoveryRequested"]:
                lifecycle_markers = {
                    "highLevelSubscriptionLifecycle": ("HighLevelSubscriptionLifecycleVerification: official V2 subscription; live and disconnected "
                        "reconnection restored session and monitored ownership with automatic publication."),
                    "classicSubscriptionLifecycle": ("ClassicSubscriptionLifecycleVerification: official high-level Session; live and disconnected "
                        "reconnection restored session and monitored ownership with automatic publication.")}
                for field, marker in lifecycle_markers.items():
                    if marker not in client_log:
                        raise RuntimeError("An official automatic subscription lifecycle was not verified: " + field)
                    pair[field] = True
        if manifest["sessionRecoveryRequested"] and manifest["identity"] == "Anonymous" and security == "Sign":
            client_log = (output / f"{name}-client.log").read_text(encoding="utf-8-sig", errors="strict")
            recreation = name.startswith("official-session-client")
            role = "independent" if name.startswith("independent-client") else "official"
            marker = ("SessionRecreationVerification: official high-level Session; anonymous Sign live and disconnected "
                      "recreation with fresh identities passed." if recreation else
                      f"AnonymousSignRecoveryVerification: {role} client; exact refusal and preserved original session passed.")
            if marker not in client_log:
                raise RuntimeError("The interoperation client did not complete the anonymous Sign recovery boundary verification.")
            pair["sessionRecreation" if recreation else "anonymousSignRecoveryRejected"] = True
        elif manifest["sessionRecoveryRequested"] and name.startswith(("independent-client", "official-session-client")):
            client_log = (output / f"{name}-client.log").read_text(encoding="utf-8-sig", errors="strict")
            recovery_marker = ("SessionRecoveryVerification: independent client; live recovery, disconnected recovery, "
                               "stale challenge rejection, acknowledgement and preserved subscription passed."
                               if name.startswith("independent-client") else
                               "SessionRecoveryVerification: official high-level Session; live recovery, disconnected recovery, "
                               "acknowledgement and preserved subscription passed.")
            if recovery_marker not in client_log:
                raise RuntimeError("The interoperation client did not complete the requested session recovery verification.")
            pair["sessionRecovery"] = True
        if manifest["identity"] in {"UserName", "Certificate"}:
            client_log = (output / f"{name}-client.log").read_text(encoding="utf-8-sig", errors="strict")
            server_log = (output / f"{name}-server.log").read_text(encoding="utf-8-sig", errors="strict")
            client_marker = ("IdentityVerification: UserName; independent client activated explicit credentials."
                             if name.startswith("independent-client") else
                             "IdentityVerification: UserName; official high-level Session activated exact identity."
                             if name.startswith("official-session-client") else
                             "IdentityVerification: UserName; official token encryption completed.")
            server_marker = ("IdentityVerification: UserName; official server validated exact credentials."
                             if name.startswith("independent-client") else
                             "IdentityVerification: UserName; independent server validated exact credentials.")
            if manifest["identity"] == "Certificate":
                client_marker = ("IdentityVerification: Certificate; independent client activated exact user certificate."
                                 if name.startswith("independent-client") else
                                 "IdentityVerification: Certificate; official high-level Session activated exact identity."
                                 if name.startswith("official-session-client") else
                                 "IdentityVerification: Certificate; official token signature completed.")
                server_marker = ("IdentityVerification: Certificate; official server validated exact user certificate."
                                 if name.startswith("independent-client") else
                                 "IdentityVerification: Certificate; independent server validated exact user certificate.")
            pair["identityEvidence"] = {"clientConfirmed": client_marker in client_log, "serverConfirmed": server_marker in server_log,
                                        "clientMarker": client_marker, "serverMarker": server_marker}
            if not pair["identityEvidence"]["clientConfirmed"] or not pair["identityEvidence"]["serverConfirmed"]:
                raise RuntimeError("Explicit identity interoperation did not reach the identity checks at both peers.")
            for case in identity_negative_cases(name, manifest["identity"]):
                if f"IdentityNegativeVerification: {manifest['identity']}/{case}; passed." not in client_log:
                    raise RuntimeError(f"Explicit identity interoperation did not complete a required negative case: {case}.")
                pair["identityNegativeCases"].append(case)
        pair["status"] = "passed"
        print(f"PASS: {name}; client={client_framework}/{client_mode}; {policy}/{security}/{manifest['identity']}.", flush=True)
    except Exception as error:
        pair["status"] = "failed"
        pair["error"] = str(error)
        raise


def run_secure_directions(root, output, environment, command, manifest, official, artifacts, args):
    """显式 RSA 策略及双模式与 JIT/AOT 双方向逐一配对，每组均创建全新服务进程。"""
    directory = output / "security-pki"
    manifest["steps"].append(execute(root, command + ["exec", str(official), "security-pki", str(directory)],
                                     output / "security-pki.log", 30, environment))
    manifest["applicationCertificates"] = [fingerprint(directory / name) for name in ["client.der", "server.der"]]
    project = "tests/interop-independent/IndependentHost/IndependentHost.csproj"
    if args.client_mode in {"jit", "all"}:
        manifest["steps"].append(execute(root, command + ["build", project, "-c", "Release"],
                                         output / "independent-security-build.log", 120, environment))
    security_modes = ["Sign", "SignAndEncrypt"] if args.security == "all" else [args.security]
    policies = ["Basic256Sha256", "Aes128_Sha256_RsaOaep", "Aes256_Sha256_RsaPss"] if args.policy == "all" else [args.policy]
    for framework in ["net10.0"]:
        for execution_mode in (["jit", "aot"] if args.client_mode == "all" else [args.client_mode]):
            runtime_environment = environment.copy()
            if execution_mode == "jit":
                independent = artifacts / "IndependentHost" / "Release" / framework / "IndependentHost.dll"
                candidate = fingerprint(independent.parent / "TOpcUa.dll")
                manifest.setdefault("candidateAssemblies", {})[framework] = candidate
                runtime_environment["OPCUA_INTEROP_CANDIDATE_SHA256"] = candidate["sha256"]
            else:
                published = output / "publish" / framework / args.rid
                manifest["steps"].append(execute(root, command + ["publish", project, "-c", "Release", "-f", framework,
                                                                "-r", args.rid, "-p:UaNativePublish=true", "-o", str(published)],
                                                 output / f"independent-security-{framework}-publish.log", 300, environment))
                independent = published / "IndependentHost.exe"
                manifest.setdefault("nativePublishInputs", {})[framework] = {"executable": fingerprint(independent),
                    "candidateAssembly": fingerprint(artifacts / "IndependentHost" / "Release" / framework / args.rid / "TOpcUa.dll")}
                runtime_environment["OPCUA_INTEROP_EXECUTABLE_SHA256"] = fingerprint(independent)["sha256"]
            for policy, security in [(policy, security) for policy in policies for security in security_modes]:
                if args.direction in {"all", "official-client"}:
                    url = endpoint()
                    name = f"official-client-to-independent-server-{framework}-{execution_mode}-{policy}-{security}"
                    run_direction(root, output, runtime_environment, command, manifest, name, independent,
                                  ["secure-server", url, security, str(directory), policy], official,
                                  ["secure-client", url, security, str(directory), policy], url, "net10.0", True,
                                  server_mode=execution_mode, security=security, server_framework=framework, policy=policy)
                if args.session_client and args.direction in {"all", "official-client", "official-session-client"}:
                    url = endpoint()
                    name = f"official-session-client-to-independent-server-{framework}-{execution_mode}-{policy}-{security}"
                    run_direction(root, output, runtime_environment, command, manifest, name, independent,
                                  ["secure-server", url, security, str(directory), policy], official,
                                  ["session-client", url, security, str(directory), policy], url, "net10.0", True,
                                  server_mode=execution_mode, security=security, server_framework=framework, policy=policy)
                if args.direction in {"all", "independent-client"}:
                    url = endpoint()
                    name = f"independent-client-{framework}-{execution_mode}-{policy}-{security}-to-official-server"
                    run_direction(root, output, runtime_environment, command, manifest, name, official,
                                  ["secure-server", url, security, str(directory), policy], independent,
                                  ["secure-client", url, security, str(directory), policy], url, framework, True,
                                  client_mode=execution_mode, security=security, policy=policy)


def verify_interop():
    """NET10顺序验证两个方向及显式执行模式，不把基础组合推定为完整服务通过。"""
    parser = argparse.ArgumentParser(description="Verify frozen official OPC UA interoperation in isolated processes.")
    parser.add_argument("--direction", choices=["all", "official-client", "official-session-client", "independent-client"], default="all")
    parser.add_argument("--client-mode", choices=["jit", "aot", "all"], default="jit",
                        help="Execution mode of the independent client; the official host remains JIT.")
    parser.add_argument("--rid", default="win-x64")
    parser.add_argument("--security", choices=["None", "Sign", "SignAndEncrypt", "all"], default="None",
                        help="Explicit RSA message modes use isolated certificates and peer trust.")
    parser.add_argument("--policy", choices=["Basic256Sha256", "Aes128_Sha256_RsaOaep", "Aes256_Sha256_RsaPss", "all"],
                        default="Basic256Sha256", help="Select a secure policy or all implemented RSA/SHA256 policies.")
    parser.add_argument("--session-client", action="store_true", help="Also verify the official high-level Session against every independent secure server.")
    parser.add_argument("--session-recovery", action="store_true", help="Verify live and disconnected recovery with preserved subscriptions; enables the official high-level Session direction when applicable.")
    parser.add_argument("--subscription-transfer", action="store_true", help="Verify live and retained subscription transfer, ownership, replay and future data in both raw service directions.")
    parser.add_argument("--session-subscriptions", action="store_true", help="Verify both official V2 and Classic automatic publish pumps; combine with session recovery to verify their monitored lifecycle.")
    parser.add_argument("--event-services", action="store_true", help="Verify selected event fields, filtering, filter modification, event identities, replay and acknowledgement in both raw service directions.")
    parser.add_argument("--history-services", action="store_true", help="Verify history updates, raw and modified pages, at-time interpolation, historical events and all 37 aggregate functions in both raw service directions.")
    parser.add_argument("--node-management-services", action="store_true", help="Verify partial node creation, exact attributes, writes, directed references, registration and deletion in both raw service directions.")
    parser.add_argument("--query-services", action="store_true", help="Verify exact BadServiceUnsupported for QueryFirst, QueryNext and cursor release plus continued same-session reads; does not declare a query engine.")
    parser.add_argument("--identity", choices=["Anonymous", "UserName", "Certificate"], default="Anonymous",
                        help="Choose the explicitly verified identity; username credentials use the fixed independent test fixture.")
    args = parser.parse_args()
    if args.direction == "official-session-client":
        args.session_client = True
    if args.history_services and args.security == "None":
        parser.error("History verification requires an explicitly trusted secure channel and its isolated historical model.")
    if args.session_subscriptions:
        if args.security == "None" or args.direction == "independent-client":
            parser.error("High-level subscription verification requires a secure official-client direction.")
        args.session_client = True
    if args.subscription_transfer and args.security == "None":
        parser.error("Subscription transfer verification requires an explicitly trusted secure channel.")
    if args.session_recovery:
        if args.security == "None":
            parser.error("Session recovery verification requires an explicitly trusted secure channel.")
        if args.direction != "independent-client":
            args.session_client = True
    if args.security == "None" and args.policy != "Basic256Sha256":
        parser.error("An explicit RSA policy requires secure message modes.")
    if args.identity != "Anonymous" and args.security == "None":
        parser.error("Username verification requires an explicitly trusted secure channel.")
    if args.session_client and (args.security == "None" or args.direction == "independent-client"):
        parser.error("High-level Session verification requires a secure official-client direction.")
    if args.direction == "official-client" and args.client_mode != "jit" and args.security == "None":
        parser.error("Native client execution applies to the independent-client direction.")
    if args.client_mode != "jit" and (platform.system() != "Windows" or platform.machine().upper() not in {"AMD64", "X86_64"} or args.rid != "win-x64"):
        parser.error("Native interoperation currently executes win-x64 on a Windows x64 host.")
    root = Path(__file__).resolve().parents[1]
    reference = root.parent / "opencode" / "UA-.NETStandard"
    frozen = json.loads((root / "docs" / "baseline" / "protocol-data.json").read_text(encoding="utf-8"))["referenceCommit"]
    commit = subprocess.check_output(["git", "-C", str(reference), "rev-parse", "HEAD"], text=True).strip()
    changes = subprocess.check_output(["git", "-C", str(reference), "status", "--porcelain"], text=True)
    if commit != frozen or changes.strip():
        raise ValueError("The official checkout must be the clean frozen reference.")
    scratch = task_root()
    environment = os.environ.copy()
    environment["OPCUA_TASK_ROOT"] = str(scratch)
    environment["OPCUA_ARTIFACTS"] = str(scratch / "artifacts")
    environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false"
    environment["OPCUA_INTEROP_IDENTITY"] = args.identity
    environment["OPCUA_INTEROP_SESSION_RECOVERY"] = "true" if args.session_recovery else "false"
    environment["OPCUA_INTEROP_SUBSCRIPTION_TRANSFER"] = "true" if args.subscription_transfer else "false"
    environment["OPCUA_INTEROP_SESSION_SUBSCRIPTIONS"] = "true" if args.session_subscriptions else "false"
    environment["OPCUA_INTEROP_EVENT_SERVICES"] = "true" if args.event_services else "false"
    environment["OPCUA_INTEROP_HISTORY_SERVICES"] = "true" if args.history_services else "false"
    environment["OPCUA_INTEROP_NODE_MANAGEMENT_SERVICES"] = "true" if args.node_management_services else "false"
    environment["OPCUA_INTEROP_QUERY_SERVICES"] = "true" if args.query_services else "false"
    for variable in ["TEMP", "TMP"]:
        location = scratch / "temp"
        location.mkdir(parents=True, exist_ok=True)
        environment[variable] = str(location)
    stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ") + "-" + uuid.uuid4().hex[:8]
    output = scratch / "verification" / f"interop-{stamp}"
    output.mkdir(parents=True)
    manifest = {"status": "running", "referenceCommit": commit, "direction": args.direction, "independentClientMode": args.client_mode,
                "security": args.security, "securityPolicy": args.policy, "identity": args.identity, "highLevelSession": args.session_client,
                "sessionRecoveryRequested": args.session_recovery,
                "subscriptionTransferRequested": args.subscription_transfer,
                "highLevelSubscriptionRequested": args.session_subscriptions, "eventServicesRequested": args.event_services,
                "historyServicesRequested": args.history_services,
                "nodeManagementServicesRequested": args.node_management_services,
                "queryServicesRequested": args.query_services,
                "steps": [], "directions": [],
                "expectedDirections": expected_directions(args.direction, args.client_mode, args.security, args.policy,
                                                          args.session_client, args.identity, args.session_recovery, args.subscription_transfer,
                                                          args.session_subscriptions, args.event_services, args.history_services,
                                                          args.node_management_services, args.query_services)}
    command = [sys.executable, str(root / "eng" / "run_dotnet.py")]
    print(f"Interop evidence: {output}", flush=True)
    try:
        manifest["inputs"] = interop_inputs(root)
        for item in manifest["inputs"]:
            path = Path(item["path"])
            target = output / "inputs" / path.relative_to(root)
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(path, target)
            if fingerprint(target)["sha256"] != item["sha256"]:
                raise ValueError("An interoperation input changed while its snapshot was copied.")
        manifest["steps"].append(execute(root, command + ["build", "tests/interop-reference/OfficialHost/OfficialHost.csproj", "-c", "Release",
                                                        "-p:DirectoryBuildPropsPath=" + str(root / "tests" / "interop-reference" / "ReferenceHost.props"),
                                                        "-p:DirectoryBuildTargetsPath=" + str(root / "tests" / "interop-reference" / "ReferenceHost.targets")],
                                         output / "official-build.log", REFERENCE_BUILD_TIMEOUT_SECONDS, environment))
        artifacts = scratch / "artifacts" / "bin"
        official = artifacts / "OfficialHost" / "Release" / "net10.0" / "OfficialHost.dll"
        manifest["referenceAssemblies"] = [fingerprint(scratch / "reference" / "bin" / name / "Release" / "net10.0" / (name + ".dll"))
                                           for name in ["Opc.Ua.Types", "Opc.Ua.Core", "Opc.Ua.Core.Schema", "Opc.Ua.Configuration", "Opc.Ua.Server", "Opc.Ua.Client"]]
        if args.security != "None":
            run_secure_directions(root, output, environment, command, manifest, official, artifacts, args)
        if args.security == "None" and args.direction in {"all", "official-client"}:
            manifest["steps"].append(execute(root, command + ["build", "samples/TOpcUa.QuickStart/TOpcUa.QuickStart.csproj", "-c", "Release", "-f", "net10.0"],
                                             output / "independent-server-build.log", 120, environment))
            server = artifacts / "TOpcUa.QuickStart" / "Release" / "net10.0" / "TOpcUa.QuickStart.dll"
            url = endpoint()
            run_direction(root, output, environment, command, manifest, "official-client-to-independent-server", server,
                          ["server", url], official, [url], url, "net10.0", False)
        if args.security == "None" and args.direction in {"all", "independent-client"}:
            project = "tests/interop-independent/IndependentHost/IndependentHost.csproj"
            if args.client_mode in {"jit", "all"}:
                manifest["steps"].append(execute(root, command + ["build", project, "-c", "Release"],
                                                 output / "independent-client-build.log", 120, environment))
            for framework in ["net10.0"]:
                modes = ["jit", "aot"] if args.client_mode == "all" else [args.client_mode]
                for mode in modes:
                    runtime_environment = environment.copy()
                    if mode == "jit":
                        client = artifacts / "IndependentHost" / "Release" / framework / "IndependentHost.dll"
                        candidate = fingerprint(client.parent / "TOpcUa.dll")
                        manifest.setdefault("candidateAssemblies", {})[framework] = candidate
                        runtime_environment["OPCUA_INTEROP_CANDIDATE_SHA256"] = candidate["sha256"]
                        name = f"independent-client-{framework}-to-official-server"
                    else:
                        published = output / "publish" / framework / args.rid
                        manifest["steps"].append(execute(root, command + ["publish", project, "-c", "Release", "-f", framework,
                                                                        "-r", args.rid, "-p:UaNativePublish=true", "-o", str(published)],
                                                         output / f"independent-client-{framework}-publish.log", 300, environment))
                        client = published / "IndependentHost.exe"
                        managed = artifacts / "IndependentHost" / "Release" / framework / args.rid
                        manifest.setdefault("nativePublishInputs", {})[framework] = {
                            "hostAssembly": fingerprint(managed / "IndependentHost.dll"),
                            "candidateAssembly": fingerprint(managed / "TOpcUa.dll"),
                            "executable": fingerprint(client)}
                        runtime_environment["OPCUA_INTEROP_EXECUTABLE_SHA256"] = fingerprint(client)["sha256"]
                        name = f"independent-client-{framework}-aot-to-official-server"
                    url = endpoint()
                    run_direction(root, output, runtime_environment, command, manifest, name, official,
                                  ["server", url, str(output / "pki" / framework / mode)], client, [url], url, framework, True, mode)
        manifest["matrixValidation"] = validate_directions(manifest["directions"], manifest["expectedDirections"])
        for assembly in manifest["referenceAssemblies"]:
            if fingerprint(Path(assembly["path"])) != assembly:
                raise ValueError("A frozen official runtime assembly changed during interoperation.")
        after = interop_inputs(root)
        manifest["sourceStability"] = {"unchanged": after == manifest["inputs"], "inputsAfter": after}
        if not manifest["sourceStability"]["unchanged"]:
            raise ValueError("Interoperation source or build inputs changed during execution.")
        manifest["status"] = "passed"
        print(f"PASS: {len(manifest['directions'])} independent-process combinations; {args.security}/{args.identity}; "
              "declared subscription services verified; "
              + (f"session recovery={sum(item['sessionRecovery'] for item in manifest['directions'])}, "
                 f"anonymous Sign refusal={sum(item['anonymousSignRecoveryRejected'] for item in manifest['directions'])}, "
                 f"session recreation={sum(item['sessionRecreation'] for item in manifest['directions'])}."
                 if args.session_recovery else "session recovery not requested.")
              + (f" Subscription transfer={sum(item['subscriptionTransfer'] for item in manifest['directions'])}, "
                 f"identity rejection={sum(item['subscriptionTransferIdentityRejection'] for item in manifest['directions'])}."
                 if args.subscription_transfer else "")
              + (f" V2 automatic subscription={sum(item['highLevelSubscription'] for item in manifest['directions'])}, "
                 f"Classic automatic subscription={sum(item['classicSubscription'] for item in manifest['directions'])}, "
                 f"V2 lifecycle={sum(item['highLevelSubscriptionLifecycle'] for item in manifest['directions'])}, "
                 f"Classic lifecycle={sum(item['classicSubscriptionLifecycle'] for item in manifest['directions'])}."
                 if args.session_subscriptions else "")
              + (f" Event services={sum(item['eventServices'] for item in manifest['directions'])}."
                 if args.event_services else "")
              + (f" History services={sum(item['historyServices'] for item in manifest['directions'])}, "
                 f"calculations={sum(item['historyCalculations'] for item in manifest['directions'])}, "
                 f"event history={sum(item['historyEventServices'] for item in manifest['directions'])}, "
                 f"aggregate function results={sum(item['historyAggregateFunctions'] for item in manifest['directions'])}."
                 if args.history_services else "")
              + (f" Node management services={sum(item['nodeManagementServices'] for item in manifest['directions'])}."
                 if args.node_management_services else "")
              + (f" Exact query rejection={sum(item['queryServicesUnsupported'] for item in manifest['directions'])}."
                 if args.query_services else ""), flush=True)
    except Exception as error:
        manifest["status"] = "failed"
        manifest["error"] = str(error)
        raise
    finally:
        (output / "manifest.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    verify_interop()
