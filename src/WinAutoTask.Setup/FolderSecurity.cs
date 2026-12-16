using System.Security.AccessControl;
using System.Security.Principal;

namespace WinAutoTask.Setup;

public sealed class SetupReviewException(string message) : Exception(message);

/// <summary>Link checks and protected ACLs for the program and data folders.</summary>
public static class FolderSecurity
{
    static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>Rejects the path and any existing parent that is a junction, symbolic link or other reparse point.</summary>
    public static void RejectLinkedPath(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current != null; current = current.Parent)
        {
            if (current.Exists && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new SetupReviewException("Linked folder in path: " + current.FullName);
        }
    }

    /// <summary>Walks a tree without following links and rejects any reparse point inside it.</summary>
    public static void RejectLinksInside(string root)
    {
        if (!Directory.Exists(root)) return;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.Count > 0)
        {
            foreach (var entry in pending.Pop().EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false }))
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new SetupReviewException("Unexpected link: " + entry.FullName);
                if (entry is DirectoryInfo directory) pending.Push(directory);
            }
        }
    }

    /// <summary>An existing data root must already be protected and owned by SYSTEM or Administrators.</summary>
    public static void RequireTrustedExistingDataRoot(string dataRoot)
    {
        RejectLinkedPath(dataRoot);
        if (!Directory.Exists(dataRoot)) return;
        var acl = new DirectoryInfo(dataRoot).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var owner = acl.GetOwner(typeof(SecurityIdentifier));
        if (!acl.AreAccessRulesProtected || (owner != System && owner != Administrators))
            throw new SetupReviewException("Existing data folder needs administrator review: " + dataRoot);
        RejectLinksInside(dataRoot);
    }

    public static DirectorySecurity ProgramFolderAcl() => Build(
        (System, FileSystemRights.FullControl),
        (Administrators, FileSystemRights.FullControl),
        (Users, FileSystemRights.ReadAndExecute));

    public static DirectorySecurity DataFolderAcl() => Build(
        (System, FileSystemRights.FullControl),
        (Administrators, FileSystemRights.FullControl),
        (SetupLayout.ServiceSid(SetupLayout.ServiceName), FileSystemRights.Modify));

    static DirectorySecurity Build(params (SecurityIdentifier Sid, FileSystemRights Rights)[] rules)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(Administrators);
        foreach (var (sid, rights) in rules)
            security.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    /// <summary>Creates the folder if needed and applies a protected ACL that is inherited by its contents.</summary>
    public static void Apply(string path, DirectorySecurity security)
    {
        RejectLinkedPath(path);
        var directory = new DirectoryInfo(path);
        if (!directory.Exists) directory.Create(security);
        else directory.SetAccessControl(security);
        RejectLinkedPath(path);
    }

    /// <summary>True when a non-administrative principal other than the service can write to the folder.</summary>
    public static bool HasUnexpectedWriters(string path)
    {
        var acl = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access);
        const FileSystemRights write = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes;
        var service = SetupLayout.ServiceSid(SetupLayout.ServiceName);
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & write) == 0) continue;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (sid != System && sid != Administrators && sid != service) return true;
        }
        return false;
    }
}
