using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Monitorio;

internal sealed class MonitorioHostedService : IHostedService
{
    private readonly MonitorioClient _client;

    public MonitorioHostedService(
        MonitorioClient client,
        IHostEnvironment? hostEnvironment = null,
        MonitorioLogCategoryRules? categoryRules = null)
    {
        _client = client;
        _client.TrySetHostEnvironment(hostEnvironment?.EnvironmentName);
        _client.TrySetLogCategoryRules(categoryRules);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var flushed = await _client.FlushAsync(IngestTransport.DefaultFlushTimeout, cancellationToken).ConfigureAwait(false);
        if (!flushed)
        {
            _client.SkipExitFlush();
        }
    }
}
