namespace HospitalCare.Application.Common.Models;

public enum PaymentRefundProviderState
{
    Unknown,
    NotRefunded,
    Pending,
    Refunded
}

public sealed record PaymentRefundProviderStatus(
    PaymentRefundProviderState State,
    long RefundedAmountCents = 0);

public enum PaymentRefundSubmissionState
{
    Unknown,
    Failed,
    Pending,
    Succeeded
}
