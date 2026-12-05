using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Options;
using SqlFlow.ControlPlane.Configuration;
using SqlFlow.ControlPlane.Notifications;
using SqlFlow.Core.Secrets;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// The SMTP transport end to end, against a relay on the loopback interface that speaks just enough SMTP to take one
/// message: the conversation MailKit holds with it (greeting, EHLO, MAIL, RCPT, DATA, QUIT) and the message it hands
/// over. No network beyond the loopback, no credentials.
/// </summary>
public class SmtpEmailSenderTests
{
    [Fact]
    public async Task A_notification_reaches_the_relay_with_its_envelope_subject_and_both_bodies()
    {
        using var relay = new LoopbackRelay();
        var sender = new SmtpEmailSender(new NoSecrets(), Options.Create(Configured(relay.Port)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var received = relay.ReceiveOneAsync(timeout.Token);
        await sender.SendAsync("ops@example.com", "Flow failed", "The flow failed.", "<p>The flow failed.</p>", timeout.Token);
        var conversation = await received;

        Assert.Contains(conversation.Commands, command => command.StartsWith("EHLO ", StringComparison.Ordinal));
        Assert.Contains(conversation.Commands, command => command.StartsWith("MAIL FROM:<notify@example.com>", StringComparison.Ordinal));
        Assert.Contains(conversation.Commands, command => command.StartsWith("RCPT TO:<ops@example.com>", StringComparison.Ordinal));
        Assert.Equal("QUIT", conversation.Commands[^1]);
        Assert.Contains("Subject: Flow failed", conversation.Data, StringComparison.Ordinal);
        Assert.Contains("To: ops@example.com", conversation.Data, StringComparison.Ordinal);
        Assert.Contains("multipart/alternative", conversation.Data, StringComparison.Ordinal);
        Assert.Contains("text/plain", conversation.Data, StringComparison.Ordinal);
        Assert.Contains("text/html", conversation.Data, StringComparison.Ordinal);
        Assert.Contains("The flow failed.", conversation.Data, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_permanent_rejection_is_not_retried_and_names_the_relay()
    {
        using var relay = new LoopbackRelay(rejectRecipientWith: "550 5.1.1 No such mailbox");
        var sender = new SmtpEmailSender(new NoSecrets(), Options.Create(Configured(relay.Port)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var received = relay.ReceiveOneAsync(timeout.Token);
        var failure = await Assert.ThrowsAsync<NotificationSendException>(
            () => sender.SendAsync("nobody@example.com", "Flow failed", "The flow failed.", null, timeout.Token));
        relay.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => received);

        Assert.False(failure.Retryable);
        Assert.Contains($"127.0.0.1:{relay.Port}", failure.Message, StringComparison.Ordinal);
        Assert.Contains("550", failure.Message, StringComparison.Ordinal);
    }

    private static ControlPlaneOptions Configured(int port) => new()
    {
        Notifications = new NotificationOptions
        {
            Email = new EmailNotificationOptions
            {
                FromAddress = "notify@example.com",
                FromDisplayName = "SQLFlow",
                Smtp = new SmtpEmailOptions { Host = "127.0.0.1", Port = port, SslMode = "none", TimeoutSeconds = 30 },
            },
        },
    };

    /// <summary>The relay takes no credentials, so nothing may ask for one.</summary>
    private sealed class NoSecrets : ISecretResolver
    {
        public string Resolve(string value) => throw new InvalidOperationException("The relay takes no credentials.");

        public Task<string> ResolveAsync(string value, CancellationToken ct = default) =>
            throw new InvalidOperationException("The relay takes no credentials.");
    }

    private sealed record RelayConversation(IReadOnlyList<string> Commands, string Data);

    /// <summary>
    /// One SMTP conversation on a port of the loopback interface: every command is accepted (or a recipient refused
    /// with the reply given), DATA is read up to its terminating dot, and QUIT ends it.
    /// </summary>
    private sealed class LoopbackRelay : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string? _rejectRecipientWith;

        public LoopbackRelay(string? rejectRecipientWith = null)
        {
            _rejectRecipientWith = rejectRecipientWith;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        public int Port { get; }

        public async Task<RelayConversation> ReceiveOneAsync(CancellationToken ct)
        {
            using var client = await _listener.AcceptTcpClientAsync(ct);
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
            var commands = new List<string>();
            var data = new StringBuilder();
            await writer.WriteLineAsync("220 relay.example.com ESMTP");
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                commands.Add(line);
                var verb = line.Split(' ', 2)[0].ToUpperInvariant();
                if (verb is "EHLO" or "HELO")
                {
                    await writer.WriteLineAsync("250 relay.example.com");
                }
                else if (verb == "RCPT" && _rejectRecipientWith is not null)
                {
                    await writer.WriteLineAsync(_rejectRecipientWith);
                }
                else if (verb == "DATA")
                {
                    await writer.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>");
                    while (await reader.ReadLineAsync(ct) is { } body && body != ".")
                    {
                        data.Append(body).Append('\n');
                    }

                    await writer.WriteLineAsync("250 2.0.0 Queued");
                }
                else if (verb == "QUIT")
                {
                    await writer.WriteLineAsync("221 2.0.0 Bye");
                    return new RelayConversation(commands, data.ToString());
                }
                else
                {
                    await writer.WriteLineAsync("250 2.0.0 OK");
                }
            }

            throw new InvalidOperationException("The client closed the connection before QUIT, after: " + string.Join(" | ", commands));
        }

        public void Dispose() => _listener.Stop();
    }
}
