"""验证分配报告保留所有栈，并拒绝错误进程、损坏样本和无效采集。"""

from copy import deepcopy
import hashlib
import json
from pathlib import Path
import sys
import tempfile
import unittest

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "eng"))

from report_transport_allocations import read_capture, render, summarize
from run_dotnet import task_root


class AllocationReportTests(unittest.TestCase):
    """报告的诊断口径独立于正式分配，错误身份和采样缺失不得静默通过。"""

    def setUp(self):
        """使用自己的短小采集夹具，避免修改真实诊断文件或启动被测宿主。"""
        scratch = task_root() / "verification/allocation-report"
        scratch.mkdir(parents=True, exist_ok=True)
        self.temporary = tempfile.TemporaryDirectory(prefix="case-", dir=scratch)
        self.root = Path(self.temporary.name)
        self.capture = self.root / "client-Read-1-candidate"
        self.capture.mkdir()
        self.trace = self.capture / "allocations.nettrace"
        self.trace.write_bytes(b"owned diagnostic fixture")
        self.sample = {"Type": "System.Byte[]", "Stack": ["Product.Encode", "Client.Read"],
            "EstimatedBytes": 100000, "Samples": 2, "SampledObjectBytes": 80,
            "MinimumObjectSize": 32, "MaximumObjectSize": 48,
            "EstimatedLargeObjectBytes": 0, "LargeSamples": 0}
        self.report = {"ProcessId": 123, "Source": str(self.trace), "EventsLost": 0,
            "EventCount": 10, "AllocationSamples": 3, "MissingStackSamples": 0,
            "Collections": [], "Samples": [self.sample, {**self.sample, "Type": "System.String",
                "Stack": ["Product.Decode", "Client.Read"], "EstimatedBytes": 200000,
                "Samples": 1, "SampledObjectBytes": 56, "MinimumObjectSize": 56, "MaximumObjectSize": 56}]}
        self.run = {"status": "passed", "role": "client", "owner": "candidate", "workload": "Read",
            "batchSize": 1, "operations": 1000, "profiledPid": 123, "profiledCommand": ["owned-host"],
            "measurementStartUtc": "2026-01-01T00:00:00Z", "measurementEndUtc": "2026-01-01T00:00:01Z",
            "eventsLost": 0, "missingStackSamples": 0, "sampledEstimatedBytes": 300000,
            "traceSha256": hashlib.sha256(self.trace.read_bytes()).hexdigest()}
        self.manifest = {"status": "passed", "diagnosticOnly": True, "runs": [self.run]}
        self.write_fixture()

    def tearDown(self):
        """只清理本例临时文件，不接触其他运行的证据。"""
        self.temporary.cleanup()

    def write_fixture(self):
        """将变更后的原始报告与采集清单分别保存，测试实际文件读取边界。"""
        (self.capture / "allocations.json").write_text(json.dumps(self.report), encoding="utf-8")
        (self.root / "manifest.json").write_text(json.dumps(self.manifest), encoding="utf-8")

    def test_weights_and_object_sizes_are_separate_and_all_stacks_are_preserved(self):
        """权重不能充当对象大小，摘要截取不影响JSON中的全部分配调用栈。"""
        report = summarize(self.root / "manifest.json")
        capture = report["captures"][0]
        self.assertEqual(capture["allocationSamples"], 3)
        self.assertEqual(capture["types"][0]["type"], "System.String")
        self.assertEqual(capture["types"][1]["sampledObjectBytes"], 80)
        self.assertEqual(capture["types"][1]["estimatedBytes"], 100000)
        self.assertEqual([row["Stack"] for row in capture["stacks"]],
            [["Product.Decode", "Client.Read"], ["Product.Encode", "Client.Read"]])
        text = render(report, 1)
        self.assertIn("Product.Decode\nClient.Read", text)
        self.assertNotIn("Product.Encode", text)
        self.assertEqual(len(capture["stacks"]), 2)

    def test_changed_trace_and_wrong_process_are_rejected(self):
        """旧报告不能套到另一进程或已被改写的原始跟踪上。"""
        wrong = deepcopy(self.run)
        wrong["profiledPid"] += 1
        with self.assertRaises(ValueError):
            read_capture(self.root, wrong)
        self.trace.write_bytes(b"changed diagnostic fixture")
        with self.assertRaises(ValueError):
            read_capture(self.root, self.run)

    def test_gc_history_preserves_generation_evidence_separately_from_allocation_weights(self):
        """报告完整保留GC堆事件，存活量按逐代对象大小计算，不能以分配权重代替。"""
        self.report["HeapHistory"] = [{"TimeMilliseconds": 12.5, "ProcessId": 123, "HeapIndex": 0,
            "Version": 3, "VersionRecognized": True, "CondemnReasons": 8, "ExtendedCondemnReasons": 10272,
            "Reasons": [{"Name": "Alloc_Exceeded", "Value": 2}], "CompactMechanisms": "compact_high_frag",
            "Generations": [{"Name": "Gen0", "SizeBefore": 1000, "SizeAfter": 0, "LiveAfter": 0,
                "Fragmentation": 0, "Budget": 1000, "PromotedIn": 0, "PromotedOut": 30},
                {"Name": "Gen1", "SizeBefore": 10, "SizeAfter": 42, "LiveAfter": 40,
                 "Fragmentation": 2, "Budget": 500, "PromotedIn": 30, "PromotedOut": 0}]}]
        self.report["HeapStatistics"] = [{"TimeMilliseconds": 12.6, "ProcessId": 123, "HighestPromotedGeneration": 2,
            "GenerationSizes": [0, 42, 100, 0, 0], "PromotedBytes": [30, 0, 100, 0, 0],
            "FinalizationPromotedBytes": 0, "FinalizationPromotedCount": 0, "PinnedObjectCount": 0}]
        self.report["GlobalHistory"] = [{"TimeMilliseconds": 12.4, "ProcessId": 123, "Generation": 2,
            "HeapCount": 1, "YoungestDesiredBytes": 1000, "Reason": "AllocSmall", "Mechanisms": "Compaction",
            "PauseMode": "Batch", "MemoryPressure": 60}]
        self.write_fixture()
        report = summarize(self.root / "manifest.json")
        capture = report["captures"][0]
        for raw, field in [("HeapHistory", "heapHistory"), ("HeapStatistics", "heapStatistics"), ("GlobalHistory", "globalHistory")]:
            self.assertEqual(capture[field], self.report[raw])
        self.assertEqual(capture["estimatedBytes"], 300000)
        self.assertIn("| 12.500 | 0 | 3 | Alloc_Exceeded=2 | 40 | 2 |", render(report, 1))

    def test_unknown_gc_event_version_does_not_claim_zero_live_heap(self):
        """未识别事件仍可查看原位域，缺少代数据不能被渲染为零存活。"""
        self.report["HeapHistory"] = [{"TimeMilliseconds": 20.0, "ProcessId": 123, "HeapIndex": 0,
            "Version": 99, "VersionRecognized": False, "CondemnReasons": 8, "ExtendedCondemnReasons": 10272,
            "Reasons": [], "CompactMechanisms": "unknown", "Generations": []}]
        self.write_fixture()
        report = summarize(self.root / "manifest.json")
        self.assertEqual(report["captures"][0]["heapHistory"][0]["CondemnReasons"], 8)
        self.assertIn("| 20.000 | 0 | 99（未识别） | 保留原位域 | 未知 | 未知 |", render(report, 1))

    def test_lost_events_missing_stacks_and_inconsistent_totals_are_rejected(self):
        """真实采集的丢失、空栈或计数冲突不能被类型汇总掩盖。"""
        original = deepcopy(self.report)
        mutations = (("EventsLost", 1), ("MissingStackSamples", 1), ("AllocationSamples", 4),
            ("Source", str(self.root / "another.nettrace")))
        for name, value in mutations:
            with self.subTest(field=name):
                self.report = {**deepcopy(original), name: value}
                self.write_fixture()
                with self.assertRaises(ValueError):
                    read_capture(self.root, self.run)
        self.report = deepcopy(original)
        self.report["Samples"][0]["Stack"] = []
        self.write_fixture()
        with self.assertRaises(ValueError):
            read_capture(self.root, self.run)

    def test_failed_and_duplicate_captures_do_not_produce_successful_report(self):
        """同一窗口重复登记或未完成的采集保持失败，不冒充独立对照。"""
        self.manifest["status"] = "failed"
        self.write_fixture()
        with self.assertRaises(ValueError):
            summarize(self.root / "manifest.json")
        self.manifest["status"] = "passed"
        self.manifest["runs"].append(deepcopy(self.run))
        self.write_fixture()
        with self.assertRaises(ValueError):
            summarize(self.root / "manifest.json")


if __name__ == "__main__":
    unittest.main()
