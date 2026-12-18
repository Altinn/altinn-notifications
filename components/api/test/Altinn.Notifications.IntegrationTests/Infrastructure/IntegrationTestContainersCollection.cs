using Xunit;

namespace Altinn.Notifications.IntegrationTests.Infrastructure;

/// <summary>
/// xUnit collection definition for tests that use the shared API test host.
/// Tests in this collection run serially because they install service overrides on the shared host.
/// </summary>
[CollectionDefinition(nameof(IntegrationTestContainersCollection))]
public class IntegrationTestContainersCollection
{
}
