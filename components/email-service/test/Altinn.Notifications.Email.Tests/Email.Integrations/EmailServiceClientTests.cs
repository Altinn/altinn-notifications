using System.Net;
using System.Text;
using System.Text.Json;

using Altinn.Notifications.Email.Core.Dependencies;
using Altinn.Notifications.Email.Core.Exceptions;
using Altinn.Notifications.Email.Core.Models;
using Altinn.Notifications.Email.Core.Sending;
using Altinn.Notifications.Email.Core.Status;
using Altinn.Notifications.Email.Integrations.Clients;
using Altinn.Notifications.Email.Integrations.Clients.AzureCommunicationServices;
using Altinn.Notifications.Email.Integrations.Configuration;

using Azure;
using Azure.Core;
using Azure.Core.Pipeline;

using Microsoft.Extensions.Logging;

using Moq;

using Xunit;

using AcsEmailClient = Azure.Communication.Email.EmailClient;
using AcsEmailClientOptions = Azure.Communication.Email.EmailClientOptions;

namespace Altinn.Notifications.Email.Tests.Email.Integrations
{
    public class EmailServiceClientTests
    {
        [Theory]
        [InlineData("Random error message not mentioning specific seconds", 60)]
        [InlineData("PerSubscriptionPerMinuteLimitExceeded - Please try again after 60 seconds.", 60)]
        [InlineData("PerSubscriptionPerHourLimitExceeded - Please try again after 3636 seconds.", 3636)]
        [InlineData("PerSubscriptionPerHourLimitExceeded - Please try again after 4000 seconds. Status: 429 (Too Many Requests) ErrorCode: TooManyRequests", 4000)]
        public void GetDelayFromString_ExtractsSecondsFromMessage_FallsBackToConfiguredDelayWhenAbsent(string input, int expectedDelay)
        {
            // Arrange
            var emailServiceAdminSettings = new EmailServiceAdminSettings
            {
                IntermittentErrorDelay = 60
            };

            var loggerMock = new Mock<ILogger<EmailServiceClient>>();
            var httpClientFactoryMock = new Mock<IHttpClientFactory>();
            var client = new EmailServiceClient(Mock.Of<AcsEmailClient>(), emailServiceAdminSettings, httpClientFactoryMock.Object, loggerMock.Object);

            // Act
            var result = client.GetDelayFromString(input);

            // Assert
            Assert.Equal(expectedDelay, result);
        }

        [Theory]
        [InlineData(60)]
        [InlineData(120)]
        [InlineData(300)]
        public void GetUnknownErrorDelay_ReturnsConfiguredIntermittentErrorDelay(int configuredDelay)
        {
            // Arrange
            var emailServiceAdminSettings = new EmailServiceAdminSettings
            {
                IntermittentErrorDelay = configuredDelay
            };
            var loggerMock = new Mock<ILogger<EmailServiceClient>>();
            var httpClientFactoryMock = new Mock<System.Net.Http.IHttpClientFactory>();
            var client = new EmailServiceClient(Mock.Of<AcsEmailClient>(), emailServiceAdminSettings, httpClientFactoryMock.Object, loggerMock.Object);

            // Act
            var result = client.GetUnknownErrorDelay();

            // Assert
            Assert.Equal(configuredDelay, result);
        }

        [Theory]
        [InlineData(500, EmailSendResult.Failed_TransientError)] // Internal Server Error
        [InlineData(502, EmailSendResult.Failed_TransientError)] // Bad Gateway
        [InlineData(503, EmailSendResult.Failed_TransientError)] // Service Unavailable
        [InlineData(504, EmailSendResult.Failed_TransientError)] // Gateway Timeout
        [InlineData(599, EmailSendResult.Failed_TransientError)] // Edge case - highest 5xx
        [InlineData(0, EmailSendResult.Failed_TransientError)] // Status 0 - network/no response
        [InlineData(408, EmailSendResult.Failed_TransientError)]
        [InlineData(429, EmailSendResult.Failed_TransientError)]
        [InlineData(413, EmailSendResult.Failed_PayloadTooLarge)] // Payload Too Large - attachment size exceeds ACS limit
        [InlineData(400, EmailSendResult.Failed)] // Bad Request - not transient
        [InlineData(404, EmailSendResult.Failed)] // Not Found - not transient
        [InlineData(600, EmailSendResult.Failed)]
        public void GetEmailSendResult_ClassifiesAcsStatusCodesAsExpectedSendResults(int statusCode, EmailSendResult expectedResult)
        {
            // Arrange
            var exception = new RequestFailedException(statusCode, "Test error message");

            // Act
            var result = EmailServiceClient.GetEmailSendResult(exception);

            // Assert
            Assert.Equal(expectedResult, result);
        }

        [Theory]
        [InlineData(400, ErrorTypes.ExcessiveCallVolumeErrorCode, "error", EmailSendResult.Failed_TransientError)]
        [InlineData(503, ErrorTypes.RecipientsSuppressedErrorCode, "error", EmailSendResult.Failed_SupressedRecipient)]
        [InlineData(503, null, ErrorTypes.InvalidEmailFormatErrorMessage, EmailSendResult.Failed_InvalidEmailFormat)]
        [InlineData(413, ErrorTypes.ExcessiveCallVolumeErrorCode, "error", EmailSendResult.Failed_TransientError)]
        public void GetEmailSendResult_PreservesSpecificErrorPrecedence(int statusCode, string? errorCode, string message, EmailSendResult expectedResult)
        {
            var exception = new RequestFailedException(statusCode, message, errorCode, null);

            Assert.Equal(expectedResult, EmailServiceClient.GetEmailSendResult(exception));
        }

        [Theory]
        [InlineData(408, false)]
        [InlineData(429, false)]
        [InlineData(408, true)]
        [InlineData(429, true)]
        public async Task SendEmail_TransientAcsResponse_DispatchesFailureAndResourceLimit(int statusCode, bool composed)
        {
            int requests = 0;
            var client = BuildClientWithAcsResponse(
                request =>
                {
                    Assert.Equal(HttpMethod.Post, request.Method);
                    requests++;
                    return new HttpResponseMessage((HttpStatusCode)statusCode);
                },
                Mock.Of<ILogger<EmailServiceClient>>());
            var checks = new Mock<IEmailStatusCheckDispatcher>();
            var results = new Mock<IEmailSendResultDispatcher>();
            var rateLimits = new Mock<IEmailServiceRateLimitDispatcher>();
            var service = new SendingService(Mock.Of<ILogger<SendingService>>(), client, checks.Object, results.Object, rateLimits.Object);
            Guid notificationId = Guid.NewGuid();
            var start = DateTime.UtcNow;

            if (composed)
            {
                var email = new ComposedEmail(notificationId, "subject", "body", "from@example.com", "to@example.com", EmailContentType.Plain, []);
                await service.SendComposedAsync(email, TestContext.Current.CancellationToken);
            }
            else
            {
                var email = new global::Altinn.Notifications.Email.Core.Sending.Email(notificationId, "subject", "body", "from@example.com", "to@example.com", EmailContentType.Plain);
                await service.SendAsync(email, TestContext.Current.CancellationToken);
            }

            var end = DateTime.UtcNow;
            Assert.Equal(1, requests);
            checks.VerifyNoOtherCalls();
            results.Verify(
                d => d.DispatchAsync(It.Is<SendOperationResult>(result =>
                    result.NotificationId == notificationId && result.SendResult == EmailSendResult.Failed_TransientError)),
                Times.Once);
            var invocation = Assert.Single(rateLimits.Invocations);
            var update = Assert.IsType<GenericServiceUpdate>(invocation.Arguments[0]);
            Assert.Equal(AltinnServiceUpdateSchema.ResourceLimitExceeded, update.Schema);
            using var data = JsonDocument.Parse(update.Data);
            Assert.InRange(data.RootElement.GetProperty("resetTime").GetDateTime(), start.AddSeconds(60), end.AddSeconds(60));
            results.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(HttpStatusCode.BadRequest)]
        [InlineData(HttpStatusCode.Conflict)]
        public async Task SendEmail_OperationIdAlreadyExists_SchedulesStatusCheckWithoutRetry(HttpStatusCode statusCode)
        {
            Guid notificationId = Guid.NewGuid();
            int requests = 0;
            string? operationIdHeader = null;
            var logger = new Mock<ILogger<EmailServiceClient>>();
            EmailServiceClient client = BuildClientWithAcsResponse(
                request =>
                {
                    requests++;
                    operationIdHeader = request.Headers.GetValues("Operation-Id").Single();
                    return AcsError(statusCode, "OperationIdAlreadyExists");
                },
                logger.Object);
            var checks = new Mock<IEmailStatusCheckDispatcher>();
            var results = new Mock<IEmailSendResultDispatcher>();
            var rateLimits = new Mock<IEmailServiceRateLimitDispatcher>();
            var service = new SendingService(Mock.Of<ILogger<SendingService>>(), client, checks.Object, results.Object, rateLimits.Object);
            var email = new global::Altinn.Notifications.Email.Core.Sending.Email(notificationId, "subject", "body", "from@example.com", "to@example.com", EmailContentType.Plain);

            await service.SendAsync(email, TestContext.Current.CancellationToken);

            Assert.Equal(1, requests);
            Assert.Equal(notificationId.ToString(), operationIdHeader);
            checks.Verify(c => c.DispatchAsync(notificationId, null), Times.Once);
            checks.VerifyNoOtherCalls();
            results.VerifyNoOtherCalls();
            rateLimits.VerifyNoOtherCalls();
            var log = Assert.Single(logger.Invocations, i => i.Arguments[0] is LogLevel.Warning);
            var exception = Assert.IsType<RequestFailedException>(log.Arguments[3]);
            Assert.Equal((int)statusCode, exception.Status);
            Assert.Equal("OperationIdAlreadyExists", exception.ErrorCode);
            var state = Assert.IsType<IReadOnlyList<KeyValuePair<string, object?>>>(log.Arguments[2], exactMatch: false);
            Assert.Contains(state, item => item.Key == "NotificationId" && Equals(item.Value, notificationId));
        }

        [Theory]
        [InlineData(-1, true)]
        [InlineData(0, true)]
        [InlineData(408, true)]
        [InlineData(429, true)]
        [InlineData(500, true)]
        [InlineData(599, true)]
        [InlineData(400, false)]
        [InlineData(403, false)]
        [InlineData(600, false)]
        public async Task SendEmail_SendHttpException_OnlyRetriesTransientStatus(int status, bool transient)
        {
            var email = new global::Altinn.Notifications.Email.Core.Sending.Email(Guid.NewGuid(), "subject", "body", "from@example.com", "to@example.com", EmailContentType.Plain);
            var networkError = new HttpRequestException("send failure", null, status < 0 ? null : (HttpStatusCode)status);
            var sdk = new Mock<AcsEmailClient>();
            sdk.Setup(c => c.SendAsync(WaitUntil.Started, It.IsAny<Azure.Communication.Email.EmailMessage>(), email.NotificationId, It.IsAny<CancellationToken>()))
                .ThrowsAsync(networkError);
            var client = new EmailServiceClient(sdk.Object, new EmailServiceAdminSettings(), Mock.Of<IHttpClientFactory>(), Mock.Of<ILogger<EmailServiceClient>>());

            if (transient)
            {
                var error = await Assert.ThrowsAsync<EmailSendNetworkException>(() => client.SendEmail(email, TestContext.Current.CancellationToken));
                Assert.Same(networkError, error.InnerException);
                Assert.Contains(email.NotificationId.ToString(), error.Message);
            }
            else
            {
                var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.SendEmail(email, TestContext.Current.CancellationToken));
                Assert.Same(networkError, error);
            }
        }

        [Theory]
        [InlineData(HttpStatusCode.BadRequest, "OtherConflict")]
        [InlineData(HttpStatusCode.BadRequest, "operationidalreadyexists")]
        [InlineData(HttpStatusCode.Conflict, "OtherConflict")]
        [InlineData(HttpStatusCode.Conflict, "operationidalreadyexists")]
        public async Task SendEmail_OtherAcsError_RemainsFailure(HttpStatusCode statusCode, string errorCode)
        {
            int requests = 0;
            EmailServiceClient client = BuildClientWithAcsResponse(
                _ =>
                {
                    requests++;
                    return AcsError(statusCode, errorCode);
                },
                Mock.Of<ILogger<EmailServiceClient>>());
            var email = new global::Altinn.Notifications.Email.Core.Sending.Email(Guid.NewGuid(), "subject", "body", "from@example.com", "to@example.com", EmailContentType.Plain);

            var result = await client.SendEmail(email, TestContext.Current.CancellationToken);

            Assert.Equal(1, requests);
            Assert.True(result.IsError);
            Assert.Equal(EmailSendResult.Failed, result.Match(_ => EmailSendResult.Succeeded, error => error.SendResult));
        }

        [Theory]
        [InlineData(false, 0L, HttpStatusCode.BadRequest)]
        [InlineData(true, 5L, HttpStatusCode.BadRequest)]
        [InlineData(false, 0L, HttpStatusCode.Conflict)]
        [InlineData(true, 5L, HttpStatusCode.Conflict)]
        public async Task SendComposedEmail_SchedulingFailsThenOperationAlreadyExists_ResumesStatusCheck(bool hasAttachment, long expectedSize, HttpStatusCode statusCode)
        {
            Guid notificationId = Guid.NewGuid();
            int requests = 0;
            int downloads = 0;
            var logger = new Mock<ILogger<EmailServiceClient>>();
            var blobFactory = new Mock<IHttpClientFactory>();
            blobFactory.Setup(f => f.CreateClient(nameof(EmailServiceClient)))
                .Returns(() => new HttpClient(new FakeBlobHandler((_, _) =>
                {
                    downloads++;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[5]) });
                })));
            EmailServiceClient client = BuildClientWithAcsResponse(
                request =>
                {
                    if (request.Method == HttpMethod.Get)
                    {
                        return AcsNotFound();
                    }

                    Assert.Equal(notificationId.ToString(), request.Headers.GetValues("Operation-Id").Single());
                    requests++;
                    if (requests == 1)
                    {
                        var response = new HttpResponseMessage(HttpStatusCode.Accepted)
                        {
                            Content = new StringContent($"{{\"id\":\"{notificationId}\",\"status\":\"Running\"}}", Encoding.UTF8, "application/json")
                        };
                        response.Headers.Add("Operation-Location", $"https://test.communication.azure.com/emails/operations/{notificationId}?api-version=2023-03-31");
                        return response;
                    }

                    return AcsError(statusCode, "OperationIdAlreadyExists");
                },
                logger.Object,
                blobFactory.Object);
            var checks = new Mock<IEmailStatusCheckDispatcher>();
            checks.SetupSequence(c => c.DispatchAsync(notificationId, expectedSize))
                .ThrowsAsync(new TimeoutException("Scheduling failed"))
                .Returns(Task.CompletedTask);
            var results = new Mock<IEmailSendResultDispatcher>();
            var rateLimits = new Mock<IEmailServiceRateLimitDispatcher>();
            var service = new SendingService(Mock.Of<ILogger<SendingService>>(), client, checks.Object, results.Object, rateLimits.Object);
            var attachments = hasAttachment
                ? new[] { new SasFileAttachmentReference { Filename = "file.pdf", MimeType = "application/pdf", SasUrl = "https://blob.test/file.pdf?sas=token" } }
                : [];
            var email = new ComposedEmail(notificationId, "subject", "body", "from@example.com", "to@example.com", EmailContentType.Plain, attachments);

            await Assert.ThrowsAsync<TimeoutException>(() => service.SendComposedAsync(email, TestContext.Current.CancellationToken));
            await service.SendComposedAsync(email, TestContext.Current.CancellationToken);

            Assert.Equal(2, requests);
            Assert.Equal(hasAttachment ? 2 : 0, downloads);
            checks.Verify(c => c.DispatchAsync(notificationId, expectedSize), Times.Exactly(2));
            checks.VerifyNoOtherCalls();
            results.VerifyNoOtherCalls();
            rateLimits.VerifyNoOtherCalls();
            var log = Assert.Single(logger.Invocations, i => i.Arguments[0] is LogLevel.Warning);
            var exception = Assert.IsType<RequestFailedException>(log.Arguments[3]);
            Assert.Equal((int)statusCode, exception.Status);
            Assert.Equal("OperationIdAlreadyExists", exception.ErrorCode);
            var state = Assert.IsType<IReadOnlyList<KeyValuePair<string, object?>>>(log.Arguments[2], exactMatch: false);
            Assert.Contains(state, item => item.Key == "NotificationId" && Equals(item.Value, notificationId));
        }

        [Theory]
        [InlineData(403, "Running")]
        [InlineData(503, "Succeeded")]
        [InlineData(403, "Failed")]
        [InlineData(503, "Canceled")]
        public async Task SendComposedEmail_AcceptedBeforeSchedulingFailure_ReplaySkipsUnavailableAttachment(int blobStatus, string operationStatus)
        {
            Guid notificationId = Guid.NewGuid();
            int statusRequests = 0;
            int sendRequests = 0;
            int downloads = 0;
            var blobFactory = new Mock<IHttpClientFactory>();
            blobFactory.Setup(f => f.CreateClient(nameof(EmailServiceClient)))
                .Returns(() => new HttpClient(new FakeBlobHandler((_, _) =>
                {
                    downloads++;
                    return Task.FromResult(downloads == 1
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[5]) }
                        : new HttpResponseMessage((HttpStatusCode)blobStatus));
                })));
            var client = BuildClientWithAcsResponse(
                request =>
                {
                    if (request.Method == HttpMethod.Get)
                    {
                        statusRequests++;
                        Assert.EndsWith($"/emails/operations/{notificationId}", request.RequestUri!.AbsolutePath);
                        return statusRequests == 1 ? AcsNotFound() : AcsStatus(notificationId, operationStatus);
                    }

                    sendRequests++;
                    Assert.Equal(notificationId.ToString(), request.Headers.GetValues("Operation-Id").Single());
                    var response = new HttpResponseMessage(HttpStatusCode.Accepted)
                    {
                        Content = new StringContent($"{{\"id\":\"{notificationId}\",\"status\":\"Running\"}}", Encoding.UTF8, "application/json")
                    };
                    response.Headers.Add("Operation-Location", $"https://test.communication.azure.com/emails/operations/{notificationId}?api-version=2023-03-31");
                    return response;
                },
                Mock.Of<ILogger<EmailServiceClient>>(),
                blobFactory.Object);
            var checks = new Mock<IEmailStatusCheckDispatcher>();
            checks.Setup(c => c.DispatchAsync(notificationId, 5)).ThrowsAsync(new TimeoutException("Scheduling failed"));
            checks.Setup(c => c.DispatchAsync(notificationId, null)).Returns(Task.CompletedTask);
            var results = new Mock<IEmailSendResultDispatcher>();
            var rateLimits = new Mock<IEmailServiceRateLimitDispatcher>();
            var service = new SendingService(Mock.Of<ILogger<SendingService>>(), client, checks.Object, results.Object, rateLimits.Object);
            var email = new ComposedEmail(
                notificationId,
                "subject",
                "body",
                "from@example.com",
                "to@example.com",
                EmailContentType.Plain,
                [new SasFileAttachmentReference { Filename = "file.pdf", MimeType = "application/pdf", SasUrl = "https://blob.test/file.pdf?sas=token" }]);

            await Assert.ThrowsAsync<TimeoutException>(() => service.SendComposedAsync(email, TestContext.Current.CancellationToken));
            await service.SendComposedAsync(email, TestContext.Current.CancellationToken);

            Assert.Equal(2, statusRequests);
            Assert.Equal(1, sendRequests);
            Assert.Equal(1, downloads);
            checks.Verify(c => c.DispatchAsync(notificationId, 5), Times.Once);
            checks.Verify(c => c.DispatchAsync(notificationId, null), Times.Once);
            results.VerifyNoOtherCalls();
            rateLimits.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task SendComposedEmail_SendNetworkFailure_ReplayFindsAcceptedOperation()
        {
            var email = MakeSingleAttachmentEmail();
            int lookups = 0;
            int sends = 0;
            int downloads = 0;
            var networkError = new HttpRequestException("Connection lost after submission");
            var blobFactory = new Mock<IHttpClientFactory>();
            blobFactory.Setup(f => f.CreateClient(nameof(EmailServiceClient)))
                .Returns(() => new HttpClient(new FakeBlobHandler((_, _) =>
                {
                    downloads++;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[5]) });
                })));
            var client = BuildClientWithAcsResponse(
                request =>
                {
                    if (request.Method == HttpMethod.Get)
                    {
                        lookups++;
                        return lookups == 1 ? AcsNotFound() : AcsStatus(email.NotificationId, "Running");
                    }

                    sends++;
                    Assert.Equal(email.NotificationId.ToString(), request.Headers.GetValues("Operation-Id").Single());
                    throw networkError;
                },
                Mock.Of<ILogger<EmailServiceClient>>(),
                blobFactory.Object);
            var checks = new Mock<IEmailStatusCheckDispatcher>();
            var results = new Mock<IEmailSendResultDispatcher>();
            var rateLimits = new Mock<IEmailServiceRateLimitDispatcher>();
            var service = new SendingService(Mock.Of<ILogger<SendingService>>(), client, checks.Object, results.Object, rateLimits.Object);

            await service.SendComposedAsync(email, TestContext.Current.CancellationToken);
            results.Verify(
                d => d.DispatchAsync(It.Is<SendOperationResult>(result =>
                    result.NotificationId == email.NotificationId && result.SendResult == EmailSendResult.Failed_TransientError)),
                Times.Once);
            rateLimits.Verify(d => d.DispatchAsync(It.IsAny<GenericServiceUpdate>()), Times.Once);
            await service.SendComposedAsync(email, TestContext.Current.CancellationToken);

            Assert.Equal(2, lookups);
            Assert.Equal(1, sends);
            Assert.Equal(1, downloads);
            checks.Verify(c => c.DispatchAsync(email.NotificationId, null), Times.Once);
            results.VerifyNoOtherCalls();
            rateLimits.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(-1, true)]
        [InlineData(408, true)]
        [InlineData(429, true)]
        [InlineData(500, true)]
        [InlineData(599, true)]
        [InlineData(400, false)]
        [InlineData(403, false)]
        public async Task SendComposedEmail_SendHttpException_OnlyRetriesTransientStatus(int status, bool transient)
        {
            var email = new ComposedEmail(Guid.NewGuid(), "subject", "body", "from@example.com", "to@example.com", EmailContentType.Plain, []);
            var networkError = new HttpRequestException("send failure", null, status < 0 ? null : (HttpStatusCode)status);
            var sdk = new Mock<AcsEmailClient>();
            sdk.Setup(c => c.SendAsync(WaitUntil.Started, It.IsAny<Azure.Communication.Email.EmailMessage>(), email.NotificationId, It.IsAny<CancellationToken>()))
                .ThrowsAsync(networkError);
            var client = new EmailServiceClient(sdk.Object, new EmailServiceAdminSettings(), Mock.Of<IHttpClientFactory>(), Mock.Of<ILogger<EmailServiceClient>>());

            if (transient)
            {
                var error = await Assert.ThrowsAsync<EmailSendNetworkException>(() => client.SendComposedEmail(email, TestContext.Current.CancellationToken));
                Assert.Same(networkError, error.InnerException);
                Assert.Contains(email.NotificationId.ToString(), error.Message);
            }
            else
            {
                var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.SendComposedEmail(email, TestContext.Current.CancellationToken));
                Assert.Same(networkError, error);
            }
        }

        [Theory]
        [InlineData(401)]
        [InlineData(403)]
        public async Task SendComposedEmail_OperationLookupFails_DoesNotDownloadOrSend(int statusCode)
        {
            int requests = 0;
            var blobFactory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
            var client = BuildClientWithAcsResponse(
                request =>
                {
                    requests++;
                    Assert.Equal(HttpMethod.Get, request.Method);
                    return new HttpResponseMessage((HttpStatusCode)statusCode)
                    {
                        Content = new StringContent("{\"error\":{\"code\":\"LookupFailed\",\"message\":\"Lookup failed\"}}", Encoding.UTF8, "application/json")
                    };
                },
                Mock.Of<ILogger<EmailServiceClient>>(),
                blobFactory.Object);
            var checks = new Mock<IEmailStatusCheckDispatcher>();
            var results = new Mock<IEmailSendResultDispatcher>();
            var rateLimits = new Mock<IEmailServiceRateLimitDispatcher>();
            var service = new SendingService(Mock.Of<ILogger<SendingService>>(), client, checks.Object, results.Object, rateLimits.Object);
            var email = MakeSingleAttachmentEmail();

            var error = await Assert.ThrowsAsync<RequestFailedException>(() => service.SendComposedAsync(email, TestContext.Current.CancellationToken));

            Assert.Equal(statusCode, error.Status);
            Assert.Equal("LookupFailed", error.ErrorCode);
            Assert.Contains(email.NotificationId.ToString(), error.Message);
            var inner = Assert.IsType<RequestFailedException>(error.InnerException);
            Assert.Equal(error.Status, inner.Status);
            Assert.Equal(error.ErrorCode, inner.ErrorCode);
            Assert.Equal(1, requests);
            blobFactory.VerifyNoOtherCalls();
            checks.VerifyNoOtherCalls();
            results.VerifyNoOtherCalls();
            rateLimits.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(408, 60, true)]
        [InlineData(429, 17, true)]
        [InlineData(429, 60, false)]
        [InlineData(500, 60, true)]
        [InlineData(503, 60, true)]
        [InlineData(0, 60, true)]
        [InlineData(-1, 60, true)]
        public async Task SendComposedEmail_TransientOperationLookupFailure_DispatchesFailureAndResourceLimit(int statusCode, int expectedDelay, bool useThrottlePolicy)
        {
            int requests = 0;
            var blobFactory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
            var logger = new Mock<ILogger<EmailServiceClient>>();
            var client = BuildClientWithAcsResponse(
                request =>
                {
                    requests++;
                    Assert.Equal(HttpMethod.Get, request.Method);
                    if (statusCode == 0)
                    {
                        throw new RequestFailedException(0, "network failure");
                    }

                    if (statusCode == -1)
                    {
                        throw new HttpRequestException("network failure");
                    }

                    var response = new HttpResponseMessage((HttpStatusCode)statusCode);
                    if (statusCode == 429)
                    {
                        response.Headers.Add("Retry-After", "17");
                    }

                    return response;
                },
                logger.Object,
                blobFactory.Object,
                useThrottlePolicy);
            var checks = new Mock<IEmailStatusCheckDispatcher>();
            var results = new Mock<IEmailSendResultDispatcher>();
            var rateLimits = new Mock<IEmailServiceRateLimitDispatcher>();
            var service = new SendingService(Mock.Of<ILogger<SendingService>>(), client, checks.Object, results.Object, rateLimits.Object);
            var email = MakeSingleAttachmentEmail();
            var start = DateTime.UtcNow;

            await service.SendComposedAsync(email, TestContext.Current.CancellationToken);

            var end = DateTime.UtcNow;
            Assert.Equal(1, requests);
            blobFactory.VerifyNoOtherCalls();
            checks.VerifyNoOtherCalls();
            results.Verify(
                d => d.DispatchAsync(It.Is<SendOperationResult>(result =>
                    result.NotificationId == email.NotificationId && result.SendResult == EmailSendResult.Failed_TransientError && result.TotalAttachmentSizeBytes == null)),
                Times.Once);
            var invocation = Assert.Single(rateLimits.Invocations);
            var update = Assert.IsType<GenericServiceUpdate>(invocation.Arguments[0]);
            Assert.Equal(AltinnServiceUpdateSchema.ResourceLimitExceeded, update.Schema);
            Assert.Equal("platform-notifications-email", update.Source);
            using var data = JsonDocument.Parse(update.Data);
            Assert.Equal("azure-communication-services-email", data.RootElement.GetProperty("resource").GetString());
            var resetTime = data.RootElement.GetProperty("resetTime").GetDateTime();
            Assert.InRange(resetTime, start.AddSeconds(expectedDelay), end.AddSeconds(expectedDelay));
            var log = Assert.Single(logger.Invocations, i => i.Arguments[0] is LogLevel.Error);
            Assert.IsType<Exception>(log.Arguments[3], exactMatch: false);
            var state = Assert.IsType<IReadOnlyList<KeyValuePair<string, object?>>>(log.Arguments[2], exactMatch: false);
            Assert.Contains(state, item => item.Key == "NotificationId" && Equals(item.Value, email.NotificationId));
            results.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task SendComposedEmail_CanceledOperationLookup_PropagatesWithoutDispatch()
        {
            var blobFactory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
            var client = BuildClientWithAcsResponse(
                _ => throw new OperationCanceledException(),
                Mock.Of<ILogger<EmailServiceClient>>(),
                blobFactory.Object);
            var checks = new Mock<IEmailStatusCheckDispatcher>();
            var results = new Mock<IEmailSendResultDispatcher>();
            var rateLimits = new Mock<IEmailServiceRateLimitDispatcher>();
            var service = new SendingService(Mock.Of<ILogger<SendingService>>(), client, checks.Object, results.Object, rateLimits.Object);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SendComposedAsync(MakeSingleAttachmentEmail(), TestContext.Current.CancellationToken));

            blobFactory.VerifyNoOtherCalls();
            checks.VerifyNoOtherCalls();
            results.VerifyNoOtherCalls();
            rateLimits.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(403)]
        [InlineData(503)]
        public async Task SendComposedEmail_OperationNotFound_PreservesAttachmentFailureHandling(int blobStatus)
        {
            var client = BuildClientWithHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)blobStatus)));
            var email = MakeSingleAttachmentEmail();
            var checks = new Mock<IEmailStatusCheckDispatcher>();
            var results = new Mock<IEmailSendResultDispatcher>();
            var rateLimits = new Mock<IEmailServiceRateLimitDispatcher>();
            var service = new SendingService(Mock.Of<ILogger<SendingService>>(), client, checks.Object, results.Object, rateLimits.Object);

            if (blobStatus == 403)
            {
                await service.SendComposedAsync(email, TestContext.Current.CancellationToken);
                results.Verify(
                    r => r.DispatchAsync(It.Is<SendOperationResult>(result =>
                        result.NotificationId == email.NotificationId && result.SendResult == EmailSendResult.Failed_InvalidSasUrl)),
                    Times.Once);
            }
            else
            {
                await Assert.ThrowsAsync<AttachmentDownloadException>(() => service.SendComposedAsync(email, TestContext.Current.CancellationToken));
            }

            checks.VerifyNoOtherCalls();
            results.VerifyNoOtherCalls();
            rateLimits.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(HttpStatusCode.BadRequest, "OtherConflict")]
        [InlineData(HttpStatusCode.BadRequest, "operationidalreadyexists")]
        [InlineData(HttpStatusCode.Conflict, "OtherConflict")]
        [InlineData(HttpStatusCode.Conflict, "operationidalreadyexists")]
        public async Task SendComposedEmail_OtherAcsError_RemainsFailure(HttpStatusCode statusCode, string errorCode)
        {
            var client = BuildClientWithAcsResponse(_ => AcsError(statusCode, errorCode), Mock.Of<ILogger<EmailServiceClient>>());
            var email = new ComposedEmail(Guid.NewGuid(), "subject", "body", "from@example.com", "to@example.com", EmailContentType.Plain, []);

            var result = await client.SendComposedEmail(email, TestContext.Current.CancellationToken);

            Assert.True(result.IsError);
            Assert.Equal(EmailSendResult.Failed, result.Match(_ => EmailSendResult.Succeeded, error => error.SendResult));
        }

        [Theory]
        [InlineData(500)]
        [InlineData(503)]
        [InlineData(429)]
        [InlineData(408)]
        public async Task SendComposedEmail_BlobReturnsTransientHttpError_ThrowsAttachmentDownloadException(int statusCode)
        {
            EmailServiceClient client = BuildClientWithHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode)));

            await Assert.ThrowsAsync<AttachmentDownloadException>(() =>
                client.SendComposedEmail(MakeSingleAttachmentEmail(), TestContext.Current.CancellationToken));
        }

        [Theory]
        [InlineData(403)]
        [InlineData(404)]
        public async Task SendComposedEmail_BlobReturnsPermanentClientError_ThrowsInvalidSasUrlException(int statusCode)
        {
            EmailServiceClient client = BuildClientWithHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode)));

            await Assert.ThrowsAsync<InvalidSasUrlException>(() =>
                client.SendComposedEmail(MakeSingleAttachmentEmail(), TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task SendComposedEmail_BlobRequestFailsWithNetworkError_ThrowsAttachmentDownloadException()
        {
            EmailServiceClient client = BuildClientWithHandler((_, _) =>
                throw new HttpRequestException("simulated network error"));

            await Assert.ThrowsAsync<AttachmentDownloadException>(() =>
                client.SendComposedEmail(MakeSingleAttachmentEmail(), TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task SendComposedEmail_OneAttachmentFailure_CancelsRemainingParallelDownloads()
        {
            // Concurrency = 2 so both downloads start in parallel.
            // url1 fails immediately with 403 (InvalidSasUrlException) and cancels the linked CTS.
            // url2 blocks indefinitely until its cancellation token fires.
            // Verifies that: (1) the linked CTS cancellation unblocks url2 so the call completes
            // promptly, and (2) the InvalidSasUrlException (not a TimeoutException or OCE) propagates.
            const string url1 = "https://blob.test/a.pdf?sas=1";
            const string url2 = "https://blob.test/b.pdf?sas=2";

            EmailServiceClient client = BuildClientWithHandler(
                async (request, ct) =>
                {
                    if (request.RequestUri!.AbsoluteUri == url1)
                    {
                        return new HttpResponseMessage(HttpStatusCode.Forbidden);
                    }

                    await Task.Delay(Timeout.Infinite, ct);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                },
                blobConcurrency: 2);

            ComposedEmail email = new(
                Guid.NewGuid(),
                "s",
                "b",
                "from@test.no",
                "to@test.no",
                EmailContentType.Plain,
                [
                    new SasFileAttachmentReference { Filename = "a.pdf", MimeType = "application/pdf", SasUrl = url1 },
                    new SasFileAttachmentReference { Filename = "b.pdf", MimeType = "application/pdf", SasUrl = url2 }
                ]);

            await Assert.ThrowsAsync<InvalidSasUrlException>(() =>
                client.SendComposedEmail(email, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task SendComposedEmail_FirstAttachmentSlowSecondAttachmentInvalidSasUrl_ThrowsInvalidSasUrlExceptionNotOperationCanceledException()
        {
            // Regression test for OCE masking: T0 (index 0) is in-flight when T1 (index 1)
            // fails with InvalidSasUrlException and cancels the linked CTS.
            // T0's ongoing download receives the cancellation and throws OperationCanceledException.
            // Task.WhenAll unwraps to the first faulted task by index — T0 at index 0 — so without
            // the ExceptionDispatchInfo fix the caller would see OCE instead of InvalidSasUrlException.
            const string url1 = "https://blob.test/slow.pdf?sas=1";
            const string url2 = "https://blob.test/bad.pdf?sas=2";

            EmailServiceClient client = BuildClientWithHandler(
                async (request, ct) =>
                {
                    if (request.RequestUri!.AbsoluteUri == url1)
                    {
                        // Block until the linked CTS fires (triggered by url2 failing).
                        await Task.Delay(Timeout.Infinite, ct);
                        return new HttpResponseMessage(HttpStatusCode.OK);
                    }

                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                },
                blobConcurrency: 2);

            ComposedEmail email = new(
                Guid.NewGuid(),
                "s",
                "b",
                "from@test.no",
                "to@test.no",
                EmailContentType.Plain,
                [
                    new SasFileAttachmentReference { Filename = "slow.pdf", MimeType = "application/pdf", SasUrl = url1 },
                    new SasFileAttachmentReference { Filename = "bad.pdf", MimeType = "application/pdf", SasUrl = url2 }
                ]);

            await Assert.ThrowsAsync<InvalidSasUrlException>(() =>
                client.SendComposedEmail(email, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task SendComposedEmail_SecondAttachmentReturns4xx_ThrowsInvalidSasUrlExceptionNotOce()
        {
            // Arrange: the SECOND attachment returns 4xx, which triggers CancelAsync on the linked CTS.
            // The FIRST attachment is in-flight and gets cancelled (OCE). Without the Task.WhenAll fix,
            // Task.WhenAll would propagate OCE (from task index 0) instead of InvalidSasUrlException.
            var firstBlocking = new TaskCompletionSource();

            EmailServiceClient client = BuildClientWithHandler(
                async (request, ct) =>
                {
                    if (request.RequestUri!.ToString().Contains("first"))
                    {
                        firstBlocking.TrySetResult();
                        await Task.Delay(Timeout.Infinite, ct);
                        return null!; // unreachable
                    }

                    // Ensure first attachment is truly in-flight before returning 4xx.
                    await firstBlocking.Task;
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                },
                blobConcurrency: 2);

            // Act & Assert
            await Assert.ThrowsAsync<InvalidSasUrlException>(() =>
                client.SendComposedEmail(MakeTwoAttachmentEmail(), TestContext.Current.CancellationToken)
                      .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }

        private static EmailServiceClient BuildClientWithAcsResponse(
            Func<HttpRequestMessage, HttpResponseMessage> respond,
            ILogger<EmailServiceClient> logger,
            IHttpClientFactory? httpClientFactory = null,
            bool useThrottlePolicy = false)
        {
            var handler = new FakeBlobHandler((request, _) => Task.FromResult(respond(request)));
            var options = new AcsEmailClientOptions { Transport = new HttpClientTransport(new HttpClient(handler)) };
            options.Retry.MaxRetries = 0;
            if (useThrottlePolicy)
            {
                options.AddPolicy(new TooManyRequestsPolicy(), HttpPipelinePosition.PerRetry);
            }

            var sdkClient = new AcsEmailClient("endpoint=https://test.communication.azure.com/;accesskey=dGVzdGtleQ==", options);
            return new EmailServiceClient(sdkClient, new EmailServiceAdminSettings(), httpClientFactory ?? Mock.Of<IHttpClientFactory>(), logger);
        }

        private static HttpResponseMessage AcsNotFound() => new(HttpStatusCode.NotFound);

        private static HttpResponseMessage AcsStatus(Guid id, string status) => new(HttpStatusCode.OK)
        {
            Content = new StringContent($"{{\"id\":\"{id}\",\"status\":\"{status}\"}}", Encoding.UTF8, "application/json")
        };

        private static HttpResponseMessage AcsError(HttpStatusCode statusCode, string code)
        {
            string message = code == "OperationIdAlreadyExists"
                ? "This request is invalid since the given operationId already exists"
                : "ACS error";
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent($"{{\"error\":{{\"code\":\"{code}\",\"message\":\"{message}\"}}}}", Encoding.UTF8, "application/json")
            };
        }

        private static EmailServiceClient BuildClientWithHandler(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond,
            int blobConcurrency = 5)
        {
            var httpClientFactoryMock = new Mock<IHttpClientFactory>();
            httpClientFactoryMock
                .Setup(f => f.CreateClient(nameof(EmailServiceClient)))
                .Returns(new HttpClient(new FakeBlobHandler(respond)));

            var handler = new FakeBlobHandler((_, _) => Task.FromResult(AcsNotFound()));
            var options = new AcsEmailClientOptions { Transport = new HttpClientTransport(new HttpClient(handler)) };
            var sdkClient = new AcsEmailClient("endpoint=https://test.communication.azure.com/;accesskey=dGVzdGtleQ==", options);
            return new EmailServiceClient(
                sdkClient,
                new EmailServiceAdminSettings { IntermittentErrorDelay = 60, BlobDownloadConcurrency = blobConcurrency },
                httpClientFactoryMock.Object,
                new Mock<ILogger<EmailServiceClient>>().Object);
        }

        private static ComposedEmail MakeSingleAttachmentEmail() =>
            new(
                Guid.NewGuid(),
                "subject",
                "body",
                "from@test.no",
                "to@test.no",
                EmailContentType.Plain,
                [new SasFileAttachmentReference { Filename = "file.pdf", MimeType = "application/pdf", SasUrl = "https://blob.test/file.pdf?sas=token" }]);

        private static ComposedEmail MakeTwoAttachmentEmail() =>
            new(
                Guid.NewGuid(),
                "subject",
                "body",
                "from@test.no",
                "to@test.no",
                EmailContentType.Plain,
                [
                    new SasFileAttachmentReference { Filename = "first.pdf", MimeType = "application/pdf", SasUrl = "https://blob.test/first.pdf?sas=token" },
                    new SasFileAttachmentReference { Filename = "second.pdf", MimeType = "application/pdf", SasUrl = "https://blob.test/second.pdf?sas=token" }
                ]);

        private sealed class FakeBlobHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                respond(request, cancellationToken);
        }
    }
}
