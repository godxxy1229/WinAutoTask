using System.Security.Principal;
using WinAutoTask.Service;
using Xunit;

namespace WinAutoTask.Tests;

public sealed class OperatorAccessTests
{
    static readonly SecurityIdentifier Alice = new("S-1-5-21-1-2-3-1100");
    static readonly SecurityIdentifier Bob = new("S-1-5-21-1-2-3-1101");
    static readonly SecurityIdentifier Team = new("S-1-5-21-1-2-3-2100");

    [Fact]
    public void SameTokenSeesDirectAddAndRemovalWithoutRelogon()
    {
        var members = new List<SecurityIdentifier> { Bob };
        bool Check() => members.Any(m => OperatorAccess.Grants(Alice,m,_=>false));
        Assert.False(Check());
        members.Add(Alice);
        Assert.True(Check());
        members.Remove(Alice);
        Assert.False(Check());
    }

    [Fact]
    public void OnlyAnEnabledAssignedGroupCanGrantAccess()
    {
        Assert.False(OperatorAccess.Grants(Alice,Team,_=>false));
        Assert.True(OperatorAccess.Grants(Alice,Team,sid=>sid.Equals(Team)));
        Assert.False(OperatorAccess.Grants(Alice,Bob,sid=>sid.Equals(Team)));
    }

    [Fact]
    public void MissingLocalGroupIsReadOnly()
    {
        Assert.False(OperatorAccess.ReadMembers("wat-" + Guid.NewGuid().ToString("N")[..12], _=>true));
    }
}
