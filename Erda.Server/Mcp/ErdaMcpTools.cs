using System.ComponentModel;
using Erda.Agents.Mcp;
using Erda.Core.Services;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Erda.Server.Mcp;

/// <summary>
/// The MCP tool surface Claude sees — deliberately two write-only tools and nothing that reads, searches
/// or deletes. Thin by design: the logic (and its tests) lives in <see cref="InboxWriter"/> and
/// <see cref="AskErdaService"/>; this class only names the tools, describes them for the model, and turns
/// expected failures into <see cref="McpException"/>s, whose message the SDK passes on to Claude (any
/// other exception reaches Claude as a generic error).
/// </summary>
[McpServerToolType]
public sealed class ErdaMcpTools(InboxWriter inbox, AskErdaService ask)
{
    [McpServerTool(Name = "send_to_inbox", Title = "Send to Erda's inbox",
        ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Save content as a NEW note in the owner's Obsidian vault, in the inbox folder '1 Inbox/', exactly as " +
        "given — nothing is rewritten, summarised or filed elsewhere. Use it when the owner says 'send this to " +
        "Erda', 'save this', or 'put this in my inbox/notes'. It never overwrites or edits an existing note (a " +
        "taken name gets a numeric suffix), and it cannot read anything back. Returns the vault path of the new note.")]
    public string SendToInbox(
        [Description("Short, descriptive note title in the content's language; it becomes the file name " +
                     "(characters not allowed in file names or Obsidian links are replaced). May be empty, " +
                     "in which case a dated name is used.")]
        string title,
        [Description("The complete note body in Markdown (Obsidian-flavoured; [[wikilinks]] are fine), at most " +
                     "500 KB. Include everything worth keeping: this is all that gets saved. Optional YAML " +
                     "frontmatter at the top is merged into the note's own (title/source/created/source_url " +
                     "are set by Erda).")]
        string markdown,
        // snake_case on purpose: the parameter name is the argument name in the tool's JSON schema.
        [Description("Optional absolute http(s) URL the content came from (article, page, video), recorded " +
                     "as source_url in the note's frontmatter. Omit when there is none.")]
        string? source_url = null)
    {
        try
        {
            return $"Saved to {inbox.Write(title, markdown, source_url)}";
        }
        catch (ArgumentException ex)
        {
            throw new McpException(ex.Message);
        }
        catch (IOException ex)
        {
            throw new McpException($"Could not write the note: {ex.Message}");
        }
    }

    [McpServerTool(Name = "ask_erda", Title = "Ask Erda",
        ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description(
        "Ask Erda — the owner's personal assistant agent — to act with its own tools, as if the owner had " +
        "messaged it directly: e.g. set a reminder, add an item to an Apple Reminders list, create a calendar " +
        "event, add a todo, or update a note in the vault. Every call is a fresh, independent turn: Erda sees " +
        "ONLY this message (plus the current time), not this conversation, so include every detail it needs " +
        "(dates, times, names, exact wording). Returns Erda's reply. If the turn takes longer than about 80 " +
        "seconds, it returns a 'still working' note instead and Erda delivers the result to the owner on " +
        "WhatsApp — do not resend the request in that case. To simply save content as a note, use " +
        "send_to_inbox instead.")]
    public async Task<string> AskErda(
        [Description("The request for Erda, self-contained and in plain language.")]
        string message,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ask.AskAsync(message, cancellationToken);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new McpException(ex.Message);
        }
    }
}
