"""验证性能宿主结束时的完整输出、读取异常和剩余预算，不启动正式性能负载。"""

import os
from pathlib import Path
import queue
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import Mock

sys.dont_write_bytecode = True
PROJECT_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(PROJECT_ROOT / 'eng'))

from run_dotnet import task_root
from run_transport_benchmarks import BenchmarkProcess


class TransportProcessTests(unittest.TestCase):
    """收尾必须消费stdout终止标记和异常，合法线程退出可以使用整个现有截止时间。"""

    def setUp(self):
        """自有子进程与输出都放任务目录，清理不接触其它运行记录。"""
        scratch = task_root() / 'verification/transport-process-checks'
        scratch.mkdir(parents=True, exist_ok=True)
        self.temporary = tempfile.TemporaryDirectory(prefix='case-', dir=scratch)
        self.root = Path(self.temporary.name)
        self.processes = []

    def tearDown(self):
        """成功或失败都结束当前用例创建的宿主，再删除自己的临时目录。"""
        for process in self.processes:
            process.close()
        self.temporary.cleanup()

    def start(self, code):
        """真实Python子进程沿正式stdout读取线程输出结构化控制消息。"""
        process = BenchmarkProcess([sys.executable, '-B', '-u', '-c', code], self.root / 'host', os.environ.copy())
        self.processes.append(process)
        return process

    def test_complete_output_reaches_eof_before_success(self):
        """完整阶段和EOF均到达后返回真实退出状态与完整消息。"""
        process = self.start('print(\'TransportMeasurement: {"kind":"closed"}\', flush=True)')
        deadline = time.monotonic() + 10
        process.expect('closed', deadline)
        result = process.finish(['closed'], deadline)
        self.assertEqual(result['exitCode'], 0)
        self.assertEqual(result['messages'], [{'kind': 'closed'}])
        self.assertFalse(process.reader.is_alive())

    def test_reader_failure_after_last_phase_is_not_success(self):
        """阶段结束之后出现损坏JSON仍须传播错误，不能仅检查已收到的合法消息。"""
        process = self.start('print(\'TransportMeasurement: {"kind":"closed"}\', flush=True); '
                             'print("TransportMeasurement: {invalid", flush=True)')
        deadline = time.monotonic() + 10
        process.expect('closed', deadline)
        with self.assertRaises(ValueError):
            process.finish(['closed'], deadline)

    def test_remaining_deadline_allows_reader_beyond_five_seconds(self):
        """确定性模拟已退出宿主的慢日志收尾，六秒需求不得被无关五秒上限截断。"""
        process = object.__new__(BenchmarkProcess)
        process.folder = self.root
        process.process = Mock()
        process.process.wait.return_value = 0
        process.process.pid = 123
        process.command = ['owned-host']
        process.messages = [{'kind': 'closed'}]
        process.inbox = queue.Queue()
        process.inbox.put(None)
        process.reader = Mock(spec=threading.Thread)
        process.reader.is_alive.return_value = True

        def complete_reader(timeout):
            """仅在分配到合法剩余预算时模拟读取线程完成，不引入真实等待。"""
            process.reader.is_alive.return_value = timeout < 6

        process.reader.join.side_effect = complete_reader
        result = process.finish(['closed'], time.monotonic() + 10)
        self.assertEqual(result['exitCode'], 0)
        self.assertEqual(result['messages'], [{'kind': 'closed'}])

    def test_extra_control_message_after_last_phase_is_rejected(self):
        """完整消息之后的额外阶段不是日志噪声，必须拒绝成功判定。"""
        process = self.start('print(\'TransportMeasurement: {"kind":"closed"}\', flush=True); '
                             'print(\'TransportMeasurement: {"kind":"extra"}\', flush=True)')
        deadline = time.monotonic() + 10
        process.expect('closed', deadline)
        with self.assertRaises(ValueError):
            process.finish(['closed'], deadline)

    def test_early_exit_cannot_become_a_ready_process(self):
        """宿主在业务就绪前退出时必须失败，不能把进程零退出码当成业务完成。"""
        process = self.start('pass')
        with self.assertRaisesRegex(ValueError, 'Expected transport phase ready'):
            process.expect('ready', time.monotonic() + 10)

    def test_nonzero_exit_after_complete_phases_is_rejected(self):
        """宿主报告最后阶段后仍可能关闭失败，阶段齐全不能覆盖非零退出码。"""
        process = self.start('import sys; print(\'TransportMeasurement: {"kind":"closed"}\', flush=True); sys.exit(7)')
        deadline = time.monotonic() + 10
        process.expect('closed', deadline)
        with self.assertRaisesRegex(ValueError, 'exit=7'):
            process.finish(['closed'], deadline)


if __name__ == '__main__':
    unittest.main()
