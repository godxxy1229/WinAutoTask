using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Fact]
    public void StoredSizeIncludesRevisionDigitsAndLegacyExcessCanBeReduced()
    {
        var rules=Enumerable.Range(0,256).Select(i=>new Schedule{Action=ActionKind.MonitorOn, Name="A",Time=TimeOnly.MinValue.AddMinutes(i), Enabled=false}).ToArray();
        var spare=Validation.RuleJsonLimit-Json.Write(rules).Length;
        var day=new DateOnly(2028,1,1);
        for(int i=0;i<rules.Length;i++)
        {
            int n=Math.Min(128,Math.Max(0,(spare-12)/11));
            if(n>0){
                var dates=string.Join(",",Enumerable.Range(0,n).Select(j=>day.AddDays(j).ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture)));
                Assert.True(DateRules.TryParse(dates,out var canonical));
                var next=rules[i] with { Dates=canonical };
                spare-=Json.Write(next).Length-Json.Write(rules[i]).Length;
                rules[i]=next;
            }
        }
        for(int i=0;spare>0&&i<rules.Length;i++){
            int extra=Math.Min(spare,63); rules[i]=rules[i] with { Name=new string('A',extra+1) };spare-=extra;
        }
        Assert.Equal(400000,Json.Write(rules).Length);
        Assert.Null(Validation.PreviewError(rules,new()));
        Assert.Null(Send(Operation.Save,rules).Error);
        for(int i=2;i<=9;i++){
            var edit=Read().Data.Rules.Select(v=>v with{Name=new string(i%2==0?'B':'A',v.Name.Length)}).ToArray();
            Assert.Null(Validation.PreviewError(edit,new()));Assert.Null(Send(Operation.Save,edit).Error);
        }
        var original = Read().Data;
        var edited = original.Rules.Select(v=>v with { Name=new string('B', v.Name.Length) }).ToArray();
        Assert.NotNull(Validation.PreviewError(edited, original.Settings, original));
        Assert.NotNull(Send(Operation.Save,edited).Error);
        Assert.Equal(original.Version,db.Current.Version);
        var legacy = Validation.WithRevisions(original,edited);
        Assert.Equal(400256,Json.Write(legacy).Length);
        Assert.True(db.Save(original with { Rules = [..legacy] }));
        var prefs = db.Current.Settings with {DoubleClick = !db.Current.Settings.DoubleClick};
        Assert.Null(engine.Handle(new(Operation.Settings){ Version = db.Current.Version, Settings = prefs }, op).Error);
        int longest = Array.FindIndex(legacy, v => v.Name.Length>1);
        Assert.True(longest >= 0);
        legacy[longest] = legacy[longest] with { Name="C" };
        Assert.True(Json.Write(legacy).Length > Validation.RuleJsonLimit);
        Assert.Null(Send(Operation.Save,legacy).Error);
        var tooLarge = legacy.Select(v => v with { Name=new string('Z',64) }).ToArray();
        Assert.NotNull(Send(Operation.Save,tooLarge).Error);
    }
}
