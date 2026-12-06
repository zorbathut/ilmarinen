using Ilmarinen.Server;
using Ilmarinen.Server.Services;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;
using System;

namespace Ilmarinen.IntegrationTests.Tests;

/// <summary>What a worker's schedule text accepts, and when it is open: the subset of OSM opening_hours it speaks, with that format's own semantics.</summary>
[TestFixture]
public class WorkerScheduleTests
{
    private const string Utc = "Etc/UTC";
    private const string Helsinki = "Europe/Helsinki";

    // The week of Monday 2026-12-07, in UTC.
    private static readonly Dictionary<string, int> DayOfMonth = new() { ["Mo"] = 7, ["Tu"] = 8, ["We"] = 9, ["Th"] = 10, ["Fr"] = 11, ["Sa"] = 12, ["Su"] = 13 };

    private static DateTimeOffset At(string dayAndTime)
    {
        var parts = dayAndTime.Split(' ');
        var time = TimeSpan.Parse(parts[1]);
        return new DateTimeOffset(2026, 12, DayOfMonth[parts[0]], 0, 0, 0, TimeSpan.Zero) + time;
    }

    private static DateTimeOffset UtcTime(int year, int month, int day, int hour, int minute)
    {
        return new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero);
    }

    [TestCase("18:00-08:00")]
    [TestCase("Mo-Fr 18:00-08:00; Sa,Su 00:00-24:00")]
    [TestCase("Mo-Fr 18:00-08:00, Sa 10:00-14:00")]
    [TestCase("Mo-Fr 18:00-08:00;Sa off")]
    [TestCase("Fr-Mo 10:00-12:00")]
    [TestCase("Mo,We,Fr-Su 10:00-12:00,14:00-16:00")]
    [TestCase("Sa,Su")]
    [TestCase("Mo-Su 00:00-24:00")]
    [TestCase("  Mo   10:00-12:00 ;  Tu 10:00-12:00  ")]
    public void Parse_Accepts(string text)
    {
        Assert.That(() => WorkerSchedule.Parse(text, Utc), Throws.Nothing);
    }

    [TestCase("Mon 10:00-12:00")]
    [TestCase("Jan 10:00-12:00")]
    [TestCase("PH off")]
    [TestCase("24/7")]
    [TestCase("Mo 10:00-25:00")]
    [TestCase("Mo 10:60-12:00")]
    [TestCase("Mo 8:00-12:00")]
    [TestCase("Mo 08:00-08:00")]
    [TestCase("Mo 24:00-02:00")]
    [TestCase("Mo 10:00-12:00;;Tu 10:00-12:00")]
    [TestCase("Mo 10:00-12:00;")]
    [TestCase("Mo 10:00-12:00; 14:00-16:00")]
    [TestCase("Mo 10:00-12:00 off")]
    [TestCase("Mo-")]
    [TestCase("Mo 10:00")]
    [TestCase("")]
    public void Parse_Refuses(string text)
    {
        var ex = Assert.Throws<InvalidSubmissionException>(() => WorkerSchedule.Parse(text, Utc));
        Assert.That(ex!.Message, Is.Not.Empty);
    }

    [TestCase("Mars/Olympus_Mons")]
    [TestCase("")]
    public void Parse_UnknownZone_Refuses(string zone)
    {
        var ex = Assert.Throws<InvalidSubmissionException>(() => WorkerSchedule.Parse("Mo 10:00-12:00", zone));
        Assert.That(ex!.Message, Is.Not.Empty);
    }

    [Test]
    public void Parse_RefusalsDifferByCause()
    {
        string MessageOf(string text, string zone = Utc)
        {
            return Assert.Throws<InvalidSubmissionException>(() => WorkerSchedule.Parse(text, zone))!.Message;
        }

        var messages = new[]
        {
            MessageOf("Mon 10:00-12:00"),
            MessageOf("Mo 10:00-25:00"),
            MessageOf("Mo 08:00-08:00"),
            MessageOf("Mo 24:00-02:00"),
            MessageOf("Mo 10:00-12:00;;Tu 10:00-12:00"),
            MessageOf("Mo 10:00-12:00; 14:00-16:00"),
            MessageOf("Mo 10:00-12:00", "Mars/Olympus_Mons")
        };
        Assert.That(messages, Is.Unique);
    }

    [Test]
    public void Parse_KeepsTheTextTrimmed()
    {
        Assert.That(WorkerSchedule.Parse("  Mo 10:00-12:00 ", Utc).Text, Is.EqualTo("Mo 10:00-12:00"));
    }

    [TestCase("Mo 08:00-18:00", "Mo 07:59", false)]
    [TestCase("Mo 08:00-18:00", "Mo 08:00", true)]
    [TestCase("Mo 08:00-18:00", "Mo 17:59", true)]
    [TestCase("Mo 08:00-18:00", "Mo 18:00", false)]
    [TestCase("Mo 08:00-18:00", "Tu 12:00", false)]
    [TestCase("Mo 22:00-02:00", "Mo 21:59", false)]
    [TestCase("Mo 22:00-02:00", "Mo 23:00", true)]
    [TestCase("Mo 22:00-02:00", "Tu 01:59", true)]
    [TestCase("Mo 22:00-02:00", "Tu 02:00", false)]
    [TestCase("Su 22:00-02:00", "Mo 01:00", true)]
    [TestCase("Su 22:00-02:00", "Su 01:00", false)]
    [TestCase("18:00-08:00", "Mo 01:00", true)]
    [TestCase("18:00-08:00", "We 19:00", true)]
    [TestCase("18:00-08:00", "We 12:00", false)]
    [TestCase("Sa,Su", "Sa 12:00", true)]
    [TestCase("Sa,Su", "Fr 12:00", false)]
    [TestCase("Fr-Mo 10:00-12:00", "Fr 11:00", true)]
    [TestCase("Fr-Mo 10:00-12:00", "Su 11:00", true)]
    [TestCase("Fr-Mo 10:00-12:00", "Mo 11:00", true)]
    [TestCase("Fr-Mo 10:00-12:00", "Tu 11:00", false)]
    [TestCase("Mo 10:00-12:00,14:00-16:00", "Mo 11:00", true)]
    [TestCase("Mo 10:00-12:00,14:00-16:00", "Mo 13:00", false)]
    [TestCase("Mo 10:00-12:00,14:00-16:00", "Mo 15:00", true)]
    [TestCase("Mo 18:00-24:00", "Mo 23:59", true)]
    [TestCase("Mo 18:00-24:00", "Tu 00:00", false)]
    [TestCase("Mo-Su 00:00-24:00", "Su 23:59", true)]
    [TestCase("Mo-Su 00:00-24:00", "Mo 00:00", true)]
    public void IsOpen_Basics(string text, string at, bool open)
    {
        Assert.That(WorkerSchedule.Parse(text, Utc).IsOpen(At(at)), Is.EqualTo(open));
    }

    // A later normal rule (";") replaces earlier ones for the days it names, the overflow that ran into those days included; an additional rule (",") and a rule's own overflow into a day no later rule names are left alone.
    [TestCase("Mo-Fr 08:00-18:00; We 10:00-12:00", "We 09:00", false)]
    [TestCase("Mo-Fr 08:00-18:00; We 10:00-12:00", "We 11:00", true)]
    [TestCase("Mo-Fr 08:00-18:00; We 10:00-12:00", "Th 09:00", true)]
    [TestCase("Sa 16:00-03:00; Su 16:00-23:00", "Su 01:00", false)]
    [TestCase("Sa 16:00-03:00; Su 16:00-23:00", "Su 17:00", true)]
    [TestCase("Sa 16:00-03:00, Su 16:00-23:00", "Su 01:00", true)]
    [TestCase("Sa 16:00-03:00, Su 16:00-23:00", "Su 17:00", true)]
    [TestCase("Su 16:00-23:00; Sa 16:00-03:00", "Su 01:00", true)]
    [TestCase("Mo-Fr 18:00-08:00; Mo 09:00-10:00", "Tu 01:00", true)]
    [TestCase("Mo-Fr 18:00-08:00; Mo 09:00-10:00", "Mo 19:00", false)]
    [TestCase("Mo-Fr 18:00-08:00; Sa off", "Sa 01:00", false)]
    [TestCase("Mo-Fr 18:00-08:00; Sa off", "Fr 19:00", true)]
    [TestCase("Mo-Fr 18:00-08:00; Tu off", "Tu 01:00", false)]
    [TestCase("Mo-Fr 18:00-08:00; Tu off", "Tu 19:00", false)]
    [TestCase("Mo-Fr 18:00-08:00; Tu off", "We 01:00", true)]
    [TestCase("Mo-Fr 18:00-08:00, Sa off", "Sa 01:00", false)]
    [TestCase("Mo-Fr 18:00-08:00, Sa 10:00-14:00", "Sa 01:00", true)]
    [TestCase("Mo-Fr 18:00-08:00, Sa 10:00-14:00", "Sa 11:00", true)]
    [TestCase("Mo-Fr 18:00-08:00, Sa 10:00-14:00", "Sa 15:00", false)]
    [TestCase("Mo-Fr 18:00-08:00; Sa,Su 00:00-24:00", "Sa 01:00", true)]
    [TestCase("Mo-Fr 18:00-08:00; Sa,Su 00:00-24:00", "Mo 03:00", false)]
    [TestCase("Mo-Fr 00:00-08:00,18:00-24:00; Sa,Su", "Mo 03:00", true)]
    [TestCase("Mo-Fr 00:00-08:00,18:00-24:00; Sa,Su", "Mo 12:00", false)]
    [TestCase("Mo-Fr 00:00-08:00,18:00-24:00; Sa,Su", "Su 23:59", true)]
    [TestCase("18:00-08:00; Sa off", "Sa 01:00", false)]
    [TestCase("18:00-08:00; Sa off", "Su 01:00", true)]
    [TestCase("18:00-08:00; Sa off", "Su 19:00", true)]
    public void IsOpen_RuleSemantics(string text, string at, bool open)
    {
        Assert.That(WorkerSchedule.Parse(text, Utc).IsOpen(At(at)), Is.EqualTo(open));
    }

    [TestCase("Sa 16:00-03:00; Su 16:00-23:00", true)]
    [TestCase("Mo-Fr 18:00-08:00; Sa off", true)]
    [TestCase("Sa 16:00-03:00, Su 16:00-23:00", false)]
    [TestCase("Su 16:00-23:00; Sa 16:00-03:00", false)]
    [TestCase("Mo-Fr 18:00-08:00; Sa,Su 00:00-24:00", false)]
    [TestCase("Mo-Fr 08:00-18:00; We 10:00-12:00", false)]
    [TestCase("Sa 16:00-03:00, Su off", true)]
    public void Warnings_OnlyWhenALaterRuleCutsOvernightHours(string text, bool warned)
    {
        Assert.That(WorkerSchedule.Parse(text, Utc).Warnings, warned ? Is.Not.Empty : Is.Empty);
    }

    // The advice differs: an "off" closes the day however it is joined, so joining it with ", " wouldn't help.
    [Test]
    public void Warnings_DifferByWhatCutTheHours()
    {
        var byRule = WorkerSchedule.Parse("Sa 16:00-03:00; Su 16:00-23:00", Utc).Warnings.Single();
        var byOff = WorkerSchedule.Parse("Sa 16:00-03:00; Su off", Utc).Warnings.Single();
        var byJoinedOff = WorkerSchedule.Parse("Sa 16:00-03:00, Su off", Utc).Warnings.Single();

        Assert.That(byRule, Is.Not.EqualTo(byOff));
        Assert.That(byOff, Is.EqualTo(byJoinedOff));
    }

    [TestCase("Mo 08:00-18:00", "Mo 07:00", "Mo 08:00")]
    [TestCase("Mo 08:00-18:00", "Mo 12:00", "Mo 18:00")]
    [TestCase("Mo 08:00-18:00", "Mo 08:00", "Mo 18:00")]
    [TestCase("Mo 22:00-02:00", "Mo 23:00", "Tu 02:00")]
    public void NextChange_ThisWeek(string text, string from, string expected)
    {
        Assert.That(WorkerSchedule.Parse(text, Utc).NextChange(At(from)), Is.EqualTo(At(expected)));
    }

    [Test]
    public void NextChange_WrapsTheWeek()
    {
        Assert.That(WorkerSchedule.Parse("Mo 08:00-18:00", Utc).NextChange(At("Tu 00:00")), Is.EqualTo(At("Mo 08:00").AddDays(7)));
        Assert.That(WorkerSchedule.Parse("Su 22:00-02:00", Utc).NextChange(At("Su 23:30")), Is.EqualTo(At("Mo 02:00").AddDays(7)));
    }

    [TestCase("Mo-Su 00:00-24:00")]
    [TestCase("18:00-08:00; Mo-Su off")]
    public void NextChange_NeverChanging_IsNull(string text)
    {
        Assert.That(WorkerSchedule.Parse(text, Utc).NextChange(At("We 12:00")), Is.Null);
    }

    [TestCase("Mo 08:00-18:00", true)]
    [TestCase("Mo-Su off", false)]
    [TestCase("18:00-08:00; Mo-Su off", false)]
    public void EverOpen(string text, bool everOpen)
    {
        Assert.That(WorkerSchedule.Parse(text, Utc).EverOpen, Is.EqualTo(everOpen));
    }

    // Days before the change, so the search has to cross it: the next opening is Monday 09:00 local, an hour earlier in UTC than the Friday before.
    [Test]
    public void NextChange_FindsAnEdgeBeyondADstChange()
    {
        var schedule = WorkerSchedule.Parse("Mo-Fr 09:00-17:00", Helsinki);
        Assert.That(schedule.NextChange(UtcTime(2027, 3, 26, 16, 0)), Is.EqualTo(UtcTime(2027, 3, 29, 6, 0)));
        Assert.That(schedule.NextChange(UtcTime(2027, 10, 29, 15, 0)), Is.EqualTo(UtcTime(2027, 11, 1, 7, 0)));
    }

    // Helsinki: EET (+2) in winter, EEST (+3) in summer; the clocks go forward at 01:00 UTC on 2027-03-28 (03:00 local becomes 04:00) and back at 01:00 UTC on 2027-10-31 (04:00 local becomes 03:00).
    [Test]
    public void IsOpen_FollowsWallTimeAcrossDst()
    {
        var schedule = WorkerSchedule.Parse("Mo-Su 08:00-18:00", Helsinki);
        Assert.That(schedule.IsOpen(UtcTime(2027, 3, 27, 5, 59)), Is.False);
        Assert.That(schedule.IsOpen(UtcTime(2027, 3, 27, 6, 0)), Is.True);
        Assert.That(schedule.IsOpen(UtcTime(2027, 3, 29, 4, 59)), Is.False);
        Assert.That(schedule.IsOpen(UtcTime(2027, 3, 29, 5, 0)), Is.True);
    }

    [Test]
    public void SpringForward_ASpanStartingInTheGap_OpensWhenTheClockJumps()
    {
        var schedule = WorkerSchedule.Parse("Su 03:30-05:00", Helsinki);
        Assert.That(schedule.IsOpen(UtcTime(2027, 3, 28, 0, 59)), Is.False);
        Assert.That(schedule.IsOpen(UtcTime(2027, 3, 28, 1, 0)), Is.True);
        Assert.That(schedule.NextChange(UtcTime(2027, 3, 28, 0, 30)), Is.EqualTo(UtcTime(2027, 3, 28, 1, 0)));
    }

    [Test]
    public void FallBack_TheRepeatedHourCountsByItsWallTime()
    {
        var schedule = WorkerSchedule.Parse("Su 00:00-03:30", Helsinki);
        Assert.That(schedule.IsOpen(UtcTime(2027, 10, 31, 0, 15)), Is.True, "03:15, first time round");
        Assert.That(schedule.IsOpen(UtcTime(2027, 10, 31, 0, 45)), Is.False, "03:45, first time round");
        Assert.That(schedule.IsOpen(UtcTime(2027, 10, 31, 1, 15)), Is.True, "03:15, second time round");
        Assert.That(schedule.IsOpen(UtcTime(2027, 10, 31, 1, 45)), Is.False, "03:45, second time round");
        Assert.That(schedule.NextChange(UtcTime(2027, 10, 31, 0, 45)), Is.EqualTo(UtcTime(2027, 10, 31, 1, 0)));
    }

    // Without tzdata on the host, every stored zone fails to resolve and every scheduled worker counts as closed; this catches a test host without it, not the server image.
    [TestCase("Europe/Helsinki")]
    [TestCase("America/Chicago")]
    [TestCase("Asia/Kolkata")]
    [TestCase("Etc/UTC")]
    public void Zones_Resolve(string zone)
    {
        Assert.That(() => WorkerSchedule.Parse("Mo 10:00-12:00", zone), Throws.Nothing);
    }

    [Test]
    public void Parse_RefusesWindowsZoneIds()
    {
        Assert.Throws<InvalidSubmissionException>(() => WorkerSchedule.Parse("Mo 10:00-12:00", "Eastern Standard Time"));
    }

    [Test]
    public void Zones_SuggestionsAreAllAccepted()
    {
        var zones = WorkerSchedule.ZoneIds();
        Assert.That(zones, Is.Not.Empty);
        Assert.That(zones, Is.Ordered.Using((IComparer<string>)StringComparer.Ordinal));
        Assert.That(zones.Where(z => !CanParseIn(z)), Is.Empty);
    }

    private static bool CanParseIn(string zone)
    {
        try
        {
            WorkerSchedule.Parse("Mo 10:00-12:00", zone);
            return true;
        }
        catch (InvalidSubmissionException)
        {
            return false;
        }
    }
}
