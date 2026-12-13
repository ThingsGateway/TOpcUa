using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>真实文件验证凭据与元数据共同持久化、坏档拒绝、失败原值和唯一写租约的资源所有权。</summary>
public sealed class UserManagementStoreTests
{
    /// <summary>本例独占的任务目录和正文路径，不借用系统临时目录或用户账户目录。</summary>
    private string _directory = null!, _path = null!, _root = null!;

    /// <summary>只在仓库隔离包装器下创建本用例的唯一目录。</summary>
    [SetUp]
    public void CreateDirectory()
    {
        var artifacts = Environment.GetEnvironmentVariable("OPCUA_ARTIFACTS") ?? throw new InvalidOperationException("Run credential store tests with eng/run_dotnet.py.");
        _root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(artifacts))!, "user-management-store-tests"));
        _directory = Path.Combine(_root, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_directory); _path = Path.Combine(_directory, "users.json");
    }

    /// <summary>调用方先释放服务器租约，清理前再次验证绝对路径属于本用例的任务目录。</summary>
    [TearDown]
    public void DeleteDirectory()
    {
        if (_directory == null) return;
        if (!Path.GetFullPath(_directory).StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The credential test directory escaped its task root.");
        if (File.Exists(_path)) File.SetAttributes(_path, FileAttributes.Normal);
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    /// <summary>重启恢复准确元数据和新密码，账户明文密码从未写入文件；停机后后继服务器可接管租约。</summary>
    [Test]
    public async Task RestartRestoresCredentialsFlagsAndDescriptionsWithoutPersistingPlaintext()
    {
        await using (var server = new UaServer())
        {
            var users = server.EnableUserManagement(Options()); users.AddUser("operator", UserManagementTests.InitialPassword, UserConfigurationMask.MustChangePassword, "initial");
            users.ModifyUser("operator", true, UserManagementTests.NextPassword, true, UserConfigurationMask.Disabled | UserConfigurationMask.NoDelete, true, "updated");
            Assert.Throws<IOException>(() => new UaUserCredentialStore(_path, Options().MaximumStoredBytes));
            var text = File.ReadAllText(_path); Assert.That(text, Does.Not.Contain(UserManagementTests.InitialPassword)); Assert.That(text, Does.Not.Contain(UserManagementTests.NextPassword));
            Assert.That(Directory.EnumerateFiles(_directory, "*.tmp"), Is.Empty);
        }
        await using var restarted = new UaServer(); var restored = restarted.EnableUserManagement(Options()); var record = restored.GetUsers().Single();
        Assert.That(record.Description, Is.EqualTo("updated")); Assert.That(record.UserConfiguration, Is.EqualTo(UserConfigurationMask.Disabled | UserConfigurationMask.NoDelete));
        Assert.That(new UaUserSessionIdentity(restored).Validate("operator", "Changed456!"u8), Is.False);
        restored.ModifyUser("operator", false, null, true, default, false, null);
        Assert.That(UserManagementTests.Proof(restored, "operator", UserManagementTests.NextPassword).Check(), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(new UaUserSessionIdentity(restored).Validate("operator", "Initial123!"u8), Is.False);
        restored.RemoveUser("operator");
    }

    /// <summary>文件写入失败同时保留旧磁盘、旧密码和旧说明，恢复文件权限后相同更改可正常提交。</summary>
    [Test]
    public async Task FailedAtomicReplaceLeavesMemoryAndFileUnchangedAndTheNextWriteSucceeds()
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(Options()); users.AddUser("operator", UserManagementTests.InitialPassword, description: "original");
        var original = File.ReadAllBytes(_path); File.SetAttributes(_path, FileAttributes.ReadOnly);
        try { UserManagementTests.Failure(() => users.ModifyUser("operator", true, UserManagementTests.NextPassword, false, default, true, "rejected"), UaStatusCodes.BadResourceUnavailable); }
        finally { File.SetAttributes(_path, FileAttributes.Normal); }
        Assert.That(File.ReadAllBytes(_path), Is.EqualTo(original)); Assert.That(users.GetUsers().Single().Description, Is.EqualTo("original"));
        Assert.That(UserManagementTests.Proof(users, "operator").Check(), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(new UaUserSessionIdentity(users).Validate("operator", "Changed456!"u8), Is.False); Assert.That(Directory.EnumerateFiles(_directory, "*.tmp"), Is.Empty);
        users.ModifyUser("operator", true, UserManagementTests.NextPassword, false, default, true, "accepted");
        Assert.That(UserManagementTests.Proof(users, "operator", UserManagementTests.NextPassword).Check(), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(users.GetUsers().Single().Description, Is.EqualTo("accepted")); Assert.That(File.ReadAllBytes(_path), Is.Not.EqualTo(original));
    }

    /// <summary>已准备好真实临时文件后取消，最终替换与内存发布都被阻止，下一请求仍可正常提交。</summary>
    [Test]
    public async Task CancellationAfterFilePreparationPreservesTheExactOldDirectoryAndRemovesTheTemporaryFile()
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(Options()); users.AddUser("admin", UserManagementTests.InitialPassword);
        var original = File.ReadAllBytes(_path); using var cancellation = new CancellationTokenSource(); var checks = 0; var prepared = false;
        var context = UserManagementTests.Context(server, UserManagementTests.Proof(users, "admin"), () =>
        {
            if (++checks != 3) return;
            prepared = Directory.EnumerateFiles(_directory, "*.tmp").Any(); cancellation.Cancel();
        });
        var request = new CallMethodRequest
        {
            ObjectId = UaUserManagementIds.InstanceId,
            MethodId = UaUserManagementIds.AddUserInstanceId,
            InputArguments = new[] { UserManagementTests.S("created"), UserManagementTests.S(UserManagementTests.InitialPassword), UaVariant.FromUInt32(0), UserManagementTests.S(null) }
        };
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await server.AddressSpace.CallAuthorizedAsync(request, context, cancellation.Token));
        Assert.That(prepared, Is.True); Assert.That(File.ReadAllBytes(_path), Is.EqualTo(original)); Assert.That(users.GetUsers().Select(item => item.UserName), Is.EqualTo(new[] { "admin" }));
        Assert.That(Directory.EnumerateFiles(_directory, "*.tmp"), Is.Empty);
        users.AddUser("created", UserManagementTests.InitialPassword); Assert.That(users.GetUsers(), Has.Length.EqualTo(2));
    }

    /// <summary>损坏档案、未知合同、重复用户和失控工作因子都整体拒绝，不能覆盖为空；修复原文件即可恢复。</summary>
    [TestCase("truncated")]
    [TestCase("version")]
    [TestCase("unknown")]
    [TestCase("null-user")]
    [TestCase("duplicate")]
    [TestCase("salt")]
    [TestCase("hash")]
    [TestCase("iterations")]
    [TestCase("flags")]
    public async Task InvalidCredentialDocumentsDoNotInstallAModelOrOverwriteTheFile(string fault)
    {
        await using (var initial = new UaServer()) initial.EnableUserManagement(Options()).AddUser("operator", UserManagementTests.InitialPassword);
        var valid = File.ReadAllText(_path); var document = JsonNode.Parse(valid)!; var user = document["Users"]![0]!;
        switch (fault)
        {
            case "version": document["Version"] = 0; break;
            case "unknown": document["Unexpected"] = true; break;
            case "null-user": document["Users"]![0] = null; break;
            case "duplicate": document["Users"]!.AsArray().Add(user.DeepClone()); break;
            case "salt": user["Salt"] = "AA=="; break;
            case "hash": user["Hash"] = "AA=="; break;
            case "iterations": user["Iterations"] = int.MaxValue; break;
            case "flags": user["Configuration"] = uint.MaxValue; break;
        }
        var corrupt = fault == "truncated" ? "{" : document.ToJsonString(); File.WriteAllText(_path, corrupt);
        await using var server = new UaServer(); var version = server.AddressSpace.ModelVersion;
        if (fault is "truncated" or "unknown") Assert.Throws<JsonException>(() => server.EnableUserManagement(Options()));
        else if (fault == "flags") UserManagementTests.Failure(() => server.EnableUserManagement(Options()), UaStatusCodes.BadNotSupported);
        else Assert.Throws<InvalidDataException>(() => server.EnableUserManagement(Options()));
        Assert.That(server.UserManagement, Is.Null); Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(version));
        Assert.That(server.AddressSpace.TryGetNode(UaUserManagementIds.InstanceId, out _), Is.False); Assert.That(File.ReadAllText(_path), Is.EqualTo(corrupt));
        File.WriteAllText(_path, valid); var recovered = server.EnableUserManagement(Options());
        Assert.That(UserManagementTests.Proof(recovered, "operator").Check(), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>文件总预算在保存和加载两侧生效，失败不占用账户名或遗留文件，租约随失败启用正确归还。</summary>
    [Test]
    public async Task FileBudgetsRejectOversizedSaveAndLoadWithoutReplacingExistingData()
    {
        await using (var server = new UaServer())
        {
            var users = server.EnableUserManagement(Options(maximumBytes: 1));
            UserManagementTests.Failure(() => users.AddUser("oversized", UserManagementTests.InitialPassword), UaStatusCodes.BadResourceUnavailable);
            Assert.That(users.GetUsers(), Is.Empty); Assert.That(File.Exists(_path), Is.False); Assert.That(Directory.EnumerateFiles(_directory, "*.tmp"), Is.Empty);
        }
        await using (var valid = new UaServer()) valid.EnableUserManagement(Options()).AddUser("operator", UserManagementTests.InitialPassword);
        var original = File.ReadAllBytes(_path); await using var reader = new UaServer();
        Assert.Throws<InvalidDataException>(() => reader.EnableUserManagement(Options(maximumBytes: original.Length - 1)));
        Assert.That(File.ReadAllBytes(_path), Is.EqualTo(original));
        Assert.That(UserManagementTests.Proof(reader.EnableUserManagement(Options()), "operator").Check(), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>文件选项只指向本例显式路径，迭代数仍经过正式预算验证。</summary>
    private UaUserManagementOptions Options(int maximumBytes = 1024 * 1024) => new()
    {
        CredentialFile = _path,
        PasswordIterations = UaUserCredential.MinimumIterations,
        MaximumStoredBytes = maximumBytes
    };
}
