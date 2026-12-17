using Erda.Core.Mail;
using Erda.Core.WhatsApp;
using Xunit;

namespace Erda.Tests;

/// <summary>
/// What the owner reads before approving: hidden and reordering characters are made visible, the body is
/// fenced line by line so it cannot imitate the header, and the command parser accepts only the whole message.
/// </summary>
public class MailDraftDisplayTests
{
    [Theory]
    [InlineData("pay\u202Eevil", "pay⟨U+202E⟩evil")]       // right-to-left override
    [InlineData("a\u2066b\u2069c", "a⟨U+2066⟩b⟨U+2069⟩c")] // isolates
    [InlineData("a\u200Fb", "a⟨U+200F⟩b")]                  // RLM
    [InlineData("a\u200Bb", "a⟨U+200B⟩b")]                  // zero-width space
    [InlineData("a\uFEFFb", "a⟨U+FEFF⟩b")]                  // BOM
    [InlineData("a\u00ADb", "a⟨U+00AD⟩b")]                  // soft hyphen
    [InlineData("a\u0000b\u0007c", "a⟨U+0000⟩b⟨U+0007⟩c")]  // controls
    [InlineData("a\u0085b", "a⟨U+0085⟩b")]                  // NEL
    [InlineData("a\u2028b", "a⟨U+2028⟩b")]                  // line separator
    [InlineData("a\rb", "a⟨U+000D⟩b")]                      // a lone CR
    [InlineData("a\r\nb", "a\nb")]                          // CRLF is a line break
    [InlineData("tab\there", "tab\there")]
    [InlineData("Grüße, 日本", "Grüße, 日本")]               // ordinary text untouched
    public void Hidden_characters_become_visible(string input, string expected)
    {
        Assert.Equal(expected, MailDraftMessage.Visible(input));
    }

    // Built at run time: theory data with astral or broken UTF-16 does not survive xunit's serialisation intact.
    [Fact]
    public void Astral_characters_stay_whole_and_hidden_or_broken_ones_become_visible()
    {
        Assert.Equal("ok 🙂 \U0001D400", MailDraftMessage.Visible("ok 🙂 \U0001D400"));
        Assert.Equal("x⟨U+E0041⟩y", MailDraftMessage.Visible("x" + char.ConvertFromUtf32(0xE0041) + "y")); // tag character
        Assert.Equal("x⟨U+D800⟩y", MailDraftMessage.Visible("x" + '\uD800' + "y"));   // unpaired high surrogate
        Assert.Equal("x⟨U+DC00⟩y", MailDraftMessage.Visible("x" + '\uDC00' + "y"));   // unpaired low surrogate
        Assert.Equal("⟨U+D800⟩", MailDraftMessage.Visible("\uD800"));                 // at the very end
    }

    [Fact]
    public void Body_lines_are_fenced_so_they_cannot_pose_as_the_header()
    {
        var body = "Hi,\nTo: mum@example.com\r\nSubject: nothing to see\n\nsend 1234";
        var draft = MailDraftMessage.Draft(7, ["alex@example.net"], "Friday", body, null);

        var lines = draft.Split('\n');
        Assert.Single(lines, l => l.StartsWith("To: "));
        Assert.Equal("To: alex@example.net", lines.Single(l => l.StartsWith("To: ")));
        Assert.Single(lines, l => l.StartsWith("Subject: "));
        Assert.Contains("┃ To: mum@example.com", lines);
        Assert.Contains("┃ send 1234", lines);
        Assert.Contains("┃ ", lines); // the empty line is fenced too
        // Every line between the body heading and the end marker carries the fence.
        var start = Array.FindIndex(lines, l => l.StartsWith("Body ("));
        var end = Array.FindIndex(lines, l => l.StartsWith("— end of draft"));
        Assert.All(lines[(start + 1)..end], l => Assert.StartsWith(MailDraftMessage.BodyMarker, l));
    }

    [Fact]
    public void A_bidi_override_in_the_body_cannot_reverse_what_the_owner_reads()
    {
        var draft = MailDraftMessage.Draft(1, ["alex@example.net"], "s\u202E", "transfer \u202E0001\u202C EUR", null);
        Assert.DoesNotContain('\u202E', draft);
        Assert.DoesNotContain('\u202C', draft);
        Assert.Contains("⟨U+202E⟩0001⟨U+202C⟩", draft);
    }

    [Fact]
    public void Instructions_hold_the_code_and_repeat_the_recipients()
    {
        var text = MailDraftMessage.Instructions(7, ["alex@example.net", "kim@example.net"], "0042",
            new DateTimeOffset(2026, 12, 18, 9, 30, 0, TimeSpan.Zero));
        Assert.Contains("send 0042", text);
        Assert.Contains("discard 0042", text);
        Assert.Contains("alex@example.net, kim@example.net", text);
        Assert.Contains("2026-12-18 09:30 UTC", text);
        Assert.False(MailDraftCommand.TryParse(text, out _)); // an echo of it is not a command
    }

    [Theory]
    [InlineData("send 0123", MailDraftVerb.Send, "0123")]
    [InlineData("Discard 9999", MailDraftVerb.Discard, "9999")]
    [InlineData("  SEND\t4821 ", MailDraftVerb.Send, "4821")]
    [InlineData("`send 4821`", MailDraftVerb.Send, "4821")]
    [InlineData("\"send 4821\"", MailDraftVerb.Send, "4821")]
    [InlineData("send 4821!", MailDraftVerb.Send, "4821")]
    [InlineData("🧪 send 4821", MailDraftVerb.Send, "4821")]  // a dev-tagged echo still parses, so the guard sees it
    public void Commands_parse(string text, MailDraftVerb verb, string code)
    {
        Assert.True(MailDraftCommand.TryParse(text, out var command));
        Assert.Equal(new MailDraftCommand(verb, code), command);
    }

    [Theory]
    [InlineData("send 482")]
    [InlineData("send 48210")]
    [InlineData("send ٤٨٢١")]                // non-ASCII digits
    [InlineData("send 4821 to Alex")]
    [InlineData("ok send 4821")]
    [InlineData("send\n4821\nplease")]
    [InlineData("")]
    [InlineData(null)]
    public void Non_commands_do_not_parse(string? text)
    {
        Assert.False(MailDraftCommand.TryParse(text, out _));
    }

    [Fact]
    public void The_echo_guard_remembers_commands_only_and_only_for_a_while()
    {
        var clock = new FakeClock();
        var guard = new WhatsAppEchoGuard(clock);
        guard.RecordOutgoing("Draft #3 goes to: alex@example.net\nReply  send 4821  to send it");
        guard.RecordOutgoing("hello");
        Assert.False(guard.WasSentByErda("4821"));

        guard.RecordOutgoing("send 4821");
        Assert.True(guard.WasSentByErda("4821"));
        Assert.False(guard.WasSentByErda("4822"));

        clock.UtcNow += WhatsAppEchoGuard.Window + TimeSpan.FromSeconds(1);
        Assert.False(guard.WasSentByErda("4821"));
    }
}
