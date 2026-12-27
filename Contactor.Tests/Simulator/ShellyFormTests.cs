using Contactor.Simulator;

namespace Contactor.Tests.Simulator;

/// <summary>The page's fields for a Shelly's controls, which belong to the board the page shows.</summary>
public sealed class ShellyFormTests
{
    [Fact]
    public void Should_TakeOnlyTheSelectsOwnValues()
    {
        var form = new ShellyForm();

        form.SetScheduleOn(ShellyForm.Off);
        form.SetScheduleRelay("2");
        Assert.Equal((ShellyForm.Off, 2), (form.ScheduleOn, form.ScheduleRelay));

        form.SetScheduleOn("true");
        form.SetScheduleOn(null);
        form.SetScheduleRelay("-1");
        form.SetScheduleRelay("x");
        form.SetScheduleRelay(null);
        form.SetScheduleRelay("99999999999");
        Assert.Equal((ShellyForm.Off, 2), (form.ScheduleOn, form.ScheduleRelay));
    }
}
