using Contactor.Boards;
using Contactor.Boards.Devantech;
using Contactor.Boards.Shelly;
using Contactor.Boards.Velleman;

namespace Contactor.Tests.Web;

/// <summary>Why a board refuses the connection, in words: "password" words for a password alone, "login" words else.</summary>
public sealed class BoardProblemTextTests
{
    public static TheoryData<ConnectionProblem, string, string> English { get; } = new()
    {
        { new(ConnectionProblemKind.WrongModel, DevantechModels.Eth008, DevantechModels.Eth484), "The board at this address is a different model: ETH484-B, not ETH008-B.", "Wrong model" },
        { new(ConnectionProblemKind.WrongModel, DevantechModels.Eth008), "The board at this address is a different model, not ETH008-B.", "Wrong model" },
        { new(ConnectionProblemKind.WrongModel, ShellyModels.TwoRelays), "The board at this address is a different model, not Gen2+ 2.", "Wrong model" },
        { new(ConnectionProblemKind.WrongModel, ShellyModels.TwoRelays, ShellyModels.FourRelays, FoundRelayCount: 4), "The board at this address has 4 relays, not 2.", "Wrong model" },
        { new(ConnectionProblemKind.WrongModel, ShellyModels.TwoRelays, ShellyModels.OneRelay, FoundRelayCount: 1), "The board at this address has 1 relay, not 2.", "Wrong model" },
        { new(ConnectionProblemKind.WrongModel, ShellyModels.TwoRelays, FoundRelayCount: 6), "The board at this address has 6 relays, not 2.", "Wrong model" },
        { new(ConnectionProblemKind.CoverProfile, ShellyModels.TwoRelays), "The board is set up to drive a cover, not relays. Set its profile to \"switch\" on its own web page, then check again.", "Set up for a cover" },
        { new(ConnectionProblemKind.LoginNeeded, DevantechModels.Eth008), "The board asks for a password.", "Needs a password" },
        { new(ConnectionProblemKind.LoginNeeded, Vm201Model.Model), "The board asks for a user name and password.", "Needs a login" },
        { new(ConnectionProblemKind.LoginRefused, DevantechModels.Eth008), "The password is wrong.", "Wrong password" },
        { new(ConnectionProblemKind.LoginRefused, Vm204Model.Model), "The user name or password is wrong.", "Wrong login" },
        { new(ConnectionProblemKind.FirmwareTooOld, ShellyModels.TwoRelays, MinFirmware: "1.7.0"), "The board's firmware is too old. Update it to 1.7.0 or later on the board's own web page.", "Old firmware" },
        { new(ConnectionProblemKind.FirmwareTooOld, ShellyModels.TwoRelays), "The board's firmware is too old. Update it on the board's own web page.", "Old firmware" },
        { new(ConnectionProblemKind.AskedToWait, ShellyModels.TwoRelays), "The board asks Contactor to wait a while. If you just changed the password, check it.", "Asked to wait" },
        { new(ConnectionProblemKind.AskedToWait, Vm204Model.Model), "The board asks Contactor to wait a while. If you just changed the user name or password, check them.", "Asked to wait" },
    };

    public static TheoryData<ConnectionProblem, string, string> Swedish { get; } = new()
    {
        { new(ConnectionProblemKind.WrongModel, DevantechModels.Eth008, DevantechModels.Eth484), "Kortet på den här adressen är en annan modell: ETH484-B, inte ETH008-B.", "Fel modell" },
        { new(ConnectionProblemKind.WrongModel, DevantechModels.Eth008), "Kortet på den här adressen är en annan modell, inte ETH008-B.", "Fel modell" },
        { new(ConnectionProblemKind.WrongModel, ShellyModels.TwoRelays), "Kortet på den här adressen är en annan modell, inte Gen2+ 2.", "Fel modell" },
        { new(ConnectionProblemKind.WrongModel, ShellyModels.TwoRelays, ShellyModels.FourRelays, FoundRelayCount: 4), "Kortet på den här adressen har 4 reläer, inte 2.", "Fel modell" },
        { new(ConnectionProblemKind.WrongModel, ShellyModels.TwoRelays, ShellyModels.OneRelay, FoundRelayCount: 1), "Kortet på den här adressen har 1 relä, inte 2.", "Fel modell" },
        { new(ConnectionProblemKind.CoverProfile, ShellyModels.TwoRelays), "Kortet är inställt på att styra en rullgardin eller markis, inte reläer. Ställ in dess profil på \"switch\" på kortets egen webbsida och kontrollera sedan igen.", "Inställt för rullgardin" },
        { new(ConnectionProblemKind.LoginNeeded, DevantechModels.Eth008), "Kortet vill ha ett lösenord.", "Behöver lösenord" },
        { new(ConnectionProblemKind.LoginNeeded, Vm201Model.Model), "Kortet vill ha ett användarnamn och lösenord.", "Behöver inloggning" },
        { new(ConnectionProblemKind.LoginRefused, DevantechModels.Eth008), "Lösenordet är fel.", "Fel lösenord" },
        { new(ConnectionProblemKind.LoginRefused, Vm204Model.Model), "Användarnamnet eller lösenordet är fel.", "Fel inloggning" },
        { new(ConnectionProblemKind.FirmwareTooOld, ShellyModels.TwoRelays, MinFirmware: "1.7.0"), "Kortets firmware är för gammal. Uppdatera den till 1.7.0 eller senare på kortets egen webbsida.", "Gammal firmware" },
        { new(ConnectionProblemKind.FirmwareTooOld, ShellyModels.TwoRelays), "Kortets firmware är för gammal. Uppdatera den på kortets egen webbsida.", "Gammal firmware" },
        { new(ConnectionProblemKind.AskedToWait, ShellyModels.TwoRelays), "Kortet ber Contactor att vänta en stund. Kontrollera lösenordet om du nyss har ändrat det.", "Ber oss vänta" },
        { new(ConnectionProblemKind.AskedToWait, Vm204Model.Model), "Kortet ber Contactor att vänta en stund. Kontrollera användarnamnet och lösenordet om du nyss har ändrat dem.", "Ber oss vänta" },
    };

    // A new kind of problem gets its words in both languages, and a test here.
    [Fact]
    public void Should_HaveATestForEveryKindOfProblem_InBothLanguages()
    {
        Assert.Equal(Enum.GetValues<ConnectionProblemKind>().Order(), English.Select(p => p.Data.Item1.Kind).Distinct().Order());
        Assert.Equal(Enum.GetValues<ConnectionProblemKind>().Order(), Swedish.Select(p => p.Data.Item1.Kind).Distinct().Order());
    }

    // Only the problems about the login open the login fields: a wrong model or old firmware isn't fixed there.
    [Theory]
    [InlineData(ConnectionProblemKind.WrongModel, false)]
    [InlineData(ConnectionProblemKind.LoginNeeded, true)]
    [InlineData(ConnectionProblemKind.LoginRefused, true)]
    [InlineData(ConnectionProblemKind.FirmwareTooOld, false)]
    [InlineData(ConnectionProblemKind.AskedToWait, false)]
    [InlineData(ConnectionProblemKind.CoverProfile, false)]
    public void Should_SayWhetherAProblemIsAboutTheLogin(ConnectionProblemKind kind, bool aboutLogin)
    {
        Assert.Equal(aboutLogin, new ConnectionProblem(kind, ShellyModels.OneRelay).IsAboutLogin);
    }
}
