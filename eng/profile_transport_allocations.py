"""对冻结的JIT基准包采集分配类型与完整托管栈，诊断结果不用于正式性能验收。"""

import argparse
from collections import Counter, defaultdict
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import shutil
import socket
import sys
import time

from run_dotnet import task_root
from run_transport_benchmarks import BenchmarkProcess, RSA_POLICIES, SECURITY_MODES, WORKLOADS, cases, file_map, security_cases, validate_run, validate_security


def profile(output, commands, environment, case, role, owner, operations, *, retain_incomplete=False, security=None, pki_template=None):
    """预热完成后附加自有PID，采样在正式报告GC之前停止，所有退出路径关闭所属进程。"""
    workload, batch = case["workload"], case["batchSize"]
    folder = output / f"{role}-{workload}-{batch}-{owner}"
    folder.mkdir()
    deadline = time.monotonic() + 240
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        endpoint = f"opc.tcp://127.0.0.1:{listener.getsockname()[1]}/allocation-profile"
    client_owner = owner if role == "client" else "official"
    server_owner = owner if role == "server" else "official"
    processes = []
    record = {"status": "running", **case, "role": role, "owner": owner, "clientOwner": client_owner,
        "serverOwner": server_owner, "operations": operations, "endpoint": endpoint, "diagnosticOnly": True,
        "startedUtc": datetime.now(timezone.utc).isoformat()}
    try:
        selected_security = security or security_cases("None", "None")[0]
        record["security"] = selected_security
        environment = environment.copy()
        environment["OPCUA_BENCHMARK_SECURITY_POLICY"] = selected_security["policy"]
        environment["OPCUA_BENCHMARK_SECURITY_MODE"] = selected_security["mode"]
        environment["OPCUA_BENCHMARK_PKI"] = str(folder / "pki")
        if selected_security["policy"] != "None":
            if pki_template is None:
                raise ValueError("Protected allocation capture requires the measured certificate fixture.")
            shutil.copytree(pki_template, folder / "pki")
        server_arguments = ["server", endpoint, workload]
        if server_owner == "official":
            server_arguments.append(str(folder / "pki"))
        server = BenchmarkProcess(commands[server_owner] + server_arguments, folder / "server", environment)
        processes.append(server)
        ready = server.expect("server-ready", deadline)
        if security is not None:
            validate_security(ready, security)
        client = BenchmarkProcess(commands[client_owner] + ["client", endpoint, workload, str(batch), str(operations)],
            folder / "client", environment)
        processes.append(client)
        record["clientReady"] = client.expect("client-ready", deadline)
        if security is not None:
            validate_security(record["clientReady"], security)
        server.send("begin")
        record["serverBegin"] = server.expect("server-begin", deadline)
        profiled = client if role == "client" else server
        trace = folder / "allocations.nettrace"
        record["profiledPid"] = profiled.process.pid
        record["profiledCommand"] = profiled.command
        profiler = BenchmarkProcess(commands["probe"] + [str(profiled.process.pid), str(trace)], folder / "profiler", environment)
        processes.append(profiler)
        profiler.expect("profiler-ready", deadline)
        record["measurementStartUtc"] = datetime.now(timezone.utc).isoformat()
        client.send("go")
        measured = client.expect("client-measured", deadline)
        record["measurementEndUtc"] = datetime.now(timezone.utc).isoformat()
        profiler.send("stop")
        profiler.expect("profiler-complete", deadline)
        record["profiler"] = profiler.finish(["profiler-ready", "profiler-complete"], deadline)
        server.send("end")
        record["serverEnd"] = server.expect("server-end", deadline)
        client.send("report")
        result = client.expect("client-result", deadline)["result"]
        record["result"] = result
        validate_run(result, case, operations, "Jit")
        if measured["snapshot"] != result["after"]:
            raise ValueError("The measured and reported client boundaries disagree.")
        client.send("close")
        client.expect("client-closed", deadline)
        record["client"] = client.finish(["client-ready", "client-measured", "client-result", "client-closed"], deadline)
        server.send("stop")
        server.expect("server-closed", deadline)
        record["server"] = server.finish(["server-ready", "server-begin", "server-end", "server-closed"], deadline)
        report = json.loads(trace.with_suffix(".json").read_text(encoding="utf-8"))
        if not report["Samples"] or report["AllocationSamples"] == report["MissingStackSamples"]:
            raise ValueError("No usable allocation call stacks were captured.")
        types = defaultdict(lambda: {"estimatedBytes": 0, "samples": 0, "sampledObjectBytes": 0,
            "minimumObjectSize": None, "maximumObjectSize": 0, "largeSamples": 0})
        for sample in report["Samples"]:
            row = types[sample["Type"]]
            for source, target in (("EstimatedBytes", "estimatedBytes"), ("Samples", "samples"),
                ("SampledObjectBytes", "sampledObjectBytes"), ("LargeSamples", "largeSamples")):
                row[target] += sample[source]
            row["minimumObjectSize"] = min(row["minimumObjectSize"] or sample["MinimumObjectSize"], sample["MinimumObjectSize"])
            row["maximumObjectSize"] = max(row["maximumObjectSize"], sample["MaximumObjectSize"])
        record["types"] = sorted(({"type": kind, **value} for kind, value in types.items()),
            key=lambda row: row["estimatedBytes"], reverse=True)
        record["sampledEstimatedBytes"] = sum(row["EstimatedBytes"] for row in report["Samples"])
        record["eventsLost"] = report["EventsLost"]
        record["missingStackSamples"] = report["MissingStackSamples"]
        record["sampledObjectAllocationEvents"] = report.get("SampledObjectAllocationEvents")
        record["missingStacks"] = report.get("MissingStacks", [])
        record["gcReasons"] = dict(Counter(f"G{row['Generation']}/{row['Reason']}/{row['Type']}" for row in report["Collections"]))
        record["traceSha256"] = hashlib.sha256(trace.read_bytes()).hexdigest()
        incomplete = bool(report["EventsLost"] or report["MissingStackSamples"])
        if incomplete and not retain_incomplete:
            raise ValueError("The diagnostic capture lost events or allocation stacks; inspect its retained evidence.")
        record["status"] = "incomplete" if incomplete else "passed"
        print(f"{record['status'].upper()}: {folder.name}; allocation samples={report['AllocationSamples']}; "
            f"lost={report['EventsLost']}; missing stacks={report['MissingStackSamples']}", flush=True)
    except BaseException as error:
        record.update(status="failed", error=str(error))
        raise
    finally:
        cleanup_errors = []
        for process in reversed(processes):
            try:
                process.close()
            except Exception as error:
                cleanup_errors.append(str(error))
        record["finishedUtc"] = datetime.now(timezone.utc).isoformat()
        if cleanup_errors:
            record.update(status="failed", cleanupErrors=cleanup_errors)
        (folder / "manifest.json").write_text(json.dumps(record, ensure_ascii=False, indent=2), encoding="utf-8")
        if cleanup_errors and sys.exc_info()[0] is None:
            raise RuntimeError("A diagnostic process could not be cleaned up: " + "; ".join(cleanup_errors))
    return record


def main():
    """复用完整测量包而不重建业务库，逐进程串行采样并冻结工具和运行包摘要。"""
    parser = argparse.ArgumentParser(description="Capture allocation types and managed call stacks from a frozen JIT transport benchmark.")
    parser.add_argument("--manifest", type=Path, required=True, help="Manifest of a successful frozen transport comparison.")
    parser.add_argument("--probe", type=Path, required=True, help="Built AllocationProbe.dll.")
    parser.add_argument("--workload", choices=WORKLOADS, required=True)
    parser.add_argument("--batch", choices=("1", "100", "1000"), default="1000")
    parser.add_argument("--role", choices=("client", "server", "all"), default="client")
    parser.add_argument("--owner", action="append", required=True, help="Runtime owner to profile; repeat for each comparison side.")
    parser.add_argument("--operations", type=int, default=1000)
    parser.add_argument("--security-policy", choices=("None", *RSA_POLICIES), default="None")
    parser.add_argument("--security-mode", choices=("None", *SECURITY_MODES), default="None")
    parser.add_argument("--retain-incomplete", action="store_true",
        help="Continue other windows after missing events or stacks; retain incomplete status and all evidence.")
    args = parser.parse_args()
    if os.name != "nt" or not 1000 <= args.operations <= 100000:
        parser.error("Use Windows and 1000 to 100000 operations.")
    origin_path = args.manifest.resolve()
    origin_bytes = origin_path.read_bytes()
    origin = json.loads(origin_bytes)
    security = security_cases(args.security_policy, args.security_mode)[0]
    if security not in origin.get("securityContract", security_cases("None", "None")):
        parser.error("The requested security mode is missing from the measured transport contract.")
    if origin["status"] != "passed" or origin.get("runtime", "Jit") != "Jit":
        parser.error("The source run must be a successful JIT comparison.")
    packages = origin.get("runtimeFiles") or origin.get("runtimeAfter")
    owners = list(dict.fromkeys(args.owner))
    if not packages or any(owner not in packages or owner == "probe" for owner in owners) or "official" not in packages:
        parser.error("Every selected owner and the official peer must have a frozen runtime map.")
    if not args.probe.is_file() or args.probe.name != "AllocationProbe.dll":
        parser.error("--probe must point to the built AllocationProbe.dll.")
    case = cases(args.workload, args.batch)[0]
    if str(case["batchSize"]) != args.batch:
        parser.error("The selected workload requires batch 1.")
    output = task_root() / "allocation-traces" / datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ-%f")
    output.mkdir(parents=True)
    record = {"status": "running", "diagnosticOnly": True, "originManifest": str(origin_path),
        "originManifestSha256": hashlib.sha256(origin_bytes).hexdigest(), "referenceCommit": origin["referenceCommit"],
        "contract": case, "security": security, "roles": ["client", "server"] if args.role == "all" else [args.role],
        "owners": owners, "operations": args.operations, "runs": [],
        "limitations": "AllocationTick weights are estimates; attached sampling may be biased by deterministic allocation order. Sampled object sizes are not total bytes/op. Reader-reported zero loss does not prove all allocations were captured."}
    print(output, flush=True)
    try:
        commands = {}
        for owner in dict.fromkeys([*owners, "official"]):
            runtime = origin_path.parent / "runtime" / owner
            if file_map(runtime) != packages[owner]:
                raise ValueError("A frozen runtime changed: " + owner)
            name = "ReferenceTransportHost" if owner == "official" else "CandidateTransportHost"
            destination = output / "runtime" / owner
            shutil.copytree(runtime, destination)
            if file_map(destination) != packages[owner]:
                raise ValueError("A runtime changed during copying: " + owner)
            commands[owner] = [shutil.which("dotnet"), "exec", str(destination / (name + ".dll"))]
        shutil.copytree(args.probe.resolve().parent, output / "runtime/probe")
        commands["probe"] = [shutil.which("dotnet"), "exec", str(output / "runtime/probe/AllocationProbe.dll")]
        record["runtimeBefore"] = {owner: file_map(output / "runtime" / owner) for owner in commands}
        environment = os.environ.copy()
        for variable, name in (("DOTNET_CLI_HOME", "cli-home"), ("TEMP", "temp"), ("TMP", "temp")):
            directory = output / name
            directory.mkdir(exist_ok=True)
            environment[variable] = str(directory)
        environment.update(DOTNET_ADD_GLOBAL_TOOLS_TO_PATH="false", DOTNET_gcServer="0", DOTNET_NOLOGO="true",
            DOTNET_CLI_TELEMETRY_OPTOUT="true")
        pki = origin_path.parent / "pki-template" if security["policy"] != "None" else None
        if pki is not None:
            for name in ("client.der", "server.der"):
                if hashlib.sha256((pki / name).read_bytes()).hexdigest() != origin["certificates"][name]["sha256"]:
                    raise ValueError("The application certificate fixture changed after measurement.")
        for role in record["roles"]:
            for owner in owners:
                record["runs"].append(profile(output, commands, environment, case, role, owner, args.operations,
                    retain_incomplete=args.retain_incomplete, pki_template=pki,
                    security=security if "securityContract" in origin else None))
        record["runtimeAfter"] = {owner: file_map(output / "runtime" / owner) for owner in commands}
        if record["runtimeBefore"] != record["runtimeAfter"] or origin_path.read_bytes() != origin_bytes:
            raise ValueError("The diagnostic inputs changed during capture.")
        record["status"] = "incomplete" if any(run["status"] == "incomplete" for run in record["runs"]) else "passed"
    except BaseException as error:
        record.update(status="failed", error=str(error))
        raise
    finally:
        (output / "manifest.json").write_text(json.dumps(record, ensure_ascii=False, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
