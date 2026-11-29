namespace HospitalCare.Application.Common.Interfaces;

public interface IPaymentRefundProcessor
{
    Task ProcessAsync(
        int paymentTransactionId,
        CancellationToken cancellationToken = default);

    Task ProcessDueAsync(CancellationToken cancellationToken = default);
}
