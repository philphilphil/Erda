using Erda.Core.Data;
using Erda.Core.Mail;
using Xunit;

namespace Erda.Tests;

/// <summary><see cref="MailReader"/>: newest-first keyset paging over mail in both directions and over drafts.</summary>
public class MailReaderTests
{
    [Fact]
    public async Task Pages_through_mail_newest_first_with_a_direction_filter()
    {
        var db = TestDb.NewFactory();
        await using (var ctx = await db.CreateDbContextAsync())
        {
            for (var i = 0; i < 5; i++)
            {
                ctx.Mail.Add(new MailRow { Direction = MailDirection.Inbound, Status = MailStatus.Pending, CreatedAtUtc = DateTime.UtcNow, Sha256 = $"h{i}", Subject = $"in {i}",
                    AttachmentCount = i == 0 ? 1 : 0,
                    AttachmentsJson = i == 0 ? """[{"index":0,"fileName":"a","contentType":"x/y","bytes":1}]""" : null });
                ctx.Mail.Add(new MailRow { Direction = MailDirection.Outbound, Status = MailStatus.Sent, CreatedAtUtc = DateTime.UtcNow, Subject = $"out {i}" });
            }
            await ctx.SaveChangesAsync();
        }
        var reader = new MailReader(db);

        var first = await reader.ListMailAsync(new MailListQuery(Limit: 4));
        Assert.Equal(4, first.Items.Count);
        Assert.True(first.Items.Zip(first.Items.Skip(1)).All(p => p.First.Id > p.Second.Id));
        Assert.NotNull(first.NextBeforeId);

        var inbound = new List<MailSummaryView>();
        long? before = null;
        do
        {
            var page = await reader.ListMailAsync(new MailListQuery(MailDirection.Inbound, before, Limit: 2));
            inbound.AddRange(page.Items);
            before = page.NextBeforeId;
        } while (before is not null);
        Assert.Equal(5, inbound.Count);
        Assert.All(inbound, m => Assert.Equal("inbound", m.Direction));
        Assert.Equal(1, inbound.Single(m => m.Subject == "in 0").AttachmentCount);

        var outbound = await reader.ListMailAsync(new MailListQuery(MailDirection.Outbound, Limit: 500));
        Assert.Equal(5, outbound.Items.Count);
        Assert.Null(outbound.NextBeforeId);
        Assert.All(outbound.Items, m => Assert.Equal("sent", m.Status));
    }

    [Fact]
    public async Task Lists_drafts_by_status()
    {
        var db = TestDb.NewFactory();
        await using (var ctx = await db.CreateDbContextAsync())
        {
            ctx.MailDrafts.Add(new MailDraftRow { Code = "1111", Status = MailDraftStatus.Pending, Recipients = "a@example.net, b@example.net", Subject = "s", Body = "b", CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow });
            ctx.MailDrafts.Add(new MailDraftRow { Code = "2222", Status = MailDraftStatus.Sent, Recipients = "a@example.net", Subject = "s", Body = "b", CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }
        var reader = new MailReader(db);

        var pending = Assert.Single((await reader.ListDraftsAsync(new MailDraftListQuery(MailDraftStatus.Pending))).Items);
        Assert.Equal("pending", pending.Status);
        Assert.Equal(["a@example.net", "b@example.net"], pending.Recipients);
        Assert.Equal(2, (await reader.ListDraftsAsync(new MailDraftListQuery())).Items.Count);
        Assert.Null(await reader.GetDraftAsync(999));
    }
}
