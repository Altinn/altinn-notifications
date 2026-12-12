using System;
using System.Collections.Generic;

using Altinn.Notifications.Core.Configuration;
using Altinn.Notifications.Core.Services;
using Altinn.Notifications.Core.Services.Interfaces;

using Microsoft.Extensions.Options;

using Xunit;

namespace Altinn.Notifications.Tests.Notifications.Core.TestingServices;

public class SmsSenderSubstitutionServiceTests
{
    [Fact]
    public void This_Test_Should_Fail()
    {
        // Arrange
        var test = "This is a test to verify working .NET analysis for a PR that is based on a branch that is not main.";
        var dummyVariable = false;
        
        // Act & Assert
        Assert.Null(test);
        Assert.True(dummyVariable);
    }

    [Fact]
    public void HasRules_NoRulesConfigured_ReturnsFalse()
    {
        // Arrange
        var service = CreateService([]);

        // Act & Assert
        Assert.False(service.HasRules);
    }

    [Fact]
    public void HasRules_RuleWithEmptyPrefix_IsIgnored_ReturnsFalse()
    {
        // Arrange
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = string.Empty,
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "+4775006000" }
            }
        ]);

        // Act & Assert
        Assert.False(service.HasRules);
    }

    [Fact]
    public void HasRules_RuleWithNoServiceOwnerEntries_IsIgnored_ReturnsFalse()
    {
        // Arrange
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = []
            }
        ]);

        // Act & Assert
        Assert.False(service.HasRules);
    }

    [Fact]
    public void HasRules_ValidRuleConfigured_ReturnsTrue()
    {
        // Arrange
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "+4775006000" }
            }
        ]);

        // Act & Assert
        Assert.True(service.HasRules);
    }

    [Fact]
    public void ResolveSender_NoRulesConfigured_ReturnsConfiguredSenderUnchanged()
    {
        // Arrange
        var service = CreateService([]);

        // Act
        var (sender, wasSubstituted) = service.ResolveSender("Altinn", "+34123456789", "digdir");

        // Assert
        Assert.Equal("Altinn", sender);
        Assert.False(wasSubstituted);
    }

    [Fact]
    public void ResolveSender_PlusPrefixedNumberMatchesAndOwnerHasEntry_ReturnsNumericSender()
    {
        // Arrange
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "+4775006000" }
            }
        ]);

        // Act
        var (sender, wasSubstituted) = service.ResolveSender("Altinn", "+34123456789", "digdir");

        // Assert
        Assert.Equal("+4775006000", sender);
        Assert.True(wasSubstituted);
    }

    [Fact]
    public void ResolveSender_DoubleZeroPrefixedNumberMatchesAndOwnerHasEntry_ReturnsNumericSender()
    {
        // Arrange - "00" and "+" international prefixes must resolve to the same mapping
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "+4775006000" }
            }
        ]);

        // Act
        var (senderWithPlus, wasSubstitutedWithPlus) = service.ResolveSender("Altinn", "+34123456789", "digdir");
        var (senderWithZeros, wasSubstitutedWithZeros) = service.ResolveSender("Altinn", "0034123456789", "digdir");

        // Assert
        Assert.Equal("+4775006000", senderWithPlus);
        Assert.True(wasSubstitutedWithPlus);
        Assert.Equal("+4775006000", senderWithZeros);
        Assert.True(wasSubstitutedWithZeros);
    }

    [Fact]
    public void ResolveSender_PrefixDoesNotMatch_ReturnsConfiguredSenderUnchanged()
    {
        // Arrange
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "+4775006000" }
            }
        ]);

        // Act - Norwegian number, does not match the Spanish prefix rule
        var (sender, wasSubstituted) = service.ResolveSender("Altinn", "+4799990000", "digdir");

        // Assert
        Assert.Equal("Altinn", sender);
        Assert.False(wasSubstituted);
    }

    [Fact]
    public void ResolveSender_PrefixMatchesButServiceOwnerHasNoEntry_ReturnsConfiguredSenderUnchanged()
    {
        // Arrange
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "+4775006000" }
            }
        ]);

        // Act - matching prefix, but "other-owner" has no substitution configured
        var (sender, wasSubstituted) = service.ResolveSender("Altinn", "+34123456789", "other-owner");

        // Assert
        Assert.Equal("Altinn", sender);
        Assert.False(wasSubstituted);
    }

    [Fact]
    public void ResolveSender_MultipleRules_FirstMatchingRuleWithOwnerEntryWins()
    {
        // Arrange
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["other-owner"] = "+4700000000" }
            },
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "+4775006000" }
            }
        ]);

        // Act - first rule matches the prefix but has no entry for "digdir", second rule does
        var (sender, wasSubstituted) = service.ResolveSender("Altinn", "+34123456789", "digdir");

        // Assert
        Assert.Equal("+4775006000", sender);
        Assert.True(wasSubstituted);
    }

    [Theory]
    [InlineData(null, "digdir")]
    [InlineData("", "digdir")]
    [InlineData(" ", "digdir")]
    [InlineData("+34123456789", null)]
    [InlineData("+34123456789", "")]
    [InlineData("+34123456789", " ")]
    public void ResolveSender_MissingRecipientOrServiceOwner_ReturnsConfiguredSenderUnchanged(string? recipientPhoneNumber, string? serviceOwnerShortName)
    {
        // Arrange
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "+4775006000" }
            }
        ]);

        // Act
        var (sender, wasSubstituted) = service.ResolveSender("Altinn", recipientPhoneNumber!, serviceOwnerShortName!);

        // Assert
        Assert.Equal("Altinn", sender);
        Assert.False(wasSubstituted);
    }

    [Fact]
    public void ResolveSender_NumericSenderIsWhitespaceForMatchingOwner_ReturnsConfiguredSenderUnchanged()
    {
        // Arrange
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "   " }
            }
        ]);

        // Act
        var (sender, wasSubstituted) = service.ResolveSender("Altinn", "+34123456789", "digdir");

        // Assert
        Assert.Equal("Altinn", sender);
        Assert.False(wasSubstituted);
    }

    [Fact]
    public void ResolveSender_RecipientNumberHasNoInternationalPrefix_DoesNotMatchCountryCodeRule()
    {
        // Arrange - an 8-digit national number with no leading "+" or "00" happens to start
        // with the digits "34", but since there is no international dialing prefix present,
        // it must NOT be treated as if "34" were a country code.
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "+4775006000" }
            }
        ]);

        // Act
        var (sender, wasSubstituted) = service.ResolveSender("Altinn", "34123456", "digdir");

        // Assert
        Assert.Equal("Altinn", sender);
        Assert.False(wasSubstituted);
    }

    [Fact]
    public void HasRules_RuleWithOnlyInvalidNumericSenders_IsIgnored_ReturnsFalse()
    {
        // Arrange - the numeric sender is not a valid mobile number, so the entire rule
        // has no usable entries left after filtering and should be dropped.
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "not-a-number" }
            }
        ]);

        // Act & Assert
        Assert.False(service.HasRules);
    }

    [Fact]
    public void ResolveSender_NumericSenderIsNotAValidMobileNumber_ReturnsConfiguredSenderUnchanged()
    {
        // Arrange
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "invalid-number" }
            }
        ]);

        // Act
        var (sender, wasSubstituted) = service.ResolveSender("Altinn", "+34123456789", "digdir");

        // Assert
        Assert.Equal("Altinn", sender);
        Assert.False(wasSubstituted);
    }

    [Fact]
    public void ResolveSender_OneServiceOwnerHasInvalidNumericSenderAndAnotherHasValid_OnlyValidOneIsUsable()
    {
        // Arrange
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string>
                {
                    ["digdir"] = "+4775006000",
                    ["other-owner"] = "invalid-number"
                }
            }
        ]);

        // Act
        var (validOwnerSender, validOwnerWasSubstituted) = service.ResolveSender("Altinn", "+34123456789", "digdir");
        var (invalidOwnerSender, invalidOwnerWasSubstituted) = service.ResolveSender("Altinn", "+34123456789", "other-owner");

        // Assert
        Assert.Equal("+4775006000", validOwnerSender);
        Assert.True(validOwnerWasSubstituted);
        Assert.Equal("Altinn", invalidOwnerSender);
        Assert.False(invalidOwnerWasSubstituted);
    }

    [Fact]
    public void ResolveSender_ConfiguredSenderIsAlreadyAValidMobileNumber_ReturnsConfiguredSenderUnchangedEvenWhenMatchingRuleExists()
    {
        // Arrange - a matching rule exists for the recipient/owner combination, but since the
        // configured sender is already a valid mobile number, substitution must not be applied.
        var service = CreateService(
        [
            new SmsSenderSubstitutionRule
            {
                CountryCodePrefix = "34",
                NumericSenderByServiceOwner = new Dictionary<string, string> { ["digdir"] = "+4775006000" }
            }
        ]);

        // Act
        var (sender, wasSubstituted) = service.ResolveSender("+4799999999", "+34123456789", "digdir");

        // Assert
        Assert.Equal("+4799999999", sender);
        Assert.False(wasSubstituted);
    }

    private static SmsSenderSubstitutionService CreateService(List<SmsSenderSubstitutionRule> rules)
    {
        var config = new SmsSenderSubstitutionConfig { Rules = rules };
        return new SmsSenderSubstitutionService(Options.Create(config));
    }
}
