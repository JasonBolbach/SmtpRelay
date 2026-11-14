using System.Text;
using MimeKit;
using SmtpRelay.Config;
using SmtpRelay.Forwarding;

namespace SmtpRelay.Tests;

public class RewriterTests
{
    private static MimeMessage Parse(string raw) =>
        MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes(raw.Replace("\n", "\r\n"))));

    private static RewriteConfig Cfg() => new() { FromAddress = "relay@client.com" };

    private const string Printer =
        "From: \"HP Scanner\" <scanner@hp.local>\nTo: bob@example.org\nSubject: Scan\n\nbody\n";

    [Fact]
    public void Rewrites_from_keeps_display_name_and_moves_original_to_reply_to()
    {
        var m = Parse(Printer);
        var r = MessageRewriter.Rewrite(m, "scanner@hp.local", Cfg());

        var from = m.From.Mailboxes.Single();
        Assert.Equal("relay@client.com", from.Address);
        Assert.Equal("HP Scanner", from.Name);
        Assert.Equal("scanner@hp.local", m.ReplyTo.Mailboxes.Single().Address);
        Assert.Equal("relay@client.com", r.EnvelopeSender);
    }

    [Fact]
    public void Configured_display_name_wins_and_can_drop_original()
    {
        var c = Cfg(); c.FromDisplayName = "Office";
        var m = Parse(Printer);
        MessageRewriter.Rewrite(m, "x@y.z", c);
        Assert.Equal("Office", m.From.Mailboxes.Single().Name);

        c.FromDisplayName = ""; c.KeepOriginalDisplayName = false;
        m = Parse(Printer);
        MessageRewriter.Rewrite(m, "x@y.z", c);
        Assert.True(string.IsNullOrEmpty(m.From.Mailboxes.Single().Name));
    }

    [Fact]
    public void Existing_reply_to_is_preserved_by_default_and_replaced_when_configured()
    {
        const string raw = "From: a@b.c\nReply-To: boss@b.c\nTo: x@y.z\n\nhi\n";
        var m = Parse(raw);
        MessageRewriter.Rewrite(m, "a@b.c", Cfg());
        Assert.Equal("boss@b.c", m.ReplyTo.Mailboxes.Single().Address);

        var c = Cfg(); c.PreserveExistingReplyTo = false;
        m = Parse(raw);
        MessageRewriter.Rewrite(m, "a@b.c", c);
        Assert.Equal("a@b.c", m.ReplyTo.Mailboxes.Single().Address);
    }

    [Fact]
    public void Conflicting_sender_header_is_removed()
    {
        var m = Parse("From: a@b.c\nSender: other@b.c\nTo: x@y.z\n\nhi\n");
        MessageRewriter.Rewrite(m, "a@b.c", Cfg());
        Assert.Null(m.Sender);
    }

    [Fact]
    public void Adds_missing_date_and_message_id_using_from_domain()
    {
        var m = Parse(Printer);
        Assert.False(m.Headers.Contains(HeaderId.Date));
        Assert.True(string.IsNullOrEmpty(m.MessageId));

        var r = MessageRewriter.Rewrite(m, "scanner@hp.local", Cfg());

        Assert.True(m.Headers.Contains(HeaderId.Date));
        Assert.EndsWith("@client.com", m.MessageId);
        Assert.Contains("AddMissingDate", r.Applied);
        Assert.Contains("AddMissingMessageId", r.Applied);
    }

    [Fact]
    public void Existing_date_and_message_id_are_untouched()
    {
        var m = Parse("From: a@b.c\nTo: x@y.z\nDate: Mon, 01 Jan 2024 10:00:00 +0000\nMessage-ID: <keep@me>\n\nhi\n");
        var r = MessageRewriter.Rewrite(m, "a@b.c", Cfg());
        Assert.Equal("keep@me", m.MessageId);
        Assert.Equal(2024, m.Date.Year);
        Assert.DoesNotContain("AddMissingDate", r.Applied);
        Assert.DoesNotContain("AddMissingMessageId", r.Applied);
    }

    [Fact]
    public void Everything_off_changes_nothing()
    {
        var c = new RewriteConfig
        {
            FromAddress = "relay@client.com", RewriteEnvelopeSender = false, RewriteFromHeader = false,
            AddMissingDate = false, AddMissingMessageId = false,
        };
        var m = Parse(Printer);
        var r = MessageRewriter.Rewrite(m, "scanner@hp.local", c);
        Assert.Equal("scanner@hp.local", m.From.Mailboxes.Single().Address);
        Assert.Equal("scanner@hp.local", r.EnvelopeSender);
        Assert.Empty(r.Applied);
    }

    [Fact]
    public void Normalizes_line_endings()
    {
        var input = Encoding.ASCII.GetBytes("a\nb\r\nc\rd");
        Assert.Equal("a\r\nb\r\nc\r\nd", Encoding.ASCII.GetString(MessageRewriter.NormalizeLineEndings(input)));
    }
}
