using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using AuthDemo.Controllers;
using AuthDemo.Data;
using AuthDemo.Models;
using AuthDemo.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AuthDemo.Tests;

public class SubscriptionPlanFreeAndPublicTests
{
    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "AuthDemo";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static ClaimsPrincipal MakeSuperAdmin(int userId = 1, string email = "superadmin@pulseleef.com") =>
        new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, "SuperAdmin"),
            new Claim(ClaimTypes.Email, email)
        }, "TestAuth"));

    private static ClaimsPrincipal MakeAdmin(int userId, string email) =>
        new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, "Admin"),
            new Claim(ClaimTypes.Email, email)
        }, "TestAuth"));

    private static SubscriptionController CreateController(
        IServiceProvider sp,
        ClaimsPrincipal? user = null)
    {
        var httpContext = new DefaultHttpContext
        {
            User = user ?? new ClaimsPrincipal(new ClaimsIdentity())
        };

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

    private static int StatusCodeOf(IActionResult result) => result switch
    {
        ObjectResult obj => obj.StatusCode ?? StatusCodes.Status200OK,
        StatusCodeResult sc => sc.StatusCode,
        _ => throw new InvalidOperationException($"Unexpected action result type: {result.GetType().Name}")
    };

    private static string JsonString(object value) => JsonSerializer.Serialize(value);

    [Fact]
    public async Task SuperAdmin_CreateAndEdit_FreePlan_EnforcesZeroCostRule()
    {
        using var fixture = new TestCmsFixture();
        using var scope = fixture.CreateScope();
        var ctrl = CreateController(scope.ServiceProvider, MakeSuperAdmin());

        var invalidPaidFree = await ctrl.CreatePlan(new SubscriptionController.PlanUpsertDto
        {
            Name = "Invalid Free Paid",
            PlanType = "Free",
            DurationMonths = 1,
            IncludesCms = true,
            IncludesLab = false,
            IncludesPharmacy = false,
            Price = 199m,
            MaxBranches = 1,
            DailyAppointmentLimit = 10,
            Benefits = new List<string> { "Starter clinic trial" },
            IsActive = true
        });
        Assert.Equal(StatusCodes.Status400BadRequest, StatusCodeOf(invalidPaidFree));

        var invalidZeroBasic = await ctrl.CreatePlan(new SubscriptionController.PlanUpsertDto
        {
            Name = "Invalid Zero Basic",
            PlanType = "Basic",
            DurationMonths = 1,
            IncludesCms = true,
            IncludesLab = false,
            IncludesPharmacy = false,
            Price = 0m,
            MaxBranches = 1,
            DailyAppointmentLimit = 10,
            IsActive = true
        });
        Assert.Equal(StatusCodes.Status400BadRequest, StatusCodeOf(invalidZeroBasic));

        var validFree = await ctrl.CreatePlan(new SubscriptionController.PlanUpsertDto
        {
            Name = "Free - Starter - Monthly",
            PlanType = "Free",
            DurationMonths = 1,
            IncludesCms = true,
            IncludesLab = false,
            IncludesPharmacy = false,
            Price = 0m,
            MaxBranches = 1,
            DailyAppointmentLimit = 10,
            Benefits = new List<string> { "OPD registration", "Basic prescriptions" },
            IsActive = true
        });
        Assert.Equal(StatusCodes.Status200OK, StatusCodeOf(validFree));

        var createdOk = Assert.IsType<OkObjectResult>(validFree);
        var createdPlan = Assert.IsType<SubscriptionPlan>(createdOk.Value);
        var planId = createdPlan.Id;
        Assert.Equal(0m, createdPlan.Price);
        Assert.Equal("Free", createdPlan.PlanType);

        var editOk = await ctrl.UpdatePlan(planId, new SubscriptionController.PlanUpsertDto
        {
            Name = "Free - Starter Updated - Monthly",
            PlanType = "Free",
            DurationMonths = 1,
            IncludesCms = true,
            IncludesLab = false,
            IncludesPharmacy = false,
            Price = 0m,
            MaxBranches = 1,
            DailyAppointmentLimit = 15,
            Benefits = new List<string> { "OPD registration", "Basic prescriptions", "Patient portal" },
            IsActive = true
        });
        Assert.Equal(StatusCodes.Status200OK, StatusCodeOf(editOk));

        var pubCtrl = CreateController(scope.ServiceProvider);
        var pubRes = Assert.IsType<OkObjectResult>(await pubCtrl.GetPublicPlans());
        Assert.Equal("no-store, no-cache, must-revalidate", pubCtrl.Response.Headers["Cache-Control"].ToString());

        using var pubDoc = JsonDocument.Parse(JsonString(pubRes.Value!));
        var freeEntry = pubDoc.RootElement.EnumerateArray().FirstOrDefault(e => e.GetProperty("id").GetInt32() == planId);
        Assert.Equal(JsonValueKind.Object, freeEntry.ValueKind);
        Assert.True(freeEntry.GetProperty("isFree").GetBoolean());
        Assert.Equal(0m, freeEntry.GetProperty("price").GetDecimal());
        Assert.Equal(15, freeEntry.GetProperty("dailyAppointmentLimit").GetInt32());
    }

    [Fact]
    public async Task ActivateFreePlan_ProvisionsWithoutGateway_EnforcesOneTimeEligibility_AndAllowsPaidUpgrade()
    {
        using var fixture = new TestCmsFixture();
        int freePlanId;
        int superPlanId;
        int hospital1Id;
        int admin1Id;
        int hospital2Id;
        int admin2Id;

        using (var seedScope = fixture.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

            var freePlan = new SubscriptionPlan
            {
                Name = "Free - Without Lab - Without Pharmacy - Monthly",
                PlanType = "Free",
                DurationMonths = 1,
                IncludesCms = true,
                IncludesLab = false,
                IncludesPharmacy = false,
                Price = 0m,
                MaxBranches = 1,
                DailyAppointmentLimit = 15,
                Benefits = new List<string> { "Patient Registration", "Appointments" },
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            var superPlan = new SubscriptionPlan
            {
                Name = "Super - With Lab - With Pharmacy - Monthly",
                PlanType = "Super",
                DurationMonths = 1,
                IncludesCms = true,
                IncludesLab = true,
                IncludesPharmacy = true,
                Price = 9999m,
                MaxBranches = 5,
                DailyAppointmentLimit = 100,
                Benefits = new List<string> { "Multi-Branch", "Lab + Pharmacy" },
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.SubscriptionPlans.AddRange(freePlan, superPlan);

            var h1 = new Hospital { Name = "Sunrise Free Clinic", IsActive = true, CreatedAt = DateTime.UtcNow };
            var h2 = new Hospital { Name = "Repeat Email Clinic", IsActive = true, CreatedAt = DateTime.UtcNow };
            db.Hospitals.AddRange(h1, h2);
            await db.SaveChangesAsync();

            var a1 = new User
            {
                Name = "First Clinic Owner",
                Email = "owner.free@pulseleef.com",
                MobileNumber = "9998887771",
                Role = "Admin",
                IsActive = true,
                EmailVerified = true,
                MustChangePassword = false,
                HospitalId = h1.Id,
                CreatedAt = DateTime.UtcNow
            };
            // Different user + clinic, but shares the normalized mobile number to test anti-abuse guard.
            var a2 = new User
            {
                Name = "Second Attempt Owner",
                Email = "owner.second@pulseleef.com",
                MobileNumber = "9998887771",
                Role = "Admin",
                IsActive = true,
                EmailVerified = true,
                MustChangePassword = false,
                HospitalId = h2.Id,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.AddRange(a1, a2);
            await db.SaveChangesAsync();

            freePlanId = freePlan.Id;
            superPlanId = superPlan.Id;
            hospital1Id = h1.Id;
            admin1Id = a1.Id;
            hospital2Id = h2.Id;
            admin2Id = a2.Id;
        }

        // Paid Checkout endpoint must refuse Free plans without touching Cashfree.
        using (var checkoutScope = fixture.CreateScope())
        {
            var ctrl = CreateController(checkoutScope.ServiceProvider, MakeAdmin(admin1Id, "owner.free@pulseleef.com"));
            var blockedCheckout = await ctrl.Checkout(new SubscriptionController.DirectSubscriptionCheckoutDto
            {
                SubscriptionPlanId = freePlanId,
                PaymentMethod = "UPI"
            });
            Assert.Equal(StatusCodes.Status400BadRequest, StatusCodeOf(blockedCheckout));
        }

        // Activate Free plan cleanly via POST /api/subscriptions/free/activate.
        using (var activateScope = fixture.CreateScope())
        {
            var ctrl = CreateController(activateScope.ServiceProvider, MakeAdmin(admin1Id, "owner.free@pulseleef.com"));
            var res = await ctrl.ActivateFreePlan(new SubscriptionController.FreeSubscriptionActivationDto
            {
                SubscriptionPlanId = freePlanId
            });
            Assert.Equal(StatusCodes.Status201Created, StatusCodeOf(res));

            var db = activateScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var purchase = await db.SubscriptionPurchases.SingleAsync(x => x.HospitalId == hospital1Id);
            Assert.Equal("Free", purchase.PaymentMethod);
            Assert.Equal("Paid", purchase.PaymentStatus);
            Assert.Equal(0m, purchase.Amount);
            Assert.Null(purchase.GatewayOrderId);
            Assert.False(purchase.IsGatewayPaymentVerified);
            Assert.NotNull(purchase.ActivatedAt);

            var sub = await db.ClinicSubscriptions.SingleAsync(x => x.HospitalId == hospital1Id);
            Assert.Equal("Active", sub.Status);
            Assert.Equal("Free", sub.PurchasedPlanType);
            Assert.Equal(0m, sub.Amount);
            Assert.False(sub.IncludesLab);
            Assert.False(sub.IncludesPharmacy);
            Assert.Equal(1, sub.PurchasedMaxBranches);
            Assert.Equal(15, sub.PurchasedDailyAppointmentLimit);

            Assert.True(await db.AuditLogs.AnyAsync(x => x.Action == "FreeSubscriptionActivated" && x.UserId == admin1Id));
        }

        // My() exposes active Free status, disallows renewing into Free while active, and allows upgrading.
        using (var myScope = fixture.CreateScope())
        {
            var ctrl = CreateController(myScope.ServiceProvider, MakeAdmin(admin1Id, "owner.free@pulseleef.com"));
            var myRes = Assert.IsType<OkObjectResult>(await ctrl.My());
            using var doc = JsonDocument.Parse(JsonString(myRes.Value!));
            Assert.True(doc.RootElement.GetProperty("active").GetBoolean());
            Assert.Equal("Free", doc.RootElement.GetProperty("paymentMethod").GetString());
            Assert.Equal(0m, doc.RootElement.GetProperty("paidAmount").GetDecimal());
            var allowed = doc.RootElement.GetProperty("allowedActions");
            Assert.False(allowed.GetProperty("renew").GetBoolean());
            Assert.True(allowed.GetProperty("upgrade").GetBoolean());

            // Renewal checkout with Free plan is rejected with 409 Conflict.
            var renewFreeRes = await ctrl.RenewalCheckout(new SubscriptionController.RenewalCheckoutDto
            {
                SubscriptionPlanId = freePlanId,
                PaymentMethod = "UPI"
            });
            Assert.Equal(StatusCodes.Status409Conflict, StatusCodeOf(renewFreeRes));

            // Paid Upgrade path eligibility confirms Free -> Super is permitted and never removes entitlements.
            var db = myScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var currentSub = await db.ClinicSubscriptions.AsNoTracking().SingleAsync(x => x.HospitalId == hospital1Id);
            var superPlan = await db.SubscriptionPlans.AsNoTracking().SingleAsync(x => x.Id == superPlanId);
            Assert.True(superPlan.CanUpgradeFrom(currentSub, DateTime.UtcNow));

            // Repeated Free activation on the same clinic is blocked.
            var repeatSameClinic = await ctrl.ActivateFreePlan(new SubscriptionController.FreeSubscriptionActivationDto
            {
                SubscriptionPlanId = freePlanId
            });
            Assert.Equal(StatusCodes.Status409Conflict, StatusCodeOf(repeatSameClinic));
        }

        // Another clinic using the same mobile number cannot claim another Free plan.
        using (var abuseScope = fixture.CreateScope())
        {
            var ctrl2 = CreateController(abuseScope.ServiceProvider, MakeAdmin(admin2Id, "owner.second@pulseleef.com"));
            var secondClaim = await ctrl2.ActivateFreePlan(new SubscriptionController.FreeSubscriptionActivationDto
            {
                SubscriptionPlanId = freePlanId
            });
            Assert.Equal(StatusCodes.Status409Conflict, StatusCodeOf(secondClaim));
            Assert.False(await abuseScope.ServiceProvider.GetRequiredService<AppDbContext>()
                .ClinicSubscriptions.AnyAsync(x => x.HospitalId == hospital2Id));
        }
    }
}
