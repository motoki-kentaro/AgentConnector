using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using AgentConnector.Ipc.Protocol;
using AgentConnector.Ipc.Security;
using Xunit;

namespace AgentConnector.Ipc.Tests;

/// <summary>
/// Unit and policy tests (mocked WTS/token snapshots and ACL object checks; not a substitute for real SCM/multi-account UAT).
/// </summary>
public sealed class IpcSecurityTests
{
    private static readonly SecurityIdentifier TargetUser = new("S-1-5-21-1000000000-2000000000-3000000000-1001");
    private static readonly SecurityIdentifier OtherUser = new("S-1-5-21-1000000000-2000000000-3000000000-1002");

    [Fact]
    public void ComputeServiceSid_MatchesWindowsScShowSidFormula()
    {
        var sid = ServiceSidHelper.ComputeServiceSid("AgentConnector");
        Assert.Equal("S-1-5-80-606123155-3392628143-1434798452-1896276675-2219041973", sid.Value);
        Assert.Equal(ServiceSidHelper.AgentConnectorServiceSid, sid);
    }

    [Fact]
    public void PipeSecurityBuilder_BuildsExplicitDaclWithoutClientCreateInstance()
    {
        var serviceSid = ServiceSidHelper.AgentConnectorServiceSid;
        var security = PipeSecurityBuilder.Build(serviceSid, TargetUser);
        Assert.True(security.AreAccessRulesProtected);

        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Deny && r.IdentityReference.Equals(ServiceSidHelper.NetworkSid));
        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Deny && r.IdentityReference.Equals(ServiceSidHelper.AnonymousSid));

        // M-01: OWNER RIGHTS (S-1-3-4) restricts implicit owner rights to ReadPermissions | Synchronize only (no WRITE_DAC).
        var ownerRightsRule = Assert.Single(rules, r => r.AccessControlType == AccessControlType.Allow && r.IdentityReference.Equals(ServiceSidHelper.OwnerRightsSid));
        Assert.Equal(IpcPipeRights.OwnerRightsAllowed, ownerRightsRule.PipeAccessRights);
        Assert.Equal(PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize, ownerRightsRule.PipeAccessRights);
        Assert.False(ownerRightsRule.PipeAccessRights.HasFlag(PipeAccessRights.ChangePermissions));
        Assert.False(ownerRightsRule.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));
        Assert.False(ownerRightsRule.PipeAccessRights.HasFlag(PipeAccessRights.WriteData));
        Assert.False(ownerRightsRule.PipeAccessRights.HasFlag(PipeAccessRights.ReadData));

        Assert.Contains(rules, r => r.AccessControlType == AccessControlType.Allow && r.IdentityReference.Equals(serviceSid) && r.PipeAccessRights == PipeAccessRights.FullControl);

        var clientRule = Assert.Single(rules, r => r.AccessControlType == AccessControlType.Allow && r.IdentityReference.Equals(TargetUser));
        Assert.Equal(IpcPipeRights.ClientAllowedRights, clientRule.PipeAccessRights);
        Assert.False(clientRule.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));
        Assert.False(clientRule.PipeAccessRights.HasFlag(PipeAccessRights.Delete));
        Assert.False(clientRule.PipeAccessRights.HasFlag(PipeAccessRights.ChangePermissions));
        Assert.False(clientRule.PipeAccessRights.HasFlag(PipeAccessRights.TakeOwnership));

        Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(ServiceSidHelper.WorldSid));
        Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(ServiceSidHelper.BuiltinUsersSid));
        Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(ServiceSidHelper.AuthenticatedUsersSid));
        Assert.DoesNotContain(rules, r => r.IdentityReference.Equals(ServiceSidHelper.LocalServiceSid));
    }

    [Fact]
    public void PipeSecurityBuilder_RejectsGenericLocalServiceAndInvalidTargetSids()
    {
        Assert.Throws<ArgumentException>(() => PipeSecurityBuilder.Build(ServiceSidHelper.LocalServiceSid, TargetUser));
        Assert.Throws<ArgumentException>(() => PipeSecurityBuilder.Build(ServiceSidHelper.NetworkServiceSid, TargetUser));
        Assert.Throws<ArgumentException>(() => PipeSecurityBuilder.Build(ServiceSidHelper.WorldSid, TargetUser));
        Assert.Throws<ArgumentException>(() => PipeSecurityBuilder.Build(ServiceSidHelper.AgentConnectorServiceSid, ServiceSidHelper.WorldSid));
        Assert.Throws<ArgumentException>(() => PipeSecurityBuilder.Build(ServiceSidHelper.AgentConnectorServiceSid, ServiceSidHelper.BuiltinUsersSid));
        Assert.Throws<ArgumentException>(() => PipeSecurityBuilder.Build(ServiceSidHelper.AgentConnectorServiceSid, ServiceSidHelper.LocalServiceSid));
    }

    [Fact]
    public void TargetUserConfig_ParseAcceptsValidAndRejectsInvalidConfigs()
    {
        string valid = $"{{\"schemaVersion\":1,\"targetUserSid\":\"{TargetUser.Value}\",\"allowRdp\":false}}";
        var ok = TargetUserConfigLoader.Parse(Encoding.UTF8.GetBytes(valid));
        Assert.True(ok.IsSuccess);
        Assert.Equal(TargetUser, ok.Config!.TargetUserSid);

        string[] invalid =
        [
            "{}",
            $"{{\"schemaVersion\":2,\"targetUserSid\":\"{TargetUser.Value}\",\"allowRdp\":false}}",
            $"{{\"schemaVersion\":1,\"targetUserSid\":\"{TargetUser.Value}\",\"allowRdp\":true}}",
            $"{{\"schemaVersion\":1,\"targetUserSid\":\"S-1-1-0\",\"allowRdp\":false}}",
            $"{{\"schemaVersion\":1,\"targetUserSid\":\"S-1-5-19\",\"allowRdp\":false}}",
            $"{{\"schemaVersion\":1,\"targetUserSid\":\"S-1-5-21-1000-2000-3000-513\",\"allowRdp\":false}}",
            $"{{\"schemaVersion\":1,\"targetUserSid\":\"{TargetUser.Value}\",\"allowRdp\":false,\"extra\":1}}",
            $"{{\"schemaVersion\":1,\"targetUserSid\":\"{TargetUser.Value}\",\"targetUserSid\":\"{OtherUser.Value}\",\"allowRdp\":false}}"
        ];

        foreach (var json in invalid)
        {
            var res = TargetUserConfigLoader.Parse(Encoding.UTF8.GetBytes(json));
            Assert.False(res.IsSuccess, $"Expected rejection for: {json}");
        }
    }

    [Fact]
    public void TargetUserConfig_MissingFileFailsClosed()
    {
        string missingPath = Path.Combine(Path.GetTempPath(), "agentconnector-missing-" + Guid.NewGuid().ToString("N"), "target-user.json");
        var res = TargetUserConfigLoader.Load(missingPath, ServiceSidHelper.AgentConnectorServiceSid);
        Assert.False(res.IsSuccess);
        Assert.Equal(ConfigErrorCode.Missing, res.ErrorCode);
    }

    [Fact]
    public void ClientAccessPolicy_EnforcesSidElevationSessionAndUniqueness()
    {
        var activeConsoleWts = new WtsStateSnapshot(true, 1, [
            new WtsSessionSnapshot(0, "Disconnected", null, null, null, "Unknown"),
            new WtsSessionSnapshot(1, "Active", "HOST", "user", TargetUser, "Console")
        ]);

        var goodToken = new ClientTokenSnapshot(TargetUser, 1, 0x1234UL, false, false, TokenImpersonationLevel.Identification);
        Assert.True(ClientAccessPolicy.Evaluate(TargetUser, 4242, 1, goodToken, activeConsoleWts).IsAllowed);

        // Unregistered SID
        var wrongSid = goodToken with { UserSid = OtherUser };
        Assert.Equal(IpcErrorCode.AuthFailed, ClientAccessPolicy.Evaluate(TargetUser, 4242, 1, wrongSid, activeConsoleWts).ErrorCode);

        // Elevated token
        var elevated = goodToken with { IsElevated = true };
        Assert.Equal(IpcErrorCode.AuthFailed, ClientAccessPolicy.Evaluate(TargetUser, 4242, 1, elevated, activeConsoleWts).ErrorCode);

        // Network SID
        var network = goodToken with { HasNetworkSid = true };
        Assert.Equal(IpcErrorCode.AuthFailed, ClientAccessPolicy.Evaluate(TargetUser, 4242, 1, network, activeConsoleWts).ErrorCode);

        // Wrong impersonation level
        var imp = goodToken with { ImpersonationLevel = TokenImpersonationLevel.Impersonation };
        Assert.Equal(IpcErrorCode.AuthFailed, ClientAccessPolicy.Evaluate(TargetUser, 4242, 1, imp, activeConsoleWts).ErrorCode);

        // Session 0
        Assert.Equal(IpcErrorCode.SessionInvalid, ClientAccessPolicy.Evaluate(TargetUser, 4242, 0, goodToken with { TokenSessionId = 0 }, activeConsoleWts).ErrorCode);

        // Mismatched pipe vs token session
        Assert.Equal(IpcErrorCode.SessionInvalid, ClientAccessPolicy.Evaluate(TargetUser, 4242, 2, goodToken, activeConsoleWts).ErrorCode);

        // WTS unavailable
        Assert.Equal(IpcErrorCode.SessionInvalid, ClientAccessPolicy.Evaluate(TargetUser, 4242, 1, goodToken, new WtsStateSnapshot(false, 1, [])).ErrorCode);

        // RDP session
        var rdpWts = new WtsStateSnapshot(true, 1, [new WtsSessionSnapshot(1, "Active", "HOST", "user", TargetUser, "RDP")]);
        Assert.Equal(IpcErrorCode.SessionInvalid, ClientAccessPolicy.Evaluate(TargetUser, 4242, 1, goodToken, rdpWts).ErrorCode);

        // Ambiguous multiple active sessions for target user
        var ambiguousWts = new WtsStateSnapshot(true, 1, [
            new WtsSessionSnapshot(1, "Active", "HOST", "user", TargetUser, "Console"),
            new WtsSessionSnapshot(2, "Active", "HOST", "user", TargetUser, "RDP")
        ]);
        Assert.Equal(IpcErrorCode.SessionInvalid, ClientAccessPolicy.Evaluate(TargetUser, 4242, 1, goodToken, ambiguousWts).ErrorCode);

        // Fast user switching: active console moved to session 2
        var switchedWts = new WtsStateSnapshot(true, 2, [
            new WtsSessionSnapshot(1, "Disconnected", "HOST", "user", TargetUser, "Console"),
            new WtsSessionSnapshot(2, "Active", "HOST", "other", OtherUser, "Console")
        ]);
        Assert.Equal(IpcErrorCode.SessionInvalid, ClientAccessPolicy.Evaluate(TargetUser, 4242, 1, goodToken, switchedWts).ErrorCode);
    }

    [Fact]
    public void ConfigAclValidator_AcceptsReadOnlyServiceSidAndRejectsWritableOrLocalService()
    {
        var serviceSid = ServiceSidHelper.AgentConnectorServiceSid;

        var good = new FileSecurity();
        good.SetOwner(ServiceSidHelper.AdministratorsSid);
        good.SetAccessRuleProtection(true, false);
        good.AddAccessRule(new FileSystemAccessRule(ServiceSidHelper.SystemSid, FileSystemRights.FullControl, AccessControlType.Allow));
        good.AddAccessRule(new FileSystemAccessRule(ServiceSidHelper.AdministratorsSid, FileSystemRights.FullControl, AccessControlType.Allow));
        good.AddAccessRule(new FileSystemAccessRule(serviceSid, FileSystemRights.Read, AccessControlType.Allow));
        Assert.True(WindowsConfigProtectionValidator.ValidateAcl(good, serviceSid, "file").IsSuccess);

        var writable = new FileSecurity();
        writable.SetOwner(ServiceSidHelper.AdministratorsSid);
        writable.SetAccessRuleProtection(true, false);
        writable.AddAccessRule(new FileSystemAccessRule(ServiceSidHelper.AdministratorsSid, FileSystemRights.FullControl, AccessControlType.Allow));
        writable.AddAccessRule(new FileSystemAccessRule(serviceSid, FileSystemRights.Modify, AccessControlType.Allow));
        Assert.False(WindowsConfigProtectionValidator.ValidateAcl(writable, serviceSid, "file").IsSuccess);

        var sharedLocalService = new FileSecurity();
        sharedLocalService.SetOwner(ServiceSidHelper.AdministratorsSid);
        sharedLocalService.SetAccessRuleProtection(true, false);
        sharedLocalService.AddAccessRule(new FileSystemAccessRule(ServiceSidHelper.AdministratorsSid, FileSystemRights.FullControl, AccessControlType.Allow));
        sharedLocalService.AddAccessRule(new FileSystemAccessRule(ServiceSidHelper.LocalServiceSid, FileSystemRights.Read, AccessControlType.Allow));
        Assert.False(WindowsConfigProtectionValidator.ValidateAcl(sharedLocalService, serviceSid, "file").IsSuccess);
    }
}
