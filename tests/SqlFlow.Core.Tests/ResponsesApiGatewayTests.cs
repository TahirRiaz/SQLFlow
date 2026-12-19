using System.Net;
using System.Text;
using Azure.Core;
using Microsoft.Extensions.Logging;
using SqlFlow.Assistant;
using SqlFlow.Azure;
using Xunit;

namespace SqlFlow.Tests;

/// <summary>
/// How the Responses-API gateway rides out a provider's failures that pass. Before the first byte, a throttle or a server
/// error (429, 500, 502, 503, 504) and a request that got no answer are sent again, a bounded number of times, after the
/// server's Retry-After or an exponential backoff; any other status fails at once. A stream that breaks before
/// response.completed (cut, closed early, or the provider's own server_error) is run again only while nothing has reached
/// the consumer: once a tool call or answer text has, a second run could repeat an action, so the run fails and says why.
/// Driven over the OpenAI provider, so no Azure credential is involved, with a clock that records each wait.
/// </summary>
public sealed class ResponsesApiGatewayTests
{
    private const string Created = """{"type":"response.created","response":{"id":"resp_1"}}""";
    private const string ToolStarted = """{"type":"response.output_item.added","item":{"type":"mcp_call","name":"list_runs"}}""";
    private const string TextDelta = """{"type":"response.output_text.delta","delta":"Two runs"}""";
    private const string Completed =
        """{"type":"response.completed","response":{"id":"resp_2","output":[{"type":"message","content":[{"type":"output_text","text":"Two runs failed."}]}]}}""";

    private const string ServerErrorMessage = "The server had an error processing your request. Sorry about that! You can retry your request.";

    private const string StreamedServerError =
        """{"type":"error","error":{"type":"server_error","code":"server_error","message":"The server had an error processing your request. Sorry about that! You can retry your request."},"sequence_number":15}""";

    private const string StreamedInvalidRequest =
        """{"type":"error","error":{"type":"invalid_request_error","code":"invalid_value","message":"The tool list is not valid."},"sequence_number":3}""";

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task ATransientStatus_IsRetried_AndTheAnswerArrives(HttpStatusCode status)
    {
        var provider = new ResponsesStub(_ => ResponsesStub.Status(status), _ => ResponsesStub.Events(Created, Completed));
        var clock = new RecordingClock();
        var log = new ListLogger();
        using var gateway = Gateway(provider, clock, log);

        var answer = await gateway.AskAsync(Request(), default);

        Assert.Equal("Two runs failed.", answer.Text);
        Assert.Equal(2, provider.Requests);
        Assert.Equal([TimeSpan.FromSeconds(2)], clock.Waits);
        var retry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, retry.Level);
        Assert.Contains(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), retry.Message, StringComparison.Ordinal);
        Assert.Contains("retry 1/4 in 2s", retry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A500ThatNeverClears_SurfacesAfterFourRetries_WithAnExponentialBackoff()
    {
        var provider = new ResponsesStub(_ => ResponsesStub.Status(HttpStatusCode.InternalServerError));
        var clock = new RecordingClock();
        var log = new ListLogger();
        using var gateway = Gateway(provider, clock, log);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.AskAsync(Request(), default));

        Assert.Contains("500", failure.Message, StringComparison.Ordinal);
        Assert.Contains("on each of 5 attempts", failure.Message, StringComparison.Ordinal);
        Assert.Equal(5, provider.Requests);
        Assert.Equal([2d, 4d, 8d, 16d], clock.Waits.Select(w => w.TotalSeconds));
        Assert.Equal(4, log.Entries.Count);
        // The retries name the status and the attempt, never the bearer, the API key or the request body.
        Assert.All(log.Entries, e =>
        {
            Assert.Equal(LogLevel.Warning, e.Level);
            Assert.DoesNotContain("sk-test-key", e.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("delegated", e.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("what failed last night", e.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task AStatusARetryCannotClear_FailsAtOnce_WithoutWaiting(HttpStatusCode status)
    {
        var provider = new ResponsesStub(_ => ResponsesStub.Status(status));
        var clock = new RecordingClock();
        using var gateway = Gateway(provider, clock, new ListLogger());

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.AskAsync(Request(), default));

        Assert.Contains(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture), failure.Message, StringComparison.Ordinal);
        Assert.Equal(1, provider.Requests);
        Assert.Empty(clock.Waits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStreamCutOrClosedAfterResponseCreated_IsRunAgain(bool cut)
    {
        var provider = new ResponsesStub(
            _ => cut ? ResponsesStub.Cut(Created) : ResponsesStub.Events(Created),
            _ => ResponsesStub.Events(Created, Completed));
        var clock = new RecordingClock();
        var log = new ListLogger();
        using var gateway = Gateway(provider, clock, log);

        var answer = await gateway.AskAsync(Request(), default);

        Assert.Equal("Two runs failed.", answer.Text);
        Assert.Equal(2, provider.Requests);
        Assert.Equal([TimeSpan.FromSeconds(2)], clock.Waits);
        var rerun = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, rerun.Level);
        Assert.Contains(cut ? "ResponseEnded" : "without a response.completed", rerun.Message, StringComparison.Ordinal);
        Assert.Contains("run again 1/4 in 2s", rerun.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStreamCutAfterAToolCallStarted_IsNotRunAgain_AndSaysWhy()
    {
        var provider = new ResponsesStub(_ => ResponsesStub.Cut(Created, ToolStarted), _ => ResponsesStub.Events(Created, Completed));
        var clock = new RecordingClock();
        using var gateway = Gateway(provider, clock, new ListLogger());

        var seen = new List<AssistantEvent>();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var evt in gateway.StreamAsync(Request(), default))
            {
                seen.Add(evt);
            }
        });

        var started = Assert.IsType<AssistantEvent.ToolCall>(Assert.Single(seen));
        Assert.Equal("list_runs", started.Name);
        Assert.Contains("ResponseEnded", failure.Message, StringComparison.Ordinal);
        Assert.Contains("not retried", failure.Message, StringComparison.Ordinal);
        Assert.Contains("could repeat what the first one did", failure.Message, StringComparison.Ordinal);
        Assert.Equal(1, provider.Requests);
        Assert.Empty(clock.Waits);
    }

    [Fact]
    public async Task AStreamedServerErrorBeforeAnyOutput_IsRunAgain()
    {
        var provider = new ResponsesStub(_ => ResponsesStub.Events(Created, StreamedServerError), _ => ResponsesStub.Events(Created, Completed));
        var clock = new RecordingClock();
        var log = new ListLogger();
        using var gateway = Gateway(provider, clock, log);

        var answer = await gateway.AskAsync(Request(), default);

        Assert.Equal("Two runs failed.", answer.Text);
        Assert.Equal(2, provider.Requests);
        Assert.Equal([TimeSpan.FromSeconds(2)], clock.Waits);
        Assert.Contains(ServerErrorMessage, Assert.Single(log.Entries).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStreamedServerErrorAfterAnswerText_IsNotRunAgain()
    {
        var provider = new ResponsesStub(_ => ResponsesStub.Events(Created, TextDelta, StreamedServerError), _ => ResponsesStub.Events(Created, Completed));
        var clock = new RecordingClock();
        using var gateway = Gateway(provider, clock, new ListLogger());

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.AskAsync(Request(), default));

        Assert.Contains("server_error: " + ServerErrorMessage, failure.Message, StringComparison.Ordinal);
        Assert.Contains("not retried", failure.Message, StringComparison.Ordinal);
        Assert.Equal(1, provider.Requests);
        Assert.Empty(clock.Waits);
    }

    [Fact]
    public async Task AStreamedInvalidRequestError_IsFinal_AndShowsOnlyItsMessage()
    {
        var provider = new ResponsesStub(_ => ResponsesStub.Events(Created, StreamedInvalidRequest), _ => ResponsesStub.Events(Created, Completed));
        var clock = new RecordingClock();
        using var gateway = Gateway(provider, clock, new ListLogger());

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.AskAsync(Request(), default));

        Assert.Equal("OpenAI stream reported an error: The tool list is not valid.", failure.Message);
        Assert.Equal(1, provider.Requests);
        Assert.Empty(clock.Waits);
    }

    [Fact]
    public async Task ASendThatGetsNoAnswer_IsRetried()
    {
        var provider = new ResponsesStub(
            _ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "The response ended prematurely."),
            _ => ResponsesStub.Events(Created, Completed));
        var clock = new RecordingClock();
        var log = new ListLogger();
        using var gateway = Gateway(provider, clock, log);

        var answer = await gateway.AskAsync(Request(), default);

        Assert.Equal("Two runs failed.", answer.Text);
        Assert.Equal(2, provider.Requests);
        Assert.Equal([TimeSpan.FromSeconds(2)], clock.Waits);
        Assert.Contains("ResponseEnded", Assert.Single(log.Entries).Message, StringComparison.Ordinal);
    }

    private static ResponsesApiGateway Gateway(ResponsesStub provider, TimeProvider clock, ListLogger log)
    {
        var settings = AssistantModesTests.Settings(AssistantSurface.Gui);
        settings.Provider = AssistantProvider.OpenAI;
        settings.OpenAI = new OpenAIOptions { ApiKey = "sk-test-key", Model = "gpt-test", BaseUrl = "https://openai.example" };
        return new ResponsesApiGateway(
            settings, new NoAzureCredential(), AssistantModesTests.Instructions(settings, "SERVER RULES."), log, clock, provider);
    }

    private static AssistantRequest Request() => AssistantModesTests.Request("what failed last night?", []);

    /// <summary>A credential factory the OpenAI provider never asks.</summary>
    private sealed class NoAzureCredential : IAzureCredentialFactory
    {
        public TokenCredential Create() => throw new InvalidOperationException("The OpenAI provider asked for an Azure credential.");
    }
}

/// <summary>A Responses API in memory: answers each request with the next of the answers it was given, the last one
/// again once they run out, and counts the requests.</summary>
internal sealed class ResponsesStub(params Func<HttpRequestMessage, HttpResponseMessage>[] answers) : HttpMessageHandler
{
    private int _requests;

    public int Requests => _requests;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var index = Interlocked.Increment(ref _requests) - 1;
        return Task.FromResult(answers[Math.Min(index, answers.Length - 1)](request));
    }

    public static HttpResponseMessage Status(HttpStatusCode status) => new(status)
    {
        Content = new StringContent("""{"error":{"type":"server_error","message":"The service hit an error."}}""", Encoding.UTF8, "application/json"),
    };

    /// <summary>A stream of <paramref name="events"/> that closes cleanly after them.</summary>
    public static HttpResponseMessage Events(params string[] events) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(Frames(events), Encoding.UTF8, "text/event-stream"),
    };

    /// <summary>A stream of <paramref name="events"/> whose connection drops after them, as a cut HTTP response does.</summary>
    public static HttpResponseMessage Cut(params string[] events)
    {
        var content = new StreamContent(new CutStream(Encoding.UTF8.GetBytes(Frames(events))));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static string Frames(IEnumerable<string> events) => string.Concat(events.Select(e => $"data: {e}\n\n"));

    /// <summary>Reads <paramref name="prefix"/>, then fails as a response that ended prematurely does.</summary>
    private sealed class CutStream(byte[] prefix) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position >= prefix.Length)
            {
                throw new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
            }
            var count = Math.Min(buffer.Length, prefix.Length - _position);
            prefix.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return ValueTask.FromResult(Read(buffer.Span));
            }
            catch (HttpIOException ex)
            {
                return ValueTask.FromException<int>(ex);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>A clock whose timers fire at once, keeping each wait asked of it, so a retry's backoff is seen, not slept.</summary>
internal sealed class RecordingClock : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<TimeSpan> _waits = [];

    public IReadOnlyList<TimeSpan> Waits
    {
        get
        {
            lock (_gate)
            {
                return [.. _waits];
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            _waits.Add(dueTime);
        }
        // Fired off the caller's thread, as a real timer is, so the waiter is set up before it completes.
        _ = Task.Run(() => callback(state));
        return new FiredTimer();
    }

    private sealed class FiredTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => false;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>A logger that keeps each entry's level and formatted message.</summary>
internal sealed class ListLogger : ILogger<ResponsesApiGateway>
{
    private readonly Lock _gate = new();
    private readonly List<(LogLevel Level, string Message)> _entries = [];

    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_gate)
        {
            _entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
