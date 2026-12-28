using BusinessCloud.Application.Common.Interfaces;
using BusinessCloud.Application.Payments.Queries.GetCustomerDebts;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BusinessCloud.Application.Payments.Queries.GetMonthlyPayments;

public sealed class GetMonthlyPaymentsQueryHandler(IPaymentsDbContext db)
    : IRequestHandler<GetMonthlyPaymentsQuery, List<MonthlyPaymentDto>>
{
    public async Task<List<MonthlyPaymentDto>> Handle(
        GetMonthlyPaymentsQuery request,
        CancellationToken cancellationToken)
    {
        var from = new DateTime(request.Year, request.Month, 1);
        var to = from.AddMonths(1);

        // El cobro de una venta de contado no se considera abono.
        var payments = await db.Payments
            .AsNoTracking()
            .Where(p => p.PaymentTypeId == 2 && !p.Sale.IsCashSale &&
                p.PaymentDate >= from && p.PaymentDate < to)
            .OrderByDescending(p => p.PaymentDate)
            .ThenByDescending(p => p.Date)
            .ThenByDescending(p => p.Id)
            .Select(p => new
            {
                p.Id,
                p.SaleId,
                p.Sale.CustomerId,
                CustomerName = p.Sale.Customer.Name + " " + p.Sale.Customer.LastName,
                SellerName = p.Sale.Seller != null
                    ? p.Sale.Seller.Name + " " + p.Sale.Seller.LastName : string.Empty,
                p.Sale.ProductDescription,
                SaleTotal = p.Sale.TotalAmount,
                p.Amount,
                p.PaymentDate,
                p.PaymentMethod,
                p.Reference
            })
            .ToListAsync(cancellationToken);

        var customerIds = payments.Select(p => p.CustomerId).Distinct().ToList();
        var pendingSales = await ActiveDebtSales.Query(db)
            .Where(sale => customerIds.Contains(sale.CustomerId))
            .Select(sale => new
            {
                sale.CustomerId,
                Debt = sale.TotalAmount - sale.Payment
                    .Where(payment => payment.PaymentTypeId == 2)
                    .Sum(payment => payment.Amount)
            })
            .ToListAsync(cancellationToken);
        var balances = pendingSales
            .GroupBy(sale => sale.CustomerId)
            .ToDictionary(group => group.Key, group => group.Sum(sale => sale.Debt));

        return payments
            .Select(p => new MonthlyPaymentDto(
                p.Id,
                p.SaleId,
                p.CustomerId,
                p.CustomerName.Trim(),
                p.SellerName.Trim(),
                p.ProductDescription,
                p.SaleTotal,
                p.Amount,
                p.PaymentDate,
                p.PaymentMethod,
                p.Reference,
                balances.GetValueOrDefault(p.CustomerId)))
            .ToList();
    }
}
