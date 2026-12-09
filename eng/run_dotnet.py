"""在任务专属目录内运行 .NET，隔离缓存、临时文件及全部构建输出。"""

import os
from pathlib import Path
import shutil
import subprocess
import sys


def task_root():
    """按工作区磁盘预算选择任务目录，也允许外部消费宿主显式指定自己的隔离根。"""
    override = os.environ.get("OPCUA_TASK_ROOT")
    if override:
        return Path(override).resolve()
    root = Path(__file__).resolve().parents[1]
    if root.drive.upper() == "E:" and shutil.disk_usage(root.anchor).free < 10 * 1024**3:
        return Path("D:/.codex-temp/tgall-src/opcua")
    return root.parent / ".codex-temp" / "opcua"


def run_dotnet():
    """隔离子进程环境和测试筛选默认设置，返回真实退出状态。"""
    root = Path(__file__).resolve().parents[1]
    scratch = task_root()
    environment = os.environ.copy()
    environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false"
    environment["DOTNET_CLI_HOME"] = str(scratch / "cli-home")
    environment["DOTNET_NOLOGO"] = "true"
    environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "true"
    # 源生成基准的子构建从环境继承任务根目录，仍保持进程级隔离。
    environment["OPCUA_ARTIFACTS"] = str(scratch / "artifacts")
    environment["OPCUA_RESTORE_FALLBACK"] = str(Path.home() / ".nuget" / "packages")
    environment["OPCUA_BENCHMARK_HOST_TARGETS"] = str(root / "benchmarks" / "reference" / "BenchmarkHost.targets")
    for variable, directory in [("TEMP", "temp"), ("TMP", "temp"), ("NUGET_HTTP_CACHE_PATH", "http-cache"), ("NUGET_PACKAGES", "packages")]:
        location = scratch / directory
        location.mkdir(parents=True, exist_ok=True)
        environment[variable] = str(location)
    arguments = sys.argv[1:]
    if arguments and arguments[0] == "vstest":
        # 直接测试 DLL 时不会读取项目属性，沿用与 IDE 相同的 NUnit 筛选配置。
        has_settings = any(argument.lower() in {"--settings", "/settings"}
            or argument.lower().startswith(("--settings:", "/settings:")) for argument in arguments)
        if not has_settings:
            separator = arguments.index("--") if "--" in arguments else len(arguments)
            arguments[separator:separator] = ["--Settings:" + str(root / "eng" / "NUnit.runsettings")]
    if arguments and arguments[0] in {"build", "test", "publish", "pack", "restore", "msbuild", "run"}:
        separator = arguments.index("--") if "--" in arguments else len(arguments)
        build_arguments = [f"-p:OpcUaArtifacts={scratch / 'artifacts'}", f"-p:RestoreFallbackFolders={environment['OPCUA_RESTORE_FALLBACK']}"]
        if not any(argument.lower().startswith(("-bl", "/bl")) for argument in arguments):
            build_arguments.append(f"-bl:{scratch / 'logs' / '{}.binlog'}")
        arguments[separator:separator] = build_arguments
        (scratch / "logs").mkdir(parents=True, exist_ok=True)
    dotnet = shutil.which("dotnet")
    if dotnet is None:
        raise RuntimeError("The .NET SDK executable was not found on PATH.")
    return subprocess.call([dotnet, *arguments], cwd=root, env=environment)


if __name__ == "__main__":
    raise SystemExit(run_dotnet())
