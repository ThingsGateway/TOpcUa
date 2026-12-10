using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

using Microsoft.CodeAnalysis;

namespace TGateway.OpcUa.Tests;

/// <summary>为需要编译 SDK 调用代码的测试共享 Roslyn 元数据引用。</summary>
internal static class GeneratorTestReferences
{
    /// <summary>按宿主顺序保留平台程序集，再补入当前 SDK。各次编译可以独立添加引用。</summary>
    internal static readonly ImmutableArray<MetadataReference> WithSdk =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Append(typeof(UaNodeId).Assembly.Location)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path))
        .ToImmutableArray();
}
