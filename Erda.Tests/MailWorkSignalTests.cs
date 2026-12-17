using Erda.Core.Mail;
using Xunit;

namespace Erda.Tests;

/// <summary>The processor's wake-up: coalescing, never blocking the notifier, and a timeout as the fallback poll.</summary>
public class MailWorkSignalTests
{
    [Fact]
    public async Task A_notification_before_the_wait_is_consumed_at_once()
    {
        var signal = new MailWorkSignal();
        signal.Notify();
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task Without_a_notification_the_wait_times_out()
    {
        Assert.False(await new MailWorkSignal().WaitAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None));
    }

    [Fact]
    public async Task Many_notifications_coalesce_into_one_wake_up()
    {
        var signal = new MailWorkSignal();
        for (var i = 0; i < 100; i++) signal.Notify();

        Assert.True(await signal.WaitAsync(TimeSpan.Zero, CancellationToken.None));
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None));
    }

    [Fact]
    public async Task A_waiting_processor_is_woken()
    {
        var signal = new MailWorkSignal();
        var wait = signal.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        signal.Notify();
        Assert.True(await wait);
    }

    [Fact]
    public async Task Shutdown_cancels_the_wait()
    {
        using var cts = new CancellationTokenSource();
        var wait = new MailWorkSignal().WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }
}
