using HospitalCare.Application.Common.Interfaces;
using HospitalCare.Application.Common.Models;
using HospitalCare.Domain.Entities;
using HospitalCare.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace HospitalCare.Infrastructure.Payments;

public sealed class PaymentRefundProcessor : IPaymentRefundProcessor
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReconciliationDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromHours(6);
    private const int MaximumBatchSize = 50;

    private readonly IUnitOfWork _unitOfWork;
    private readonly IPaymentGateway _paymentGateway;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PaymentRefundProcessor> _logger;

    public PaymentRefundProcessor(
        IUnitOfWork unitOfWork,
        IPaymentGateway paymentGateway,
        TimeProvider timeProvider,
        ILogger<PaymentRefundProcessor> logger)
    {
        _unitOfWork = unitOfWork;
        _paymentGateway = paymentGateway;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task ProcessDueAsync(
        CancellationToken cancellationToken = default)
    {
        var now = UtcNow;
        var duePayments = await _unitOfWork.PaymentTransactions.FindAsync(
            payment =>
                payment.Status == PaymentStatus.RefundPending &&
                (!payment.RefundNextAttemptAt.HasValue ||
                    payment.RefundNextAttemptAt <= now) &&
                (!payment.RefundLeaseUntil.HasValue ||
                    payment.RefundLeaseUntil <= now),
            withTracking: false,
            cancellationToken);

        foreach (var paymentTransactionId in duePayments
                     .Select(payment => payment.Id)
                     .Take(MaximumBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ProcessAsync(paymentTransactionId, cancellationToken);
        }
    }

    public async Task ProcessAsync(
        int paymentTransactionId,
        CancellationToken cancellationToken = default)
    {
        var workItem = await TryClaimAsync(
            paymentTransactionId,
            cancellationToken);
        if (workItem is null)
        {
            return;
        }

        try
        {
            var providerStatus = await _paymentGateway.GetRefundStatusAsync(
                workItem.RefundRequest,
                cancellationToken);
            if (providerStatus.State == PaymentRefundProviderState.Refunded ||
                providerStatus.RefundedAmountCents >= ToCents(workItem.RefundRequest.Amount))
            {
                await MarkRefundedAsync(paymentTransactionId);
                return;
            }

            if (providerStatus.State != PaymentRefundProviderState.NotRefunded)
            {
                await DeferAsync(
                    paymentTransactionId,
                    providerStatus.State.ToString(),
                    ReconciliationDelay);
                return;
            }

            var remainingCents =
                ToCents(workItem.RefundRequest.Amount) -
                providerStatus.RefundedAmountCents;
            if (remainingCents <= 0)
            {
                await MarkRefundedAsync(paymentTransactionId);
                return;
            }

            var attemptCount = await MarkSubmissionStartedAsync(
                paymentTransactionId,
                cancellationToken);
            if (attemptCount is null)
            {
                return;
            }

            var submission = await _paymentGateway.RefundAsync(
                workItem.RefundRequest with
                {
                    Amount = remainingCents / 100m
                },
                cancellationToken);

            if (submission == PaymentRefundSubmissionState.Succeeded)
            {
                await MarkRefundedAsync(paymentTransactionId);
                return;
            }

            var delay = submission == PaymentRefundSubmissionState.Failed
                ? GetRetryDelay(attemptCount.Value)
                : ReconciliationDelay;
            await DeferAsync(
                paymentTransactionId,
                submission.ToString(),
                delay);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Keep the lease until it expires; the next worker reconciles with the provider
            // before deciding whether another refund request is safe.
        }
        catch (Exception exception)
        {
            var attemptCount = await GetAttemptCountAsync(paymentTransactionId);
            _logger.LogWarning(
                "Refund processing for payment {PaymentTransactionId} was deferred ({ExceptionType}).",
                paymentTransactionId,
                exception.GetType().Name);
            await DeferAsync(
                paymentTransactionId,
                exception.GetType().Name,
                GetRetryDelay(attemptCount));
        }
    }

    private async Task<RefundWorkItem?> TryClaimAsync(
        int paymentTransactionId,
        CancellationToken cancellationToken)
    {
        var now = UtcNow;
        return await _unitOfWork.ExecuteSerializableTransactionAsync(
            async token =>
            {
                var transactions = await _unitOfWork.PaymentTransactions.FindAsync(
                    payment =>
                        payment.Id == paymentTransactionId &&
                        payment.Status == PaymentStatus.RefundPending,
                    withTracking: true,
                    token);
                var transaction = transactions.SingleOrDefault();
                if (transaction is null ||
                    (transaction.RefundNextAttemptAt.HasValue &&
                        transaction.RefundNextAttemptAt.Value > now) ||
                    (transaction.RefundLeaseUntil.HasValue &&
                        transaction.RefundLeaseUntil.Value > now))
                {
                    return null;
                }

                transaction.RefundLeaseUntil = now.Add(LeaseDuration);
                transaction.RefundLastError = null;
                await _unitOfWork.SaveChangesAsync(token);

                return new RefundWorkItem(
                    new PaymentRefundRequest(
                        transaction.Id,
                        transaction.GatewayReference ?? string.Empty,
                        transaction.Amount,
                        "EGP",
                        transaction.ProviderTransactionId));
            },
            cancellationToken);
    }

    private async Task<int?> MarkSubmissionStartedAsync(
        int paymentTransactionId,
        CancellationToken cancellationToken)
    {
        var transactions = await _unitOfWork.PaymentTransactions.FindAsync(
            payment =>
                payment.Id == paymentTransactionId &&
                payment.Status == PaymentStatus.RefundPending,
            withTracking: true,
            cancellationToken);
        var transaction = transactions.SingleOrDefault();
        if (transaction is null)
        {
            return null;
        }

        transaction.RefundAttemptCount++;
        transaction.RefundNextAttemptAt = UtcNow.Add(LeaseDuration);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return transaction.RefundAttemptCount;
    }

    private async Task MarkRefundedAsync(int paymentTransactionId)
    {
        var transactions = await _unitOfWork.PaymentTransactions.FindAsync(
            payment =>
                payment.Id == paymentTransactionId &&
                payment.Status == PaymentStatus.RefundPending,
            withTracking: true,
            CancellationToken.None);
        var transaction = transactions.SingleOrDefault();
        if (transaction is null)
        {
            return;
        }

        transaction.Status = PaymentStatus.Refunded;
        transaction.RefundNextAttemptAt = null;
        transaction.RefundLeaseUntil = null;
        transaction.RefundLastError = null;
        await _unitOfWork.SaveChangesAsync(CancellationToken.None);
    }

    private async Task DeferAsync(
        int paymentTransactionId,
        string error,
        TimeSpan delay)
    {
        var transactions = await _unitOfWork.PaymentTransactions.FindAsync(
            payment =>
                payment.Id == paymentTransactionId &&
                payment.Status == PaymentStatus.RefundPending,
            withTracking: true,
            CancellationToken.None);
        var transaction = transactions.SingleOrDefault();
        if (transaction is null)
        {
            return;
        }

        transaction.RefundNextAttemptAt = UtcNow.Add(delay);
        transaction.RefundLeaseUntil = null;
        transaction.RefundLastError = error.Length <= 200
            ? error
            : error[..200];
        await _unitOfWork.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation(
            "Refund recovery for payment {PaymentTransactionId} will run again after {RetryDelay}.",
            paymentTransactionId,
            delay);
    }

    private async Task<int> GetAttemptCountAsync(int paymentTransactionId)
    {
        var transactions = await _unitOfWork.PaymentTransactions.FindAsync(
            payment => payment.Id == paymentTransactionId,
            withTracking: false,
            CancellationToken.None);
        return transactions.SingleOrDefault()?.RefundAttemptCount ?? 0;
    }

    private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    private static int ToCents(decimal amount) =>
        decimal.ToInt32(amount * 100m);

    private static TimeSpan GetRetryDelay(int attemptCount)
    {
        var exponent = Math.Clamp(attemptCount - 1, 0, 15);
        var minutes = Math.Min(
            Math.Pow(2, exponent),
            MaximumRetryDelay.TotalMinutes);
        return TimeSpan.FromMinutes(minutes);
    }

    private sealed record RefundWorkItem(
        PaymentRefundRequest RefundRequest);
}
