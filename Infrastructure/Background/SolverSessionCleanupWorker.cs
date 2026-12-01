using System;
using System.Threading;
using System.Threading.Tasks;
using JacRed.Infrastructure.Logging;
using JacRed.Infrastructure.Networking;
using Microsoft.Extensions.Hosting;

namespace JacRed.Infrastructure.Background
{
    public sealed class SolverSessionCleanupWorker : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await CloudflareClearance.CloseLeftoversAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                JacRedLog.Error(JacRedLogCategories.Host, $"FlareSolverr: остатки сессий не убраны: {ex.Message}");
            }
        }
    }
}
