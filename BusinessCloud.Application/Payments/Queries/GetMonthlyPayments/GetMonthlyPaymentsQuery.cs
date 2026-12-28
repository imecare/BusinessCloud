using MediatR;

namespace BusinessCloud.Application.Payments.Queries.GetMonthlyPayments;

public sealed record GetMonthlyPaymentsQuery(int Year, int Month) : IRequest<List<MonthlyPaymentDto>>;

/// <param name="CustomerBalance">Saldo pendiente actual del cliente, sumando todas sus ventas.</param>
public sealed record MonthlyPaymentDto(
    int Id,
    int SaleId,
    int CustomerId,
    string CustomerName,
    string SellerName,
    string ProductDescription,
    decimal SaleTotal,
    decimal Amount,
    DateTime PaymentDate,
    string PaymentMethod,
    string Reference,
    decimal CustomerBalance);
