using Altinn.Notifications.Models;
using Altinn.Notifications.Validators.Rules;

using FluentValidation;

namespace Altinn.Notifications.Validators
{
    /// <summary>
    /// Validator for <see cref="NotificationOrderBaseExt"/>.
    /// </summary>
    internal sealed class NotificationOrderBaseValidator : AbstractValidator<NotificationOrderBaseExt>
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="NotificationOrderBaseValidator"/> class.
        /// </summary>
        public NotificationOrderBaseValidator()
        {
            // The sender's own "now" has passed by the time we validate. Five minutes back, as the older order
            // endpoints allow, covers the trip and clock drift.
            RuleFor(option => option.RequestedSendTime)
                .Must(sendTime => sendTime.Kind != DateTimeKind.Unspecified)
                .WithMessage("The requested send time value must have specified a time zone.")
                .Must(sendTime => sendTime >= DateTime.UtcNow.AddMinutes(-5))
                .WithMessage("RequestedSendTime must be greater than or equal to now.");

            When(option => option.ConditionEndpoint != null, () =>
            {
                RuleFor(options => options.ConditionEndpoint!)
                    .ValidateConditionEndpoint();
            });
        }
    }
}
