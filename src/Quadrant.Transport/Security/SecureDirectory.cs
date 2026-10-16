using System.Security.AccessControl;
using System.Security.Principal;

namespace Quadrant.Transport.Security;

/// <summary>
/// A data directory that only this account, SYSTEM and Administrators can read or change, since it holds the list
/// of trusted peers. A directory someone else created first (to plant a trust list) is refused.
/// </summary>
public static class SecureDirectory
{
    private const FileSystemRights FullControl = FileSystemRights.FullControl;
    private const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    /// <summary>Creates <paramref name="path"/> if needed and restricts it to its trusted owners.</summary>
    /// <exception cref="UnauthorizedAccessException">The directory belongs to another account.</exception>
    public static string Prepare(string path)
    {
        var directory = new DirectoryInfo(path);
        using var self = WindowsIdentity.GetCurrent();
        var trusted = new[]
        {
            self.User!,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        };

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in trusted)
            security.AddAccessRule(new FileSystemAccessRule(sid, FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));

        if (directory.Exists)
        {
            var current = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            var owner = current.GetOwner(typeof(SecurityIdentifier));
            if (owner is null || !trusted.Contains(owner))
                throw new UnauthorizedAccessException($"{path} belongs to another account ({Name(owner)}). Delete it, or choose another data directory.");

            // Setting the list again would walk every file in the directory.
            if (Matches(current, trusted))
                return path;
        }
        else
        {
            directory.Create();
        }

        directory.SetAccessControl(security);
        return path;
    }

    /// <summary>The list is protected and grants full control to exactly <paramref name="trusted"/>.</summary>
    private static bool Matches(DirectorySecurity current, SecurityIdentifier[] trusted)
    {
        if (!current.AreAccessRulesProtected)
            return false;

        var rules = current.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        return rules.Count == trusted.Length && trusted.All(sid => rules.Exists(rule =>
            rule.IdentityReference.Equals(sid) && rule.AccessControlType == AccessControlType.Allow && rule.FileSystemRights == FullControl &&
            rule.InheritanceFlags == Inherit && rule.PropagationFlags == PropagationFlags.None));
    }

    private static string Name(IdentityReference? sid)
    {
        try
        {
            return sid?.Translate(typeof(NTAccount)).Value ?? "unknown";
        }
        catch (IdentityNotMappedException)
        {
            return sid!.Value;
        }
    }
}
