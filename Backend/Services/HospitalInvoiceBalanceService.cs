using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Data;
using AuthDemo.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AuthDemo.Services;

/// <summary>
/// Single authoritative financial calculator for hospital invoice balances,
/// net allocated payments, valid outstanding gateway reservations, and available
/// unreserved collectible balances.
/// </summary>
public sealed class HospitalInvoiceBalanceService
{
    public sealed record InvoiceBalanceSummary(
        decimal PaidTransactions,
        decimal ProcessedRefunds,
        decimal LostDisputes,
        decimal AlreadyPaid,
        decimal Outstanding,
        decimal OrderReserved,
        decimal LegacyQrReserved,
        decimal LinkReserved,
        decimal TotalReserved,
        decimal Available,
        bool HasUnreconciledReservations = false)
    {
        public bool IsSettled => Outstanding <= 0m;
    }

    private readonly AppDbContext _db;

    public HospitalInvoiceBalanceService(AppDbContext db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    private static decimal RoundMoney(decimal value) =>
        decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    public async Task<(InvoiceBalanceSummary? Balance, IActionResult? Error)> CalculateAsync(
        int hospitalId,
        Billing bill,
        bool failOnOpenDisputes = false,
        CancellationToken ct = default)
    {
        if (hospitalId <= 0 || bill == null || bill.HospitalId != hospitalId)
            return (null, new ForbidResult());

        var paidRows = await _db.BillingPaymentTransactions
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.BillingId == bill.Id && x.Status == "Paid")
            .Select(x => x.Amount)
            .ToListAsync(ct);

        var refundRows = await _db.HospitalPaymentRefunds
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.BillingId == bill.Id &&
                (x.Status == "processed" || x.Status == "SUCCESS"))
            .Select(x => x.Amount)
            .ToListAsync(ct);

        var disputeRows = await _db.HospitalPaymentDisputes
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.Transaction.BillingId == bill.Id)
            .Select(x => new { x.Status, x.Amount })
            .ToListAsync(ct);

        var paid = RoundMoney(paidRows.Sum());
        var refunded = RoundMoney(refundRows.Sum());
        var lostDisputes = RoundMoney(disputeRows.Where(x => x.Status == "Lost").Sum(x => x.Amount));

        if (failOnOpenDisputes && disputeRows.Any(x => x.Status != "Won"))
        {
            return (null, new ConflictObjectResult(new
            {
                code = "INVOICE_HAS_OPEN_DISPUTE",
                message = "Invoice has a dispute requiring review."
            }));
        }

        if (paid < 0m || refunded < 0m || lostDisputes < 0m || refunded + lostDisputes > paid)
        {
            return (null, new ConflictObjectResult(new
            {
                code = "LEDGER_RECONCILIATION_REQUIRED",
                message = "Invoice ledger requires reconciliation."
            }));
        }

        var alreadyPaid = Math.Max(0m, RoundMoney(paid - refunded - lostDisputes));
        var outstanding = Math.Max(0m, RoundMoney(bill.TotalAmount - alreadyPaid));

        var openOrders = await _db.HospitalPaymentOrders
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.BillingId == bill.Id &&
                x.Status != "Captured" && x.Status != "Cancelled")
            .Select(x => new { x.Id, x.Amount })
            .ToListAsync(ct);

        if (openOrders.Any(x => x.Amount <= 0m))
        {
            return (null, new ConflictObjectResult(new
            {
                code = "ORDER_RESERVATION_RECONCILIATION_REQUIRED",
                message = "Invalid payment order reservation requires reconciliation."
            }));
        }

        var orderReserved = RoundMoney(openOrders.Sum(x => x.Amount));

        var legacyQrs = await _db.HospitalPaymentQrs
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.BillingId == bill.Id &&
                (x.Status == "Active" || x.Status == "Creating" || x.Status == "ReviewRequired"))
            .Select(x => x.Amount)
            .ToListAsync(ct);

        if (legacyQrs.Any(x => x <= 0m))
        {
            return (null, new ConflictObjectResult(new
            {
                code = "QR_RESERVATION_RECONCILIATION_REQUIRED",
                message = "Invalid QR reservation requires reconciliation."
            }));
        }

        var legacyQrReserved = RoundMoney(legacyQrs.Sum());

        var activeLinks = await HospitalPaymentLink
            .ActiveCashfreeReservations(_db.HospitalPaymentLinks, hospitalId, bill.Id)
            .Select(x => new
            {
                x.Id,
                x.Status,
                x.Amount,
                x.PaidAmount,
                x.Currency,
                x.GatewayStatus,
                x.ReconciledAtUtc,
                x.ExpiresAtUtc,
                x.GatewayExpiresAtUtc
            })
            .ToListAsync(ct);

        if (activeLinks.Any(x =>
                x.Amount == null ||
                x.Amount <= 0m ||
                x.Currency != "INR" ||
                (x.PaidAmount.HasValue && (x.PaidAmount.Value < 0m || x.PaidAmount.Value > x.Amount.Value))))
        {
            return (null, new ConflictObjectResult(new
            {
                code = "PAYMENT_LINK_RECONCILIATION_REQUIRED",
                message = "Payment link reservation requires reconciliation."
            }));
        }

        // Verify partial-paid links have valid allocated ledger transactions for the paid portion.
        var partiallyPaidLinks = activeLinks
            .Where(x => x.Status == HospitalPaymentLink.StatusPartiallyPaid || (x.PaidAmount ?? 0m) > 0m)
            .ToList();
        if (partiallyPaidLinks.Count > 0)
        {
            var totalPartialLinkPaid = RoundMoney(partiallyPaidLinks.Sum(x => x.PaidAmount ?? 0m));
            if (totalPartialLinkPaid > paid)
            {
                return (null, new ConflictObjectResult(new
                {
                    code = "PARTIAL_LINK_LEDGER_RECONCILIATION_REQUIRED",
                    message = "Partially paid payment link requires ledger reconciliation."
                }));
            }
        }

        var linkReserved = RoundMoney(activeLinks.Sum(x =>
            Math.Max(0m, RoundMoney(x.Amount!.Value - (x.PaidAmount ?? 0m)))));

        // Do not release a Paid order reservation unless its capture & ledger entries are intact.
        if (await _db.HospitalPaymentOrders.AsNoTracking().AnyAsync(x =>
                x.HospitalId == hospitalId && x.BillingId == bill.Id && x.Status == "Captured" &&
                !_db.HospitalPaymentTransactions.Any(t =>
                    t.HospitalId == hospitalId && t.BillingId == bill.Id &&
                    t.HospitalPaymentOrderId == x.Id && t.GatewayPaymentId == x.GatewayPaymentId &&
                    t.Status == "Captured" && t.Amount == x.Amount &&
                    _db.BillingPaymentTransactions.Any(l =>
                        l.Id == t.BillingPaymentTransactionId &&
                        l.HospitalId == hospitalId && l.BillingId == bill.Id &&
                        l.Status == "Paid" && l.Amount == t.Amount &&
                        l.ReferenceNumber == t.GatewayPaymentId)), ct))
        {
            return (null, new ConflictObjectResult(new
            {
                code = "CAPTURED_ORDER_LEDGER_RECONCILIATION_REQUIRED",
                message = "Captured payment order requires ledger reconciliation."
            }));
        }

        // Do not exclude a Paid link unless its allocation ledger has been verified.
        if (await _db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x =>
                x.HospitalId == hospitalId && x.BillingId == bill.Id &&
                x.Provider == "Cashfree" && x.Status == HospitalPaymentLink.StatusPaid &&
                (x.Amount == null || x.Amount <= 0m || x.PaidAmount == null || x.PaidAmount != x.Amount ||
                 x.PaidAtUtc == null || x.HospitalPaymentOrderId == null ||
                 x.HospitalPaymentTransactionId == null || x.GatewayPaymentId == null ||
                 !_db.HospitalPaymentTransactions.Any(t =>
                     t.Id == x.HospitalPaymentTransactionId && t.HospitalId == hospitalId &&
                     t.BillingId == bill.Id && t.HospitalPaymentOrderId == x.HospitalPaymentOrderId &&
                     t.GatewayPaymentId == x.GatewayPaymentId && t.Status == "Captured" &&
                     t.Amount == x.Amount && _db.BillingPaymentTransactions.Any(l =>
                         l.Id == t.BillingPaymentTransactionId && l.HospitalId == hospitalId &&
                         l.BillingId == bill.Id && l.PaymentMethod == "Cashfree" &&
                         l.ReferenceNumber == t.GatewayPaymentId && l.Status == "Paid" &&
                         l.Amount == t.Amount))), ct))
        {
            return (null, new ConflictObjectResult(new
            {
                code = "PAID_LINK_LEDGER_RECONCILIATION_REQUIRED",
                message = "Paid payment link requires ledger reconciliation."
            }));
        }

        if (orderReserved < 0m || legacyQrReserved < 0m || linkReserved < 0m)
        {
            return (null, new ConflictObjectResult(new
            {
                code = "INVALID_RESERVATION_RECONCILIATION_REQUIRED",
                message = "Invalid payment reservations require reconciliation."
            }));
        }

        var now = DateTime.UtcNow;
        var hasUnreconciledReservations = activeLinks.Any(x =>
            x.Status is HospitalPaymentLink.StatusCreating
                or HospitalPaymentLink.StatusTerminationRequested
                or HospitalPaymentLink.StatusReviewRequired ||
            (x.ReconciledAtUtc == null &&
             (x.ExpiresAtUtc <= now ||
              (x.GatewayExpiresAtUtc.HasValue && x.GatewayExpiresAtUtc.Value <= now) ||
              x.Status is HospitalPaymentLink.StatusExpired or HospitalPaymentLink.StatusFailed)));

        var totalReserved = RoundMoney(orderReserved + legacyQrReserved + linkReserved);
        var available = Math.Max(0m, RoundMoney(outstanding - totalReserved));

        return (new InvoiceBalanceSummary(
            paid,
            refunded,
            lostDisputes,
            alreadyPaid,
            outstanding,
            orderReserved,
            legacyQrReserved,
            linkReserved,
            totalReserved,
            available,
            hasUnreconciledReservations), null);
    }

    public async Task<Dictionary<int, (decimal ReservedAmount, decimal AvailableAmount)>> CalculateBatchAvailabilityAsync(
        int hospitalId,
        IReadOnlyCollection<(int BillId, decimal TotalAmount, decimal OutstandingAmount)> bills,
        CancellationToken ct = default)
    {
        var result = new Dictionary<int, (decimal ReservedAmount, decimal AvailableAmount)>();
        if (hospitalId <= 0 || bills == null || bills.Count == 0)
            return result;

        var billIds = bills.Select(b => b.BillId).Distinct().ToList();

        var openOrders = await _db.HospitalPaymentOrders
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && billIds.Contains(x.BillingId) &&
                x.Status != "Captured" && x.Status != "Cancelled")
            .Select(x => new { x.BillingId, x.Amount })
            .ToListAsync(ct);

        var openQrs = await _db.HospitalPaymentQrs
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && billIds.Contains(x.BillingId) &&
                (x.Status == "Active" || x.Status == "Creating" || x.Status == "ReviewRequired"))
            .Select(x => new { x.BillingId, x.Amount })
            .ToListAsync(ct);

        var candidateLinks = await _db.HospitalPaymentLinks
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && billIds.Contains(x.BillingId) &&
                x.Provider == "Cashfree" && x.Status != HospitalPaymentLink.StatusPaid)
            .ToListAsync(ct);

        var reservedByBill = new Dictionary<int, decimal>();
        foreach (var row in openOrders)
        {
            if (row.Amount > 0m)
                reservedByBill[row.BillingId] = RoundMoney(reservedByBill.GetValueOrDefault(row.BillingId) + row.Amount);
        }
        foreach (var row in openQrs)
        {
            if (row.Amount > 0m)
                reservedByBill[row.BillingId] = RoundMoney(reservedByBill.GetValueOrDefault(row.BillingId) + row.Amount);
        }
        foreach (var link in candidateLinks)
        {
            var linkRes = link.ReservedBalanceAmount;
            if (linkRes > 0m)
                reservedByBill[link.BillingId] = RoundMoney(reservedByBill.GetValueOrDefault(link.BillingId) + linkRes);
        }

        foreach (var bill in bills)
        {
            var reserved = reservedByBill.GetValueOrDefault(bill.BillId);
            var outstanding = Math.Max(0m, RoundMoney(bill.OutstandingAmount));
            var available = Math.Max(0m, RoundMoney(outstanding - reserved));
            result[bill.BillId] = (reserved, available);
        }

        return result;
    }

    public async Task<decimal> CalculateNetPaidAsync(int hospitalId, int billingId, CancellationToken ct = default)
    {
        var paid = await _db.BillingPaymentTransactions
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.BillingId == billingId && x.Status == "Paid")
            .Select(x => x.Amount)
            .ToListAsync(ct);

        var refunded = await _db.HospitalPaymentRefunds
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.BillingId == billingId &&
                (x.Status == "processed" || x.Status == "SUCCESS"))
            .Select(x => x.Amount)
            .ToListAsync(ct);

        var lostDisputes = await _db.HospitalPaymentDisputes
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.Transaction.BillingId == billingId && x.Status == "Lost")
            .Select(x => x.Amount)
            .ToListAsync(ct);

        return Math.Max(0m, RoundMoney(paid.Sum() - refunded.Sum() - lostDisputes.Sum()));
    }
}
