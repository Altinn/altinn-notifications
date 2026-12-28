using System.Diagnostics;
using System.Net;

using Altinn.Notifications.Email.Core.Exceptions;
using Altinn.Notifications.Email.Integrations.Configuration;
using Altinn.Notifications.Email.Integrations.Wolverine.Policies;
using Altinn.Notifications.Shared.Commands;

using Azure;

using Wolverine;
using Wolverine.Runtime.Handlers;

using Xunit;

namespace Altinn.Notifications.Email.Tests.Email.Integrations.Wolverine;

public class SendEmailCommandHandlerPolicyTests
{
    [Fact]
    public void Apply_WhenNoMatchingChain_ThrowsUnreachableException()
    {
        var policy = new SendEmailCommandHandlerPolicy(new WolverineSettings());

        Assert.Throws<UnreachableException>(() => policy.Apply([], null!, null!));
    }

    [Fact]
    public void Apply_MatchesComposedPolicyExceptAttachmentFailures()
    {
        var settings = new WolverineSettings
        {
            EmailSendQueuePolicy = new() { CooldownDelaysMs = [500], ScheduleDelaysMs = [5000] },
            ComposedEmailSendQueuePolicy = new() { CooldownDelaysMs = [500], ScheduleDelaysMs = [5000] }
        };
        var standard = new HandlerChain(typeof(SendEmailCommand), new HandlerGraph());
        var composed = new HandlerChain(typeof(SendComposedEmailCommand), new HandlerGraph());
        new SendEmailCommandHandlerPolicy(settings).Apply([standard], null!, null!);
        new SendComposedEmailCommandHandlerPolicy(settings).Apply([composed], null!, null!);
        var envelope = new Envelope { Attempts = 1 };
        Exception[] retryable =
        [
            new TimeoutException(),
            new TaskCanceledException(),
            new InvalidOperationException(),
            new EmailSendNetworkException(Guid.NewGuid(), new HttpRequestException())
        ];
        foreach (var exception in retryable)
        {
            Assert.True(standard.Failures.First().TryCreateContinuation(exception, envelope, out _));
            Assert.True(composed.Failures.First().TryCreateContinuation(exception, envelope, out _));
        }

        var attachmentError = new AttachmentDownloadException("file.pdf", Guid.NewGuid(), new HttpRequestException());
        Assert.False(standard.Failures.First().TryCreateContinuation(attachmentError, envelope, out _));
        Assert.True(composed.Failures.First().TryCreateContinuation(attachmentError, envelope, out _));
        Exception[] terminal = [new RequestFailedException(401, "unauthorized"), new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden)];
        foreach (var exception in terminal)
        {
            Assert.False(standard.Failures.First().TryCreateContinuation(exception, envelope, out _));
            Assert.False(composed.Failures.First().TryCreateContinuation(exception, envelope, out _));
            Assert.Contains(standard.Failures.Skip(1), rule => rule.TryCreateContinuation(exception, envelope, out _));
            Assert.Contains(composed.Failures.Skip(1), rule => rule.TryCreateContinuation(exception, envelope, out _));
        }
    }
}
