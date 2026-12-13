using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>权限查询不提前编码未读取属性，并发首次读取仍交付独占的完整权限正文。</summary>
public sealed class PermissionCacheTests
{
    /// <summary>批量安装只承担权限索引，未读取属性不分配每个角色的编码数组。</summary>
    [TestCase(1)]
    [TestCase(16)]
    [TestCase(256)]
    [TestCase(1024)]
    [NonParallelizable]
    public void AuthorizationOnlyDoesNotAllocateEncodedAttributes(int count)
    {
        var entries = Entries(count);
        for (var index = 0; index < 64; index++) _ = new UaRolePermissions(entries).Get(entries[0].RoleId);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var table = new UaRolePermissions(entries);
        var granted = table.Get(entries[^1].RoleId);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(granted, Is.EqualTo(PermissionType.Read | PermissionType.Browse));
        Assert.That(allocated, Is.LessThanOrEqualTo(512L + count * 48L));
        GC.KeepAlive(table);
    }

    /// <summary>安装后改变输入不影响授权和延后编码，后续修改输出也不能污染缓存正文。</summary>
    [Test]
    public void FirstReadUsesInstalledPermissionsAndReturnsIndependentBodies()
    {
        var entries = Entries(16);
        var role = entries[0].RoleId;
        var table = new UaRolePermissions(entries);
        entries[0].RoleId = new UaNodeId("changed-input", 1);
        entries[0].Permissions = PermissionType.Call;
        var first = table.Encode();
        var initial = (RolePermissionType)UaMessageEncoding.DecodeExtension(first[0])!;
        Assert.That(initial.RoleId, Is.EqualTo(role));
        Assert.That(initial.Permissions, Is.EqualTo(PermissionType.Read | PermissionType.Browse));
        Array.Clear(first[0].Body!);
        var next = table.Encode();
        var current = (RolePermissionType)UaMessageEncoding.DecodeExtension(next[0])!;
        Assert.That(current.RoleId, Is.EqualTo(role));
        Assert.That(current.Permissions, Is.EqualTo(initial.Permissions));
        Assert.That(table.Get(role), Is.EqualTo(initial.Permissions));
    }

    /// <summary>并发首次属性读取只发布完整缓存，各响应的正文仍由各自调用方拥有。</summary>
    [Test]
    public async Task ConcurrentFirstReadsPublishCompleteIndependentResults()
    {
        var entries = Entries(256);
        var table = new UaRolePermissions(entries);
        var tasks = new Task<UaExtensionObject[]>[16];
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        for (var index = 0; index < tasks.Length; index++)
            tasks[index] = ReadAfterSignal(table, start.Task);
        start.SetResult();
        var results = await Task.WhenAll(tasks);
        foreach (var result in results)
        {
            Assert.That(result, Has.Length.EqualTo(entries.Length));
            for (var index = 0; index < entries.Length; index++)
            {
                var decoded = (RolePermissionType)UaMessageEncoding.DecodeExtension(result[index])!;
                Assert.That(decoded.RoleId, Is.EqualTo(entries[index].RoleId));
                Assert.That(decoded.Permissions, Is.EqualTo(entries[index].Permissions));
            }
        }
        Array.Clear(results[0][0].Body!);
        for (var index = 1; index < results.Length; index++)
            Assert.That(((RolePermissionType)UaMessageEncoding.DecodeExtension(results[index][0])!).RoleId,
                Is.EqualTo(entries[0].RoleId));
    }

    /// <summary>测试屏障只协调异步调用，权限表仍通过正式属性编码入口使用。</summary>
    private static async Task<UaExtensionObject[]> ReadAfterSignal(UaRolePermissions table, Task start)
    {
        await start.ConfigureAwait(false);
        return table.Encode();
    }

    /// <summary>固定角色身份预先构造，计量窗口不包含测试输入的分配。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static RolePermissionType[] Entries(int count)
    {
        var values = new RolePermissionType[count];
        for (var index = 0; index < count; index++)
            values[index] = new RolePermissionType
            {
                RoleId = new UaNodeId("permission-role-" + index, 1),
                Permissions = PermissionType.Read | PermissionType.Browse
            };
        return values;
    }
}
