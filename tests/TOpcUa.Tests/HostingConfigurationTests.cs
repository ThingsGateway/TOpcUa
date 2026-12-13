using System;
using System.Linq;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.DependencyInjection;

using NUnit.Framework;

using TOpcUa.Hosting;

namespace TOpcUa.Tests;

/// <summary>检查源生成配置的真实字段、嵌套错误、预算与原子注册，不使用反射绑定作为后备。</summary>
public sealed class HostingConfigurationTests
{
    /// <summary>省略字段和空嵌套对象均沿用属性默认值，正常客户端默认建立会话并在停止时删除订阅。</summary>
    [Test]
    public void OmittedJsonFieldsPreserveDefaultsAtEveryConfigurationLevel()
    {
        var empty = UaHostingConfiguration.Parse("{}"u8);
        Assert.That(empty.Servers, Is.Empty);
        Assert.That(empty.Clients, Is.Empty);
        var configuration = UaHostingConfiguration.Parse("""
            {"servers":[{"name":"server","endpointUrl":"opc.tcp://127.0.0.1:4840/server",
              "information":{},"subscriptionOptions":{"aggregateConfiguration":{}},"aliasOptions":{}}],
             "clients":[{"name":"client","endpointUrl":"opc.tcp://127.0.0.1:4840/server"}]}
            """u8);
        var server = configuration.Servers.Single();
        Assert.That(server.MaximumSessions, Is.EqualTo(1024));
        Assert.That(server.ShutdownTimeout, Is.EqualTo(10000));
        Assert.That(server.Information.ProductName, Is.EqualTo("TOpcUa"));
        Assert.That(server.Information.BuildDate, Is.EqualTo(DateTime.UnixEpoch));
        Assert.That(server.Information.BuildDate.Kind, Is.EqualTo(DateTimeKind.Utc));
        Assert.That(server.SubscriptionOptions.MaximumMonitoredItems, Is.EqualTo(65536));
        Assert.That(server.SubscriptionOptions.MinimumInterval, Is.EqualTo(10));
        Assert.That(server.SubscriptionOptions.AggregateConfiguration.TreatUncertainAsBad, Is.True);
        Assert.That(server.SubscriptionOptions.AggregateConfiguration.PercentDataBad, Is.EqualTo(100));
        Assert.That(server.SubscriptionOptions.AggregateConfiguration.PercentDataGood, Is.EqualTo(100));
        Assert.That(server.AliasOptions.MaximumMappings, Is.EqualTo(65536));
        Assert.That(configuration.Clients.Single().OperationTimeout, Is.EqualTo(10000));
        Assert.That(configuration.Clients.Single().OpenSession, Is.True);
        Assert.That(configuration.Clients.Single().DeleteSubscriptionsOnStop, Is.True);
    }

    /// <summary>显式零和 false 不回退为默认值，非法零预算仍由真实配置入口拒绝。</summary>
    [Test]
    public void ExplicitJsonZeroAndFalseAreNotTreatedAsMissing()
    {
        var configuration = UaHostingConfiguration.Parse("""
            {"servers":[{"name":"server","endpointUrl":"opc.tcp://127.0.0.1:4840/server",
              "maximumConditions":0,"maximumStateMachines":0,"aliasOptions":{"maximumMappings":0},
              "subscriptionOptions":{"aggregateConfiguration":{"treatUncertainAsBad":false,"percentDataBad":0,"percentDataGood":0}}}],
             "clients":[{"name":"client","endpointUrl":"opc.tcp://127.0.0.1:4840/server",
               "openSession":false,"deleteSubscriptionsOnStop":false}]}
            """u8);
        var server = configuration.Servers.Single();
        Assert.That(server.MaximumConditions, Is.Zero);
        Assert.That(server.MaximumStateMachines, Is.Zero);
        Assert.That(server.AliasOptions.MaximumMappings, Is.Zero);
        Assert.That(server.SubscriptionOptions.AggregateConfiguration.TreatUncertainAsBad, Is.False);
        Assert.That(server.SubscriptionOptions.AggregateConfiguration.PercentDataBad, Is.Zero);
        Assert.That(server.SubscriptionOptions.AggregateConfiguration.PercentDataGood, Is.Zero);
        Assert.That(configuration.Clients.Single().OpenSession, Is.False);
        Assert.That(configuration.Clients.Single().DeleteSubscriptionsOnStop, Is.False);
        Assert.Throws<ArgumentOutOfRangeException>(() => UaHostingConfiguration.Parse("""
            {"servers":[{"name":"server","endpointUrl":"opc.tcp://127.0.0.1:4840/server","maximumSessions":0}]}
            """u8));
    }

    /// <summary>非默认嵌套预算和产品日期必须从实际UTF-8输入进入强类型对象，不能静默使用默认值。</summary>
    [Test]
    public void SourceGeneratedJsonPreservesNestedBudgetsAndCurrentContracts()
    {
        var value = UaHostingConfiguration.Parse("""
            {"servers":[{"name":"plant","endpointUrl":"opc.tcp://127.0.0.1:4840/plant",
              "applicationUri":"urn:plant:server","maximumSessions":9,"maximumConditions":0,"auditing":true,
              "information":{"productUri":"urn:plant:product","productName":"设备服务器","manufacturerName":"Factory",
                "softwareVersion":"3.2.1","buildNumber":"57","buildDate":"2026-12-01T12:00:00Z"},
              "subscriptionOptions":{"minimumInterval":40,"maximumSubscriptions":7,"maximumSubscriptionsPerSession":2,
                "aggregateConfiguration":{"percentDataBad":75,"percentDataGood":90}},
              "aliasOptions":{"maximumCategories":7,"maximumMappings":57,"maximumBatchSize":3,"maximumResults":5,
                "maximumSearchSteps":99,"maximumNameLength":13}}],
             "clients":[{"name":"plant","endpointUrl":"opc.tcp://127.0.0.1:4840/plant",
               "applicationUri":"urn:plant:client","operationTimeout":1500,"shutdownTimeout":700,"openSession":false,"deleteSubscriptionsOnStop":false}]}
            """u8);
        var server = value.Servers.Single(); var client = value.Clients.Single();
        Assert.That(server.Name, Is.EqualTo("plant")); Assert.That(server.ApplicationUri, Is.EqualTo("urn:plant:server"));
        Assert.That(server.MaximumSessions, Is.EqualTo(9)); Assert.That(server.MaximumConditions, Is.Zero); Assert.That(server.Auditing, Is.True);
        Assert.That(server.Information.ProductName, Is.EqualTo("设备服务器")); Assert.That(server.Information.ManufacturerName, Is.EqualTo("Factory"));
        Assert.That(server.Information.ProductUri, Is.EqualTo("urn:plant:product")); Assert.That(server.Information.SoftwareVersion, Is.EqualTo("3.2.1"));
        Assert.That(server.Information.BuildNumber, Is.EqualTo("57"));
        Assert.That(server.Information.BuildDate, Is.EqualTo(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc)));
        Assert.That(server.SubscriptionOptions.MinimumInterval, Is.EqualTo(40)); Assert.That(server.SubscriptionOptions.MaximumSubscriptions, Is.EqualTo(7));
        Assert.That(server.SubscriptionOptions.AggregateConfiguration.PercentDataBad, Is.EqualTo(75));
        Assert.That(server.SubscriptionOptions.AggregateConfiguration.PercentDataGood, Is.EqualTo(90));
        Assert.That(server.AliasOptions.MaximumCategories, Is.EqualTo(7)); Assert.That(server.AliasOptions.MaximumMappings, Is.EqualTo(57));
        Assert.That(server.AliasOptions.MaximumBatchSize, Is.EqualTo(3)); Assert.That(server.AliasOptions.MaximumResults, Is.EqualTo(5));
        Assert.That(server.AliasOptions.MaximumSearchSteps, Is.EqualTo(99)); Assert.That(server.AliasOptions.MaximumNameLength, Is.EqualTo(13));
        Assert.That(client.Name, Is.EqualTo("plant")); Assert.That(client.ApplicationUri, Is.EqualTo("urn:plant:client"));
        Assert.That(client.OperationTimeout, Is.EqualTo(1500)); Assert.That(client.ShutdownTimeout, Is.EqualTo(700));
        Assert.That(client.OpenSession, Is.False); Assert.That(client.DeleteSubscriptionsOnStop, Is.False);
        var encoded = JsonSerializer.SerializeToUtf8Bytes(value, UaHostingJsonContext.Default.UaHostingConfiguration);
        Assert.That(UaHostingConfiguration.Parse(encoded).Servers[0].Information.ProductName, Is.EqualTo("设备服务器"));
    }

    /// <summary>未知字段、错误类型和非法null必须在JSON边界拒绝，不能把拼错的配置当成成功启动。</summary>
    [TestCase("null")]
    [TestCase("{\"unknown\":1}")]
    [TestCase("{\"servers\":[],\"servers\":[]}")]
    [TestCase("{\"servers\":[{\"name\":\"x\",\"name\":\"other\"}]}")]
    [TestCase("{\"servers\":null}")]
    [TestCase("{\"clients\":null}")]
    [TestCase("{\"servers\":[{\"information\":null}]}")]
    [TestCase("{\"servers\":[{\"subscriptionOptions\":null}]}")]
    [TestCase("{\"servers\":[{\"aliasOptions\":null}]}")]
    [TestCase("{\"servers\":[{\"subscriptionOptions\":{\"aggregateConfiguration\":null}}]}")]
    [TestCase("{\"servers\":[{\"name\":3}]}")]
    [TestCase("{\"servers\":[{\"name\":\"x\",\"information\":{\"productname\":\"x\"}}]}")]
    [TestCase("{\"servers\":[{\"name\":\"x\",\"subscriptionOptions\":{\"unknown\":1}}]}")]
    public void InvalidJsonNeverFallsBackToReflectionOrDefaultValues(string json)
        => Assert.Throws<JsonException>(() => UaHostingConfiguration.Parse(Encoding.UTF8.GetBytes(json)));

    /// <summary>JSON可空注解不检查集合元素，显式业务校验必须拒绝null实例而不留下部分注册。</summary>
    [TestCase(true)]
    [TestCase(false)]
    public void NullInstanceElementsAreRejectedByTheConfigurationContract(bool server)
    {
        var json = server ? "{\"servers\":[null]}" : "{\"clients\":[null]}";
        Assert.Throws<ArgumentNullException>(() => UaHostingConfiguration.Parse(Encoding.UTF8.GetBytes(json)));
        var services = new ServiceCollection(); var before = services.ToArray();
        Assert.Throws<ArgumentNullException>(() => services.AddOpcUa(server
            ? new() { Servers = new UaHostedServerOptions[] { null! } }
            : new() { Clients = new UaHostedClientOptions[] { null! } }));
        Assert.That(services.ToArray(), Is.EqualTo(before));
    }

    /// <summary>完整对象验证先于注册，任一后置客户端非法时前置合法服务器也不能残留在DI集合。</summary>
    [TestCase("empty-name")]
    [TestCase("bad-scheme")]
    [TestCase("no-port")]
    [TestCase("credentials")]
    [TestCase("query")]
    [TestCase("fragment")]
    [TestCase("timeout-zero")]
    [TestCase("timeout-negative")]
    [TestCase("shutdown-zero")]
    [TestCase("empty-application")]
    public void InvalidLaterEntriesLeaveTheServiceCollectionUnchanged(string partition)
    {
        var server = new UaHostedServerOptions { Name = "server", EndpointUrl = "opc.tcp://127.0.0.1:4840/server" };
        var client = new UaHostedClientOptions { Name = "client", EndpointUrl = server.EndpointUrl };
        client = partition switch
        {
            "empty-name" => client with { Name = " " },
            "bad-scheme" => client with { EndpointUrl = "https://127.0.0.1:4840" },
            "no-port" => client with { EndpointUrl = "opc.tcp://127.0.0.1/client" },
            "credentials" => client with { EndpointUrl = "opc.tcp://user:password@127.0.0.1:4840/client" },
            "query" => client with { EndpointUrl = client.EndpointUrl + "?x=1" },
            "fragment" => client with { EndpointUrl = client.EndpointUrl + "#x" },
            "timeout-zero" => client with { OperationTimeout = 0 },
            "timeout-negative" => client with { OperationTimeout = -1 },
            "shutdown-zero" => client with { ShutdownTimeout = 0 },
            _ => client with { ApplicationUri = " " }
        };
        var services = new ServiceCollection(); services.AddSingleton(new object()); var before = services.ToArray();
        Assert.That(() => services.AddOpcUa(new() { Servers = new[] { server }, Clients = new[] { client } }), Throws.InstanceOf<ArgumentException>());
        Assert.That(services.ToArray(), Is.EqualTo(before));
    }

    /// <summary>同类重名包括与既有注册冲突均原子拒绝，大小写不同和跨Client/Server同名保持独立。</summary>
    [Test]
    public void DuplicateNamesAreAtomicAndOrdinalWithinEachProtocolRole()
    {
        var server = new UaHostedServerOptions { Name = "plant", EndpointUrl = "opc.tcp://127.0.0.1:4840/server" };
        var services = new ServiceCollection(); services.AddOpcUaServer(server); var before = services.ToArray();
        Assert.Throws<ArgumentException>(() => services.AddOpcUaServer(server));
        Assert.That(services.ToArray(), Is.EqualTo(before));
        Assert.Throws<ArgumentException>(() => services.AddOpcUa(new() { Servers = new[] { server with { Name = "other" }, server } }));
        Assert.That(services.ToArray(), Is.EqualTo(before));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddOpcUa(new() { Servers = new[] { server, server } }));
        var client = new UaHostedClientOptions { Name = "plant", EndpointUrl = server.EndpointUrl };
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddOpcUa(new() { Clients = new[] { client, client } }));
        services.AddOpcUaServer(server with { Name = "Plant" }); services.AddOpcUaClient(client);
        Assert.That(services.Count(item => item.IsKeyedService), Is.EqualTo(3));
    }

    /// <summary>字节预算的末个合法值和首个超额值分别检查，实例总量也不能通过拆到两数组绕过。</summary>
    [Test]
    public void JsonAndInstanceBudgetsAcceptTheBoundaryAndRejectTheNextValue()
    {
        var exact = new byte[UaHostingConfiguration.MaximumJsonBytes]; Array.Fill(exact, (byte)' '); exact[0] = (byte)'{'; exact[1] = (byte)'}';
        Assert.That(UaHostingConfiguration.Parse(exact).Servers, Is.Empty);
        Assert.Throws<ArgumentOutOfRangeException>(() => UaHostingConfiguration.Parse(new byte[UaHostingConfiguration.MaximumJsonBytes + 1]));
        var servers = Enumerable.Range(0, UaHostingConfiguration.MaximumInstances).Select(index => new UaHostedServerOptions
        {
            Name = "server-" + index,
            EndpointUrl = "opc.tcp://127.0.0.1:4840/server"
        }).ToArray();
        var services = new ServiceCollection(); services.AddOpcUa(new() { Servers = servers });
        Assert.That(services.Count(item => item.IsKeyedService), Is.EqualTo(UaHostingConfiguration.MaximumInstances));
        var before = services.ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => services.AddOpcUa(new()
        {
            Servers = servers,
            Clients = new[] {
            new UaHostedClientOptions { Name = "extra", EndpointUrl = servers[0].EndpointUrl } }
        }));
        Assert.That(services.ToArray(), Is.EqualTo(before));
    }

    /// <summary>服务器独立预算和嵌套策略在直接工厂与注册两个公开入口都应拒绝，不能等到首个业务请求才失败。</summary>
    [TestCase("sessions")]
    [TestCase("reverse")]
    [TestCase("files")]
    [TestCase("temporary")]
    [TestCase("machines")]
    [TestCase("conditions")]
    [TestCase("metrics")]
    [TestCase("summaries")]
    [TestCase("branches")]
    [TestCase("event-ids")]
    [TestCase("information")]
    [TestCase("subscriptions")]
    [TestCase("queue")]
    [TestCase("aggregate")]
    [TestCase("alias-null")]
    [TestCase("alias-categories")]
    [TestCase("alias-mappings")]
    [TestCase("alias-batch")]
    [TestCase("alias-results")]
    [TestCase("alias-search")]
    [TestCase("alias-name")]
    public void InvalidServerBudgetsAreRejectedBeforeFactoryAllocation(string partition)
    {
        var valid = new UaHostedServerOptions { Name = "server", EndpointUrl = "opc.tcp://127.0.0.1:4840/server" };
        var invalid = partition switch
        {
            "sessions" => valid with { MaximumSessions = 0 },
            "reverse" => valid with { MaximumReverseConnections = 0 },
            "files" => valid with { MaximumFileSystems = 0 },
            "temporary" => valid with { MaximumTemporaryFileTransfers = 0 },
            "machines" => valid with { MaximumStateMachines = -1 },
            "conditions" => valid with { MaximumConditions = -1 },
            "metrics" => valid with { MaximumAlarmMetrics = -1 },
            "summaries" => valid with { MaximumAlarmSummaries = -1 },
            "branches" => valid with { MaximumConditionBranches = -1 },
            "event-ids" => valid with { MaximumConditionEventIds = 0 },
            "information" => valid with { Information = null! },
            "subscriptions" => valid with { SubscriptionOptions = null! },
            "queue" => valid with { SubscriptionOptions = new() { MaximumQueueSize = 0 } },
            "alias-null" => valid with { AliasOptions = null! },
            "alias-categories" => valid with { AliasOptions = new() { MaximumCategories = 2 } },
            "alias-mappings" => valid with { AliasOptions = new() { MaximumMappings = -1 } },
            "alias-batch" => valid with { AliasOptions = new() { MaximumBatchSize = 0 } },
            "alias-results" => valid with { AliasOptions = new() { MaximumResults = 0 } },
            "alias-search" => valid with { AliasOptions = new() { MaximumSearchSteps = 0 } },
            "alias-name" => valid with { AliasOptions = new() { MaximumNameLength = 0 } },
            _ => valid with { SubscriptionOptions = new() { AggregateConfiguration = new() { PercentDataBad = 101 } } }
        };
        var services = new ServiceCollection(); var calls = 0;
        Assert.That(() => services.AddOpcUaServer(invalid, (provider, options) => { calls++; return options.CreateServer(); }), Throws.Exception);
        Assert.That(services, Is.Empty); Assert.That(calls, Is.Zero);
        Assert.That(() => invalid.CreateServer(), Throws.Exception);
    }
}
