using System;
using System.Data;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Data;
using AuthDemo.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AuthDemo.Services;

// Caller must authorize hospital, invoice and branch access.
// All invoice payment writers share reservations and link-order allocation/cancellation
// verify gateway transactions before confirming payment or releasing reservations.
public sealed class HospitalPaymentLinkService
{
    private readonly AppDbContext _db;
    private readonly HospitalCashfreeGatewayService _gateway;
    private readonly IConfiguration _config;
    private readonly HospitalPaymentAllocationService _allocation;
    private readonly HospitalPaymentOrderService? _orderService;
    private readonly HospitalInvoiceBalanceService _balance;
    private readonly ILogger<HospitalPaymentLinkService> _logger;
    private readonly IHostEnvironment? _environment;

    public HospitalPaymentLinkService(AppDbContext db,
        HospitalCashfreeGatewayService gateway, IConfiguration config,
        ILogger<HospitalPaymentLinkService> logger, HospitalPaymentAllocationService allocation,
        HospitalPaymentOrderService? orderService = null,
        IHostEnvironment? environment = null,
        HospitalInvoiceBalanceService? balanceService = null)
    {
        _db = db;
        _gateway = gateway;
        _config = config;
        _logger = logger;
        _allocation = allocation;
        _orderService = orderService;
        _environment = environment;
        _balance = balanceService ?? new HospitalInvoiceBalanceService(db);
    }

    private bool IsFinancialEnvironmentAllowed(string? mode) =>
        PaymentModePolicy.IsFinancialEnvironmentAllowed(_config, _db, mode, _environment);

    private bool Enabled => _config.GetValue<bool>("Payments:HospitalPaymentLinks:Enabled");
    private static IActionResult Error(int code, string message, long? id = null) =>
        new ObjectResult(new { message, paymentLinkId = id }) { StatusCode = code };
    private static string? Text(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() :
              v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null : null;
    private static bool MoneyEquals(JsonElement obj, string key, decimal expected) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var amount) && amount == expected;
    private static bool ValidKey(string key) => !string.IsNullOrWhiteSpace(key) && key.Length <= 100 &&
        key.All(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
            (c >= '0' && c <= '9') || c == '-' || c == '_');
    private static bool Cancelled(Billing bill) => bill.Status is "Cancelled" or "Canceled" or "Voided";
    private static IActionResult Response(HospitalPaymentLink link, bool reused) => new OkObjectResult(new
    {
        paymentLinkId = link.Id,
        link.BillingId,
        link.Amount,
        link.Currency,
        paymentLinkUrl = link.IsActive ? link.GatewayPaymentLinkUrl : null,
        link.Status,
        link.Mode,
        isSandbox = PaymentModePolicy.IsTestMode(link.Mode),
        link.ExpiresAtUtc,
        link.GatewayExpiresAtUtc,
        paymentConfirmed = false,
        reused
    });

    public async Task<IActionResult> CreateAsync(int hospitalId, Billing bill, decimal? amount,
        string idempotencyKey, int expiryHours, string? purpose, int? userId,
        CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (hospitalId <= 0 || bill == null || bill.HospitalId != hospitalId) return new ForbidResult();
        if (!Enabled) return Error(503, "Hosted payment links are disabled until shared reservations and reconciliation are verified.");
        if (!ValidKey(idempotencyKey) || expiryHours is < 1 or > 168 ||
            (amount.HasValue && (amount.Value <= 0 || decimal.Round(amount.Value, 2) != amount.Value)))
            return Error(400, "Invalid amount, expiry or idempotency key.");
        purpose = string.IsNullOrWhiteSpace(purpose) ? "Hospital invoice payment" : purpose.Trim();
        if (purpose.Length > 300) return Error(400, "Payment purpose is too long.");
        var patient = await _db.Patients.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == bill.PatientId && x.HospitalId == hospitalId, ct);
        var phone = patient?.Phone?.Trim() ?? "";
        if (phone.StartsWith("+91")) phone = phone[3..].Trim();
        if (phone.Length != 10 || phone.Any(c => c < '0' || c > '9'))
            return Error(400, "A valid patient phone number is required.");

        var prepareError = await PrepareInvoiceBalanceForNewLinkAsync(
            hospitalId, bill, amount, idempotencyKey, ct);
        if (prepareError != null) return prepareError;

        HospitalPaymentLink link;
        long? reconcileExistingCreatingLinkId = null;
        await using (var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            var current = (await _db.Billings.FromSqlInterpolated(
                $"SELECT * FROM Billings WHERE Id = {bill.Id} AND HospitalId = {hospitalId} FOR UPDATE")
                .AsNoTracking().ToListAsync(ct))
                .SingleOrDefault();
            if (current == null || current.BranchId != bill.BranchId || current.PatientId != bill.PatientId ||
                current.TotalAmount != bill.TotalAmount || Cancelled(current) || current.TotalAmount <= 0)
                return Error(409, "Invoice changed or is not payable.");
            var prior = await _db.HospitalPaymentLinks.AsNoTracking().Where(x =>
                x.HospitalId == hospitalId && x.IdempotencyKey == idempotencyKey).Take(2).ToListAsync(ct);
            if (prior.Count > 1) return Error(409, "Duplicate payment link identities require review.");
            if (prior.Count == 1)
            {
                var old = prior[0];
                if (old.Provider != "Cashfree" || old.BillingId != bill.Id || old.BranchId != bill.BranchId ||
                    old.PatientId != bill.PatientId || (amount.HasValue && old.Amount != amount) ||
                    old.Purpose != purpose || old.ExpiresAtUtc != old.CreatedAtUtc.AddHours(expiryHours))
                    return Error(409, "Idempotency key belongs to another request.");
                if (!ValidLink(old) || !IsFinancialEnvironmentAllowed(old.Mode))
                    return Error(409, "Existing link belongs to an incompatible financial environment.", old.Id);
                if (old.Status == HospitalPaymentLink.StatusCreating)
                {
                    reconcileExistingCreatingLinkId = old.Id;
                }
                else
                {
                    return Response(old, true);
                }
            }
            if (!reconcileExistingCreatingLinkId.HasValue)
            {
                var merchant = await _db.HospitalMerchantSettings.AsNoTracking().SingleOrDefaultAsync(x => x.HospitalId == hospitalId, ct);
                if (merchant == null || merchant.Provider != "Cashfree" || !merchant.IsEnabled || !merchant.IsCredentialVerified ||
                    !PaymentModePolicy.IsValidMode(merchant.Mode))
                    return Error(409, "Hospital Cashfree merchant is not eligible.");
                if (!IsFinancialEnvironmentAllowed(merchant.Mode))
                    return Error(409, "Merchant mode does not match the configured financial database environment.");
                if (await _db.HospitalPaymentOrders.AsNoTracking().AnyAsync(x =>
                        x.HospitalId == hospitalId && x.BillingId == bill.Id && x.Mode != merchant.Mode, ct) ||
                    await _db.HospitalPaymentTransactions.AsNoTracking().AnyAsync(x =>
                        x.HospitalId == hospitalId && x.BillingId == bill.Id && x.Mode != merchant.Mode, ct) ||
                    await _db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x =>
                        x.HospitalId == hospitalId && x.BillingId == bill.Id && x.Mode != merchant.Mode, ct))
                    return Error(409, "Invoice contains payment records from another gateway environment.");
                var credential = await _db.CashfreeMerchantCredentials.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.Provider == CashfreeMerchantCredential.ProviderCashfree &&
                    x.HospitalId == hospitalId && x.MerchantType == "Hospital" && x.Mode == merchant.Mode &&
                    x.IsActive && x.IsVerified && x.RetiredAt == null, ct);
                if (credential == null || !credential.HasStoredCredentials() ||
                    !PaymentModePolicy.IsModeAllowed(merchant.Mode, credential.Mode) || !credential.CanUseForNewPayments("Hospital", hospitalId, merchant.Mode))
                    return Error(409, "Verified hospital credentials required.");
                if (await _db.CashfreeMerchantCredentials.AsNoTracking().AnyAsync(x =>
                        x.Provider == CashfreeMerchantCredential.ProviderCashfree &&
                        x.HospitalId == hospitalId && x.MerchantType == "Hospital" && x.Mode == merchant.Mode &&
                        x.RetiredAt == null && x.Version > credential.Version, ct))
                    return Error(409, "A newer Cashfree credential is awaiting verification.");
                var (balance, errorResult) = await _balance.CalculateAsync(
                    hospitalId, current, failOnOpenDisputes: true, ct);
                if (errorResult != null) return errorResult;

                var outstanding = balance!.Outstanding;
                if (outstanding <= 0m)
                    return Error(409, "Invoice is already paid.");

                var totalReserved = balance.TotalReserved;
                var available = balance.Available;
                var charge = amount ?? available;
                if (charge <= 0 || charge > available || decimal.Round(charge, 2) != charge)
                    return new ConflictObjectResult(new
                    {
                        code = "INSUFFICIENT_UNRESERVED_BALANCE",
                        message = "Amount exceeds unreserved invoice balance.",
                        paymentLinkId = (long?)null,
                        outstandingAmount = outstanding,
                        reservedAmount = totalReserved,
                        reservedOrderAmount = balance.OrderReserved,
                        reservedQrAmount = balance.LegacyQrReserved,
                        reservedPaymentLinkAmount = balance.LinkReserved,
                        availableAmount = available
                    });
                var key = Guid.NewGuid();
                var now = DateTime.UtcNow;
                // Hosted links do not use the legacy public-token endpoint. Store a
                // random non-recoverable hash to satisfy its existing required field.
                link = new HospitalPaymentLink
                {
                    HospitalId = hospitalId,
                    BillingId = bill.Id,
                    BranchId = bill.BranchId,
                    PatientId = bill.PatientId,
                    Provider = "Cashfree",
                    Mode = merchant.Mode,
                    CashfreeCredentialId = credential.Id,
                    TokenHash = Convert.ToHexString(SHA256.HashData(RandomNumberGenerator.GetBytes(32))).ToLowerInvariant(),
                    GatewayLinkId = "hl_" + key.ToString("N"),
                    GatewayIdempotencyKey = key,
                    IdempotencyKey = idempotencyKey,
                    Amount = charge,
                    Currency = "INR",
                    Purpose = purpose,
                    Status = HospitalPaymentLink.StatusCreating,
                    CreatedAtUtc = now,
                    ExpiresAtUtc = now.AddHours(expiryHours),
                    CreatedByUserId = userId,
                    GatewayRequestedAtUtc = now,
                    UpdatedAtUtc = now
                };
                _db.HospitalPaymentLinks.Add(link);
                await _db.SaveChangesAsync(ct);
            }
            else
            {
                link = prior[0];
            }
            await tx.CommitAsync(ct);
        }
        _db.Entry(link).State = EntityState.Detached;
        if (reconcileExistingCreatingLinkId.HasValue)
        {
            return await ReconcileAsync(hospitalId, reconcileExistingCreatingLinkId.Value, ct);
        }
        try
        {
            var remote = await _gateway.CreatePaymentLinkAsync(hospitalId, link.Mode!, link.GatewayLinkId!,
                link.Amount!.Value, phone, purpose, new DateTimeOffset(link.ExpiresAtUtc, TimeSpan.Zero),
                link.CashfreeCredentialId!.Value, link.GatewayIdempotencyKey!.Value, ct);
            var url = Text(remote, "link_url");
            var cfId = Text(remote, "cf_link_id");
            var status = Text(remote, "link_status");
            if (Text(remote, "link_id") != link.GatewayLinkId || Text(remote, "link_currency") != "INR" ||
                !MoneyEquals(remote, "link_amount", link.Amount.Value) || status != "ACTIVE" ||
                string.IsNullOrWhiteSpace(cfId) || cfId.Length > 150 || url == null || url.Length > 2048 ||
                !Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme != "https" ||
                !DateTimeOffset.TryParse(Text(remote, "link_expiry_time"), out var expiry) || expiry <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Invalid hosted link response.");
            var now = DateTime.UtcNow;
            var expiryUtc = expiry.UtcDateTime;
            var changed = await _db.HospitalPaymentLinks.Where(x => x.Id == link.Id && x.HospitalId == hospitalId &&
                x.Status == HospitalPaymentLink.StatusCreating && x.GatewayLinkId == link.GatewayLinkId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.CfLinkId, cfId)
                    .SetProperty(x => x.GatewayPaymentLinkUrl, url).SetProperty(x => x.GatewayStatus, status)
                    .SetProperty(x => x.GatewayExpiresAtUtc, expiryUtc).SetProperty(x => x.GatewayCreatedAtUtc, now)
                    .SetProperty(x => x.UpdatedAtUtc, now).SetProperty(x => x.Status, HospitalPaymentLink.StatusActive), ct);
            if (changed != 1) return Error(409, "Link state changed; reconcile before retrying.", link.Id);
            var saved = await _db.HospitalPaymentLinks.AsNoTracking().SingleAsync(x => x.Id == link.Id && x.HospitalId == hospitalId, ct);
            return Response(saved, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HospitalCashfreeGatewayService.CashfreeGatewayException cfEx) when (cfEx.IsClientRejection)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(
                "Cashfree rejected hosted link creation. HospitalId={HospitalId}, LinkId={LinkId}, HttpStatus={HttpStatus}, GatewayCode={GatewayCode}, GatewayMessage={GatewayMessage}",
                hospitalId, link.Id, cfEx.HttpStatusCode, cfEx.GatewayCode, cfEx.GatewayMessage);
            try
            {
                var inspection = await _gateway.InspectPaymentLinkRecoveryAsync(
                    hospitalId, link.Mode!, link.GatewayLinkId!, link.Amount!.Value,
                    link.CashfreeCredentialId!.Value, ct, allowNotFoundLink: true);
                if (inspection.State == HospitalCashfreeGatewayService.LinkRecoveryState.ActivePayable &&
                    inspection.RawLink.HasValue)
                {
                    var recovered = await RecoverCreatedLinkMetadataAsync(hospitalId, link, inspection.RawLink.Value, ct);
                    if (recovered != null)
                        return Response(recovered, true);
                }
                if (inspection.State == HospitalCashfreeGatewayService.LinkRecoveryState.TerminatedOrExpiredUnpaid)
                {
                    return await ReleaseUnusedLinkReservationAsync(
                        hospitalId,
                        link,
                        HospitalPaymentLink.StatusFailed,
                        inspection.GatewayLinkStatus,
                        null,
                        null,
                        ct,
                        failureCode: SanitizeText(cfEx.GatewayCode ?? "CASHFREE_LINK_REJECTED", 100),
                        failureReason: SanitizeText(cfEx.GatewayMessage ?? cfEx.Message, 1000),
                        responseStatusCode: 422,
                        responseCode: cfEx.GatewayCode ?? "CASHFREE_LINK_REJECTED",
                        overrideMessage: !string.IsNullOrWhiteSpace(cfEx.GatewayMessage)
                            ? $"Cashfree rejected payment link creation: {cfEx.GatewayMessage}. Reservation has been released."
                            : "Cashfree rejected payment link creation. Reservation has been released.");
                }
            }
            catch (Exception verifyEx)
            {
                _logger.LogWarning(verifyEx,
                    "Verification after rejected hosted link creation failed; retaining reservation until reconciled. HospitalId={HospitalId}, LinkId={LinkId}",
                    hospitalId, link.Id);
            }

            await RecordFailureDiagnosticsAsync(hospitalId, link.Id, cfEx.GatewayCode, cfEx.GatewayMessage ?? cfEx.Message, ct);
            return new ObjectResult(new
            {
                code = "LINK_CREATION_UNCERTAIN",
                message = "Payment link creation outcome is uncertain; reconcile existing link before retrying.",
                paymentLinkId = link.Id,
                requiresReconciliation = true,
                reservationReleased = false
            })
            { StatusCode = 502 };
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogError(ex, "Hosted link creation uncertain. HospitalId={HospitalId}, LinkId={LinkId}", hospitalId, link.Id);
            await RecordFailureDiagnosticsAsync(hospitalId, link.Id, "GATEWAY_TIMEOUT_OR_ERROR", ex.Message, ct);
            // Creating remains reserved. Never retry with a different remote ID.
            return new ObjectResult(new
            {
                code = "LINK_CREATION_UNCERTAIN",
                message = "Link creation uncertain; reconcile existing link before retrying.",
                paymentLinkId = link.Id,
                requiresReconciliation = true,
                reservationReleased = false
            })
            { StatusCode = 502 };
        }
    }

    private static bool ValidLink(HospitalPaymentLink link) =>
        link.Provider == "Cashfree" && link.CashfreeCredentialId is > 0 &&
        PaymentModePolicy.IsValidMode(link.Mode) && !string.IsNullOrWhiteSpace(link.GatewayLinkId) &&
        link.Amount is > 0m && link.Currency == "INR";

    private static string? SanitizeText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = value.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return clean.Length <= maxLength ? clean : clean[..maxLength];
    }

    private static bool MatchesRemote(HospitalPaymentLink link, JsonElement remote) =>
        Text(remote, "link_id") == link.GatewayLinkId &&
        Text(remote, "link_currency") == "INR" && MoneyEquals(remote, "link_amount", link.Amount!.Value) &&
        (link.CfLinkId == null || Text(remote, "cf_link_id") == link.CfLinkId);

    private static bool SameIdentity(HospitalPaymentLink a, HospitalPaymentLink b) =>
        a.Id == b.Id && a.HospitalId == b.HospitalId && a.BillingId == b.BillingId &&
        a.BranchId == b.BranchId && a.PatientId == b.PatientId && a.Provider == b.Provider &&
        a.Mode == b.Mode && a.CashfreeCredentialId == b.CashfreeCredentialId &&
        a.GatewayLinkId == b.GatewayLinkId && a.CfLinkId == b.CfLinkId &&
        a.Amount == b.Amount && a.Currency == b.Currency;

    private async Task<(HospitalInvoiceBalanceService.InvoiceBalanceSummary? Balance, IActionResult? Error)>
        LoadInvoiceBalanceSnapshotAsync(int hospitalId, int billingId, CancellationToken ct)
    {
        var bill = await _db.Billings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == billingId && x.HospitalId == hospitalId, ct);
        if (bill == null)
            return (null, Error(404, "Invoice not found."));
        return await _balance.CalculateAsync(hospitalId, bill, failOnOpenDisputes: false, ct);
    }

    private async Task RecordFailureDiagnosticsAsync(
        int hospitalId, long linkId, string? code, string? reason, CancellationToken ct)
    {
        try
        {
            var now = DateTime.UtcNow;
            var safeCode = SanitizeText(code, 100);
            var safeReason = SanitizeText(reason, 1000);
            await _db.HospitalPaymentLinks
                .Where(x => x.Id == linkId && x.HospitalId == hospitalId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.ReconciliationAttemptCount, x => x.ReconciliationAttemptCount + 1)
                    .SetProperty(x => x.LastReconciliationAttemptAtUtc, now)
                    .SetProperty(x => x.LastGatewayCheckAtUtc, now)
                    .SetProperty(x => x.UpdatedAtUtc, now)
                    .SetProperty(x => x.FailureCode, safeCode)
                    .SetProperty(x => x.FailureReason, safeReason), ct);
        }
        catch (Exception logEx)
        {
            _logger.LogDebug(logEx, "Skipped recording link failure diagnostics. LinkId={LinkId}", linkId);
        }
    }

    private async Task<Guid?> EnsureLinkIdempotencyKeyAsync(int hospitalId, long linkId, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var current = (await _db.HospitalPaymentLinks.FromSqlInterpolated(
            $"SELECT * FROM HospitalPaymentLinks WHERE Id = {linkId} AND HospitalId = {hospitalId} FOR UPDATE")
            .ToListAsync(ct))
            .SingleOrDefault();
        if (current == null) return null;
        if (!current.GatewayIdempotencyKey.HasValue || current.GatewayIdempotencyKey == Guid.Empty)
        {
            current.GatewayIdempotencyKey = Guid.NewGuid();
            current.UpdatedAtUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        _db.Entry(current).State = EntityState.Detached;
        return current.GatewayIdempotencyKey;
    }

    public async Task<IActionResult> ReconcileAsync(int hospitalId, long linkId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (hospitalId <= 0) return new ForbidResult();
        if (linkId <= 0) return Error(400, "Invalid link ID.");
        var link = await _db.HospitalPaymentLinks.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == linkId && x.HospitalId == hospitalId, ct);
        if (link == null) return Error(404, "Payment link not found.");
        if (!ValidLink(link)) return Error(409, "Missing verified Cashfree link identity.", linkId);
        if (!IsFinancialEnvironmentAllowed(link.Mode))
            return Error(409, "Link mode does not match the financial database environment.", linkId);

        if (link.IsPaid)
        {
            var (paidBal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
            return new OkObjectResult(new
            {
                code = "LINK_ALREADY_PAID",
                paymentLinkId = linkId,
                billingId = link.BillingId,
                status = HospitalPaymentLink.StatusPaid,
                gatewayStatus = link.GatewayStatus ?? "PAID",
                mode = link.Mode,
                isSandbox = PaymentModePolicy.IsTestMode(link.Mode),
                paymentConfirmed = true,
                financialAllocationCompleted = true,
                realPaymentConfirmed = PaymentModePolicy.IsLiveMode(link.Mode),
                reservationReleased = true,
                orderId = link.HospitalPaymentOrderId,
                gatewayPaymentId = link.GatewayPaymentId,
                paidAmount = paidBal?.AlreadyPaid ?? link.PaidAmount,
                outstandingAmount = paidBal?.Outstanding,
                reservedAmount = paidBal?.TotalReserved,
                availableAmount = paidBal?.Available,
                message = "Payment link is already paid and allocated."
            });
        }

        try
        {
            var allowNotFound = link.Status is HospitalPaymentLink.StatusCreating
                                    or HospitalPaymentLink.StatusFailed
                                    or HospitalPaymentLink.StatusExpired
                                && link.CfLinkId == null
                                && !link.GatewayCreatedAtUtc.HasValue;

            var inspection = await _gateway.InspectPaymentLinkRecoveryAsync(
                hospitalId, link.Mode!, link.GatewayLinkId!, link.Amount!.Value,
                link.CashfreeCredentialId!.Value, ct, allowNotFound, link.CfLinkId);

            return await ApplyReconcileInspectionAsync(hospitalId, link, inspection, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HospitalCashfreeGatewayService.CashfreeGatewayException cfEx)
        {
            _db.ChangeTracker.Clear();
            await RecordFailureDiagnosticsAsync(hospitalId, linkId, cfEx.GatewayCode, cfEx.GatewayMessage ?? cfEx.Message, ct);
            var (bal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
            _logger.LogWarning(
                "Hosted link reconciliation gateway error. HospitalId={HospitalId}, LinkId={LinkId}, HttpStatus={HttpStatus}, GatewayCode={GatewayCode}",
                hospitalId, linkId, cfEx.HttpStatusCode, cfEx.GatewayCode);
            return new ObjectResult(new
            {
                code = cfEx.GatewayCode ?? "CASHFREE_RECONCILE_ERROR",
                message = !string.IsNullOrWhiteSpace(cfEx.GatewayMessage)
                    ? $"Cashfree link status check failed ({cfEx.GatewayCode ?? $"HTTP {cfEx.HttpStatusCode}"}): {cfEx.GatewayMessage}"
                    : "Link reconciliation failed against Cashfree. Reservation retained until confirmed.",
                paymentLinkId = linkId,
                billingId = link.BillingId,
                status = link.Status,
                gatewayHttpStatus = cfEx.HttpStatusCode,
                requiresReconciliation = true,
                reservationReleased = false,
                paidAmount = bal?.AlreadyPaid,
                outstandingAmount = bal?.Outstanding,
                reservedAmount = bal?.TotalReserved,
                availableAmount = bal?.Available
            })
            {
                StatusCode = cfEx.IsClientRejection ? 422 : 502
            };
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            await RecordFailureDiagnosticsAsync(hospitalId, linkId, "GATEWAY_RECONCILE_UNCERTAIN", ex.Message, ct);
            _logger.LogError(ex, "Hosted link reconciliation uncertain. HospitalId={HospitalId}, LinkId={LinkId}", hospitalId, linkId);
            return new ObjectResult(new
            {
                code = "LINK_RECONCILIATION_UNCERTAIN",
                message = "Link reconciliation uncertain. Check existing records before retrying.",
                paymentLinkId = linkId,
                requiresReconciliation = true,
                reservationReleased = false
            })
            { StatusCode = 502 };
        }
    }

    private async Task<IActionResult> ApplyReconcileInspectionAsync(
        int hospitalId,
        HospitalPaymentLink link,
        HospitalCashfreeGatewayService.LinkRecoveryInspection inspection,
        CancellationToken ct)
    {
        if (inspection.State == HospitalCashfreeGatewayService.LinkRecoveryState.Paid)
        {
            return await AllocateLinkPaymentsInternalAsync(
                hospitalId, link, inspection, finalizeFullPaid: true, conflictOnAlreadyPaidRevoke: false, ct: ct);
        }

        if (inspection.State == HospitalCashfreeGatewayService.LinkRecoveryState.PartiallyPaid)
        {
            return await AllocateLinkPaymentsInternalAsync(
                hospitalId, link, inspection, finalizeFullPaid: false, conflictOnAlreadyPaidRevoke: false, ct: ct);
        }

        if (inspection.State == HospitalCashfreeGatewayService.LinkRecoveryState.ActivePayable &&
            inspection.RawLink.HasValue)
        {
            var recovered = await RecoverCreatedLinkMetadataAsync(hospitalId, link, inspection.RawLink.Value, ct);
            if (recovered == null)
                return Error(409, "Link identity changed; manual review required.", link.Id);

            var (bal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
            return new OkObjectResult(new
            {
                code = link.Status == HospitalPaymentLink.StatusCreating ? "LINK_RECOVERED_ACTIVE" : "LINK_STILL_ACTIVE",
                paymentLinkId = recovered.Id,
                billingId = recovered.BillingId,
                amount = recovered.Amount,
                currency = recovered.Currency,
                paymentLinkUrl = recovered.IsActive ? recovered.GatewayPaymentLinkUrl : null,
                status = recovered.Status,
                gatewayStatus = recovered.GatewayStatus ?? "ACTIVE",
                mode = recovered.Mode,
                isSandbox = PaymentModePolicy.IsTestMode(recovered.Mode),
                expiresAtUtc = recovered.ExpiresAtUtc,
                gatewayExpiresAtUtc = recovered.GatewayExpiresAtUtc,
                paymentConfirmed = false,
                reservationReleased = false,
                canRetryPayment = (bal?.Available ?? 0m) > 0m,
                paidAmount = bal?.AlreadyPaid,
                outstandingAmount = bal?.Outstanding,
                reservedAmount = bal?.TotalReserved,
                availableAmount = bal?.Available,
                reused = true,
                message = "Payment link is active on Cashfree and waiting for customer payment."
            });
        }

        if (inspection.State == HospitalCashfreeGatewayService.LinkRecoveryState.TerminatedOrExpiredUnpaid)
        {
            var targetStatus = inspection.GatewayLinkStatus switch
            {
                "EXPIRED" => HospitalPaymentLink.StatusExpired,
                "NOT_FOUND" => HospitalPaymentLink.StatusFailed,
                _ => HospitalPaymentLink.StatusCancelled
            };
            var failureCode = inspection.GatewayLinkStatus == "NOT_FOUND" ? "GATEWAY_LINK_NOT_FOUND" : null;
            var failureReason = inspection.GatewayLinkStatus == "NOT_FOUND"
                ? "Payment link was never created on Cashfree and its unused reservation was safely released."
                : null;
            return await ReleaseUnusedLinkReservationAsync(
                hospitalId, link, targetStatus, inspection.GatewayLinkStatus,
                null, null, ct, failureCode: failureCode, failureReason: failureReason);
        }

        if (inspection.State == HospitalCashfreeGatewayService.LinkRecoveryState.TerminationPending)
        {
            await UpdateLinkInFlightStateAsync(
                hospitalId, link, HospitalPaymentLink.StatusTerminationRequested,
                inspection.GatewayLinkStatus, null, null, null, inspection.ConflictMessage, ct);
            var (bal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
            return new AcceptedResult(string.Empty, new
            {
                code = "LINK_TERMINATION_REQUESTED",
                paymentLinkId = link.Id,
                billingId = link.BillingId,
                status = HospitalPaymentLink.StatusTerminationRequested,
                gatewayStatus = inspection.GatewayLinkStatus,
                terminationRequested = true,
                requiresReconciliation = true,
                reservationReleased = false,
                paymentConfirmed = false,
                paidAmount = bal?.AlreadyPaid,
                outstandingAmount = bal?.Outstanding,
                reservedAmount = bal?.TotalReserved,
                availableAmount = bal?.Available,
                message = inspection.ConflictMessage ?? "Cashfree cancellation is still processing. Reservation retained until confirmed."
            });
        }

        if (inspection.State == HospitalCashfreeGatewayService.LinkRecoveryState.HasPendingOrUncertainPayment)
        {
            await UpdateLinkInFlightStateAsync(
                hospitalId, link, HospitalPaymentLink.StatusPending,
                inspection.GatewayLinkStatus, null, null, null, inspection.ConflictMessage, ct);
            var (bal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
            return new ConflictObjectResult(new
            {
                code = "LINK_PAYMENT_PENDING",
                paymentLinkId = link.Id,
                billingId = link.BillingId,
                status = HospitalPaymentLink.StatusPending,
                gatewayStatus = inspection.GatewayLinkStatus,
                requiresReconciliation = true,
                reservationReleased = false,
                paymentConfirmed = false,
                paidAmount = bal?.AlreadyPaid,
                outstandingAmount = bal?.Outstanding,
                reservedAmount = bal?.TotalReserved,
                availableAmount = bal?.Available,
                message = inspection.ConflictMessage ?? "Gateway link has pending or in-flight payment attempts; reservation retained."
            });
        }

        await UpdateLinkInFlightStateAsync(
            hospitalId, link, HospitalPaymentLink.StatusReviewRequired,
            inspection.GatewayLinkStatus, null, null, null, inspection.ConflictMessage, ct);
        var (uncertainBal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
        return new ConflictObjectResult(new
        {
            code = "LINK_STATE_UNCERTAIN",
            paymentLinkId = link.Id,
            billingId = link.BillingId,
            status = HospitalPaymentLink.StatusReviewRequired,
            gatewayStatus = inspection.GatewayLinkStatus,
            requiresReconciliation = true,
            reservationReleased = false,
            paymentConfirmed = false,
            paidAmount = uncertainBal?.AlreadyPaid,
            outstandingAmount = uncertainBal?.Outstanding,
            reservedAmount = uncertainBal?.TotalReserved,
            availableAmount = uncertainBal?.Available,
            message = inspection.ConflictMessage ?? "Payment link state is uncertain; manual reconciliation required."
        });
    }

    private async Task<IActionResult> AllocateLinkPaymentsInternalAsync(
        int hospitalId,
        HospitalPaymentLink link,
        HospitalCashfreeGatewayService.LinkRecoveryInspection inspection,
        bool finalizeFullPaid,
        bool conflictOnAlreadyPaidRevoke,
        CancellationToken ct)
    {
        var linkId = link.Id;
        long? primaryOrderId = link.HospitalPaymentOrderId;
        string? primaryGatewayOrderId = link.GatewayOrderId;
        string? primaryGatewayPaymentId = link.GatewayPaymentId;
        long? primaryTxId = link.HospitalPaymentTransactionId;
        decimal allocatedTotal = 0m;

        var orderedPayments = inspection.VerifiedPayments
            .OrderBy(p => p.GatewayOrderId, StringComparer.Ordinal)
            .ThenBy(p => p.GatewayPaymentId, StringComparer.Ordinal)
            .ToList();

        foreach (var verified in orderedPayments)
        {
            long orderId;
            await using (var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
            {
                var bill = (await _db.Billings.FromSqlInterpolated(
                    $"SELECT * FROM Billings WHERE Id = {link.BillingId} AND HospitalId = {hospitalId} FOR UPDATE")
                    .AsNoTracking().ToListAsync(ct))
                    .SingleOrDefault();
                var current = (await _db.HospitalPaymentLinks.FromSqlInterpolated(
                    $"SELECT * FROM HospitalPaymentLinks WHERE Id = {linkId} AND HospitalId = {hospitalId} FOR UPDATE")
                    .ToListAsync(ct))
                    .Single();
                await _db.Entry(current).ReloadAsync(ct);

                if (!SameIdentity(link, current) || bill == null || bill.PatientId != link.PatientId ||
                    bill.BranchId != link.BranchId || Cancelled(bill))
                    return Error(409, "Link or invoice changed; manual review required.", linkId);

                if (finalizeFullPaid && current.Status is HospitalPaymentLink.StatusCancelled or HospitalPaymentLink.StatusRevoked)
                {
                    // Never lose a real successful gateway payment even if cancelled locally earlier:
                    // continue verification/allocation rather than silently dropping captured funds.
                }

                var candidates = await _db.HospitalPaymentOrders.AsNoTracking().Where(x =>
                    x.GatewayOrderId == verified.GatewayOrderId || x.GatewayPaymentId == verified.GatewayPaymentId)
                    .Take(2).ToListAsync(ct);
                if (candidates.Count > 1 || await _db.HospitalPaymentLinks.AnyAsync(x => x.Id != linkId &&
                    (x.GatewayOrderId == verified.GatewayOrderId || x.GatewayPaymentId == verified.GatewayPaymentId), ct))
                    return Error(409, "Conflicting linked payment identity.", linkId);

                if (candidates.Count == 0)
                {
                    var order = new HospitalPaymentOrder
                    {
                        HospitalId = hospitalId,
                        BillingId = bill.Id,
                        BranchId = bill.BranchId,
                        PatientId = bill.PatientId,
                        Amount = verified.Amount,
                        Currency = "INR",
                        Mode = link.Mode!,
                        CashfreeCredentialId = link.CashfreeCredentialId,
                        GatewayOrderId = verified.GatewayOrderId,
                        CfOrderId = verified.CfOrderId,
                        GatewayPaymentId = verified.GatewayPaymentId,
                        Status = "Pending"
                    };
                    _db.HospitalPaymentOrders.Add(order);
                    await _db.SaveChangesAsync(ct);
                    orderId = order.Id;
                }
                else
                {
                    var order = candidates[0];
                    if (order.HospitalId != hospitalId || order.BillingId != bill.Id ||
                        order.BranchId != bill.BranchId || order.PatientId != bill.PatientId ||
                        order.CashfreeCredentialId != link.CashfreeCredentialId || order.Mode != link.Mode ||
                        order.Currency != "INR" || order.Amount != verified.Amount ||
                        order.GatewayOrderId != verified.GatewayOrderId ||
                        (!string.IsNullOrWhiteSpace(order.CfOrderId) && order.CfOrderId != verified.CfOrderId) ||
                        order.Status is not ("Pending" or "Captured"))
                        return Error(409, "Existing order does not belong to this link.", linkId);
                    orderId = order.Id;
                }

                current.HospitalPaymentOrderId ??= orderId;
                current.GatewayOrderId ??= verified.GatewayOrderId;
                current.GatewayPaymentId ??= verified.GatewayPaymentId;
                current.UpdatedAtUtc = DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }

            _db.ChangeTracker.Clear();
            await _allocation.AllocateOrderAsync(hospitalId, orderId, verified.GatewayPaymentId, ct);
            _db.ChangeTracker.Clear();

            var captures = await _db.HospitalPaymentTransactions.AsNoTracking().Where(x =>
                x.GatewayPaymentId == verified.GatewayPaymentId).Take(2).ToListAsync(ct);
            var ledgers = await _db.BillingPaymentTransactions.AsNoTracking().Where(x =>
                x.PaymentMethod == "Cashfree" && x.ReferenceNumber == verified.GatewayPaymentId).Take(2).ToListAsync(ct);
            var capturedOrder = await _db.HospitalPaymentOrders.AsNoTracking()
                .SingleAsync(x => x.Id == orderId && x.HospitalId == hospitalId, ct);

            if (captures.Count != 1 || ledgers.Count != 1 || capturedOrder.Status != "Captured" ||
                capturedOrder.GatewayPaymentId != verified.GatewayPaymentId ||
                capturedOrder.GatewayOrderId != verified.GatewayOrderId ||
                capturedOrder.Amount != verified.Amount || capturedOrder.BillingId != link.BillingId ||
                capturedOrder.BranchId != link.BranchId || capturedOrder.PatientId != link.PatientId ||
                capturedOrder.Mode != link.Mode || capturedOrder.Currency != "INR" ||
                capturedOrder.CashfreeCredentialId != link.CashfreeCredentialId)
                return Error(409, "Allocation not confirmed. Reservation retained.", linkId);

            var cap = captures[0];
            var led = ledgers[0];
            if (cap.HospitalId != hospitalId || cap.BillingId != link.BillingId || cap.HospitalPaymentOrderId != orderId ||
                cap.HospitalPaymentQrId != null || cap.PaymentSource != "Order" || cap.Status != "Captured" ||
                cap.GatewayOrderId != verified.GatewayOrderId || cap.Mode != link.Mode || cap.Amount != verified.Amount ||
                cap.BillingPaymentTransactionId != led.Id || led.HospitalId != hospitalId || led.BillingId != link.BillingId ||
                led.BranchId != link.BranchId || led.Amount != verified.Amount || led.Status != "Paid")
                return Error(409, "Financial ledger mismatch. Reservation retained.", linkId);

            primaryOrderId ??= orderId;
            primaryGatewayOrderId ??= verified.GatewayOrderId;
            primaryGatewayPaymentId ??= verified.GatewayPaymentId;
            primaryTxId ??= cap.Id;
            allocatedTotal = decimal.Round(allocatedTotal + verified.Amount, 2, MidpointRounding.AwayFromZero);
        }

        var isRemainderTerminal = !finalizeFullPaid &&
            inspection.GatewayLinkStatus is "EXPIRED" or "CANCELLED" or "TERMINATED" &&
            string.IsNullOrWhiteSpace(inspection.BlockingAttemptStatus);

        string resultingStatus;
        string resultingGatewayStatus;

        await using (var finalTx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            var final = (await _db.HospitalPaymentLinks.FromSqlInterpolated(
                $"SELECT * FROM HospitalPaymentLinks WHERE Id = {linkId} AND HospitalId = {hospitalId} FOR UPDATE")
                .ToListAsync(ct))
                .Single();
            await _db.Entry(final).ReloadAsync(ct);

            var now = DateTime.UtcNow;
            final.HospitalPaymentOrderId ??= primaryOrderId;
            final.GatewayOrderId ??= primaryGatewayOrderId;
            final.GatewayPaymentId ??= primaryGatewayPaymentId;
            final.HospitalPaymentTransactionId ??= primaryTxId;
            final.CfLinkId ??= inspection.ObservedCfLinkId;
            final.GatewayPaymentLinkUrl ??= inspection.ObservedUrl;
            final.PaidAmount = allocatedTotal;
            final.PaidAtUtc ??= now;
            final.RequiresManualReview = false;
            final.FailureCode = null;
            final.FailureReason = null;
            final.ReconciliationNotes = null;
            final.LastGatewayCheckAtUtc = now;
            final.UpdatedAtUtc = now;

            if (finalizeFullPaid || allocatedTotal >= link.Amount!.Value)
            {
                final.Status = HospitalPaymentLink.StatusPaid;
                final.GatewayStatus = "PAID";
                final.ReconciledAtUtc = now;
            }
            else if (isRemainderTerminal)
            {
                final.Status = inspection.GatewayLinkStatus == "EXPIRED"
                    ? HospitalPaymentLink.StatusExpired
                    : HospitalPaymentLink.StatusCancelled;
                final.GatewayStatus = inspection.GatewayLinkStatus;
                final.GatewayCancelledAtUtc ??= now;
                final.ReconciledAtUtc = now;
            }
            else
            {
                final.Status = HospitalPaymentLink.StatusPartiallyPaid;
                final.GatewayStatus = inspection.GatewayLinkStatus;
            }

            resultingStatus = final.Status;
            resultingGatewayStatus = final.GatewayStatus ?? "UNKNOWN";
            await _db.SaveChangesAsync(ct);
            await finalTx.CommitAsync(ct);
        }

        _db.ChangeTracker.Clear();
        var (bal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);

        if (finalizeFullPaid && conflictOnAlreadyPaidRevoke)
        {
            return new ConflictObjectResult(new
            {
                code = "PAYMENT_RECEIVED_DURING_CANCELLATION",
                paymentLinkId = linkId,
                billingId = link.BillingId,
                status = HospitalPaymentLink.StatusPaid,
                gatewayStatus = resultingGatewayStatus,
                mode = link.Mode,
                isSandbox = PaymentModePolicy.IsTestMode(link.Mode),
                paymentConfirmed = true,
                reconciled = true,
                cancelled = false,
                financialAllocationCompleted = true,
                realPaymentConfirmed = PaymentModePolicy.IsLiveMode(link.Mode),
                reservationReleased = true,
                orderId = primaryOrderId,
                gatewayPaymentId = primaryGatewayPaymentId,
                paidAmount = bal?.AlreadyPaid ?? allocatedTotal,
                outstandingAmount = bal?.Outstanding,
                reservedAmount = bal?.TotalReserved,
                availableAmount = bal?.Available,
                message = "Payment succeeded before revocation completed and has been reconciled onto the invoice."
            });
        }

        if (!finalizeFullPaid && !isRemainderTerminal && conflictOnAlreadyPaidRevoke)
        {
            return new ConflictObjectResult(new
            {
                code = "PARTIAL_LINK_CANCEL_BLOCKED",
                paymentLinkId = linkId,
                billingId = link.BillingId,
                status = resultingStatus,
                gatewayStatus = resultingGatewayStatus,
                mode = link.Mode,
                isSandbox = PaymentModePolicy.IsTestMode(link.Mode),
                paymentConfirmed = true,
                partialPaymentConfirmed = true,
                partialPaymentPreserved = true,
                linkPaidAmount = allocatedTotal,
                reservationReleased = false,
                orderId = primaryOrderId,
                gatewayPaymentId = primaryGatewayPaymentId,
                paidAmount = bal?.AlreadyPaid ?? allocatedTotal,
                outstandingAmount = bal?.Outstanding,
                reservedAmount = bal?.TotalReserved,
                availableAmount = bal?.Available,
                message = inspection.ConflictMessage ?? "Partial payment reconciled. Remaining balance stays reserved until Cashfree confirms cancellation or expiry."
            });
        }

        return new OkObjectResult(new
        {
            code = finalizeFullPaid
                ? "LINK_PAID"
                : isRemainderTerminal ? "PARTIAL_LINK_REMAINDER_CANCELLED" : "LINK_PARTIALLY_PAID",
            paymentLinkId = linkId,
            billingId = link.BillingId,
            status = resultingStatus,
            gatewayStatus = resultingGatewayStatus,
            mode = link.Mode,
            isSandbox = PaymentModePolicy.IsTestMode(link.Mode),
            paymentConfirmed = true,
            partialPaymentConfirmed = !finalizeFullPaid,
            partialPaymentPreserved = !finalizeFullPaid,
            financialAllocationCompleted = true,
            realPaymentConfirmed = PaymentModePolicy.IsLiveMode(link.Mode),
            reservationReleased = finalizeFullPaid || isRemainderTerminal,
            canRetryPayment = (bal?.Available ?? 0m) > 0m,
            linkPaidAmount = allocatedTotal,
            orderId = primaryOrderId,
            gatewayPaymentId = primaryGatewayPaymentId,
            paidAmount = bal?.AlreadyPaid ?? allocatedTotal,
            outstandingAmount = bal?.Outstanding,
            reservedAmount = bal?.TotalReserved,
            availableAmount = bal?.Available,
            message = finalizeFullPaid
                ? "Payment verified and allocated to invoice."
                : isRemainderTerminal
                    ? "Partial payment preserved and remaining unused reservation released."
                    : "Partial payment verified and allocated. Remaining unpaid link balance stays reserved."
        });
    }

    public async Task<IActionResult> RevokeAsync(int hospitalId, long linkId, int? userId,
        string? reason, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (hospitalId <= 0) return new ForbidResult();
        if (linkId <= 0 || reason?.Length > 300) return Error(400, "Invalid link ID or reason.");
        var link = await _db.HospitalPaymentLinks.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == linkId && x.HospitalId == hospitalId, ct);
        if (link == null) return Error(404, "Payment link not found.");

        if (!IsFinancialEnvironmentAllowed(link.Mode))
            return Error(409, "Link mode does not match the financial database environment.", linkId);

        if (link.Status is HospitalPaymentLink.StatusCancelled or HospitalPaymentLink.StatusRevoked &&
            link.IsConfirmedTerminalUnpaid)
        {
            var (bal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
            return new OkObjectResult(new
            {
                code = "LINK_ALREADY_CANCELLED",
                paymentLinkId = linkId,
                billingId = link.BillingId,
                status = link.Status,
                gatewayStatus = link.GatewayStatus ?? "CANCELLED",
                alreadyCancelled = true,
                paymentConfirmed = false,
                reservationReleased = true,
                canRetryPayment = (bal?.Available ?? 0m) > 0m,
                paidAmount = bal?.AlreadyPaid,
                outstandingAmount = bal?.Outstanding,
                reservedAmount = bal?.TotalReserved,
                availableAmount = bal?.Available,
                message = "Payment link is already cancelled and its unused reservation has been released."
            });
        }

        if (link.Status == HospitalPaymentLink.StatusPaid)
        {
            if (!link.IsPaid && ValidLink(link))
            {
                var recResult = await ReconcileAsync(hospitalId, linkId, ct);
                _db.ChangeTracker.Clear();
                link = await _db.HospitalPaymentLinks.AsNoTracking().SingleAsync(x =>
                    x.Id == linkId && x.HospitalId == hospitalId, ct);
                if (!link.IsPaid)
                    return recResult;
            }
            var (bal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
            return new ConflictObjectResult(new
            {
                code = "LINK_ALREADY_PAID",
                paymentLinkId = linkId,
                billingId = link.BillingId,
                status = HospitalPaymentLink.StatusPaid,
                gatewayStatus = link.GatewayStatus ?? "PAID",
                paymentConfirmed = true,
                reconciled = true,
                cancelled = false,
                reservationReleased = false,
                paidAmount = bal?.AlreadyPaid ?? link.PaidAmount,
                outstandingAmount = bal?.Outstanding,
                reservedAmount = bal?.TotalReserved,
                availableAmount = bal?.Available,
                message = "A paid payment link cannot be revoked. Payment has been reconciled onto the invoice."
            });
        }

        if (!ValidLink(link))
            return Error(409, "Link requires merchant identity reconciliation before cancellation.", linkId);

        var idempotencyKey = link.GatewayIdempotencyKey;
        if (!idempotencyKey.HasValue || idempotencyKey.Value == Guid.Empty)
            idempotencyKey = await EnsureLinkIdempotencyKeyAsync(hospitalId, linkId, ct);
        if (!idempotencyKey.HasValue || idempotencyKey.Value == Guid.Empty)
            return Error(404, "Payment link not found.");

        var allowNotFound = link.Status is HospitalPaymentLink.StatusCreating
                                or HospitalPaymentLink.StatusFailed
                                or HospitalPaymentLink.StatusExpired
                            && link.CfLinkId == null
                            && !link.GatewayCreatedAtUtc.HasValue;

        try
        {
            var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("cancel-link:" + idempotencyKey.Value.ToString("N")));
            var cancelKey = new Guid(hash.AsSpan(0, 16));

            var outcome = await _gateway.InspectAndCancelPaymentLinkAsync(
                hospitalId, link.Mode!, link.GatewayLinkId!, link.Amount!.Value,
                link.CashfreeCredentialId!.Value, cancelKey, ct, allowNotFound, link.CfLinkId);

            if (outcome.State == HospitalCashfreeGatewayService.LinkRecoveryState.Paid)
            {
                return await AllocateLinkPaymentsInternalAsync(
                    hospitalId, link, outcome, finalizeFullPaid: true, conflictOnAlreadyPaidRevoke: true, ct: ct);
            }

            if (outcome.State == HospitalCashfreeGatewayService.LinkRecoveryState.PartiallyPaid)
            {
                return await AllocateLinkPaymentsInternalAsync(
                    hospitalId, link, outcome, finalizeFullPaid: false, conflictOnAlreadyPaidRevoke: true, ct: ct);
            }

            if (outcome.State == HospitalCashfreeGatewayService.LinkRecoveryState.TerminatedOrExpiredUnpaid)
            {
                var targetStatus = outcome.GatewayLinkStatus switch
                {
                    "EXPIRED" => HospitalPaymentLink.StatusExpired,
                    "NOT_FOUND" => HospitalPaymentLink.StatusFailed,
                    _ => HospitalPaymentLink.StatusCancelled
                };
                var failureCode = outcome.GatewayLinkStatus == "NOT_FOUND" ? "GATEWAY_LINK_NOT_FOUND" : null;
                var failureReason = outcome.GatewayLinkStatus == "NOT_FOUND"
                    ? "Payment link was not created on Cashfree; unused reservation released."
                    : null;
                return await ReleaseUnusedLinkReservationAsync(
                    hospitalId, link, targetStatus, outcome.GatewayLinkStatus,
                    userId, reason, ct, failureCode: failureCode, failureReason: failureReason);
            }

            if (outcome.State == HospitalCashfreeGatewayService.LinkRecoveryState.TerminationPending)
            {
                await UpdateLinkInFlightStateAsync(
                    hospitalId, link, HospitalPaymentLink.StatusTerminationRequested,
                    outcome.GatewayLinkStatus, userId, reason, null, outcome.ConflictMessage, ct);
                var (bal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
                return new AcceptedResult(string.Empty, new
                {
                    code = "LINK_TERMINATION_REQUESTED",
                    paymentLinkId = linkId,
                    billingId = link.BillingId,
                    status = HospitalPaymentLink.StatusTerminationRequested,
                    gatewayStatus = outcome.GatewayLinkStatus,
                    terminationRequested = true,
                    requiresReconciliation = true,
                    reservationReleased = false,
                    paymentConfirmed = false,
                    paidAmount = bal?.AlreadyPaid,
                    outstandingAmount = bal?.Outstanding,
                    reservedAmount = bal?.TotalReserved,
                    availableAmount = bal?.Available,
                    message = outcome.ConflictMessage ?? "Cashfree cancellation requested. Waiting for confirmation."
                });
            }

            if (outcome.State == HospitalCashfreeGatewayService.LinkRecoveryState.HasPendingOrUncertainPayment)
            {
                await UpdateLinkInFlightStateAsync(
                    hospitalId, link, HospitalPaymentLink.StatusPending,
                    outcome.GatewayLinkStatus, null, null, null, outcome.ConflictMessage, ct);
                var (bal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
                return new ConflictObjectResult(new
                {
                    code = "LINK_PAYMENT_PENDING",
                    paymentLinkId = linkId,
                    billingId = link.BillingId,
                    status = HospitalPaymentLink.StatusPending,
                    gatewayStatus = outcome.GatewayLinkStatus,
                    requiresReconciliation = true,
                    reservationReleased = false,
                    paymentConfirmed = false,
                    paidAmount = bal?.AlreadyPaid,
                    outstandingAmount = bal?.Outstanding,
                    reservedAmount = bal?.TotalReserved,
                    availableAmount = bal?.Available,
                    message = outcome.ConflictMessage ?? "Gateway link has pending or active payment attempts; reservation retained."
                });
            }

            var (uncertainBal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
            return new ConflictObjectResult(new
            {
                code = "LINK_STATE_UNCERTAIN",
                paymentLinkId = linkId,
                billingId = link.BillingId,
                status = link.Status,
                gatewayStatus = outcome.GatewayLinkStatus,
                requiresReconciliation = true,
                reservationReleased = false,
                paymentConfirmed = false,
                paidAmount = uncertainBal?.AlreadyPaid,
                outstandingAmount = uncertainBal?.Outstanding,
                reservedAmount = uncertainBal?.TotalReserved,
                availableAmount = uncertainBal?.Available,
                message = outcome.ConflictMessage ?? "Cancellation outcome could not be confirmed. Reconcile before retrying."
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HospitalCashfreeGatewayService.CashfreeGatewayException cfEx)
        {
            _db.ChangeTracker.Clear();
            await RecordFailureDiagnosticsAsync(hospitalId, linkId, cfEx.GatewayCode, cfEx.GatewayMessage ?? cfEx.Message, ct);
            var (bal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
            _logger.LogWarning(
                "Hosted link cancellation gateway error. HospitalId={HospitalId}, LinkId={LinkId}, HttpStatus={HttpStatus}, GatewayCode={GatewayCode}",
                hospitalId, linkId, cfEx.HttpStatusCode, cfEx.GatewayCode);
            return new ObjectResult(new
            {
                code = cfEx.GatewayCode ?? "CASHFREE_CANCEL_ERROR",
                message = !string.IsNullOrWhiteSpace(cfEx.GatewayMessage)
                    ? $"Cashfree cancellation failed ({cfEx.GatewayCode ?? $"HTTP {cfEx.HttpStatusCode}"}): {cfEx.GatewayMessage}"
                    : "Payment link cancellation failed on Cashfree. Check status before retrying.",
                paymentLinkId = linkId,
                billingId = link.BillingId,
                status = link.Status,
                gatewayHttpStatus = cfEx.HttpStatusCode,
                requiresReconciliation = true,
                reservationReleased = false,
                paidAmount = bal?.AlreadyPaid,
                outstandingAmount = bal?.Outstanding,
                reservedAmount = bal?.TotalReserved,
                availableAmount = bal?.Available
            })
            {
                StatusCode = cfEx.IsClientRejection ? 422 : 502
            };
        }
        catch (InvalidOperationException ex)
        {
            _db.ChangeTracker.Clear();
            await RecordFailureDiagnosticsAsync(hospitalId, linkId, "LINK_CANCEL_CONFLICT", ex.Message, ct);
            _logger.LogWarning(ex, "Hosted link cancellation rejected. HospitalId={HospitalId}, LinkId={LinkId}", hospitalId, linkId);
            return new ConflictObjectResult(new
            {
                code = "LINK_CANCEL_REJECTED",
                message = ex.Message,
                paymentLinkId = linkId,
                requiresReconciliation = true,
                reservationReleased = false
            });
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            await RecordFailureDiagnosticsAsync(hospitalId, linkId, "GATEWAY_CANCEL_UNCERTAIN", ex.Message, ct);
            _logger.LogWarning(ex, "Hosted link cancellation uncertain. HospitalId={HospitalId}, LinkId={LinkId}", hospitalId, linkId);
            return new ObjectResult(new
            {
                code = "LINK_CANCELLATION_UNCERTAIN",
                message = "Cancellation uncertain. Reconcile before retrying.",
                paymentLinkId = linkId,
                requiresReconciliation = true,
                reservationReleased = false
            })
            { StatusCode = 502 };
        }
    }

    private async Task UpdateLinkInFlightStateAsync(
        int hospitalId,
        HospitalPaymentLink link,
        string targetStatus,
        string gatewayStatus,
        int? userId,
        string? reason,
        string? failureCode,
        string? notes,
        CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var current = (await _db.HospitalPaymentLinks.FromSqlInterpolated(
            $"SELECT * FROM HospitalPaymentLinks WHERE Id = {link.Id} AND HospitalId = {hospitalId} FOR UPDATE")
            .ToListAsync(ct))
            .Single();
        await _db.Entry(current).ReloadAsync(ct);

        if (!SameIdentity(link, current) || current.Status == HospitalPaymentLink.StatusPaid)
            return;

        var now = DateTime.UtcNow;
        if (current.Status != HospitalPaymentLink.StatusPartiallyPaid ||
            targetStatus == HospitalPaymentLink.StatusTerminationRequested)
        {
            current.Status = targetStatus;
        }
        current.GatewayStatus = SanitizeText(gatewayStatus, 50);
        current.LastGatewayCheckAtUtc = now;
        current.LastReconciliationAttemptAtUtc = now;
        current.ReconciliationAttemptCount += 1;
        current.UpdatedAtUtc = now;
        if (userId.HasValue)
        {
            current.RevokedByUserId ??= userId;
        }
        if (!string.IsNullOrWhiteSpace(reason))
            current.RevocationReason ??= SanitizeText(reason, 300);
        if (!string.IsNullOrWhiteSpace(failureCode))
            current.FailureCode = SanitizeText(failureCode, 100);
        if (!string.IsNullOrWhiteSpace(notes))
            current.ReconciliationNotes = SanitizeText(notes, 1000);
        if (targetStatus == HospitalPaymentLink.StatusReviewRequired)
            current.RequiresManualReview = true;

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        _db.Entry(current).State = EntityState.Detached;
    }

    private async Task<HospitalPaymentLink?> RecoverCreatedLinkMetadataAsync(
        int hospitalId, HospitalPaymentLink link, JsonElement remote, CancellationToken ct)
    {
        var cfId = Text(remote, "cf_link_id");
        var url = Text(remote, "link_url");
        if (string.IsNullOrWhiteSpace(cfId) || cfId.Length > 150 ||
            url == null || url.Length > 2048 ||
            !Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme != "https" ||
            !DateTimeOffset.TryParse(Text(remote, "link_expiry_time"), out var expiry))
            return null;

        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var current = (await _db.HospitalPaymentLinks.FromSqlInterpolated(
            $"SELECT * FROM HospitalPaymentLinks WHERE Id = {link.Id} AND HospitalId = {hospitalId} FOR UPDATE")
            .ToListAsync(ct))
            .Single();
        await _db.Entry(current).ReloadAsync(ct);
        if (!SameIdentity(link, current) ||
            current.Status is HospitalPaymentLink.StatusPaid or HospitalPaymentLink.StatusCancelled or HospitalPaymentLink.StatusRevoked)
            return null;

        var now = DateTime.UtcNow;
        current.CfLinkId = cfId;
        current.GatewayPaymentLinkUrl = url;
        current.GatewayStatus = "ACTIVE";
        current.GatewayExpiresAtUtc = expiry.UtcDateTime;
        current.GatewayCreatedAtUtc ??= now;
        current.Status = HospitalPaymentLink.StatusActive;
        current.FailureCode = null;
        current.FailureReason = null;
        current.RequiresManualReview = false;
        current.LastGatewayCheckAtUtc = now;
        current.UpdatedAtUtc = now;
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        _db.Entry(current).State = EntityState.Detached;
        return current;
    }

    private async Task<IActionResult> ReleaseUnusedLinkReservationAsync(
        int hospitalId, HospitalPaymentLink link, string targetStatus, string gatewayStatus,
        int? userId, string? reason, CancellationToken ct,
        string? failureCode = null, string? failureReason = null,
        int responseStatusCode = 200, string? responseCode = null, string? overrideMessage = null)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var current = (await _db.HospitalPaymentLinks.FromSqlInterpolated(
            $"SELECT * FROM HospitalPaymentLinks WHERE Id = {link.Id} AND HospitalId = {hospitalId} FOR UPDATE")
            .ToListAsync(ct))
            .Single();
        await _db.Entry(current).ReloadAsync(ct);
        if (!SameIdentity(link, current) || current.Status == HospitalPaymentLink.StatusPaid ||
            current.HospitalPaymentOrderId.HasValue || current.HospitalPaymentTransactionId.HasValue ||
            current.GatewayOrderId != null || current.GatewayPaymentId != null)
            return Error(409, "Link changed or already has a payment mapping. Reservation retained.", link.Id);

        var now = DateTime.UtcNow;
        current.Status = targetStatus;
        current.GatewayStatus = gatewayStatus;
        current.ReconciledAtUtc = now;
        current.LastGatewayCheckAtUtc = now;
        current.UpdatedAtUtc = now;
        current.RequiresManualReview = false;
        if (!string.IsNullOrWhiteSpace(failureCode))
            current.FailureCode = SanitizeText(failureCode, 100);
        if (!string.IsNullOrWhiteSpace(failureReason))
            current.FailureReason = SanitizeText(failureReason, 1000);
        if (targetStatus is HospitalPaymentLink.StatusCancelled or HospitalPaymentLink.StatusRevoked or HospitalPaymentLink.StatusFailed)
        {
            current.GatewayCancelledAtUtc ??= now;
        }
        if (targetStatus is HospitalPaymentLink.StatusCancelled or HospitalPaymentLink.StatusRevoked)
        {
            current.RevokedAtUtc ??= now;
        }
        if (userId.HasValue)
        {
            current.RevokedAtUtc ??= now;
            current.RevokedByUserId ??= userId;
        }
        if (!string.IsNullOrWhiteSpace(reason))
            current.RevocationReason ??= SanitizeText(reason, 300);

        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        _db.Entry(current).State = EntityState.Detached;

        var (bal, _) = await LoadInvoiceBalanceSnapshotAsync(hospitalId, link.BillingId, ct);
        var defaultCode = targetStatus switch
        {
            HospitalPaymentLink.StatusExpired => "EXPIRED_LINK_RELEASED",
            HospitalPaymentLink.StatusFailed => "UNCREATED_LINK_RELEASED",
            _ => "LINK_CANCELLED_RELEASED"
        };
        var defaultMessage = targetStatus switch
        {
            HospitalPaymentLink.StatusExpired => "Expired payment link verified with no successful payment; reservation released.",
            HospitalPaymentLink.StatusFailed => "Payment link was confirmed not created on Cashfree; unused reservation released.",
            _ => "Cancelled payment link verified with no successful payment; reservation released."
        };

        return new ObjectResult(new
        {
            code = responseCode ?? defaultCode,
            paymentLinkId = link.Id,
            billingId = link.BillingId,
            status = targetStatus,
            gatewayStatus,
            paymentConfirmed = false,
            reservationReleased = true,
            canRetryPayment = (bal?.Available ?? 0m) > 0m,
            paidAmount = bal?.AlreadyPaid,
            outstandingAmount = bal?.Outstanding,
            reservedAmount = bal?.TotalReserved,
            availableAmount = bal?.Available,
            message = overrideMessage ?? defaultMessage
        })
        {
            StatusCode = responseStatusCode
        };
    }

    private async Task<(HospitalInvoiceBalanceService.InvoiceBalanceSummary? Balance, IActionResult? ErrorResult)>
        ComputeInvoiceBalanceAsync(int hospitalId, Billing bill, CancellationToken ct)
    {
        var (balance, error) = await _balance.CalculateAsync(
            hospitalId, bill, failOnOpenDisputes: true, ct);
        return (balance, error);
    }

    private async Task<IActionResult?> PrepareInvoiceBalanceForNewLinkAsync(
        int hospitalId, Billing bill, decimal? amount, string idempotencyKey, CancellationToken ct)
    {
        if (await _db.HospitalPaymentLinks.AsNoTracking()
                .AnyAsync(x => x.HospitalId == hospitalId && x.IdempotencyKey == idempotencyKey, ct))
            return null;

        var merchant = await _db.HospitalMerchantSettings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.HospitalId == hospitalId, ct);
        if (merchant == null || merchant.Provider != "Cashfree" || !merchant.IsEnabled ||
            !merchant.IsCredentialVerified || !PaymentModePolicy.IsValidMode(merchant.Mode) ||
            !IsFinancialEnvironmentAllowed(merchant.Mode))
            return null;

        bool HasSufficientBalance(HospitalInvoiceBalanceService.InvoiceBalanceSummary b)
        {
            if (b.Outstanding <= 0m) return true;
            return amount.HasValue ? b.Available >= amount.Value : b.Available > 0m;
        }

        var (balance, err) = await ComputeInvoiceBalanceAsync(hospitalId, bill, ct);
        if (err != null || balance == null || HasSufficientBalance(balance))
            return null;

        // First reconcile any active/creating/expired Cashfree links on this bill to recover
        // paid links or release expired/cancelled/failed link reservations.
        var candidateLinkIds = await HospitalPaymentLink
            .ActiveCashfreeReservations(_db.HospitalPaymentLinks, hospitalId, bill.Id)
            .Where(x => x.CashfreeCredentialId > 0 && !string.IsNullOrWhiteSpace(x.GatewayLinkId))
            .OrderBy(x => x.Id)
            .Select(x => x.Id)
            .ToListAsync(ct);

        foreach (var candidateLinkId in candidateLinkIds)
        {
            _db.ChangeTracker.Clear();
            await ReconcileAsync(hospitalId, candidateLinkId, ct);
            _db.ChangeTracker.Clear();
        }

        (balance, err) = await ComputeInvoiceBalanceAsync(hospitalId, bill, ct);
        if (err != null || balance == null || HasSufficientBalance(balance))
            return null;

        if (_orderService == null)
            return null;

        // Verify or cleanly terminate unpaid checkout/QR orders that were left pending
        // on this invoice so any bill with stale pending orders can generate a payment link
        // without double collection. External Cashfree calls run outside SQL locks.
        var blockingOrders = await _db.HospitalPaymentOrders.AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.BillingId == bill.Id &&
                x.Status != "Captured" && x.Status != "Cancelled")
            .OrderBy(x => x.Id)
            .ToListAsync(ct);

        foreach (var order in blockingOrders)
        {
            if (order.BranchId != bill.BranchId || order.PatientId != bill.PatientId ||
                order.Mode != merchant.Mode || order.CashfreeCredentialId is null or <= 0 ||
                string.IsNullOrWhiteSpace(order.GatewayOrderId))
                continue;

            if (await _db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x => x.HospitalPaymentOrderId == order.Id, ct) ||
                await _db.HospitalPaymentTransactions.AsNoTracking().AnyAsync(x => x.HospitalPaymentOrderId == order.Id, ct))
                continue;

            JsonElement cfOrder;
            JsonElement cfPayments;
            try
            {
                cfOrder = await _gateway.FetchOrderAsync(
                    hospitalId, order.Mode, order.GatewayOrderId, order.CashfreeCredentialId.Value, ct);
                cfPayments = await _gateway.FetchOrderPaymentsAsync(
                    hospitalId, order.Mode, order.GatewayOrderId, order.CashfreeCredentialId.Value, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Unable to verify blocking payment order before creating payment link. HospitalId={HospitalId}, OrderId={OrderId}",
                    hospitalId, order.Id);
                continue;
            }

            var successPaymentId = cfPayments.EnumerateArray()
                .Where(p => Text(p, "payment_status") == "SUCCESS")
                .Select(p => Text(p, "cf_payment_id"))
                .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));

            if (!string.IsNullOrWhiteSpace(successPaymentId))
            {
                _db.ChangeTracker.Clear();
                await _allocation.AllocateOrderAsync(hospitalId, order.Id, successPaymentId, ct);
                _db.ChangeTracker.Clear();
                continue;
            }

            var cfOrderStatus = Text(cfOrder, "order_status");
            var hasLiveOrUncertainPayment = cfOrderStatus == "PAID" || cfPayments.EnumerateArray().Any(p =>
                Text(p, "payment_status") is not ("FAILED" or "USER_DROPPED" or "CANCELLED" or "VOID"));
            if (hasLiveOrUncertainPayment)
                continue;

            if (order.Status is "Pending" or "QrInitiating" or "QrIssued" or "Expired" or "Failed")
            {
                _db.ChangeTracker.Clear();
                var cancelResult = await _orderService.CancelUnpaidOrderAsync(hospitalId, bill, order, ct);
                _db.ChangeTracker.Clear();
                if (cancelResult is ObjectResult { StatusCode: 502 })
                    return Error(502, "Existing unpaid order cancellation outcome uncertain; check payment status before retrying.");
            }

            if (amount.HasValue)
            {
                (balance, err) = await ComputeInvoiceBalanceAsync(hospitalId, bill, ct);
                if (err != null || balance == null || HasSufficientBalance(balance))
                    break;
            }
        }

        _db.ChangeTracker.Clear();
        return null;
    }
}
