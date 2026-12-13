using System;

using TOpcUa.Protocol;

namespace TOpcUa;

/// <summary>服务器启动前设置的产品信息；默认构建日期保持确定值，宿主可填入真实发布元数据。</summary>
public sealed record UaServerInformation
{
    /// <summary>产品身份与发现端点共同使用，不作为实例或会话身份。</summary>
    public string ProductUri { get; set; } = UaServer.ProductUri;
    /// <summary>构建信息中公布的制造商，不从运行机器名称推断。</summary>
    public string ManufacturerName { get; set; } = "TOpcUa";
    /// <summary>产品名称同时用于发现端点的应用显示名。</summary>
    public string ProductName { get; set; } = "TOpcUa";
    /// <summary>软件发布版本由宿主显式提供，不使用动态程序集扫描。</summary>
    public string SoftwareVersion { get; set; } = "0.1.0-dev";
    /// <summary>可复现构建编号，不把启动时间伪装成构建编号。</summary>
    public string BuildNumber { get; set; } = "0";
    /// <summary>真实构建日期应为UTC；缺省纪元表示宿主没有提供发布时刻。</summary>
    public DateTime BuildDate { get; set; } = DateTime.UnixEpoch;

    /// <summary>监听前验证身份及日期，非法配置不能留下部分监听或发布不一致产品信息。</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ProductUri) || !Uri.TryCreate(ProductUri, UriKind.Absolute, out _)
            || string.IsNullOrWhiteSpace(ProductName) || ManufacturerName == null || SoftwareVersion == null || BuildNumber == null
            || BuildDate.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Server product information requires an absolute product URI, a product name and a UTC build date.");
    }

    /// <summary>每个响应拥有独立的协议结构，调用者修改响应不会更改服务器产品信息。</summary>
    internal BuildInfo Capture() => new()
    {
        ProductUri = ProductUri,
        ManufacturerName = ManufacturerName,
        ProductName = ProductName,
        SoftwareVersion = SoftwareVersion,
        BuildNumber = BuildNumber,
        BuildDate = BuildDate
    };
}
