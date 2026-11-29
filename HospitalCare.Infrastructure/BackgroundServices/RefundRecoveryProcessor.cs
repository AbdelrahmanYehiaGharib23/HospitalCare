using HospitalCare.Application.Common.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HospitalCare.Infrastructure.BackgroundServices;

public sealed class RefundRecoveryProcessor : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<RefundRecoveryProcessor> _logger;

    public RefundRecoveryProcessor(
        IServiceScopeFactory scopeFactory,
        ILogger<RefundRecoveryProcessor> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await ProcessDueRefundsAsync(stoppingToken);
                await Task.Delay(PollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ProcessDueRefundsAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var refundProcessor = scope.ServiceProvider
                .GetRequiredService<IPaymentRefundProcessor>();
            await refundProcessor.ProcessDueAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                "Refund recovery cycle failed with {ExceptionType}.",
                exception.GetType().Name);
        }
    }
}
