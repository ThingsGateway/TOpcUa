using System;
using System.Linq;
using System.Threading.Tasks;

using NUnit.Framework;

using TOpcUa.Protocol;

namespace TOpcUa.Tests;

/// <summary>标准账户位、密码字符要求及严格编码边界以准确错误和失败后继验证。</summary>
public sealed class UserManagementValidationTests
{
    /// <summary>未知位、未广告能力和相互矛盾组合分别保留标准错误，失败不占用用户名。</summary>
    [TestCase(UserConfigurationMask.Disabled, PasswordOptionsMask.SupportDisableUser, UaStatusCodes.BadNotSupported)]
    [TestCase(UserConfigurationMask.NoDelete, PasswordOptionsMask.SupportDisableDeleteForUser, UaStatusCodes.BadNotSupported)]
    [TestCase(UserConfigurationMask.NoChangeByUser, PasswordOptionsMask.SupportNoChangeForUser, UaStatusCodes.BadNotSupported)]
    [TestCase(UserConfigurationMask.MustChangePassword, PasswordOptionsMask.SupportInitialPasswordChange, UaStatusCodes.BadNotSupported)]
    [TestCase(UserConfigurationMask.NoChangeByUser | UserConfigurationMask.MustChangePassword, default(PasswordOptionsMask), UaStatusCodes.BadConfigurationError)]
    public async Task UnsupportedAndConflictingConfigurationLeavesTheNameAvailable(UserConfigurationMask configuration, PasswordOptionsMask removed, uint status)
    {
        var supported = UserManagementTests.Options().PasswordOptions;
        await using var server = new UaServer(); var users = server.EnableUserManagement(new() { PasswordIterations = UaUserCredential.MinimumIterations, PasswordOptions = supported & ~removed });
        UserManagementTests.Failure(() => users.AddUser("operator", UserManagementTests.InitialPassword, configuration), status);
        Assert.That(users.GetUsers(), Is.Empty); users.AddUser("operator", UserManagementTests.InitialPassword);
        Assert.That(UserManagementTests.Proof(users, "operator").IsRestricted, Is.False);
    }

    /// <summary>密码长度的两个准确端点和四种字符要求真实参与设密；非ASCII大写不能代替ASCII要求。</summary>
    [TestCase("short", "Ab1!")]
    [TestCase("long", "Ab1!xxxxxx")]
    [TestCase("upper", "ab1!xxxx")]
    [TestCase("lower", "AB1!XXXX")]
    [TestCase("digit", "Ab!!xxxx")]
    [TestCase("special", "Ab12xxxx")]
    [TestCase("unicode-upper", "Éb1!xxxx")]
    [TestCase("surrogate", "\ud800b1!xxxx", TestName = "UserPasswordPolicy_RejectsInvalidUtf16")]
    public async Task InvalidPasswordsPreserveTheOldCredentialAndAllowAnExactBoundarySuccessor(string category, string password)
    {
        Assert.That(category, Is.Not.Empty);
        await using var server = new UaServer(); var users = server.EnableUserManagement(new()
        {
            MinimumPasswordLength = 8,
            MaximumPasswordLength = 9,
            PasswordIterations = UaUserCredential.MinimumIterations,
            PasswordOptions = PasswordOptionsMask.RequiresUpperCaseCharacters | PasswordOptionsMask.RequiresLowerCaseCharacters
                | PasswordOptionsMask.RequiresDigitCharacters | PasswordOptionsMask.RequiresSpecialCharacters
        });
        users.AddUser("operator", "Ab1!xxxx");
        UserManagementTests.Failure(() => users.ModifyUser("operator", true, password, false, default, false, null), UaStatusCodes.BadOutOfRange);
        Assert.That(UserManagementTests.Proof(users, "operator", "Ab1!xxxx").Check(), Is.EqualTo(UaStatusCodes.Good));
        users.ModifyUser("operator", true, "Ab1!xxxxx", false, default, false, null);
        Assert.That(UserManagementTests.Proof(users, "operator", "Ab1!xxxxx").Check(), Is.EqualTo(UaStatusCodes.Good));
        Assert.That(new UaUserSessionIdentity(users).Validate("operator", "Ab1!xxxx"u8), Is.False);
    }

    /// <summary>特殊字符按完整Unicode标量判断；补充平面字母不能因为含代理对而被当成符号。</summary>
    [TestCase("Ab12xxx€", true)]
    [TestCase("Ab12xxx ", true)]
    [TestCase("Ab12xx😀", true)]
    [TestCase("Ab12xxxé", false)]
    [TestCase("Ab12xx𐐀", false)]
    public async Task SpecialCharacterPolicyAcceptsUnicodeNonAlphanumericsWithoutMisclassifyingSupplementaryLetters(string password, bool accepted)
    {
        await using var server = new UaServer();
        var users = server.EnableUserManagement(new()
        {
            PasswordIterations = UaUserCredential.MinimumIterations,
            PasswordOptions = PasswordOptionsMask.RequiresSpecialCharacters
        });
        if (accepted) users.AddUser("unicode", password);
        else
        {
            UserManagementTests.Failure(() => users.AddUser("unicode", password), UaStatusCodes.BadOutOfRange);
            Assert.That(users.GetUsers(), Is.Empty);
            users.AddUser("unicode", password + "!");
        }
        Assert.That(UserManagementTests.Proof(users, "unicode", accepted ? password : password + "!").Check(), Is.EqualTo(UaStatusCodes.Good));
    }

    /// <summary>用户名精确保留大小写、UTF8边界和容量，缺失或重复均拒绝且不破坏其它账户。</summary>
    [Test]
    public async Task TextCapacityDuplicateAndMissingUsersHaveExactFailureStatesAndRecoverAfterRemoval()
    {
        await using var server = new UaServer(); var users = server.EnableUserManagement(new() { MaximumUsers = 2, MaximumTextBytes = 6, PasswordIterations = UaUserCredential.MinimumIterations });
        users.AddUser("用户", UserManagementTests.InitialPassword, description: "说明");
        UserManagementTests.Failure(() => users.AddUser("用户", UserManagementTests.InitialPassword), UaStatusCodes.BadAlreadyExists);
        UserManagementTests.Failure(() => users.AddUser("用户名", UserManagementTests.InitialPassword), UaStatusCodes.BadOutOfRange);
        UserManagementTests.Failure(() => users.AddUser("", UserManagementTests.InitialPassword), UaStatusCodes.BadInvalidArgument);
        UserManagementTests.Failure(() => users.AddUser("bad\ud800", UserManagementTests.InitialPassword), UaStatusCodes.BadOutOfRange);
        UserManagementTests.Failure(() => users.AddUser("next", UserManagementTests.InitialPassword, (UserConfigurationMask)uint.MaxValue), UaStatusCodes.BadNotSupported);
        UserManagementTests.Failure(() => users.ModifyUser("none", false, null, false, default, false, null), UaStatusCodes.BadNotFound);
        UserManagementTests.Failure(() => users.RemoveUser("none"), UaStatusCodes.BadNotFound);
        users.AddUser("User", UserManagementTests.InitialPassword);
        UserManagementTests.Failure(() => users.AddUser("user", UserManagementTests.InitialPassword), UaStatusCodes.BadResourceUnavailable);
        Assert.That(new UaUserSessionIdentity(users).Validate("user", "Initial123!"u8), Is.False);
        users.RemoveUser("User"); users.AddUser("user", UserManagementTests.InitialPassword);
        Assert.That(users.GetUsers().Select(item => item.UserName), Is.EquivalentTo(new[] { "用户", "user" }));
    }

    /// <summary>严格PBKDF2-SHA256与Python hashlib独立固定向量一致，非法UTF8、错密码和超长输入均不被接受。</summary>
    [Test]
    public void PasswordVerificationMatchesAnIndependentFrozenVectorAndDoesNotAcceptInvalidUtf8()
    {
        var salt = Enumerable.Range(0, UaUserCredential.SaltLength).Select(value => (byte)value).ToArray();
        var record = new UaStoredUser
        {
            UserName = "vector",
            Salt = salt,
            Iterations = UaUserCredential.MinimumIterations,
            Hash = Convert.FromHexString("0116FE3D8C2B41CF68BA490294F72D241A4AA6E7492F13840C0AF35D462FE50C")
        };
        Assert.That(UaUserCredential.Verify(record, "Initial123!"u8, UserManagementTests.Options()), Is.True);
        Assert.That(UaUserCredential.Verify(record, "Wrong123!"u8, UserManagementTests.Options()), Is.False);
        Assert.That(UaUserCredential.Verify(record, new byte[] { 0xc0, 0xaf }, UserManagementTests.Options()), Is.False);
        Assert.That(UaUserCredential.Verify(record, new byte[1024], UserManagementTests.Options()), Is.False);
        var first = UaUserCredential.Create("a", UserManagementTests.InitialPassword, default, null, UserManagementTests.Options());
        var second = UaUserCredential.Create("b", UserManagementTests.InitialPassword, default, null, UserManagementTests.Options());
        Assert.That(first.Salt, Is.Not.EqualTo(second.Salt)); Assert.That(first.Hash, Is.Not.EqualTo(second.Hash));
        Assert.That(UaUserCredential.Verify(first, "Initial123!"u8, UserManagementTests.Options()), Is.True);
        Assert.That(UaUserCredential.Verify(second, "Initial123!"u8, UserManagementTests.Options()), Is.True);
    }

    /// <summary>无说明能力的服务器不能录入说明；false选择位仍忽略其占位内容。</summary>
    [Test]
    public async Task UnadvertisedDescriptionAndInvalidOptionsFailBeforeAnyModelOrAccountIsPublished()
    {
        await using var server = new UaServer(); var version = server.AddressSpace.ModelVersion;
        Assert.Throws<ArgumentOutOfRangeException>(() => server.EnableUserManagement(new() { MinimumPasswordLength = 12, MaximumPasswordLength = 8 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => server.EnableUserManagement(new() { PasswordOptions = (PasswordOptionsMask)uint.MaxValue }));
        Assert.That(server.UserManagement, Is.Null); Assert.That(server.AddressSpace.ModelVersion, Is.EqualTo(version));
        var users = server.EnableUserManagement(new() { PasswordOptions = default, PasswordIterations = UaUserCredential.MinimumIterations });
        UserManagementTests.Failure(() => users.AddUser("operator", UserManagementTests.InitialPassword, description: "description"), UaStatusCodes.BadNotSupported);
        users.AddUser("operator", UserManagementTests.InitialPassword); users.ModifyUser("operator", false, null, false, default, false, "ignored");
        Assert.That(users.GetUsers().Single().Description, Is.Null);
    }
}
