using ihouse.Data;
using ihouse.Models;
using ihouse.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace ihouse.Services;

public static class InvoiceCalculator
{
    // ==========================================
    // FIND THE SERVICE RATES
    // ==========================================

    public static async Task<(
        Dictionary<ServiceType, decimal> Rates,
        string? Error)> ResolveRatesAsync(
            ApplicationDbContext db,
            Contract contract,
            DateOnly invoiceDate)
    {
        // Get active services attached to the contract.
        var contractServices = await db.ContractServices
            .AsNoTracking()
            .Where(service =>
                service.ContractId == contract.Id &&
                service.IsActive)
            .ToListAsync();

        // Each service type must have only one contract rate.
        bool hasDuplicateServices = contractServices
            .GroupBy(service => service.ServiceType)
            .Any(group => group.Count() > 1);

        if (hasDuplicateServices)
        {
            return (
                new Dictionary<ServiceType, decimal>(),
                "Select only one price for each service on this contract."
            );
        }

        // Contract rates take priority over room rates.
        var rates = contractServices.ToDictionary(
            service => service.ServiceType,
            service => service.UnitPrice
        );

        // Get service prices attached to the room.
        var roomPrices = await db.RoomServices
            .AsNoTracking()
            .Where(service =>
                service.RoomId == contract.RoomId &&
                service.IsActive)
            .Select(service => service.ServicePrice)
            .ToListAsync();

        var closingDay = new DateOnly(
            invoiceDate.Year,
            invoiceDate.Month,
            1
        );

        var priceGroups = roomPrices
            .GroupBy(price => price.ServiceType);

        foreach (var priceGroup in priceGroups)
        {
            ServiceType serviceType = priceGroup.Key;

            // The contract already provides this rate.
            if (rates.ContainsKey(serviceType))
            {
                continue;
            }

            DateOnly priceDate = invoiceDate;

            // Utilities normally use the rate effective
            // on the last day of the previous month.
            if (IsUtility(serviceType) &&
                contract.ContractStartDate < closingDay)
            {
                priceDate = closingDay.AddDays(-1);
            }

            var applicablePrices = priceGroup
                .Where(price =>
                    price.IsActive &&
                    price.EffectiveFrom <= priceDate &&
                    (
                        price.EffectiveTo == null ||
                        price.EffectiveTo >= priceDate
                    ))
                .ToList();

            if (applicablePrices.Count != 1)
            {
                string message =
                    $"Room {contract.RoomId}: expected one active " +
                    $"{serviceType} rate for {priceDate:dd/MM/yyyy}, " +
                    $"found {applicablePrices.Count}. " +
                    "Check the room service or set a contract rate.";

                return (rates, message);
            }

            decimal unitPrice = applicablePrices[0].Price;

            rates.Add(serviceType, unitPrice);
        }

        // Validate all selected rates.
        foreach (var rate in rates)
        {
            if (rate.Value < 0)
            {
                return (
                    rates,
                    $"The {rate.Key} rate cannot be negative."
                );
            }
        }

        return (rates, null);
    }

    // ==========================================
    // CHECK WHETHER A SERVICE USES METER READINGS
    // ==========================================

    private static bool IsUtility(ServiceType serviceType)
    {
        return serviceType == ServiceType.Electricity ||
               serviceType == ServiceType.Water;
    }

    // ==========================================
    // ADD SERVICE AND MAINTENANCE CHARGES
    // ==========================================

    public static async Task<string?> AddServicesAsync(
        ApplicationDbContext db,
        Contract contract,
        Invoice invoice)
    {
        // Step 1: Find the applicable service rates.
        var rateResult = await ResolveRatesAsync(
            db,
            contract,
            invoice.InvoiceDate
        );

        if (rateResult.Error != null)
        {
            return rateResult.Error;
        }

        var rates = rateResult.Rates;

        // Step 2: Calculate each service charge.
        foreach (var rate in rates)
        {
            ServiceType serviceType = rate.Key;
            decimal unitPrice = rate.Value;

            // Monthly services are charged once.
            decimal quantity = 1;
            string description = serviceType.ToString();

            if (IsUtility(serviceType))
            {
                // Bill the previous calendar month.
                var periodEnd = new DateOnly(
                    invoice.InvoiceDate.Year,
                    invoice.InvoiceDate.Month,
                    1
                );

                var periodStart = periodEnd.AddMonths(-1);

                // Do not bill usage before the contract started.
                if (periodStart < contract.ContractStartDate)
                {
                    periodStart = contract.ContractStartDate;
                }

                if (periodStart >= periodEnd)
                {
                    quantity = 0;
                    description =
                        "No usage period before the contract started";
                }
                else
                {
                    // Get the reading on the exact opening date.
                    var openingReading = await db.MeterReadings
                        .AsNoTracking()
                        .SingleOrDefaultAsync(reading =>
                            reading.RoomId == contract.RoomId &&
                            reading.ReadingDay == periodStart);

                    // Get the reading on the exact closing date.
                    var closingReading = await db.MeterReadings
                        .AsNoTracking()
                        .SingleOrDefaultAsync(reading =>
                            reading.RoomId == contract.RoomId &&
                            reading.ReadingDay == periodEnd);

                    if (openingReading == null ||
                        closingReading == null)
                    {
                        DateOnly missingDate;

                        if (openingReading == null)
                        {
                            missingDate = periodStart;
                        }
                        else
                        {
                            missingDate = periodEnd;
                        }

                        return
                            $"{serviceType}: missing meter reading " +
                            $"for room {contract.RoomId} " +
                            $"on {missingDate:dd/MM/yyyy}. " +
                            "The billing period requires readings on " +
                            $"{periodStart:dd/MM/yyyy} and " +
                            $"{periodEnd:dd/MM/yyyy}.";
                    }

                    // Select electricity or water readings.
                    decimal openingValue;
                    decimal closingValue;

                    if (serviceType == ServiceType.Electricity)
                    {
                        openingValue =
                            openingReading.ElectricityReading;

                        closingValue =
                            closingReading.ElectricityReading;
                    }
                    else
                    {
                        openingValue =
                            openingReading.WaterReading;

                        closingValue =
                            closingReading.WaterReading;
                    }

                    if (openingValue < 0 || closingValue < 0)
                    {
                        return
                            $"{serviceType}: meter readings for room " +
                            $"{contract.RoomId} cannot be negative.";
                    }

                    // Consumption = closing reading - opening reading.
                    quantity = closingValue - openingValue;

                    if (quantity < 0)
                    {
                        return
                            $"{serviceType}: the closing meter reading " +
                            "must not be lower than the opening reading " +
                            $"for room {contract.RoomId}.";
                    }

                    if (decimal.Round(quantity, 2) != quantity)
                    {
                        return
                            $"{serviceType}: readings for room " +
                            $"{contract.RoomId} produce usage with " +
                            "more than two decimal places. " +
                            "Check both meter readings before " +
                            "issuing the invoice.";
                    }

                    description =
                        $"{periodStart:dd/MM/yyyy} to " +
                        $"{periodEnd:dd/MM/yyyy}";
                }
            }

            // The two enums use matching service names.
            var itemType = Enum.Parse<InvoiceItemType>(
                serviceType.ToString()
            );

            decimal amount = CalculateAmount(
                quantity,
                unitPrice
            );

            var serviceItem = new InvoiceItem
            {
                ItemType = itemType,
                Description = description,
                Quantity = quantity,
                UnitPrice = unitPrice,
                Amount = amount
            };

            invoice.InvoiceItems.Add(serviceItem);
        }

        // ==========================================
        // ADD APPROVED MAINTENANCE CHARGES
        // ==========================================

        var tenantIds = await db.ContractTenants
            .Where(tenant =>
                tenant.ContractId == contract.Id)
            .Select(tenant => tenant.TenantId)
            .ToListAsync();

        var contractStartUtc = contract.ContractStartDate
            .ToDateTime(
                TimeOnly.MinValue,
                DateTimeKind.Utc
            );

        // Include maintenance completed on the invoice date.
        var dayAfterInvoiceUtc = invoice.InvoiceDate
            .AddDays(1)
            .ToDateTime(
                TimeOnly.MinValue,
                DateTimeKind.Utc
            );

        var maintenanceRequests = await db.MaintenanceRequests
            .Include(request => request.MaintenanceCosts)
            .Where(request =>
                request.RoomId == contract.RoomId &&
                tenantIds.Contains(request.TenantId) &&
                request.CreatedAt >= contractStartUtc &&
                request.CompletedAt < dayAfterInvoiceUtc &&
                request.Status == MaintenanceRqStatus.Completed &&
                request.ApprovalStatus ==
                    MaintenanceApprovalStatus.Approved &&
                request.BilledInvoiceId == null)
            .ToListAsync();

        foreach (var request in maintenanceRequests)
        {
            // Only include costs charged to the tenant.
            decimal maintenanceAmount = request.MaintenanceCosts
                .Where(cost => cost.ChargeToTenant)
                .Sum(cost => cost.Amount);

            if (maintenanceAmount <= 0)
            {
                continue;
            }

            var maintenanceItem = new InvoiceItem
            {
                ItemType = InvoiceItemType.Maintenance,
                Description = $"Maintenance request #{request.Id}",
                Quantity = 1,
                UnitPrice = maintenanceAmount,
                Amount = maintenanceAmount
            };

            invoice.InvoiceItems.Add(maintenanceItem);

            // Link the repair to this invoice to avoid billing it twice.
            request.BilledInvoice = invoice;
        }

        // ==========================================
        // CALCULATE THE INVOICE TOTAL
        // ==========================================

        // Includes rent already added by the controller.
        invoice.TotalAmount = invoice.InvoiceItems
            .Sum(item => item.Amount);

        // Null means there is no billing error.
        return null;
    }

    // ==========================================
    // CALCULATE AND ROUND A CHARGE
    // ==========================================

    public static decimal CalculateAmount(
        decimal quantity,
        decimal unitPrice)
    {
        if (quantity < 0 || unitPrice < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(quantity),
                "Quantity and price must not be negative."
            );
        }

        decimal amount = quantity * unitPrice;

        return decimal.Round(
            amount,
            2,
            MidpointRounding.AwayFromZero
        );
    }
}