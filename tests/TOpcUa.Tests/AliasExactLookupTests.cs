using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>验证名称索引保留分类顺序、命名空间、外部来源和模式预算的业务语义。</summary>
public sealed class AliasExactLookupTests
{
    /// <summary>测试分类使用独立身份，同名别名分别归属父子目录。</summary>
    private static readonly UaNodeId Root = new("exact-root", 1), Child = new("exact-child", 1);

    /// <summary>按分类索引查询Unicode名称时，结果顺序、命名空间及引用子类型过滤保持一致。</summary>
    [Test]
    public async Task LiteralLookupPreservesCategoriesNamespacesAndReferenceFiltering()
    {
        await using var server = new UaServer();
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Root"), MaterializeNodes = false });
        server.Aliases.AddCategory(new() { Id = Child, ParentId = Root, BrowseName = new(0, "Child"), MaterializeNodes = false });
        var subtype = new UaNodeId("exact-reference", 1);
        server.AddressSpace.AddNode(new UaNode(subtype, NodeClass.ReferenceType, new(1, "ExactReference"), new("ExactReference")));
        server.AddressSpace.AddReference(UaNodeIds.AliasFor, UaNodeIds.HasSubtype, subtype);
        var target = new UaExpandedNodeId(new UaNodeId("target", 1));
        Assert.That(server.Aliases.AddAliases(Root, new[] { "温度😀" }, new[] { target }, null, UaNodeIds.AliasFor), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(server.Aliases.AddAliases(Child, new[] { "温度😀" }, new[] { target }, null, subtype), Is.All.EqualTo(UaStatusCodes.Good));
        var found = server.Aliases.FindAliasVerbose(Root, "温度😀", UaNodeIds.NonHierarchicalReferences);
        Assert.That(found.Select(static value => value.AliasNameCategoryId), Is.EqualTo(new[] { Root, Child }));
        Assert.That(found.Select(static value => value.AliasName.NamespaceIndex), Is.EqualTo(new ushort[] { 1, 0 }));
        Assert.That(server.Aliases.FindAliasVerbose(Root, "温度😀", subtype).Single().AliasNameCategoryId, Is.EqualTo(Child));
        Assert.That(server.Aliases.FindAlias(Root, "温度😀", UaNodeIds.HasComponent), Is.Empty);
        Assert.That(server.Aliases.FindAlias(Root, "温度"), Is.Empty);
    }

    /// <summary>带转义和字符集合的名称仍走模式匹配，不能把模式原文误作字典键。</summary>
    [TestCase("A_B", "A\\_B")]
    [TestCase("A%B", "A\\%B")]
    [TestCase("Temp1", "T[e-m]mp1")]
    [TestCase("a\\b", "a\\\\b")]
    public async Task EscapesAndCharacterSetsRetainPatternSemantics(string name, string pattern)
    {
        await using var server = new UaServer();
        var target = new UaExpandedNodeId(new UaNodeId("target", 1));
        Assert.That(server.Aliases.AddAliases(UaNodeIds.TagVariables, new[] { name }, new[] { target }, null, UaNodeIds.AliasFor), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(server.Aliases.FindAlias(UaNodeIds.TagVariables, pattern).Single().AliasName.Name, Is.EqualTo(name));
        Assert.That(server.Aliases.FindAlias(UaNodeIds.TagVariables, "TEMP1"), Is.Empty);
    }

    /// <summary>所有者和贡献者允许同名跨命名空间，查询不能只取本地分类的命名空间。</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ExternalSourcesKeepAllMatchingNamespaces(bool contributor)
    {
        await using var server = new UaServer();
        await using var backend = new UaServer();
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Root"), MaterializeNodes = false });
        var target = new UaExpandedNodeId(new UaNodeId("target", 1));
        server.Aliases.AddAliases(Root, new[] { "local-only" }, new[] { target }, null, UaNodeIds.AliasFor);
        var definitions = new[] {
            new UaAliasDefinition(new(0, "external"), UaNodeIds.AliasFor, new[] { target }),
            new UaAliasDefinition(new(1, "external"), UaNodeIds.AliasFor, new[] { target }) };
        var store = new AliasNameStoreProbe(backend.Aliases, Root)
        {
            VersionHandler = static _ => null,
            ReadHandler = (_, _) => ValueTask.FromResult<IReadOnlyList<UaAliasDefinition>>(definitions)
        };
        using var registration = server.Aliases.Stores.Register(store, Guid.NewGuid(), contributor: contributor);
        var found = await server.Aliases.Stores.FindAliasVerboseAsync(Root, "external");
        Assert.That(found.Select(static value => value.AliasName.NamespaceIndex), Is.EqualTo(new ushort[] { 0, 1 }));
        Assert.That(found.Select(static value => value.AliasNameCategoryId), Is.All.EqualTo(Root));
        var local = await server.Aliases.Stores.FindAliasAsync(Root, "local-only");
        Assert.That(local.Length, Is.EqualTo(contributor ? 1 : 0));
    }

    /// <summary>精确索引消耗实际查找工作预算，扫描型通配查询仍受同一额度限制。</summary>
    [Test]
    public async Task LiteralLookupUsesBoundedWorkWithoutDisablingWildcardBudget()
    {
        await using var server = new UaServer { AliasOptions = new() { MaximumSearchSteps = 128 } };
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Root"), MaterializeNodes = false });
        var names = Enumerable.Range(0, 1000).Select(static index => "Name" + index.ToString("D4")).ToArray();
        var targets = Enumerable.Repeat(new UaExpandedNodeId(new UaNodeId("target", 1)), names.Length).ToArray();
        Assert.That(server.Aliases.AddAliases(Root, names, targets, null, UaNodeIds.AliasFor), Is.All.EqualTo(UaStatusCodes.Good));
        Assert.That(server.Aliases.FindAlias(Root, "Name0999").Single().AliasName.Name, Is.EqualTo("Name0999"));
        Assert.That(Assert.Throws<UaException>(() => server.Aliases.FindAlias(Root, "Name%"))!.StatusCode, Is.EqualTo(UaStatusCodes.BadQueryTooComplex));
    }

    /// <summary>父子目录分别命中时仍共享结果上限，索引不能绕过过多匹配的拒绝行为。</summary>
    [Test]
    public async Task LiteralMatchesStillShareTheResultLimit()
    {
        await using var server = new UaServer { AliasOptions = new() { MaximumResults = 1 } };
        server.Aliases.AddCategory(new() { Id = Root, BrowseName = new(1, "Root"), MaterializeNodes = false });
        server.Aliases.AddCategory(new() { Id = Child, ParentId = Root, BrowseName = new(1, "Child"), MaterializeNodes = false });
        var target = new UaExpandedNodeId(new UaNodeId("target", 1));
        server.Aliases.AddAliases(Root, new[] { "same" }, new[] { target }, null, UaNodeIds.AliasFor);
        server.Aliases.AddAliases(Child, new[] { "same" }, new[] { target }, null, UaNodeIds.AliasFor);
        Assert.That(Assert.Throws<UaException>(() => server.Aliases.FindAlias(Root, "same"))!.StatusCode, Is.EqualTo(UaStatusCodes.BadTooManyMatches));
    }
}
