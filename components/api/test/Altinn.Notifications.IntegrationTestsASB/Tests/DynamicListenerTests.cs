using System.Globalization;

using Altinn.Notifications.Core.Configuration;
using Altinn.Notifications.Core.Enums;
using Altinn.Notifications.Core.Models.Notification;
using Altinn.Notifications.Core.Services.Interfaces;
using Altinn.Notifications.Integrations.Wolverine;
using Altinn.Notifications.IntegrationTestsASB.Infrastructure;
using Altinn.Notifications.Shared.Commands;
using Altinn.Notifications.Shared.TestInfrastructure.Utils;

using Azure.Messaging.ServiceBus;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Moq;

using Npgsql;

using Wolverine.Runtime;
using Wolverine.Transports;

using Xunit;

namespace Altinn.Notifications.IntegrationTestsASB.Tests;

[Collection(nameof(IntegrationTestContainersCollection))]
public class DynamicListenerTests(IntegrationTestApiAsbContainersFixture fixture)
{
    [Fact]
    public async Task DatabaseOverride_PausesResumesAndScalesActualListener()
    {
        var services = fixture.WebHost.Host.Services;
        var controller = services.GetServices<IHostedService>().OfType<WolverineListenerConfigurationService>().Single();
        var dynamicConfig = services.GetRequiredService<IDynamicConfigService>();
        var runtime = services.GetRequiredService<IWolverineRuntime>();
        string queue = fixture.WebHost.WolverineSettings!.SmsSendResultQueueName;
        var uri = new Uri($"asb://queue/{Uri.EscapeDataString(queue)}");
        var listener = Assert.IsType<ListeningAgent>(runtime.Endpoints.FindListeningAgent(uri));
        const string key = "WolverineSettings:SmsSendResultListenerCount";
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using var dataSource = NpgsqlDataSource.Create(fixture.PostgresConnectionString);
        var handled = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var smsService = new Mock<ISmsNotificationService>();
        smsService.Setup(x => x.UpdateSendStatus(It.IsAny<SmsSendOperationResult>()))
            .Callback<SmsSendOperationResult>(result => handled.TrySetResult(result.NotificationId))
            .Returns(Task.CompletedTask);
        fixture.ResetInstalledMocks();
        fixture.InstallService(smsService.Object);
        await fixture.DrainQueueAsync(queue);

        try
        {
            await SetOverrideAsync("0", cancellationToken);
            await controller.RefreshAsync(cancellationToken);
            Assert.Equal(ListeningStatus.Paused, listener.Status);

            var notificationId = Guid.NewGuid();
            await fixture.WebHost.SendToQueueAsync(queue, new SmsSendResultCommand
            {
                NotificationId = notificationId,
                GatewayReference = Guid.NewGuid().ToString(),
                SendResult = SmsNotificationResultType.Delivered.ToString()
            });
            await using var client = new ServiceBusClient(fixture.ServiceBusConnectionString);
            await using var receiver = client.CreateReceiver(queue);
            Assert.True(await WaitForUtils.WaitForAsync(async () => await receiver.PeekMessageAsync(cancellationToken: cancellationToken) != null, 20, 200, cancellationToken));
            Assert.False(handled.Task.IsCompleted);

            var (_, podCount) = await dynamicConfig.GetDynamicConfig(new NotificationConfig(), TimeSpan.FromMinutes(1), cancellationToken);
            await SetOverrideAsync((podCount * 2).ToString(CultureInfo.InvariantCulture), cancellationToken);
            await controller.RefreshAsync(cancellationToken);
            Assert.Equal(ListeningStatus.Accepting, listener.Status);
            Assert.Equal(2, listener.Endpoint.ListenerCount);
            Assert.IsType<ParallelListener>(listener.Listener);
            Assert.Equal(notificationId, await handled.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken));
        }
        finally
        {
            await using var delete = dataSource.CreateCommand("DELETE FROM notifications.config WHERE key = @key");
            delete.Parameters.AddWithValue("key", key);
            await delete.ExecuteNonQueryAsync(CancellationToken.None);
            await controller.RefreshAsync(CancellationToken.None);
            fixture.ResetInstalledMocks();
        }

        async Task SetOverrideAsync(string value, CancellationToken token)
        {
            await using var command = dataSource.CreateCommand("INSERT INTO notifications.config (key, value) VALUES (@key, @value) ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value");
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("value", value);
            await command.ExecuteNonQueryAsync(token);
        }
    }
}
