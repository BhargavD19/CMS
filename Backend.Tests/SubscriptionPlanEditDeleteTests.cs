using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using AuthDemo.Controllers;
using AuthDemo.Data;
using AuthDemo.Models;
using AuthDemo.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AuthDemo.Tests;

public sealed class SubscriptionPlanEditDeleteTests
{
    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Adminclinic";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static ClaimsPrincipal MakeSuperAdmin(int userId = 1, string email = "superadmin@pulseleef.com")
    {
        return new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Name, "Platform Super Admin"),
            new Claim(ClaimTypes.Email, email),
            new Claim(ClaimTypes.Role, "SuperAdmin"),
        }, "TestAuth"));
    }

    private static SubscriptionController CreateController(
        IServiceProvider sp,
        ClaimsPrincipal? user = null,
        Dictionary<string, string>? headers = null)
    {
        var httpContext = new DefaultHttpContext
        {
            User = user ?? new ClaimsPrincipal(new ClaimsIdentity())
        };

        if (headers != null)
        {
            foreach (var kv in headers)
            {
                httpContext.Request.Headers[kv.Key] = kv.Value;
            }
        }

        return new SubscriptionController(
            sp.GetRequiredService<AppDbContext>(),
            new StubWebHostEnvironment(),
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<PaymentMerchantRouter>(),
            NullLogger<SubscriptionController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            }
        };
    }

    private static SuperAdminReportsController CreateReportsController(IServiceProvider sp)
        => new(sp.GetRequiredService<AppDbContext>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = MakeSuperAdmin() }
            }
        };

    private static int StatusCodeOf(IActionResult result) => result switch
    {
        ObjectResult obj => obj.StatusCode ?? StatusCodes.Status200OK,
        StatusCodeResult sc => sc.StatusCode,
        _ => throw new InvalidOperationException($"Unexpected action result type: {result.GetType().Name}")
    };

    private static string JsonString(object value) => JsonSerializer.Serialize(value);

    private static async Task<(Hospital Hospital, User Admin, SubscriptionPlan Plan, ClinicSubscription Subscription)>
        SeedClinicWithActiveSubscriptionAsync(TestCmsFixture fixture, decimal price = 1499m, int durationMonths = 1)
    {
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var plan = new SubscriptionPlan
        {
            Name = "Basic - With Lab - Without Pharmacy - Monthly",
            PlanType = "Basic",
            DurationMonths = durationMonths,
            IncludesCms = true,
            IncludesLab = true,
            IncludesPharmacy = false,
            Price = price,
            MaxBranches = 3,
            DailyAppointmentLimit = 40,
            Benefits = new List<string> { "Lab Module", "Up to 3 Branches" },
            IsActive = true,
            CreatedAt = DateTime.UtcNow.AddDays(-10)
        };
        db.SubscriptionPlans.Add(plan);

        var hospital = new Hospital
        {
            Name = "CareWell Multispeciality",
            IsActive = true,
            CreatedAt = DateTime.UtcNow.AddDays(-10)
        };
        db.Hospitals.Add(hospital);
        await db.SaveChangesAsync();

        var admin = new User
        {
            Name = "Dr. Meera Iyer",
            Email = "meera.admin@pulseleef.com",
            MobileNumber = "9876543210",
            Role = "Admin",
            IsActive = true,
            EmailVerified = true,
            MustChangePassword = false,
            HospitalId = hospital.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-10)
        };
        db.Users.Add(admin);
        await db.SaveChangesAsync();

        db.Branches.AddRange(
            new Branch { HospitalId = hospital.Id, Name = "Main Branch", Phone = "9876543210", IsActive = true },
            new Branch { HospitalId = hospital.Id, Name = "East Wing", Phone = "9876543211", IsActive = true },
            new Branch { HospitalId = hospital.Id, Name = "West Wing", Phone = "9876543212", IsActive = true });

        var now = DateTime.UtcNow;
        var sub = new ClinicSubscription
        {
            HospitalId = hospital.Id,
            SubscriptionPlanId = plan.Id,
            PurchasedPlanName = plan.Name,
            PurchasedPlanType = plan.PlanType,
            PurchasedDurationMonths = plan.DurationMonths,
            StartDate = now.AddDays(-5),
            EndDate = now.AddMonths(durationMonths).AddDays(-5),
            Amount = price,
            Status = "Active",
            IncludesCms = true,
            IncludesLab = true,
            IncludesPharmacy = false,
            PurchasedMaxBranches = 3,
            PurchasedDailyAppointmentLimit = 40,
            CreatedByUserId = admin.Id,
            CreatedAt = now.AddDays(-5)
        };
        db.ClinicSubscriptions.Add(sub);
        await db.SaveChangesAsync();

        return (hospital, admin, plan, sub);
    }

    [Fact]
    public void EditAndDeleteEndpoints_HaveSuperAdminAuthorizationAndConsistentRoutes()
    {
        var updateMethod = typeof(SubscriptionController).GetMethod(nameof(SubscriptionController.UpdatePlan))!;
        var deleteMethod = typeof(SubscriptionController).GetMethod(nameof(SubscriptionController.DeletePlan))!;

        foreach (var method in new[] { updateMethod, deleteMethod })
        {
            var authorize = method.GetCustomAttribute<AuthorizeAttribute>();
            Assert.NotNull(authorize);
            Assert.Equal("SuperAdmin", authorize!.Roles);
            Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
        }

        var putRoutes = updateMethod.GetCustomAttributes<HttpPutAttribute>().Select(a => a.Template).ToList();
        Assert.Contains("plans/{id:int}", putRoutes);
        Assert.Contains("admin/plans/{id:int}", putRoutes);
        Assert.Contains("~/api/subscription-plans/{id:int}", putRoutes);

        var deleteRoutes = deleteMethod.GetCustomAttributes<HttpDeleteAttribute>().Select(a => a.Template).ToList();
        Assert.Contains("plans/{id:int}", deleteRoutes);
        Assert.Contains("admin/plans/{id:int}", deleteRoutes);
        Assert.Contains("~/api/subscription-plans/{id:int}", deleteRoutes);
    }

    [Fact]
    public async Task AuthorizationPolicy_AllowsSuperAdminAndRejectsNonSuperAdminRoles()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization();
        using var sp = services.BuildServiceProvider();
        var auth = sp.GetRequiredService<IAuthorizationService>();
        var policy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .RequireRole("SuperAdmin")
            .Build();

        Assert.True((await auth.AuthorizeAsync(MakeSuperAdmin(), null, policy)).Succeeded);
        Assert.False((await auth.AuthorizeAsync(TestCmsFixture.MakeUser(2, "Admin", 1), null, policy)).Succeeded);
        Assert.False((await auth.AuthorizeAsync(TestCmsFixture.MakeUser(3, "Doctor", 1), null, policy)).Succeeded);
        Assert.False((await auth.AuthorizeAsync(new ClaimsPrincipal(new ClaimsIdentity()), null, policy)).Succeeded);
    }

    [Fact]
    public async Task UpdatePlan_UpdatesAllFieldsAndWritesAuditLogForUnusedPlan()
    {
        using var fixture = new TestCmsFixture();
        int planId;
        using (var seedScope = fixture.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var plan = new SubscriptionPlan
            {
                Name = "Basic Starter",
                PlanType = "Basic",
                DurationMonths = 1,
                IncludesCms = true,
                IncludesLab = false,
                IncludesPharmacy = false,
                Price = 499m,
                MaxBranches = 1,
                DailyAppointmentLimit = 20,
                Benefits = new List<string> { "Core CMS" },
                IsActive = true
            };
            db.SubscriptionPlans.Add(plan);
            await db.SaveChangesAsync();
            planId = plan.Id;
        }

        using (var editScope = fixture.CreateScope())
        {
            var ctrl = CreateController(editScope.ServiceProvider, MakeSuperAdmin(77));
            var result = await ctrl.UpdatePlan(planId, new SubscriptionController.PlanUpsertDto
            {
                Name = "Super Growth Plan",
                PlanType = "Super",
                IncludesCms = true,
                IncludesLab = true,
                IncludesPharmacy = true,
                DurationMonths = 6,
                Price = 4999.50m,
                MaxBranches = 8,
                DailyAppointmentLimit = 150,
                Benefits = new List<string> { "OPD + Lab + Pharmacy", "Priority Onboarding" },
                IsActive = false,
                Version = 1
            });

            var ok = Assert.IsType<OkObjectResult>(result);
            var updated = Assert.IsType<SubscriptionPlan>(ok.Value);
            Assert.Equal("Super Growth Plan", updated.Name);
            Assert.Equal("Super", updated.PlanType);
            Assert.True(updated.IncludesLab);
            Assert.True(updated.IncludesPharmacy);
            Assert.Equal(6, updated.DurationMonths);
            Assert.Equal(4999.50m, updated.Price);
            Assert.Equal(8, updated.MaxBranches);
            Assert.Equal(150, updated.DailyAppointmentLimit);
            Assert.Equal(new[] { "OPD + Lab + Pharmacy", "Priority Onboarding" }, updated.Benefits);
            Assert.False(updated.IsActive);
            Assert.Equal(2, updated.Version);
            Assert.NotNull(updated.UpdatedAt);
            Assert.Equal(77, updated.UpdatedByUserId);
            Assert.Equal("\"v2\"", ctrl.Response.Headers.ETag.ToString());
        }

        using (var verifyScope = fixture.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await db.SubscriptionPlans.AsNoTracking().SingleAsync(x => x.Id == planId);
            Assert.Equal("Super Growth Plan", persisted.Name);
            Assert.Equal("Super", persisted.PlanType);
            Assert.Equal(6, persisted.DurationMonths);
            Assert.Equal(2, persisted.Version);
            Assert.Equal(new[] { "OPD + Lab + Pharmacy", "Priority Onboarding" }, persisted.Benefits);
            Assert.Single(await db.AuditLogs.Where(x => x.Action == "Subscription Plan Updated" && x.Role == "SuperAdmin" && !x.IsLoginActivity).ToListAsync());
        }
    }

    [Fact]
    public async Task UpdatePlan_Returns404ForNonexistentPlanAnd400ForInvalidInputs()
    {
        using var fixture = new TestCmsFixture();
        int planId;
        using (var seedScope = fixture.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var plan = new SubscriptionPlan
            {
                Name = "Basic Plan",
                PlanType = "Basic",
                DurationMonths = 1,
                IncludesCms = true,
                Price = 200m,
                MaxBranches = 2,
                DailyAppointmentLimit = 25,
                IsActive = true
            };
            db.SubscriptionPlans.Add(plan);
            await db.SaveChangesAsync();
            planId = plan.Id;
        }

        using var scope = fixture.CreateScope();
        var ctrl = CreateController(scope.ServiceProvider, MakeSuperAdmin());

        var notFound = await ctrl.UpdatePlan(999999, new SubscriptionController.PlanUpsertDto
        {
            Name = "Ghost Plan",
            PlanType = "Basic",
            DurationMonths = 1,
            IncludesCms = true,
            Price = 100m,
            MaxBranches = 1,
            DailyAppointmentLimit = 20,
            IsActive = true
        });
        Assert.Equal(404, StatusCodeOf(notFound));

        // Invalid price (<= 0 and > 2 decimal places)
        Assert.Equal(400, StatusCodeOf(await ctrl.UpdatePlan(planId, new SubscriptionController.PlanUpsertDto
        {
            Name = "Basic Plan",
            PlanType = "Basic",
            DurationMonths = 1,
            IncludesCms = true,
            Price = 0m,
            MaxBranches = 2,
            DailyAppointmentLimit = 25
        })));
        Assert.Equal(400, StatusCodeOf(await ctrl.UpdatePlan(planId, new SubscriptionController.PlanUpsertDto
        {
            Name = "Basic Plan",
            PlanType = "Basic",
            DurationMonths = 1,
            IncludesCms = true,
            Price = 99.999m,
            MaxBranches = 2,
            DailyAppointmentLimit = 25
        })));

        // Invalid branch limit
        Assert.Equal(400, StatusCodeOf(await ctrl.UpdatePlan(planId, new SubscriptionController.PlanUpsertDto
        {
            Name = "Basic Plan",
            PlanType = "Basic",
            DurationMonths = 1,
            IncludesCms = true,
            Price = 200m,
            MaxBranches = 0,
            DailyAppointmentLimit = 25
        })));

        // Invalid billing cycle (integer & BillingCycle string)
        Assert.Equal(400, StatusCodeOf(await ctrl.UpdatePlan(planId, new SubscriptionController.PlanUpsertDto
        {
            Name = "Basic Plan",
            PlanType = "Basic",
            DurationMonths = 2,
            IncludesCms = true,
            Price = 200m,
            MaxBranches = 2,
            DailyAppointmentLimit = 25
        })));
        Assert.Equal(400, StatusCodeOf(await ctrl.UpdatePlan(planId, new SubscriptionController.PlanUpsertDto
        {
            Name = "Basic Plan",
            PlanType = "Basic",
            DurationMonths = 0,
            BillingCycle = "BiWeekly",
            IncludesCms = true,
            Price = 200m,
            MaxBranches = 2,
            DailyAppointmentLimit = 25
        })));
    }

    [Fact]
    public async Task UpdatePlan_PreventsDuplicatePlanConfigurationsWith409()
    {
        using var fixture = new TestCmsFixture();
        int planAId, planBId;
        using (var seedScope = fixture.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var planA = new SubscriptionPlan
            {
                Name = "Basic Monthly",
                PlanType = "Basic",
                DurationMonths = 1,
                IncludesCms = true,
                IncludesLab = false,
                IncludesPharmacy = false,
                Price = 300m,
                MaxBranches = 1,
                DailyAppointmentLimit = 20,
                IsActive = true
            };
            var planB = new SubscriptionPlan
            {
                Name = "Basic With Lab Monthly",
                PlanType = "Basic",
                DurationMonths = 1,
                IncludesCms = true,
                IncludesLab = true,
                IncludesPharmacy = false,
                Price = 500m,
                MaxBranches = 2,
                DailyAppointmentLimit = 30,
                IsActive = true
            };
            db.SubscriptionPlans.AddRange(planA, planB);
            await db.SaveChangesAsync();
            planAId = planA.Id;
            planBId = planB.Id;
        }

        using var scope = fixture.CreateScope();
        var ctrl = CreateController(scope.ServiceProvider, MakeSuperAdmin());

        var conflict = await ctrl.UpdatePlan(planBId, new SubscriptionController.PlanUpsertDto
        {
            Name = "Attempt Duplicate",
            PlanType = "Basic",
            DurationMonths = 1,
            IncludesCms = true,
            IncludesLab = false,
            IncludesPharmacy = false,
            Price = 350m,
            MaxBranches = 2,
            DailyAppointmentLimit = 30,
            IsActive = true
        });
        Assert.Equal(409, StatusCodeOf(conflict));

        // Plan A must remain intact.
        var dbVerify = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(300m, (await dbVerify.SubscriptionPlans.AsNoTracking().SingleAsync(x => x.Id == planAId)).Price);
    }

    [Fact]
    public async Task UpdatePlan_WithActiveSubscription_PreservesPaidAmountExpiryBranchesPermissionsAndReports()
    {
        using var fixture = new TestCmsFixture();
        var seeded = await SeedClinicWithActiveSubscriptionAsync(fixture, price: 1499m, durationMonths: 1);
        var originalEndDate = seeded.Subscription.EndDate;
        var originalStartDate = seeded.Subscription.StartDate;

        // Edit price, billing cycle, lab access, pharmacy access, branch limit, and tier on the referenced plan.
        using (var editScope = fixture.CreateScope())
        {
            var ctrl = CreateController(editScope.ServiceProvider, MakeSuperAdmin());
            var result = await ctrl.UpdatePlan(seeded.Plan.Id, new SubscriptionController.PlanUpsertDto
            {
                Name = "Repurposed Super Yearly",
                PlanType = "Super",
                DurationMonths = 12,
                IncludesCms = true,
                IncludesLab = false,
                IncludesPharmacy = true,
                Price = 9999m,
                MaxBranches = 1,
                DailyAppointmentLimit = 5,
                Benefits = new List<string> { "New Benefit" },
                IsActive = false
            });
            Assert.Equal(200, StatusCodeOf(result));
        }

        // Verify the existing active subscription & clinic allowances are completely untouched.
        using (var verifyScope = fixture.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sub = await db.ClinicSubscriptions.AsNoTracking().SingleAsync(x => x.Id == seeded.Subscription.Id);
            Assert.Equal(1499m, sub.Amount);
            Assert.Equal(originalStartDate, sub.StartDate);
            Assert.Equal(originalEndDate, sub.EndDate);
            Assert.True(sub.IncludesCms);
            Assert.True(sub.IncludesLab);
            Assert.False(sub.IncludesPharmacy);
            Assert.Equal(3, sub.PurchasedMaxBranches);
            Assert.Equal(40, sub.PurchasedDailyAppointmentLimit);
            Assert.Equal(seeded.Plan.Name, sub.PurchasedPlanName);
            Assert.Equal("Basic", sub.PurchasedPlanType);
            Assert.Equal(1, sub.PurchasedDurationMonths);
            Assert.Equal(3, await db.Branches.CountAsync(b => b.HospitalId == seeded.Hospital.Id && b.IsActive));

            // Verify /api/subscriptions/my reports snapshotted values, NOT edited plan values.
            var adminUser = TestCmsFixture.MakeUser(seeded.Admin.Id, "Admin", seeded.Hospital.Id, email: seeded.Admin.Email!);
            var subCtrl = CreateController(verifyScope.ServiceProvider, adminUser);
            var myRes = Assert.IsType<OkObjectResult>(await subCtrl.My());
            using var doc = JsonDocument.Parse(JsonString(myRes.Value!));
            var current = doc.RootElement.GetProperty("currentSubscription");
            Assert.Equal(seeded.Plan.Name, current.GetProperty("planName").GetString());
            Assert.Equal("Basic", current.GetProperty("planType").GetString());
            Assert.Equal(1, current.GetProperty("durationMonths").GetInt32());
            Assert.Equal(3, current.GetProperty("maxBranches").GetInt32());
            Assert.Equal(40, current.GetProperty("dailyAppointmentLimit").GetInt32());
            Assert.True(current.GetProperty("includesLab").GetBoolean());
            Assert.False(current.GetProperty("includesPharmacy").GetBoolean());
            Assert.Equal(1499m, current.GetProperty("Amount").GetDecimal());

            // Verify PlanDistribution still reports the clinic under "Basic" (its purchased tier), not "Super".
            var repCtrl = CreateReportsController(verifyScope.ServiceProvider);
            var distRes = Assert.IsType<OkObjectResult>(await repCtrl.PlanDistribution());
            using var distDoc = JsonDocument.Parse(JsonString(distRes.Value!));
            var basicCount = distDoc.RootElement.EnumerateArray()
                .Single(e => e.GetProperty("planType").GetString() == "Basic")
                .GetProperty("clinicCount").GetInt32();
            var superCount = distDoc.RootElement.EnumerateArray()
                .Single(e => e.GetProperty("planType").GetString() == "Super")
                .GetProperty("clinicCount").GetInt32();
            Assert.Equal(1, basicCount);
            Assert.Equal(0, superCount);
        }
    }

    [Fact]
    public async Task UpdatePlan_WithPendingCashfreeOrder_PreservesOrderAmountAndWebhookActivationTerms()
    {
        var gatewayOrderId = $"cms_sub_test_{Guid.NewGuid():N}"[..24];
        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (req.Method == HttpMethod.Get &&
                path.EndsWith($"/orders/{gatewayOrderId}/payments/cf_pay_after_edit_001", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.Json(new
                {
                    cf_payment_id = "cf_pay_after_edit_001",
                    order_id = gatewayOrderId,
                    payment_status = "SUCCESS",
                    payment_amount = 799.00m,
                    payment_currency = "INR"
                });
            }

            if (req.Method == HttpMethod.Get &&
                path.EndsWith($"/orders/{gatewayOrderId}/payments", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.Json(new[]
                {
                    new
                    {
                        cf_payment_id = "cf_pay_after_edit_001",
                        order_id = gatewayOrderId,
                        payment_status = "SUCCESS",
                        payment_amount = 799.00m,
                        payment_currency = "INR"
                    }
                });
            }

            if (req.Method == HttpMethod.Get &&
                path.EndsWith($"/orders/{gatewayOrderId}", StringComparison.OrdinalIgnoreCase))
            {
                return StubHttpMessageHandler.Json(new
                {
                    cf_order_id = "cf_ord_after_edit_001",
                    order_id = gatewayOrderId,
                    order_amount = 799.00m,
                    order_currency = "INR",
                    order_status = "PAID"
                });
            }

            return StubHttpMessageHandler.Json(new { message = "Unexpected request" }, HttpStatusCode.NotFound);
        });

        int planId, purchaseId, hospitalId;

        using (var seedScope = fixture.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var plan = new SubscriptionPlan
            {
                Name = "Basic - With Lab - Without Pharmacy - Monthly",
                PlanType = "Basic",
                DurationMonths = 1,
                IncludesCms = true,
                IncludesLab = true,
                IncludesPharmacy = false,
                Price = 799m,
                MaxBranches = 4,
                DailyAppointmentLimit = 60,
                IsActive = true
            };
            db.SubscriptionPlans.Add(plan);

            var hospital = new Hospital { Name = "Pending Order Hospital", IsActive = true };
            db.Hospitals.Add(hospital);
            await db.SaveChangesAsync();

            var (cmsCred, _) = fixture.SeedSharedCredentials(
                db,
                hospital.Id,
                secretKey: "cfsk_shared_test_secret_1234567890",
                modeOverride: fixture.Mode);

            var admin = new User
            {
                Name = "Pending Order Admin",
                Email = "pending.admin@pulseleef.com",
                MobileNumber = "9876543211",
                Role = "Admin",
                IsActive = true,
                EmailVerified = true,
                MustChangePassword = false,
                HospitalId = hospital.Id
            };
            db.Users.Add(admin);
            await db.SaveChangesAsync();

            var purchase = new SubscriptionPurchase
            {
                Name = admin.Name!,
                Email = admin.Email!,
                MobileNumber = admin.MobileNumber!,
                SubscriptionPlanId = plan.Id,
                PurchasedPlanName = plan.Name,
                PurchasedPlanType = plan.PlanType,
                PurchaseType = "Initial",
                PurchasedDurationMonths = 1,
                PurchasedIncludesCms = true,
                PurchasedIncludesLab = true,
                PurchasedIncludesPharmacy = false,
                PurchasedMaxBranches = 4,
                PurchasedDailyAppointmentLimit = 60,
                Amount = 799m,
                GrossNewPlanAmount = 799m,
                FinalPayableAmount = 799m,
                PaymentMethod = "UPI",
                PaymentStatus = "Pending",
                AdminCreationStatus = "Created",
                AdminUserId = admin.Id,
                HospitalId = hospital.Id,
                GatewayMode = fixture.Mode,
                CashfreeCredentialId = cmsCred.Id,
                GatewayOrderId = gatewayOrderId,
                CfOrderId = "cf_ord_after_edit_001",
                PaymentIdempotencyKey = Guid.NewGuid(),
                PaymentSessionId = "session_original_pending",
                CreatedAt = DateTime.UtcNow.AddMinutes(-5)
            };
            db.SubscriptionPurchases.Add(purchase);
            await db.SaveChangesAsync();

            planId = plan.Id;
            purchaseId = purchase.Id;
            hospitalId = hospital.Id;
        }

        // Now SuperAdmin dramatically changes plan price/duration/modules/limits and marks it inactive.
        using (var editScope = fixture.CreateScope())
        {
            var ctrl = CreateController(editScope.ServiceProvider, MakeSuperAdmin());
            var editRes = await ctrl.UpdatePlan(planId, new SubscriptionController.PlanUpsertDto
            {
                Name = "Renamed Deactivated Plan",
                PlanType = "Premium",
                DurationMonths = 12,
                IncludesCms = true,
                IncludesLab = false,
                IncludesPharmacy = true,
                Price = 24999m,
                MaxBranches = 1,
                DailyAppointmentLimit = 10,
                IsActive = false
            });
            Assert.Equal(200, StatusCodeOf(editRes));
        }

        // Deliver a genuine Cashfree PAYMENT_SUCCESS_WEBHOOK for the pending order (799 INR).
        using (var webhookScope = fixture.CreateScope())
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "PAYMENT_SUCCESS_WEBHOOK",
                event_id = "evt_sub_after_edit_001",
                data = new
                {
                    order = new
                    {
                        order_id = gatewayOrderId,
                        order_amount = 799.00m,
                        order_currency = "INR",
                        order_status = "PAID"
                    },
                    payment = new
                    {
                        cf_payment_id = "cf_pay_after_edit_001",
                        payment_status = "SUCCESS",
                        payment_amount = 799.00m,
                        payment_currency = "INR"
                    }
                }
            });

            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var sig = TestCmsFixture.SignWebhook("cfsk_shared_test_secret_1234567890", payload, long.Parse(ts));
            var webhookCtrl = TestCmsFixture.CreateCmsWebhookController(webhookScope.ServiceProvider);
            webhookCtrl.ControllerContext = new ControllerContext
            {
                HttpContext = TestCmsFixture.BuildWebhookHttpContext(payload, sig, ts)
            };

            var webhookRes = await webhookCtrl.Receive(fixture.Mode);
            var webhookBody = webhookRes is ObjectResult objRes ? JsonString(objRes.Value!) : string.Empty;
            Assert.True(StatusCodeOf(webhookRes) == 200, $"Unexpected status {StatusCodeOf(webhookRes)}: {webhookBody}");
        }

        // Verify pending purchase kept original order amount AND webhook activated ClinicSubscription with original terms.
        using (var verifyScope = fixture.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var purchase = await db.SubscriptionPurchases.AsNoTracking().SingleAsync(x => x.Id == purchaseId);
            Assert.Equal(799m, purchase.Amount);
            Assert.Equal(1, purchase.PurchasedDurationMonths);
            Assert.Equal(4, purchase.PurchasedMaxBranches);
            Assert.True(purchase.PurchasedIncludesLab);
            Assert.False(purchase.PurchasedIncludesPharmacy);
            Assert.Equal("Paid", purchase.PaymentStatus);
            Assert.True(purchase.IsGatewayPaymentVerified);
            Assert.NotNull(purchase.ActivatedAt);

            var sub = await db.ClinicSubscriptions.AsNoTracking().SingleAsync(x => x.HospitalId == hospitalId);
            Assert.Equal(799m, sub.Amount);
            Assert.Equal(4, sub.PurchasedMaxBranches);
            Assert.Equal(60, sub.PurchasedDailyAppointmentLimit);
            Assert.True(sub.IncludesLab);
            Assert.False(sub.IncludesPharmacy);
            Assert.Equal("Basic - With Lab - Without Pharmacy - Monthly", sub.PurchasedPlanName);
            Assert.Equal("Basic", sub.PurchasedPlanType);
            Assert.Equal(1, sub.PurchasedDurationMonths);
        }
    }

    [Fact]
    public async Task DeletePlan_UnusedPlan_SoftDeletesAndAllowsRecreatingConfigAndBlocksRepeatedDelete()
    {
        using var fixture = new TestCmsFixture();
        int planId;

        using (var createScope = fixture.CreateScope())
        {
            var ctrl = CreateController(createScope.ServiceProvider, MakeSuperAdmin(12));
            var createRes = Assert.IsType<OkObjectResult>(await ctrl.CreatePlan(new SubscriptionController.PlanUpsertDto
            {
                Name = "Basic Temporary Plan",
                PlanType = "Basic",
                DurationMonths = 3,
                IncludesCms = true,
                IncludesLab = true,
                IncludesPharmacy = false,
                Price = 899m,
                MaxBranches = 2,
                DailyAppointmentLimit = 30,
                Benefits = new List<string> { "Benefit A" },
                IsActive = true
            }));
            planId = Assert.IsType<SubscriptionPlan>(createRes.Value).Id;
        }

        // First delete succeeds (soft delete).
        using (var deleteScope = fixture.CreateScope())
        {
            var ctrl = CreateController(deleteScope.ServiceProvider, MakeSuperAdmin(12));
            var delRes = await ctrl.DeletePlan(planId);
            Assert.Equal(200, StatusCodeOf(delRes));
        }

        // Repeated delete returns 404 safely (or 409 if stale concurrency version specified).
        using (var repeatScope = fixture.CreateScope())
        {
            var ctrl = CreateController(repeatScope.ServiceProvider, MakeSuperAdmin(12));
            Assert.Equal(404, StatusCodeOf(await ctrl.DeletePlan(planId)));
            Assert.Equal(409, StatusCodeOf(await ctrl.DeletePlan(planId, version: 1)));

            // Verify soft-deleted flags, hidden from Plans and PublicPlans, and AuditLog entry recorded.
            var db = repeatScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var raw = await db.SubscriptionPlans.AsNoTracking().SingleAsync(x => x.Id == planId);
            Assert.True(raw.IsDeleted);
            Assert.False(raw.IsActive);
            Assert.NotNull(raw.DeletedAt);
            Assert.Equal(planId, raw.DeletedToken);
            Assert.Equal(12, raw.DeletedByUserId);

            var listOk = Assert.IsType<OkObjectResult>(await ctrl.Plans());
            Assert.Empty((IEnumerable<SubscriptionPlan>)listOk.Value!);

            var pubOk = Assert.IsType<OkObjectResult>(await ctrl.GetPublicPlans());
            Assert.DoesNotContain(planId.ToString(), JsonString(pubOk.Value!));

            Assert.Single(await db.AuditLogs.Where(x => x.Action == "Subscription Plan Deleted" && x.Role == "SuperAdmin").ToListAsync());
        }

        // Re-creating the exact same configuration succeeds because DeletedToken released the unique constraint slot.
        using (var recreateScope = fixture.CreateScope())
        {
            var ctrl = CreateController(recreateScope.ServiceProvider, MakeSuperAdmin(12));
            var recreateRes = await ctrl.CreatePlan(new SubscriptionController.PlanUpsertDto
            {
                Name = "Basic Fresh Replacement",
                PlanType = "Basic",
                DurationMonths = 3,
                IncludesCms = true,
                IncludesLab = true,
                IncludesPharmacy = false,
                Price = 949m,
                MaxBranches = 2,
                DailyAppointmentLimit = 30,
                IsActive = true
            });
            Assert.Equal(200, StatusCodeOf(recreateRes));
        }
    }

    [Fact]
    public async Task DeletePlan_BlocksDeletionWith409ForActiveHistoricalPaymentsAndRequests()
    {
        using var fixture = new TestCmsFixture();

        // 1. Plan with active subscription
        var activeSeed = await SeedClinicWithActiveSubscriptionAsync(fixture, price: 1100m, durationMonths: 1);

        int histPlanId, paidPurchasePlanId, requestPlanId;
        using (var seedScope = fixture.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

            var histPlan = new SubscriptionPlan
            {
                Name = "Historical Expired Plan",
                PlanType = "Basic",
                DurationMonths = 3,
                IncludesCms = true,
                Price = 900m,
                MaxBranches = 1,
                DailyAppointmentLimit = 20,
                IsActive = true
            };
            var paidPurchasePlan = new SubscriptionPlan
            {
                Name = "Invoice / Payment Plan",
                PlanType = "Super",
                DurationMonths = 6,
                IncludesCms = true,
                Price = 2400m,
                MaxBranches = 3,
                DailyAppointmentLimit = 50,
                IsActive = true
            };
            var requestPlan = new SubscriptionPlan
            {
                Name = "Legacy Request Plan",
                PlanType = "Premium",
                DurationMonths = 12,
                IncludesCms = true,
                Price = 5000m,
                MaxBranches = 10,
                DailyAppointmentLimit = 200,
                IsActive = true
            };
            db.SubscriptionPlans.AddRange(histPlan, paidPurchasePlan, requestPlan);
            await db.SaveChangesAsync();

            db.ClinicSubscriptions.Add(new ClinicSubscription
            {
                HospitalId = activeSeed.Hospital.Id,
                SubscriptionPlanId = histPlan.Id,
                StartDate = DateTime.UtcNow.AddMonths(-6),
                EndDate = DateTime.UtcNow.AddMonths(-3),
                Amount = 900m,
                Status = "Expired",
                IncludesCms = true,
                PurchasedMaxBranches = 1,
                PurchasedDailyAppointmentLimit = 20
            });

            db.SubscriptionPurchases.Add(new SubscriptionPurchase
            {
                Name = "Paid User",
                Email = "paid@pulseleef.com",
                MobileNumber = "9000000001",
                SubscriptionPlanId = paidPurchasePlan.Id,
                PurchaseType = "Initial",
                PurchasedDurationMonths = 6,
                PurchasedIncludesCms = true,
                PurchasedMaxBranches = 3,
                PurchasedDailyAppointmentLimit = 50,
                Amount = 2400m,
                PaymentStatus = "Paid",
                TransactionReference = "TXN_HIST_001",
                IsGatewayPaymentVerified = true,
                GatewayOrderId = "order_hist_001",
                GatewayPaymentId = "pay_hist_001"
            });

            db.SubscriptionRequests.Add(new SubscriptionRequest
            {
                Name = "Req User",
                Email = "req@pulseleef.com",
                MobileNumber = "9876543219",
                SubscriptionPlanId = requestPlan.Id,
                PlanName = requestPlan.Name,
                Amount = 5000m,
                DurationMonths = 12,
                IncludesCms = true,
                Status = "Approved"
            });

            await db.SaveChangesAsync();
            histPlanId = histPlan.Id;
            paidPurchasePlanId = paidPurchasePlan.Id;
            requestPlanId = requestPlan.Id;
        }

        using var checkScope = fixture.CreateScope();
        var ctrl = CreateController(checkScope.ServiceProvider, MakeSuperAdmin());

        foreach (var protectedId in new[] { activeSeed.Plan.Id, histPlanId, paidPurchasePlanId, requestPlanId })
        {
            var res = await ctrl.DeletePlan(protectedId);
            var conflict = Assert.IsType<ConflictObjectResult>(res);
            using var doc = JsonDocument.Parse(JsonString(conflict.Value!));
            Assert.Equal("PLAN_IN_USE", doc.RootElement.GetProperty("code").GetString());
            Assert.Contains("Inactive", doc.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        // Verify none of the plans or dependent records were deleted.
        var dbCheck = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False((await dbCheck.SubscriptionPlans.AsNoTracking().SingleAsync(x => x.Id == activeSeed.Plan.Id)).IsDeleted);
        Assert.False((await dbCheck.SubscriptionPlans.AsNoTracking().SingleAsync(x => x.Id == histPlanId)).IsDeleted);
        Assert.False((await dbCheck.SubscriptionPlans.AsNoTracking().SingleAsync(x => x.Id == paidPurchasePlanId)).IsDeleted);
        Assert.False((await dbCheck.SubscriptionPlans.AsNoTracking().SingleAsync(x => x.Id == requestPlanId)).IsDeleted);
        Assert.Equal(2, await dbCheck.ClinicSubscriptions.CountAsync());
        Assert.Equal(1, await dbCheck.SubscriptionPurchases.CountAsync());
        Assert.Equal(1, await dbCheck.SubscriptionRequests.CountAsync());
    }

    [Fact]
    public async Task ConcurrentEditAndDelete_RejectsStaleVersionAndSerializesSimultaneousRequestsSafely()
    {
        using var fixture = new TestCmsFixture();
        int planAId, planBId;

        using (var seedScope = fixture.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var planA = new SubscriptionPlan
            {
                Name = "Concurrency Plan A",
                PlanType = "Basic",
                DurationMonths = 1,
                IncludesCms = true,
                Price = 500m,
                MaxBranches = 2,
                DailyAppointmentLimit = 25,
                IsActive = true,
                Version = 1
            };
            var planB = new SubscriptionPlan
            {
                Name = "Concurrency Plan B",
                PlanType = "Basic",
                DurationMonths = 3,
                IncludesCms = true,
                Price = 1200m,
                MaxBranches = 3,
                DailyAppointmentLimit = 30,
                IsActive = true,
                Version = 1
            };
            db.SubscriptionPlans.AddRange(planA, planB);
            await db.SaveChangesAsync();
            planAId = planA.Id;
            planBId = planB.Id;
        }

        // First edit succeeds and advances Version from 1 -> 2.
        using (var scope1 = fixture.CreateScope())
        {
            var ctrl1 = CreateController(scope1.ServiceProvider, MakeSuperAdmin());
            var r1 = await ctrl1.UpdatePlan(planAId, new SubscriptionController.PlanUpsertDto
            {
                Name = "Concurrency Plan A v2",
                PlanType = "Basic",
                DurationMonths = 1,
                IncludesCms = true,
                Price = 550m,
                MaxBranches = 2,
                DailyAppointmentLimit = 25,
                IsActive = true,
                Version = 1
            });
            Assert.Equal(200, StatusCodeOf(r1));
        }

        // Stale edit sending Version = 1 (and stale If-Match header) gets 409 Conflict.
        using (var scope2 = fixture.CreateScope())
        {
            var ctrl2 = CreateController(scope2.ServiceProvider, MakeSuperAdmin());
            var staleEdit = await ctrl2.UpdatePlan(planAId, new SubscriptionController.PlanUpsertDto
            {
                Name = "Stale Overwrite Attempt",
                PlanType = "Basic",
                DurationMonths = 1,
                IncludesCms = true,
                Price = 600m,
                MaxBranches = 2,
                DailyAppointmentLimit = 25,
                IsActive = true,
                Version = 1
            });
            Assert.Equal(409, StatusCodeOf(staleEdit));

            var ctrlIfMatch = CreateController(scope2.ServiceProvider, MakeSuperAdmin(), new Dictionary<string, string>
            {
                ["If-Match"] = "\"v1\""
            });
            Assert.Equal(409, StatusCodeOf(await ctrlIfMatch.DeletePlan(planAId)));
        }

        // Simultaneous Delete and Edit on Plan B under separate DI scopes/connections.
        var editTask = Task.Run(async () =>
        {
            using var s = fixture.CreateScope();
            var c = CreateController(s.ServiceProvider, MakeSuperAdmin());
            return await c.UpdatePlan(planBId, new SubscriptionController.PlanUpsertDto
            {
                Name = "Simultaneous Update",
                PlanType = "Basic",
                DurationMonths = 3,
                IncludesCms = true,
                Price = 1350m,
                MaxBranches = 4,
                DailyAppointmentLimit = 35,
                IsActive = true
            });
        });

        var deleteTask = Task.Run(async () =>
        {
            using var s = fixture.CreateScope();
            var c = CreateController(s.ServiceProvider, MakeSuperAdmin());
            return await c.DeletePlan(planBId);
        });

        var results = await Task.WhenAll(editTask, deleteTask);
        var codes = results.Select(StatusCodeOf).ToArray();
        Assert.DoesNotContain(500, codes);
        Assert.Contains(200, codes);
    }

    [Fact]
    public async Task InactiveAndDeletedPlans_AreUnavailableInPublicCatalogAndCheckoutFlows()
    {
        using var fixture = new TestCmsFixture();
        int inactivePlanId, deletedPlanId, activePlanId, hospitalId, adminId;

        using (var seedScope = fixture.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var activePlan = new SubscriptionPlan
            {
                Name = "Active Public Plan",
                PlanType = "Basic",
                DurationMonths = 1,
                IncludesCms = true,
                Price = 500m,
                MaxBranches = 2,
                DailyAppointmentLimit = 25,
                IsActive = true
            };
            var inactivePlan = new SubscriptionPlan
            {
                Name = "Archived Inactive Plan",
                PlanType = "Super",
                DurationMonths = 3,
                IncludesCms = true,
                Price = 1500m,
                MaxBranches = 5,
                DailyAppointmentLimit = 50,
                IsActive = false
            };
            var deletedPlan = new SubscriptionPlan
            {
                Name = "Soft Deleted Plan",
                PlanType = "Premium",
                DurationMonths = 6,
                IncludesCms = true,
                Price = 3000m,
                MaxBranches = 10,
                DailyAppointmentLimit = 100,
                IsActive = false,
                IsDeleted = true,
                DeletedAt = DateTime.UtcNow.AddDays(-1)
            };
            db.SubscriptionPlans.AddRange(activePlan, inactivePlan, deletedPlan);

            var hospital = new Hospital { Name = "Checkout Guard Clinic", IsActive = true };
            db.Hospitals.Add(hospital);
            await db.SaveChangesAsync();

            var admin = new User
            {
                Name = "Checkout Guard Admin",
                Email = "guard.admin@pulseleef.com",
                MobileNumber = "9876500001",
                Role = "Admin",
                IsActive = true,
                EmailVerified = true,
                MustChangePassword = false,
                HospitalId = hospital.Id
            };
            db.Users.Add(admin);
            await db.SaveChangesAsync();

            deletedPlan.DeletedToken = deletedPlan.Id;
            await db.SaveChangesAsync();

            activePlanId = activePlan.Id;
            inactivePlanId = inactivePlan.Id;
            deletedPlanId = deletedPlan.Id;
            hospitalId = hospital.Id;
            adminId = admin.Id;
        }

        using var scope = fixture.CreateScope();
        var adminUser = TestCmsFixture.MakeUser(adminId, "Admin", hospitalId, email: "guard.admin@pulseleef.com");
        var ctrl = CreateController(scope.ServiceProvider, adminUser);

        var pubOk = Assert.IsType<OkObjectResult>(await ctrl.GetPublicPlans());
        var pubJson = JsonString(pubOk.Value!);
        Assert.Contains("Active Public Plan", pubJson);
        Assert.DoesNotContain("Archived Inactive Plan", pubJson);
        Assert.DoesNotContain("Soft Deleted Plan", pubJson);

        // Checkout rejects inactive & deleted plan IDs.
        Assert.Equal(404, StatusCodeOf(await ctrl.Checkout(new SubscriptionController.DirectSubscriptionCheckoutDto
        {
            SubscriptionPlanId = inactivePlanId,
            PaymentMethod = "UPI"
        })));
        Assert.Equal(404, StatusCodeOf(await ctrl.Checkout(new SubscriptionController.DirectSubscriptionCheckoutDto
        {
            SubscriptionPlanId = deletedPlanId,
            PaymentMethod = "UPI"
        })));

        // RenewalCheckout and UpgradeCheckout also reject inactive & deleted plan IDs.
        Assert.Equal(400, StatusCodeOf(await ctrl.RenewalCheckout(new SubscriptionController.RenewalCheckoutDto
        {
            SubscriptionPlanId = inactivePlanId,
            PaymentMethod = "UPI"
        })));
        Assert.Equal(400, StatusCodeOf(await ctrl.RenewalCheckout(new SubscriptionController.RenewalCheckoutDto
        {
            SubscriptionPlanId = deletedPlanId,
            PaymentMethod = "UPI"
        })));
    }
}
