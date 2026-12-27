using Contactor.Simulator;

namespace Contactor.Tests.Simulator;

/// <summary>The catalogue behind "Add a board": the port it offers for the model chosen, and each model's login fields.</summary>
public sealed class SimulatorCatalogueTests
{
    [Theory]
    [InlineData("vm201", 9760)]
    [InlineData("vm204", 8204)]
    [InlineData("vm208", 8208)]
    [InlineData("waveshare-8", 4196)]
    [InlineData("waveshare-8b", 4196)]
    [InlineData("waveshare-8c", 4196)]
    [InlineData("waveshare-16", 4196)]
    [InlineData("waveshare-30", 4196)]
    [InlineData("denkovi-smartden-ip-16r-mt", 8502)]
    [InlineData("denkovi-daenetip2-v2-16", 8161)]
    [InlineData("denkovi-daenetip2-v2-8", 8161)]
    [InlineData("denkovi-daenetip2-v2-2", 8161)]
    [InlineData("devantech-eth1610", 17494)]
    [InlineData("devantech-eth1620", 17494)]
    [InlineData("advantech-adam-6060", 8502)]
    [InlineData("advantech-adam-6066", 8502)]
    [InlineData("advantech-adam-6260", 8502)]
    [InlineData("shelly-1", 8180)]
    [InlineData("shelly-4", 8180)]
    [InlineData("tasmota-1", 8190)]
    [InlineData("tasmota-4", 8190)]
    public void Should_OfferTheModelsOwnPort_WhenItIsFree(string type, int port)
    {
        Assert.Equal(port, SimulatorCatalogue.FreePort(type, [9761, 4197]));
    }

    [Fact]
    public void Should_OfferTheFirstFreePortAfterIt_WhenItIsTaken()
    {
        Assert.Equal(4197, SimulatorCatalogue.FreePort("waveshare-8", [4196]));
        Assert.Equal(9762, SimulatorCatalogue.FreePort("vm201", [9760, 9761, 9763]));
    }

    [Fact]
    public void Should_OfferThePortOfTheModelNowChosen()
    {
        // The same boards running, another model chosen: the form follows the model.
        int[] taken = [9760, 4196];

        Assert.Equal(9761, SimulatorCatalogue.FreePort("vm201", taken));
        Assert.Equal(4197, SimulatorCatalogue.FreePort("waveshare-8c", taken));
        Assert.Equal(8204, SimulatorCatalogue.FreePort("vm204", taken));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("vm209")]
    public void Should_OfferTheFirstModelsPort_ForAnUnknownModel(string? type)
    {
        Assert.Equal(SimulatorCatalogue.All[0].Port, SimulatorCatalogue.FreePort(type, []));
    }

    [Fact]
    public void Should_StopAtTheLastPort()
    {
        Assert.Equal(65535, SimulatorCatalogue.FreePort("vm201", [.. Enumerable.Range(9760, 65535 - 9760)]));
        Assert.Null(SimulatorCatalogue.FreePort("vm201", [.. Enumerable.Range(9760, 65535 - 9760 + 1)]));
    }

    [Fact]
    public void Should_SayHowEveryModelIsTalkedTo_AndNameTheRulesTheAppReads()
    {
        Assert.All(SimulatorCatalogue.All, model =>
        {
            Assert.False(string.IsNullOrWhiteSpace(model.Protocol), model.Model.Id);
            Assert.True(model.Model.Capabilities.ReportsChanges || model.PollSeconds >= 1, model.Model.Id);
            Assert.True(!model.Model.Capabilities.OwnRulesOrCantTell.Reads || model.OwnRulesName is not null, model.Model.Id);
        });
    }

    [Theory]
    [InlineData("vm201", SimulatorLoginFields.UsernameAndPassword)]
    [InlineData("vm204", SimulatorLoginFields.UsernameAndPassword)]
    [InlineData("vm208", SimulatorLoginFields.None)]
    [InlineData("waveshare-8", SimulatorLoginFields.None)]
    [InlineData("advantech-adam-6060", SimulatorLoginFields.None)]
    [InlineData("shelly-2", SimulatorLoginFields.Password)]
    [InlineData("tasmota-2", SimulatorLoginFields.Password)]
    [InlineData("devantech-eth008", SimulatorLoginFields.Password)]
    [InlineData("denkovi-daenetip2-v2-8", SimulatorLoginFields.Password)]
    public void Should_OfferTheModelsOwnLoginFields(string type, SimulatorLoginFields fields)
    {
        Assert.Equal(fields, SimulatorCatalogue.Find(type)!.LoginFields);
    }
}
