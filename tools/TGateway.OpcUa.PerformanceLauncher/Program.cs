using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TGateway.OpcUa.PerformanceLauncher;

/// <summary>在一个固定进程内选择、准备和运行负载，单项与批量共用资源退场路径。</summary>
internal static class Program
{
    /// <summary>分页只影响显示，编号始终对应完整生成目录。</summary>
    private const int PageSize = 30;

    /// <summary>初始化超时限制连接等待；操作次数只统计正式运行阶段。</summary>
    private static readonly TimeSpan PreparationTimeout = TimeSpan.FromMinutes(2);

    /// <summary>全部交互共用一个后台输入线程，避免场景切换后存在遗留读取者。</summary>
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            var cases = ProfileCatalog.Create();
            if (args is ["--list"])
            {
                for (var index = 0; index < cases.Count; index++) Console.WriteLine($"{index + 1}\t{cases[index]}");
                return 0;
            }
            var output = args switch
            {
                [] => Path.Combine(AppContext.BaseDirectory, "profiles"),
                ["--output", var path] => Path.GetFullPath(path),
                _ => throw new ArgumentException("Use --list or --output <directory>.")
            };
            var input = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
            var inputThread = new Thread(() => ReadInput(input.Writer)) { IsBackground = true, Name = "Profile console input" };
            inputThread.Start();
            using var shutdown = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, eventArgs) => { eventArgs.Cancel = true; shutdown.Cancel(); };
            Console.CancelKeyPress += cancel;
            try { await MenuAsync(cases, input.Reader, output, shutdown.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            finally { Console.CancelKeyPress -= cancel; }
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    /// <summary>控制台阻塞读取只在专用线程中发生，不占用网络回调的线程池线程。</summary>
    private static void ReadInput(ChannelWriter<string> writer)
    {
        try
        {
            while (Console.ReadLine() is { } line)
                if (!writer.TryWrite(line)) break;
            writer.TryComplete();
        }
        catch (Exception exception) { writer.TryComplete(exception); }
    }

    /// <summary>支持单个编号及全目录、当前筛选、编号范围的固定次数批量。</summary>
    private static async Task MenuAsync(List<ProfileCase> cases, ChannelReader<string> input, string output, CancellationToken cancellationToken)
    {
        Console.WriteLine($"OPC UA 性能负载 | PID={Environment.ProcessId} | .NET={Environment.Version}");
        Console.WriteLine($"本库负载：微基准 {cases.Count(static item => !item.IsTransport)} 项，TCP {cases.Count(static item => item.IsTransport)} 项 × {ProfileCatalog.SecurityNames.Length} 种安全配置。");
        var filter = string.Empty;
        var page = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            ShowPage(cases, filter, ref page);
            var command = await ReadAsync(input, cancellationToken).ConfigureAwait(false);
            if (command == null || command == "0") return;
            if (command.StartsWith("/", StringComparison.Ordinal)) { filter = command[1..].Trim(); page = 0; continue; }
            if (command == "n") { page++; continue; }
            if (command == "p") { page = Math.Max(0, page - 1); continue; }
            var batch = command == "b";
            int[] selection;
            long? operations = null;
            if (batch)
            {
                Console.WriteLine("批量范围：all 全目录；filter 当前筛选；或编号范围（如 1-10）：");
                var scope = await ReadAsync(input, cancellationToken).ConfigureAwait(false);
                if (scope == null) return;
                selection = SelectBatch(cases, filter, scope);
                if (selection.Length == 0) { Console.WriteLine("范围无效或没有匹配场景。"); continue; }
                Console.WriteLine("输入每个场景的正式运行次数（正整数，不含预热，0 返回）：");
                var count = await ReadAsync(input, cancellationToken).ConfigureAwait(false);
                if (count == null) return;
                if (count == "0") continue;
                if (!long.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
                { Console.WriteLine("请输入有效的正整数次数。"); continue; }
                operations = parsed;
            }
            else if (int.TryParse(command, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= cases.Count)
                selection = new[] { number - 1 };
            else
            {
                Console.WriteLine("请输入有效场景编号、b 批量，或用 /关键字 搜索。");
                continue;
            }
            var security = 1;
            if (ProfileCatalog.SecurityNames.Length > 1 && selection.Any(index => cases[index].IsTransport))
            {
                for (var index = 0; index < ProfileCatalog.SecurityNames.Length; index++)
                    Console.WriteLine($"{index + 1}. {ProfileCatalog.SecurityNames[index]}");
                Console.WriteLine("输入安全配置编号（回车选择 1，批内 TCP 共用此配置，0 返回）：");
                var choice = await ReadAsync(input, cancellationToken).ConfigureAwait(false);
                if (choice == null) return;
                if (choice == "0") continue;
                if (choice.Length != 0 && (!int.TryParse(choice, out security) || security < 1 || security > ProfileCatalog.SecurityNames.Length))
                { Console.WriteLine("安全配置编号无效。"); continue; }
            }
            try
            {
                if (batch) await RunBatchAsync(cases, selection, operations!.Value, security, output, input, cancellationToken).ConfigureAwait(false);
                else await RunSelectedAsync(cases[selection[0]], security, output, null, input, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) { Console.Error.WriteLine(exception); }
            Console.WriteLine($"已释放场景资源，返回菜单。PID={Environment.ProcessId}");
        }
    }

    /// <summary>范围使用稳定原编号，空筛选与无匹配分别表示全目录和空集合。</summary>
    private static int[] SelectBatch(List<ProfileCase> cases, string filter, string scope)
    {
        if (scope == "all") return Enumerable.Range(0, cases.Count).ToArray();
        if (scope == "filter") return Enumerable.Range(0, cases.Count)
            .Where(index => cases[index].ToString().Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        var range = scope.Split('-');
        if (range.Length != 2 || !int.TryParse(range[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first)
            || !int.TryParse(range[1], NumberStyles.None, CultureInfo.InvariantCulture, out var last)
            || first < 1 || last < first || last > cases.Count) return Array.Empty<int>();
        return Enumerable.Range(first - 1, last - first + 1).ToArray();
    }

    /// <summary>批次只确认一次；一个输入等待覆盖准备、运行及场景切换，取消后停止整批。</summary>
    private static async Task RunBatchAsync(List<ProfileCase> cases, int[] selection, long operations, int security, string output,
        ChannelReader<string> input, CancellationToken cancellationToken)
    {
        Console.WriteLine($"批量 {selection.Length} 项，每项 {operations} 次 | PID={Environment.ProcessId}。请附加分析器；回车开始，0 返回：");
        var command = await ReadAsync(input, cancellationToken).ConfigureAwait(false);
        if (command == null || command == "0") return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var pendingInput = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var cancel = CancelBatchAsync(input, stop, pendingInput.Token);
        var completed = 0;
        Console.WriteLine($"BATCH RUNNING | PID={Environment.ProcessId} | 回车取消整批。");
        try
        {
            foreach (var index in selection)
            {
                stop.Token.ThrowIfCancellationRequested();
                Console.WriteLine($"BATCH ITEM {completed + 1}/{selection.Length} | 编号={index + 1} | 次数={operations}");
                await RunSelectedAsync(cases[index], security, output, operations, input, stop.Token).ConfigureAwait(false);
                completed++;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
        finally
        {
            stop.Cancel();
            pendingInput.Cancel();
            try { await cancel.ConfigureAwait(false); }
            catch (OperationCanceledException) when (pendingInput.IsCancellationRequested) { }
            Console.WriteLine($"BATCH STOPPED | PID={Environment.ProcessId} | 已完成={completed}/{selection.Length}");
        }
    }

    /// <summary>批内任何输入或输入结束均取消整批，正常完成时由所有者撤销等待。</summary>
    private static async Task CancelBatchAsync(ChannelReader<string> input, CancellationTokenSource stop, CancellationToken cancellationToken)
    {
        await ReadAsync(input, cancellationToken).ConfigureAwait(false);
        stop.Cancel();
    }

    /// <summary>搜索保持原编号，分页不会重新分配场景身份。</summary>
    private static void ShowPage(List<ProfileCase> cases, string filter, ref int page)
    {
        var matches = Enumerable.Range(0, cases.Count).Where(index => cases[index].ToString().Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        var pages = Math.Max(1, (matches.Length + PageSize - 1) / PageSize);
        page = Math.Min(page, pages - 1);
        Console.WriteLine($"\n场景 {matches.Length} 项 | 第 {page + 1}/{pages} 页 | 搜索：{filter}");
        foreach (var index in matches.Skip(page * PageSize).Take(PageSize)) Console.WriteLine($"{index + 1,4}. {cases[index]}");
        Console.WriteLine("输入场景编号；b 批量；/关键字 搜索（/ 清除）；n/p 翻页；0 退出：");
    }

    /// <summary>单项与批量共用准备、预热、执行和释放；任何异常都在资源退场后传播。</summary>
    private static async Task RunSelectedAsync(ProfileCase selected, int security, string output, long? operations,
        ChannelReader<string> input, CancellationToken cancellationToken)
    {
        var directory = Path.Combine(output, Guid.NewGuid().ToString("N"));
        try
        {
            Console.WriteLine($"准备：{selected} | PID={Environment.ProcessId}");
            await using var workload = selected.Create(security, directory);
            using (var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                preparation.CancelAfter(PreparationTimeout);
                await workload.PrepareAsync(preparation.Token).ConfigureAwait(false);
                await workload.WarmupAsync(preparation.Token).ConfigureAwait(false);
            }
            Console.WriteLine($"READY | PID={Environment.ProcessId} | {selected}");
            if (!operations.HasValue)
            {
                Console.WriteLine("已完成初始化和预热。请附加分析器；回车开始，输入 0 放弃本次：");
                var command = await ReadAsync(input, cancellationToken).ConfigureAwait(false);
                if (command == null || command == "0") return;
            }
            Console.WriteLine($"RUNNING | PID={Environment.ProcessId} | " + (operations.HasValue ? $"固定 {operations} 次" : "回车停止；Ctrl+C 退出。"));
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var pendingInput = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var run = Task.Run(() => workload.RunAsync(operations, stop.Token), CancellationToken.None);
            Task<string?>? read = operations.HasValue ? null : ReadAsync(input, pendingInput.Token).AsTask();
            try
            {
                if (read != null)
                {
                    if (await Task.WhenAny(run, read).ConfigureAwait(false) == read) await read.ConfigureAwait(false);
                    stop.Cancel();
                }
                await run.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
            finally
            {
                stop.Cancel();
                pendingInput.Cancel();
                try { await run.ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                finally
                {
                    if (read != null)
                    {
                        try { await read.ConfigureAwait(false); }
                        catch (OperationCanceledException) when (pendingInput.IsCancellationRequested) { }
                    }
                    Console.WriteLine($"STOPPED | PID={Environment.ProcessId} | 操作={workload.CompletedOperations}");
                }
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    /// <summary>输入结束返回空值，取消只移除当前通道等待，不增加控制台读取线程。</summary>
    private static async ValueTask<string?> ReadAsync(ChannelReader<string> input, CancellationToken cancellationToken)
    {
        try { return (await input.ReadAsync(cancellationToken).ConfigureAwait(false)).Trim(); }
        catch (ChannelClosedException) { return null; }
    }
}
