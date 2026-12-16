using System.Globalization;
using System.Windows.Markup;
using WinAutoTask.Core;
namespace WinAutoTask.Desktop;

/// <summary>XAML text such as {l:T '예약 추가'} resolves through the shared I18n table when the window is built.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension(string text) : MarkupExtension
{
    public TExtension() : this("") { }
    [ConstructorArgument("text")] public string Text { get; set; } = text;
    public override object ProvideValue(IServiceProvider serviceProvider) => I18n.T(Text);
}
static class Ui
{
    public static CultureInfo Culture => CultureInfo.CurrentUICulture;
    public static XmlLanguage Xml => XmlLanguage.GetLanguage(Culture.IetfLanguageTag);
    public static string Local(DateTimeOffset value, string format)
    {
        if (!I18n.IsKorean)
            format = format.Replace("MM.dd (ddd)", "ddd, MMM d").Replace("MM.dd(ddd)", "ddd, MMM d").Replace("MM.dd", "MMM d");
        return value.ToLocalTime().ToString(format, Culture);
    }
    public static string Day(int mondayFirst) => I18n.IsKorean ? "월화수목금토일"[mondayFirst].ToString() :
        CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedDayNames[(mondayFirst + 1) % 7];
    public static string OnOff(bool value) => value ? I18n.T("켜짐") : I18n.T("꺼짐");
    public static string Span(long seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return I18n.T("{0}일 {1}시간 {2}분", (int)t.TotalDays, t.Hours, t.Minutes);
    }
}
