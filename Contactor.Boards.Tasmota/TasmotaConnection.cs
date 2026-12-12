using Microsoft.Extensions.Options;

namespace Contactor.Boards.Tasmota;

/// <summary>
/// The Tasmota device's connection as an <see cref="IBoardConnection"/>; the connection itself is
/// <see cref="TasmotaClient"/>'s. Its login is the device's web password alone: the user is always "admin"
/// (<see cref="TasmotaApi.Username"/>), so the user name is always empty.
/// </summary>
public sealed class TasmotaConnection : IBoardConnection
{
    private readonly TasmotaClient _client;
    private readonly TasmotaOptions _options;

    public TasmotaConnection(TasmotaClient client, IOptions<TasmotaOptions> options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        _client = client;
        _options = options.Value;
    }

    public BoardEndpoint DefaultEndpoint => new(_options.Host, _options.Port);

    // The client checked the settings' password when it was created.
    public BoardLogin DefaultLogin => new("", _options.Password ?? "");

    public BoardEndpoint Endpoint => _client.Endpoint;

    public BoardLogin Login => new("", _client.Password);

    public void SetEndpoint(BoardEndpoint endpoint)
    {
        _client.SetEndpoint(endpoint);
    }

    /// <summary>Connects again with another password; throws for a login <see cref="CheckLogin"/> refuses.</summary>
    public void SetLogin(BoardLogin login)
    {
        if (CheckLogin(login) is { } error)
        {
            throw new ArgumentException(error.ToString(), nameof(login));
        }

        _client.SetPassword(login.Password);
    }

    public LoginProblem? CheckLogin(BoardLogin login)
    {
        ArgumentNullException.ThrowIfNull(login);
        return login.Username.Length > 0
            ? new LoginProblem(LoginProblemKind.PasswordOnly, LoginField.UserName, Board: TasmotaModels.Brand)
            : TasmotaModels.CheckPassword(login.Password);
    }

    public void TryAgain()
    {
        _client.TryAgain();
    }

    public Task RunAsync(CancellationToken cancellationToken)
    {
        return _client.RunAsync(cancellationToken);
    }
}
