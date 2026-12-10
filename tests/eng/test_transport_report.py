"""验证报告拒绝不完整采样和无效回收堆，避免失败方向被统计为成功性能。"""

from copy import deepcopy
from pathlib import Path
import json
import sys
import tempfile
import unittest

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "eng"))

from report_transport_benchmarks import comparison, metrics, report
from run_dotnet import task_root


class TransportReportTests(unittest.TestCase):
    """通过正式报告入口校验采样完整性和不同内存指标的语义。"""

    def snapshot(self, allocated=1000):
        """提供可验证的完整GC信息，特意区分存活堆和托管估计。"""
        return {"allocatedBytes": allocated, "cpuTicks": allocated * 10,
                "gen0Collections": 2, "gen1Collections": 1, "gen2Collections": 1,
                "managedBytes": 180, "heapCommittedBytes": 300,
                "privateBytes": 600, "workingSetBytes": 500, "peakWorkingSetBytes": 700,
                "lastGcIndex": 1, "lastGcLiveBytes": 120,
                "lastGcHeapSizeBytes": 150, "lastGcFragmentedBytes": 30}

    def sample(self):
        """构造同一方向的两次真实操作样本形状，所有结果均完整且具有可核对身份。"""
        before = self.snapshot()
        after = self.snapshot(1400)
        after["gen0Collections"] = 3
        return {"status": "passed", "identity": "Read-1-r1-candidate-client-official-server",
                "workload": "Read", "batchSize": 1, "repetition": 1,
                "client": "candidate", "server": "official", "runtime": "Jit",
                "serverStartupSeconds": 1, "clientSetupAndWarmupSeconds": 2,
                "result": {"requestedOperations": 2, "attemptedOperations": 2,
                           "successfulOperations": 2, "failure": None,
                           "latencyTicks": [10, 20], "timestampFrequency": 1000,
                           "elapsedTicks": 40, "before": before, "after": after,
                           "afterCollection": self.snapshot(1400)},
                "externalMemory": {"samples": [{"client": {"privateBytes": 650, "workingSetBytes": 550},
                                                   "server": {"privateBytes": 680, "workingSetBytes": 580}}]},
                "clientProcess": {"messages": [{"kind": "client-closed", "snapshot": self.snapshot(1400)}]},
                "serverProcess": {"messages": [{"kind": "server-begin", "snapshot": before},
                                                 {"kind": "server-end", "snapshot": after, "afterCollection": self.snapshot(1400)},
                                                 {"kind": "server-closed", "snapshot": self.snapshot(1400)}]}}

    def test_memory_metrics_do_not_mix_allocations_live_heap_or_process_memory(self):
        """累计分配按次数求差，存活堆使用GC堆减碎片，其它进程指标独立保留。"""
        output = metrics(self.sample())
        client = output["clientProcess"]
        self.assertEqual(client["allocatedBytesPerOperation"], 200)
        self.assertEqual(client["managedAfterCollectionBytes"], 120)
        self.assertEqual(client["managedAfterCollectionEstimateBytes"], 180)
        self.assertEqual(client["privateAfterCollectionBytes"], 600)
        self.assertEqual(client["sampledWindowPeakPrivateBytes"], 650)
        self.assertEqual(client["collectionsPer1000Operations"], [500, 0, 0])
        self.assertEqual(output["operationsPerSecond"], 50)
        self.assertEqual(output["p99Milliseconds"], 20)

    def test_incomplete_or_failed_directions_are_not_reported(self):
        """一次失败、漏掉一次操作或缺失采样都会破坏完整方向合同。"""
        for field, value in [("failure", "failed"), ("successfulOperations", 1),
                             ("attemptedOperations", 1), ("latencyTicks", [10])]:
            with self.subTest(field=field):
                row = self.sample()
                row["result"][field] = value
                with self.assertRaises(ValueError):
                    metrics(row)
        row = self.sample()
        row["externalMemory"]["samples"] = []
        with self.assertRaises(ValueError):
            metrics(row)

    def test_combined_peaks_use_the_same_sample_for_both_processes(self):
        """两端内存峰值错开时按同一采样点求和，逐端报告仍保留各自峰值。"""
        raw = self.sample()
        raw["externalMemory"]["samples"] = [
            {"client": {"privateBytes": 800, "workingSetBytes": 40},
             "server": {"privateBytes": 200, "workingSetBytes": 360}},
            {"client": {"privateBytes": 100, "workingSetBytes": 300},
             "server": {"privateBytes": 600, "workingSetBytes": 250}}]
        candidate = metrics(dict(raw, client="candidate", server="candidate"))
        raw["externalMemory"]["samples"] = [
            {"client": {"privateBytes": 1200, "workingSetBytes": 600},
             "server": {"privateBytes": 800, "workingSetBytes": 500}}]
        official = metrics(dict(raw, client="official", server="official"))
        paired = comparison([candidate, official], "Client + Server", ("official", "official"),
                            ("candidate", "candidate"), ["client", "server"])
        self.assertEqual(candidate["clientProcess"]["sampledWindowPeakPrivateBytes"], 800)
        self.assertEqual(candidate["serverProcess"]["sampledWindowPeakPrivateBytes"], 600)
        self.assertEqual(paired["median"]["sampledWindowPeakPrivateBytesRatio"], 1000 / 2000)
        self.assertEqual(paired["median"]["sampledWindowPeakWorkingSetBytesRatio"], 550 / 1100)

    def test_collected_heap_requires_real_gc_and_consistent_fragmentation(self):
        """缺少GC编号或堆与碎片不一致时拒绝存活堆对比，不能退回另一口径。"""
        for field, value in [("lastGcIndex", 0), ("lastGcLiveBytes", 0),
                             ("lastGcFragmentedBytes", -1), ("lastGcHeapSizeBytes", 151)]:
            with self.subTest(field=field):
                row = self.sample()
                row["result"]["afterCollection"][field] = value
                with self.assertRaises(ValueError):
                    metrics(row)

    def test_duplicate_direction_cannot_replace_missing_opposite_direction(self):
        """方向数量相同但身份重复时不能生成完整报告。"""
        with tempfile.TemporaryDirectory(prefix="report-contract-", dir=task_root()) as directory:
            root = Path(directory)
            row = self.sample()
            manifest = {"status": "passed", "sourceStable": True, "runtimeStable": True,
                        "contract": [{"workload": "Read", "batchSize": 1}], "repetitions": 1,
                        "directions": [["candidate", "official"], ["official", "official"]],
                        "runs": [row, deepcopy(row)]}
            (root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
            with self.assertRaises(ValueError):
                report(root, root / "report.md")
            self.assertFalse((root / "report.md").exists())

    def test_acceptance_requires_five_repetitions_and_rejects_one_regression(self):
        """四轮只能记录观察；五轮中任一超限不能被更好的中位数覆盖。"""
        rows = []
        for repetition in range(1, 6):
            for client in ["official", "candidate"]:
                row = metrics(self.sample())
                row.update(client=client, repetition=repetition, identity=f"{client}-{repetition}")
                row["clientProcess"]["allocatedBytesPerOperation"] = 200 if client == "official" else 80
                rows.append(row)
        arguments = ("Client / official Server", ("official", "official"), ("candidate", "official"), ["client"])
        short = comparison(rows[:-2], *arguments)
        self.assertEqual(short["memoryAcceptance"]["allocatedBytesRatio"], "insufficient-repetitions")
        complete = comparison(rows, *arguments)
        self.assertEqual(complete["memoryAcceptance"]["allocatedBytesRatio"], "met")
        rows[-1]["clientProcess"]["allocatedBytesPerOperation"] = 120
        regression = comparison(rows, *arguments)
        self.assertEqual(regression["median"]["allocatedBytesRatio"], 0.4)
        self.assertEqual(regression["observations"][-1]["allocatedBytesRatio"], 0.6)
        self.assertEqual(regression["memoryAcceptance"]["allocatedBytesRatio"], "target-not-met")

    def test_zero_baseline_allocation_is_not_reported_as_below_half(self):
        """双方零分配没有可定义的比值，不能把零除零当成满足百分比目标。"""
        rows = []
        for client in ["official", "candidate"]:
            row = metrics(self.sample())
            row.update(client=client, identity=client)
            row["clientProcess"]["allocatedBytesPerOperation"] = 0
            rows.append(row)
        result = comparison(rows, "Client / official Server", ("official", "official"), ("candidate", "official"), ["client"])
        self.assertIsNone(result["median"]["allocatedBytesRatio"])
        self.assertFalse(result["memoryBelowHalfEveryRepetition"]["allocatedBytesRatio"])
        self.assertEqual(result["memoryAcceptance"]["allocatedBytesRatio"], "target-not-met")

    def test_unaligned_diagnostics_never_produce_memory_acceptance(self):
        """旧记录缺少两端诊断配置的协议校验时保留数值，但不能标记为性能验收通过。"""
        with tempfile.TemporaryDirectory(prefix="report-alignment-", dir=task_root()) as directory:
            root = Path(directory)
            directions = [("candidate", "candidate"), ("official", "official"),
                          ("candidate", "official"), ("official", "candidate")]
            rows = []
            for client, server in directions:
                row = self.sample()
                row.update(client=client, server=server, identity=f"{client}-{server}")
                rows.append(row)
            manifest = {"status": "passed", "sourceStable": True, "runtimeStable": True,
                        "scope": "TCP test", "runtime": "Jit", "referenceCommit": "test-reference",
                        "contract": [{"workload": "Read", "batchSize": 1}], "repetitions": 1,
                        "directions": directions, "runs": rows}
            (root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
            report(root, root / "report.md")
            result = json.loads((root / "report.json").read_text(encoding="utf-8"))
            self.assertFalse(result["configurationAligned"])
            for pair in result["comparisons"]:
                self.assertTrue(all(value == "configuration-not-aligned" for value in pair["memoryAcceptance"].values()))


if __name__ == "__main__":
    unittest.main()
