using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace PvOutput.Core.Storage;

/// <summary>Writes a file that holds secrets, which nobody else can read at any moment.</summary>
public static class SecretFile
{
    /// <summary>
    /// Creates the file for Administrators and SYSTEM only (and the current user, if this isn't run as administrator, who
    /// couldn't open it otherwise). Throws if it already exists.
    /// </summary>
    public static void CreateNew(string path, string text)
    {
        using var stream = OperatingSystem.IsWindows() ? CreateOnWindows(path)
            : new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(text);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static FileStream CreateOnWindows(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        List<SecurityIdentifier> allowed =
            [new(WellKnownSidType.BuiltinAdministratorsSid, null), new(WellKnownSidType.LocalSystemSid, null)];
        if (!Environment.IsPrivilegedProcess && WindowsIdentity.GetCurrent().User is { } user) allowed.Add(user);
        foreach (var sid in allowed)
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        // The permissions are part of creating the file, so there's no moment when it has others.
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security);
    }
}
