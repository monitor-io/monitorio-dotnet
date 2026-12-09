using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Cronitor;

internal sealed class CronitorHostedService : IHostedService
{
    private readonly CronitorClient _client;

    public CronitorHostedService(CronitorClient client) => _client = client;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) =>
        _client.FlushAsync(IngestTransport.DefaultFlushTimeout, cancellationToken);
}
