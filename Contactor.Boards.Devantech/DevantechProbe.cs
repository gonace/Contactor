using System.Net.Sockets;

namespace Contactor.Boards.Devantech;

/// <summary>
/// "Find devices on the network": whether a Devantech ETH relay board answers at one address, on its binary command
/// port (<see cref="DevantechApi.DefaultPort"/>, 17494), and which model it is. One TCP connection, closed after, and
/// only the commands the client sends first on every connection: <c>10</c> (its module id, hardware and firmware, 3
/// bytes), whose module id names the model (<see cref="DevantechModels.ModelFor"/>), then <c>7A</c> (whether it is
/// locked, 1 byte). In the search that is all: a locked board is one that asks for a password, with its model. With
/// the password a person typed for it, a locked board also gets <c>79</c> and the password, as the client unlocks it.
/// Nothing that switches a relay or changes a setting. Every answer is read to its fixed length only, so a device that
/// sends more than it was asked is no Devantech board. The board names only its model, never itself, so it has no name
/// of its own here. Sources: the README ("Finding it on the network").
/// </summary>
public static class DevantechProbe
{
    /// <summary>
    /// Asks <paramref name="target"/>. <paramref name="password"/> empty in the search; the password a person typed for
    /// the board when adding it. The whole exchange, the connection included, times out after <paramref name="timeout"/>
    /// on <paramref name="timeProvider"/>. Throws <see cref="OperationCanceledException"/> only when
    /// <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public static async Task<DeviceProbe> AskAsync(
        BoardEndpoint target,
        string password,
        TimeProvider timeProvider,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(timeProvider);

        using var timer = new CancellationTokenSource(timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        using var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(target.Host, target.Port, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return DeviceProbe.NoAnswer;
        }
        catch (Exception ex) when (ex is SocketException or IOException or ArgumentException)
        {
            return DeviceProbe.NoAnswer;
        }

        var stream = tcp.GetStream();
        var info = await ExchangeAsync(tcp, stream, DevantechProtocol.GetModuleInfo(), linked.Token, cancellationToken).ConfigureAwait(false);
        if (info.Bytes is not { } module)
        {
            // Nothing came back in time: no answer, as for no connection.
            return info.TimedOut ? DeviceProbe.NoAnswer : DeviceProbe.NotThisMake;
        }

        // A module id of a board the app doesn't support or doesn't know is no board it can add.
        if (DevantechModels.ModelFor(module[0]) is not { } model)
        {
            return DeviceProbe.NotThisMake;
        }

        var unlock = await ExchangeAsync(tcp, stream, DevantechProtocol.GetUnlockTime(), linked.Token, cancellationToken).ConfigureAwait(false);
        if (unlock.Bytes is not { } lockAnswer)
        {
            return DeviceProbe.NotThisMake;
        }

        var seconds = lockAnswer[0];
        if (seconds is DevantechApi.NoPassword or (> DevantechApi.Locked and <= DevantechApi.UnlockSeconds))
        {
            return new DeviceProbe(DeviceProbeOutcome.Found, model);
        }

        if (seconds != DevantechApi.Locked)
        {
            // 31 to 254: a value 7A can't have.
            return DeviceProbe.NotThisMake;
        }

        if (password.Length == 0)
        {
            return DeviceProbe.Password(given: false, model: model);
        }

        // A password the board can't take is never sent: it can't be the board's.
        if (DevantechModels.CheckPassword(password) is not null)
        {
            return DeviceProbe.Password(given: true, model: model);
        }

        var result = await ExchangeAsync(tcp, stream, DevantechProtocol.Password(password), linked.Token, cancellationToken).ConfigureAwait(false);
        return result.Bytes is not { } passwordAnswer ? DeviceProbe.NotThisMake
            : passwordAnswer[0] == DevantechApi.PasswordAccepted ? new DeviceProbe(DeviceProbeOutcome.Found, model)
            : passwordAnswer[0] == DevantechApi.PasswordRefused ? DeviceProbe.Password(given: true, model: model)
            : DeviceProbe.NotThisMake;
    }

    // Sends one command in one write and reads its answer, exactly its length. No answer (TimedOut): nothing came in
    // time. No answer, not timed out: the connection closed or broke first, or more came than the answer's length.
    private static async Task<Answer> ExchangeAsync(TcpClient tcp, NetworkStream stream, DevantechRequest request, CancellationToken token, CancellationToken cancellationToken)
    {
        try
        {
            await stream.WriteAsync(request.Bytes, token).ConfigureAwait(false);
            var answer = await DevantechProtocol.ReadAnswerAsync(stream, request.AnswerLength, token).ConfigureAwait(false);

            // Bytes past the answer were never asked for: a Devantech board sends only the answer's length.
            return tcp.Available > 0 ? default : new Answer(answer, TimedOut: false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new Answer(null, TimedOut: true);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            return default;
        }
    }

    // An answer read, or null with whether it was for want of time.
    private readonly record struct Answer(byte[]? Bytes, bool TimedOut);
}
