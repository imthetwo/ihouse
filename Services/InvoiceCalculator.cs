using ihouse.Data;
using ihouse.Models;
using ihouse.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace ihouse.Services;

public static class InvoiceCalculator
{
    public static async Task<(Dictionary<ServiceType, decimal> Rates, string? Error)> ResolveRatesAsync(
        ApplicationDbContext db, Contract contract, DateOnly invoiceDate)
    {
        var services = await db.ContractServices.AsNoTracking().Where(s => s.ContractId == contract.Id && s.IsActive).ToListAsync();
        if (services.GroupBy(s => s.ServiceType).Any(g => g.Count() > 1))
            return (new(), "Select only one price for each service on this contract.");

        var rates = services.ToDictionary(s => s.ServiceType, s => s.UnitPrice);
        var prices = await db.RoomServices.AsNoTracking().Where(s => s.RoomId == contract.RoomId && s.IsActive)
            .Select(s => s.ServicePrice).ToListAsync();
        var closingDay = new DateOnly(invoiceDate.Year, invoiceDate.Month, 1);
        foreach (var group in prices.GroupBy(p => p.ServiceType))
        {
            if (rates.ContainsKey(group.Key)) continue;
            var priceDay = IsUtility(group.Key) && contract.ContractStartDate < closingDay
                ? closingDay.AddDays(-1) : invoiceDate;
            var applicable = group.Where(p => p.IsActive && p.EffectiveFrom <= priceDay &&
                (p.EffectiveTo == null || p.EffectiveTo >= priceDay)).ToList();
            if (applicable.Count != 1)
                return (rates, $"Room {contract.RoomId}: expected one active {group.Key} rate for {priceDay:dd/MM/yyyy}, found {applicable.Count}. Check the room service or set a contract rate.");
            rates.Add(group.Key, applicable[0].Price);
        }
        foreach (var rate in rates)
            if (rate.Value < 0)
                return (rates, $"The {rate.Key} rate cannot be negative.");

        return (rates, null);
    }

    private static bool IsUtility(ServiceType service) => service is ServiceType.Electricity or ServiceType.Water;

    public static async Task<string?> AddServicesAsync(ApplicationDbContext db, Contract contract, Invoice invoice)
    {
        var (rates, error) = await ResolveRatesAsync(db, contract, invoice.InvoiceDate);
        if (error != null) return error;

        foreach (var rate in rates)
        {
            decimal quantity = 1;
            string description = rate.Key.ToString();
            if (IsUtility(rate.Key))
            {
                // Bill the previous calendar month, or from check-in for a new contract.
                var end = new DateOnly(invoice.InvoiceDate.Year, invoice.InvoiceDate.Month, 1);
                var start = end.AddMonths(-1);
                if (start < contract.ContractStartDate) start = contract.ContractStartDate;
                if (start >= end)
                {
                    quantity = 0;
                    description = "No usage period before the contract started";
                }
                else
                {
                    var first = await db.MeterReadings.AsNoTracking().SingleOrDefaultAsync(r => r.RoomId == contract.RoomId && r.ReadingDay == start);
                    var last = await db.MeterReadings.AsNoTracking().SingleOrDefaultAsync(r => r.RoomId == contract.RoomId && r.ReadingDay == end);
                    if (first == null || last == null)
                        return $"{rate.Key}: missing meter reading for room {contract.RoomId} on {(first == null ? start : end):dd/MM/yyyy}. The billing period requires readings on {start:dd/MM/yyyy} and {end:dd/MM/yyyy}.";
                    var opening = rate.Key == ServiceType.Electricity ? first.ElectricityReading : first.WaterReading;
                    var closing = rate.Key == ServiceType.Electricity ? last.ElectricityReading : last.WaterReading;
                    if (opening < 0 || closing < 0)
                        return $"{rate.Key}: meter readings for room {contract.RoomId} cannot be negative.";
                    quantity = closing - opening;
                    if (quantity < 0) return $"{rate.Key}: the closing meter reading must not be lower than the opening reading for room {contract.RoomId}.";
                    if (decimal.Round(quantity, 2) != quantity)
                        return $"{rate.Key}: readings for room {contract.RoomId} produce usage with more than two decimal places. Check both meter readings before issuing the invoice.";
                    description = $"{start:dd/MM/yyyy} to {end:dd/MM/yyyy}";
                }
            }
            var itemType = Enum.Parse<InvoiceItemType>(rate.Key.ToString());
            invoice.InvoiceItems.Add(new InvoiceItem
            {
                ItemType = itemType, Description = description,
                Quantity = quantity, UnitPrice = rate.Value,
                Amount = CalculateAmount(quantity, rate.Value)
            });
        }
        var tenants = await db.ContractTenants.Where(t => t.ContractId == contract.Id)
            .Select(t => t.TenantId).ToListAsync();
        var startDate = contract.ContractStartDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var throughDate = invoice.InvoiceDate.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var repairs = await db.MaintenanceRequests.Include(r => r.MaintenanceCosts)
            .Where(r => r.RoomId == contract.RoomId && tenants.Contains(r.TenantId) &&
                r.CreatedAt >= startDate && r.CompletedAt < throughDate &&
                r.Status == MaintenanceRqStatus.Completed &&
                r.ApprovalStatus == MaintenanceApprovalStatus.Approved && r.BilledInvoiceId == null)
            .ToListAsync();
        foreach (var repair in repairs)
        {
            decimal amount = repair.MaintenanceCosts.Where(c => c.ChargeToTenant).Sum(c => c.Amount);
            if (amount <= 0) continue;
            invoice.InvoiceItems.Add(new InvoiceItem
            {
                ItemType = InvoiceItemType.Maintenance, Description = $"Maintenance request #{repair.Id}",
                Quantity = 1, UnitPrice = amount, Amount = amount
            });
            repair.BilledInvoice = invoice;
        }
        invoice.TotalAmount = invoice.InvoiceItems.Sum(i => i.Amount);
        return null;
    }

    public static decimal CalculateAmount(decimal quantity, decimal unitPrice)
    {
        if (quantity < 0 || unitPrice < 0)
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity and price must not be negative.");
        return decimal.Round(quantity * unitPrice, 2, MidpointRounding.AwayFromZero);
    }
}
