using Erda.Core.Configuration;
using Xunit;

namespace Erda.Tests;

/// <summary><see cref="MailOptionsValidator"/>: nothing is required while the mailbox is off; when on, every
/// setting is, and both addresses must be single plain ASCII addresses that differ.</summary>
public class MailOptionsValidatorTests
{
    private static MailOptions Complete() => new()
    {
        Enabled = true,
        Address = "erda@example.org",
        OwnerAddress = "sam@example.com",
        InboundSecret = "secret",
        CloudflareAccountId = "acct",
        SendApiToken = "token",
        DailySendCap = 20,
    };

    [Fact]
    public void Disabled_needs_nothing()
    {
        Assert.True(new MailOptionsValidator().Validate(null, new MailOptions { Enabled = false }).Succeeded);
    }

    [Fact]
    public void Enabled_lists_every_missing_key()
    {
        var result = new MailOptionsValidator().Validate(null, new MailOptions { Enabled = true });

        Assert.True(result.Failed);
        foreach (var key in new[] { "Address", "OwnerAddress", "InboundSecret", "CloudflareAccountId", "SendApiToken", "DailySendCap" })
            Assert.Contains($"Mail__{key}", result.FailureMessage);
    }

    [Fact]
    public void Enabled_and_complete_passes()
    {
        Assert.True(new MailOptionsValidator().Validate(null, Complete()).Succeeded);
    }

    [Theory]
    [InlineData("Sam <sam@example.com>")]
    [InlineData("sam@example.com, other@example.com")]
    [InlineData("sam@example.com other@example.com")]
    [InlineData("sam")]
    [InlineData("sam@localhost")]
    [InlineData("@example.com")]
    [InlineData("sam@")]
    [InlineData("sam@@example.com")]
    [InlineData("sam@ex\u0430mple.com")]
    [InlineData("sam@example.com\r\nBcc: x@example.net")]
    [InlineData(" sam@example.com")]
    public void Owner_address_must_be_one_plain_ascii_address(string owner)
    {
        var o = Complete();
        o.OwnerAddress = owner;

        var result = new MailOptionsValidator().Validate(null, o);

        Assert.True(result.Failed);
        Assert.Contains("Mail__OwnerAddress", result.FailureMessage);
    }

    [Fact]
    public void Daily_send_cap_must_be_positive()
    {
        var o = Complete();
        o.DailySendCap = 0;
        Assert.Contains("Mail__DailySendCap", new MailOptionsValidator().Validate(null, o).FailureMessage);
    }

    [Fact]
    public void Erda_cannot_be_its_own_owner()
    {
        var o = Complete();
        o.OwnerAddress = "ERDA@example.org";

        var result = new MailOptionsValidator().Validate(null, o);

        Assert.True(result.Failed);
        Assert.Contains("must differ", result.FailureMessage);
    }
}
