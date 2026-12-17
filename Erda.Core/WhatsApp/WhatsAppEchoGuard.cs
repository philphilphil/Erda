using Erda.Core.Mail;
using Erda.Core.Services;

namespace Erda.Core.WhatsApp;

/// <summary>
/// Remembers every mail-draft command (<c>send 1234</c> / <c>discard 1234</c>) that Erda ITSELF sent on
/// WhatsApp in the last <see cref="Window"/>, so an inbound command identical to one is recognised as Erda's
/// own output coming back rather than the owner's decision.
/// <para>
/// The bridge already drops every message its own account sent (<c>relayDecision</c> in
/// <c>whatsapp-bridge/relay.go</c>), so normally nothing Erda writes is ever relayed back. This is the
/// second, independent layer: if a bridge change or a re-pairing ever let Erda's messages through, a model
/// reply consisting of a draft command still could not approve that draft. Only commands are remembered,
/// never other text, and nothing about them is logged.
/// </para>
/// </summary>
public sealed class WhatsAppEchoGuard(IClock clock)
{
    /// <summary>How long an outgoing command is remembered.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(30);

    private readonly object _gate = new();
    private readonly List<(MailDraftCommand Command, DateTimeOffset At)> _sent = [];

    /// <summary>Called by the sender for every outgoing text; remembers it only if it parses as a draft command.</summary>
    public void RecordOutgoing(string? text)
    {
        if (!MailDraftCommand.TryParse(text, out var command))
            return;
        lock (_gate)
        {
            Prune();
            _sent.Add((command, clock.UtcNow));
        }
    }

    /// <summary>True when Erda itself sent a message with this code (either verb) within <see cref="Window"/>.</summary>
    public bool WasSentByErda(string code)
    {
        lock (_gate)
        {
            Prune();
            return _sent.Any(s => s.Command.Code == code);
        }
    }

    private void Prune()
    {
        var cutoff = clock.UtcNow - Window;
        _sent.RemoveAll(s => s.At < cutoff);
    }
}
