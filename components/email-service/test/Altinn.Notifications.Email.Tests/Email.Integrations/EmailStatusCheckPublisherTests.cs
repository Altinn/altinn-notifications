using Altinn.Notifications.Email.Core;
using Altinn.Notifications.Email.Core.Models;
using Altinn.Notifications.Email.Integrations.Publishers;

using Microsoft.Extensions.DependencyInjection;

using Moq;

using Wolverine;

using Xunit;

namespace Altinn.Notifications.Email.Tests.Email.Integrations;

public class EmailStatusCheckPublisherTests
{
    private static readonly DateTime _fixedTime = new(2025, 6, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task DispatchAsync_ValidArgs_SendsCommandWithCorrectFields()
    {
        // Arrange
        var alternateId = Guid.NewGuid();

        var dateTimeMock = new Mock<IDateTimeService>();
        dateTimeMock.Setup(d => d.UtcNow()).Returns(_fixedTime);

        DeliveryOptions? capturedOptions = null;
        CheckEmailSendStatusCommand? capturedCommand = null;

        var messageBusMock = new Mock<IMessageBus>();
        messageBusMock
            .Setup(b => b.SendAsync(It.IsAny<CheckEmailSendStatusCommand>(), It.IsAny<DeliveryOptions?>()))
            .Callback<CheckEmailSendStatusCommand, DeliveryOptions?>((msg, opts) =>
            {
                capturedCommand = msg;
                capturedOptions = opts;
            })
            .Returns(ValueTask.CompletedTask);

        var emailStatusCheckPublisher = new EmailStatusCheckPublisher(CreateServiceProvider(messageBusMock.Object), dateTimeMock.Object);

        // Act
        await emailStatusCheckPublisher.DispatchAsync(alternateId);

        // Assert
        messageBusMock.Verify(b => b.SendAsync(It.IsAny<CheckEmailSendStatusCommand>(), It.IsAny<DeliveryOptions?>()), Times.Once);

        Assert.NotNull(capturedCommand);
        Assert.Equal(alternateId, capturedCommand.AlternateId);
        Assert.Equal(_fixedTime, capturedCommand.LastCheckedAtUtc);

        Assert.NotNull(capturedOptions);
        Assert.Equal(TimeSpan.FromMilliseconds(8000), capturedOptions.ScheduleDelay);
    }

    [Fact]
    public async Task DispatchAsync_EmptyAlternateId_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        var messageBusMock = new Mock<IMessageBus>();
        var dateTimeMock = new Mock<IDateTimeService>();
        var emailStatusCheckPublisher = new EmailStatusCheckPublisher(CreateServiceProvider(messageBusMock.Object), dateTimeMock.Object);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => emailStatusCheckPublisher.DispatchAsync(Guid.Empty));
    }

    private static ServiceProvider CreateServiceProvider(IMessageBus messageBus)
    {
        var services = new ServiceCollection();
        services.AddSingleton(messageBus);
        return services.BuildServiceProvider();
    }
}
