# 高分配负载入口

将 `TGateway.OpcUa.AllocationLauncher` 设为启动项目，选择 **Release**，按 **Ctrl+F5**。项目已加入 `TAll.slnx` 和 `TGateway.OpcUa.slnx`。

该入口只提供高于官方的待优化负载。不会运行官方实现、BenchmarkDotNet、内置 GC 统计或主动 GC；性能数据由 dotMemory 等外部分析器采集。

1. 输入编号，等待 `READY`。
2. 用 dotMemory 附加显示的 PID，按回车开始采集。
3. 再次回车停止，释放当前场景并返回菜单。切换场景时 PID 不变。

批量运行：输入 `b`，范围输入 `all` 或 `1-10`，再输入每项运行次数。附加分析器后按回车开始；回车可取消整批。`/关键字` 用于筛选，`--list` 输出编号清单。

TCP 条目使用 `None` 通道，本库客户端与服务器通过真实回环连接运行在同一进程。分析这些条目时，可按 `CandidateClient`、`UaClient` 与 `UaServer` 调用栈区分两端分配。每次操作均保留原负载的结果校验。

分析完成后，反馈场景编号、分配类型以及包含调用栈的 dotMemory 快照即可。
