using System.Globalization;
using Erda.Core.Configuration;
using Erda.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Erda.Tests;

/// <summary>
/// <see cref="InboxWriter"/> (the MCP <c>send_to_inbox</c> logic) over a real <see cref="VaultService"/> in a
/// temp directory: naming from an untrusted title, never overwriting, YAML-safe frontmatter, merging a
/// caller's own frontmatter into one block, and the size/emptiness/URL guards.
/// </summary>
public class InboxWriterTests
{
    private static (InboxWriter Writer, VaultService Vault, FakeActivityRecorder Recorder, FakeClock Clock) Make()
    {
        var dir = Path.Combine(Path.GetTempPath(), "erda-vault-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var vault = new VaultService(Options.Create(new ErdaOptions { VaultPath = dir }));
        var recorder = new FakeActivityRecorder();
        var clock = new FakeClock();
        return (new InboxWriter(vault, clock, recorder, NullLogger<InboxWriter>.Instance), vault, recorder, clock);
    }

    /// <summary>The lines between the opening and closing <c>---</c> of a note.</summary>
    private static List<string> Frontmatter(string note)
    {
        var lines = note.Split('\n');
        Assert.Equal("---", lines[0]);
        var end = Array.IndexOf(lines, "---", 1);
        Assert.True(end > 0, "frontmatter is not closed");
        return lines[1..end].ToList();
    }

    private static string Body(string note)
    {
        var lines = note.Split('\n');
        var end = Array.IndexOf(lines, "---", 1);
        return string.Join('\n', lines[(end + 1)..]);
    }

    // ---- Writing + frontmatter ----

    [Fact]
    public void Writes_a_new_inbox_note_named_after_the_title_with_provenance_frontmatter()
    {
        var (writer, vault, _, clock) = Make();

        var path = writer.Write("Rust ownership", "# Rust\n\nBorrowing rules.", "https://example.com/rust");

        Assert.Equal("1 Inbox/Rust ownership.md", path);
        var note = vault.ReadNote(path);
        var fm = Frontmatter(note);
        Assert.Equal("title: \"Rust ownership\"", fm[0]);
        Assert.Equal("source: claude", fm[1]);
        Assert.StartsWith("created: ", fm[2]);
        Assert.Equal(clock.UtcNow, DateTimeOffset.Parse(fm[2]["created: ".Length..], CultureInfo.InvariantCulture));
        Assert.Equal("source_url: \"https://example.com/rust\"", fm[3]);
        Assert.Equal(4, fm.Count);
        Assert.Equal("# Rust\n\nBorrowing rules.\n", Body(note));
    }

    [Fact]
    public void Omits_source_url_when_none_is_given()
    {
        var (writer, vault, _, _) = Make();

        var path = writer.Write("Plain", "body", null);

        Assert.DoesNotContain(Frontmatter(vault.ReadNote(path)), l => l.StartsWith("source_url"));
    }

    [Fact]
    public void Records_an_mcp_activity_entry()
    {
        var (writer, _, recorder, _) = Make();

        var path = writer.Write("Activity", "body", null);

        var entry = Assert.Single(recorder.Records);
        Assert.Equal("mcp", entry.Kind);
        Assert.Contains(path, entry.Summary);
    }

    [Fact]
    public void Normalises_bom_and_crlf_before_writing()
    {
        var (writer, vault, _, _) = Make();

        var path = writer.Write("Crlf", "\uFEFF---\r\ntags: x\r\n---\r\nline one\r\nline two", null);

        var note = vault.ReadNote(path);
        Assert.DoesNotContain("\r", note);
        Assert.Contains("tags: x", Frontmatter(note));
        Assert.Equal("line one\nline two\n", Body(note));
    }

    // ---- Never overwrite ----

    [Fact]
    public void A_taken_name_gets_a_numeric_suffix_and_the_existing_note_is_untouched()
    {
        var (writer, vault, _, _) = Make();
        vault.WriteNote("1 Inbox/Idea.md", "ORIGINAL");

        var second = writer.Write("Idea", "second", null);
        var third = writer.Write("Idea", "third", null);

        Assert.Equal("1 Inbox/Idea-2.md", second);
        Assert.Equal("1 Inbox/Idea-3.md", third);
        Assert.Equal("ORIGINAL", vault.ReadNote("1 Inbox/Idea.md"));
        Assert.Contains("second", vault.ReadNote(second));
    }

    [Fact]
    public async Task Concurrent_writes_with_the_same_title_never_clobber_each_other()
    {
        var (writer, vault, _, _) = Make();

        var paths = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(i => Task.Run(() => writer.Write("Same", $"body {i}", null))));

        Assert.Equal(20, paths.Distinct().Count());
        for (var i = 0; i < 20; i++)
            Assert.Contains($"body {i}", vault.ReadNote(paths[i]));
    }

    // ---- File names from untrusted titles ----

    [Theory]
    [InlineData("a/b\\c:d*e?f\"g<h>i|j#k^l[m]n", "a b c d e f g h i j k l m n")]
    [InlineData("../../etc/passwd", "etc passwd")]
    [InlineData(".hidden note", "hidden note")]
    [InlineData("  spaced   out  ", "spaced out")]
    [InlineData("Trailing dots...", "Trailing dots")]
    [InlineData("Already.md", "Already")]
    [InlineData("line\nbreak\ttab", "line break tab")]
    [InlineData("Ünïcödé Notiz", "Ünïcödé Notiz")]
    public void Title_becomes_a_safe_file_name_inside_the_inbox(string title, string expectedName)
    {
        var (writer, _, _, _) = Make();

        var path = writer.Write(title, "body", null);

        Assert.Equal($"1 Inbox/{expectedName}.md", path);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("///")]
    [InlineData("...")]
    public void A_title_with_nothing_usable_falls_back_to_a_dated_name(string title)
    {
        var (writer, _, _, clock) = Make();

        var path = writer.Write(title, "body", null);

        Assert.Equal($"1 Inbox/{clock.UtcNow.ToLocalTime():yyyy-MM-dd_HHmm}_claude.md", path);
    }

    [Fact]
    public void An_empty_title_is_not_written_to_frontmatter()
    {
        var (writer, vault, _, _) = Make();

        var path = writer.Write("", "body", null);

        Assert.DoesNotContain(Frontmatter(vault.ReadNote(path)), l => l.StartsWith("title"));
    }

    [Fact]
    public void A_long_title_is_cut_for_the_file_name_but_kept_whole_in_frontmatter()
    {
        var (writer, vault, _, _) = Make();
        var title = string.Join(' ', Enumerable.Repeat("word", 50)); // 249 chars

        var path = writer.Write(title, "body", null);

        var name = Path.GetFileNameWithoutExtension(path);
        Assert.True(name.Length <= InboxWriter.MaxFileNameChars);
        Assert.False(name.EndsWith(' '));
        Assert.Contains($"title: \"{title}\"", Frontmatter(vault.ReadNote(path)));
    }

    [Fact]
    public void An_emoji_title_is_cut_on_a_grapheme_boundary_within_the_byte_budget()
    {
        var (writer, _, _, _) = Make();
        var title = string.Concat(Enumerable.Repeat("👍🏽", 60)); // 4 UTF-16 units / 8 bytes each

        var path = writer.Write(title, "body", null);

        var name = Path.GetFileNameWithoutExtension(path);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(name) <= 180);
        Assert.Equal(0, name.Length % "👍🏽".Length); // no half emoji, no orphaned skin-tone modifier
        Assert.DoesNotContain('\uFFFD', name);
    }

    [Fact]
    public void A_title_over_the_limit_is_rejected()
    {
        var (writer, _, _, _) = Make();

        var ex = Assert.Throws<ArgumentException>(() => writer.Write(new string('t', InboxWriter.MaxTitleChars + 1), "body", null));
        Assert.Contains("title", ex.Message);
    }

    // ---- YAML safety ----

    [Fact]
    public void Untrusted_title_and_url_cannot_inject_frontmatter_keys()
    {
        var (writer, vault, _, _) = Make();
        var title = "Evil\" \\ \nsource: hacked\n---\n# not a heading";

        var path = writer.Write(title, "body", "https://example.com/?q=\"x\"%0Asource:%20hacked");

        var fm = Frontmatter(vault.ReadNote(path));
        Assert.Equal(["source: claude"], fm.Where(l => l.StartsWith("source:")));
        Assert.Equal("title: \"Evil\\\" \\\\ \\nsource: hacked\\n---\\n# not a heading\"", fm[0]);
        Assert.Equal("source_url: \"https://example.com/?q=\\\"x\\\"%0Asource:%20hacked\"", fm[3]);
    }

    [Theory]
    [InlineData("tab\there", "\"tab\\there\"")]
    [InlineData("bell\u0007", "\"bell\\u0007\"")]
    [InlineData("ls\u2028ps\u2029x", "\"ls\\u2028ps\\u2029x\"")]
    [InlineData("plain: colon # hash", "\"plain: colon # hash\"")]
    public void Frontmatter_values_escape_non_printables_and_keep_the_rest(string title, string expected)
    {
        var (writer, vault, _, _) = Make();

        var path = writer.Write(title, "body", null);

        Assert.Equal($"title: {expected}", Frontmatter(vault.ReadNote(path))[0]);
    }

    // ---- Caller frontmatter ----

    [Fact]
    public void Caller_frontmatter_is_merged_into_one_block_and_cannot_override_provenance()
    {
        var (writer, vault, _, _) = Make();
        const string markdown =
            "---\n" +
            "tags:\n- reading\n- rust\n" +
            "source: web\n" +
            "Title: |\n  multi\n  line\n" +
            "author: \"Someone\"\n" +
            "created: 1999-01-01\n" +
            "---\n" +
            "# Body\n";

        var path = writer.Write("Merged", markdown, null);

        var note = vault.ReadNote(path);
        Assert.Equal(2, note.Split('\n').Count(l => l == "---"));
        var fm = Frontmatter(note);
        Assert.Equal(["title: \"Merged\"", "source: claude"], fm.Take(2));
        Assert.Contains("tags:", fm);
        Assert.Contains("- reading", fm);
        Assert.Contains("- rust", fm);
        Assert.Contains("author: \"Someone\"", fm);
        Assert.DoesNotContain("source: web", fm);
        Assert.DoesNotContain(fm, l => l.Contains("multi") || l.Contains("1999"));
        Assert.Single(fm, l => l.StartsWith("created:"));
        Assert.Equal("# Body\n", Body(note));
    }

    [Fact]
    public void An_unterminated_leading_rule_is_body_text_not_frontmatter()
    {
        var (writer, vault, _, _) = Make();

        var path = writer.Write("Rule", "---\nnot frontmatter", null);

        var note = vault.ReadNote(path);
        Assert.Equal(3, Frontmatter(note).Count);
        Assert.Equal("---\nnot frontmatter\n", Body(note));
    }

    // ---- Guards ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\t ")]
    [InlineData("---\ntags: x\n---\n   \n")]
    public void Empty_content_is_rejected_and_nothing_is_written(string? markdown)
    {
        var (writer, vault, recorder, _) = Make();

        var ex = Assert.Throws<ArgumentException>(() => writer.Write("Empty", markdown, null));

        Assert.Contains("empty", ex.Message);
        Assert.Empty(vault.ListNotes(null));
        Assert.Empty(recorder.Records);
    }

    [Fact]
    public void Content_over_the_cap_is_rejected()
    {
        var (writer, vault, _, _) = Make();

        var ex = Assert.Throws<ArgumentException>(() =>
            writer.Write("Huge", new string('x', InboxWriter.MaxContentBytes + 1), null));

        Assert.Contains("too large", ex.Message);
        Assert.Empty(vault.ListNotes(null));
    }

    [Fact]
    public void Content_at_the_cap_is_accepted()
    {
        var (writer, vault, _, _) = Make();

        var path = writer.Write("Big", new string('x', InboxWriter.MaxContentBytes), null);

        Assert.True(vault.Exists(path));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://example.com/file")]
    [InlineData("/relative/path")]
    [InlineData("not a url")]
    public void A_source_url_that_is_not_absolute_http_is_rejected(string url)
    {
        var (writer, vault, _, _) = Make();

        var ex = Assert.Throws<ArgumentException>(() => writer.Write("Url", "body", url));

        Assert.Contains("source_url", ex.Message);
        Assert.Empty(vault.ListNotes(null));
    }

    [Fact]
    public void A_blank_source_url_counts_as_none()
    {
        var (writer, vault, _, _) = Make();

        var path = writer.Write("Blank url", "body", "   ");

        Assert.DoesNotContain(Frontmatter(vault.ReadNote(path)), l => l.StartsWith("source_url"));
    }
}
