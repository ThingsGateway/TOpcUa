using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using TOpcUa.Protocol;

using TUtility;

namespace TOpcUa;

/// <summary>
/// 拥有发现注册的定时器、在途写入及私钥；先排空在线写入，再有界撤销远端注册。
/// </summary>
internal sealed class UaDiscoveryRegistration
{
    /// <summary>
    /// DNS 单标签允许的最大 UTF-8 字节数，不能按字符数放行多字节名称。
    /// </summary>
    private const int MaximumMdnsNameBytes = 63;

    /// <summary>
    /// 快照发布、在途登记和停止边界共用一把冷路径锁。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>
    /// 当前实例复制后的注册选项，不借用调用方可变数组。
    /// </summary>
    private readonly UaDiscoveryRegistrationOptions _options;

    /// <summary>
    /// 本地应用身份独占私钥句柄，所有注册客户端排空后才释放。
    /// </summary>
    private readonly UaApplicationIdentity? _identity;

    /// <summary>
    /// 本实例真实应用和监听地址，注册不公布尚未启动的地址。
    /// </summary>
    private readonly RegisteredServer _server;

    /// <summary>
    /// 可选 mDNS 正文只编码一次，每次注册借用其稳定字节。
    /// </summary>
    private readonly UaExtensionObject[] _configuration;

    /// <summary>
    /// 证书期限和状态时间沿用所属服务器的时间来源。
    /// </summary>
    private readonly TimeProvider _clock;

    /// <summary>
    /// 仅取消在线注册，离线注销不复用已经取消的令牌。
    /// </summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>
    /// 共享默认调度器的非重入异步定时器，由本组件显式释放。
    /// </summary>
    private TimerX? _timer;

    /// <summary>
    /// 已登记的在线工作完成屏障，停止等待它以防离线消息被迟到续租覆盖。
    /// </summary>
    private Task _inFlight = Task.CompletedTask;

    /// <summary>
    /// 原子发布不可变状态，宿主读取不进入网络工作锁。
    /// </summary>
    private UaDiscoveryRegistrationStatus _status = new();

    /// <summary>
    /// 下一次失败使用的有界退避，成功后恢复首次延迟。
    /// </summary>
    private int _retryDelay;

    /// <summary>
    /// 宿主可在停止后继续读取最终注销结果。
    /// </summary>
    internal UaDiscoveryRegistrationStatus Status => Volatile.Read(ref _status);

    /// <summary>
    /// 在任何监听器创建前检查选项并复制公共链，同时获得独占私钥身份。
    /// </summary>
    internal UaDiscoveryRegistration(UaDiscoveryRegistrationOptions options, string applicationUri, IReadOnlyList<Uri> endpoints, TimeProvider clock,
        UaServerInformation? information = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Uri.TryCreate(options.EndpointUrl, UriKind.Absolute, out var discovery)
            || discovery.Scheme != "opc.tcp" || discovery.Port < 1 || !string.IsNullOrEmpty(discovery.UserInfo)
            || !string.IsNullOrEmpty(discovery.Fragment) || !string.IsNullOrEmpty(discovery.Query))
            throw new ArgumentException("Expected an opc.tcp discovery endpoint with a port and no credentials, query or fragment.", nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.RegistrationInterval, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.InitialRetryDelay, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaximumRetryDelay, options.InitialRetryDelay);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.OperationTimeout, 1);
        information ??= new UaServerInformation();
        var names = options.ServerNames == null ? new[] { new UaLocalizedText(information.ProductName) } : (UaLocalizedText[])options.ServerNames.Clone();
        if (names.Length == 0 || Array.Exists(names, static name => string.IsNullOrWhiteSpace(name.Text)))
            throw new ArgumentException("At least one non-empty server name is required.", nameof(options));
        ArgumentNullException.ThrowIfNull(options.ServerCapabilities);
        var capabilities = (string[])options.ServerCapabilities.Clone();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var capability in capabilities)
            if (string.IsNullOrWhiteSpace(capability) || !unique.Add(capability))
                throw new ArgumentException("Discovery capabilities must be non-empty and unique.", nameof(options));
        if (options.MdnsServerName != null && (string.IsNullOrWhiteSpace(options.MdnsServerName)
            || Encoding.UTF8.GetByteCount(options.MdnsServerName) > MaximumMdnsNameBytes))
            throw new ArgumentException("The mDNS name must fit a non-empty DNS label.", nameof(options));
        if (options.MdnsServerName == null && capabilities.Length != 0)
            throw new ArgumentException("An mDNS name is required when discovery capabilities are configured.", nameof(options));
        _configuration = options.MdnsServerName == null ? Array.Empty<UaExtensionObject>() : new[]
        {
            UaMessageEncoding.EncodeExtension(new MdnsDiscoveryConfiguration
            {
                MdnsServerName = options.MdnsServerName, ServerCapabilities = capabilities
            })
        };
        _clock = clock;
        _retryDelay = options.InitialRetryDelay;
        var discoveryUrls = new string[endpoints.Count];
        for (var index = 0; index < discoveryUrls.Length; index++) discoveryUrls[index] = endpoints[index].AbsoluteUri;
        _server = new RegisteredServer
        {
            ServerUri = applicationUri,
            ProductUri = information.ProductUri,
            ServerNames = names,
            ServerType = ApplicationType.Server,
            DiscoveryUrls = discoveryUrls
        };
        UaClientSecurityOptions? security = null;
        try
        {
            if (options.Security is { } supplied)
            {
                ArgumentNullException.ThrowIfNull(supplied.CertificateValidator);
                var policy = UaSecurityPolicy.Resolve(supplied.SecurityPolicyUri);
                using var remote = UaCertificateChain.Read(supplied.ServerCertificate);
                supplied.CertificateValidator.ValidateChain(remote.Encoded, supplied.ServerApplicationUri, discovery.Host, policy.Uri);
                _identity = new UaApplicationIdentity(supplied.SecurityMode, supplied.ApplicationCertificate,
                    supplied.ApplicationCertificateChain, applicationUri, null, clock, policy);
                security = new UaClientSecurityOptions
                {
                    SecurityPolicyUri = policy.Uri,
                    SecurityMode = supplied.SecurityMode,
                    ApplicationCertificate = _identity.Certificate,
                    ApplicationCertificateChain = _identity.Encoded,
                    ServerCertificate = remote.Encoded.ToArray(),
                    ServerApplicationUri = supplied.ServerApplicationUri,
                    CertificateValidator = supplied.CertificateValidator
                };
            }
            _options = new UaDiscoveryRegistrationOptions
            {
                EndpointUrl = discovery.AbsoluteUri,
                Security = security,
                RegistrationInterval = options.RegistrationInterval,
                InitialRetryDelay = options.InitialRetryDelay,
                MaximumRetryDelay = options.MaximumRetryDelay,
                OperationTimeout = options.OperationTimeout
            };
        }
        catch
        {
            _identity?.Dispose();
            _shutdown.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 仅在监听器真实就绪后启动首次注册；构造或启动失败期间不向 LDS 公布在线。
    /// </summary>
    internal void Start()
    {
        lock (_gate)
        {
            if (_status.IsStopping || _timer != null)
                throw new InvalidOperationException("Discovery registration cannot be started twice or after stopping.");
            _timer = new TimerX(TickAsync, null, 0, _options.RegistrationInterval);
        }
    }

    /// <summary>
    /// 在网络调用前登记完成屏障，使停止不会遗漏刚开始执行的异步回调。
    /// </summary>
    private async ValueTask TickAsync(object? state)
    {
        TaskCompletionSource completed;
        lock (_gate)
        {
            if (_status.IsStopping)
                return;
            _status = _status with
            {
                RegistrationAttempts = _status.RegistrationAttempts + 1,
                LastAttemptTime = _clock.GetUtcNow().UtcDateTime,
                NextAttemptDelay = null,
                LastServiceResult = null,
                LastConfigurationResult = null
            };
            completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlight = completed.Task;
        }
        try
        {
            Exception? error = null;
            try
            {
                await RegisterAsync(true, _shutdown.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                error = exception;
            }
            lock (_gate)
            {
                if (_status.IsStopping)
                    return;
                var delay = error == null ? _options.RegistrationInterval : _retryDelay;
                _retryDelay = error == null ? _options.InitialRetryDelay : (int)Math.Min(_options.MaximumRetryDelay, (long)_retryDelay * 2);
                _status = _status with
                {
                    ConsecutiveFailures = error == null ? 0 : (int)Math.Min(int.MaxValue, (long)_status.ConsecutiveFailures + 1),
                    LastError = error?.Message,
                    LastRegistrationTime = error == null ? _clock.GetUtcNow().UtcDateTime : _status.LastRegistrationTime,
                    NextAttemptDelay = delay
                };
                _timer!.SetNext(delay);
            }
        }
        finally
        {
            completed.TrySetResult();
        }
    }

    /// <summary>
    /// 每轮使用独立客户端和总截止时间；仅明确的服务不支持允许回退，不创建 Session。
    /// </summary>
    private async Task RegisterAsync(bool online, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.OperationTimeout);
        try
        {
            await using var client = new UaClient
            {
                ApplicationUri = _server.ServerUri!,
                Security = _options.Security,
                TimeProvider = _clock,
                OperationTimeout = _options.OperationTimeout
            };
            await client.ConnectAsync(_options.EndpointUrl, deadline.Token).ConfigureAwait(false);
            var registered = new RegisteredServer
            {
                ServerUri = _server.ServerUri,
                ProductUri = _server.ProductUri,
                ServerNames = _server.ServerNames,
                ServerType = _server.ServerType,
                DiscoveryUrls = _server.DiscoveryUrls,
                IsOnline = online
            };
            lock (_gate)
                if (online)
                    _status = _status with { RegistrationMayExist = true };
            if (!Status.UsesLegacyService)
            {
                RegisterServer2Response? response = null;
                try
                {
                    response = await client.RegisterServer2Async(new RegisterServer2Request
                    {
                        Server = registered,
                        DiscoveryConfiguration = _configuration
                    }, deadline.Token).ConfigureAwait(false);
                }
                catch (UaException exception) when (exception.StatusCode == UaStatusCodes.BadServiceUnsupported)
                {
                    lock (_gate)
                        _status = _status with { UsesLegacyService = true };
                }
                if (response != null)
                {
                    lock (_gate)
                        _status = _status with { LastServiceResult = response.ResponseHeader.ServiceResult };
                    if ((response.ResponseHeader.ServiceResult & UaStatusCodeMasks.Severity) != UaStatusCodes.Good)
                        throw new UaException(response.ResponseHeader.ServiceResult, "The discovery server did not confirm the registration.");
                    lock (_gate)
                        _status = _status with
                        {
                            LastConfirmedOnline = online,
                            RegistrationMayExist = online
                        };
                    if ((response.ConfigurationResults?.Length ?? 0) != _configuration.Length)
                        throw new UaException(UaStatusCodes.BadDecodingError, "The discovery configuration result count does not match the request.");
                    if (_configuration.Length != 0)
                    {
                        var result = response.ConfigurationResults![0];
                        lock (_gate)
                            _status = _status with { LastConfigurationResult = result };
                        if ((result & UaStatusCodeMasks.Severity) != UaStatusCodes.Good)
                            throw new UaException(result, "The discovery server rejected the mDNS configuration.");
                    }
                    return;
                }
            }
            var legacy = await client.RegisterServerAsync(new RegisterServerRequest { Server = registered }, deadline.Token).ConfigureAwait(false);
            lock (_gate)
                _status = _status with { LastServiceResult = legacy.ResponseHeader.ServiceResult };
            if ((legacy.ResponseHeader.ServiceResult & UaStatusCodeMasks.Severity) != UaStatusCodes.Good)
                throw new UaException(legacy.ResponseHeader.ServiceResult, "The discovery server did not confirm the registration.");
            lock (_gate)
                _status = _status with
                {
                    LastConfirmedOnline = online,
                    RegistrationMayExist = online,
                    LastConfigurationResult = null
                };
        }
        catch (Exception exception)
        {
            var status = exception is TimeoutException || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested
                ? UaStatusCodes.BadTimeout : exception is UaException fault ? (uint?)fault.StatusCode : null;
            lock (_gate)
                if (_status.LastServiceResult == null)
                    _status = _status with { LastServiceResult = status };
            throw;
        }
    }

    /// <summary>
    /// 停止调度并排空在线写入；曾发送在线注册时用独立预算请求离线，失败保持可观察。
    /// </summary>
    internal async Task StopAsync()
    {
        Task pending;
        lock (_gate)
        {
            if (_status.IsStopped)
                return;
            _status = _status with { IsStopping = true, NextAttemptDelay = null };
            _timer?.Dispose();
            _timer = null;
            pending = _inFlight;
        }
        try
        {
            _shutdown.Cancel();
            await pending.ConfigureAwait(false);
            if (Status.RegistrationMayExist)
            {
                lock (_gate)
                    _status = _status with
                    {
                        UnregistrationAttempted = true,
                        LastAttemptTime = _clock.GetUtcNow().UtcDateTime,
                        LastServiceResult = null,
                        LastConfigurationResult = null
                    };
                try
                {
                    await RegisterAsync(false, CancellationToken.None).ConfigureAwait(false);
                    lock (_gate)
                        _status = _status with { LastError = null };
                }
                catch (Exception exception)
                {
                    lock (_gate)
                        _status = _status with { LastError = exception.Message };
                }
            }
        }
        finally
        {
            _identity?.Dispose();
            _shutdown.Dispose();
            lock (_gate)
                _status = _status with { IsStopped = true };
        }
    }
}
