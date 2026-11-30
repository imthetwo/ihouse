using ihouse.Data;
using ihouse.Models;
using ihouse.Models.Enums;
using ihouse.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ihouse.Controllers;

[Authorize(Roles = "Tenant")]
public class PayPalController : Controller
{
    private readonly ApplicationDbContext _context;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly PayPalService _paypal;
    private readonly ILogger<PayPalController> _logger;

    public PayPalController(
        ApplicationDbContext db,
        UserManager<ApplicationUser> users,
        PayPalService paypal,
        ILogger<PayPalController> logger)
    {
        _context = db;
        _userManager = users;
        _paypal = paypal;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Return(string? token)
    {
        var transaction = await GetOwnTransactionAsync(token);

        if (transaction == null)
            return NotFound();

        if (transaction.Status == PaymentTransactionStatus.Success)
        {
            TempData["Success"] = "Payment completed successfully.";

            return RedirectToAction(
                "Index",
                "TenantDashboard");
        }

        if (transaction.Status != PaymentTransactionStatus.Pending)
        {
            TempData["Error"] =
                "We couldn't continue your payment. Please contact your property manager.";

            return BackToCheckout(transaction.InvoiceId);
        }

        ViewBag.OrderId = transaction.OrderId;
        ViewBag.InvoiceId = transaction.InvoiceId;
        ViewBag.Amount = transaction.AmountUSD;

        return View();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Capture(string orderId)
    {
        await using var write = await _context.BeginWriteAsync(WriteTransaction.Invoices);
        var transaction = await GetOwnTransactionAsync(orderId);

        if (transaction == null)
            return NotFound();

        if (transaction.Status == PaymentTransactionStatus.Success)
        {
            TempData["Success"] = "Payment completed successfully.";

            return RedirectToAction(
                "Index",
                "TenantDashboard");
        }

        if (transaction.Status != PaymentTransactionStatus.Pending)
        {
            TempData["Error"] =
                "We couldn't verify your payment. Please contact your property manager.";

            return BackToCheckout(transaction.InvoiceId);
        }

        PayPalOrderDetails order;

        try
        {
            order = await _paypal.GetOrderAsync(orderId);

            if (!IsExpectedOrder(order, transaction))
            {
                _logger.LogError(
                    "PayPal order mismatch. Order={OrderId}, Invoice={InvoiceId}",
                    orderId,
                    transaction.InvoiceId);

                TempData["Error"] =
                    "We couldn't verify your payment. Please contact your property manager.";

                return BackToCheckout(transaction.InvoiceId);
            }

            if (order.Status == "CREATED" ||
                order.Status == "PAYER_ACTION_REQUIRED")
            {
                if (!string.IsNullOrWhiteSpace(order.ApprovalUrl))
                {
                    return Redirect(order.ApprovalUrl);
                }

                TempData["Error"] =
                    "Your payment is waiting for approval.";

                return BackToCheckout(transaction.InvoiceId);
            }

            if (order.Status == "APPROVED" && order.CaptureId == null && !order.IsCapturePending)
            {
                var remaining = await _context.Invoices.Where(i => i.Id == transaction.InvoiceId)
                    .Select(i => i.TotalAmount - (i.Payments.Sum(p => (decimal?)p.Amount) ?? 0m)).SingleAsync();
                if (remaining != transaction.AmountUSD || remaining <= 0)
                {
                    TempData["Error"] = "The invoice balance changed. Contact your property manager before paying again.";
                    return BackToCheckout(transaction.InvoiceId);
                }
                order = await _paypal.CaptureOrderAsync(order);
            }

            if (!IsExpectedOrder(order, transaction))
            {
                _logger.LogError(
                    "PayPal order changed after capture. Order={OrderId}",
                    orderId);

                TempData["Error"] =
                    "We couldn't verify your payment. Please contact your property manager.";

                return BackToCheckout(transaction.InvoiceId);
            }

            if (order.Status == "VOIDED" ||
                order.CaptureStatus == "DECLINED" ||
                order.CaptureStatus == "FAILED" ||
                order.CaptureStatus == "DENIED")
            {
                var failedTransaction = await _context.PaymentTransactions
                    .FirstOrDefaultAsync(t =>
                        t.Id == transaction.Id &&
                        t.OrderId == orderId &&
                        t.Status == PaymentTransactionStatus.Pending);

                if (failedTransaction != null)
                {
                    failedTransaction.Status = PaymentTransactionStatus.Failed;
                    await _context.SaveChangesAsync();
                    await write.CommitAsync();
                }

                TempData["Error"] = "Payment failed. Please try again.";
                return BackToCheckout(transaction.InvoiceId);
            }

            if (!order.IsCaptured)
            {
                _logger.LogWarning(
                    "PayPal capture not confirmed. Order={OrderId}, Status={Status}, CaptureStatus={CaptureStatus}, Reason={Reason}",
                    orderId,
                    order.Status,
                    order.CaptureStatus,
                    order.CapturePendingReason);

                if (order.IsCapturePending)
                {
                    if (order.CapturePendingReason == "PENDING_REVIEW")
                    {
                        TempData["Error"] = "PayPal is reviewing your payment. Your invoice will remain unpaid until the payment is confirmed. Please check its status later and do not pay again.";
                    }
                    else
                    {
                        TempData["Error"] = "PayPal is still processing your payment. Please check its status later and do not pay again.";
                    }
                }
                else
                {
                    TempData["Error"] = "Your payment could not be confirmed. Check its status before paying again.";
                }

                return BackToCheckout(transaction.InvoiceId);
            }

            if (order.CaptureCurrency != "USD" || order.CapturedAmount!.Value != transaction.AmountUSD)
            {
                _logger.LogError(
                    "PayPal amount mismatch. Order={OrderId}, Expected={Expected}, Actual={Actual}",
                    orderId,
                    transaction.AmountUSD,
                    order.CapturedAmount);

                TempData["Error"] =
                    "Your payment needs review. Please contact your property manager.";

                return BackToCheckout(transaction.InvoiceId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "PayPal verification failed. Order={OrderId}",
                orderId);

            TempData["Error"] =
                "Your payment could not be confirmed. Check its status before paying again.";

            return BackToCheckout(transaction.InvoiceId);
        }

        try
        {
            string captureId = order.CaptureId!;
            decimal amount = order.CapturedAmount!.Value;

            var current = await _context.PaymentTransactions
                .FirstOrDefaultAsync(t =>
                    t.Id == transaction.Id &&
                    t.OrderId == orderId &&
                    t.PaymentMethod == PaymentMethod.PayPal);

            if (current == null)
            {
                throw new InvalidOperationException(
                    "Payment transaction not found.");
            }

            if (current.Status != PaymentTransactionStatus.Pending &&
                current.Status != PaymentTransactionStatus.Success)
            {
                throw new InvalidOperationException(
                    "Payment transaction is not active.");
            }

            var invoice = await _context.Invoices
                .Include(i => i.Payments)
                .FirstOrDefaultAsync(i =>
                    i.Id == current.InvoiceId);

            if (invoice == null)
            {
                throw new InvalidOperationException(
                    "Invoice not found.");
            }

            var existingPayment = await _context.Payments
                .FirstOrDefaultAsync(p =>
                    p.PaymentMethod == PaymentMethod.PayPal &&
                    p.TransactionCode == captureId);

            decimal paid =
                invoice.Payments.Sum(p => p.Amount);

            if (existingPayment != null)
            {
                if (existingPayment.InvoiceId != invoice.Id ||
                    existingPayment.Amount != amount)
                {
                    throw new InvalidOperationException(
                        "PayPal capture conflicts with another payment.");
                }
            }
            else
            {
                if (current.Status == PaymentTransactionStatus.Success)
                {
                    throw new InvalidOperationException(
                        "Successful transaction has no matching payment.");
                }

                decimal remaining =
                    invoice.TotalAmount - paid;

                if (remaining < amount)
                {
                    throw new InvalidOperationException(
                        "Invoice balance changed after PayPal capture.");
                }

                _context.Payments.Add(new Payment
                {
                    InvoiceId = invoice.Id,
                    Amount = amount,
                    PaymentDate = DateTime.UtcNow,
                    PaymentMethod = PaymentMethod.PayPal,
                    TransactionCode = captureId
                });
                paid += amount;
            }

            current.Status = PaymentTransactionStatus.Success;
            if (current.CompletedAt == null)
            {
                current.CompletedAt = DateTime.UtcNow;
            }

            if (paid >= invoice.TotalAmount)
            {
                invoice.Status = InvoiceStatus.Paid;
            }
            else if (paid > 0)
            {
                invoice.Status = InvoiceStatus.PartiallyPaid;
            }
            else
            {
                invoice.Status = InvoiceStatus.Unpaid;
            }
            await _context.SaveChangesAsync();
            await write.CommitAsync();

            _logger.LogInformation(
                "PayPal payment recorded. Invoice={InvoiceId}, Capture={CaptureId}",
                transaction.InvoiceId,
                captureId);

            TempData["Success"] = "Payment completed successfully.";

            return RedirectToAction(
                "Index",
                "TenantDashboard");
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unable to record PayPal payment. Order={OrderId}",
                orderId);

            TempData["Error"] =
                "Your payment could not be confirmed. Check its status before paying again.";

            return BackToCheckout(transaction.InvoiceId);
        }
    }

    [HttpGet]
    public async Task<IActionResult> Cancel(string? token)
    {
        var transaction = await GetOwnTransactionAsync(token);
        if (transaction == null)
        {
            return NotFound();
        }
        return View(transaction);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ActionName("Cancel")]
    public async Task<IActionResult> CancelConfirmed(string token)
    {
        await using var write = await _context.BeginWriteAsync(WriteTransaction.Invoices);
        var transaction = await GetOwnTransactionAsync(token);
        if (transaction == null)
        {
            return NotFound();
        }
        if (transaction.Status != PaymentTransactionStatus.Pending)
            return BackToCheckout(transaction.InvoiceId);

        try
        {
            if (token.StartsWith(TenantPaymentsController.PayPalInitializationPrefix, StringComparison.Ordinal))
            {
                TempData["Error"] = "PayPal checkout is still being verified. Use Check Payment Status before cancelling.";
                return BackToCheckout(transaction.InvoiceId);
            }
            if (token.StartsWith("INIT-") && transaction.CreatedAt < DateTime.UtcNow.AddMinutes(-2))
            {
                var unfinishedRequest = await _context.PaymentTransactions
                    .FirstOrDefaultAsync(t => t.Id == transaction.Id);
                if (unfinishedRequest == null)
                {
                    return NotFound();
                }

                unfinishedRequest.Status = PaymentTransactionStatus.Expired;
                unfinishedRequest.CompletedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();
                await write.CommitAsync();
                return BackToCheckout(transaction.InvoiceId);
            }
            var order = await _paypal.GetOrderAsync(token);
            if (!IsExpectedOrder(order, transaction))
                throw new InvalidOperationException("PayPal order mismatch.");

            if (order.IsCapturePending)
            {
                if (order.CapturePendingReason == "PENDING_REVIEW")
                {
                    TempData["Error"] = "This checkout cannot be cancelled because PayPal is reviewing the payment. Check the transaction in PayPal, then use Check Payment Status here. Do not pay again.";
                }
                else
                {
                    TempData["Error"] = "This checkout cannot be cancelled because PayPal is already processing the payment. Use Check Payment Status later and do not pay again.";
                }
                return BackToCheckout(transaction.InvoiceId);
            }

            if (order.IsCaptured)
            {
                return RedirectToAction(nameof(Return), new { token });
            }
            if (order.Status is "APPROVED" or "COMPLETED" ||
                (order.CaptureId != null && !order.IsFailed))
            {
                TempData["Error"] = "This checkout has already been approved or processed by PayPal. Use Check Payment Status to verify the result before paying again.";
                return BackToCheckout(transaction.InvoiceId);
            }
            if (!order.IsFailed && order.Status is not ("CREATED" or "PAYER_ACTION_REQUIRED"))
            {
                TempData["Error"] = "Payment status is uncertain. Please check it before cancelling.";
                return BackToCheckout(transaction.InvoiceId);
            }

            var pendingRequest = await _context.PaymentTransactions
                .FirstOrDefaultAsync(t => t.Id == transaction.Id);
            if (pendingRequest == null)
            {
                return NotFound();
            }

            pendingRequest.Status = PaymentTransactionStatus.Cancelled;
            pendingRequest.CompletedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            await write.CommitAsync();
            TempData["Success"] = "Payment cancelled. You can now choose another payment method.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to verify cancellation for {OrderId}", token);
            TempData["Error"] = "We could not verify the payment. Please check its status before paying again.";
        }
        return BackToCheckout(transaction.InvoiceId);
    }

    private static bool IsExpectedOrder(
        PayPalOrderDetails order,
        PaymentTransaction transaction)
    {
        // Dung hoa don, dung loai tien va dung so tien da luu khi tao order.
        if (order.OrderId != transaction.OrderId || order.ReferenceId != $"IHOUSE-{transaction.InvoiceId}")
        {
            return false;
        }

        if (order.Currency != "USD")
        {
            return false;
        }

        if (order.OrderAmount != transaction.AmountUSD)
        {
            return false;
        }

        return true;
    }

    private RedirectToActionResult BackToCheckout(int invoiceId)
    {
        return RedirectToAction(
            "Checkout",
            "TenantPayments",
            new { id = invoiceId });
    }

    private async Task<PaymentTransaction?> GetOwnTransactionAsync(
        string? orderId)
    {
        if (string.IsNullOrWhiteSpace(orderId))
            return null;

        string? userId = _userManager.GetUserId(User);

        if (string.IsNullOrWhiteSpace(userId))
            return null;

        // Buoc 1: tim order PayPal do chinh tai khoan nay yeu cau.
        var transactions = _context.PaymentTransactions
            .AsNoTracking()
            .Where(t => t.OrderId == orderId &&
                t.PaymentMethod == PaymentMethod.PayPal &&
                t.RequestedByUserId == userId);

        // Buoc 2: hoa don phai thuoc hop dong cua nguoi thue nay.
        transactions = transactions.Where(t => _context.ContractTenants.Any(ct =>
            ct.ContractId == t.Invoice.ContractId &&
            ct.Tenant.ApplicationUserId == userId));

        return await transactions.FirstOrDefaultAsync();
    }
}
