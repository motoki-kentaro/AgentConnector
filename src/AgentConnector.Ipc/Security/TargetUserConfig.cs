using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentConnector.Ipc.Protocol;

namespace AgentConnector.Ipc.Security;

public sealed record TargetUserConfig(
    int SchemaVersion,
    SecurityIdentifier TargetUserSid,
    bool AllowRdp);

public sealed record TargetUserConfigLoadResult(
    bool IsSuccess,
    TargetUserConfig? Config,
    string? ErrorCode,
    string SafeMessage)
{
    public static TargetUserConfigLoadResult Ok(TargetUserConfig config) =>
        new(true, config, null, "Target user configuration loaded.");

    public static TargetUserConfigLoadResult Fail(string errorCode, string safeMessage) =>
        new(false, null, errorCode, safeMessage);
}

public static class ConfigErrorCode
{
    public const string Missing = "CONFIG_MISSING";
    public const string InsecurePath = "CONFIG_INSECURE_PATH";
    public const string InvalidSize = "CONFIG_INVALID_SIZE";
    public const string InvalidJson = "CONFIG_INVALID_JSON";
    public const string InvalidSchema = "CONFIG_INVALID_SCHEMA";
    public const string InvalidTargetSid = "CONFIG_INVALID_TARGET_SID";
    public const string UnsupportedRdp = "CONFIG_RDP_NOT_SUPPORTED";
}

public interface IConfigProtectionValidator
{
    TargetUserConfigLoadResult Validate(string filePath, SecurityIdentifier allowedServiceSid);
}

public sealed class WindowsConfigProtectionValidator : IConfigProtectionValidator
{
    // GenericAll | GenericWrite | WriteData | AppendData | WriteEA | WriteAttributes | DeleteChild | Delete | WriteDac | WriteOwner
    private const long WriteOrAdminMask = 0x500D0156;

    public TargetUserConfigLoadResult Validate(string filePath, SecurityIdentifier allowedServiceSid)
    {
        if (allowedServiceSid.Equals(ServiceSidHelper.LocalServiceSid) ||
            allowedServiceSid.Equals(ServiceSidHelper.NetworkServiceSid))
        {
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InsecurePath, "Generic shared service SID is not permitted.");
        }

        string? parentDir = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(parentDir) || !Directory.Exists(parentDir))
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.Missing, "Configuration directory does not exist.");

        var parentInfo = new DirectoryInfo(parentDir);
        if (parentInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InsecurePath, "Configuration directory is a reparse point.");

        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.Missing, "Configuration file does not exist.");

        if (fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InsecurePath, "Configuration file is a reparse point.");

        var dirAclResult = ValidateAcl(parentInfo.GetAccessControl(), allowedServiceSid, "directory");
        if (!dirAclResult.IsSuccess)
            return dirAclResult;

        var fileAclResult = ValidateAcl(fileInfo.GetAccessControl(), allowedServiceSid, "file");
        if (!fileAclResult.IsSuccess)
            return fileAclResult;

        return TargetUserConfigLoadResult.Ok(new TargetUserConfig(1, allowedServiceSid, false));
    }

    internal static TargetUserConfigLoadResult ValidateAcl(
        FileSystemSecurity acl,
        SecurityIdentifier allowedServiceSid,
        string label)
    {
        if (!acl.AreAccessRulesProtected)
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InsecurePath, $"Configuration {label} ACL inheritance is not protected.");

        var owner = acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is null || (!owner.Equals(ServiceSidHelper.SystemSid) && !owner.Equals(ServiceSidHelper.AdministratorsSid)))
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InsecurePath, $"Configuration {label} owner must be SYSTEM or Administrators.");

        var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        foreach (AuthorizationRule rule in rules)
        {
            if (rule is not FileSystemAccessRule fsRule)
                return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InsecurePath, $"Unrecognized ACE type on configuration {label}.");

            if (fsRule.AccessControlType != AccessControlType.Allow)
                continue;

            if (fsRule.IdentityReference is not SecurityIdentifier sid)
                return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InsecurePath, $"Unrecognized ACE identity on configuration {label}.");

            if (sid.Equals(ServiceSidHelper.SystemSid) || sid.Equals(ServiceSidHelper.AdministratorsSid))
                continue;

            if (sid.Equals(allowedServiceSid))
            {
                if (((long)fsRule.FileSystemRights & WriteOrAdminMask) != 0)
                    return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InsecurePath, $"Service SID must have read-only access on configuration {label}.");
                continue;
            }

            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InsecurePath, $"Unexpected Allow ACE on configuration {label}.");
        }

        return TargetUserConfigLoadResult.Ok(new TargetUserConfig(1, allowedServiceSid, false));
    }
}

public static class TargetUserConfigLoader
{
    public static string DefaultConfigPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "AgentConnector",
        "target-user.json");

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowDuplicateProperties = false,
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 4
    };

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 4,
        PropertyNameCaseInsensitive = false
    };

    private sealed record TargetUserConfigDto(
        [property: JsonPropertyName("schemaVersion"), JsonRequired] int SchemaVersion,
        [property: JsonPropertyName("targetUserSid"), JsonRequired] string TargetUserSid,
        [property: JsonPropertyName("allowRdp"), JsonRequired] bool AllowRdp);

    public static TargetUserConfigLoadResult Load(
        string filePath,
        SecurityIdentifier allowedServiceSid,
        IConfigProtectionValidator? protectionValidator = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(allowedServiceSid);

        if (!File.Exists(filePath))
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.Missing, "Target user configuration file not found.");

        var validator = protectionValidator ?? new WindowsConfigProtectionValidator();
        TargetUserConfigLoadResult protectionCheck;
        try
        {
            protectionCheck = validator.Validate(filePath, allowedServiceSid);
        }
        catch (Exception)
        {
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InsecurePath, "Failed to verify configuration file protection.");
        }

        if (!protectionCheck.IsSuccess)
            return protectionCheck;

        byte[] rawBytes;
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length <= 0 || info.Length > IpcProtocolConstants.MaxConfigBytes)
                return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InvalidSize, "Configuration file size out of bounds.");

            rawBytes = File.ReadAllBytes(filePath);
            if (rawBytes.Length <= 0 || rawBytes.Length > IpcProtocolConstants.MaxConfigBytes)
                return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InvalidSize, "Configuration file size out of bounds.");
        }
        catch (Exception)
        {
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InsecurePath, "Failed to read configuration file.");
        }

        return Parse(rawBytes);
    }

    public static TargetUserConfigLoadResult Parse(ReadOnlySpan<byte> utf8Bytes)
    {
        if (utf8Bytes.IsEmpty || utf8Bytes.Length > IpcProtocolConstants.MaxConfigBytes)
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InvalidSize, "Configuration payload size out of bounds.");

        try
        {
            _ = StrictUtf8.GetCharCount(utf8Bytes);
        }
        catch (DecoderFallbackException)
        {
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InvalidJson, "Configuration contains invalid UTF-8.");
        }

        try
        {
            using var doc = JsonDocument.Parse(utf8Bytes.ToArray(), DocumentOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InvalidJson, "Configuration root must be a JSON object.");
        }
        catch (JsonException)
        {
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InvalidJson, "Malformed or duplicate-property JSON in configuration.");
        }

        TargetUserConfigDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<TargetUserConfigDto>(utf8Bytes, SerializerOptions);
        }
        catch (JsonException)
        {
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InvalidSchema, "Configuration schema mismatch or unexpected field.");
        }

        if (dto is null || dto.SchemaVersion != 1)
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InvalidSchema, "Unsupported configuration schemaVersion.");

        if (dto.AllowRdp)
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.UnsupportedRdp, "RDP sessions are not supported in Phase 1-1.");

        SecurityIdentifier sid;
        try
        {
            sid = new SecurityIdentifier(dto.TargetUserSid);
        }
        catch (ArgumentException)
        {
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InvalidTargetSid, "targetUserSid is not a valid SID string.");
        }

        if (!ServiceSidHelper.IsValidTargetUserSid(sid))
            return TargetUserConfigLoadResult.Fail(ConfigErrorCode.InvalidTargetSid, "targetUserSid must be a valid local/domain user account SID.");

        return TargetUserConfigLoadResult.Ok(new TargetUserConfig(dto.SchemaVersion, sid, dto.AllowRdp));
    }
}
