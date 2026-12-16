using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace WinAutoTask.Setup;

/// <summary>Creates the local operators group and adds one validated account.</summary>
public static class OperatorGroup
{
    const int NerrGroupExists = 2223;
    const int ErrorAliasExists = 1379;
    const int ErrorMemberInAlias = 1378;

    static readonly WellKnownSidType[] BroadGroups =
    [
        WellKnownSidType.WorldSid, WellKnownSidType.AuthenticatedUserSid, WellKnownSidType.BuiltinUsersSid, WellKnownSidType.BuiltinGuestsSid,
        WellKnownSidType.AnonymousSid, WellKnownSidType.InteractiveSid, WellKnownSidType.NetworkSid, WellKnownSidType.LocalSid,
        WellKnownSidType.BatchSid, WellKnownSidType.ServiceSid,
    ];

    /// <summary>Accepts DOMAIN\name, name or a SID string. Rejects broad groups and malformed input.</summary>
    public static bool IsAcceptableAccountText(string? account) =>
        !string.IsNullOrWhiteSpace(account) && account.Length <= 256 &&
        !account.Any(c => char.IsControl(c) || c is '"' or '/' or '[' or ']' or ':' or ';' or '|' or '=' or ',' or '+' or '*' or '?' or '<' or '>');

    public static SecurityIdentifier Resolve(string account)
    {
        if (!IsAcceptableAccountText(account)) throw new SetupReviewException("Operator account name is not valid.");
        SecurityIdentifier sid;
        try
        {
            sid = account.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)
                ? new SecurityIdentifier(account)
                : (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
        }
        catch (Exception e) when (e is IdentityNotMappedException or ArgumentException or SystemException)
        {
            throw new SetupReviewException("Operator account was not found.");
        }
        if (BroadGroups.Any(sid.IsWellKnown)) throw new SetupReviewException("Operator must be a specific account.");
        return sid;
    }

    public static void Ensure(SecurityIdentifier? member)
    {
        var info = new LocalGroupInfo1 { Name = SetupLayout.OperatorsGroup, Comment = SetupLayout.OperatorsComment };
        int status = NetLocalGroupAdd(null, 1, ref info, out _);
        if (status != 0 && status != NerrGroupExists && status != ErrorAliasExists) throw new Win32Exception(status, "Operators group creation failed");
        if (member == null) return;
        var bytes = new byte[member.BinaryLength];
        member.GetBinaryForm(bytes, 0);
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var entry = new LocalGroupMembersInfo0 { Sid = pin.AddrOfPinnedObject() };
            status = NetLocalGroupAddMembers(null, SetupLayout.OperatorsGroup, 0, ref entry, 1);
            if (status != 0 && status != ErrorMemberInAlias) throw new Win32Exception(status, "Operator membership failed");
        }
        finally { pin.Free(); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct LocalGroupInfo1 { public string Name; public string Comment; }

    [StructLayout(LayoutKind.Sequential)]
    struct LocalGroupMembersInfo0 { public IntPtr Sid; }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    static extern int NetLocalGroupAdd(string? server, int level, ref LocalGroupInfo1 info, out int parameterError);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    static extern int NetLocalGroupAddMembers(string? server, string group, int level, ref LocalGroupMembersInfo0 members, int count);
}
