using System.Security.AccessControl;
using System.Security.Principal;

namespace Quadrant.Transport.Security;

/// <summary>
/// A data directory that only this account, SYSTEM and Administrators can read or change. A directory someone else
/// created first, or a link to another directory, is refused, so nobody can plant files for a trusted process to read.
/// </summary>
public static class SecureDirectory
{
    private const FileSystemRights FullControl = FileSystemRights.FullControl;
    private const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    /// <summary>
    /// <c>%ProgramData%\Quadrant</c>, the parent of the service's and its agent's data. ProgramData lets every user
    /// create folders, so this one is secured too before anything in it.
    /// </summary>
    public static string MachineRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Quadrant");

    /// <summary>
    /// Creates <paramref name="path"/> if needed and restricts it to its trusted owners. Inside <see cref="MachineRoot"/>,
    /// every directory from the root down is secured the same way.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">A directory belongs to another account, or is a link.</exception>
    public static string Prepare(string path)
    {
        using var self = WindowsIdentity.GetCurrent();
        var trusted = new[]
        {
            self.User!,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        }.Distinct().ToArray();

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in trusted)
            security.AddAccessRule(new FileSystemAccessRule(sid, FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = MachineRoot;
        if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            var directory = root;
            Secure(directory, trusted, security);
            foreach (var name in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar))
            {
                directory = Path.Combine(directory, name);
                Secure(directory, trusted, security);
            }
        }
        else
        {
            Secure(full, trusted, security);
        }

        return path;
    }

    private static void Secure(string path, SecurityIdentifier[] trusted, DirectorySecurity security)
    {
        // Created with its access list in place, so nobody can open it in between. Does nothing if it already exists.
        var directory = new DirectoryInfo(path);
        if (!directory.Exists)
        {
            directory.Create(security);
            directory.Refresh();
        }

        // The attributes are the link's own, while the access list below would be the target's.
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException($"{path} is a link to another folder. Delete it, or choose another data directory.");

        var current = directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var owner = current.GetOwner(typeof(SecurityIdentifier));
        if (owner is null || !trusted.Contains(owner))
            throw new UnauthorizedAccessException($"{path} belongs to another account ({Name(owner)}). Delete it, or choose another data directory.");

        // Setting the list again would walk every file in the directory.
        if (!Matches(current, trusted))
            directory.SetAccessControl(security);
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
