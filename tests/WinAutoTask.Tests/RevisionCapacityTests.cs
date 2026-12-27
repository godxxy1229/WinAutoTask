using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    static Schedule[] FullCapacity(bool enabled = false, int revision = 0)
    {
        var rules=Enumerable.Range(0,256).Select(i=>new Schedule{Action=ActionKind.MonitorOn, Name="A",Time=TimeOnly.MinValue.AddMinutes(i),
            Start=new(2027,1,1), Enabled=enabled, Revision=revision}).ToArray();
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
        return rules;
    }

    [Fact]
    public void AFullProfileCanBeSwitchedOffInPartsAndImportedWithoutReactivation()
    {
        var rules = FullCapacity(true, 9);
        Assert.True(db.Save(db.Current with { Rules = rules }));
        var first = db.Current;
        var oneOff = rules.ToArray();
        oneOff[0] = rules[0] with { Enabled = false };
        Assert.Null(Validation.PreviewError(oneOff, first.Settings, first));
        Assert.NotNull(Validation.PreviewError(oneOff, first.Settings, first, Operation.Replace));
        Assert.NotNull(Validation.PreviewError(oneOff, first.Settings with { DoubleClick = !first.Settings.DoubleClick }, first));
        Assert.NotNull(engine.Handle(new(Operation.Save)
        {
            Version = first.Version, Rules = oneOff, Settings = first.Settings with { DoubleClick = !first.Settings.DoubleClick }
        }, op).Error);
        Assert.NotNull(Send(Operation.Save, oneOff.Reverse().ToArray()).Error);
        var tampered = oneOff.ToArray();
        tampered[0] = tampered[0] with { Revision = 1 };
        Assert.NotNull(Send(Operation.Save, tampered).Error);
        Assert.Equal(first.Version, db.Current.Version);
        Assert.Null(Send(Operation.Save, oneOff).Error);
        Assert.Equal(400002, Json.Write(db.Current.Rules).Length);
        var allOff = db.Current.Rules.Select(rule => rule with { Enabled = false }).ToArray();
        Assert.Null(Send(Operation.Save, allOff).Error);
        var stored = Read().Data;
        Assert.All(stored.Rules, r => { Assert.False(r.Enabled); Assert.Equal(10, r.Revision); });
        Assert.Equal(400512, Json.Write(stored.Rules).Length);

        var portable = stored.Rules.Select(ScheduleChanges.Portable).ToArray();
        var file = System.Text.Json.JsonSerializer.Serialize(new Configuration(1, stored.Settings, portable),
            new System.Text.Json.JsonSerializerOptions(Json.Options) { WriteIndented = true });
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(file), 400000, 1048576);
        Assert.Null(Send(Operation.Save, []).Error);
        foreach (bool replace in new[] { false, true })
        {
            var preview = ScheduleChanges.Preview(db.Current, ScheduleChanges.FromJson(file), true,
                ImportMode.Preserve, true, clock.Now, TimeZoneInfo.Utc, replace);
            Assert.Null(preview.Error);
            Assert.NotNull(preview.Request);
            Assert.Null(engine.Handle(preview.Request, op).Error);
            var imported = Read().Data.Rules;
            Assert.Equal(256, imported.Length);
            Assert.All(imported, r => Assert.False(r.Enabled));
            Assert.Equal(400256, Json.Write(imported).Length);
            var oneOn = imported.ToArray();
            oneOn[0] = oneOn[0] with { Enabled = true };
            Assert.NotNull(Send(Operation.Save, oneOn).Error);
            Assert.Null(Send(Operation.Save, []).Error);
        }
    }

    [Fact]
    public void ShrinkingAboveLimitCannotIntroduceAnotherActionOrReserveMoreSpace()
    {
        var original = FullCapacity(true, 8);
        var greater = original.Select(r => r with { Revision = 18 }).ToArray();
        var state = new State { Version = 20, Rules = greater };
        var smaller = greater.ToArray();
        smaller[0] = smaller[0] with { Dates = smaller[0].Dates[11..] };
        Assert.Null(Validation.PreviewError(smaller, state.Settings, state));
        smaller[1] = smaller[1] with { Id = Guid.NewGuid() };
        Assert.NotNull(Validation.PreviewError(smaller, state.Settings, state));
        var near = greater.Select(r => r with { Revision = 98 }).ToArray();
        var edit = near.Select(r => r with { Name = new string('B', r.Name.Length) }).ToArray();
        edit[0] = edit[0] with { Dates = edit[0].Dates[11..] };
        Assert.NotNull(Validation.PreviewError(edit, state.Settings, state with { Rules = near }));
    }

    [Fact]
    public void StoredSizeIncludesRevisionDigitsAndLegacyExcessCanBeReduced()
    {
        var rules = FullCapacity();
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
