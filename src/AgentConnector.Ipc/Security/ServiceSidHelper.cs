using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace AgentConnector.Ipc.Security;

public static class ServiceSidHelper
{
    public const string DefaultServiceName = "AgentConnector";

    private static readonly HashSet<uint> DisallowedDomainGroupRids =
    [
        512, // Domain Admins
        513, // Domain Users
        514, // Domain Guests
        515, // Domain Computers
        516, // Domain Controllers
        517, // Cert Publishers
        518, // Schema Admins
        519, // Enterprise Admins
        520, // Group Policy Creator Owners
        521, // Read-only Domain Controllers
        522, // Cloneable Domain Controllers
        526, // Key Admins
        527, // Enterprise Key Admins
        553  // RAS and IAS Servers
    ];

    public static SecurityIdentifier AgentConnectorServiceSid { get; } = ComputeServiceSid(DefaultServiceName);

    public static SecurityIdentifier SystemSid { get; } = new(WellKnownSidType.LocalSystemSid, null);
    public static SecurityIdentifier AdministratorsSid { get; } = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    public static SecurityIdentifier LocalServiceSid { get; } = new(WellKnownSidType.LocalServiceSid, null);
    public static SecurityIdentifier NetworkServiceSid { get; } = new(WellKnownSidType.NetworkServiceSid, null);
    public static SecurityIdentifier NetworkSid { get; } = new(WellKnownSidType.NetworkSid, null);
    public static SecurityIdentifier AnonymousSid { get; } = new(WellKnownSidType.AnonymousSid, null);
    public static SecurityIdentifier OwnerRightsSid { get; } = new("S-1-3-4");
    public static SecurityIdentifier WorldSid { get; } = new(WellKnownSidType.WorldSid, null);
    public static SecurityIdentifier AuthenticatedUsersSid { get; } = new(WellKnownSidType.AuthenticatedUserSid, null);
    public static SecurityIdentifier BuiltinUsersSid { get; } = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>
    /// Computes the Windows NT SERVICE SID (S-1-5-80-...) using the documented SHA-1 formula
    /// over the upper-case UTF-16LE service name.
    /// </summary>
    public static SecurityIdentifier ComputeServiceSid(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        byte[] bytes = Encoding.Unicode.GetBytes(serviceName.ToUpperInvariant());
        byte[] hash = SHA1.HashData(bytes);
        var parts = new string[5];
        for (int i = 0; i < 5; i++)
        {
            uint subAuthority = BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(i * 4, 4));
            parts[i] = subAuthority.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return new SecurityIdentifier("S-1-5-80-" + string.Join('-', parts));
    }

    public static bool IsServiceSid(SecurityIdentifier sid) =>
        sid.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal);

    public static bool IsValidTargetUserSid(SecurityIdentifier? sid)
    {
        if (sid is null)
            return false;

        if (!sid.IsAccountSid())
            return false;

        // Require a local/domain account SID of the form S-1-5-21-<d1>-<d2>-<d3>-<rid> (8 components).
        string value = sid.Value;
        if (!value.StartsWith("S-1-5-21-", StringComparison.Ordinal))
            return false;

        string[] parts = value.Split('-');
        if (parts.Length != 8)
            return false;

        if (!uint.TryParse(parts[7], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint rid))
            return false;

        if (DisallowedDomainGroupRids.Contains(rid))
            return false;

        return true;
    }

    public static bool CurrentProcessHasSid(SecurityIdentifier sid)
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        if (identity.User is not null && identity.User.Equals(sid))
            return true;

        if (identity.Groups is not null)
        {
            foreach (var group in identity.Groups)
            {
                if (group.Equals(sid))
                    return true;
            }
        }

        return false;
    }
}
