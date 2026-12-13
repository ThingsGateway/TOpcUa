"""以独立进程实测双方真实TCP服务、完整结果及全进程成本，原始失败和全部样本均保留。"""

import argparse
import ctypes
from ctypes import wintypes
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import queue
import shutil
import socket
import subprocess
import sys
import threading
import time
import uuid
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
from run_benchmarks import fingerprint, source_inputs
from run_dotnet import task_root
from verify import execute
from transport_families import family_cases, family_ids, case_key, base_workload


# 两套同构栈与两个交叉方向均实际执行，不能拿一个自测方向推断客户端和服务器的独立成本。
DIRECTIONS = [("candidate", "candidate"), ("official", "official"), ("candidate", "official"), ("official", "candidate")]

# 保护策略和消息模式是独立测量维度，结果身份不能退化为普通 None 负载。
RSA_POLICIES = ("Basic256Sha256", "Aes128_Sha256_RsaOaep", "Aes256_Sha256_RsaPss")
SECURITY_MODES = ("Sign", "SignAndEncrypt")


def security_cases(policy, mode, identity="Anonymous"):
    """显式展开消息策略和用户身份，拒绝把缺失模式解释为安全降级。"""
    if policy == "None" and mode == "None":
        pairs = [(policy, mode)]
    elif policy in (*RSA_POLICIES, "all") and mode in (*SECURITY_MODES, "all"):
        pairs = [(selected, protection) for selected in RSA_POLICIES if policy in (selected, "all")
                 for protection in SECURITY_MODES if mode in (protection, "all")]
    else:
        raise ValueError("Select None/None or a supported RSA policy with Sign, SignAndEncrypt or all.")
    identities = ("Anonymous", "UserName", "Certificate") if identity == "all" else (identity,)
    if any(value not in ("Anonymous", "UserName", "Certificate") for value in identities):
        raise ValueError("The user identity is not supported.")
    if any(selected == "None" for selected, _ in pairs) and identities != ("Anonymous",):
        raise ValueError("Non-anonymous identities require an explicit protected policy.")
    return [{"policy": selected, "mode": protection, "identity": user,
             "policyUri": "http://opcfoundation.org/UA/SecurityPolicy#" + selected}
            for selected, protection in pairs for user in identities]


def validate_security(message, expected):
    """在开始计量前核对双方报告的完整安全身份，防止环境漏传或使用错误运行包。"""
    if message.get("security") != expected:
        raise ValueError("The transport process security does not match the declared policy, mode and identity.")

# 名称与两套宿主的真实服务分派保持一致，分页、翻译与注册流程不能归入一次普通Read。
# 聚合函数来自两方源生成使用的同一完整向量声明，新增或删除必须同步通过37项完整性检查。
AGGREGATE_WORKLOADS = ["Aggregate." + row.attrib["Name"] for row in ET.parse(
    Path(__file__).resolve().parents[1] / "benchmarks/transport/Common/AggregateBenchmarks.xml").getroot()]

# 自动运行器和交互菜单从同一份身份声明选择负载，筛选名称及顺序保持原入口合同。
TRANSPORT_INPUTS = list(ET.parse(Path(__file__).resolve().parents[1]
                               / "benchmarks/transport/Common/TransportBenchmarks.xml").getroot())


def workload_group(group):
    """从共同目录读取一个业务组，不复制场景名称或批量规则。"""
    return [row.attrib["Name"] for row in TRANSPORT_INPUTS if row.attrib["Group"] == group]


HISTORY_EDGE_WORKLOADS = workload_group("HistoryEdges")
HISTORY_MUTATION_WORKLOADS = workload_group("HistoryUpdates")
HISTORY_VALUE_CONSUMER_WORKLOADS = workload_group("HistoryConsumers")
HISTORY_EVENT_WORKLOADS = workload_group("HistoryEvents")
HISTORY_WORKLOADS = [row.attrib["Name"] for row in TRANSPORT_INPUTS if row.attrib["Group"].startswith("History")]
CONCURRENT_READ_WORKLOADS = workload_group("ConcurrentRead")
EVENT_WORKLOADS = workload_group("Events")
SERVICE_ERROR_WORKLOADS = workload_group("ServiceErrors")
WORKLOADS = [row.attrib["Name"] for row in TRANSPORT_INPUTS] + AGGREGATE_WORKLOADS
BATCH_WORKLOADS = {row.attrib["Name"] for row in TRANSPORT_INPUTS if row.attrib["Batch"] == "true"}

# Win32只读观测权限分别具名，不申请终止、写内存或创建线程权限。
PROCESS_QUERY_INFORMATION = 0x0400
PROCESS_VM_READ = 0x0010


class BenchmarkProcess:
    """只管理本次创建的子进程，按完整阶段消息推进而不通过固定睡眠猜测业务完成。"""

    def __init__(self, command, folder, environment):
        """stdout和stderr独立保存，读取线程只把完整JSON控制消息交给父运行器。"""
        self.folder = folder
        self.folder.mkdir()
        self.messages = []
        self.inbox = queue.Queue()
        self.error_stream = (folder / "stderr.log").open("w", encoding="utf-8")
        self.process = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=self.error_stream,
                                        text=True, encoding="utf-8", errors="strict", env=environment, cwd=folder,
                                        creationflags=subprocess.CREATE_NO_WINDOW | subprocess.CREATE_NEW_PROCESS_GROUP)
        self.reader = threading.Thread(target=self._read, daemon=True)
        self.reader.start()
        self.command = command

    def _read(self):
        """原始输出逐行落盘；损坏控制消息不能被忽略并继续宣称测量成功。"""
        try:
            with (self.folder / "stdout.log").open("w", encoding="utf-8") as stream:
                for line in self.process.stdout:
                    stream.write(line)
                    stream.flush()
                    if line.startswith("TransportMeasurement: "):
                        message = json.loads(line.removeprefix("TransportMeasurement: "))
                        self.messages.append(message)
                        self.inbox.put(message)
        except Exception as error:
            self.inbox.put(error)
        finally:
            self.inbox.put(None)

    def expect(self, kind, deadline):
        """阶段必须准确且按顺序恰好出现一次，进程退出或超时均保留原始日志并失败。"""
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError(f"The transport phase {kind} exceeded its budget: {self.folder}")
        try:
            message = self.inbox.get(timeout=remaining)
        except queue.Empty as error:
            raise TimeoutError(f"The transport phase {kind} did not finish: {self.folder}") from error
        if isinstance(message, Exception):
            raise message
        if message is None or message.get("kind") != kind:
            raise ValueError(f"Expected transport phase {kind}, received {message}; logs: {self.folder}")
        return message

    def send(self, command):
        """控制通道仅发送阶段命令，不传递节点值、请求正文或替代协议响应。"""
        self.process.stdin.write(command + "\n")
        self.process.stdin.flush()

    def finish(self, kinds, deadline):
        """正常退出、完整控制序列和无多余消息共同构成一轮执行成功。"""
        code = self.process.wait(timeout=max(0.01, deadline - time.monotonic()))
        try:
            terminal = self.inbox.get(timeout=max(0.01, deadline - time.monotonic()))
        except queue.Empty as error:
            raise TimeoutError(f"The transport output did not reach EOF within its deadline: {self.folder}") from error
        if isinstance(terminal, Exception):
            raise terminal
        if terminal is not None:
            raise ValueError(f"Unexpected transport output after the final phase: {self.folder}; output={terminal}")
        self.reader.join(timeout=max(0.01, deadline - time.monotonic()))
        if self.reader.is_alive() or code != 0 or [message["kind"] for message in self.messages] != kinds:
            raise ValueError(f"The transport process failed or has incomplete phases: {self.folder}; exit={code}")
        return {"command": self.command, "pid": self.process.pid, "exitCode": code, "messages": self.messages}

    def close(self):
        """异常收尾先关闭自有stdin给宿主退出机会，再只终止仍存活的当前自有PID。"""
        try:
            self.process.stdin.close()
        except (BrokenPipeError, OSError):
            pass
        try:
            self.process.wait(timeout=15)
        except subprocess.TimeoutExpired:
            self.process.terminate()
            self.process.wait(timeout=15)
        self.reader.join(timeout=5)
        self.process.stdout.close()
        self.error_stream.close()


class ProcessMemoryCounters(ctypes.Structure):
    """对应Windows完整进程内存计数，不以托管堆或单线程分配代替Private Bytes和工作集。"""

    _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD),
                ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t), ("PrivateUsage", ctypes.c_size_t)]


class MemorySampler:
    """只读取两方本轮自有PID；采样窗不包含测量后的强制GC和大结果序列化。"""

    def __init__(self, client, server):
        """固定25毫秒采样周期并保留每个原始点，Windows历史峰值另行标注。"""
        self.kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        self.psapi = ctypes.WinDLL("psapi", use_last_error=True)
        self.kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
        self.kernel.OpenProcess.restype = wintypes.HANDLE
        self.kernel.CloseHandle.argtypes = [wintypes.HANDLE]
        self.kernel.CloseHandle.restype = wintypes.BOOL
        self.psapi.GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.POINTER(ProcessMemoryCounters), wintypes.DWORD]
        self.psapi.GetProcessMemoryInfo.restype = wintypes.BOOL
        self.handles = {}
        self.samples = []
        self.error = None
        self.stop = threading.Event()
        self.thread = None
        self.started = time.monotonic()
        try:
            for name, owner in [("client", client), ("server", server)]:
                handle = self.kernel.OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, False, owner.process.pid)
                if not handle:
                    raise ctypes.WinError(ctypes.get_last_error())
                self.handles[name] = handle
        except Exception:
            self.close()
            raise

    def _sample(self):
        """采样包括go和完成信号的少量控制开销，不能称为操作内部准确瞬时峰值。"""
        sample = {"seconds": time.monotonic() - self.started}
        for name, handle in self.handles.items():
            counters = ProcessMemoryCounters()
            counters.cb = ctypes.sizeof(counters)
            if not self.psapi.GetProcessMemoryInfo(handle, ctypes.byref(counters), counters.cb):
                raise ctypes.WinError(ctypes.get_last_error())
            sample[name] = {"privateBytes": counters.PrivateUsage, "workingSetBytes": counters.WorkingSetSize,
                            "lifetimePeakWorkingSetBytes": counters.PeakWorkingSetSize}
        self.samples.append(sample)

    def _run(self):
        """父进程采样线程只观测内存，不给业务子进程发请求或主动触发GC。"""
        try:
            self._sample()
            while not self.stop.wait(0.025):
                self._sample()
        except Exception as error:
            self.error = error

    def start(self):
        """在go之前启动外部观测，延迟原始样本仍只来自客户端Stopwatch。"""
        self.started = time.monotonic()
        self.thread = threading.Thread(target=self._run, daemon=True)
        self.thread.start()

    def finish(self):
        """完成信号后停止观测，保留原始点及采样误差边界，不拿历史峰值冒充窗口峰值。"""
        self.stop.set()
        if self.thread is not None:
            self.thread.join(timeout=5)
            if self.thread.is_alive():
                raise TimeoutError("The process memory sampler did not stop.")
        if self.error is not None:
            raise self.error
        self._sample()
        return {"periodMilliseconds": 25, "window": "go-to-client-measured including control signaling, excluding reporting GC",
                "samples": self.samples}

    def close(self):
        """释放本轮只读进程句柄，不对任何被测进程或其它项目执行终止操作。"""
        self.stop.set()
        if self.thread is not None:
            self.thread.join(timeout=5)
        for handle in self.handles.values():
            self.kernel.CloseHandle(handle)
        self.handles.clear()


def file_map(folder):
    """完整运行包按相对路径和字节摘要冻结，包含托管、原生依赖和资源文件。"""
    return {str(path.relative_to(folder)): fingerprint(path)["sha256"] for path in sorted(folder.rglob("*")) if path.is_file()}


def reference_inputs(reference):
    """冻结官方真实编译输入，排除checkout已有bin/obj而保留其生成器和嵌入资源声明。"""
    extensions = {".cs", ".csproj", ".props", ".targets", ".xml", ".json", ".csv", ".resx", ".uanodes"}
    return [fingerprint(path) for path in sorted(reference.rglob("*"))
            if path.is_file() and path.suffix.lower() in extensions and not {".git", "bin", "obj", ".vs"}.intersection(path.relative_to(reference).parts)]


def cases(workload, batch):
    """声明全部合法业务单元；浏览和方法各为一个完整服务，不套用读写的变量批量。"""
    result = []
    selected = (WORKLOADS if workload == "all" else [*HISTORY_WORKLOADS, *AGGREGATE_WORKLOADS]
                if workload == "history" else HISTORY_EDGE_WORKLOADS if workload == "history-edges"
                else HISTORY_MUTATION_WORKLOADS + HISTORY_VALUE_CONSUMER_WORKLOADS if workload == "history-updates"
                else HISTORY_EVENT_WORKLOADS if workload == "history-events"
                else EVENT_WORKLOADS if workload == "events"
                else SERVICE_ERROR_WORKLOADS if workload == "service-errors"
                else CONCURRENT_READ_WORKLOADS if workload == "concurrent-read"
                else AGGREGATE_WORKLOADS if workload == "aggregates" else [workload])
    for name in selected:
        sizes = [1, 100, 1000] if name in BATCH_WORKLOADS and batch == "all" else [int(batch)] if name in BATCH_WORKLOADS else [1]
        result.extend({"workload": name, "batchSize": size} for size in sizes)
    return result


def validate_run(result, case, operations, runtime):
    """逐项核对计数、原始延迟和真实运行模式；失败请求不能进入成功性能配对。"""
    if (result["workload"], result["batchSize"], result["requestedOperations"], result["attemptedOperations"], result["successfulOperations"], result["failure"]) != (
            case["workload"], case["batchSize"], operations, operations, operations, None):
        raise ValueError("The transport result does not match its complete operation contract.")
    latencies = result["latencyTicks"]
    if len(latencies) != operations or any(value <= 0 for value in latencies) or result["elapsedTicks"] < sum(latencies) or result["timestampFrequency"] <= 0:
        raise ValueError("The transport latency samples are missing or invalid.")
    for snapshot in [result["before"], result["after"], result["afterCollection"]]:
        if snapshot["serverGarbageCollection"] or snapshot["dynamicCodeSupported"] != (runtime == "Jit") or snapshot["dynamicCodeCompiled"] != (runtime == "Jit"):
            raise ValueError("The measured runtime or garbage collector does not match its declared mode.")


def reserve_transport_port():
    """租用动态客户端端口范围以外的本机端口，文件租约覆盖服务器整个运行期。"""
    directory = Path(__file__).resolve().parents[2] / ".codex-temp" / "jit-transport-ports"
    directory.mkdir(parents=True, exist_ok=True)
    for _ in range(256):
        port = 20000 + uuid.uuid4().int % 20000
        lease = directory / str(port)
        try:
            with lease.open("x", encoding="ascii") as marker:
                marker.write(str(os.getpid()))
        except FileExistsError:
            continue
        try:
            with socket.socket() as listener:
                if os.name == "nt":
                    listener.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
                listener.bind(("127.0.0.1", port))
            return port, lease
        except OSError:
            lease.unlink()
    raise RuntimeError("No exclusive benchmark transport port is available.")


def run_case(output, commands, environment, case, operations, repetition, client_owner, server_owner, runtime, budget,
             continue_on_failure=False, pki_template=None, security=None):
    """先预热双方真实业务，再按严格握手测量；每个方向都使用新的两进程和独占端口。"""
    security = security or case.get("security") or security_cases("None", "None")[0]
    identity = case_key(case) + f"-r{repetition}-{client_owner}-client-{server_owner}-server-" + json.dumps(security, sort_keys=True)
    protected = security["policy"] != "None"
    if protected:
        identity += "-" + security["policy"] + "-" + security["mode"] + "-" + security["identity"]
    # 场景身份保留完整名称，产物目录采用固定短摘要，避免证书文件名与深层任务路径超过Windows限制。
    folder = output / f"r{repetition}-{hashlib.sha256(identity.encode('utf-8')).hexdigest()[:16]}"
    folder.mkdir()
    port, lease = reserve_transport_port()
    leases = [lease]
    # 双方均使用标准UA别名，官方UACP按HEL与广告端点的协议名精确匹配。
    scheme = "opc.wss" if case.get("scheme") == "wss" else case.get("scheme", "opc.tcp")
    endpoint = f"{scheme}://127.0.0.1:{port}/transport-benchmark/"
    # 到期、监控、条件和故障负载包含真实等待，方向预算随完整操作数增长。
    service = base_workload(case["workload"])
    operation_seconds = 5 if service == "SessionExpiration" else 2 if (
        service.startswith(("Monitor", "LiveAggregate.", "Condition")) or service == "HostingRecovery") else 1
    if case["workload"].startswith("Fault."):
        operation_seconds += 30
    case_seconds = max(240, (operations + 64) * operation_seconds + 120)
    dimensions = case["workload"].removeprefix("Fault.").split(".")
    client_count = int(dimensions[-2][1:]) if dimensions[0] == "Fanout" else 1
    # 多客户端组保留全部握手、关闭和 GC 的时间；短测不因固定预算丢失已成功操作的清理证据。
    if client_count >= 100 and service in {"SessionShared4", "SessionShared16", "HostingLifecycle"}:
        case_seconds = max(case_seconds, 1800 if client_count >= 500 else 900)
    elif client_count >= 500:
        case_seconds = max(case_seconds, 360)
    deadline = min(budget, time.monotonic() + case_seconds)
    server = None
    client = None
    sampler = None
    record = {"identity": identity, **case, "repetition": repetition, "client": client_owner, "server": server_owner,
              "runtime": runtime, "security": security, "endpoint": endpoint, "artifactDirectory": folder.name, "status": "running"}
    try:
        # 证书初始化位于准备阶段；独立复制同一夹具可减少重复生成，仍为每轮保留私有存储。
        tls = case.get("scheme", "opc.tcp") in ("https", "wss")
        if (protected or tls) and pki_template is None:
            raise ValueError("Protected transport measurements require a shared certificate fixture.")
        if (protected or tls or server_owner == "official") and pki_template is not None:
            record["pkiTemplate"] = str(pki_template)
            shutil.copytree(pki_template, folder / "pki")
        run_environment = environment.copy()
        # 真实文件负载仅写入本次配对独占的数据目录，两种服务器采用相同物理I/O合同。
        run_environment["OPCUA_TRANSPORT_DATA_ROOT"] = str(folder / "file-system")
        run_environment["OPCUA_TRANSPORT_SCHEME"] = case.get("scheme", "opc.tcp")
        for key, variable in (("modelTypes", "OPCUA_TRANSPORT_MODEL_TYPES"),
                              ("modelCache", "OPCUA_TRANSPORT_MODEL_CACHE"),
                              ("modelDictionary", "OPCUA_TRANSPORT_MODEL_DICTIONARY")):
            run_environment.pop(variable, None)
            if key in case:
                run_environment[variable] = str(case[key])
        # 反向监听使用本轮独占端口，服务端不得猜测或扫描客户端地址。
        reverse_endpoints = []
        for _ in range(client_count):
            reverse_port, reverse_lease = reserve_transport_port()
            leases.append(reverse_lease)
            reverse_endpoints.append(f"opc.tcp://127.0.0.1:{reverse_port}/reverse")
        run_environment["OPCUA_TRANSPORT_REVERSE_ENDPOINTS"] = ";".join(reverse_endpoints)
        run_environment["OPCUA_TRANSPORT_REVERSE_ENDPOINT"] = reverse_endpoints[0]
        run_environment["OPCUA_BENCHMARK_SECURITY_POLICY"] = security["policy"]
        run_environment["OPCUA_BENCHMARK_SECURITY_MODE"] = security["mode"]
        run_environment["OPCUA_BENCHMARK_IDENTITY"] = security["identity"]
        run_environment["OPCUA_BENCHMARK_PKI"] = str(folder / "pki")
        server_command = commands[server_owner] + ["server", endpoint, case["workload"]]
        if server_owner == "official":
            server_command.append(str(folder / "pki"))
        server_start = time.monotonic()
        server = BenchmarkProcess(server_command, folder / "server", run_environment)
        validate_security(server.expect("server-ready", deadline), security)
        record["serverStartupSeconds"] = time.monotonic() - server_start
        client_start = time.monotonic()
        client = BenchmarkProcess(commands[client_owner] + ["client", endpoint, case["workload"], str(case["batchSize"]), str(operations)],
                                  folder / "client", run_environment)
        validate_security(client.expect("client-ready", deadline), security)
        record["clientSetupAndWarmupSeconds"] = time.monotonic() - client_start
        server.send("begin")
        beginning = server.expect("server-begin", deadline)
        sampler = MemorySampler(client, server)
        sampler.start()
        client.send("go")
        measured = client.expect("client-measured", deadline)
        record["externalMemory"] = sampler.finish()
        server.send("end")
        ending = server.expect("server-end", deadline)
        client.send("report")
        result = client.expect("client-result", deadline)["result"]
        record["result"] = result
        if measured["snapshot"] != result["after"]:
            raise ValueError("The measurement finish marker disagrees with the complete client result.")
        validate_run(result, case, operations, runtime)
        for message in [beginning, ending]:
            snapshot = message["snapshot"]
            if snapshot["dynamicCodeSupported"] != (runtime == "Jit") or snapshot["dynamicCodeCompiled"] != (runtime == "Jit") or snapshot["serverGarbageCollection"]:
                raise ValueError("The server runtime does not match the declared mode.")
        client.send("close")
        client.expect("client-closed", deadline)
        record["clientProcess"] = client.finish(["client-ready", "client-measured", "client-result", "client-closed"], deadline)
        server.send("stop")
        server.expect("server-closed", deadline)
        record["serverProcess"] = server.finish(["server-ready", "server-begin", "server-end", "server-closed"], deadline)
        # 回收后的存活量必须来自真实完整GC，运行时的负托管估计仍原样保存且不参与比较。
        collected_snapshots = [result["afterCollection"], ending["afterCollection"],
                               record["clientProcess"]["messages"][-1]["snapshot"],
                               record["serverProcess"]["messages"][-1]["snapshot"]]
        for snapshot in collected_snapshots:
            if (snapshot["lastGcIndex"] <= 0 or snapshot["lastGcFragmentedBytes"] < 0
                    or snapshot["lastGcLiveBytes"] <= 0
                    or snapshot["lastGcLiveBytes"] != snapshot["lastGcHeapSizeBytes"] - snapshot["lastGcFragmentedBytes"]):
                raise ValueError("The collected process heap snapshot is invalid.")
        record["status"] = "passed"
        print(f"PASS: {identity}; operations={operations}", flush=True)
        return record
    except Exception as error:
        record.update(status="failed", error=str(error))
        if not continue_on_failure:
            raise
        print(f"FAIL: {identity}; {error}", flush=True)
        return record
    finally:
        cleanup_errors = []
        if sampler is not None:
            try:
                sampler.close()
            except Exception as error:
                cleanup_errors.append(str(error))
        for process in [client, server]:
            if process is not None:
                try:
                    process.close()
                except Exception as error:
                    cleanup_errors.append(str(error))
        if cleanup_errors:
            record.update(status="failed", cleanupErrors=cleanup_errors)
        (folder / "result.json").write_text(json.dumps(record, ensure_ascii=False, indent=2), encoding="utf-8")
        for lease in leases:
            lease.unlink()
        if cleanup_errors and sys.exc_info()[0] is None:
            raise RuntimeError("A transport process could not be cleaned up: " + "; ".join(cleanup_errors))


def run():
    """完整固定来源、构建、串行交替计量和收尾核对；执行成功只证明本次声明的负载范围。"""
    parser = argparse.ArgumentParser(description="Compare real OPC UA TCP services and complete process memory on Windows.")
    parser.add_argument("--workload", choices=["all", "history", "history-edges", "history-updates", "history-events", "events", "service-errors", "aggregates", "concurrent-read", *WORKLOADS], default="all")
    parser.add_argument("--batch", choices=["all", "1", "100", "1000"], default="all")
    parser.add_argument("--operations", type=int, default=1000)
    parser.add_argument("--repetitions", type=int, choices=[1, 3, 5])
    parser.add_argument("--runtime", choices=["Jit", "Aot"], default="Jit")
    parser.add_argument("--security-policy", choices=["None", *RSA_POLICIES, "all"], default="None")
    parser.add_argument("--security-mode", choices=["None", *SECURITY_MODES, "all"], default="None")
    parser.add_argument("--identity", choices=["Anonymous", "UserName", "Certificate", "all"], default="Anonymous")
    parser.add_argument("--scheme", choices=["opc.tcp", "https", "wss"], default="opc.tcp")
    parser.add_argument("--family", action="append", choices=family_ids(), help="Select a missing family and its real workload dimensions; may be repeated.")
    parser.add_argument("--all-missing-families", action="store_true", help="Select all 167 declared missing workload families.")
    parser.add_argument("--continue-on-failure", action="store_true",
                        help="Record failed directions and continue after their processes are cleaned up; any failure keeps a nonzero exit code.")
    parser.add_argument("--timeout-minutes", type=int, default=240, help="Budget for the complete declared run, including builds and all repetitions.")
    args = parser.parse_args()
    security_contract = security_cases(args.security_policy, args.security_mode, args.identity)
    selected_families = family_ids() if args.all_missing_families else args.family
    args.repetitions = args.repetitions if args.repetitions is not None else (5 if selected_families else 3)
    if selected_families and (args.runtime != "Jit" or args.repetitions != 5 or args.operations != 1000):
        parser.error("Family acceptance requires Jit, five repetitions and 1000 complete operations per window.")
    if os.name != "nt" or not 1000 <= args.operations <= 100000:
        raise ValueError("Use Windows and between 1000 and 100000 complete operations per run.")
    if args.workload not in {"all", "history", "history-edges", "history-updates", "history-events", "events", "service-errors", "concurrent-read"} and args.workload not in BATCH_WORKLOADS and args.batch not in {"all", "1"}:
        raise ValueError("The selected workload requires batch 1.")
    root = Path(__file__).resolve().parents[1]
    scratch = task_root()
    output = scratch / "transport-benchmarks" / (args.runtime.lower() + "-" + datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ") + "-" + uuid.uuid4().hex[:8])
    output.mkdir(parents=True)
    reference = root.parent / "opencode/UA-.NETStandard"
    baseline = json.loads((root / "eng/baseline/protocol-data.json").read_text(encoding="utf-8"))
    commit = subprocess.check_output(["git", "-C", str(reference), "rev-parse", "HEAD"], text=True).strip()
    changes = subprocess.check_output(["git", "-C", str(reference), "status", "--porcelain"], text=True)
    if commit != baseline["referenceCommit"] or changes.strip():
        raise ValueError("The official checkout is not the frozen clean reference commit.")
    environment = os.environ.copy()
    environment.update(DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="false", DOTNET_CLI_TELEMETRY_OPTOUT="true", DOTNET_NOLOGO="true",
                       DOTNET_gcServer="0", OPCUA_TASK_ROOT=str(scratch), DOTNET_CLI_HOME=str(scratch / "cli-home"),
                       DOTNET_CLI_USE_MSBUILD_SERVER="0", MSBUILDDISABLENODEREUSE="1")
    for name, directory in [("TEMP", "temp"), ("TMP", "temp"), ("NUGET_PACKAGES", "packages"), ("NUGET_HTTP_CACHE_PATH", "http-cache")]:
        location = scratch / directory
        location.mkdir(parents=True, exist_ok=True)
        environment[name] = str(location)
    dotnet = shutil.which("dotnet")
    if dotnet is None:
        raise ValueError("The .NET SDK executable is not available on PATH.")
    command = [sys.executable, "-B", str(root / "eng/run_dotnet.py")]
    contract = family_cases(selected_families, BATCH_WORKLOADS, WORKLOADS) if selected_families else [dict(item, scheme=args.scheme) for item in cases(args.workload, args.batch)]
    if selected_families:
        security_contract = list({json.dumps(item["security"], sort_keys=True): item["security"] for item in contract}.values())
    record = {"status": "running", "scope": "Explicit real transport, service, model, connection, session and security dimensions; each operation consumes and validates complete responses",
              "families": selected_families or [],
              "runtime": args.runtime, "referenceCommit": commit, "operations": args.operations, "repetitions": args.repetitions,
              "serverDiagnostics": "enabled-and-protocol-verified",
              "contract": contract, "securityContract": security_contract, "directions": DIRECTIONS, "steps": [], "runs": [],
              "continueOnFailure": args.continue_on_failure,
              "sourceBefore": source_inputs(root), "referenceBefore": reference_inputs(reference), "commands": {},
              "environment": {name: value for name, value in environment.items() if name.startswith(("DOTNET_", "COMPlus_"))}}
    if args.timeout_minutes <= 0:
        parser.error("--timeout-minutes must be positive")
    record["timeoutMinutes"] = args.timeout_minutes
    budget = time.monotonic() + args.timeout_minutes * 60
    print(f"Transport evidence: {output}", flush=True)
    try:
        record["steps"].append(execute(root, [dotnet, "--info"], output / "dotnet-info.log", 30, environment))
        for owner, project in [("candidate", "CandidateHost/CandidateTransportHost"), ("official", "ReferenceHost/ReferenceTransportHost")]:
            arguments = ["publish" if args.runtime == "Aot" else "build", f"benchmarks/transport/{project}.csproj", "-c", "Release",
                         "-nr:false", "-p:UseSharedCompilation=false"]
            if owner == "official":
                arguments.extend(["-p:DirectoryBuildPropsPath=" + str(root / "benchmarks/transport/ReferenceHost.props"),
                                  "-p:DirectoryBuildTargetsPath=" + str(root / "benchmarks/reference/Reference.targets")])
            if args.runtime == "Aot":
                arguments.extend(["-r", "win-x64", "--self-contained", "true", "-p:UaNativePublish=true", "-o", str(output / (owner + "-publish"))])
            record["steps"].append(execute(root, command + arguments, output / (owner + "-build.log"), 900, environment))
            name = Path(project).name
            original = output / (owner + "-publish") if args.runtime == "Aot" else scratch / f"artifacts/bin/{name}/Release/net10.0"
            frozen = output / "runtime" / owner
            before = file_map(original)
            shutil.copytree(original, frozen)
            if not before or file_map(frozen) != before:
                raise ValueError("A transport runtime changed while it was being frozen.")
            record.setdefault("runtimeFiles", {})[owner] = before
            if args.runtime == "Jit" and owner == "official":
                for path in frozen.glob("Opc.Ua.*.dll"):
                    expected = scratch / "reference/bin" / path.stem / "Release/net10.0" / path.name
                    if not expected.is_file() or fingerprint(path)["sha256"] != fingerprint(expected)["sha256"]:
                        raise ValueError("The official host resolved a different reference assembly: " + path.name)
                if any(frozen.glob("TOpcUa*.dll")) or any(frozen.glob("TGateway.*.dll")):
                    raise ValueError("The official standalone host unexpectedly depends on the new runtime.")
            record["commands"][owner] = [str(frozen / (name + ".exe"))] if args.runtime == "Aot" else [dotnet, "exec", str(frozen / (name + ".dll"))]
        pki = None
        if any(item["policy"] != "None" for item in security_contract) or any(item.get("scheme") in ("https", "wss") for item in contract):
            pki = output / "pki-template"
            record["steps"].append(execute(root, record["commands"]["candidate"] + ["security-pki", str(pki)],
                                            output / "security-pki.log", 60, environment))
            record["certificates"] = {path.name: fingerprint(path) for path in sorted(pki.iterdir()) if path.is_file()}
        for repetition in range(1, args.repetitions + 1):
            directions = DIRECTIONS if repetition % 2 else list(reversed(DIRECTIONS))
            for case in contract:
                for security in [case["security"]] if "security" in case else security_contract:
                    for client, server in directions:
                        if time.monotonic() >= budget:
                            raise TimeoutError("The complete transport run exceeded its declared budget.")
                        record["runs"].append(run_case(output, record["commands"], environment, case, args.operations,
                            repetition, client, server, args.runtime, budget, args.continue_on_failure,
                            pki_template=pki, security=security))
        expected = {(case_key(item), repetition, client, server, security["policy"], security["mode"], security["identity"])
                    for item in contract for repetition in range(1, args.repetitions + 1) for client, server in DIRECTIONS
                    for security in ([item["security"]] if "security" in item else security_contract)}
        actual = [(case_key(item), item["repetition"], item["client"], item["server"],
                   item["security"]["policy"], item["security"]["mode"], item["security"]["identity"]) for item in record["runs"]]
        if len(actual) != len(expected) or len(set(actual)) != len(actual) or set(actual) != expected:
            raise ValueError("The transport directions do not match the complete declared contract.")
        record["sourceAfter"] = source_inputs(root)
        record["referenceAfter"] = reference_inputs(reference)
        if record["sourceAfter"] != record["sourceBefore"] or record["referenceAfter"] != record["referenceBefore"]:
            raise ValueError("Transport source inputs changed during execution.")
        for owner, before in record["runtimeFiles"].items():
            if file_map(output / "runtime" / owner) != before:
                raise ValueError("A frozen transport runtime changed during measurement.")
        failures = [item["identity"] for item in record["runs"] if item["status"] != "passed"]
        record.update(executedDirections=len(actual), sourceStable=True, runtimeStable=True,
                      executionComplete=True, failedDirections=failures)
        if failures:
            raise ValueError(f"{len(failures)} of {len(actual)} transport directions failed; all declared directions were attempted.")
        record["status"] = "passed"
        print(f"PASS: {len(actual)} complete process directions; inspect raw costs and limitations before assessing performance.", flush=True)
    except Exception as error:
        record.update(status="failed", error=str(error))
        raise
    finally:
        (output / "manifest.json").write_text(json.dumps(record, ensure_ascii=False, indent=2), encoding="utf-8")


if __name__ == "__main__":
    run()
