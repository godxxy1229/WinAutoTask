using System.Windows;
using static WinAutoTask.Core.I18n;

namespace WinAutoTask.Desktop;

/// <summary>
/// Interruptions this window saw while reading the service. A refused request or an error text is an answer, so it never
/// counts as one. Failures before the first answer belong to the start. The tray has its own connection and its own record.
/// </summary>
internal sealed class LinkHistory(Func<DateTimeOffset>? clock = null)
{
    internal sealed record Outage(DateTimeOffset LastReply, DateTimeOffset From, DateTimeOffset? To)
    {
        internal TimeSpan Length(DateTimeOffset now) => (To ?? now) - From is { Ticks: > 0 } span ? span : TimeSpan.Zero;
    }
    internal const int Kept = 3;
    readonly Func<DateTimeOffset> clock = clock ?? (() => DateTimeOffset.Now);
    readonly List<Outage> outages = [];
    DateTimeOffset? lastReply;
    internal IReadOnlyList<Outage> Outages => outages;
    internal bool Down => outages.Count > 0 && outages[0].To == null;

    internal void Failed()
    {
        if (Down || lastReply is not { } reply) return;
        outages.Insert(0, new(reply, clock(), null));
        if (outages.Count > Kept) outages.RemoveAt(Kept);
    }
    internal void Answered()
    {
        lastReply = clock();
        if (Down) outages[0] = outages[0] with { To = lastReply };
    }
    /// <summary>An interruption that ended a short time ago. Null after a clock change moved its end into the future.</summary>
    internal Outage? Recovered(TimeSpan within) => outages.Count > 0 && outages[0] is { To: { } to } recent &&
        clock() - to is { Ticks: >= 0 } age && age < within ? recent : null;

    static string Span(TimeSpan span) => span.TotalMinutes < 1 ? T("{0}초", Math.Max(1, (int)Math.Ceiling(span.TotalSeconds))) : T("{0}분", (int)Math.Round(span.TotalMinutes));
    string At(DateTimeOffset at) => Ui.Local(at, at.LocalDateTime.Date == clock().LocalDateTime.Date ? "HH:mm:ss" : "MM.dd HH:mm:ss");
    /// <summary>Short text for Home. Empty when nothing was interrupted lately.</summary>
    internal string Summary => Recovered(TimeSpan.FromMinutes(10)) is { } o
        ? T("통신 복구됨 {0} · 약 {1} 중단", At(o.To!.Value), Span(o.Length(clock()))) : "";
    internal string Details
    {
        get
        {
            var lines = outages.Select(o => o.To is { } to
                ? T("{0} 중단 → {1} 복구 · 약 {2}", At(o.From), At(to), Span(o.Length(to)))
                : T("{0}부터 응답 없음 · 마지막 응답 {1}", At(o.From), At(o.LastReply))).ToList();
            if (lines.Count == 0) lines.Add(T("이 창을 연 뒤 통신 중단이 없습니다."));
            return string.Join("\n", lines);
        }
    }
}
