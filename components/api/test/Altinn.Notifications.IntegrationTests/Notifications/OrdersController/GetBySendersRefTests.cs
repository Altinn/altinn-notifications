using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

using Altinn.Notifications.Core;
using Altinn.Notifications.Core.Models.Orders;
using Altinn.Notifications.IntegrationTests.Utils;
using Altinn.Notifications.Models;
using Altinn.Notifications.Tests.Notifications.Utils;

using Xunit;

namespace Altinn.Notifications.IntegrationTests.Notifications.OrdersController;

[Collection(nameof(IntegrationTestContainersCollection))]
public sealed class GetBySendersRefTests : IAsyncLifetime
{
    private const string _basePath = "/notifications/api/v1/orders";

    private readonly IntegrationTestWebApplicationFactory _factory;

    private readonly string _sendersRefBase = $"ref-{Guid.NewGuid()}";

    public GetBySendersRefTests(IntegrationTestApiAsbContainersFixture fixture)
    {
        _factory = fixture.WebHost;
    }

    [Fact]
    public async Task GetBySendersRef_NoMatchInDb_ReturnsOK_EmptyList()
    {
        // Arrange
        string sendersReference = $"{_sendersRefBase}-{Guid.NewGuid()}";
        string uniqueOrg = $"org{Guid.NewGuid():N}";

        HttpClient client = GetTestClient();

        string uri = $"{_basePath}?sendersReference={sendersReference}";
        HttpRequestMessage httpRequestMessage = new(HttpMethod.Get, uri);
        httpRequestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken(uniqueOrg, scope: "altinn:serviceowner/notifications.create"));

        // Act
        HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
        string resString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        NotificationOrderListExt actual = JsonSerializer.Deserialize<NotificationOrderListExt>(resString, JsonSerializerOptionsProvider.Options)!;

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, actual!.Count);
        Assert.Empty(actual.Orders);
    }

    [Fact]
    public async Task GetBySendersRef_SingleMatchInDb_ReturnsOk_SingleElementInlList()
    {
        // Arrange
        string sendersReference = $"{_sendersRefBase}-{Guid.NewGuid()}";
        NotificationOrder persistedOrder = await PostgreUtil.PopulateDBWithEmailOrder(sendersReference: sendersReference);

        HttpClient client = GetTestClient();

        string uri = $"{_basePath}?sendersReference={sendersReference}";
        HttpRequestMessage httpRequestMessage = new(HttpMethod.Get, uri);
        httpRequestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken("ttd", scope: "altinn:serviceowner/notifications.create"));

        // Act
        HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
        string resString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        NotificationOrderListExt actual = JsonSerializer.Deserialize<NotificationOrderListExt>(resString, JsonSerializerOptionsProvider.Options)!;

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, actual.Count);
        var actualOrder = Assert.Single(actual.Orders);
        Assert.Equal(persistedOrder.Id.ToString(), actualOrder.Id);
        Assert.Equal(sendersReference, actualOrder.SendersReference);
    }

    [Fact]
    public async Task GetBySendersRef_MultipleMatchInDb_ReturnsOk_MultipleElementInlList()
    {
        // Arrange
        string sendersReference = $"{_sendersRefBase}-{Guid.NewGuid()}";
        await PostgreUtil.PopulateDBWithEmailOrder(sendersReference: sendersReference);
        await PostgreUtil.PopulateDBWithEmailOrder(sendersReference: sendersReference);

        HttpClient client = GetTestClient();

        string uri = $"{_basePath}?sendersReference={sendersReference}";
        HttpRequestMessage httpRequestMessage = new(HttpMethod.Get, uri);
        httpRequestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", PrincipalUtil.GetOrgToken("ttd", scope: "altinn:serviceowner/notifications.create"));

        // Act
        HttpResponseMessage response = await client.SendAsync(httpRequestMessage, TestContext.Current.CancellationToken);
        string resString = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        NotificationOrderListExt actual = JsonSerializer.Deserialize<NotificationOrderListExt>(resString, JsonSerializerOptionsProvider.Options)!;

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, actual.Count);
        Assert.NotNull(actual.Orders[0]);
        Assert.DoesNotContain(actual.Orders, o => o.SendersReference != sendersReference);
        Assert.DoesNotContain(actual.Orders, o => o.Creator != "ttd");
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await PostgreUtil.DeleteOrdersByRefPrefix(_sendersRefBase);
    }

    private HttpClient GetTestClient()
    {
        _factory.ResetInstalledMocks();
        return _factory.SharedClient;
    }
}
