using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;
using TOpcUa.Verification;

namespace TOpcUa.Tests;

/// <summary>
/// 每例独占的物理目录、Foundation服务器与真实会话，失败也回收全部任务资源。
/// </summary>
internal sealed class FileSystemFixture : IAsyncDisposable
{
    /// <summary>根目录只在任务隔离产物下创建，绝不把宿主临时目录当作provider根。</summary>
    internal string DirectoryPath { get; }

    /// <summary>该夹具拥有服务器，服务器拥有挂载与逻辑会话。</summary>
    internal UaServer Server { get; }

    /// <summary>直接文件提供者用于核对真实落盘正文，不经反射访问协议实现。</summary>
    internal IUaFileSystemProvider Provider { get; private set; } = null!;

    /// <summary>已安装的真实标准文件目录。</summary>
    internal UaFileSystem Mount { get; private set; } = null!;

    /// <summary>已建立匿名逻辑会话的真实客户端。</summary>
    internal UaClient Client { get; } = new();

    /// <summary>便利API与原始Call使用同一实际连接。</summary>
    internal UaFileSystemClient Files { get; private set; } = null!;

    /// <summary>初始化之前就固定所有者，异步创建失败时仍可执行相同清理。</summary>
    private FileSystemFixture(UaServer? server)
    {
        var artifacts = Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS")
            ?? throw new InvalidOperationException("Run file-system tests with eng/run_dotnet.py.");
        DirectoryPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(artifacts))!, "file-system-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
        Server = server ?? new UaServer();
    }

    /// <summary>先准备磁盘数据再安装模型，provider替身只包装真实后端且不改业务入口。</summary>
    internal static async ValueTask<FileSystemFixture> CreateAsync(CancellationToken cancellationToken, UaFileSystemOptions? options = null,
        Action<string>? initialize = null, bool writable = true, Func<IUaFileSystemProvider, IUaFileSystemProvider>? decorate = null, UaServer? server = null)
    {
        var fixture = new FileSystemFixture(server);
        try
        {
            initialize?.Invoke(fixture.DirectoryPath);
            var physical = new UaPhysicalFileSystemProvider(fixture.DirectoryPath, writable);
            fixture.Provider = decorate?.Invoke(physical) ?? physical;
            fixture.Mount = await fixture.Server.MountFileSystemAsync(fixture.Provider, options, cancellationToken);
            await fixture.Server.StartAsync(SecurityHandshakeFixture.AllocateEndpoint(), cancellationToken);
            await fixture.Client.ConnectAsync(fixture.Server.Endpoint!.AbsoluteUri, cancellationToken);
            await fixture.Client.OpenSessionAsync(cancellationToken);
            fixture.Files = new UaFileSystemClient(fixture.Client, options?.MaximumByteStringLength ?? 65536);
            return fixture;
        }
        catch { await fixture.DisposeAsync(); throw; }
    }

    /// <summary>新客户端有独立逻辑会话，测试句柄所有权时不能复用原认证标识。</summary>
    internal async ValueTask<UaClient> ConnectAsync(CancellationToken cancellationToken)
    {
        var client = new UaClient();
        try
        {
            await client.ConnectAsync(Server.Endpoint!.AbsoluteUri, cancellationToken);
            await client.OpenSessionAsync(cancellationToken);
            return client;
        }
        catch { await client.DisposeAsync(); throw; }
    }

    /// <summary>绕过便利API的本地预检，真实验证服务器方法状态与线参数类型。</summary>
    internal async ValueTask<CallMethodResult> CallAsync(UaNodeId owner, UaNodeId method, CancellationToken cancellationToken, params UaVariant[] args)
    {
        var result = await Client.CallAsync(new CallRequest
        {
            MethodsToCall = new[] { new CallMethodRequest
        {
            ObjectId = owner, MethodId = method, InputArguments = args
        } }
        }, cancellationToken);
        Assert.That(result.Results, Has.Length.EqualTo(1));
        return result.Results![0];
    }

    /// <summary>从线上可浏览属性读取真实值，断言不依赖挂载内部字段或缓存快照。</summary>
    internal async ValueTask<Dictionary<string, UaVariant>> PropertiesAsync(UaNodeId owner, CancellationToken cancellationToken)
    {
        var browse = await Client.BrowseAsync(new BrowseRequest
        {
            NodesToBrowse = new[] { new BrowseDescription
        {
            NodeId = owner, BrowseDirection = BrowseDirection.Forward, ReferenceTypeId = UaNodeIds.HasProperty,
            ResultMask = UaBrowseResultMasks.All
        } }
        }, cancellationToken);
        Assert.That(browse.Results, Has.Length.EqualTo(1));
        Assert.That(browse.Results![0].StatusCode, Is.EqualTo(UaStatusCodes.Good));
        var references = browse.Results[0].References ?? Array.Empty<ReferenceDescription>();
        var requests = new ReadValueId[references.Length];
        for (var index = 0; index < requests.Length; index++) requests[index] = new ReadValueId
        {
            NodeId = references[index].NodeId.NodeId,
            AttributeId = UaAttributeIds.Value
        };
        var read = await Client.ReadAsync(new ReadRequest { TimestampsToReturn = TimestampsToReturn.Neither, NodesToRead = requests }, cancellationToken);
        Assert.That(read.Results, Has.Length.EqualTo(requests.Length));
        var values = new Dictionary<string, UaVariant>(StringComparer.Ordinal);
        for (var index = 0; index < references.Length; index++)
        {
            Assert.That(read.Results![index].StatusCode, Is.EqualTo(UaStatusCodes.Good));
            values.Add(references[index].BrowseName.Name!, read.Results[index].Value!.Value);
        }
        return values;
    }

    /// <summary>先排空协议资源再删除本例目录，即使客户端或服务器释放失败也尝试下一层回收。</summary>
    public async ValueTask DisposeAsync()
    {
        try { await Client.DisposeAsync(); }
        finally
        {
            try { await Server.DisposeAsync(); }
            finally { if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, true); }
        }
    }
}
