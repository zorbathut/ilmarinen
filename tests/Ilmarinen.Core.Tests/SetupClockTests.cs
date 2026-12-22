using Ilmarinen.Protocol;
using Ilmarinen.Worker.Services;
using NUnit.Framework;
using System.Linq;
using System;

namespace Ilmarinen.Core.Tests;

[TestFixture]
public class SetupClockTests
{
    private sealed class ManualTime : TimeProvider
    {
        private long _seconds;

        public override long TimestampFrequency
        {
            get { return 1; }
        }

        public override long GetTimestamp()
        {
            return _seconds;
        }

        public void Pass(int seconds)
        {
            _seconds += seconds;
        }
    }

    [Test]
    public void Phases_CountTheirOwnTime_AndTheTotalStopsAtFinish()
    {
        var time = new ManualTime();
        var clock = new SetupClock(time);
        time.Pass(1);
        using (clock.Enter(SetupPhase.MakeRoom))
        {
            time.Pass(2);
        }
        time.Pass(4);
        using (clock.Enter(SetupPhase.Fetch))
        {
            time.Pass(8);
        }
        clock.Finish();
        time.Pass(100);

        var setup = clock.Read();
        Assert.That((setup.TotalSeconds, setup.MakeRoomSeconds, setup.FetchSeconds), Is.EqualTo((15.0, (double?)2, (double?)8)));
        Assert.That((setup.LoadScriptSeconds, setup.CheckoutSeconds), Is.EqualTo(((double?)null, (double?)null)), "never entered");
    }

    [Test]
    public void EveryPhase_IsInTheReading()
    {
        var time = new ManualTime();
        var clock = new SetupClock(time);
        foreach (var phase in Enum.GetValues<SetupPhase>())
        {
            using (clock.Enter(phase))
            {
                time.Pass(1);
            }
        }

        var setup = clock.Read();
        var phases = typeof(JobSetup).GetProperties().Where(p => p.PropertyType == typeof(double?)).Select(p => p.GetValue(setup));
        Assert.That(phases, Is.All.EqualTo(1.0).And.Exactly(Enum.GetValues<SetupPhase>().Length).Items);
    }

    [Test]
    public void APhaseEnteredWithinAnother_TakesItsTimeFromIt()
    {
        var time = new ManualTime();
        var clock = new SetupClock(time);
        using (clock.Enter(SetupPhase.Fetch))
        {
            time.Pass(1);
        }
        using (clock.Enter(SetupPhase.Checkout))
        {
            time.Pass(2);
            using (clock.Enter(SetupPhase.Fetch))
            {
                time.Pass(4);
            }
            time.Pass(8);
        }

        var setup = clock.Read();
        Assert.That((setup.FetchSeconds, setup.CheckoutSeconds, setup.TotalSeconds), Is.EqualTo(((double?)5, (double?)10, 15.0)), "with no Finish, the total runs to the reading");
    }
}
