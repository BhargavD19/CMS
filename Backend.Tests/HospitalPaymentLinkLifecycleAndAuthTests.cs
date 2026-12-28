using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Authorization;
using AuthDemo.Controllers;
using AuthDemo.Data;
using AuthDemo.DTOs;
using AuthDemo.Models;
using AuthDemo.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AuthDemo.Tests;

public sealed class HospitalPaymentLinkLifecycleAndAuthTests
{
    private const string WebhookSecret = "cfsk_shared_test_secret_1234567890";

    private static HospitalPaymentLink SeedLink(
        AppDbContext db,
        Hospital hosp,
        Branch branch,
        Patient patient,
        Billing bill,
        CashfreeMerchantCredential cred,
        decimal amount,
        string status = HospitalPaymentLink.StatusActive,
        string? gatewayStatus = "ACTIVE",
        string? gatewayLinkId = null,
        DateTime? createdAtUtc = null,
        DateTime? expiresAtUtc = null,
        DateTime? reconciledAtUtc = null,
        DateTime? gatewayCancelledAtUtc = null,
        decimal? paidAmount = null,
        string? idempotencyKey = null,
        Guid? gatewayIdempotencyKey = null)
    {
        var linkId = gatewayLinkId ?? $"pl_hosp_{bill.Id}_{Guid.NewGuid():N}"[..24];
        var created = createdAtUtc ?? DateTime.UtcNow.AddHours(-2);
        var link = new HospitalPaymentLink
        {
            HospitalId = hosp.Id,
            BillingId = bill.Id,
            BranchId = branch.Id,
            PatientId = patient.Id,
            Provider = "Cashfree",
            Mode = cred.Mode,
            CashfreeCredentialId = cred.Id,
            GatewayLinkId = linkId,
            CfLinkId = status == HospitalPaymentLink.StatusCreating ? null : $"cf_{linkId}",
            GatewayPaymentLinkUrl = status == HospitalPaymentLink.StatusActive || status == HospitalPaymentLink.StatusPartiallyPaid
                ? $"https://payments.cashfree.com/links/{linkId}"
                : null,
            Amount = amount,
            Currency = "INR",
            PaidAmount = paidAmount,
            Purpose = $"{bill.BillingType} invoice {bill.InvoiceNumber}",
            IdempotencyKey = idempotencyKey ?? Guid.NewGuid().ToString("N"),
            GatewayIdempotencyKey = gatewayIdempotencyKey,
            Status = status,
            GatewayStatus = gatewayStatus,
            CreatedAtUtc = created,
            ExpiresAtUtc = expiresAtUtc ?? DateTime.UtcNow.AddHours(22),
            GatewayExpiresAtUtc = expiresAtUtc ?? DateTime.UtcNow.AddHours(22),
            ReconciledAtUtc = reconciledAtUtc,
            RevokedAtUtc = status is HospitalPaymentLink.StatusCancelled or HospitalPaymentLink.StatusRevoked ? created : null,
            GatewayCancelledAtUtc = gatewayCancelledAtUtc,
            TokenHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")
        };
        db.HospitalPaymentLinks.Add(link);
        db.SaveChanges();
        return link;
    }

    private static HospitalPaymentOrder SeedOrder(
        AppDbContext db,
        Hospital hosp,
        Branch branch,
        Patient patient,
        Billing bill,
        CashfreeMerchantCredential cred,
        decimal amount,
        string status = "Pending",
        bool isQr = true,
        DateTime? expiresAtUtc = null,
        DateTime? createdAtUtc = null)
    {
        var localId = Guid.NewGuid().ToString("N");
        var gwId = $"hosp_{localId}";
        var order = new HospitalPaymentOrder
        {
            LocalOrderId = localId,
            GatewayOrderId = gwId,
            CfOrderId = $"cf_{gwId}",
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            BillingId = bill.Id,
            PatientId = patient.Id,
            CashfreeCredentialId = cred.Id,
            Amount = amount,
            Currency = "INR",
            Mode = cred.Mode,
            Status = status,
            PaymentSessionId = $"session_{gwId}",
            IdempotencyKey = isQr ? $"qr:{localId}" : $"chk:{localId}",
            CreatedAt = createdAtUtc ?? DateTime.UtcNow.AddMinutes(-20),
            ExpiresAt = expiresAtUtc ?? DateTime.UtcNow.AddMinutes(15)
        };
        db.HospitalPaymentOrders.Add(order);
        db.SaveChanges();
        return order;
    }

    private static HttpResponseMessage CashfreeLinkJson(
        string linkId,
        decimal amount,
        string linkStatus,
        decimal amountPaid = 0m,
        DateTimeOffset? expiry = null)
        => StubHttpMessageHandler.Json(new
        {
            link_id = linkId,
            cf_link_id = $"cf_{linkId}",
            link_status = linkStatus,
            link_amount = amount,
            link_amount_paid = amountPaid,
            link_currency = "INR",
            link_url = $"https://payments.cashfree.com/links/{linkId}",
            link_expiry_time = (expiry ?? DateTimeOffset.UtcNow.AddHours(24)).ToString("o")
        });

    private static HttpResponseMessage CashfreeLinkOrdersJson(
        params (string OrderId, decimal Amount, string Status)[] orders)
        => StubHttpMessageHandler.Json(orders.Select(o => new
        {
            order_id = o.OrderId,
            cf_order_id = $"cf_{o.OrderId}",
            order_amount = o.Amount,
            order_currency = "INR",
            order_status = o.Status,
            order_expiry_time = DateTimeOffset.UtcNow.AddHours(1).ToString("o")
        }).ToArray());

    private static HttpResponseMessage CashfreeOrderPaymentsJson(
        string orderId,
        params (string PaymentId, decimal Amount, string Status)[] payments)
        => StubHttpMessageHandler.Json(payments.Select(p => new
        {
            cf_payment_id = p.PaymentId,
            order_id = orderId,
            payment_status = p.Status,
            payment_amount = p.Amount,
            payment_currency = "INR",
            payment_time = DateTimeOffset.UtcNow.ToString("o")
        }).ToArray());

    private static Dictionary<string, string?> WorkerEnabledConfig() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["HospitalReconciliationWorker:Enabled"] = "true",
        ["HospitalReconciliationWorker:PaymentLinkRecoveryEnabled"] = "true",
        ["HospitalReconciliationWorker:CancellationRecoveryEnabled"] = "true",
        ["HospitalPaymentRecovery:AutomaticAllocationEnabled"] = "true",
        ["HospitalReconciliationWorker:MinimumAgeMinutes"] = "0",
        ["HospitalReconciliationWorker:CancellationMinimumAgeMinutes"] = "0",
        ["HospitalReconciliationWorker:BatchSize"] = "25",
        ["HospitalPaymentRecovery:MaximumAttempts"] = "5",
        ["HospitalPaymentRecovery:InitialRetryDelayMinutes"] = "5"
    };

    private static int ReadInt(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    private static decimal ReadDecimal(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0m;

    private static bool ReadBool(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False && v.GetBoolean();

    private static string? ReadString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // 1. Expired unpaid payment link with a full reservation
    [Fact]
    public async Task Case01_ExpiredUnpaidPaymentLink_FullReservation_ReconcileReleasesBalance()
    {
        const decimal total = 412.65m;
        var linkId = string.Empty;
        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson();
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(linkId, total, "EXPIRED", 0m, DateTimeOffset.UtcNow.AddMinutes(-10));
            return StubHttpMessageHandler.Json(new { message = "unexpected" }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C1", total, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var link = SeedLink(db, hosp, branch, patient, bill, cred, total,
            status: HospitalPaymentLink.StatusExpired, gatewayStatus: "ACTIVE",
            expiresAtUtc: DateTime.UtcNow.AddMinutes(-15));
        linkId = link.GatewayLinkId!;

        var pharmacist = TestCmsFixture.MakeUser(101, "Pharmacist", hosp.Id, branch.Id);
        var payCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, pharmacist);

        // Before reconciliation, unconfirmed expired link still holds reservation safely.
        var beforeOrders = TestCmsFixture.JsonBodyOf(await payCtrl.GetBillingOrders(bill.Id, CancellationToken.None));
        Assert.Equal(total, ReadDecimal(beforeOrders, "reservedAmount"));
        Assert.Equal(0m, ReadDecimal(beforeOrders, "availableAmount"));

        var linkCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, pharmacist);
        var reconcileRes = await linkCtrl.Reconcile(link.Id, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(reconcileRes));
        var body = TestCmsFixture.JsonBodyOf(reconcileRes);
        Assert.True(ReadBool(body, "reservationReleased"));
        Assert.Equal(total, ReadDecimal(body, "availableAmount"));
        Assert.Equal(0m, ReadDecimal(body, "reservedAmount"));

        var updatedLink = await db.HospitalPaymentLinks.AsNoTracking().SingleAsync(x => x.Id == link.Id);
        Assert.Equal(HospitalPaymentLink.StatusExpired, updatedLink.Status);
        Assert.Equal("EXPIRED", updatedLink.GatewayStatus);
        Assert.NotNull(updatedLink.ReconciledAtUtc);
        Assert.Equal(0m, updatedLink.ReservedBalanceAmount);
    }

    // 2. Payment link stuck in Creating (NotFound remotely / locally expired)
    [Fact]
    public async Task Case02_StuckCreatingExpiredLink_NotFoundAtCashfree_ReconcileReleasesSafely()
    {
        const decimal total = 398.48m;
        var linkId = string.Empty;
        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.Json(new
                {
                    code = "link_not_found",
                    type = "invalid_request_error",
                    message = "Payment link not found"
                }, HttpStatusCode.NotFound);
            }
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C2", total, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var link = SeedLink(db, hosp, branch, patient, bill, cred, total,
            status: HospitalPaymentLink.StatusCreating,
            gatewayStatus: null,
            expiresAtUtc: DateTime.UtcNow.AddHours(-1));
        linkId = link.GatewayLinkId!;

        var pharmacist = TestCmsFixture.MakeUser(102, "Pharmacist", hosp.Id, branch.Id);
        var linkCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, pharmacist);
        var reconcileRes = await linkCtrl.Reconcile(link.Id, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(reconcileRes));
        var recJson = TestCmsFixture.JsonBodyOf(reconcileRes);
        Assert.True(ReadBool(recJson, "reservationReleased"));
        Assert.Equal(HospitalPaymentLink.StatusFailed, ReadString(recJson, "status"));
        Assert.Equal(total, ReadDecimal(recJson, "availableAmount"));

        var dbLink = await db.HospitalPaymentLinks.AsNoTracking().SingleAsync(x => x.Id == link.Id);
        Assert.Equal(HospitalPaymentLink.StatusFailed, dbLink.Status);
        Assert.Equal("NOT_FOUND", dbLink.GatewayStatus);
        Assert.NotNull(dbLink.ReconciledAtUtc);
        Assert.Equal(0m, dbLink.ReservedBalanceAmount);

        var billCtrl = TestCmsFixture.CreateBillingController(scope.ServiceProvider, pharmacist);
        var billJson = TestCmsFixture.JsonBodyOf(await billCtrl.GetBillById(bill.Id));
        Assert.Equal(0m, ReadDecimal(billJson, "reservedAmount"));
        Assert.Equal(total, ReadDecimal(billJson, "availableAmount"));
    }

    // 3. Payment link creation timeout with uncertain gateway outcome
    [Fact]
    public async Task Case03_LinkCreationTimeout_UncertainOutcome_RecoveredWithoutDuplicate()
    {
        const decimal total = 625.00m;
        var postCreateCalls = 0;
        var gatewayCreatedOnServer = true;
        string? createdGatewayLinkId = null;

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path.EndsWith("/links", StringComparison.Ordinal))
            {
                postCreateCalls++;
                using var doc = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                createdGatewayLinkId = doc.RootElement.GetProperty("link_id").GetString();
                if (postCreateCalls == 1)
                {
                    return StubHttpMessageHandler.Json(new
                    {
                        code = "gateway_timeout",
                        type = "api_error",
                        message = "Upstream timeout after gateway persistence"
                    }, HttpStatusCode.GatewayTimeout);
                }
            }
            if (req.Method == HttpMethod.Get && createdGatewayLinkId != null && path.EndsWith($"/links/{createdGatewayLinkId}", StringComparison.Ordinal))
            {
                return gatewayCreatedOnServer
                    ? CashfreeLinkJson(createdGatewayLinkId, total, "ACTIVE", 0m)
                    : StubHttpMessageHandler.Json(new { code = "link_not_found" }, HttpStatusCode.NotFound);
            }
            if (req.Method == HttpMethod.Get && createdGatewayLinkId != null && path.EndsWith($"/links/{createdGatewayLinkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson();
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, _, _, _, bill) = fixture.SeedHospitalInvoice(db, "C3", total, "Pharmacy");
        fixture.SeedSharedCredentials(db, hosp.Id);
        var pharmacist = TestCmsFixture.MakeUser(103, "Pharmacist", hosp.Id, branch.Id);
        var linkCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, pharmacist);

        var idempKey = Guid.NewGuid().ToString("N");
        var firstAttempt = await linkCtrl.Create(new CreateHospitalPaymentLinkDto
        {
            BillingId = bill.Id,
            Amount = total,
            IdempotencyKey = idempKey,
            ExpiryHours = 24
        }, CancellationToken.None);
        Assert.Equal(502, TestCmsFixture.StatusCodeOf(firstAttempt));

        var afterFirst = await db.HospitalPaymentLinks.AsNoTracking().SingleAsync(x => x.BillingId == bill.Id);
        Assert.Equal(HospitalPaymentLink.StatusCreating, afterFirst.Status);
        Assert.Equal(1, postCreateCalls);

        // Retrying with the same IdempotencyKey reconciles Cashfree instead of creating a duplicate link.
        var retryAttempt = await linkCtrl.Create(new CreateHospitalPaymentLinkDto
        {
            BillingId = bill.Id,
            Amount = total,
            IdempotencyKey = idempKey,
            ExpiryHours = 24
        }, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(retryAttempt));
        Assert.Equal(1, postCreateCalls);

        var retryJson = TestCmsFixture.JsonBodyOf(retryAttempt);
        Assert.Equal(HospitalPaymentLink.StatusActive, ReadString(retryJson, "status"));
        Assert.Equal(afterFirst.Id, retryJson.GetProperty("paymentLinkId").GetInt64());
    }

    // 4. Revoking an already expired link
    [Fact]
    public async Task Case04_RevokeAlreadyExpiredLink_ReconcilesAndReleasesWithoutGatewayCancel()
    {
        const decimal total = 249.50m;
        var cancelCalled = false;
        var linkId = string.Empty;
        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/cancel", StringComparison.Ordinal)) cancelCalled = true;
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson();
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(linkId, total, "EXPIRED", 0m, DateTimeOffset.UtcNow.AddHours(-2));
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C4", total, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var link = SeedLink(db, hosp, branch, patient, bill, cred, total,
            status: HospitalPaymentLink.StatusCreating, expiresAtUtc: DateTime.UtcNow.AddHours(-3));
        linkId = link.GatewayLinkId!;

        var pharmacist = TestCmsFixture.MakeUser(104, "Pharmacist", hosp.Id, branch.Id);
        var linkCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, pharmacist);
        var res = await linkCtrl.Revoke(link.Id, "Expired stale link cleanup", CancellationToken.None);

        Assert.Equal(200, TestCmsFixture.StatusCodeOf(res));
        Assert.False(cancelCalled);
        var body = TestCmsFixture.JsonBodyOf(res);
        Assert.True(ReadBool(body, "reservationReleased"));
        Assert.Equal(total, ReadDecimal(body, "availableAmount"));
    }

    // 5. Revoking an already cancelled or revoked link (idempotent 200)
    [Fact]
    public async Task Case05_RevokeAlreadyCancelledOrRevokedLink_ReturnsIdempotentSuccess()
    {
        const decimal total = 300.00m;
        var gatewayCalls = 0;
        using var fixture = new TestCmsFixture("Live", httpResponder: _ =>
        {
            gatewayCalls++;
            return CashfreeLinkJson("unused", total, "CANCELLED");
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C5", total, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var cancelled = SeedLink(db, hosp, branch, patient, bill, cred, 150m,
            status: HospitalPaymentLink.StatusCancelled, gatewayStatus: "CANCELLED",
            reconciledAtUtc: DateTime.UtcNow, gatewayCancelledAtUtc: DateTime.UtcNow);
        var revoked = SeedLink(db, hosp, branch, patient, bill, cred, 150m,
            status: HospitalPaymentLink.StatusRevoked, gatewayStatus: "CANCELLED",
            reconciledAtUtc: DateTime.UtcNow, gatewayCancelledAtUtc: DateTime.UtcNow);

        var pharmacist = TestCmsFixture.MakeUser(105, "Pharmacist", hosp.Id, branch.Id);
        var linkCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, pharmacist);

        var r1 = await linkCtrl.Revoke(cancelled.Id, null, CancellationToken.None);
        var r2 = await linkCtrl.Revoke(revoked.Id, null, CancellationToken.None);

        Assert.Equal(200, TestCmsFixture.StatusCodeOf(r1));
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(r2));
        Assert.True(ReadBool(TestCmsFixture.JsonBodyOf(r1), "alreadyCancelled"));
        Assert.True(ReadBool(TestCmsFixture.JsonBodyOf(r2), "alreadyCancelled"));
        Assert.Equal(0, gatewayCalls);
    }

    // 6. Revoking an active unpaid link
    [Fact]
    public async Task Case06_RevokeActiveUnpaidLink_CallsCancelAndVerifiesFinalCancelledState()
    {
        const decimal total = 450.00m;
        var linkId = string.Empty;
        var cancelledAtGateway = false;
        var cancelPostCount = 0;

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson();
            if (req.Method == HttpMethod.Post && path.EndsWith($"/links/{linkId}/cancel", StringComparison.Ordinal))
            {
                cancelPostCount++;
                cancelledAtGateway = true;
                return CashfreeLinkJson(linkId, total, "CANCELLED", 0m);
            }
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(linkId, total, cancelledAtGateway ? "CANCELLED" : "ACTIVE", 0m);
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C6", total, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var link = SeedLink(db, hosp, branch, patient, bill, cred, total, status: HospitalPaymentLink.StatusActive);
        linkId = link.GatewayLinkId!;

        var pharmacist = TestCmsFixture.MakeUser(106, "Pharmacist", hosp.Id, branch.Id);
        var linkCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, pharmacist);
        var res = await linkCtrl.Revoke(link.Id, "Customer chose cash", CancellationToken.None);

        Assert.Equal(200, TestCmsFixture.StatusCodeOf(res));
        Assert.Equal(1, cancelPostCount);
        var body = TestCmsFixture.JsonBodyOf(res);
        Assert.Equal(HospitalPaymentLink.StatusCancelled, ReadString(body, "status"));
        Assert.True(ReadBool(body, "reservationReleased"));
        Assert.Equal(total, ReadDecimal(body, "availableAmount"));

        var dbLink = await db.HospitalPaymentLinks.AsNoTracking().SingleAsync(x => x.Id == link.Id);
        Assert.Equal(HospitalPaymentLink.StatusCancelled, dbLink.Status);
        Assert.NotNull(dbLink.GatewayCancelledAtUtc);
    }

    // 7. Attempting to revoke a paid link
    [Fact]
    public async Task Case07_RevokePaidLink_ReconcilesPaymentInsteadOfCancelling_AndReturns409()
    {
        const decimal total = 510.25m;
        var linkId = string.Empty;
        var gwOrderId = "ord_paid_c7";
        var gwPaymentId = "cfpay_paid_c7";
        var cancelPostCount = 0;

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/cancel", StringComparison.Ordinal))
            {
                cancelPostCount++;
                return StubHttpMessageHandler.Json(new { message = "should not cancel paid link" }, HttpStatusCode.BadRequest);
            }
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson((gwOrderId, total, "PAID"));
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(linkId, total, "PAID", total);
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{gwOrderId}/payments/{gwPaymentId}", StringComparison.Ordinal))
                return StubHttpMessageHandler.Json(new
                {
                    cf_payment_id = gwPaymentId,
                    order_id = gwOrderId,
                    payment_status = "SUCCESS",
                    payment_amount = total,
                    payment_currency = "INR",
                    payment_time = DateTimeOffset.UtcNow.ToString("o")
                });
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{gwOrderId}/payments", StringComparison.Ordinal))
                return CashfreeOrderPaymentsJson(gwOrderId, (gwPaymentId, total, "SUCCESS"));
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{gwOrderId}", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.Json(new
                {
                    order_id = gwOrderId,
                    cf_order_id = $"cf_{gwOrderId}",
                    order_amount = total,
                    order_currency = "INR",
                    order_status = "PAID"
                });
            }
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C7", total, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var link = SeedLink(db, hosp, branch, patient, bill, cred, total, status: HospitalPaymentLink.StatusActive);
        linkId = link.GatewayLinkId!;

        var pharmacist = TestCmsFixture.MakeUser(107, "Pharmacist", hosp.Id, branch.Id);
        var linkCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, pharmacist);
        var res = await linkCtrl.Revoke(link.Id, "Staff clicked revoke late", CancellationToken.None);

        Assert.Equal(409, TestCmsFixture.StatusCodeOf(res));
        Assert.Equal(0, cancelPostCount);
        var body = TestCmsFixture.JsonBodyOf(res);
        Assert.True(ReadBool(body, "paymentConfirmed"));
        Assert.Contains(ReadString(body, "code"), new[] { "LINK_ALREADY_PAID", "PAYMENT_RECEIVED_DURING_CANCELLATION" });

        var freshBill = await db.Billings.AsNoTracking().SingleAsync(x => x.Id == bill.Id);
        Assert.Equal("Paid", freshBill.Status);
        var balSvc7 = scope.ServiceProvider.GetRequiredService<HospitalInvoiceBalanceService>();
        Assert.Equal(total, await balSvc7.CalculateNetPaidAsync(hosp.Id, bill.Id));
    }

    // 8. Partially paid payment link
    [Fact]
    public async Task Case08_PartiallyPaidLink_AllocatesPartialPaymentAndReleasesCancellableRemainder()
    {
        const decimal total = 500.00m;
        const decimal firstPaid = 200.00m;
        var linkId = string.Empty;
        var partialOrderId = "ord_part_c8";
        var partialPayId = "cfpay_part_c8";
        var cancelledRemotely = false;

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson((partialOrderId, firstPaid, "PAID"));
            if (req.Method == HttpMethod.Post && path.EndsWith($"/links/{linkId}/cancel", StringComparison.Ordinal))
            {
                cancelledRemotely = true;
                return CashfreeLinkJson(linkId, total, "CANCELLED", firstPaid);
            }
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(linkId, total, cancelledRemotely ? "CANCELLED" : "PARTIALLY_PAID", firstPaid);
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{partialOrderId}/payments/{partialPayId}", StringComparison.Ordinal))
                return StubHttpMessageHandler.Json(new
                {
                    cf_payment_id = partialPayId,
                    order_id = partialOrderId,
                    payment_status = "SUCCESS",
                    payment_amount = firstPaid,
                    payment_currency = "INR",
                    payment_time = DateTimeOffset.UtcNow.ToString("o")
                });
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{partialOrderId}/payments", StringComparison.Ordinal))
                return CashfreeOrderPaymentsJson(partialOrderId, (partialPayId, firstPaid, "SUCCESS"));
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{partialOrderId}", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.Json(new
                {
                    order_id = partialOrderId,
                    cf_order_id = $"cf_{partialOrderId}",
                    order_amount = firstPaid,
                    order_currency = "INR",
                    order_status = "PAID"
                });
            }
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C8", total, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var link = SeedLink(db, hosp, branch, patient, bill, cred, total, status: HospitalPaymentLink.StatusActive);
        linkId = link.GatewayLinkId!;

        var pharmacist = TestCmsFixture.MakeUser(108, "Pharmacist", hosp.Id, branch.Id);
        var linkCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, pharmacist);

        // Reconcile while PARTIALLY_PAID: allocates 200, leaves 300 reserved.
        var rec = await linkCtrl.Reconcile(link.Id, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(rec));
        var recBody = TestCmsFixture.JsonBodyOf(rec);
        Assert.Equal(HospitalPaymentLink.StatusPartiallyPaid, ReadString(recBody, "status"));
        Assert.Equal(firstPaid, ReadDecimal(recBody, "paidAmount"));
        Assert.Equal(300m, ReadDecimal(recBody, "reservedAmount"));
        Assert.Equal(0m, ReadDecimal(recBody, "availableAmount"));

        // Revoke cancels unpaid remainder while preserving 200 payment.
        var rev = await linkCtrl.Revoke(link.Id, "Collect balance at counter", CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(rev));
        var revBody = TestCmsFixture.JsonBodyOf(rev);
        Assert.True(ReadBool(revBody, "partialPaymentConfirmed"));
        Assert.True(ReadBool(revBody, "reservationReleased"));
        Assert.Equal(300m, ReadDecimal(revBody, "availableAmount"));

        var freshBill = await db.Billings.AsNoTracking().SingleAsync(x => x.Id == bill.Id);
        Assert.Equal("PartiallyPaid", freshBill.Status);
        var balSvc8 = scope.ServiceProvider.GetRequiredService<HospitalInvoiceBalanceService>();
        Assert.Equal(firstPaid, await balSvc8.CalculateNetPaidAsync(hosp.Id, bill.Id));
    }

    // 9. QR generation after safe reservation release + blocking on genuinely active link
    [Fact]
    public async Task Case09_QrGeneration_AutoReconcilesStuckCreatingExpiredLink_AndBlocksActiveLink()
    {
        const decimal amount1 = 398.48m;
        const decimal amount2 = 420.00m;
        var staleLinkId = string.Empty;
        var activeLinkId = string.Empty;
        string? createdQrGwId = null;

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{staleLinkId}", StringComparison.Ordinal))
                return StubHttpMessageHandler.Json(new { code = "link_not_found" }, HttpStatusCode.NotFound);
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{activeLinkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson();
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{activeLinkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(activeLinkId, amount2, "ACTIVE", 0m);
            if (req.Method == HttpMethod.Post && path.EndsWith("/orders", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                createdQrGwId = doc.RootElement.GetProperty("order_id").GetString();
                var amt = doc.RootElement.GetProperty("order_amount").GetDecimal();
                return StubHttpMessageHandler.Json(new
                {
                    order_id = createdQrGwId,
                    cf_order_id = $"cf_{createdQrGwId}",
                    order_amount = amt,
                    order_currency = "INR",
                    order_status = "ACTIVE",
                    payment_session_id = $"session_{createdQrGwId}",
                    order_expiry_time = DateTimeOffset.UtcNow.AddMinutes(30).ToString("o")
                });
            }
            if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.Ordinal))
                return StubHttpMessageHandler.Json(Array.Empty<object>());
            if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.Ordinal))
            {
                var oid = path.Split('/').Last();
                return StubHttpMessageHandler.Json(new
                {
                    order_id = oid,
                    cf_order_id = $"cf_{oid}",
                    order_amount = amount1,
                    order_currency = "INR",
                    order_status = "ACTIVE",
                    payment_session_id = $"session_{oid}",
                    order_expiry_time = DateTimeOffset.UtcNow.AddMinutes(30).ToString("o")
                });
            }
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, doctor, appt, bill1) = fixture.SeedHospitalInvoice(db, "C9A", amount1, "Pharmacy");
        var bill2 = new Billing
        {
            InvoiceNumber = $"BILL-C9B-{Random.Shared.Next(1000, 9999)}",
            BillingType = "Pharmacy",
            AppointmentId = appt.Id,
            PatientId = patient.Id,
            DoctorId = doctor.Id,
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            SubTotal = amount2,
            TotalAmount = amount2,
            Status = "Pending"
        };
        db.Billings.Add(bill2);
        await db.SaveChangesAsync();
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);

        var staleLink = SeedLink(db, hosp, branch, patient, bill1, cred, amount1,
            status: HospitalPaymentLink.StatusCreating, expiresAtUtc: DateTime.UtcNow.AddHours(-1));
        staleLinkId = staleLink.GatewayLinkId!;

        var activeLink = SeedLink(db, hosp, branch, patient, bill2, cred, amount2,
            status: HospitalPaymentLink.StatusActive, expiresAtUtc: DateTime.UtcNow.AddHours(10));
        activeLinkId = activeLink.GatewayLinkId!;

        var pharmacist = TestCmsFixture.MakeUser(109, "Pharmacist", hosp.Id, branch.Id);
        var qrCtrl = TestCmsFixture.CreateHospitalPaymentQrsController(scope.ServiceProvider, pharmacist);

        // Part A: Stuck Creating(Expired) link auto-reconciled -> QR succeeds with 200!
        var qrOk = await qrCtrl.Create(new HospitalPaymentQrsController.CreateQrRequest
        {
            BillingId = bill1.Id,
            Amount = amount1,
            IdempotencyKey = Guid.NewGuid().ToString("N")
        }, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(qrOk));
        Assert.False(string.IsNullOrWhiteSpace(createdQrGwId));

        // Part B: Genuinely active link holding bill2 -> 409 with structured ACTIVE_PAYMENT_LINK_RESERVING_BALANCE
        var qrBlocked = await qrCtrl.Create(new HospitalPaymentQrsController.CreateQrRequest
        {
            BillingId = bill2.Id,
            Amount = amount2,
            IdempotencyKey = Guid.NewGuid().ToString("N")
        }, CancellationToken.None);
        Assert.Equal(409, TestCmsFixture.StatusCodeOf(qrBlocked));
        var blockBody = TestCmsFixture.JsonBodyOf(qrBlocked);
        Assert.Equal("ACTIVE_PAYMENT_LINK_RESERVING_BALANCE", ReadString(blockBody, "code"));
        Assert.Equal(amount2, ReadDecimal(blockBody, "reservedPaymentLinkAmount"));
        Assert.Equal(0m, ReadDecimal(blockBody, "availableAmount"));
    }

    // 10. Manual payment after safe reservation release + explicit Billing/reconcile-reservations
    [Fact]
    public async Task Case10_ManualPayment_AutoReconcilesStaleLinkAndUnblocksCollection()
    {
        const decimal total = 398.48m;
        var staleLinkId = string.Empty;
        var activeLinkId = string.Empty;

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{staleLinkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson();
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{staleLinkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(staleLinkId, total, "EXPIRED", 0m);
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{activeLinkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson();
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{activeLinkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(activeLinkId, total, "ACTIVE", 0m);
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, doctor, appt, billStale) = fixture.SeedHospitalInvoice(db, "C10A", total, "Pharmacy");
        var billActive = new Billing
        {
            InvoiceNumber = $"BILL-C10B-{Random.Shared.Next(1000, 9999)}",
            BillingType = "Pharmacy",
            AppointmentId = appt.Id,
            PatientId = patient.Id,
            DoctorId = doctor.Id,
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            SubTotal = total,
            TotalAmount = total,
            Status = "Pending"
        };
        db.Billings.Add(billActive);
        await db.SaveChangesAsync();
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);

        var staleLink = SeedLink(db, hosp, branch, patient, billStale, cred, total,
            status: HospitalPaymentLink.StatusCreating, expiresAtUtc: DateTime.UtcNow.AddMinutes(-25));
        staleLinkId = staleLink.GatewayLinkId!;

        var activeLink = SeedLink(db, hosp, branch, patient, billActive, cred, total,
            status: HospitalPaymentLink.StatusActive, expiresAtUtc: DateTime.UtcNow.AddHours(6));
        activeLinkId = activeLink.GatewayLinkId!;

        var pharmacist = TestCmsFixture.MakeUser(110, "Pharmacist", hosp.Id, branch.Id);
        var billCtrl = TestCmsFixture.CreateBillingController(scope.ServiceProvider, pharmacist);

        // Active online reservation still blocks silent manual override -> 409!
        var blocked = await billCtrl.UpdatePayment(billActive.Id, new PatientPortalPaymentDto
        {
            PaymentMode = "Cash",
            Amount = total,
            ReferenceNumber = "Counter Cash"
        });
        Assert.Equal(409, TestCmsFixture.StatusCodeOf(blocked));

        // Explicit reconcile endpoint evaluates stale link cleanly and updates availability.
        var recRes = await billCtrl.ReconcileReservations(billStale.Id, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(recRes));
        var recBody = TestCmsFixture.JsonBodyOf(recRes);
        Assert.Equal(total, ReadDecimal(recBody, "availableAmount"));

        // Manual Cash payment now completes cleanly (and also works directly via auto-reconcile in UpdatePayment).
        var paidOk = await billCtrl.UpdatePayment(billStale.Id, new PatientPortalPaymentDto
        {
            PaymentMode = "Cash",
            Amount = total,
            ReferenceNumber = "Counter Cash"
        });
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(paidOk));
        var updatedBill = await db.Billings.AsNoTracking().SingleAsync(x => x.Id == billStale.Id);
        Assert.Equal("Paid", updatedBill.Status);
        var balSvc10 = scope.ServiceProvider.GetRequiredService<HospitalInvoiceBalanceService>();
        Assert.Equal(total, await balSvc10.CalculateNetPaidAsync(hosp.Id, billStale.Id));
    }

    // 11. Partial manual payment
    [Fact]
    public async Task Case11_PartialManualPayment_SupportsPartialAndPreventsOverpaymentOverReservation()
    {
        const decimal total = 500.00m;
        const decimal reserved = 200.00m;
        var activeLinkId = string.Empty;

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{activeLinkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson();
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{activeLinkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(activeLinkId, reserved, "ACTIVE", 0m);
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C11", total, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var activeLink = SeedLink(db, hosp, branch, patient, bill, cred, reserved, status: HospitalPaymentLink.StatusActive);
        activeLinkId = activeLink.GatewayLinkId!;

        var pharmacist = TestCmsFixture.MakeUser(111, "Pharmacist", hosp.Id, branch.Id);
        var billCtrl = TestCmsFixture.CreateBillingController(scope.ServiceProvider, pharmacist);

        // Attempt 350 when only 300 is unreserved -> 409
        var overRes = await billCtrl.UpdatePayment(bill.Id, new PatientPortalPaymentDto
        {
            PaymentMode = "Cash",
            Amount = 350m,
            ReferenceNumber = "Partial overage"
        });
        Assert.Equal(409, TestCmsFixture.StatusCodeOf(overRes));

        // Pay partial 150 Cash -> 200, Partially Paid
        var p1 = await billCtrl.UpdatePayment(bill.Id, new PatientPortalPaymentDto
        {
            PaymentMode = "Cash",
            Amount = 150m,
            ReferenceNumber = "Cash part 1"
        });
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(p1));
        var p1Body = TestCmsFixture.JsonBodyOf(p1);
        Assert.Equal("PartiallyPaid", ReadString(p1Body, "status"));
        Assert.Equal(150m, ReadDecimal(p1Body, "paidAmount"));
        Assert.Equal(150m, ReadDecimal(p1Body, "availableAmount"));

        // Pay remaining unreserved 150 Card -> 200, PaidAmount=300, Available=0
        var p2 = await billCtrl.UpdatePayment(bill.Id, new PatientPortalPaymentDto
        {
            PaymentMode = "Card",
            Amount = 150m,
            ReferenceNumber = "POS-9911"
        });
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(p2));
        var p2Body = TestCmsFixture.JsonBodyOf(p2);
        Assert.Equal(300m, ReadDecimal(p2Body, "paidAmount"));
        Assert.Equal(0m, ReadDecimal(p2Body, "availableAmount"));
    }

    // 12. Multiple reservations for one invoice (centralized balance calculation)
    [Fact]
    public async Task Case12_MultipleReservationsForOneInvoice_CentralizedBalanceCalculationExact()
    {
        using var fixture = new TestCmsFixture("Live");
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var balanceService = scope.ServiceProvider.GetRequiredService<HospitalInvoiceBalanceService>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C12", 1000m, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);

        // Confirmed billing manual payment of 100
        db.BillingPaymentTransactions.Add(new BillingPaymentTransaction
        {
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            BillingId = bill.Id,
            Amount = 100m,
            PaymentMethod = "Cash",
            ReferenceNumber = "M1",
            Status = "Paid",
            CreatedAt = DateTime.UtcNow.AddHours(-3),
            PaidAt = DateTime.UtcNow.AddHours(-3)
        });
        await db.SaveChangesAsync();

        // Active link reserving 300
        SeedLink(db, hosp, branch, patient, bill, cred, 300m, status: HospitalPaymentLink.StatusActive);

        // PartiallyPaid link of 400 with 150 already paid -> 250 remaining reserved
        SeedLink(db, hosp, branch, patient, bill, cred, 400m,
            status: HospitalPaymentLink.StatusPartiallyPaid, gatewayStatus: "PARTIALLY_PAID", paidAmount: 150m);
        db.BillingPaymentTransactions.Add(new BillingPaymentTransaction
        {
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            BillingId = bill.Id,
            Amount = 150m,
            PaymentMethod = "Cashfree Payment Link",
            ReferenceNumber = "cfpay_part_m",
            Status = "Paid",
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            PaidAt = DateTime.UtcNow.AddHours(-1)
        });
        await db.SaveChangesAsync();

        // Pending QR order reserving 150
        SeedOrder(db, hosp, branch, patient, bill, cred, 150m, status: "Pending", isQr: true);

        // Confirmed terminal expired link of 200 -> 0 reserved
        SeedLink(db, hosp, branch, patient, bill, cred, 200m,
            status: HospitalPaymentLink.StatusExpired, gatewayStatus: "EXPIRED",
            reconciledAtUtc: DateTime.UtcNow.AddMinutes(-10),
            expiresAtUtc: DateTime.UtcNow.AddHours(-2));

        var (calc, error) = await balanceService.CalculateAsync(hosp.Id, bill);
        Assert.Null(error);
        Assert.NotNull(calc);
        Assert.Equal(250m, calc!.AlreadyPaid);
        Assert.Equal(750m, calc.Outstanding);
        Assert.Equal(550m, calc.LinkReserved);
        Assert.Equal(150m, calc.OrderReserved);
        Assert.Equal(700m, calc.TotalReserved);
        Assert.Equal(50m, calc.Available);
    }

    // 13. Duplicate QR generation requests
    [Fact]
    public async Task Case13_DuplicateQrRequests_SameKeyIdempotent_DifferentKeyBlockedBy409()
    {
        const decimal total = 275.00m;
        var gatewayOrderCreateCount = 0;
        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path.EndsWith("/orders", StringComparison.Ordinal))
            {
                gatewayOrderCreateCount++;
                using var doc = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                var orderId = doc.RootElement.GetProperty("order_id").GetString();
                return StubHttpMessageHandler.Json(new
                {
                    order_id = orderId,
                    cf_order_id = $"cf_{orderId}",
                    order_amount = total,
                    order_currency = "INR",
                    order_status = "ACTIVE",
                    payment_session_id = $"sess_{orderId}",
                    order_expiry_time = DateTimeOffset.UtcNow.AddMinutes(30).ToString("o")
                });
            }
            if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.Ordinal))
                return StubHttpMessageHandler.Json(Array.Empty<object>());
            if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.Ordinal))
            {
                var orderId = path.Split('/').Last();
                return StubHttpMessageHandler.Json(new
                {
                    order_id = orderId,
                    cf_order_id = $"cf_{orderId}",
                    order_amount = total,
                    order_currency = "INR",
                    order_status = "ACTIVE",
                    payment_session_id = $"sess_{orderId}",
                    order_expiry_time = DateTimeOffset.UtcNow.AddMinutes(30).ToString("o")
                });
            }
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, _, _, _, bill) = fixture.SeedHospitalInvoice(db, "C13", total, "Pharmacy");
        fixture.SeedSharedCredentials(db, hosp.Id);
        var pharmacist = TestCmsFixture.MakeUser(113, "Pharmacist", hosp.Id, branch.Id);
        var qrCtrl = TestCmsFixture.CreateHospitalPaymentQrsController(scope.ServiceProvider, pharmacist);

        var stableKey = Guid.NewGuid().ToString("N");
        var r1 = await qrCtrl.Create(new HospitalPaymentQrsController.CreateQrRequest
        {
            BillingId = bill.Id,
            Amount = total,
            IdempotencyKey = stableKey
        }, CancellationToken.None);
        var r2 = await qrCtrl.Create(new HospitalPaymentQrsController.CreateQrRequest
        {
            BillingId = bill.Id,
            Amount = total,
            IdempotencyKey = stableKey
        }, CancellationToken.None);

        Assert.Equal(200, TestCmsFixture.StatusCodeOf(r1));
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(r2));
        Assert.Equal(1, gatewayOrderCreateCount);
        Assert.Equal(
            ReadString(TestCmsFixture.JsonBodyOf(r1), "localOrderId"),
            ReadString(TestCmsFixture.JsonBodyOf(r2), "localOrderId"));

        // Different idempotency key for identical pending QR amount reuses existing order cleanly (0 extra gateway calls);
        // different conflicting amount is rejected with 409!
        var r3 = await qrCtrl.Create(new HospitalPaymentQrsController.CreateQrRequest
        {
            BillingId = bill.Id,
            Amount = total,
            IdempotencyKey = Guid.NewGuid().ToString("N")
        }, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(r3));
        Assert.Equal(
            ReadString(TestCmsFixture.JsonBodyOf(r1), "localOrderId"),
            ReadString(TestCmsFixture.JsonBodyOf(r3), "localOrderId"));
        Assert.Equal(1, gatewayOrderCreateCount);

        var r4 = await qrCtrl.Create(new HospitalPaymentQrsController.CreateQrRequest
        {
            BillingId = bill.Id,
            Amount = 100.00m,
            IdempotencyKey = Guid.NewGuid().ToString("N")
        }, CancellationToken.None);
        Assert.Equal(409, TestCmsFixture.StatusCodeOf(r4));
        Assert.Equal(1, gatewayOrderCreateCount);
    }

    // 14. Concurrent manual and online payments
    [Fact]
    public async Task Case14_ConcurrentManualAndOnlineQr_PreventDoublePaymentOrOverReservation()
    {
        const decimal total = 400.00m;
        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/orders", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                var orderId = doc.RootElement.GetProperty("order_id").GetString();
                return StubHttpMessageHandler.Json(new
                {
                    order_id = orderId,
                    cf_order_id = $"cf_{orderId}",
                    order_amount = total,
                    order_currency = "INR",
                    order_status = "ACTIVE",
                    payment_session_id = $"sess_{orderId}",
                    order_expiry_time = DateTimeOffset.UtcNow.AddMinutes(30).ToString("o")
                });
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.Contains("/orders/", StringComparison.Ordinal))
            {
                var orderId = req.RequestUri!.AbsolutePath.Split('/').Last();
                return StubHttpMessageHandler.Json(new
                {
                    order_id = orderId,
                    cf_order_id = $"cf_{orderId}",
                    order_amount = total,
                    order_currency = "INR",
                    order_status = "ACTIVE",
                    payment_session_id = $"sess_{orderId}",
                    order_expiry_time = DateTimeOffset.UtcNow.AddMinutes(30).ToString("o")
                });
            }
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        int hospId;
        int branchId;
        int billId;
        using (var seedScope = fixture.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var (hosp, branch, _, _, _, bill) = fixture.SeedHospitalInvoice(db, "C14", total, "Pharmacy");
            fixture.SeedSharedCredentials(db, hosp.Id);
            hospId = hosp.Id;
            branchId = branch.Id ?? 0;
            billId = bill.Id;
        }

        var pharmacist = TestCmsFixture.MakeUser(114, "Pharmacist", hospId, branchId);
        var gate = new ManualResetEventSlim(false);

        var tManual = Task.Run(async () =>
        {
            gate.Wait();
            using var s = fixture.CreateScope();
            var bc = TestCmsFixture.CreateBillingController(s.ServiceProvider, pharmacist);
            return TestCmsFixture.StatusCodeOf(await bc.UpdatePayment(billId, new PatientPortalPaymentDto
            {
                PaymentMode = "Cash",
                Amount = total,
                ReferenceNumber = "Concurrent Cash"
            }));
        });

        var tQr = Task.Run(async () =>
        {
            gate.Wait();
            using var s = fixture.CreateScope();
            var qc = TestCmsFixture.CreateHospitalPaymentQrsController(s.ServiceProvider, pharmacist);
            return TestCmsFixture.StatusCodeOf(await qc.Create(new HospitalPaymentQrsController.CreateQrRequest
            {
                BillingId = billId,
                Amount = total,
                IdempotencyKey = Guid.NewGuid().ToString("N")
            }, CancellationToken.None));
        });

        gate.Set();
        var codes = await Task.WhenAll(tManual, tQr);
        Assert.Contains(200, codes);

        using var verifyScope = fixture.CreateScope();
        var vdb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var balSvc = verifyScope.ServiceProvider.GetRequiredService<HospitalInvoiceBalanceService>();
        var latestBill = await vdb.Billings.AsNoTracking().SingleAsync(b => b.Id == billId);
        var (bal, _) = await balSvc.CalculateAsync(hospId, latestBill);
        Assert.NotNull(bal);
        Assert.True(bal!.AlreadyPaid + bal.TotalReserved <= total,
            $"Financial overrun detected: Paid={bal.AlreadyPaid}, Reserved={bal.TotalReserved}, Total={total}");
    }

    // 15. Successful payment received during cancellation
    [Fact]
    public async Task Case15_SuccessfulPaymentReceivedDuringCancellation_PreservesPaymentAndAllocates()
    {
        const decimal total = 320.00m;
        var linkId = string.Empty;
        var gwOrderId = "ord_race_c15";
        var gwPayId = "cfpay_race_c15";
        var inspectCalls = 0;

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}", StringComparison.Ordinal))
            {
                inspectCalls++;
                // First pre-check looks ACTIVE, but right as cancellation completes (or /cancel conflict -> recheck), Cashfree reports PAID!
                return CashfreeLinkJson(linkId, total, inspectCalls == 1 ? "ACTIVE" : "PAID", inspectCalls == 1 ? 0m : total);
            }
            if (req.Method == HttpMethod.Post && path.EndsWith($"/links/{linkId}/cancel", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.Json(new
                {
                    code = "link_already_paid",
                    type = "invalid_request_error",
                    message = "Payment link has already been paid"
                }, HttpStatusCode.BadRequest);
            }
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson((gwOrderId, total, "PAID"));
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{gwOrderId}/payments/{gwPayId}", StringComparison.Ordinal))
                return StubHttpMessageHandler.Json(new
                {
                    cf_payment_id = gwPayId,
                    order_id = gwOrderId,
                    payment_status = "SUCCESS",
                    payment_amount = total,
                    payment_currency = "INR",
                    payment_time = DateTimeOffset.UtcNow.ToString("o")
                });
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{gwOrderId}/payments", StringComparison.Ordinal))
                return CashfreeOrderPaymentsJson(gwOrderId, (gwPayId, total, "SUCCESS"));
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{gwOrderId}", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.Json(new
                {
                    order_id = gwOrderId,
                    cf_order_id = $"cf_{gwOrderId}",
                    order_amount = total,
                    order_currency = "INR",
                    order_status = "PAID"
                });
            }
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C15", total, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var link = SeedLink(db, hosp, branch, patient, bill, cred, total, status: HospitalPaymentLink.StatusActive);
        linkId = link.GatewayLinkId!;

        var pharmacist = TestCmsFixture.MakeUser(115, "Pharmacist", hosp.Id, branch.Id);
        var linkCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, pharmacist);
        var revokeRes = await linkCtrl.Revoke(link.Id, "User clicked cancel as customer paid", CancellationToken.None);

        Assert.Equal(409, TestCmsFixture.StatusCodeOf(revokeRes));
        var body = TestCmsFixture.JsonBodyOf(revokeRes);
        Assert.True(ReadBool(body, "paymentConfirmed"));
        Assert.Contains(ReadString(body, "code"), new[] { "PAYMENT_RECEIVED_DURING_CANCELLATION", "LINK_ALREADY_PAID" });

        var freshBill = await db.Billings.AsNoTracking().SingleAsync(x => x.Id == bill.Id);
        Assert.Equal("Paid", freshBill.Status);
        var balSvc7 = scope.ServiceProvider.GetRequiredService<HospitalInvoiceBalanceService>();
        Assert.Equal(total, await balSvc7.CalculateNetPaidAsync(hosp.Id, bill.Id));
    }

    // 16. Delayed, duplicate, and out-of-order webhooks
    [Fact]
    public async Task Case16_Webhooks_DelayedPaid_DuplicateReplay_AndOutOfOrderTerminalAfterPaid()
    {
        const decimal total = 440.00m;
        var linkId = string.Empty;
        var gwOrderId = "ord_wh_c16";
        var gwPayId = "cfpay_wh_c16";
        var gatewayLinkState = "PAID";
        var gatewayPaidAmount = total;

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson((gwOrderId, total, "PAID"));
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(linkId, total, gatewayLinkState, gatewayPaidAmount);
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{gwOrderId}/payments/{gwPayId}", StringComparison.Ordinal))
                return StubHttpMessageHandler.Json(new
                {
                    cf_payment_id = gwPayId,
                    order_id = gwOrderId,
                    payment_status = "SUCCESS",
                    payment_amount = total,
                    payment_currency = "INR",
                    payment_time = DateTimeOffset.UtcNow.ToString("o")
                });
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{gwOrderId}/payments", StringComparison.Ordinal))
                return CashfreeOrderPaymentsJson(gwOrderId, (gwPayId, total, "SUCCESS"));
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{gwOrderId}", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.Json(new
                {
                    order_id = gwOrderId,
                    cf_order_id = $"cf_{gwOrderId}",
                    order_amount = total,
                    order_currency = "INR",
                    order_status = "PAID"
                });
            }
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C16", total, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var link = SeedLink(db, hosp, branch, patient, bill, cred, total, status: HospitalPaymentLink.StatusActive);
        linkId = link.GatewayLinkId!;

        async Task<(int Status, JsonElement Body)> DispatchLinkWebhookAsync(string linkStatus, string? eventTimeSuffix = null)
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "PAYMENT_LINK_EVENT",
                event_time = eventTimeSuffix ?? DateTimeOffset.UtcNow.ToString("o"),
                data = new
                {
                    link_id = linkId,
                    cf_link_id = link.CfLinkId,
                    link_status = linkStatus,
                    link_amount = total,
                    link_currency = "INR",
                    order = new
                    {
                        order_id = gwOrderId,
                        payment_id = gwPayId,
                        transaction_id = gwPayId
                    }
                }
            });
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var sig = TestCmsFixture.SignWebhook(WebhookSecret, payload, ts);
            var whCtrl = TestCmsFixture.CreateUnifiedWebhookController(scope.ServiceProvider);
            whCtrl.ControllerContext = new ControllerContext
            {
                HttpContext = TestCmsFixture.BuildWebhookHttpContext(payload, sig, ts.ToString())
            };
            var result = await whCtrl.Receive("Live", CancellationToken.None);
            return (TestCmsFixture.StatusCodeOf(result), TestCmsFixture.JsonBodyOf(result));
        }

        // 1) Delayed PAID webhook allocates cleanly
        var (s1, b1) = await DispatchLinkWebhookAsync("PAID");
        Assert.Equal(200, s1);
        Assert.True(ReadBool(b1, "financialProcessingConfirmed"));
        Assert.False(ReadBool(b1, "duplicate"));

        // 2) Duplicate PAID webhook replay -> idempotent, zero duplicate BillingPaymentTransaction
        var (s2, b2) = await DispatchLinkWebhookAsync("PAID");
        Assert.Equal(200, s2);
        Assert.True(ReadBool(b2, "financialProcessingConfirmed"));

        // 3) Out-of-order EXPIRED event after Paid -> safely ignored, Paid preserved!
        gatewayLinkState = "EXPIRED";
        gatewayPaidAmount = 0m;
        var (s3, _) = await DispatchLinkWebhookAsync("EXPIRED", "2026-12-28T01:00:00Z");
        Assert.Equal(200, s3);

        var finalLink = await db.HospitalPaymentLinks.AsNoTracking().SingleAsync(x => x.Id == link.Id);
        Assert.Equal(HospitalPaymentLink.StatusPaid, finalLink.Status);
        var txCount = await db.BillingPaymentTransactions.CountAsync(x => x.BillingId == bill.Id);
        Assert.Equal(1, txCount);
    }

    // 17. Cashfree API timeout / network failure retains reservation safely
    [Fact]
    public async Task Case17_CashfreeApiTimeoutOrFailure_RetainsReservationSafely()
    {
        const decimal total = 350.00m;
        using var fixture = new TestCmsFixture("Live", httpResponder: _ =>
            throw new HttpRequestException("Simulated Cashfree TCP timeout"));

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C17", total, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var link = SeedLink(db, hosp, branch, patient, bill, cred, total,
            status: HospitalPaymentLink.StatusCreating, expiresAtUtc: DateTime.UtcNow.AddHours(-2));

        var pharmacist = TestCmsFixture.MakeUser(117, "Pharmacist", hosp.Id, branch.Id);
        var linkCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, pharmacist);
        var rec = await linkCtrl.Reconcile(link.Id, CancellationToken.None);
        Assert.Equal(502, TestCmsFixture.StatusCodeOf(rec));

        var rev = await linkCtrl.Revoke(link.Id, null, CancellationToken.None);
        Assert.Equal(502, TestCmsFixture.StatusCodeOf(rev));

        // Reservation must NEVER be silently cleared on gateway failure.
        var payCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, pharmacist);
        var ordersJson = TestCmsFixture.JsonBodyOf(await payCtrl.GetBillingOrders(bill.Id, CancellationToken.None));
        Assert.Equal(total, ReadDecimal(ordersJson, "reservedAmount"));
        Assert.Equal(0m, ReadDecimal(ordersJson, "availableAmount"));
    }

    // 18 & 19. Authorized Pharmacist / Receptionist reconciliation & Permission filter / Unauthorized denial
    [Fact]
    public async Task Case18And19_Authorization_PermittedRolesSucceed_DeniedAndUnauthorizedBlocked403()
    {
        // Verify controller/action Authorize attributes do not lock Reconcile to Admin only.
        var classAuth = typeof(HospitalPaymentLinksController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(classAuth);
        Assert.Contains("Pharmacist", classAuth!.Roles!);
        Assert.Contains("Receptionist", classAuth.Roles!);
        Assert.Contains("Admin", classAuth.Roles!);
        var reconcileMethod = typeof(HospitalPaymentLinksController).GetMethod(nameof(HospitalPaymentLinksController.Reconcile))!;
        Assert.Null(reconcileMethod.GetCustomAttribute<AuthorizeAttribute>());

        const decimal total = 260.00m;
        var phLinkId = string.Empty;
        var opLinkId = string.Empty;

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith("/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson();
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{phLinkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(phLinkId, total, "ACTIVE");
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{opLinkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(opLinkId, total, "ACTIVE");
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, doctor, appt, phBill) = fixture.SeedHospitalInvoice(db, "C18P", total, "Pharmacy");
        var opBill = new Billing
        {
            InvoiceNumber = $"BILL-OP-{Random.Shared.Next(1000, 9999)}",
            BillingType = "OP",
            AppointmentId = appt.Id,
            PatientId = patient.Id,
            DoctorId = doctor.Id,
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            SubTotal = total,
            TotalAmount = total,
            Status = "Pending"
        };
        db.Billings.Add(opBill);
        await db.SaveChangesAsync();

        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var phLink = SeedLink(db, hosp, branch, patient, phBill, cred, total);
        var opLink = SeedLink(db, hosp, branch, patient, opBill, cred, total);
        phLinkId = phLink.GatewayLinkId!;
        opLinkId = opLink.GatewayLinkId!;

        // 1) Permitted Pharmacist reconciles Pharmacy link -> 200
        var pharmacist = TestCmsFixture.MakeUser(118, "Pharmacist", hosp.Id, branch.Id);
        var phCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, pharmacist);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(await phCtrl.Reconcile(phLink.Id, CancellationToken.None)));

        // 2) Pharmacist attempting OP link -> ForbidResult (403)
        var phOnOp = await phCtrl.Reconcile(opLink.Id, CancellationToken.None);
        Assert.IsType<ForbidResult>(phOnOp);
        Assert.Equal(403, TestCmsFixture.StatusCodeOf(phOnOp));

        // 3) Permitted Receptionist reconciles OP link -> 200
        var receptionist = TestCmsFixture.MakeUser(119, "Receptionist", hosp.Id, branch.Id);
        var recCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, receptionist);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(await recCtrl.Reconcile(opLink.Id, CancellationToken.None)));

        // 4) Unauthorized role (Doctor) -> Forbid (403 context from controller checks)
        var doctorUser = TestCmsFixture.MakeUser(120, "Doctor", hosp.Id, branch.Id);
        var docCtrl = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, doctorUser);
        var docRes = await docCtrl.Reconcile(phLink.Id, CancellationToken.None);
        Assert.True(TestCmsFixture.StatusCodeOf(docRes) == 403 || docRes is ForbidResult);

        // 5) RequirePermissionFilter denies Pharmacist if UserPermissions explicitly sets CanCreate=false on POST
        var deniedUser = new User
        {
            Name = "Denied Pharmacist",
            Email = "denied@pulseleef.com",
            Role = "Pharmacist",
            HospitalId = hosp.Id,
            BranchId = branch.Id
        };
        db.Users.Add(deniedUser);
        await db.SaveChangesAsync();
        db.UserPermissions.Add(new UserPermission
        {
            UserId = deniedUser.Id,
            HospitalId = hosp.Id,
            Module = "Billing",
            CanView = true,
            CanCreate = false,
            CanEdit = true,
            CanDelete = false,
            AssignedByUserId = deniedUser.Id
        });
        await db.SaveChangesAsync();

        var httpContext = new DefaultHttpContext
        {
            User = TestCmsFixture.MakeUser(deniedUser.Id, "Pharmacist", hosp.Id, branch.Id)
        };
        httpContext.Request.Method = "POST";
        var authCtx = new AuthorizationFilterContext(
            new ActionContext(httpContext, new RouteData(), new ActionDescriptor()),
            new List<IFilterMetadata>());
        var filter = new RequirePermissionFilter("Billing", db);
        await filter.OnAuthorizationAsync(authCtx);
        Assert.NotNull(authCtx.Result);
        Assert.Equal(403, TestCmsFixture.StatusCodeOf(authCtx.Result!));
    }

    // 20. Cross-hospital and cross-branch isolation
    [Fact]
    public async Task Case20_CrossHospitalAndCrossBranchAccess_RejectedAcrossAllEndpoints()
    {
        const decimal total = 330.00m;
        using var fixture = new TestCmsFixture("Live");
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var (hosp1, branch1A, patient1, _, _, bill1) = fixture.SeedHospitalInvoice(db, "H1", total, "Pharmacy");
        var branch1B = new Branch { HospitalId = hosp1.Id, Name = "Branch H1-B", Phone = "9000000002", IsActive = true };
        db.Branches.Add(branch1B);
        await db.SaveChangesAsync();

        var (hosp2, branch2A, _, _, _, _) = fixture.SeedHospitalInvoice(db, "H2", total, "Pharmacy");
        var (_, cred1) = fixture.SeedSharedCredentials(db, hosp1.Id);
        fixture.SeedSharedCredentials(db, hosp2.Id);
        var link1 = SeedLink(db, hosp1, branch1A, patient1, bill1, cred1, total);

        var otherBranchPharmacist = TestCmsFixture.MakeUser(121, "Pharmacist", hosp1.Id, branch1B.Id);
        var otherHospitalAdmin = TestCmsFixture.MakeUser(122, "Admin", hosp2.Id, branch2A.Id);

        // Cross-branch Pharmacist blocked (403/Forbid)
        var linkBranchB = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, otherBranchPharmacist);
        var qrBranchB = TestCmsFixture.CreateHospitalPaymentQrsController(scope.ServiceProvider, otherBranchPharmacist);
        var billBranchB = TestCmsFixture.CreateBillingController(scope.ServiceProvider, otherBranchPharmacist);

        Assert.IsType<ForbidResult>(await linkBranchB.Reconcile(link1.Id, CancellationToken.None));
        Assert.IsType<ForbidResult>(await linkBranchB.Revoke(link1.Id, null, CancellationToken.None));
        Assert.IsType<ForbidResult>(await linkBranchB.Get(link1.Id, CancellationToken.None));
        Assert.IsType<ForbidResult>(await qrBranchB.Create(new HospitalPaymentQrsController.CreateQrRequest
        {
            BillingId = bill1.Id,
            Amount = total,
            IdempotencyKey = Guid.NewGuid().ToString("N")
        }, CancellationToken.None));
        Assert.IsType<ForbidResult>(await billBranchB.ReconcileReservations(bill1.Id, CancellationToken.None));

        // Cross-hospital Admin gets NotFound (tenant-isolated query)
        var linkOtherHosp = TestCmsFixture.CreateHospitalPaymentLinksController(scope.ServiceProvider, otherHospitalAdmin);
        var qrOtherHosp = TestCmsFixture.CreateHospitalPaymentQrsController(scope.ServiceProvider, otherHospitalAdmin);
        Assert.Equal(404, TestCmsFixture.StatusCodeOf(await linkOtherHosp.Reconcile(link1.Id, CancellationToken.None)));
        Assert.Equal(404, TestCmsFixture.StatusCodeOf(await linkOtherHosp.Revoke(link1.Id, null, CancellationToken.None)));
        Assert.Equal(404, TestCmsFixture.StatusCodeOf(await qrOtherHosp.Create(new HospitalPaymentQrsController.CreateQrRequest
        {
            BillingId = bill1.Id,
            Amount = total,
            IdempotencyKey = Guid.NewGuid().ToString("N")
        }, CancellationToken.None)));
    }

    // 21. Background recovery of Creating, Expired, PartiallyPaid, Paid, and TerminationRequested with exponential backoff
    [Fact]
    public async Task Case21_BackgroundDiscoveryWorker_RecoversStuckLinksAndTerminationOrders_WithBackoff()
    {
        var linkCreatingId = string.Empty;
        var linkExpiredId = string.Empty;
        var linkFlakyId = string.Empty;
        var flakyCalls = 0;
        var termOrderGwId = string.Empty;

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkCreatingId}", StringComparison.Ordinal))
                return StubHttpMessageHandler.Json(new { code = "link_not_found" }, HttpStatusCode.NotFound);
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkExpiredId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson();
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkExpiredId}", StringComparison.Ordinal))
                return CashfreeLinkJson(linkExpiredId, 200m, "EXPIRED", 0m);
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkFlakyId}", StringComparison.Ordinal))
            {
                flakyCalls++;
                return StubHttpMessageHandler.Json(new { message = "transient error" }, HttpStatusCode.ServiceUnavailable);
            }
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{termOrderGwId}", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.Json(new
                {
                    order_id = termOrderGwId,
                    cf_order_id = $"cf_{termOrderGwId}",
                    order_amount = 180m,
                    order_currency = "INR",
                    order_status = "TERMINATED"
                });
            }
            if (req.Method == HttpMethod.Get && path.EndsWith($"/orders/{termOrderGwId}/payments", StringComparison.Ordinal))
                return StubHttpMessageHandler.Json(Array.Empty<object>());
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, doctor, appt, bill1) = fixture.SeedHospitalInvoice(db, "W1", 200m, "Pharmacy");
        Billing NewWorkerBill(string suffix, decimal amt) => new()
        {
            InvoiceNumber = $"BILL-{suffix}-{Random.Shared.Next(1000, 9999)}",
            BillingType = "Pharmacy",
            AppointmentId = appt.Id,
            PatientId = patient.Id,
            DoctorId = doctor.Id,
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            SubTotal = amt,
            TotalAmount = amt,
            Status = "Pending"
        };
        var bill2 = NewWorkerBill("W2", 200m);
        var bill3 = NewWorkerBill("W3", 200m);
        var bill4 = NewWorkerBill("W4", 180m);
        db.Billings.AddRange(bill2, bill3, bill4);
        await db.SaveChangesAsync();
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);

        var creatingLink = SeedLink(db, hosp, branch, patient, bill1, cred, 200m,
            status: HospitalPaymentLink.StatusCreating,
            createdAtUtc: DateTime.UtcNow.AddMinutes(-30),
            expiresAtUtc: DateTime.UtcNow.AddMinutes(-5));
        linkCreatingId = creatingLink.GatewayLinkId!;

        var expiredLink = SeedLink(db, hosp, branch, patient, bill2, cred, 200m,
            status: HospitalPaymentLink.StatusExpired,
            createdAtUtc: DateTime.UtcNow.AddHours(-2),
            expiresAtUtc: DateTime.UtcNow.AddHours(-1));
        linkExpiredId = expiredLink.GatewayLinkId!;

        var flakyLink = SeedLink(db, hosp, branch, patient, bill3, cred, 200m,
            status: HospitalPaymentLink.StatusCreating,
            createdAtUtc: DateTime.UtcNow.AddMinutes(-30),
            expiresAtUtc: DateTime.UtcNow.AddMinutes(-5));
        linkFlakyId = flakyLink.GatewayLinkId!;

        var termOrder = SeedOrder(db, hosp, branch, patient, bill4, cred, 180m,
            status: "TerminationRequested",
            createdAtUtc: DateTime.UtcNow.AddMinutes(-30));
        termOrderGwId = termOrder.GatewayOrderId!;

        var cfg = new ConfigurationBuilder()
            .AddConfiguration(fixture.Configuration)
            .AddInMemoryCollection(WorkerEnabledConfig())
            .Build();
        var worker = new HospitalReconciliationDiscoveryWorker(
            scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            cfg,
            scope.ServiceProvider.GetRequiredService<ILogger<HospitalReconciliationDiscoveryWorker>>(),
            fixture.HostEnvironment);

        // Pass 1: recovers creatingLink -> Failed/released, expiredLink -> reconciled/released, termOrder -> Cancelled, flakyLink increments attempt count = 1.
        await worker.RunIterationAsync(CancellationToken.None);

        var afterCreating = await db.HospitalPaymentLinks.AsNoTracking().SingleAsync(x => x.Id == creatingLink.Id);
        Assert.Equal(HospitalPaymentLink.StatusFailed, afterCreating.Status);
        Assert.Equal(0m, afterCreating.ReservedBalanceAmount);

        var afterExpired = await db.HospitalPaymentLinks.AsNoTracking().SingleAsync(x => x.Id == expiredLink.Id);
        Assert.Equal(HospitalPaymentLink.StatusExpired, afterExpired.Status);
        Assert.NotNull(afterExpired.ReconciledAtUtc);
        Assert.Equal(0m, afterExpired.ReservedBalanceAmount);

        var afterTerm = await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(x => x.Id == termOrder.Id);
        Assert.Equal("Cancelled", afterTerm.Status);

        var afterFlaky = await db.HospitalPaymentLinks.AsNoTracking().SingleAsync(x => x.Id == flakyLink.Id);
        Assert.Equal(1, afterFlaky.ReconciliationAttemptCount);
        Assert.NotNull(afterFlaky.LastReconciliationAttemptAtUtc);
        var callsAfterPass1 = flakyCalls;
        Assert.True(callsAfterPass1 >= 1);

        // Pass 2 immediately afterward: exponential backoff skips flakyLink within 5-minute window!
        await worker.RunIterationAsync(CancellationToken.None);
        Assert.Equal(callsAfterPass1, flakyCalls);
    }

    // 22. Production database provider compatibility (non-MySQL SQLite fallback & decimal precision)
    [Fact]
    public async Task Case22_DatabaseProviderCompatibility_LockServicesAndDecimalPrecisionWorkOnSqlite()
    {
        using var fixture = new TestCmsFixture("Live");
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var lockSvc = scope.ServiceProvider.GetRequiredService<HospitalSettlementReconciliationLockService>();
        var balSvc = scope.ServiceProvider.GetRequiredService<HospitalInvoiceBalanceService>();

        var result = await lockSvc.ExecuteAsync(
            hospitalId: 42,
            settlementRecordId: 1001L,
            operation: async _ =>
            {
                await Task.Yield();
                return "locked_ok";
            },
            cancellationToken: CancellationToken.None);
        Assert.Equal("locked_ok", result);

        // Verify decimal precision with realistic GST pharmacy figure (398.48)
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "C22", 398.48m, "Pharmacy");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        SeedLink(db, hosp, branch, patient, bill, cred, 198.48m, status: HospitalPaymentLink.StatusActive);
        var (calc, error) = await balSvc.CalculateAsync(hosp.Id, bill);
        Assert.Null(error);
        Assert.Equal(398.48m, calc!.Outstanding);
        Assert.Equal(198.48m, calc.LinkReserved);
        Assert.Equal(200.00m, calc.Available);
    }

    // 23. Merchant without S2S QR permission (both config disabled and gateway capability rejection)
    [Fact]
    public async Task Case23_MerchantWithoutS2SQrPermission_Returns422AndReleasesTemporaryOrder()
    {
        // Part A: Explicit merchant/hospital capability disabled via config
        using (var fixtureDisabled = new TestCmsFixture("Live", extraConfig: new Dictionary<string, string?>
        {
            ["HospitalPayments:Cashfree:S2SQrEnabled"] = "false"
        }))
        {
            using var scope = fixtureDisabled.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var (hosp, branch, _, _, _, bill) = fixtureDisabled.SeedHospitalInvoice(db, "C23A", 190m, "Pharmacy");
            fixtureDisabled.SeedSharedCredentials(db, hosp.Id);
            var pharmacist = TestCmsFixture.MakeUser(123, "Pharmacist", hosp.Id, branch.Id);

            var payCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, pharmacist);
            var gwStatus = TestCmsFixture.JsonBodyOf(await payCtrl.GetGatewayStatus(CancellationToken.None));
            Assert.False(ReadBool(gwStatus, "s2sQrEnabled"));

            var qrCtrl = TestCmsFixture.CreateHospitalPaymentQrsController(scope.ServiceProvider, pharmacist);
            var qrRes = await qrCtrl.Create(new HospitalPaymentQrsController.CreateQrRequest
            {
                BillingId = bill.Id,
                Amount = 190m,
                IdempotencyKey = Guid.NewGuid().ToString("N")
            }, CancellationToken.None);
            Assert.Equal(422, TestCmsFixture.StatusCodeOf(qrRes));
            var qrBody = TestCmsFixture.JsonBodyOf(qrRes);
            Assert.Equal("CASHFREE_QR_CAPABILITY_UNSUPPORTED", ReadString(qrBody, "code"));
            Assert.True(ReadBool(qrBody, "capabilityUnsupported"));
            Assert.Empty(await db.HospitalPaymentOrders.Where(x => x.BillingId == bill.Id).ToListAsync());
        }

        // Part B: Gateway rejects QR creation with QR/UPI capability error -> temp Creating order is cancelled/released!
        string? rejectedOrderId = null;
        using (var fixtureRejected = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path.EndsWith("/orders", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                rejectedOrderId = doc.RootElement.GetProperty("order_id").GetString();
                return StubHttpMessageHandler.Json(new
                {
                    code = "upi_qr_not_enabled",
                    type = "invalid_request_error",
                    message = "S2S QR feature is not enabled for this merchant"
                }, HttpStatusCode.Forbidden);
            }
            if (req.Method == HttpMethod.Get && rejectedOrderId != null && path.EndsWith($"/orders/{rejectedOrderId}", StringComparison.Ordinal))
                return StubHttpMessageHandler.Json(new { code = "order_not_found" }, HttpStatusCode.NotFound);
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        }))
        {
            using var scope = fixtureRejected.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var (hosp, branch, _, _, _, bill) = fixtureRejected.SeedHospitalInvoice(db, "C23B", 225m, "Pharmacy");
            fixtureRejected.SeedSharedCredentials(db, hosp.Id);
            var pharmacist = TestCmsFixture.MakeUser(124, "Pharmacist", hosp.Id, branch.Id);

            var qrCtrl = TestCmsFixture.CreateHospitalPaymentQrsController(scope.ServiceProvider, pharmacist);
            var qrRes = await qrCtrl.Create(new HospitalPaymentQrsController.CreateQrRequest
            {
                BillingId = bill.Id,
                Amount = 225m,
                IdempotencyKey = Guid.NewGuid().ToString("N")
            }, CancellationToken.None);
            Assert.Equal(422, TestCmsFixture.StatusCodeOf(qrRes));
            var qrBody = TestCmsFixture.JsonBodyOf(qrRes);
            Assert.Equal("CASHFREE_QR_CAPABILITY_UNSUPPORTED", ReadString(qrBody, "code"));
            Assert.True(ReadBool(qrBody, "capabilityUnsupported"));
            Assert.True(ReadBool(qrBody, "reservationReleased"));

            // Ensure payment link / manual Cash still remain unblocked!
            var payCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, pharmacist);
            var afterOrders = TestCmsFixture.JsonBodyOf(await payCtrl.GetBillingOrders(bill.Id, CancellationToken.None));
            Assert.Equal(0m, ReadDecimal(afterOrders, "reservedAmount"));
            Assert.Equal(225m, ReadDecimal(afterOrders, "availableAmount"));
        }
    }

    // 24. Existing Appointment, OP, Lab, and Pharmacy isolation & regression verification
    [Fact]
    public async Task Case24_AppointmentAndDepartmentIsolation_PreservedDuringBillingLinkAndWorkerRecovery()
    {
        var linkId = string.Empty;
        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}/orders", StringComparison.Ordinal))
                return CashfreeLinkOrdersJson();
            if (req.Method == HttpMethod.Get && path.EndsWith($"/links/{linkId}", StringComparison.Ordinal))
                return CashfreeLinkJson(linkId, 398.48m, "EXPIRED", 0m);
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, doctor, appt, phBill) = fixture.SeedHospitalInvoice(db, "C24P", 398.48m, "Pharmacy");
        var opBill = new Billing
        {
            InvoiceNumber = $"BILL-OP-{Random.Shared.Next(1000, 9999)}",
            BillingType = "OP",
            AppointmentId = appt.Id,
            PatientId = patient.Id,
            DoctorId = doctor.Id,
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            SubTotal = 500m,
            TotalAmount = 500m,
            Status = "Pending"
        };
        var labBill = new Billing
        {
            InvoiceNumber = $"BILL-LAB-{Random.Shared.Next(1000, 9999)}",
            BillingType = "Lab",
            AppointmentId = appt.Id,
            PatientId = patient.Id,
            DoctorId = doctor.Id,
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            SubTotal = 750m,
            TotalAmount = 750m,
            Status = "Pending"
        };
        db.Billings.AddRange(opBill, labBill);
        await db.SaveChangesAsync();

        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);
        var phLink = SeedLink(db, hosp, branch, patient, phBill, cred, 398.48m,
            status: HospitalPaymentLink.StatusExpired, expiresAtUtc: DateTime.UtcNow.AddHours(-1));
        linkId = phLink.GatewayLinkId!;

        // Appointment payment order on OP appointment must remain completely unaffected by Pharmacy link recovery.
        var apptOrder = SeedOrder(db, hosp, branch, patient, opBill, cred, 500m, status: "Pending", isQr: false);
        apptOrder.IdempotencyKey = $"appt:{appt.Id}:{Guid.NewGuid():N}";
        await db.SaveChangesAsync();
        db.PatientAppointmentPayments.Add(new PatientAppointmentPayment
        {
            AppointmentId = appt.Id,
            PatientId = patient.Id,
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            Provider = "Cashfree",
            HospitalLocalOrderId = apptOrder.LocalOrderId,
            GatewayOrderId = apptOrder.GatewayOrderId,
            Amount = 500m,
            Currency = "INR",
            Status = "Pending"
        });
        await db.SaveChangesAsync();

        var pharmacist = TestCmsFixture.MakeUser(125, "Pharmacist", hosp.Id, branch.Id);
        var billCtrl = TestCmsFixture.CreateBillingController(scope.ServiceProvider, pharmacist);
        var recPh = await billCtrl.ReconcileReservations(phBill.Id, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(recPh));
        Assert.Equal(398.48m, ReadDecimal(TestCmsFixture.JsonBodyOf(recPh), "availableAmount"));

        // Lab bill unaffected and still shows full 750 available for Receptionist
        var receptionist = TestCmsFixture.MakeUser(126, "Receptionist", hosp.Id, branch.Id);
        var recPayCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, receptionist);
        var labOrders = TestCmsFixture.JsonBodyOf(await recPayCtrl.GetBillingOrders(labBill.Id, CancellationToken.None));
        Assert.Equal(750m, ReadDecimal(labOrders, "availableAmount"));

        // Appointment order & OP reservation intact
        var freshApptOrder = await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == apptOrder.Id);
        Assert.Equal("Pending", freshApptOrder.Status);
    }
}
