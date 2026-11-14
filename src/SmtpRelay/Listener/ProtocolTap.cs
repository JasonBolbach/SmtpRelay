using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using SmtpRelay.Config;
using SmtpRelay.Logging;
using SmtpServer;
using SmtpServer.IO;
using SmtpServer.Net;

namespace SmtpRelay.Listener;

/// <summary>
/// Turns the raw bytes of one client connection into "C: ..." / "S: ..." log lines.
/// AUTH payloads are masked (unless LogCredentials) and message data is summarised
/// (unless LogMessageBodies). Pure logic: output goes to a sink, so it is unit tested directly.
/// </summary>
public sealed class SessionTap(Action<string> sink, bool logCredentials, bool logBodies)
{
    public const int MaxLineLength = 1000;

    private readonly object _lock = new();
    private readonly AuthMasker _masker = new(logCredentials);
    private readonly StringBuilder _client = new();
    private readonly StringBuilder _server = new();
    private bool _inData;
    private long _dataBytes;
    private int _dataLines;

    public void FromClient(ReadOnlySpan<byte> bytes) => Feed(_client, bytes, fromClient: true);

    public void FromServer(ReadOnlySpan<byte> bytes) => Feed(_server, bytes, fromClient: false);

    public void Event(string text) { lock (_lock) sink(text); }

    private void Feed(StringBuilder partial, ReadOnlySpan<byte> bytes, bool fromClient)
    {
        lock (_lock)
        {
            partial.Append(Encoding.UTF8.GetString(bytes));
            while (true)
            {
                var text = partial.ToString();
                var nl = text.IndexOf('\n');
                if (nl < 0) break;
                partial.Remove(0, nl + 1);
                Line(text[..nl].TrimEnd('\r'), fromClient);
            }
            // Guard against a peer that never sends a newline.
            if (partial.Length > 64 * 1024) partial.Clear();
        }
    }

    private void Line(string line, bool fromClient)
    {
        if (fromClient && _inData)
        {
            if (line == ".")
            {
                _inData = false;
                if (!logBodies) sink($"C: [message data: {_dataLines} line(s), {_dataBytes:N0} bytes not logged]");
                sink("C: .");
            }
            else
            {
                _dataLines++;
                _dataBytes += line.Length + 2;
                if (logBodies) sink("C: " + Clean(line));
            }
            return;
        }

        var shown = _masker.Process(line, fromClient);
        sink((fromClient ? "C: " : "S: ") + Clean(shown));

        if (!fromClient && line.StartsWith("354", StringComparison.Ordinal))
        {
            _inData = true;
            _dataBytes = 0;
            _dataLines = 0;
        }
    }

    private static string Clean(string s)
    {
        var chars = s.Select(c => char.IsControl(c) && c != '\t' ? '?' : c).ToArray();
        var t = new string(chars);
        return t.Length > MaxLineLength ? t[..MaxLineLength] + $"... ({t.Length - MaxLineLength} more characters)" : t;
    }
}

/// <summary>PipeReader that reports exactly the bytes the SMTP server consumes.</summary>
internal sealed class TapPipeReader(PipeReader inner, SessionTap tap) : PipeReader
{
    private ReadOnlySequence<byte> _last;

    public override bool TryRead(out ReadResult result)
    {
        var ok = inner.TryRead(out result);
        if (ok) _last = result.Buffer;
        return ok;
    }

    public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        var result = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
        _last = result.Buffer;
        return result;
    }

    public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        // Only consumed bytes are reported, so data the server re-reads is never logged twice.
        var seq = _last.Slice(_last.Start, consumed);
        if (!seq.IsEmpty)
        {
            if (seq.IsSingleSegment) tap.FromClient(seq.FirstSpan);
            else tap.FromClient(seq.ToArray());
        }
        _last = default;
        inner.AdvanceTo(consumed, examined);
    }

    public override void CancelPendingRead() => inner.CancelPendingRead();
    public override void Complete(Exception? exception = null) => inner.Complete(exception);
}

/// <summary>PipeWriter that reports the bytes the server writes to the client.</summary>
internal sealed class TapPipeWriter(PipeWriter inner, SessionTap tap) : PipeWriter
{
    private Memory<byte> _last;

    public override Memory<byte> GetMemory(int sizeHint = 0) => _last = inner.GetMemory(sizeHint);
    public override Span<byte> GetSpan(int sizeHint = 0) => (_last = inner.GetMemory(sizeHint)).Span;

    public override void Advance(int bytes)
    {
        if (bytes > 0) tap.FromServer(_last.Span[..bytes]);
        inner.Advance(bytes);
    }

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) =>
        inner.FlushAsync(cancellationToken);

    public override void CancelPendingFlush() => inner.CancelPendingFlush();
    public override void Complete(Exception? exception = null) => inner.Complete(exception);
}

/// <summary>Wraps a connection's pipe. After STARTTLS the inner pipe swaps its streams, so wrappers are rebuilt.</summary>
internal sealed class TapPipe(ISecurableDuplexPipe inner, SessionTap tap) : ISecurableDuplexPipe
{
    private PipeReader? _innerReader;
    private PipeWriter? _innerWriter;
    private TapPipeReader? _reader;
    private TapPipeWriter? _writer;

    public PipeReader Input
    {
        get
        {
            var current = inner.Input;
            if (!ReferenceEquals(current, _innerReader))
            {
                _innerReader = current;
                _reader = new TapPipeReader(current, tap);
            }
            return _reader!;
        }
    }

    public PipeWriter Output
    {
        get
        {
            var current = inner.Output;
            if (!ReferenceEquals(current, _innerWriter))
            {
                _innerWriter = current;
                _writer = new TapPipeWriter(current, tap);
            }
            return _writer!;
        }
    }

    public bool IsSecure => inner.IsSecure;
    public System.Security.Authentication.SslProtocols SslProtocol => inner.SslProtocol;

    public async Task UpgradeAsync(System.Security.Cryptography.X509Certificates.X509Certificate certificate,
        System.Security.Authentication.SslProtocols protocols, CancellationToken cancellationToken = default)
    {
        await inner.UpgradeAsync(certificate, protocols, cancellationToken).ConfigureAwait(false);
        tap.Event($"-- TLS negotiated ({inner.SslProtocol}); the conversation below is the decrypted stream --");
    }

    public void Dispose() => inner.Dispose();
}

/// <summary>Installs the tap on every new connection while Logging.LogProtocol is on (checked per connection).</summary>
public sealed class TappingEndpointListenerFactory(IEndpointListenerFactory inner, ConfigHolder config, ILogger logger)
    : IEndpointListenerFactory
{
    public IEndpointListener CreateListener(IEndpointDefinition endpointDefinition) =>
        new Listener(inner.CreateListener(endpointDefinition), config, logger);

    private sealed class Listener(IEndpointListener innerListener, ConfigHolder config, ILogger logger) : IEndpointListener
    {
        public async Task<ISecurableDuplexPipe> GetPipeAsync(ISessionContext context, CancellationToken cancellationToken)
        {
            var pipe = await innerListener.GetPipeAsync(context, cancellationToken).ConfigureAwait(false);
            var log = config.Current.Logging;
            if (!log.LogProtocol) return pipe;

            var tap = new SessionTap(line => logger.Log(context, LogLevel.Debug, line), log.LogCredentials, log.LogMessageBodies);
            if (pipe.IsSecure) tap.Event($"-- TLS on connect ({pipe.SslProtocol}) --");
            return new TapPipe(pipe, tap);
        }

        public void Dispose() => (innerListener as IDisposable)?.Dispose();
    }
}
