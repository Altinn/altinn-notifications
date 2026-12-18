using System;

using Altinn.Notifications.Models;
using Altinn.Notifications.Validators;

using FluentValidation.TestHelper;

using Xunit;

namespace Altinn.Notifications.Tests.Notifications.TestingValidators;

public class NotificationReminderValidatorTests
{
    private readonly NotificationReminderValidator _validator = new();

    [Fact]
    public void Should_Pass_Validation_When_SendTime_Is_The_Senders_Now_Before_The_Request_Arrived()
    {
        // Arrange
        var reminder = new NotificationReminderExt
        {
            RequestedSendTime = DateTime.UtcNow.AddSeconds(-30),
            Recipient = new NotificationRecipientExt()
        };

        // Act
        var result = _validator.TestValidate(reminder);

        // Assert
        result.ShouldNotHaveValidationErrorFor(x => x.RequestedSendTime);
    }

    [Fact]
    public void Should_Fail_Validation_When_SendTime_Is_Ten_Minutes_Old()
    {
        // Arrange
        var reminder = new NotificationReminderExt
        {
            RequestedSendTime = DateTime.UtcNow.AddMinutes(-10),
            Recipient = new NotificationRecipientExt()
        };

        // Act
        var result = _validator.TestValidate(reminder);

        // Assert
        result.ShouldHaveValidationErrorFor(x => x.RequestedSendTime)
            .WithErrorMessage("RequestedSendTime must be greater than or equal to the current UTC time.");
    }
}
