using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AgentConnector.Ipc.Security;

public static class IpcPipeRights
{
    /// <summary>
    /// Exact client access mask granted to the single registered target user.
    /// Explicitly excludes CreateNewInstance (0x00000004), WriteExtendedAttributes, WriteAttributes,
    /// Delete, ChangePermissions, and TakeOwnership.
    /// Note: NamedPipeClientStream(PipeDirection.InOut) requests GENERIC_WRITE which includes
    /// FILE_CREATE_PIPE_INSTANCE and will fail with ERROR_ACCESS_DENIED under this DACL.
    /// Clients MUST request this exact PipeAccessRights mask instead.
    /// </summary>
    public const PipeAccessRights ClientAllowedRights =
        PipeAccessRights.ReadData |
        PipeAccessRights.WriteData |
        PipeAccessRights.ReadAttributes |
        PipeAccessRights.Synchronize;

    /// <summary>
    /// Restricts implicit rights granted to the object owner via OWNER RIGHTS (S-1-3-4).
    /// Suppresses implicit WRITE_DAC (ChangePermissions) so ownership alone cannot alter the pipe DACL.
    /// .NET PipeAccessRule includes Synchronize on Allow rules.
    /// The dedicated Service SID still holds explicit FullControl.
    /// </summary>
    public const PipeAccessRights OwnerRightsAllowed = PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize;
}

public static class PipeSecurityBuilder
{
    /// <summary>
    /// Builds an explicit, inheritance-protected DACL for the named pipe.
    /// Rejects generic shared service accounts (S-1-5-19/S-1-5-20) and broad groups as server principal.
    /// Note: The actual object owner SID is not forced with SetOwner because doing so fails without
    /// token ownership privileges for the Service SID; OWNER RIGHTS (S-1-3-4) suppresses implicit WRITE_DAC.
    /// </summary>
    public static PipeSecurity Build(SecurityIdentifier serverPrincipalSid, SecurityIdentifier targetUserSid)
    {
        ArgumentNullException.ThrowIfNull(serverPrincipalSid);
        ArgumentNullException.ThrowIfNull(targetUserSid);

        if (!ServiceSidHelper.IsValidTargetUserSid(targetUserSid))
            throw new ArgumentException("Target user SID must be a valid local/domain user account SID.", nameof(targetUserSid));

        if (!IsAllowedServerPrincipal(serverPrincipalSid))
            throw new ArgumentException("Server principal SID must be a dedicated Service SID (S-1-5-80-...) or explicit test account SID, not a shared account or group.", nameof(serverPrincipalSid));

        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        // Explicit denies first for remote and anonymous callers.
        security.AddAccessRule(new PipeAccessRule(ServiceSidHelper.NetworkSid, PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(ServiceSidHelper.AnonymousSid, PipeAccessRights.FullControl, AccessControlType.Deny));

        // Suppress implicit WRITE_DAC (ChangePermissions) granted solely by object ownership.
        security.AddAccessRule(new PipeAccessRule(ServiceSidHelper.OwnerRightsSid, IpcPipeRights.OwnerRightsAllowed, AccessControlType.Allow));

        // Server principal gets full control (including CreateNewInstance for subsequent standby instances).
        security.AddAccessRule(new PipeAccessRule(serverPrincipalSid, PipeAccessRights.FullControl, AccessControlType.Allow));

        // Target user gets strictly client-side read/write rights without CreateNewInstance.
        if (!targetUserSid.Equals(serverPrincipalSid))
        {
            security.AddAccessRule(new PipeAccessRule(targetUserSid, IpcPipeRights.ClientAllowedRights, AccessControlType.Allow));
        }

        return security;
    }

    /// <summary>
    /// Test-only helper that produces a DACL where the single target user has only ClientAllowedRights
    /// (no CreateNewInstance) and OWNER RIGHTS restricts implicit owner rights to ReadPermissions,
    /// so non-admin single-user automated tests can prove real Windows kernel rejection of
    /// PipeDirection.InOut (GENERIC_WRITE) and owner-only ChangePermissions (WRITE_DAC).
    /// </summary>
    internal static PipeSecurity BuildClientOnlyForTesting(SecurityIdentifier targetUserSid)
    {
        if (!ServiceSidHelper.IsValidTargetUserSid(targetUserSid))
            throw new ArgumentException("Invalid target user SID.", nameof(targetUserSid));

        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(ServiceSidHelper.NetworkSid, PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(ServiceSidHelper.AnonymousSid, PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(ServiceSidHelper.OwnerRightsSid, IpcPipeRights.OwnerRightsAllowed, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(targetUserSid, IpcPipeRights.ClientAllowedRights, AccessControlType.Allow));
        return security;
    }

    private static bool IsAllowedServerPrincipal(SecurityIdentifier sid)
    {
        if (sid.Equals(ServiceSidHelper.LocalServiceSid) ||
            sid.Equals(ServiceSidHelper.NetworkServiceSid) ||
            sid.Equals(ServiceSidHelper.WorldSid) ||
            sid.Equals(ServiceSidHelper.AuthenticatedUsersSid) ||
            sid.Equals(ServiceSidHelper.BuiltinUsersSid) ||
            sid.Equals(ServiceSidHelper.NetworkSid) ||
            sid.Equals(ServiceSidHelper.AnonymousSid))
        {
            return false;
        }

        return ServiceSidHelper.IsServiceSid(sid) || ServiceSidHelper.IsValidTargetUserSid(sid);
    }
}
