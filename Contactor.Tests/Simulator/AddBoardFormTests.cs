using System.Globalization;
using Contactor.Simulator;
using Contactor.Tests.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Contactor.Tests.Simulator;

/// <summary>The page's "Add a board" panel: manufacturer, model, port and login, and the board it adds.</summary>
public sealed class AddBoardFormTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 19, 18, 0, 0, TimeSpan.Zero);

    private readonly SimulatedBoards _boards = new(NullLoggerFactory.Instance, new FixedTimeProvider(Now), Options.Create(new SimulatorOptions()));

    public async ValueTask DisposeAsync()
    {
        await _boards.DisposeAsync();
    }

    // The demo gives each visitor's simulator its own ports (Issue #606): a board opens only there.
    [Fact]
    public async Task Should_OfferAndTakeOnlyAPortInItsBlock_WhenItHasOne()
    {
        var port = SimulatedBoardsTests.FreePort();
        var block = string.Create(CultureInfo.InvariantCulture, $"{port}-{port}");
        await using var boards = new SimulatedBoards(
            NullLoggerFactory.Instance, new FixedTimeProvider(Now), Options.Create(new SimulatorOptions { Ports = block }));
        var form = new AddBoardForm(boards);
        form.Open();
        Assert.Equal(port.ToString(CultureInfo.InvariantCulture), form.Port);

        form.Port = "9760";
        Assert.Null(form.Add());
        Assert.Equal($"Choose a port from {port} to {port}.", form.Error);
        Assert.Empty(boards.Boards);

        form.Port = port.ToString(CultureInfo.InvariantCulture);
        Assert.Equal(port, form.Add());

        // Its one port is taken now: nothing more to offer.
        form.Open();
        Assert.Equal("", form.Port);
    }

    [Theory]
    [InlineData("", "", "", "The port is a number from 1 to 65535.")]
    [InlineData("x", "", "", "The port is a number from 1 to 65535.")]
    [InlineData("0", "", "", "The port is a number from 1 to 65535.")]
    [InlineData("65536", "", "", "The port is a number from 1 to 65535.")]
    [InlineData("-1", "", "", "The port is a number from 1 to 65535.")]
    [InlineData(null, "", "secret", "Write the user name too, or leave both empty.")]
    [InlineData(null, "johnjohnj", "secret", "The user name can be at most 8 characters on the relay board.")]
    public void Should_KeepTheChecksItHad(string? port, string username, string password, string error)
    {
        var form = new AddBoardForm(_boards);
        form.Open();
        form.Port = port ?? SimulatedBoardsTests.FreePort().ToString(CultureInfo.InvariantCulture);
        form.Username = username;
        form.Password = password;

        Assert.Null(form.Add());

        Assert.Contains(error, form.Error, StringComparison.Ordinal);
        Assert.True(form.IsOpen);
        Assert.Empty(_boards.Boards);
    }

    // A board that always has a login (Issue #586): the panel starts with a new board's, refuses none, and the card says it.
    [Fact]
    public void Should_StartWithTheFactoryCommunity_AndRefuseNone_ForABoardThatAlwaysHasALogin()
    {
        var form = new AddBoardForm(_boards);
        form.Open();
        form.ChooseManufacturer("Denkovi");
        form.ChooseModel("denkovi-daenetip2-v2-8");
        Assert.Equal("private", form.Password);
        form.Port = SimulatedBoardsTests.FreePort().ToString(CultureInfo.InvariantCulture);

        form.Password = "";
        Assert.Null(form.Add());
        Assert.Equal("The board always has a community: write it as the password.", form.Error);
        Assert.Empty(_boards.Boards);

        form.Password = "apple";
        Assert.NotNull(form.Add());
        Assert.Equal("community apple", _boards.Boards.Single().Login);

        // From the settings without one, it runs with the factory community, which its card shows.
        Assert.Null(_boards.Add("denkovi-daenetip2-v2-8", SimulatedBoardsTests.FreePort(), null, null, fromSettings: true));
        Assert.Equal("community private", _boards.Boards.Single(b => b.FromSettings).Login);
    }
}
