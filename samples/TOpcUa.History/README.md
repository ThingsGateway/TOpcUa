# 持久历史示例

先启动独立进程，通过真实 TCP 写入文件历史并核对结果；退出后启动第二个全新进程，重新打开日志并通过 TCP 检查全部原始页、修改记录、插值、TimeAverage2、AnnotationCount、注释来源／创建时间，以及事件筛选分页和替换前的事件正文。

在项目根目录执行：

```powershell
python eng/verify.py samples --sample History
```

验证器在 net10.0 上执行 JIT 示例，为日志、端口和文件分配独立目录。写入、读取两个进程均正常退出后结束。

手工运行可指定路径和空闲端点，先 write 再 read；write 使用尚未包含示例时间点的新档案：

```powershell
python eng/run_dotnet.py run --project samples/TOpcUa.History -c Release -f net10.0 -- write D:/history-example/history.bin opc.tcp://127.0.0.1:48492/history
python eng/run_dotnet.py run --project samples/TOpcUa.History -c Release -f net10.0 -- read D:/history-example/history.bin opc.tcp://127.0.0.1:48492/history
```

宿主显式传入命名空间顺序并配置 `UaFileHistoryStore`，在客户端和服务器退出后释放文件。工作流复用 [SampleHistory](../TOpcUa.Validation/SampleHistory.cs)，provider 和分页所有权见[历史用法](https://common.thingsgateway.cn/docs/opcua/history/)。
