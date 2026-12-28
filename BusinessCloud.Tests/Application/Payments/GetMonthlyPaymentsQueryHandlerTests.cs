using BusinessCloud.Application.Payments.Queries.GetMonthlyPayments;
using BusinessCloud.Domain.Payments.Entities;
using BusinessCloud.Tests.TestSupport;
using Xunit;

namespace BusinessCloud.Tests.Application.Payments;

public sealed class GetMonthlyPaymentsQueryHandlerTests
{
    private const string TenantId = PaymentsContextFactory.TenantId;

    [Fact]
    public async Task Handle_DevuelveAbonosDelMesEnOrden_ConSaldoTotalDelCliente()
    {
        await using var context = PaymentsContextFactory.Create();
        context.Customers.Add(new Customer { Id = 1, TenantId = TenantId, Name = "Ana", LastName = "López" });
        context.Sales.AddRange(
            new Sale { Id = 1, TenantId = TenantId, CustomerId = 1, TotalAmount = 500m, ProductDescription = "Bolsa" },
            new Sale { Id = 2, TenantId = TenantId, CustomerId = 1, TotalAmount = 300m },
            new Sale { Id = 3, TenantId = TenantId, CustomerId = 1, TotalAmount = 90m, IsCashSale = true, IsPaid = true });
        context.Payments.AddRange(
            Abono(1, saleId: 1, 100m, new DateTime(2026, 11, 1)),
            Abono(2, saleId: 1, 50m, new DateTime(2026, 11, 30, 23, 0, 0)),
            Abono(3, saleId: 2, 70m, new DateTime(2026, 12, 1)),
            Abono(4, saleId: 2, 30m, new DateTime(2025, 11, 15)),
            Abono(5, saleId: 3, 90m, new DateTime(2026, 11, 10)),
            new Payment
            {
                Id = 6, TenantId = TenantId, SaleId = 1, Amount = 500m,
                PaymentTypeId = 1, PaymentDate = new DateTime(2026, 11, 1)
            });
        await context.SaveChangesAsync();

        var result = await new GetMonthlyPaymentsQueryHandler(context)
            .Handle(new GetMonthlyPaymentsQuery(2026, 11), CancellationToken.None);

        Assert.Equal([2, 1], result.Select(p => p.Id));
        Assert.All(result, p => Assert.Equal(550m, p.CustomerBalance));
        Assert.Equal("Ana López", result[0].CustomerName);
        Assert.Equal("Bolsa", result[0].ProductDescription);
    }

    private static Payment Abono(int id, int saleId, decimal amount, DateTime date) => new()
    {
        Id = id, TenantId = TenantId, SaleId = saleId, Amount = amount, PaymentTypeId = 2, PaymentDate = date
    };
}
