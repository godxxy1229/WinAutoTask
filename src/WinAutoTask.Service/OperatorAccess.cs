using System.Runtime.InteropServices;
using System.Security.Principal;

namespace WinAutoTask.Service;

// Local group membership can change while a long-lived Windows session is open.
// The SID must come from the authenticated pipe, never the request payload.
internal static class OperatorAccess
{
    const string Group = "WinAutoTask Operators";
    const int MoreData = 234;

    internal static bool Check(WindowsIdentity client)
    {
        var principal = new WindowsPrincipal(client);
        if (client.IsSystem || principal.IsInRole(WindowsBuiltInRole.Administrator)) return true;
        if (client.User is not { } user || client.IsAnonymous) return false;
        try
        {
            return ReadMembers(Group, sid => Grants(user, sid, principal.IsInRole));
        }
        catch (Exception e) when (e is ArgumentException or UnauthorizedAccessException or
            System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {
            // A failed lookup must not block status reads or grant write access.
            return false;
        }
    }

    // A direct assignment works immediately. For an assigned group, Windows must
    // also verify that it is enabled in the client's token (not deny-only).
    internal static bool Grants(SecurityIdentifier user, SecurityIdentifier member,
        Func<SecurityIdentifier, bool> enabledGroup) => user.Equals(member) || enabledGroup(member);

    internal static bool ReadMembers(string group, Func<SecurityIdentifier, bool> match)
    {
        // Level 0 reads binary SIDs from this machine's SAM, without resolving
        // account names or depending on domain connectivity. Retain no grants.
        nuint resume = 0;
        bool found = false;
        while (true)
        {
            nuint prior = resume;
            int result = NetLocalGroupGetMembers(null, group, 0, out var buffer, -1, out int read, out _, ref resume);
            try
            {
                if (result is not (0 or MoreData) || read < 0 || (read > 0 && buffer == 0)) return false;
                for (int i = 0; i < read && !found; ++i)
                {
                    var ptr = Marshal.ReadIntPtr(buffer, checked(i * IntPtr.Size));
                    if (ptr != 0) found = match(new SecurityIdentifier(ptr));
                }
                // NetAPI requires draining all remaining pages even after a match
                // to release the RPC enumeration. An incomplete lookup fails closed.
                if (result == 0) return found;
                if (read == 0 || prior == resume) return false;
            }
            finally { if (buffer != 0) NetApiBufferFree(buffer); }
        }
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int NetLocalGroupGetMembers(string? server, string group, int level,
        out nint buffer, int preferredSize, out int entriesRead, out int total, ref nuint resume);

    [DllImport("netapi32.dll", ExactSpelling = true)]
    static extern int NetApiBufferFree(nint buffer);
}
