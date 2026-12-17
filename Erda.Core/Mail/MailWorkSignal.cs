using System.Threading.Channels;

namespace Erda.Core.Mail;

/// <summary>
/// Wakes the mail processor when intake stores a new mail. Coalescing: any number of
/// <see cref="Notify"/> calls before the next wait count as one wake-up. The DB is the queue, not this
/// signal, so a lost or extra wake-up costs nothing but a poll: the processor should still wait with a
/// timeout and drain every pending row each time it wakes.
/// </summary>
public sealed class MailWorkSignal
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    /// <summary>Signal that there may be pending work. Never blocks.</summary>
    public void Notify() => _channel.Writer.TryWrite(true);

    /// <summary>
    /// Wait until <see cref="Notify"/> is called (true) or <paramref name="timeout"/> elapses (false). A
    /// notification that arrived before the call is consumed at once. Throws when <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (_channel.Reader.TryRead(out _))
            return true;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await _channel.Reader.ReadAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
