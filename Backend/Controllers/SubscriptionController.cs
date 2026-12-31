using System.Linq;
using AuthDemo.Services;
using AuthDemo.Data;
using AuthDemo.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Data;
using System.Security.Cryptography;
using System.Text;

namespace AuthDemo.Controllers;

[ApiController]
[Route("api/subscriptions")]
public class SubscriptionController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly IWebHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly PaymentMerchantRouter _merchantRouter;
    private readonly ILogger<SubscriptionController>? _logger;

    public SubscriptionController(
        AppDbContext context,
        IWebHostEnvironment environment,
        IConfiguration configuration,
        PaymentMerchantRouter? merchantRouter = null,
        ILogger<SubscriptionController>? logger = null)
    {
        _context = context;
        _environment = environment;
        _configuration = configuration;
        _merchantRouter = merchantRouter ?? new PaymentMerchantRouter(context);
        _logger = logger;
    }

    // Subscription dashboard alerts are exclusively targeted at SuperAdmin.
    // They are saved in the same transaction as the triggering change whenever possible.
    private void QueueSuperAdminSubscriptionNotification(string title, string message)
    {
        _context.Notifications.Add(new Notification
        {
            Title = title,
            Message = message,
            TargetRoles = "SuperAdmin",
            TargetUsers = null,
            PatientId = null,
            IsRead = false,
            IsSent = true,
            CreatedAt = DateTime.UtcNow
        });
    }

    // ============================================================
    // PAYMENTS - REQUIRE VERIFIED CMS CASHFREE PAYMENT
    // A simulated Paid status is not proof of captured payment.
    // This guard must be used by both renewal and upgrade activation.
    // ============================================================
    private bool IsFinancialEnvironmentAllowed(string? mode) =>
        PaymentModePolicy.IsFinancialEnvironmentAllowed(_configuration, _context, mode, _environment);

    private async Task<bool> HasVerifiedCmsGatewayPaymentAsync(SubscriptionPurchase purchase)
    {
        if (!purchase.HasVerifiedCashfreePayment || purchase.PaymentStatus != "Paid" || !purchase.PaidAt.HasValue ||
            !purchase.IsGatewayPaymentVerified || !purchase.GatewayVerifiedAt.HasValue ||
            !IsFinancialEnvironmentAllowed(purchase.GatewayMode) ||
            purchase.CashfreeCredentialId is null or <= 0 || purchase.Amount <= 0m ||
            decimal.Round(purchase.Amount, 2) != purchase.Amount ||
            string.IsNullOrWhiteSpace(purchase.GatewayOrderId) ||
            string.IsNullOrWhiteSpace(purchase.GatewayPaymentId) ||
            !purchase.PurchasedIncludesCms || !IsValidDuration(purchase.PurchasedDurationMonths) ||
            purchase.PurchasedMaxBranches < 1 || purchase.PurchasedDailyAppointmentLimit < 1)
            return false;

        var credential = await _context.CashfreeMerchantCredentials.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == purchase.CashfreeCredentialId &&
                x.MerchantType == "CMS" && x.HospitalId == null && x.Mode == purchase.GatewayMode);
        if (credential == null || !credential.HasStoredCredentials() ||
            !PaymentModePolicy.IsModeAllowed(purchase.GatewayMode, credential.Mode) || !credential.IsVerified)
            return false;

        // Refunded, disputed or reserved funds cannot authorize a new entitlement.
        return !await _context.CmsSubscriptionRefunds.AnyAsync(x =>
                   x.SubscriptionPurchaseId == purchase.Id && x.Status != "failed") &&
               !await _context.CmsSubscriptionDisputes.AnyAsync(x =>
                   x.SubscriptionPurchaseId == purchase.Id || x.GatewayPaymentId == purchase.GatewayPaymentId);
    }

    private async Task<string?> GetReadyGatewayModeAsync()
    {
        // Use the same merchant and credential eligibility checks as new orders.
        // Do not automatically enable a merchant or bypass credential verification.
        try
        {
            var (merchant, _) = await _merchantRouter.GetSubscriptionMerchantContextAsync(
                HttpContext.RequestAborted);

            // Preserve the separate Sandbox database guard for financial operations.
            return IsFinancialEnvironmentAllowed(merchant.Mode) ? merchant.Mode : null;
        }
        catch (InvalidOperationException)
        {
            // Missing, disabled, unverified or conflicting merchant configuration
            // must fail closed. Do not disclose internal configuration publicly.
            return null;
        }
        catch (CryptographicException ex)
        {
            // Previously encrypted credentials can become unreadable if Data Protection
            // keys rotate across hosts; fail closed instead of returning HTTP 500.
            _logger?.LogWarning(ex, "Unable to decrypt CMS owner Cashfree credentials while checking payment methods.");
            return null;
        }
    }

    // ============================================================
    // PUBLIC - ACTIVE SUBSCRIPTION PLANS (NO LOGIN REQUIRED)
    // GET /api/subscriptions/public/plans
    // ============================================================

    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("public/plans")]
    public async Task<IActionResult> GetPublicPlans()
    {
        if (Response?.Headers != null)
        {
            Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            Response.Headers.Pragma = "no-cache";
        }

        var rawPlans = await _context.SubscriptionPlans
            .AsNoTracking()
            .Where(x => x.IsActive && !x.IsDeleted && x.IncludesCms &&
                        ((x.PlanType == "Free" && x.Price == 0m) ||
                         ((x.PlanType == "Basic" || x.PlanType == "Super" || x.PlanType == "Premium") && x.Price > 0m)) &&
                        (x.DurationMonths == 1 || x.DurationMonths == 3 ||
                         x.DurationMonths == 6 || x.DurationMonths == 12))
            .OrderBy(x => x.Price)
            .ThenBy(x => x.DurationMonths)
            .Select(x => new
            {
                id = x.Id,
                name = x.Name,
                planType = x.PlanType,
                price = x.Price,
                durationMonths = x.DurationMonths,
                includesCms = x.IncludesCms,
                includesLab = x.IncludesLab,
                includesPharmacy = x.IncludesPharmacy,
                maxBranches = x.MaxBranches,
                dailyAppointmentLimit = x.DailyAppointmentLimit,
                benefitsJson = x.BenefitsJson
            })
            .ToListAsync();

        var plans = rawPlans.Select(x => new
        {
            x.id,
            x.name,
            x.planType,
            isFree = string.Equals(x.planType, "Free", StringComparison.OrdinalIgnoreCase),
            x.price,
            x.durationMonths,
            x.includesCms,
            x.includesLab,
            x.includesPharmacy,
            x.maxBranches,
            x.dailyAppointmentLimit,
            benefits = SubscriptionPlan.ParseBenefits(x.benefitsJson)
        });

        return Ok(plans);
    }

    // ============================================================
    // SUPER ADMIN - GET ALL SUBSCRIPTION PLANS
    // ============================================================

    [Authorize(Roles = "SuperAdmin")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("plans")]
    [HttpGet("admin/plans")]
    [HttpGet("~/api/subscription-plans")]
    public async Task<IActionResult> Plans()
    {
        if (Response?.Headers != null)
        {
            Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            Response.Headers.Pragma = "no-cache";
        }

        var plans = await _context.SubscriptionPlans
            .AsNoTracking()
            .Where(x => !x.IsDeleted)
            .OrderBy(x => x.PlanType)
            .ThenBy(x => x.DurationMonths)
            .ThenBy(x => x.Price)
            .ToListAsync();

        return Ok(plans);
    }

    [Authorize(Roles = "SuperAdmin")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("plans/{id:int}")]
    [HttpGet("admin/plans/{id:int}")]
    [HttpGet("~/api/subscription-plans/{id:int}")]
    public async Task<IActionResult> GetPlanById(int id)
    {
        if (Response?.Headers != null)
        {
            Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            Response.Headers.Pragma = "no-cache";
        }

        var plan = await _context.SubscriptionPlans
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id && !x.IsDeleted);

        if (plan == null)
        {
            return NotFound(new { message = "Subscription plan not found." });
        }

        SetPlanEtag(plan);
        return Ok(plan);
    }

    // ============================================================
    // SUPER ADMIN - CREATE SUBSCRIPTION PLAN
    // ============================================================

    [Authorize(Roles = "SuperAdmin")]
    [HttpPost("plans")]
    [HttpPost("admin/plans")]
    [HttpPost("~/api/subscription-plans")]
    public async Task<IActionResult> CreatePlan(
        PlanUpsertDto dto)
    {
        var validation = ValidatePlan(dto, out var effectiveDuration, out var effectiveIsActive);
        if (validation != null) return BadRequest(new { message = validation });

        // Database unique index must cover PlanType + all module flags + duration + DeletedToken.
        // Serializable isolation adds protection against concurrent requests.
        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable);

        var planType = NormalizePlanType(dto.PlanType)!;
        if (await _context.SubscriptionPlans.AnyAsync(x =>
            !x.IsDeleted &&
            x.PlanType == planType &&
            x.IncludesCms == dto.IncludesCms &&
            x.IncludesLab == dto.IncludesLab &&
            x.IncludesPharmacy == dto.IncludesPharmacy &&
            x.DurationMonths == effectiveDuration))
        {
            return Conflict(new { message = "This plan type, module combination and duration already exists. Update the existing plan instead." });
        }

        var now = DateTime.UtcNow;
        var actorUserId = GetActorUserId();

        var plan = new SubscriptionPlan
        {
            Name = dto.Name.Trim(),
            PlanType = planType,
            DurationMonths = effectiveDuration,
            IncludesCms = true,
            IncludesLab = dto.IncludesLab,
            IncludesPharmacy = dto.IncludesPharmacy,
            Price = decimal.Round(dto.Price, 2, MidpointRounding.AwayFromZero),
            MaxBranches = dto.MaxBranches,
            DailyAppointmentLimit = dto.DailyAppointmentLimit,
            Benefits = SubscriptionPlan.NormalizeBenefits(dto.Benefits),
            IsActive = effectiveIsActive,
            IsDeleted = false,
            DeletedToken = 0,
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
            UpdatedByUserId = actorUserId
        };

        _context.SubscriptionPlans.Add(plan);

        try
        {
            await _context.SaveChangesAsync();
            AddPlanAuditLog(
                "Subscription Plan Created",
                $"Created plan #{plan.Id} ({plan.Name}, {plan.PlanType}, {plan.DurationMonths}m, INR {plan.Price:0.00}, Lab={plan.IncludesLab}, Pharmacy={plan.IncludesPharmacy}, MaxBranches={plan.MaxBranches}, Active={plan.IsActive}).",
                now,
                actorUserId);
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (DbUpdateException ex) when (IsPlanDuplicateKeyViolation(ex))
        {
            await transaction.RollbackAsync();
            return Conflict(new
            {
                message = "This plan type, module combination and duration already exists. Update the existing plan instead."
            });
        }

        SetPlanEtag(plan);
        return Ok(plan);
    }

    // ============================================================
    // SUPER ADMIN - UPDATE SUBSCRIPTION PLAN
    // ============================================================

    [Authorize(Roles = "SuperAdmin")]
    [HttpPut("plans/{id:int}")]
    [HttpPut("admin/plans/{id:int}")]
    [HttpPut("~/api/subscription-plans/{id:int}")]
    public async Task<IActionResult> UpdatePlan(
        int id,
        PlanUpsertDto dto)
    {
        var validation = ValidatePlan(dto, out var effectiveDuration, out var effectiveIsActive);
        if (validation != null) return BadRequest(new { message = validation });

        var requestedPlanType = NormalizePlanType(dto.PlanType)!;
        var expectedVersion = ParseExpectedVersion(dto.Version);
        var expectedUpdatedAt = dto.UpdatedAt;

        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable);

        var plan = await LoadPlanForUpdateAsync(id);
        if (plan == null)
        {
            return NotFound(new
            {
                message = "Subscription plan not found."
            });
        }

        if (plan.IsDeleted)
        {
            if (expectedVersion.HasValue || expectedUpdatedAt.HasValue)
            {
                return Conflict(new
                {
                    message = "This subscription plan was deleted by another administrator. Refresh the list and try again."
                });
            }

            return NotFound(new
            {
                message = "Subscription plan not found."
            });
        }

        if (HasConcurrencyConflict(plan, expectedVersion, expectedUpdatedAt))
        {
            return Conflict(new
            {
                message = "This subscription plan was modified by another administrator. Refresh the list and try again."
            });
        }

        var duplicateExists = await _context.SubscriptionPlans.AnyAsync(x =>
            x.Id != id &&
            !x.IsDeleted &&
            x.PlanType == requestedPlanType &&
            x.IncludesCms == dto.IncludesCms &&
            x.IncludesLab == dto.IncludesLab &&
            x.IncludesPharmacy == dto.IncludesPharmacy &&
            x.DurationMonths == effectiveDuration);

        if (duplicateExists)
        {
            return Conflict(new
            {
                message = "Another subscription plan with this plan type, billing cycle, and module access combination already exists."
            });
        }

        var now = DateTime.UtcNow;
        var actorUserId = GetActorUserId();

        plan.Name = dto.Name.Trim();
        plan.PlanType = requestedPlanType;
        plan.DurationMonths = effectiveDuration;
        plan.IncludesCms = true;
        plan.IncludesLab = dto.IncludesLab;
        plan.IncludesPharmacy = dto.IncludesPharmacy;
        plan.Price = decimal.Round(dto.Price, 2, MidpointRounding.AwayFromZero);
        plan.MaxBranches = dto.MaxBranches;
        plan.DailyAppointmentLimit = dto.DailyAppointmentLimit;
        if (dto.Benefits != null)
        {
            plan.Benefits = SubscriptionPlan.NormalizeBenefits(dto.Benefits);
        }
        plan.IsActive = effectiveIsActive;
        plan.UpdatedAt = now;
        plan.UpdatedByUserId = actorUserId;
        plan.Version += 1;

        AddPlanAuditLog(
            "Subscription Plan Updated",
            $"Updated plan #{plan.Id} ({plan.Name}, {plan.PlanType}, {plan.DurationMonths}m, INR {plan.Price:0.00}, Lab={plan.IncludesLab}, Pharmacy={plan.IncludesPharmacy}, MaxBranches={plan.MaxBranches}, Active={plan.IsActive}, v{plan.Version}).",
            now,
            actorUserId);

        try
        {
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync();
            return Conflict(new
            {
                message = "This subscription plan was modified concurrently. Refresh the list and try again."
            });
        }
        catch (DbUpdateException ex) when (IsPlanDuplicateKeyViolation(ex))
        {
            await transaction.RollbackAsync();
            return Conflict(new
            {
                message = "Another subscription plan with this plan type, billing cycle, and module access combination already exists."
            });
        }

        SetPlanEtag(plan);
        return Ok(plan);
    }

    // ============================================================
    // SUPER ADMIN - DELETE SUBSCRIPTION PLAN (SAFE SOFT DELETE)
    // ============================================================

    [Authorize(Roles = "SuperAdmin")]
    [HttpDelete("plans/{id:int}")]
    [HttpDelete("admin/plans/{id:int}")]
    [HttpDelete("~/api/subscription-plans/{id:int}")]
    public async Task<IActionResult> DeletePlan(
        int id,
        [FromQuery] int? version = null)
    {
        var expectedVersion = ParseExpectedVersion(version);

        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable);

        var plan = await LoadPlanForUpdateAsync(id);
        if (plan == null)
        {
            return NotFound(new { message = "Subscription plan not found." });
        }

        if (plan.IsDeleted)
        {
            if (expectedVersion.HasValue)
            {
                return Conflict(new
                {
                    message = "This subscription plan was already deleted by another administrator."
                });
            }

            return NotFound(new { message = "Subscription plan not found or has already been deleted." });
        }

        if (HasConcurrencyConflict(plan, expectedVersion, null))
        {
            return Conflict(new
            {
                message = "This subscription plan was modified concurrently. Refresh the list and try again."
            });
        }

        var now = DateTime.UtcNow;

        var subscriptions = await _context.ClinicSubscriptions
            .AsNoTracking()
            .Where(x => x.SubscriptionPlanId == id)
            .Select(x => new { x.HospitalId, x.Status, x.EndDate, x.SupersededAt })
            .ToListAsync();

        var activeSubscriptions = subscriptions.Count(x =>
            !x.SupersededAt.HasValue &&
            x.EndDate > now &&
            !string.Equals(x.Status, "Cancelled", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(x.Status, "Expired", StringComparison.OrdinalIgnoreCase));
        var historicalSubscriptions = subscriptions.Count - activeSubscriptions;

        var purchases = await _context.SubscriptionPurchases
            .AsNoTracking()
            .Where(x => x.SubscriptionPlanId == id)
            .Select(x => new { x.HospitalId, x.PaymentStatus, x.IsGatewayPaymentVerified, x.ActivatedAt })
            .ToListAsync();

        var pendingPaymentOrders = purchases.Count(x =>
            !x.IsGatewayPaymentVerified &&
            !x.ActivatedAt.HasValue &&
            !string.Equals(x.PaymentStatus, "Paid", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(x.PaymentStatus, "Failed", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(x.PaymentStatus, "Cancelled", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(x.PaymentStatus, "Expired", StringComparison.OrdinalIgnoreCase));
        var paymentTransactions = purchases.Count - pendingPaymentOrders;

        var subscriptionRequests = await _context.SubscriptionRequests
            .AsNoTracking()
            .CountAsync(x => x.SubscriptionPlanId == id);

        if (subscriptions.Count > 0 || purchases.Count > 0 || subscriptionRequests > 0)
        {
            var hospitals = subscriptions
                .Select(x => x.HospitalId)
                .Concat(purchases.Where(x => x.HospitalId.HasValue).Select(x => x.HospitalId!.Value))
                .Distinct()
                .Count();

            var blockers = new List<string>();
            if (activeSubscriptions > 0) blockers.Add($"{activeSubscriptions} active subscription(s)");
            if (historicalSubscriptions > 0) blockers.Add($"{historicalSubscriptions} historical subscription(s)");
            if (pendingPaymentOrders > 0) blockers.Add($"{pendingPaymentOrders} pending payment order(s)");
            if (paymentTransactions > 0) blockers.Add($"{paymentTransactions} payment/invoice record(s)");
            if (subscriptionRequests > 0) blockers.Add($"{subscriptionRequests} subscription request(s)");

            return Conflict(new
            {
                code = "PLAN_IN_USE",
                message = $"Cannot delete subscription plan '{plan.Name}' because it is referenced by {string.Join(", ", blockers)}. Set the plan status to Inactive to archive it from new purchases while preserving existing subscriptions and payment history.",
                dependencies = new
                {
                    hospitals,
                    activeSubscriptions,
                    historicalSubscriptions,
                    totalSubscriptions = subscriptions.Count,
                    pendingPaymentOrders,
                    paymentTransactions,
                    totalPurchases = purchases.Count,
                    subscriptionRequests
                }
            });
        }

        var actorUserId = GetActorUserId();

        plan.IsDeleted = true;
        plan.IsActive = false;
        plan.DeletedAt = now;
        plan.DeletedByUserId = actorUserId;
        plan.DeletedToken = plan.Id;
        plan.UpdatedAt = now;
        plan.UpdatedByUserId = actorUserId;
        plan.Version += 1;

        AddPlanAuditLog(
            "Subscription Plan Deleted",
            $"Soft-deleted unused plan #{plan.Id} ({plan.Name}, {plan.PlanType}, {plan.DurationMonths}m, INR {plan.Price:0.00}).",
            now,
            actorUserId);

        try
        {
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync();
            return Conflict(new
            {
                message = "This subscription plan was modified concurrently. Refresh the list and try again."
            });
        }

        return Ok(new
        {
            message = "Subscription plan deleted successfully.",
            deletedId = plan.Id,
            id = plan.Id
        });
    }

    // SUPER ADMIN - UPDATE ONLY PRICE / ACTIVE STATUS
    [Authorize(Roles = "SuperAdmin")]
    [HttpPut("admin/plans/{id:int}/price")]
    [HttpPatch("admin/plans/{id:int}/price")]
    public async Task<IActionResult> UpdatePlanPrice(int id, [FromBody] PlanPriceDto dto)
    {
        if (dto == null || dto.Price < 0m || dto.Price > 999999999m || decimal.Round(dto.Price, 2) != dto.Price)
            return BadRequest(new { message = "Price must be between 0.00 and 999999999 with at most 2 decimal places." });

        await using var transaction = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable);

        var plan = await LoadPlanForUpdateAsync(id);
        if (plan == null || plan.IsDeleted) return NotFound(new { message = "Subscription plan not found." });
        if (!plan.IncludesCms || !IsValidDuration(plan.DurationMonths))
            return Conflict(new { message = "This legacy plan is not a valid CMS subscription offering." });
        if (plan.IsFreePlan && dto.Price != 0m)
            return BadRequest(new { message = "Free subscription plans must have a price of 0.00." });
        if (!plan.IsFreePlan && dto.Price < 0.01m)
            return BadRequest(new { message = "Price must be between 0.01 and 999999999 with at most 2 decimal places." });

        var now = DateTime.UtcNow;
        var actorUserId = GetActorUserId();

        plan.Price = decimal.Round(dto.Price, 2, MidpointRounding.AwayFromZero);
        if (dto.IsActive.HasValue) plan.IsActive = dto.IsActive.Value;
        plan.UpdatedAt = now;
        plan.UpdatedByUserId = actorUserId;
        plan.Version += 1;

        AddPlanAuditLog(
            "Subscription Plan Price Updated",
            $"Updated price/status for plan #{plan.Id} ({plan.Name}) to INR {plan.Price:0.00}, Active={plan.IsActive}.",
            now,
            actorUserId);

        try
        {
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync();
            return Conflict(new { message = "This subscription plan was modified concurrently. Refresh the list and try again." });
        }

        SetPlanEtag(plan);
        return Ok(plan);
    }

    public sealed class PlanPriceDto
    {
        public decimal Price { get; set; }
        public bool? IsActive { get; set; }
    }

    public sealed class PlanUpsertDto
    {
        public string PlanType { get; set; } = "Basic";
        public string Name { get; set; } = string.Empty;
        public int DurationMonths { get; set; }
        public string? BillingCycle { get; set; }
        public bool IncludesCms { get; set; } = true;
        public bool IncludesLab { get; set; }
        public bool IncludesPharmacy { get; set; }
        public decimal Price { get; set; }
        public int MaxBranches { get; set; } = 1;
        public int DailyAppointmentLimit { get; set; } = 20;
        [System.Text.Json.Serialization.JsonConverter(typeof(FlexibleBenefitsJsonConverter))]
        public List<string>? Benefits { get; set; }
        public bool? IsActive { get; set; }
        public string? Status { get; set; }
        public int? Version { get; set; }
        public DateTime? UpdatedAt { get; set; }
    }

    public sealed class FlexibleBenefitsJsonConverter : System.Text.Json.Serialization.JsonConverter<List<string>?>
    {
        public override List<string>? Read(
            ref System.Text.Json.Utf8JsonReader reader,
            Type typeToConvert,
            System.Text.Json.JsonSerializerOptions options)
        {
            if (reader.TokenType == System.Text.Json.JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType == System.Text.Json.JsonTokenType.String)
            {
                var raw = reader.GetString() ?? string.Empty;
                return raw
                    .Split(new[] { "\r\n", "\n", ";" }, StringSplitOptions.None)
                    .Select(x => x.Trim())
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .ToList();
            }

            if (reader.TokenType == System.Text.Json.JsonTokenType.StartArray)
            {
                var list = new List<string>();
                while (reader.Read())
                {
                    if (reader.TokenType == System.Text.Json.JsonTokenType.EndArray)
                    {
                        return list;
                    }

                    if (reader.TokenType == System.Text.Json.JsonTokenType.String)
                    {
                        var val = reader.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            list.Add(val.Trim());
                        }
                    }
                    else if (reader.TokenType != System.Text.Json.JsonTokenType.Null)
                    {
                        throw new System.Text.Json.JsonException("Each subscription benefit must be a string.");
                    }
                }
            }

            throw new System.Text.Json.JsonException("Benefits must be an array of strings or delimited text.");
        }

        public override void Write(
            System.Text.Json.Utf8JsonWriter writer,
            List<string>? value,
            System.Text.Json.JsonSerializerOptions options)
        {
            if (value == null)
            {
                writer.WriteNullValue();
                return;
            }

            System.Text.Json.JsonSerializer.Serialize(writer, value, options);
        }
    }

    private async Task<SubscriptionPlan?> LoadPlanForUpdateAsync(int id)
    {
        if (_context.Database.IsMySql())
        {
            return await _context.SubscriptionPlans
                .FromSqlInterpolated($"SELECT * FROM SubscriptionPlans WHERE Id = {id} FOR UPDATE")
                .AsTracking()
                .SingleOrDefaultAsync();
        }

        return await _context.SubscriptionPlans.FirstOrDefaultAsync(x => x.Id == id);
    }

    private int? ParseExpectedVersion(int? dtoVersion)
    {
        if (dtoVersion.HasValue && dtoVersion.Value > 0)
        {
            return dtoVersion.Value;
        }

        if (Request?.Headers != null && Request.Headers.TryGetValue("If-Match", out var rawHeader))
        {
            var token = rawHeader.FirstOrDefault()?.Trim().Trim('"').TrimStart('W', '/').Trim('"');
            if (!string.IsNullOrWhiteSpace(token))
            {
                if (token.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                {
                    token = token.Substring(1);
                }

                if (int.TryParse(token, out var parsed) && parsed > 0)
                {
                    return parsed;
                }
            }
        }

        return null;
    }

    private static bool HasConcurrencyConflict(
        SubscriptionPlan plan,
        int? expectedVersion,
        DateTime? expectedUpdatedAt)
    {
        if (expectedVersion.HasValue && plan.Version != expectedVersion.Value)
        {
            return true;
        }

        if (expectedUpdatedAt.HasValue)
        {
            var expectedUtc = expectedUpdatedAt.Value.Kind == DateTimeKind.Utc
                ? expectedUpdatedAt.Value
                : expectedUpdatedAt.Value.ToUniversalTime();
            if (!plan.UpdatedAt.HasValue)
            {
                return true;
            }

            var actualUtc = plan.UpdatedAt.Value.Kind == DateTimeKind.Utc
                ? plan.UpdatedAt.Value
                : plan.UpdatedAt.Value.ToUniversalTime();

            if (Math.Abs((actualUtc - expectedUtc).TotalMilliseconds) > 50)
            {
                return true;
            }
        }

        return false;
    }

    private void SetPlanEtag(SubscriptionPlan plan)
    {
        if (Response?.Headers != null)
        {
            Response.Headers.ETag = $"\"v{plan.Version}\"";
        }
    }

    private int? GetActorUserId()
    {
        var raw = User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? User?.FindFirst("UserId")?.Value;
        return int.TryParse(raw, out var parsed) && parsed > 0 ? parsed : null;
    }

    private void AddPlanAuditLog(
        string action,
        string details,
        DateTime utcNow,
        int? actorUserId)
    {
        var userName = User?.Identity?.Name
            ?? User?.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value
            ?? User?.FindFirst("email")?.Value
            ?? "SuperAdmin";

        _context.AuditLogs.Add(new AuditLog
        {
            UserId = actorUserId ?? 0,
            UserName = userName,
            Role = "SuperAdmin",
            Action = action,
            SystemAction = details.Length > 500 ? details[..500] : details,
            IpAddress = HttpContext?.Connection?.RemoteIpAddress?.ToString(),
            Browser = Request?.Headers.UserAgent.FirstOrDefault(),
            IsLoginActivity = false,
            Timestamp = utcNow,
            LoginTime = utcNow
        });
    }

    private static int? ParseBillingCycleMonths(string? billingCycle)
    {
        if (string.IsNullOrWhiteSpace(billingCycle))
        {
            return null;
        }

        var normalized = billingCycle.Trim().ToUpperInvariant();
        return normalized switch
        {
            "1" or "MONTHLY" or "1 MONTH" => 1,
            "3" or "QUARTERLY" or "3 MONTHS" => 3,
            "6" or "HALF-YEARLY" or "HALFYEARLY" or "SEMI-ANNUAL" or "6 MONTHS" => 6,
            "12" or "ANNUAL" or "ANNUALLY" or "YEARLY" or "12 MONTHS" => 12,
            _ => -1
        };
    }

    private static string? ValidatePlan(
        PlanUpsertDto? dto,
        out int effectiveDuration,
        out bool effectiveIsActive)
    {
        effectiveDuration = 0;
        effectiveIsActive = true;

        if (dto == null) return "Plan details are required.";
        var normalizedType = NormalizePlanType(dto.PlanType);
        if (normalizedType == null)
            return "Plan type must be Free, Basic, Super, or Premium.";
        if (string.IsNullOrWhiteSpace(dto.Name) || dto.Name.Trim().Length > 120)
            return "Plan name is required (maximum 120 characters).";

        effectiveDuration = dto.DurationMonths;
        var parsedCycle = ParseBillingCycleMonths(dto.BillingCycle);
        if (parsedCycle.HasValue)
        {
            if (parsedCycle.Value <= 0)
                return "Billing cycle must be Monthly (1), 3 Months (3), 6 Months (6), or Annual (12).";
            if (effectiveDuration == 0)
                effectiveDuration = parsedCycle.Value;
            else if (effectiveDuration != parsedCycle.Value)
                return "DurationMonths and BillingCycle must refer to the same duration.";
        }

        if (effectiveDuration != 1 && effectiveDuration != 3 &&
            effectiveDuration != 6 && effectiveDuration != 12)
            return "Duration must be 1, 3, 6, or 12 months.";

        if (!dto.IncludesCms) return "CMS is mandatory for every plan.";
        if (dto.MaxBranches < 1 || dto.MaxBranches > 10000) return "MaxBranches must be between 1 and 10000.";
        if (dto.DailyAppointmentLimit < 1 || dto.DailyAppointmentLimit > 1000000) return "DailyAppointmentLimit must be between 1 and 1000000.";

        if (string.Equals(normalizedType, "Free", StringComparison.OrdinalIgnoreCase))
        {
            if (dto.Price != 0m)
                return "Free subscription plans must have a price of 0.00.";
        }
        else if (dto.Price < 0.01m || dto.Price > 999999999m || decimal.Round(dto.Price, 2) != dto.Price)
        {
            return "Price must be between 0.01 and 999999999 with a maximum of two decimal places.";
        }

        if (!string.IsNullOrWhiteSpace(dto.Status))
        {
            if (string.Equals(dto.Status.Trim(), "Active", StringComparison.OrdinalIgnoreCase))
            {
                if (dto.IsActive.HasValue && !dto.IsActive.Value)
                    return "Status and IsActive must match.";
                effectiveIsActive = true;
            }
            else if (string.Equals(dto.Status.Trim(), "Inactive", StringComparison.OrdinalIgnoreCase))
            {
                if (dto.IsActive.HasValue && dto.IsActive.Value)
                    return "Status and IsActive must match.";
                effectiveIsActive = false;
            }
            else
            {
                return "Status must be Active or Inactive.";
            }
        }
        else
        {
            effectiveIsActive = dto.IsActive ?? true;
        }

        var benefitsError = SubscriptionPlan.ValidateBenefits(dto.Benefits);
        if (benefitsError != null)
            return benefitsError;
        return null;
    }

    // The database unique index is the final guard against simultaneous inserts.
    // Only translate violations of the subscription-plan combination index into 409;
    // other database failures must not be misreported as duplicate plans.
    private static bool IsPlanDuplicateKeyViolation(DbUpdateException exception)
    {
        var baseException = exception.GetBaseException();
        if (baseException is MySqlConnector.MySqlException mysqlException && mysqlException.Number == 1062)
        {
            return mysqlException.Message.Contains(
                    "UX_SubscriptionPlans_PlanConfig_Active",
                    StringComparison.OrdinalIgnoreCase)
                || mysqlException.Message.Contains(
                    "IX_SubscriptionPlans_PlanType_IncludesCms_IncludesLab_IncludesPh",
                    StringComparison.OrdinalIgnoreCase);
        }

        return baseException.Message.Contains(
            "UNIQUE constraint failed: SubscriptionPlans.",
            StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizePlanType(string? value) =>
        SubscriptionPlan.NormalizePlanType(value);

    // ============================================================
    // SUPER ADMIN - GET ALL CLINIC SUBSCRIPTIONS
    // ============================================================

    [Authorize(Roles = "SuperAdmin")]
    [HttpGet("all")]
    public async Task<IActionResult> All()
    {
        var subscriptions =
            await _context.ClinicSubscriptions
                .AsNoTracking()

                .Include(x => x.Hospital)

                .Include(x => x.SubscriptionPlan)

                .OrderByDescending(x => x.CreatedAt)

                .Select(x => new
                {
                    x.Id,

                    x.HospitalId,

                    clinicName =
                        x.Hospital != null
                            ? x.Hospital.Name
                            : null,

                    x.SubscriptionPlanId,

                    planName = x.PurchasedPlanName ??
                        (x.SubscriptionPlan != null
                            ? x.SubscriptionPlan.Name
                            : null),
                    planType = x.PurchasedPlanType ?? (x.SubscriptionPlan != null ? x.SubscriptionPlan.PlanType : null),

                    x.StartDate,

                    x.EndDate,

                    x.Amount,

                    x.Status,

                    x.IncludesCms,
                    x.IncludesLab,
                    x.IncludesPharmacy,
                    x.PurchasedMaxBranches,
                    x.PurchasedDailyAppointmentLimit
                })

                .ToListAsync();

        return Ok(subscriptions);
    }

    // ============================================================
    // CLINIC USERS - GET CURRENT CLINIC SUBSCRIPTION
    // ============================================================

    [Authorize(Roles = "Admin,Doctor,Receptionist,LabTechnician")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("my")]
    public async Task<IActionResult> My()
    {
        var userId = GetCurrentUserId();
        var currentUser = await _context.Users.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == userId && x.IsActive);
        if (currentUser == null) return Unauthorized();

        var hospitalId = currentUser.HospitalId ?? 0;
        var isAdmin = User.IsInRole("Admin") && currentUser.Role == "Admin";
        if (hospitalId <= 0)
        {
            return Ok(new
            {
                active = false,
                onboardingRequired = true,
                paidAmount = (decimal?)null,
                paymentStatus = (string?)null,
                paymentReference = (string?)null,
                lastPaymentDate = (DateTime?)null,
                paidAt = (DateTime?)null,
                isGatewayPaymentVerified = (bool?)null,
                gatewayMode = (string?)null,
                subscriptionStatus = "OnboardingRequired",
                hasSubscriptionHistory = false,
                currentSubscription = (object?)null,
                pendingPurchase = (object?)null,
                allowedActions = new { purchase = false, renew = false, upgrade = false, resumePayment = false, checkPaymentStatus = false },
                includesCms = false,
                includesLab = false,
                includesPharmacy = false,
                message = "Clinic assignment not found."
            });
        }

        var now = DateTime.UtcNow;
        var clinicSubscriptions = _context.ClinicSubscriptions.AsNoTracking()
            .Where(x => x.HospitalId == hospitalId);
        var details = clinicSubscriptions.Select(x => new
        {
            subscriptionId = x.Id,
            hospitalId = x.HospitalId,
            x.StartDate,
            x.EndDate,
            x.Amount,
            x.Status,
            x.SupersededAt,
            includesCms = x.IncludesCms,
            includesLab = x.IncludesLab,
            includesPharmacy = x.IncludesPharmacy,
            maxBranches = x.PurchasedMaxBranches,
            dailyAppointmentLimit = x.PurchasedDailyAppointmentLimit,
            planId = x.SubscriptionPlanId,
            planName = x.PurchasedPlanName ?? (x.SubscriptionPlan != null ? x.SubscriptionPlan.Name : null),
            planType = x.PurchasedPlanType ?? (x.SubscriptionPlan != null ? x.SubscriptionPlan.PlanType : null),
            durationMonths = x.PurchasedDurationMonths ?? (x.SubscriptionPlan != null ? x.SubscriptionPlan.DurationMonths : (int?)null)
        });
        var current = await details.Where(x => x.Status == "Active" &&
                x.StartDate <= now && x.EndDate > now && x.SupersededAt == null)
            .OrderByDescending(x => x.StartDate).ThenByDescending(x => x.subscriptionId)
            .FirstOrDefaultAsync();
        var latest = await details.OrderByDescending(x => x.EndDate)
            .ThenByDescending(x => x.subscriptionId).FirstOrDefaultAsync();
        var scheduled = await details.Where(x => x.Status == "Active" &&
                x.StartDate > now && x.EndDate > x.StartDate && x.SupersededAt == null)
            .OrderBy(x => x.StartDate).ThenBy(x => x.subscriptionId).FirstOrDefaultAsync();

        // Scope payment information to the authenticated Admin. Clinic-wide
        // unresolved purchases block another checkout, even if made by a different Admin.
        var unresolved = UnresolvedPurchases(hospitalId, userId);
        var hasUnresolvedPurchase = isAdmin && await unresolved.AnyAsync();
        var pending = isAdmin ? await unresolved.Where(x => x.AdminUserId == userId)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Select(x => new
            {
                purchaseId = x.Id,
                x.PurchaseType,
                planId = x.SubscriptionPlanId,
                planName = x.PurchasedPlanName ?? (x.SubscriptionPlan != null ? x.SubscriptionPlan.Name : null),
                x.Amount,
                x.PaymentMethod,
                x.PaymentStatus,
                x.IsGatewayPaymentVerified,
                x.CreatedAt,
                x.PaidAt
            }).FirstOrDefaultAsync() : null;
        var hasHistory = latest != null || (isAdmin && await _context.SubscriptionPurchases.AsNoTracking()
            .AnyAsync(x => x.HospitalId == hospitalId && x.ActivatedAt != null));
        var lifecycle = current != null ? "Active" : scheduled != null ? "Scheduled" :
            !hasHistory ? "NeverSubscribed" : latest != null && latest.EndDate <= now &&
            (latest.Status == "Active" || latest.Status == "Expired") ? "Expired" : "Inactive";
        var pendingStatus = pending?.PurchaseType switch
        {
            "Initial" => "PendingPurchase",
            "Renewal" => "PendingRenewal",
            "Upgrade" => "PendingUpgrade",
            _ => hasUnresolvedPurchase ? "PendingReview" : null
        };
        var canManage = isAdmin && currentUser.EmailVerified && !currentUser.MustChangePassword;
        var canCheckout = canManage && !hasUnresolvedPurchase;
        var tier = SubscriptionPlan.GetTierLevel(current?.planType);
        var canUpgrade = canCheckout && current != null && scheduled == null && tier > 0 && tier < SubscriptionPlan.GetTierLevel("Premium");
        var active = current != null;

        // Clinic details are scoped to the authenticated user's assigned hospital.
        var ct = HttpContext.RequestAborted;
        var clinicName = await _context.Hospitals.AsNoTracking()
            .Where(x => x.Id == hospitalId)
            .Select(x => x.Name)
            .FirstOrDefaultAsync(ct);

        // Admin contact and purchase information must not be exposed to staff.
        // Resolve the mapped address property without assuming a particular
        // Hospital model revision. Do not substitute an Admin's personal address.
        string? clinicAddress = null;
        if (isAdmin)
        {
            var hospitalModel = _context.Hospitals.EntityType;
            var addressProperty = new[] { "Address", "FullAddress", "FinalAddress" }
                .FirstOrDefault(name => hospitalModel.FindProperty(name)?.ClrType == typeof(string));
            if (addressProperty != null)
            {
                clinicAddress = await _context.Hospitals.AsNoTracking()
                    .Where(x => x.Id == hospitalId)
                    .Select(x => EF.Property<string>(x, addressProperty))
                    .FirstOrDefaultAsync(ct);
            }
        }

        var currentPurchase = isAdmin && current != null
            ? await FindMatchedPurchaseAsync(current.subscriptionId, current.planId, current.Amount, hospitalId, userId, ct)
            : null;
        var scheduledPurchase = isAdmin && scheduled != null
            ? await FindMatchedPurchaseAsync(scheduled.subscriptionId, scheduled.planId, scheduled.Amount, hospitalId, userId, ct)
            : null;

        var scheduledDetails = scheduled == null ? null : new
        {
            scheduled.subscriptionId,
            scheduled.hospitalId,
            scheduled.StartDate,
            scheduled.EndDate,
            scheduled.Amount,
            scheduled.Status,
            scheduled.SupersededAt,
            scheduled.includesCms,
            scheduled.includesLab,
            scheduled.includesPharmacy,
            scheduled.maxBranches,
            scheduled.dailyAppointmentLimit,
            scheduled.planId,
            scheduled.planName,
            scheduled.planType,
            scheduled.durationMonths,
            purchaseId = scheduledPurchase?.PurchaseId,
            purchaseType = scheduledPurchase?.PurchaseType,
            paymentMethod = scheduledPurchase?.PaymentMethod,
            paidAmount = scheduledPurchase?.PaidAmount,
            paymentStatus = scheduledPurchase?.PaymentStatus,
            paymentReference = scheduledPurchase?.PaymentReference,
            lastPaymentDate = scheduledPurchase?.LastPaymentDate,
            paidAt = scheduledPurchase?.LastPaymentDate,
            isGatewayPaymentVerified = scheduledPurchase?.IsGatewayPaymentVerified,
            gatewayMode = scheduledPurchase?.GatewayMode
        };

        return Ok(new
        {
            active,
            onboardingRequired = false,
            hospitalId,
            clinicId = hospitalId,
            clinicName,
            adminName = isAdmin ? currentUser.Name : null,
            email = isAdmin ? currentUser.Email : null,
            mobileNumber = isAdmin ? currentUser.MobileNumber : null,
            address = clinicAddress,
            paymentMethod = currentPurchase?.PaymentMethod,
            purchaseType = currentPurchase?.PurchaseType,
            recordSource = currentPurchase?.PurchaseType,
            activePurchaseId = currentPurchase?.PurchaseId,
            paidAmount = currentPurchase?.PaidAmount,
            paymentStatus = currentPurchase?.PaymentStatus,
            paymentReference = currentPurchase?.PaymentReference,
            lastPaymentDate = currentPurchase?.LastPaymentDate,
            paidAt = currentPurchase?.LastPaymentDate,
            isGatewayPaymentVerified = currentPurchase?.IsGatewayPaymentVerified,
            gatewayMode = currentPurchase?.GatewayMode,
            subscriptionStatus = lifecycle,
            pendingStatus,
            hasSubscriptionHistory = hasHistory,
            hasUnresolvedPurchase,
            currentSubscription = current,
            previousSubscription = current == null ? latest : null,
            scheduledSubscription = scheduledDetails,
            pendingPurchase = pending,
            allowedActions = new
            {
                purchase = canCheckout && lifecycle == "NeverSubscribed",
                renew = canCheckout && scheduled == null &&
                    ((lifecycle == "Active" && !string.Equals(current?.planType, "Free", StringComparison.OrdinalIgnoreCase)) ||
                     lifecycle == "Expired"),
                upgrade = canUpgrade,
                resumePayment = canManage && pending != null &&
                    (pending.PaymentStatus == "Pending" || pending.PaymentStatus == "Failed"),
                checkPaymentStatus = isAdmin && pending != null
            },
            // Keep legacy top-level fields for existing module access checks.
            subscriptionId = current?.subscriptionId,
            startDate = current?.StartDate,
            endDate = current?.EndDate,
            amount = current?.Amount,
            status = current?.Status,
            includesCms = current?.includesCms ?? false,
            includesLab = current?.includesLab ?? false,
            includesPharmacy = current?.includesPharmacy ?? false,
            maxBranches = current?.maxBranches,
            dailyAppointmentLimit = current?.dailyAppointmentLimit,
            planId = current?.planId,
            planName = current?.planName,
            planType = current?.planType,
            durationMonths = current?.durationMonths,
            message = active ? "Active subscription found." : "No active subscription assigned to this clinic."
        });
    }

    private sealed record MatchedSubscriptionPurchase(
        int PurchaseId,
        string? PaymentMethod,
        string PurchaseType,
        decimal PaidAmount,
        string PaymentStatus,
        string? PaymentReference,
        DateTime? LastPaymentDate,
        bool IsGatewayPaymentVerified,
        string? GatewayMode);

    // The existing activation paths use the same UTC instant for the
    // subscription CreatedAt and the purchase ActivatedAt. Match that instant,
    // plan, clinic, creator and amount; fail closed unless uniquely matched.
    private async Task<MatchedSubscriptionPurchase?> FindMatchedPurchaseAsync(
        int subscriptionId, int planId, decimal amount, int hospitalId, int adminUserId, CancellationToken ct)
    {
        var subscriptionKey = await _context.ClinicSubscriptions.AsNoTracking()
            .Where(x => x.Id == subscriptionId && x.HospitalId == hospitalId)
            .Select(x => new { x.CreatedAt, x.CreatedByUserId })
            .FirstOrDefaultAsync(ct);
        if (subscriptionKey == null || subscriptionKey.CreatedByUserId != adminUserId)
            return null;

        var matchingPurchases = await _context.SubscriptionPurchases.AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.AdminUserId == adminUserId &&
                x.SubscriptionPlanId == planId && x.Amount == amount &&
                x.ActivatedAt == subscriptionKey.CreatedAt && x.PaymentStatus == "Paid" &&
                (x.IsGatewayPaymentVerified ||
                 (x.PurchaseType == "Initial" &&
                  x.PurchasedPlanType == "Free" &&
                  x.Amount == 0m &&
                  x.PaymentMethod == "Free")) &&
                (x.PurchaseType == "Initial" || x.PurchaseType == "Renewal" || x.PurchaseType == "Upgrade"))
            .Select(x => new
            {
                x.Id,
                x.PaymentMethod,
                x.PurchaseType,
                x.Amount,
                x.PaymentStatus,
                x.GatewayPaymentId,
                x.TransactionReference,
                x.PaidAt,
                x.IsGatewayPaymentVerified,
                x.GatewayMode
            })
            .Take(2).ToListAsync(ct);
        if (matchingPurchases.Count != 1)
            return null;

        var matched = matchingPurchases[0];
        var reference = !string.IsNullOrWhiteSpace(matched.GatewayPaymentId)
            ? matched.GatewayPaymentId
            : matched.TransactionReference;
        var paidAtUtc = matched.PaidAt.HasValue
            ? DateTime.SpecifyKind(matched.PaidAt.Value, DateTimeKind.Utc)
            : (DateTime?)null;

        // Report the captured purchase amount, not the gross plan price
        // or cumulative payments. Test mode does not collect real money.
        return new MatchedSubscriptionPurchase(
            matched.Id,
            matched.PaymentMethod,
            matched.PurchaseType,
            matched.Amount,
            matched.PaymentStatus,
            reference,
            paidAtUtc,
            matched.IsGatewayPaymentVerified,
            matched.GatewayMode);
    }

    // ============================================================
    // CLINIC SUBSCRIPTION DETAILS BY HOSPITAL ID
    // GET /api/clinic-subscriptions/{hospitalId}
    // Compatibility endpoint for the Admin Console.
    // ============================================================
    [Authorize(Roles = "SuperAdmin,Admin,Doctor,Receptionist,LabTechnician")]
    [HttpGet("~/api/clinic-subscriptions/{hospitalId:int}")]
    public async Task<IActionResult> GetClinicSubscription(int hospitalId)
    {
        if (hospitalId <= 0)
            return BadRequest(new { message = "Valid hospital ID is required." });

        // A clinic user may read only their own clinic subscription.
        // SuperAdmin can inspect any clinic.
        if (!User.IsInRole("SuperAdmin"))
        {
            var assignedHospitalId = await _context.Users.AsNoTracking()
                .Where(x => x.Id == GetCurrentUserId() && x.IsActive)
                .Select(x => x.HospitalId)
                .FirstOrDefaultAsync();
            if (assignedHospitalId != hospitalId)
            {
                return Forbid();
            }
        }

        var now = DateTime.UtcNow;
        var subscription = await _context.ClinicSubscriptions
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId &&
                        x.Status == "Active" &&
                        x.StartDate <= now &&
                        x.EndDate > now && x.SupersededAt == null)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new
            {
                id = x.Id,
                subscriptionId = x.Id,
                hospitalId = x.HospitalId,
                clinicName = x.Hospital != null ? x.Hospital.Name : null,
                subscriptionPlanId = x.SubscriptionPlanId,
                planId = x.SubscriptionPlanId,
                planName = x.PurchasedPlanName ?? (x.SubscriptionPlan != null ? x.SubscriptionPlan.Name : null),
                planType = x.PurchasedPlanType ?? (x.SubscriptionPlan != null ? x.SubscriptionPlan.PlanType : null),
                durationMonths = x.PurchasedDurationMonths ?? (x.SubscriptionPlan != null ? x.SubscriptionPlan.DurationMonths : (int?)null),
                x.StartDate,
                x.EndDate,
                x.Amount,
                x.Status,
                x.IncludesCms,
                x.IncludesLab,
                x.IncludesPharmacy,
                maxBranches = x.PurchasedMaxBranches,
                dailyAppointmentLimit = x.PurchasedDailyAppointmentLimit,
                active = true
            })
            .FirstOrDefaultAsync();

        if (subscription == null)
            return NotFound(new { message = "No current active subscription found for this clinic." });

        return Ok(subscription);
    }


    private IQueryable<SubscriptionPurchase> UnresolvedPurchases(int hospitalId, int adminId) =>
        _context.SubscriptionPurchases.AsNoTracking().Where(x =>
            (x.HospitalId == hospitalId || (x.HospitalId == null && x.AdminUserId == adminId)) &&
            x.ActivatedAt == null &&
            (x.PurchaseType == "Initial" || x.PurchaseType == "Renewal" || x.PurchaseType == "Upgrade"));

    // All checkout paths acquire the same clinic lock inside a serializable transaction.
    private async Task<bool> LockClinicAsync(int hospitalId) =>
        _context.Database.IsMySql()
            ? (await _context.Hospitals.FromSqlInterpolated(
                $"SELECT * FROM Hospitals WHERE Id = {hospitalId} FOR UPDATE")
                .AsNoTracking().ToListAsync()).Count > 0
            : await _context.Hospitals.AsNoTracking().AnyAsync(x => x.Id == hospitalId);

    private Task<User?> LockActiveAdminForUpdateAsync(int adminId) =>
        _context.Database.IsMySql()
            ? _context.Users
                .FromSqlInterpolated($"SELECT * FROM Users WHERE Id = {adminId} AND Role = 'Admin' AND IsActive = 1 FOR UPDATE")
                .FirstOrDefaultAsync()
            : _context.Users.FirstOrDefaultAsync(x => x.Id == adminId && x.Role == "Admin" && x.IsActive);

    private async Task<IActionResult?> CheckUnresolvedAsync(int hospitalId, int adminId)
    {
        var existing = await UnresolvedPurchases(hospitalId, adminId)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync();
        if (existing == null) return null;
        return Conflict(new
        {
            message = "An unresolved subscription purchase exists. Resolve it before starting another checkout.",
            purchaseId = existing.AdminUserId == adminId ? (int?)existing.Id : null,
            paymentStatus = existing.AdminUserId == adminId ? existing.PaymentStatus : null,
            purchaseType = existing.AdminUserId == adminId ? existing.PurchaseType : null,
            requiresReview = existing.AdminUserId != adminId
        });
    }

    [Authorize(Roles = "Admin")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("history")]
    public async Task<IActionResult> PurchaseHistory([FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        var admin = await _context.Users.AsNoTracking().FirstOrDefaultAsync(x =>
            x.Id == GetCurrentUserId() && x.IsActive && x.Role == "Admin");
        if (admin == null) return Unauthorized();
        if (page < 1 || page > 100000 || pageSize < 1 || pageSize > 100)
            return BadRequest(new { message = "Invalid pagination." });
        var query = _context.SubscriptionPurchases.AsNoTracking().Where(x =>
            x.AdminUserId == admin.Id && (x.HospitalId == null || x.HospitalId == admin.HospitalId));
        var totalCount = await query.CountAsync();
        var items = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).Select(x => new
            {
                purchaseId = x.Id,
                x.PurchaseType,
                x.HospitalId,
                x.SubscriptionPlanId,
                planName = x.PurchasedPlanName ?? (x.SubscriptionPlan != null ? x.SubscriptionPlan.Name : null),
                planType = x.PurchasedPlanType ?? (x.SubscriptionPlan != null ? x.SubscriptionPlan.PlanType : null),
                x.Amount,
                x.PaymentStatus,
                status = x.ActivatedAt.HasValue ? "Activated" : x.PaymentStatus,
                x.PaymentMethod,
                x.GatewayPaymentId,
                x.TransactionReference,
                x.IsGatewayPaymentVerified,
                x.GatewayMode,
                x.CreatedAt,
                x.PaidAt,
                x.ActivatedAt,
                x.PurchasedDurationMonths,
                x.PurchasedMaxBranches,
                x.PurchasedDailyAppointmentLimit,
                x.PurchasedIncludesCms,
                x.PurchasedIncludesLab,
                x.PurchasedIncludesPharmacy,
                x.GrossNewPlanAmount,
                x.UnusedCreditAmount,
                x.FinalPayableAmount
            }).ToListAsync();
        return Ok(new { page, pageSize, totalCount, items });
    }

    // ============================================================
    // ADMIN - INITIAL CHECKOUT AFTER CLINIC CREATION
    // POST /api/subscriptions/checkout
    // Creates a pending purchase linked to the Admin's existing clinic.
    // Does not activate any subscription or confirm payment.
    // ============================================================
    [Authorize(Roles = "Admin")]
    [HttpPost("checkout")]
    public async Task<IActionResult> Checkout([FromBody] DirectSubscriptionCheckoutDto dto)
    {
        if (dto == null || dto.SubscriptionPlanId <= 0)
            return BadRequest(new { message = "Valid subscription plan is required." });

        var method = NormalizePaymentMethod(dto.PaymentMethod);
        if (method == null)
            return BadRequest(new { message = "Payment method must be UPI, Card, or NetBanking." });

        var adminId = GetCurrentUserId();
        if (adminId <= 0)
            return Unauthorized(new { message = "Invalid Admin token." });

        // Prevent concurrent initial checkouts for the same clinic/Admin.
        await using var tx = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var admin = (await _context.Users
            .FromSqlInterpolated($"SELECT * FROM Users WHERE Id = {adminId} FOR UPDATE")
            .ToListAsync())
            .FirstOrDefault(x => x.Role == "Admin" && x.IsActive);
        if (admin == null) return Unauthorized();
        if (!admin.EmailVerified)
            return StatusCode(403, new { message = "Verify your email before purchasing a subscription." });
        if (admin.MustChangePassword)
            return StatusCode(403, new { message = "Change your temporary password before subscription checkout." });
        if (!admin.HospitalId.HasValue)
            return Conflict(new { message = "Create your clinic before selecting a subscription.", clinicCreationRequired = true });

        var hospitalId = admin.HospitalId.Value;
        var clinicExists = await LockClinicAsync(hospitalId);
        if (!clinicExists)
            return Conflict(new { message = "The Admin's assigned clinic was not found." });

        // An initial purchase is only valid for a clinic that has never
        // activated a subscription. Expired clinics must use renewal.
        if (await _context.ClinicSubscriptions.AsNoTracking()
            .AnyAsync(x => x.HospitalId == hospitalId))
            return Conflict(new { message = "This clinic already has subscription history. Use renewal or upgrade checkout." });

        if (await _context.SubscriptionPurchases.AnyAsync(x => x.HospitalId == hospitalId && x.ActivatedAt != null))
            return Conflict(new { message = "Existing activated purchase requires subscription history review." });
        var blocked = await CheckUnresolvedAsync(hospitalId, admin.Id);
        if (blocked != null) return blocked;

        var plan = await _context.SubscriptionPlans.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == dto.SubscriptionPlanId && x.IsActive && !x.IsDeleted);
        if (plan == null)
            return NotFound(new { message = "Active subscription plan not found." });
        if (plan.IsFreePlan || plan.Price <= 0m)
        {
            return BadRequest(new
            {
                message = "Free subscription plans do not use paid checkout. Activate the plan directly.",
                code = "FREE_PLAN_ACTIVATION_REQUIRED"
            });
        }
        if (!plan.IsAvailableForPurchase)
            return BadRequest(new { message = "Selected subscription plan is not available for checkout." });

        // Reject new checkout when the saved merchant cannot accept payments.
        // Existing purchases remain recoverable through their original payment APIs.
        if (await GetReadyGatewayModeAsync() == null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "Online payment is currently unavailable. Please contact the platform administrator.",
                code = "PAYMENT_GATEWAY_UNAVAILABLE",
                paymentGatewayReady = false
            });

        var purchase = new SubscriptionPurchase
        {
            Name = admin.Name ?? string.Empty,
            Email = admin.Email ?? string.Empty,
            MobileNumber = admin.MobileNumber ?? string.Empty,
            AdminUserId = admin.Id,
            HospitalId = hospitalId,
            AdminCreationStatus = "Created",
            SubscriptionPlanId = plan.Id,
            PurchasedPlanName = plan.Name,
            PurchasedPlanType = plan.PlanType,
            PurchaseType = "Initial",
            PurchasedDurationMonths = plan.DurationMonths,
            PurchasedIncludesCms = true,
            PurchasedIncludesLab = plan.IncludesLab,
            PurchasedIncludesPharmacy = plan.IncludesPharmacy,
            PurchasedMaxBranches = plan.MaxBranches,
            PurchasedDailyAppointmentLimit = plan.DailyAppointmentLimit,
            Amount = plan.Price,
            GrossNewPlanAmount = plan.Price,
            FinalPayableAmount = plan.Price,
            PaymentMethod = method,
            PaymentStatus = "Pending",
            CreatedAt = DateTime.UtcNow
        };

        _context.SubscriptionPurchases.Add(purchase);
        await _context.SaveChangesAsync();
        QueueSuperAdminSubscriptionNotification(
            "Initial subscription checkout created",
            $"Admin {admin.Email} created Initial purchase #{purchase.Id} for clinic #{hospitalId}, plan {plan.Name}; payment pending.");
        await _context.SaveChangesAsync();
        await tx.CommitAsync();

        return StatusCode(201, new
        {
            message = "Initial subscription purchase created for the clinic. Continue to Cashfree payment.",
            purchaseId = purchase.Id,
            hospitalId,
            clinicId = hospitalId,
            purchaseType = purchase.PurchaseType,
            planId = plan.Id,
            planName = plan.Name,
            planType = plan.PlanType,
            durationMonths = plan.DurationMonths,
            includesCms = purchase.PurchasedIncludesCms,
            includesLab = purchase.PurchasedIncludesLab,
            includesPharmacy = purchase.PurchasedIncludesPharmacy,
            maxBranches = purchase.PurchasedMaxBranches,
            dailyAppointmentLimit = purchase.PurchasedDailyAppointmentLimit,
            amount = purchase.Amount,
            currency = "INR",
            paymentMethod = purchase.PaymentMethod,
            paymentStatus = purchase.PaymentStatus,
            paymentGatewayReady = await GetReadyGatewayModeAsync() != null,
            subscriptionActive = false
        });
    }

    public sealed class DirectSubscriptionCheckoutDto
    {
        public string? Name { get; set; }
        public string? Email { get; set; }
        public string? MobileNumber { get; set; }
        public int SubscriptionPlanId { get; set; }
        public string? PaymentMethod { get; set; }
    }

    // ============================================================
    // ADMIN - ACTIVATE ZERO-COST FREE SUBSCRIPTION (NO GATEWAY ORDER)
    // POST /api/subscriptions/free/activate
    // Validates authenticated Admin, clinic setup, and one-time Free eligibility.
    // ============================================================
    [Authorize(Roles = "Admin")]
    [HttpPost("free/activate")]
    public async Task<IActionResult> ActivateFreePlan([FromBody] FreeSubscriptionActivationDto dto)
    {
        if (dto == null || dto.SubscriptionPlanId <= 0)
            return BadRequest(new { message = "Valid subscription plan is required." });

        var adminId = GetCurrentUserId();
        if (adminId <= 0)
            return Unauthorized(new { message = "Invalid Admin token." });

        await using var tx = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable)
            : null;

        var admin = await LockActiveAdminForUpdateAsync(adminId);
        if (admin == null) return Unauthorized();
        if (!admin.EmailVerified)
            return StatusCode(403, new { message = "Verify your email before activating a subscription." });
        if (admin.MustChangePassword)
            return StatusCode(403, new { message = "Change your temporary password before activating a subscription." });
        if (!admin.HospitalId.HasValue)
            return Conflict(new { message = "Create your clinic before selecting a subscription.", clinicCreationRequired = true });

        var hospitalId = admin.HospitalId.Value;
        var clinicExists = await LockClinicAsync(hospitalId);
        if (!clinicExists)
            return Conflict(new { message = "The Admin's assigned clinic was not found." });

        var plan = await _context.SubscriptionPlans.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == dto.SubscriptionPlanId && x.IsActive && !x.IsDeleted);
        if (plan == null)
            return NotFound(new { message = "Active subscription plan not found." });

        if (!plan.IsFreePlan || plan.Price != 0m || !plan.IncludesCms || !IsValidDuration(plan.DurationMonths))
        {
            return BadRequest(new
            {
                message = "Selected plan is not a valid zero-cost Free subscription plan.",
                code = "INVALID_FREE_PLAN"
            });
        }

        if (await _context.ClinicSubscriptions.AsNoTracking().AnyAsync(x => x.HospitalId == hospitalId) ||
            await _context.SubscriptionPurchases.AsNoTracking().AnyAsync(x => x.HospitalId == hospitalId && x.ActivatedAt != null))
        {
            return Conflict(new
            {
                message = "This clinic already has subscription history. Free plans are only available for eligible first-time onboarding.",
                code = "FREE_PLAN_NOT_ELIGIBLE"
            });
        }

        var blocked = await CheckUnresolvedAsync(hospitalId, admin.Id);
        if (blocked != null) return blocked;

        var normalizedEmail = (admin.Email ?? string.Empty).Trim().ToLowerInvariant();
        var normalizedMobile = (admin.MobileNumber ?? string.Empty).Trim();
        var hasClaimedFreeBefore = await _context.SubscriptionPurchases.AsNoTracking()
            .AnyAsync(x =>
                (x.PurchasedPlanType == "Free" || x.Amount == 0m) &&
                (x.AdminUserId == admin.Id ||
                 (!string.IsNullOrEmpty(normalizedEmail) && x.Email.ToLower() == normalizedEmail) ||
                 (!string.IsNullOrEmpty(normalizedMobile) && x.MobileNumber == normalizedMobile)));

        if (!hasClaimedFreeBefore)
        {
            hasClaimedFreeBefore = await _context.ClinicSubscriptions.AsNoTracking()
                .AnyAsync(x =>
                    x.CreatedByUserId == admin.Id &&
                    (x.PurchasedPlanType == "Free" || x.Amount == 0m));
        }

        if (hasClaimedFreeBefore)
        {
            return Conflict(new
            {
                message = "A Free subscription has already been used for this clinic owner account, email, or mobile number.",
                code = "FREE_PLAN_ALREADY_CLAIMED"
            });
        }

        var activeBranchCount = await _context.Branches.AsNoTracking()
            .CountAsync(x => x.HospitalId == hospitalId && x.IsActive);
        if (activeBranchCount > plan.MaxBranches)
        {
            return Conflict(new
            {
                message =
                    $"Selected Free plan allows up to {plan.MaxBranches} active branch(es), " +
                    $"but your clinic currently has {activeBranchCount} active branch(es)."
            });
        }

        var now = DateTime.UtcNow;
        var purchase = new SubscriptionPurchase
        {
            Name = admin.Name ?? string.Empty,
            Email = normalizedEmail,
            MobileNumber = normalizedMobile,
            AdminUserId = admin.Id,
            HospitalId = hospitalId,
            AdminCreationStatus = "Created",
            SubscriptionPlanId = plan.Id,
            PurchasedPlanName = plan.Name,
            PurchasedPlanType = "Free",
            PurchaseType = "Initial",
            PurchasedDurationMonths = plan.DurationMonths,
            PurchasedIncludesCms = true,
            PurchasedIncludesLab = plan.IncludesLab,
            PurchasedIncludesPharmacy = plan.IncludesPharmacy,
            PurchasedMaxBranches = plan.MaxBranches,
            PurchasedDailyAppointmentLimit = plan.DailyAppointmentLimit,
            Amount = 0m,
            GrossNewPlanAmount = 0m,
            FinalPayableAmount = 0m,
            PaymentMethod = "Free",
            PaymentStatus = "Paid",
            IsGatewayPaymentVerified = false,
            GatewayMode = null,
            PaidAt = now,
            ActivatedAt = now,
            CreatedAt = now
        };

        _context.SubscriptionPurchases.Add(purchase);

        var subscription = new ClinicSubscription
        {
            HospitalId = hospitalId,
            SubscriptionPlanId = plan.Id,
            PurchasedPlanName = plan.Name,
            PurchasedPlanType = "Free",
            PurchasedDurationMonths = plan.DurationMonths,
            StartDate = now,
            EndDate = now.AddMonths(plan.DurationMonths),
            Amount = 0m,
            Status = "Active",
            IncludesCms = true,
            IncludesLab = plan.IncludesLab,
            IncludesPharmacy = plan.IncludesPharmacy,
            PurchasedMaxBranches = plan.MaxBranches,
            PurchasedDailyAppointmentLimit = plan.DailyAppointmentLimit,
            CreatedByUserId = admin.Id,
            CreatedAt = now
        };

        _context.ClinicSubscriptions.Add(subscription);
        await _context.SaveChangesAsync();

        QueueSuperAdminSubscriptionNotification(
            "Free subscription activated",
            $"Admin {admin.Email} activated Free plan {plan.Name} (#{plan.Id}) for clinic #{hospitalId}; validity {plan.DurationMonths} month(s).");

        _context.AuditLogs.Add(new AuditLog
        {
            UserId = admin.Id,
            UserName = admin.Email ?? admin.Name ?? "Admin",
            Role = "Admin",
            Action = "FreeSubscriptionActivated",
            SystemAction = $"Activated Free plan #{plan.Id} ({plan.Name}) for clinic #{hospitalId}; purchase #{purchase.Id}, subscription #{subscription.Id}.",
            IpAddress = HttpContext?.Connection?.RemoteIpAddress?.ToString(),
            Browser = Request?.Headers.UserAgent.FirstOrDefault(),
            IsLoginActivity = false,
            Timestamp = now,
            LoginTime = now
        });

        await _context.SaveChangesAsync();
        if (tx != null)
            await tx.CommitAsync();

        return StatusCode(201, new
        {
            message = "Free subscription plan activated successfully.",
            purchaseId = purchase.Id,
            subscriptionId = subscription.Id,
            hospitalId,
            clinicId = hospitalId,
            purchaseType = purchase.PurchaseType,
            planId = plan.Id,
            planName = plan.Name,
            planType = "Free",
            isFree = true,
            durationMonths = plan.DurationMonths,
            startDate = subscription.StartDate,
            endDate = subscription.EndDate,
            includesCms = subscription.IncludesCms,
            includesLab = subscription.IncludesLab,
            includesPharmacy = subscription.IncludesPharmacy,
            maxBranches = subscription.PurchasedMaxBranches,
            dailyAppointmentLimit = subscription.PurchasedDailyAppointmentLimit,
            amount = 0m,
            currency = "INR",
            paymentMethod = purchase.PaymentMethod,
            paymentStatus = purchase.PaymentStatus,
            subscriptionActive = true
        });
    }

    public sealed class FreeSubscriptionActivationDto
    {
        public int SubscriptionPlanId { get; set; }
    }


    // ============================================================
    // PUBLIC - LIST CMS OWNER PAYMENT METHODS
    // GET /api/subscriptions/payment-methods
    // Merchant readiness is resolved from the same database credential records
    // used by the CMS payment settings workflow, not hard-coded appsettings.
    // This is an availability hint; order creation must independently enforce
    // merchant readiness and verify credentials before contacting Cashfree.
    // ============================================================
    [AllowAnonymous]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [HttpGet("payment-methods")]
    public async Task<IActionResult> GetPaymentMethods()
    {
        var mode = await GetReadyGatewayModeAsync();
        var configured = mode != null;
        return Ok(new
        {
            gatewayConfigured = configured,
            merchant = "CMS Owner",
            mode = configured ? mode : null,
            paymentMethods = new[]
            {
                new { code = "UPI", name = "UPI", enabled = configured, liveProcessingAvailable = configured && mode == "Live" },
                new { code = "Card", name = "Debit / Credit Card", enabled = configured, liveProcessingAvailable = configured && mode == "Live" },
                new { code = "NetBanking", name = "Net Banking", enabled = configured, liveProcessingAvailable = configured && mode == "Live" }
            }
        });
    }

    // ============================================================
    // PUBLIC - DEVELOPMENT-ONLY DUMMY PAYMENT SUCCESS / FAILURE
    // POST /api/subscriptions/payments/initiate
    // Does not collect money. Failed purchases may be retried.
    // ============================================================
    // Development simulation is restricted to SuperAdmin. Never expose a
    // public endpoint that can mark an arbitrary purchase as Paid.
    [Authorize(Roles = "SuperAdmin")]
    [HttpPost("payments/initiate")]
    public async Task<IActionResult> InitiatePayment(
        [FromBody] InitiateSubscriptionPaymentDto dto)
    {
        if (dto == null || dto.PurchaseId <= 0)
            return BadRequest(new { message = "Valid purchase ID is required." });

        // Never simulate a payment outside Development, including repeat calls.
        if (!_environment.IsDevelopment() || !_configuration.GetValue<bool>("DemoPayments:Enabled") ||
            !IsFinancialEnvironmentAllowed("Test"))
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                message = "Dummy payments are available only in Development. No money was collected."
            });

        var method = NormalizePaymentMethod(dto.PaymentMethod);
        if (method == null)
            return BadRequest(new { message = "Payment method must be UPI, Card, or NetBanking." });

        var outcome = dto.SimulateResult?.Trim();
        if (!string.Equals(outcome, "Success", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(outcome, "Failed", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "simulateResult must be Success or Failed." });

        // Lock the purchase row until the transaction completes to avoid two
        // concurrent requests both confirming a payment.
        await using var tx = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var purchase = (await _context.SubscriptionPurchases
            .FromSqlInterpolated($"SELECT * FROM SubscriptionPurchases WHERE Id = {dto.PurchaseId} FOR UPDATE")
            .ToListAsync())
            .FirstOrDefault();

        if (purchase == null)
            return NotFound(new { message = "Subscription purchase not found." });

        if (purchase.CashfreeCredentialId.HasValue || !string.IsNullOrWhiteSpace(purchase.GatewayOrderId) ||
            purchase.IsGatewayPaymentVerified || purchase.ActivatedAt.HasValue)
            return Conflict(new { message = "A gateway payment attempt cannot be simulated." });

        if (!string.Equals(purchase.PaymentMethod, method, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "Payment method does not match checkout selection." });

        if (purchase.PaymentStatus == "Paid")
            return Conflict(new
            {
                purchaseId = purchase.Id,
                paymentStatus = purchase.PaymentStatus,
                paidAt = purchase.PaidAt,
                message = "This purchase is already paid. Another payment cannot be simulated."
            });

        if (purchase.PaymentStatus != "Pending" && purchase.PaymentStatus != "Failed")
            return Conflict(new { message = "Only pending or failed purchases can be simulated." });

        var success = string.Equals(outcome, "Success", StringComparison.OrdinalIgnoreCase);
        var attemptedAt = DateTime.UtcNow;
        var reference = $"SIM-{attemptedAt:yyyyMMddHHmmss}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(8))}";

        purchase.PaymentAttemptCount += 1;
        purchase.LastPaymentAttemptAt = attemptedAt;
        purchase.TransactionReference = reference;
        purchase.PaymentFailureReason = success ? null : "Simulated payment failure (Development only).";
        purchase.PaymentStatus = success ? "Paid" : "Failed";
        purchase.PaidAt = success ? attemptedAt : null;
        // A simulated transaction is not a verified external gateway transaction.
        purchase.GatewayPaymentId = null;
        QueueSuperAdminSubscriptionNotification(
            success ? "Subscription Demo Payment Successful" : "Subscription Demo Payment Failed",
            $"Subscription purchase #{purchase.Id} ({purchase.PurchaseType}) for {purchase.Name}: " +
            $"{(success ? "simulated payment succeeded" : "simulated payment failed")}. " +
            $"Amount: ₹{purchase.Amount:F2}. Development simulation only; no real payment collected.");
        await _context.SaveChangesAsync();
        await tx.CommitAsync();

        return Ok(new
        {
            purchaseId = purchase.Id,
            amount = purchase.Amount,
            currency = "INR",
            paymentMethod = purchase.PaymentMethod,
            paymentStatus = purchase.PaymentStatus,
            paidAt = purchase.PaidAt,
            transactionReference = purchase.TransactionReference,
            paymentFailureReason = purchase.PaymentFailureReason,
            paymentAttemptCount = purchase.PaymentAttemptCount,
            lastPaymentAttemptAt = purchase.LastPaymentAttemptAt,
            simulatedPayment = true,
            realPaymentCollected = false,
            gatewayConfigured = false,
            paymentGatewayReady = false,
            liveProcessingAvailable = false,
            canRetry = !success,
            eligibleForAdminCreation = success && purchase.PurchaseType == "Initial" && purchase.AdminCreationStatus == "Pending",
            message = success
                ? "Dummy payment successful. No real money collected. Awaiting Super Admin account creation."
                : "Dummy payment failed. No real money collected. Retry using the same purchase ID."
        });
    }

    // ============================================================
    // PUBLIC DEVELOPMENT SIMULATION: records Paid or Failed.
    // Simulated Paid is NOT a verified real payment; never expose in production.
    // POST /api/subscriptions/demo/payments/confirm
    // ============================================================
    [AllowAnonymous]
    [HttpPost("demo/payments/confirm")]
    public async Task<IActionResult> ConfirmDemoPayment([FromBody] ConfirmDemoPaymentDto dto)
    {
        if (!DemoPreviewEnabled())
            return StatusCode(StatusCodes.Status403Forbidden,
                new { message = "Payment simulation is disabled." });

        if (dto == null || dto.PurchaseId <= 0 || string.IsNullOrWhiteSpace(dto.DemoToken))
            return BadRequest(new { message = "Purchase ID and demo token are required." });

        var method = NormalizePaymentMethod(dto.PaymentMethod);
        if (method == null)
            return BadRequest(new { message = "Payment method must be UPI, Card, or NetBanking." });

        var success = string.Equals(dto.SimulateResult?.Trim(), "Success", StringComparison.OrdinalIgnoreCase);
        var failed = string.Equals(dto.SimulateResult?.Trim(), "Failed", StringComparison.OrdinalIgnoreCase);
        if (!success && !failed)
            return BadRequest(new { message = "simulateResult must be Success or Failed." });

        // Restrict client-supplied reasons to a short set of safe demo codes.
        var failureReason = dto.FailureReason?.Trim();
        var permittedReasons = new[] { "SIMULATED_BANK_DECLINED", "SIMULATED_INSUFFICIENT_FUNDS",
            "SIMULATED_TIMEOUT", "SIMULATED_UPI_FAILED", "SIMULATED_NETWORK_ERROR" };
        if (failed && !permittedReasons.Contains(failureReason, StringComparer.OrdinalIgnoreCase))
            failureReason = "SIMULATED_BANK_DECLINED";

        await using var tx = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var purchase = (await _context.SubscriptionPurchases
            .FromSqlInterpolated($"SELECT * FROM SubscriptionPurchases WHERE Id = {dto.PurchaseId} FOR UPDATE")
            .ToListAsync())
            .FirstOrDefault();

        if (purchase == null || !ValidateDemoToken(purchase, dto.DemoToken))
            return Unauthorized(new { message = "Invalid or expired demo payment token." });

        if (purchase.PurchaseType != "Initial")
            return Conflict(new { message = "Public demo confirmation supports initial checkout only." });
        if (purchase.CashfreeCredentialId.HasValue || !string.IsNullOrWhiteSpace(purchase.GatewayOrderId) ||
            purchase.IsGatewayPaymentVerified || purchase.ActivatedAt.HasValue)
            return Conflict(new { message = "A gateway payment attempt cannot be simulated." });

        if (!string.Equals(purchase.PaymentMethod, method, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "Payment method does not match checkout." });
        if (purchase.PaymentStatus != "Pending" && purchase.PaymentStatus != "Failed")
            return Conflict(new { message = "Purchase is already completed.", paymentStatus = purchase.PaymentStatus });

        var now = DateTime.UtcNow;
        purchase.PaymentAttemptCount++;
        purchase.LastPaymentAttemptAt = now;
        purchase.TransactionReference = $"DEMO-{now:yyyyMMddHHmmss}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(8))}";
        purchase.PaymentFailureReason = success ? null : failureReason;
        purchase.PaymentStatus = success ? "Paid" : "Failed";
        // DEVELOPMENT SIMULATION ONLY: PaidAt represents simulated completion, not gateway settlement.
        purchase.PaidAt = success ? now : null;
        purchase.GatewayPaymentId = null;
        QueueSuperAdminSubscriptionNotification(
            success ? "Subscription Demo Payment Successful" : "Subscription Demo Payment Failed",
            $"Initial subscription purchase #{purchase.Id} for {purchase.Name}: " +
            $"{(success ? "simulated payment succeeded" : "simulated payment failed")}. " +
            $"Amount: ₹{purchase.Amount:F2}. Demo only; no real payment collected.");
        await _context.SaveChangesAsync();
        await tx.CommitAsync();

        return Ok(new
        {
            purchaseId = purchase.Id,
            paymentStatus = purchase.PaymentStatus,
            paymentMethod = purchase.PaymentMethod,
            amount = purchase.Amount,
            transactionReference = purchase.TransactionReference,
            paymentFailureReason = purchase.PaymentFailureReason,
            paymentAttemptCount = purchase.PaymentAttemptCount,
            simulatedPayment = true,
            realPaymentCollected = false,
            eligibleForAdminCreation = success,
            canRetry = !success,
            message = success
                ? "Simulated payment marked Paid. SuperAdmin can now create the Admin. No real money collected."
                : "Demo payment failed. You can try again using the same purchase ID."
        });
    }

    public sealed class ConfirmDemoPaymentDto
    {
        public int PurchaseId { get; set; }
        public string? PaymentMethod { get; set; }
        public string? SimulateResult { get; set; }
        public string? FailureReason { get; set; }
        public string? DemoToken { get; set; }
    }

    // This feature deliberately does not use DemoPayments:Enabled.
    // Development-only simulation; writes Paid/PaidAt for end-to-end testing. Never enable for real customers.
    private bool DemoPreviewEnabled() =>
        _environment.IsDevelopment() && IsFinancialEnvironmentAllowed("Test") &&
        _configuration.GetValue<bool>("DemoPayments:PreviewEnabled") &&
        Encoding.UTF8.GetByteCount(_configuration["DemoPayments:SigningKey"] ?? "") >= 32;

    private string CreateDemoToken(SubscriptionPurchase purchase)
    {
        // Use stable fields. SQL Server can change DateTime tick precision
        // between checkout and the subsequent payment confirmation request.
        var payload = $"CMS-DEMO-V2:{purchase.Id}:{purchase.PaymentMethod}";
        var key = Encoding.UTF8.GetBytes(_configuration["DemoPayments:SigningKey"]!);
        var signature = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(payload));
        return Convert.ToBase64String(signature).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private bool ValidateDemoToken(SubscriptionPurchase purchase, string suppliedToken)
    {
        // CreatedAt is stored in UTC; SQL Server typically reads it back
        // with DateTimeKind.Unspecified, so interpret it explicitly as UTC.
        var createdAtUtc = DateTime.SpecifyKind(purchase.CreatedAt, DateTimeKind.Utc);
        if (createdAtUtc.AddMinutes(30) < DateTime.UtcNow)
            return false;

        var expected = CreateDemoToken(purchase);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var suppliedBytes = Encoding.UTF8.GetBytes(suppliedToken.Trim());
        return CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes);
    }

    // ============================================================
    // ADMIN - RENEWAL CHECKOUT (PAYMENT NOT PROCESSED HERE)
    // POST /api/subscriptions/renewals/checkout
    // ============================================================
    [Authorize(Roles = "Admin")]
    [HttpPost("renewals/checkout")]
    public async Task<IActionResult> RenewalCheckout([FromBody] RenewalCheckoutDto dto)
    {
        if (dto == null || dto.SubscriptionPlanId <= 0)
            return BadRequest(new { message = "Valid subscription plan is required." });

        var userId = GetCurrentUserId();
        await using var tx = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable)
            : null;
        var admin = await LockActiveAdminForUpdateAsync(userId);
        if (admin == null) return Unauthorized();
        if (!admin.HospitalId.HasValue)
            return Conflict(new { message = "Create your clinic before renewing." });

        var method = NormalizePaymentMethod(dto.PaymentMethod);
        if (method == null)
            return BadRequest(new { message = "Payment method must be UPI, Card, or NetBanking." });

        if (!admin.EmailVerified || admin.MustChangePassword)
            return StatusCode(403, new { message = "Complete account verification before checkout." });
        if (!await LockClinicAsync(admin.HospitalId.Value)) return Conflict(new { message = "Clinic not found." });
        var blocked = await CheckUnresolvedAsync(admin.HospitalId.Value, admin.Id);
        if (blocked != null) return blocked;
        var now = DateTime.UtcNow;
        var plan = await _context.SubscriptionPlans.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == dto.SubscriptionPlanId && x.IsActive && !x.IsDeleted);
        if (plan == null)
            return BadRequest(new { message = "Valid active paid plan is required." });
        if (plan.IsFreePlan || plan.Price <= 0m)
            return Conflict(new { message = "Free plans cannot be used for subscription renewal.", code = "FREE_PLAN_RENEWAL_NOT_ALLOWED" });
        if (!plan.IsAvailableForPurchase)
            return BadRequest(new { message = "Valid active paid plan is required." });

        var previous = await _context.ClinicSubscriptions.AsNoTracking().Include(x => x.SubscriptionPlan)
            .Where(x => x.HospitalId == admin.HospitalId && x.SupersededAt == null &&
                x.SupersededBySubscriptionId == null)
            .OrderByDescending(x => x.EndDate).ThenByDescending(x => x.Id).FirstOrDefaultAsync();
        if (previous == null || !plan.CanRenewFrom(previous, now))
            return Conflict(new { message = "Renewal requires an eligible active or expired subscription and compatible plan." });
        var activeBranchCount = await _context.Branches
            .CountAsync(x => x.HospitalId == admin.HospitalId && x.IsActive);
        if (activeBranchCount > plan.MaxBranches)
        {
            return Conflict(new
            {
                message =
                    $"Selected plan allows up to {plan.MaxBranches} active branch(es), " +
                    $"but your clinic currently has {activeBranchCount} active branch(es). Choose a plan with a higher branch limit."
            });
        }

        // Reject new checkout when the saved merchant cannot accept payments.
        // Existing purchases remain recoverable through their original payment APIs.
        if (await GetReadyGatewayModeAsync() == null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "Online payment is currently unavailable. Please contact the platform administrator.",
                code = "PAYMENT_GATEWAY_UNAVAILABLE",
                paymentGatewayReady = false
            });

        var purchase = new SubscriptionPurchase
        {
            Name = admin.Name ?? "Clinic Admin",
            Email = (admin.Email ?? string.Empty).Trim().ToLowerInvariant(),
            MobileNumber = admin.MobileNumber ?? string.Empty,
            SubscriptionPlanId = plan.Id,
            PurchasedPlanName = plan.Name,
            PurchasedPlanType = plan.PlanType,
            PurchaseType = "Renewal",
            PurchasedDurationMonths = plan.DurationMonths,
            PurchasedIncludesCms = true,
            PurchasedIncludesLab = plan.IncludesLab,
            PurchasedIncludesPharmacy = plan.IncludesPharmacy,
            PurchasedMaxBranches = plan.MaxBranches,
            PurchasedDailyAppointmentLimit = plan.DailyAppointmentLimit,
            Amount = plan.Price,
            GrossNewPlanAmount = plan.Price,
            FinalPayableAmount = plan.Price,
            PaymentMethod = method,
            PaymentStatus = "Pending",
            AdminCreationStatus = "Created",
            AdminUserId = admin.Id,
            HospitalId = admin.HospitalId,
            CreatedAt = DateTime.UtcNow
        };
        _context.SubscriptionPurchases.Add(purchase);
        await _context.SaveChangesAsync();
        QueueSuperAdminSubscriptionNotification(
            "Subscription Renewal Checkout Created",
            $"Renewal checkout #{purchase.Id} created for clinic #{purchase.HospitalId}, " +
            $"Admin #{admin.Id}. Plan: {plan.Name}; amount: ₹{purchase.Amount:F2}. " +
            "Payment pending; no money collected.");
        await _context.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new
        {
            message = "Renewal checkout created. No payment was collected.",
            purchaseId = purchase.Id,
            hospitalId = purchase.HospitalId,
            subscriptionPlanId = plan.Id,
            planName = plan.Name,
            planType = plan.PlanType,
            durationMonths = plan.DurationMonths,
            includesCms = true,
            includesLab = plan.IncludesLab,
            includesPharmacy = plan.IncludesPharmacy,
            maxBranches = purchase.PurchasedMaxBranches,
            dailyAppointmentLimit = purchase.PurchasedDailyAppointmentLimit,
            amount = purchase.Amount,
            paymentMethod = purchase.PaymentMethod,
            paymentStatus = purchase.PaymentStatus,
            paymentGatewayReady = await GetReadyGatewayModeAsync() != null
        });
    }

    // ============================================================
    // ADMIN - UPGRADE QUOTE AND CHECKOUT
    // Only Basic -> Super/Premium and Super -> Premium.
    // No payment is collected here. Amounts are computed server-side.
    // ============================================================
    [Authorize(Roles = "Admin")]
    [HttpPost("upgrades/checkout")]
    public async Task<IActionResult> UpgradeCheckout([FromBody] RenewalCheckoutDto dto)
    {
        if (dto == null || dto.SubscriptionPlanId <= 0)
            return BadRequest(new { message = "Valid new subscription plan is required." });

        var userId = GetCurrentUserId();
        await using var tx = _context.Database.IsRelational()
            ? await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable)
            : null;
        var admin = await LockActiveAdminForUpdateAsync(userId);
        if (admin == null) return Unauthorized();
        if (!admin.HospitalId.HasValue) return Conflict(new { message = "Clinic onboarding required." });
        var method = NormalizePaymentMethod(dto.PaymentMethod);
        if (method == null) return BadRequest(new { message = "Invalid payment method." });

        var now = DateTime.UtcNow;
        if (!admin.EmailVerified || admin.MustChangePassword)
            return StatusCode(403, new { message = "Complete account verification before checkout." });
        if (!await LockClinicAsync(admin.HospitalId.Value)) return Conflict(new { message = "Clinic not found." });
        var blocked = await CheckUnresolvedAsync(admin.HospitalId.Value, admin.Id);
        if (blocked != null) return blocked;
        if (await _context.ClinicSubscriptions.AnyAsync(x => x.HospitalId == admin.HospitalId &&
            x.Status == "Active" && x.StartDate > now && x.SupersededAt == null))
            return Conflict(new { message = "A scheduled renewal exists; upgrade requires review." });
        var current = await _context.ClinicSubscriptions
            .Include(x => x.SubscriptionPlan)
            .Where(x => x.HospitalId == admin.HospitalId && x.Status == "Active" &&
                        x.StartDate <= now && x.EndDate > now && x.SupersededAt == null)
            .OrderByDescending(x => x.StartDate).FirstOrDefaultAsync();
        if (current == null) return Conflict(new { message = "An active subscription is required for an upgrade." });
        var plan = await _context.SubscriptionPlans.AsNoTracking().FirstOrDefaultAsync(x =>
            x.Id == dto.SubscriptionPlanId && x.IsActive && !x.IsDeleted && x.IncludesCms);
        if (plan == null || !IsValidDuration(plan.DurationMonths))
            return BadRequest(new { message = "Valid active new plan required." });
        if (plan.IsFreePlan || plan.Price <= 0m)
            return Conflict(new { message = "Cannot upgrade to a Free subscription plan.", code = "FREE_PLAN_UPGRADE_NOT_ALLOWED" });
        if (!plan.CanUpgradeFrom(current, now))
            return Conflict(new { message = "Upgrade requires a higher tier and preservation of purchased entitlements." });

        // Use elapsed ticks rather than rounded whole days for the unused portion.
        // Current.Amount is the eligible paid amount stored on the active subscription.
        var totalTicks = (current.EndDate - current.StartDate).Ticks;
        var remainingTicks = Math.Max(0L, (current.EndDate - now).Ticks);
        var credit = totalTicks <= 0 ? 0m : decimal.Round(
            current.Amount * remainingTicks / totalTicks, 2, MidpointRounding.AwayFromZero);
        credit = Math.Min(Math.Max(0m, credit), plan.Price);
        var payable = plan.Price - credit;
        if (payable <= 0m) return Conflict(new { message = "Zero-balance upgrades require a separate authorization workflow." });

        // Reject new checkout when the saved merchant cannot accept payments.
        // Existing purchases remain recoverable through their original payment APIs.
        if (await GetReadyGatewayModeAsync() == null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "Online payment is currently unavailable. Please contact the platform administrator.",
                code = "PAYMENT_GATEWAY_UNAVAILABLE",
                paymentGatewayReady = false
            });

        var purchase = new SubscriptionPurchase
        {
            Name = admin.Name ?? "Clinic Admin",
            Email = (admin.Email ?? string.Empty).Trim().ToLowerInvariant(),
            MobileNumber = admin.MobileNumber ?? string.Empty,
            SubscriptionPlanId = plan.Id,
            PurchasedPlanName = plan.Name,
            PurchasedPlanType = plan.PlanType,
            PurchaseType = "Upgrade",
            OriginalSubscriptionId = current.Id,
            OriginalPaidAmount = current.Amount,
            UnusedCreditAmount = credit,
            GrossNewPlanAmount = plan.Price,
            FinalPayableAmount = payable,
            Amount = payable,
            UpgradeMode = "FreshTerm",
            PurchasedDurationMonths = plan.DurationMonths,
            PurchasedIncludesCms = true,
            PurchasedIncludesLab = plan.IncludesLab,
            PurchasedIncludesPharmacy = plan.IncludesPharmacy,
            PurchasedMaxBranches = plan.MaxBranches,
            PurchasedDailyAppointmentLimit = plan.DailyAppointmentLimit,
            PaymentMethod = method,
            PaymentStatus = "Pending",
            AdminCreationStatus = "Created",
            AdminUserId = admin.Id,
            HospitalId = admin.HospitalId,
            CreatedAt = now
        };
        _context.SubscriptionPurchases.Add(purchase);
        await _context.SaveChangesAsync();
        QueueSuperAdminSubscriptionNotification("Subscription Upgrade Checkout Created",
            $"Upgrade checkout #{purchase.Id} for clinic #{purchase.HospitalId}; payable ₹{payable:F2}, credit ₹{credit:F2}. Payment pending.");
        await _context.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new
        {
            purchaseId = purchase.Id,
            originalSubscriptionId = current.Id,
            newPlanId = plan.Id,
            planType = plan.PlanType,
            durationMonths = plan.DurationMonths,
            grossAmount = plan.Price,
            unusedCredit = credit,
            amount = payable,
            maxBranches = purchase.PurchasedMaxBranches,
            dailyAppointmentLimit = purchase.PurchasedDailyAppointmentLimit,
            paymentStatus = "Pending",
            paymentGatewayReady = await GetReadyGatewayModeAsync() != null,
            message = payable == 0m
                ? "Zero-balance upgrade quote created. Requires trusted server-side authorization before activation."
                : "Upgrade checkout created. No payment collected."
        });
    }

    // PAYMENTS - Only independently verified Cashfree purchases can activate.
    // A simulated Paid flag cannot activate a real subscription.
    [Authorize(Roles = "Admin")]
    [HttpPost("upgrades/{purchaseId:int}/activate")]
    public async Task<IActionResult> ActivatePaidUpgrade(int purchaseId)
    {
        var admin = await _context.Users.AsNoTracking().FirstOrDefaultAsync(x =>
            x.Id == GetCurrentUserId() && x.Role == "Admin" && x.IsActive);
        if (admin == null) return Unauthorized();
        if (!admin.HospitalId.HasValue) return Conflict(new { message = "Clinic onboarding required." });
        await using var tx = await _context.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var purchase = (await _context.SubscriptionPurchases
            .FromSqlInterpolated($"SELECT * FROM SubscriptionPurchases WHERE Id = {purchaseId} FOR UPDATE")
            .ToListAsync())
            .FirstOrDefault(x => x.PurchaseType == "Upgrade" && x.AdminUserId == admin.Id && x.HospitalId == admin.HospitalId);
        if (purchase == null) return NotFound(new { message = "Upgrade purchase not found." });
        if (purchase.ActivatedAt.HasValue)
            return Ok(new { message = "Upgrade already activated.", purchaseId, subscriptionActivated = true, alreadyProcessed = true });
        // PAYMENTS - UPGRADE ACTIVATION SECURITY
        if (!await HasVerifiedCmsGatewayPaymentAsync(purchase))
            return Conflict(new
            {
                message = "Upgrade requires a verified Cashfree payment.",
                purchaseId = purchase.Id,
                paymentStatus = purchase.PaymentStatus,
                isGatewayPaymentVerified = purchase.IsGatewayPaymentVerified
            });
        if (!purchase.OriginalSubscriptionId.HasValue)
            return Conflict(new { message = "Original subscription missing." });
        var current = (await _context.ClinicSubscriptions
            .FromSqlInterpolated($"SELECT * FROM ClinicSubscriptions WHERE Id = {purchase.OriginalSubscriptionId.Value} FOR UPDATE")
            .ToListAsync())
            .FirstOrDefault();
        var now = DateTime.UtcNow;
        if (current == null || current.HospitalId != admin.HospitalId || current.Status != "Active" ||
            current.StartDate > now || current.EndDate <= now || current.SupersededAt.HasValue)
            return Conflict(new { message = "Original subscription is no longer current. Requote the upgrade." });
        // Requote when the original term has changed or a concurrent renewal exists.
        if (await _context.ClinicSubscriptions.AnyAsync(x =>
            x.HospitalId == admin.HospitalId && x.Id != current.Id && x.Status == "Active" &&
            x.StartDate <= now && x.EndDate > now && x.SupersededAt == null))
            return Conflict(new { message = "Another active subscription exists. Review subscription history." });
        var replacement = new ClinicSubscription
        {
            HospitalId = current.HospitalId,
            SubscriptionPlanId = purchase.SubscriptionPlanId,
            PurchasedPlanName = purchase.PurchasedPlanName ?? purchase.SubscriptionPlan?.Name,
            PurchasedPlanType = purchase.PurchasedPlanType ?? purchase.SubscriptionPlan?.PlanType,
            PurchasedDurationMonths = purchase.PurchasedDurationMonths,
            StartDate = now,
            EndDate = now.AddMonths(purchase.PurchasedDurationMonths),
            Amount = purchase.Amount,
            Status = "Active",
            IncludesCms = purchase.PurchasedIncludesCms,
            IncludesLab = purchase.PurchasedIncludesLab,
            IncludesPharmacy = purchase.PurchasedIncludesPharmacy,
            PurchasedMaxBranches = purchase.PurchasedMaxBranches,
            PurchasedDailyAppointmentLimit = purchase.PurchasedDailyAppointmentLimit,
            CreatedByUserId = admin.Id,
            CreatedAt = now
        };
        _context.ClinicSubscriptions.Add(replacement);
        await _context.SaveChangesAsync();
        current.Status = "Superseded";
        current.SupersededAt = now;
        current.SupersededBySubscriptionId = replacement.Id;
        purchase.ActivatedAt = now;
        QueueSuperAdminSubscriptionNotification(
            PaymentModePolicy.GetNotificationTitle("Subscription Upgrade Activated", purchase.GatewayMode),
            PaymentModePolicy.GetNotificationMessage($"Upgrade #{purchase.Id} activated for clinic #{current.HospitalId} after verified Cashfree payment.", purchase.GatewayMode));
        await _context.SaveChangesAsync();
        await tx.CommitAsync();
        return Ok(new
        {
            message = "Verified paid upgrade activated successfully.",
            gatewayMode = purchase.GatewayMode,
            isSandbox = purchase.GatewayMode == "Test",
            realPaymentConfirmed = purchase.GatewayMode == "Live",
            purchaseId = purchase.Id,
            subscriptionId = replacement.Id,
            startDate = replacement.StartDate,
            endDate = replacement.EndDate,
            maxBranches = replacement.PurchasedMaxBranches,
            dailyAppointmentLimit = replacement.PurchasedDailyAppointmentLimit
        });
    }

    // ============================================================
    // ADMIN - RENEWAL PURCHASE HISTORY
    // GET /api/subscriptions/renewals/history
    // ============================================================
    [Authorize(Roles = "Admin")]
    [HttpGet("renewals/history")]
    public async Task<IActionResult> RenewalHistory()
    {
        var admin = await _context.Users.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == GetCurrentUserId() && x.Role == "Admin" && x.IsActive);
        if (admin == null) return Unauthorized();
        if (!admin.HospitalId.HasValue)
            return Ok(Array.Empty<object>());

        var history = await _context.SubscriptionPurchases.AsNoTracking()
            .Where(x => x.AdminUserId == admin.Id && x.HospitalId == admin.HospitalId &&
                        x.AdminCreationStatus == "Created" && x.PurchaseType == "Renewal")
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new
            {
                purchaseId = x.Id,
                x.PurchaseType,
                x.SubscriptionPlanId,
                planName = x.PurchasedPlanName ?? (x.SubscriptionPlan != null ? x.SubscriptionPlan.Name : null),
                planType = x.PurchasedPlanType ?? (x.SubscriptionPlan != null ? x.SubscriptionPlan.PlanType : null),
                durationMonths = x.PurchasedDurationMonths,
                x.Amount,
                x.PurchasedMaxBranches,
                x.PurchasedDailyAppointmentLimit,
                x.PaymentMethod,
                x.PaymentStatus,
                status = x.ActivatedAt.HasValue ? "Activated" : x.PaymentStatus,
                x.GatewayPaymentId,
                x.TransactionReference,
                x.IsGatewayPaymentVerified,
                x.GatewayMode,
                x.PaymentFailureReason,
                x.PaymentAttemptCount,
                x.LastPaymentAttemptAt,
                x.CreatedAt,
                x.PaidAt,
                x.ActivatedAt
            })
            .ToListAsync();
        return Ok(history);
    }

    // ============================================================
    // ADMIN - APPLY VERIFIED PAID RENEWAL
    // POST /api/subscriptions/renewals/{purchaseId}/activate
    // The payment must ALREADY be independently verified by the backend.
    // ============================================================
    [Authorize(Roles = "Admin")]
    [HttpPost("renewals/{purchaseId:int}/activate")]
    public async Task<IActionResult> ActivatePaidRenewal(int purchaseId)
    {
        if (purchaseId <= 0) return BadRequest(new { message = "Invalid purchase ID." });
        var userId = GetCurrentUserId();

        // Serializable transaction prevents concurrent activation of the same purchase.
        await using var tx = await _context.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable);

        var admin = await _context.Users.FirstOrDefaultAsync(x =>
            x.Id == userId && x.Role == "Admin" && x.IsActive);
        if (admin == null) return Unauthorized();
        if (!admin.HospitalId.HasValue)
            return Conflict(new { message = "Clinic onboarding is required." });

        // Lock this renewal purchase for the duration of the transaction.
        // Without a row lock, simultaneous activation requests can both read
        // ActivatedAt == null before either one commits.
        var purchase = (await _context.SubscriptionPurchases
            .FromSqlInterpolated($"SELECT * FROM SubscriptionPurchases WHERE Id = {purchaseId} FOR UPDATE")
            .ToListAsync())
            .FirstOrDefault(x => x.AdminUserId == admin.Id &&
                x.HospitalId == admin.HospitalId && x.AdminCreationStatus == "Created" && x.PurchaseType == "Renewal");
        if (purchase == null) return NotFound(new { message = "Renewal purchase not found." });
        await _context.Entry(purchase).Reference(x => x.SubscriptionPlan).LoadAsync();
        if (purchase.PurchaseType != "Renewal")
            return Conflict(new { message = "Initial subscription purchases cannot be activated as renewals." });
        if (purchase.ActivatedAt.HasValue)
            return Ok(new { message = "Renewal already activated.", purchaseId, subscriptionActivated = true, alreadyProcessed = true });
        // PAYMENTS - RENEWAL ACTIVATION SECURITY
        if (!await HasVerifiedCmsGatewayPaymentAsync(purchase))
            return Conflict(new
            {
                message = "Renewal requires a verified Cashfree payment.",
                purchaseId = purchase.Id,
                paymentStatus = purchase.PaymentStatus,
                isGatewayPaymentVerified = purchase.IsGatewayPaymentVerified
            });
        // A purchase used for initial clinic onboarding must never be reactivated as a renewal.
        // Initial purchases are created before the Admin/clinic exists; renewals
        // are created after clinic assignment. ActivatedAt also guards replay.
        var hasOriginalClinicSubscription = await _context.ClinicSubscriptions
            .AnyAsync(x => x.HospitalId == admin.HospitalId);
        if (!hasOriginalClinicSubscription)
            return Conflict(new { message = "Initial clinic subscription must be activated through clinic onboarding." });
        if (purchase.SubscriptionPlan == null ||
            !IsValidDuration(purchase.PurchasedDurationMonths) ||
            !purchase.PurchasedIncludesCms)
            return Conflict(new { message = "Invalid purchased plan or CMS entitlement." });

        if (await _context.Branches.CountAsync(x => x.HospitalId == admin.HospitalId && x.IsActive) > purchase.PurchasedMaxBranches)
            return Conflict(new { message = "Purchased plan cannot accommodate current active branches. Payment retained for review." });
        var now = DateTime.UtcNow;
        var activeSubscriptions = await _context.ClinicSubscriptions
            .Where(x => x.HospitalId == admin.HospitalId && x.Status == "Active" && x.SupersededAt == null)
            .ToListAsync();
        var lastEnd = activeSubscriptions
            .Where(x => x.EndDate > now && x.SupersededAt == null)
            .Select(x => x.EndDate)
            .DefaultIfEmpty(now)
            .Max();

        // Future renewal starts when current paid time ends; otherwise starts now.
        var start = lastEnd > now ? lastEnd : now;
        var end = start.AddMonths(purchase.PurchasedDurationMonths);

        // Keep existing future subscriptions as historical records; they will
        // become effective when their StartDate arrives.
        var renewal = new ClinicSubscription
        {
            HospitalId = admin.HospitalId.Value,
            SubscriptionPlanId = purchase.SubscriptionPlanId,
            PurchasedPlanName = purchase.PurchasedPlanName ?? purchase.SubscriptionPlan?.Name,
            PurchasedPlanType = purchase.PurchasedPlanType ?? purchase.SubscriptionPlan?.PlanType,
            PurchasedDurationMonths = purchase.PurchasedDurationMonths,
            StartDate = start,
            EndDate = end,
            Amount = purchase.Amount,
            IncludesCms = purchase.PurchasedIncludesCms,
            IncludesLab = purchase.PurchasedIncludesLab,
            IncludesPharmacy = purchase.PurchasedIncludesPharmacy,
            PurchasedMaxBranches = purchase.PurchasedMaxBranches,
            PurchasedDailyAppointmentLimit = purchase.PurchasedDailyAppointmentLimit,
            Status = "Active",
            CreatedByUserId = admin.Id,
            CreatedAt = now
        };
        _context.ClinicSubscriptions.Add(renewal);
        purchase.ActivatedAt = now;
        QueueSuperAdminSubscriptionNotification(
            PaymentModePolicy.GetNotificationTitle("Subscription Renewal Activated", purchase.GatewayMode),
            PaymentModePolicy.GetNotificationMessage($"Subscription renewal purchase #{purchase.Id} activated for clinic #{renewal.HospitalId}. " +
            $"Amount: ₹{renewal.Amount:F2}; coverage: {renewal.StartDate:yyyy-MM-dd} " +
            $"through {renewal.EndDate:yyyy-MM-dd} UTC.", purchase.GatewayMode));
        await _context.SaveChangesAsync();
        await tx.CommitAsync();

        return Ok(new
        {
            message = "Paid renewal activated successfully.",
            gatewayMode = purchase.GatewayMode,
            isSandbox = purchase.GatewayMode == "Test",
            realPaymentConfirmed = purchase.GatewayMode == "Live",
            purchaseId = purchase.Id,
            subscriptionId = renewal.Id,
            hospitalId = renewal.HospitalId,
            startDate = renewal.StartDate,
            endDate = renewal.EndDate,
            includesCms = renewal.IncludesCms,
            includesLab = renewal.IncludesLab,
            includesPharmacy = renewal.IncludesPharmacy,
            maxBranches = renewal.PurchasedMaxBranches,
            dailyAppointmentLimit = renewal.PurchasedDailyAppointmentLimit,
            status = renewal.StartDate > now ? "Scheduled" : "Active"
        });
    }

    public sealed class RenewalCheckoutDto
    {
        public int SubscriptionPlanId { get; set; }
        public string? PaymentMethod { get; set; }
    }

    private static bool IsValidDuration(int months) =>
        months == 1 || months == 3 || months == 6 || months == 12;

    private int GetCurrentUserId() =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    private static string? NormalizePaymentMethod(string? value) =>
        new[] { "UPI", "Card", "NetBanking" }.FirstOrDefault(x =>
            string.Equals(x, value?.Trim(), StringComparison.OrdinalIgnoreCase));

    public sealed class InitiateSubscriptionPaymentDto
    {
        public int PurchaseId { get; set; }
        public string? PaymentMethod { get; set; }
        public string? SimulateResult { get; set; }
    }
}
