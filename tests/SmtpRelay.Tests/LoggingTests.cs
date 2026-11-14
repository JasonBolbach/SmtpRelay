using SmtpRelay.Logging;

namespace SmtpRelay.Tests;

public class LoggingTests
{
    [Fact]
    public void Masks_inline_auth_plain_payload()
    {
        var m = new AuthMasker(false);
        Assert.Equal("AUTH PLAIN ***", m.Process("AUTH PLAIN AHVzZXIAcGFzcw==", true));
        Assert.Equal("MAIL FROM:<a@b.c>", m.Process("MAIL FROM:<a@b.c>", true));
    }

    [Fact]
    public void Masks_login_exchange_but_not_server_challenges()
    {
        var m = new AuthMasker(false);
        Assert.Equal("AUTH LOGIN", m.Process("AUTH LOGIN", true));
        Assert.Equal("334 VXNlcm5hbWU6", m.Process("334 VXNlcm5hbWU6", false));
        Assert.Equal("***", m.Process("dXNlcg==", true));
        Assert.Equal("334 UGFzc3dvcmQ6", m.Process("334 UGFzc3dvcmQ6", false));
        Assert.Equal("***", m.Process("cGFzcw==", true));
        Assert.Equal("235 2.7.0 Accepted", m.Process("235 2.7.0 Accepted", false));
        // Back to normal afterwards.
        Assert.Equal("QUIT", m.Process("QUIT", true));
    }

    [Fact]
    public void Masks_bare_plain_exchange()
    {
        var m = new AuthMasker(false);
        Assert.Equal("AUTH PLAIN", m.Process("AUTH PLAIN", true));
        Assert.Equal("334 ", m.Process("334 ", false));
        Assert.Equal("***", m.Process("AHVzZXIAcGFzcw==", true));
    }

    [Fact]
    public void Shows_everything_when_LogCredentials_is_true()
    {
        var m = new AuthMasker(true);
        Assert.Equal("AUTH PLAIN AHVzZXIAcGFzcw==", m.Process("AUTH PLAIN AHVzZXIAcGFzcw==", true));
        Assert.Equal("dXNlcg==", m.Process("dXNlcg==", true));
    }

    [Fact]
    public void Log_line_has_timestamp_with_offset_level_session_client_listener()
    {
        var t = new DateTimeOffset(2026, 11, 13, 9, 30, 0, TimeSpan.FromHours(-5));
        var line = FileLogWriter.Format(t, "INFO", "a1b2", "10.0.0.5:5555", "25", "hello");
        Assert.Equal("2026-11-13 09:30:00.000 -05:00 INFO  [a1b2] 10.0.0.5:5555 25 hello", line);
    }

    [Fact]
    public void Writer_creates_daily_file_and_deletes_old_ones()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"relaylog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var old = Path.Combine(dir, FileLogWriter.FileNameFor(DateOnly.FromDateTime(DateTime.Now.AddDays(-40))));
            var recent = Path.Combine(dir, FileLogWriter.FileNameFor(DateOnly.FromDateTime(DateTime.Now.AddDays(-5))));
            File.WriteAllText(old, "x");
            File.WriteAllText(recent, "x");

            using (var w = new FileLogWriter(dir, 30))
                w.WriteLine(DateTimeOffset.Now, "line one");

            Assert.False(File.Exists(old));
            Assert.True(File.Exists(recent));
            var today = Path.Combine(dir, FileLogWriter.FileNameFor(DateOnly.FromDateTime(DateTime.Now)));
            Assert.Contains("line one", File.ReadAllText(today));
        }
        finally { Directory.Delete(dir, true); }
    }
}
