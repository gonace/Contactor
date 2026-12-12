using Contactor.Boards;
using Contactor.Boards.Tasmota;
using Contactor.Web.Features.Boards;

namespace Contactor.Web.Features.Tasmota;

public static class TasmotaBoards
{
    /// <summary>
    /// A device that runs Tasmota, with 1 to 4 relays, built by the board catalogue when one is chosen:
    /// <see cref="TasmotaClient"/> behind the app's board interfaces, with its settings from <c>Tasmota</c>. It has
    /// nothing of its own in the app: what its relays do after a power cut is set through the board's interfaces, as any
    /// board's.
    /// </summary>
    public static ActiveBoard Create(BoardModel model, BoardSetup setup, IServiceProvider app, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(configuration);
        var services = ActiveBoard.NewServices(model, app);
        services.AddOptions<TasmotaOptions>()
            .Bind(setup.Settings(configuration.GetSection(TasmotaOptions.SectionName)))
            .ValidateDataAnnotations();
        services.AddSingleton<TasmotaClient>();
        services.AddSingleton<TasmotaBoard>();
        services.AddSingleton<TasmotaConnection>();
        services.AddSingleton<TasmotaTraffic>();
        return ActiveBoard.Build<TasmotaBoard, TasmotaConnection, TasmotaTraffic>(model, setup, services);
    }
}
