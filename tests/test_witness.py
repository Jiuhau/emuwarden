import json
import os
import subprocess
import sys
import threading
import unittest
import uuid
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "emuwarden_mcp"))

if os.name == "nt":
    import ctypes as ct

    import witness


def birth_of(pid):
    kernel, _ = witness._apis()
    handle = kernel.OpenProcess(0x1000, False, pid)
    try:
        times = [ct.c_uint64() for _ in range(4)]
        assert kernel.GetProcessTimes(handle, *map(ct.byref, times))
        return times[0].value
    finally:
        kernel.CloseHandle(handle)


@unittest.skipUnless(os.name == "nt", "只在 Windows 上读进程环境")
class WitnessTest(unittest.TestCase):
    def child(self, **env):
        clean = {k: v for k, v in os.environ.items() if k.upper() != "AGENT_TASK_ID"}
        process = subprocess.Popen(
            [sys.executable, "-I", "-c", "print('up', flush=True); input()"],
            env={**clean, **env}, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
        )
        self.addCleanup(process.communicate, b"\n", 10)
        process.stdout.readline()
        return {"pid": process.pid, "birth": str(birth_of(process.pid))}

    def test_only_the_same_task_matches(self):
        shell = self.child(AGENT_TASK_ID="task-a")
        self.assertEqual({"match": True}, witness.answer(shell, "task-a"))
        self.assertEqual({"match": False}, witness.answer(shell, "task-b"))
        self.assertEqual({"match": False}, witness.answer(shell, ""))

    def test_reused_pid_and_missing_variable_do_not_match(self):
        shell = self.child(AGENT_TASK_ID="task-a")
        self.assertEqual({"match": False}, witness.answer({**shell, "birth": "1"}, "task-a"))
        self.assertEqual({"match": False}, witness.answer(self.child(), "task-a"))
        self.assertIsNone(witness.task_of(4, 1))

    def test_starts_only_inside_a_background_task(self):
        with mock.patch.object(threading, "Thread") as thread:
            with mock.patch.dict(os.environ, {"AGENT_TASK_ID": ""}):
                witness.start()
            thread.assert_not_called()
            with mock.patch.dict(os.environ, {"AGENT_TASK_ID": "task-a"}):
                witness.start()
            self.assertEqual(("task-a",), thread.call_args.kwargs["args"])
            self.assertTrue(thread.call_args.kwargs["daemon"])

    def test_answers_over_the_pipe_and_does_not_hold_the_process_open(self):
        from multiprocessing.connection import Listener

        shell = self.child(AGENT_TASK_ID="task-a")
        address = rf"\\.\pipe\emuwarden-test-witness-{uuid.uuid4().hex}"
        script = (
            "import sys, threading; sys.path.insert(0, sys.argv[1]); import witness\n"
            "threading.Thread(target=witness.serve, args=('task-a', sys.argv[2], lambda *a: None), daemon=True).start()\n"
            "input()\n"
        )
        with Listener(address) as listener:
            process = subprocess.Popen(
                [sys.executable, "-B", "-c", script, str(Path(witness.__file__).parent), address], stdin=subprocess.PIPE)
            self.addCleanup(process.kill)
            with listener.accept() as connection:
                self.assertEqual({"op": "witness"}, json.loads(connection.recv_bytes()))
                connection.send_bytes(b'{"ok":true,"state":"witnessing"}\n')
                connection.send_bytes((json.dumps(shell) + "\n").encode())
                self.assertEqual({"match": True}, json.loads(connection.recv_bytes()))
                process.communicate(b"\n", 10)  # 线程还卡在读管道上
                self.assertEqual(0, process.returncode)


if __name__ == "__main__":
    unittest.main()
