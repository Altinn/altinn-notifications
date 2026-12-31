using System.Net;
using System.Net.Sockets;

using Altinn.Notifications.Tools.AcsMock;
using Altinn.Notifications.Tools.AcsMock.Configuration;
using Altinn.Notifications.Tools.LinkMobilityProxy;
using Altinn.Notifications.Tools.LinkMobilityProxy.Configuration;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Xunit;

namespace Altinn.Notifications.Tools.Tests.Shared;

/// <summary>
/// <c>tools/src/Shared/MirrorSender.cs</c>, through each mirror that is built on it, with a client that decides when and how the
/// control panel answers. A mirror is best effort: whatever the control panel does, the mirror must not fail the mock's host.
/// </summary>
public class MirrorSenderTests
{
    private const string MirrorUrl = "http://localhost:5096/mirror/";

    public static TheoryData<string> Mirrors => ["Email", "SMS"];

    /// <summary>
    /// The race from CI: the control panel is not running, and the host stops while a copy is being posted. The connection is refused
    /// after the stopping token is cancelled, so the post ends with an <see cref="HttpRequestException"/>, not a cancellation.
    /// </summary>
    [Theory]
    [MemberData(nameof(Mirrors))]
    public async Task HostStopsWhilePostIsRefused_MirrorEndsQuietly(string mirror)
    {
        var client = new StoppingClient(() => new HttpRequestException(
            HttpRequestError.ConnectionError, "Connection refused (localhost:5096)", new SocketException((int)SocketError.ConnectionRefused)));

        var task = await StopWhilePostingAsync(mirror, client);

        Assert.True(task.IsCompletedSuccessfully, $"The mirror ended {task.Status}: {task.Exception?.InnerException?.Message}");
    }

    [Theory]
    [MemberData(nameof(Mirrors))]
    public async Task HostStopsWhilePostIsCancelled_MirrorEndsQuietly(string mirror)
    {
        var client = new StoppingClient(() => new TaskCanceledException("The operation was canceled."));

        var task = await StopWhilePostingAsync(mirror, client);

        Assert.True(task.IsCompletedSuccessfully, $"The mirror ended {task.Status}: {task.Exception?.InnerException?.Message}");
    }

    [Theory]
    [MemberData(nameof(Mirrors))]
    public async Task HostStopsWhileIdle_MirrorEndsQuietly(string mirror)
    {
        var (sender, _) = Create(mirror, new StoppingClient(() => new InvalidOperationException("Nothing is queued.")));
        using (sender)
        {
            await sender.StartAsync(TestContext.Current.CancellationToken);
            await sender.StopAsync(TestContext.Current.CancellationToken);

            Assert.True(sender.ExecuteTask!.IsCompletedSuccessfully, $"The mirror ended {sender.ExecuteTask.Status}.");
        }
    }

    [Theory]
    [MemberData(nameof(Mirrors))]
    public async Task PostIsRefused_NextCopyIsStillPosted(string mirror)
    {
        var client = new RefusedOnceClient();
        var (sender, queue) = Create(mirror, client);
        using (sender)
        {
            await sender.StartAsync(TestContext.Current.CancellationToken);
            queue();
            queue();

            await client.Posted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await sender.StopAsync(TestContext.Current.CancellationToken);

            Assert.Equal(2, client.Attempts);
            Assert.True(sender.ExecuteTask!.IsCompletedSuccessfully, $"The mirror ended {sender.ExecuteTask.Status}.");
        }
    }

    // Starts the mirror, queues a copy, and stops the host once the copy is being posted. Returns the mirror's background task.
    private static async Task<Task> StopWhilePostingAsync(string mirror, StoppingClient client)
    {
        var (sender, queue) = Create(mirror, client);
        using (sender)
        {
            await sender.StartAsync(TestContext.Current.CancellationToken);
            queue();
            await client.Posting.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            await sender.StopAsync(TestContext.Current.CancellationToken);

            return sender.ExecuteTask!;
        }
    }

    private static (BackgroundService Sender, Action Queue) Create(string mirror, HttpClient client) => mirror switch
    {
        "Email" => CreateEmail(client),
        "SMS" => CreateSms(client),
        _ => throw new ArgumentOutOfRangeException(nameof(mirror), mirror, null),
    };

    private static (BackgroundService Sender, Action Queue) CreateEmail(HttpClient client)
    {
        var sender = new EmailMirror(Options.Create(new AcsMockSettings { MirrorUrl = MirrorUrl }), NullLogger<EmailMirror>.Instance) { Client = client };
        return (sender, () => sender.Completed("operation-1", "Delivered"));
    }

    private static (BackgroundService Sender, Action Queue) CreateSms(HttpClient client)
    {
        var sender = new SmsMirror(Options.Create(new LinkMobilityProxySettings { MirrorUrl = MirrorUrl }), NullLogger<SmsMirror>.Instance) { Client = client };
        return (sender, () => sender.Delivered("reference-1", "DELIVRD"));
    }

    /// <summary>
    /// Holds a post until it is cancelled, then ends it with the given exception. Overrides <see cref="HttpClient.SendAsync(HttpRequestMessage, CancellationToken)"/>
    /// rather than using a handler: <see cref="HttpClient"/> turns a handler's exception into a cancellation when the token is already
    /// cancelled, and the race is a host that stops after the client has given up but before the mirror has seen the exception.
    /// </summary>
    private sealed class StoppingClient(Func<Exception> exception) : HttpClient
    {
        public TaskCompletionSource Posting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Posting.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken).ContinueWith(_ => { }, TaskScheduler.Default);
            throw exception();
        }
    }

    /// <summary>
    /// Refuses the first post, as a control panel that is not running, and answers the rest with 201.
    /// </summary>
    private sealed class RefusedOnceClient : HttpClient
    {
        private int _attempts;

        public int Attempts => _attempts;

        public TaskCompletionSource Posted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _attempts) == 1)
            {
                throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (localhost:5096)");
            }

            Posted.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        }
    }
}
