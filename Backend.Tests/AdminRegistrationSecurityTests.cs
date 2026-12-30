using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using AuthDemo.Controllers;
using AuthDemo.Data;
using AuthDemo.Helpers;
using AuthDemo.Models;
using AuthDemo.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AuthDemo.Tests;

public sealed class AdminRegistrationSecurityTests
{
    private sealed class CapturingEmailHelper : EmailHelper
    {
        public bool FailNextSend { get; set; }
        public List<(string Email, string Otp)> SentOtps { get; } = new();

        public CapturingEmailHelper(IConfiguration config)
            : base(config, NullLogger<EmailHelper>.Instance)
        {
        }

        public override Task SendAdminRegistrationOtp(string toEmail, string otp)
        {
            if (FailNextSend)
                throw new InvalidOperationException("Simulated SMTP outage");

            SentOtps.Add((toEmail, otp));
            return Task.CompletedTask;
        }
    }

    private static AdminRegistrationController CreateController(
        AppDbContext db,
        CapturingEmailHelper emailHelper,
        Dictionary<string, string?>? extraConfig = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(extraConfig ?? new Dictionary<string, string?>())
            .Build();

        var controller = new AdminRegistrationController(
            db,
            emailHelper,
            NullLogger<AdminRegistrationController>.Instance,
            config)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        return controller;
    }

    [Fact]
    public void AdminRegistrationController_EnforcesRateLimitingAndAnonymousAccess()
    {
        var type = typeof(AdminRegistrationController);
        var rateLimit = type.GetCustomAttribute<EnableRateLimitingAttribute>();
        Assert.NotNull(rateLimit);
        Assert.Equal("admin-registration", rateLimit!.PolicyName);
        Assert.NotNull(type.GetCustomAttribute<AllowAnonymousAttribute>());
    }

    [Fact]
    public async Task Register_RejectsMissingLegalConsentViaModelValidationAndDirectCall()
    {
        var dto = new AdminRegistrationController.RegisterAdminRequest
        {
            Name = "Dr. Ananya Sharma",
            Email = "ananya@pulseleef.test",
            MobileNumber = "9876543210",
            Password = "Password#123",
            AcceptTerms = false
        };

        // Model binding / [ApiController] validation rejects false consent.
        var validationErrors = new List<ValidationResult>();
        var isValid = Validator.TryValidateObject(dto, new ValidationContext(dto), validationErrors, validateAllProperties: true);
        Assert.False(isValid);
        Assert.Contains(validationErrors, e => e.MemberNames.Contains(nameof(AdminRegistrationController.RegisterAdminRequest.AcceptTerms)));

        // Even if called directly bypassing ModelState, controller still blocks registration.
        using var fixture = new TestCmsFixture();
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var emailHelper = new CapturingEmailHelper(new ConfigurationBuilder().Build());
        var controller = CreateController(db, emailHelper);

        var result = await controller.Register(dto);
        Assert.Equal(400, TestCmsFixture.StatusCodeOf(result));
        Assert.Equal(0, await db.Users.CountAsync());
        Assert.Equal(0, await db.OtpVerifications.CountAsync());
        Assert.Empty(emailHelper.SentOtps);
    }

    [Theory]
    [InlineData("+14155552671", "Password#123", "valid@test.com")] // International phone rejected by backend regex
    [InlineData("1234567890", "Password#123", "valid@test.com")]   // Non-[6-9] start rejected
    [InlineData("9876543210", "short7", "valid@test.com")]         // Password < 8 chars rejected
    [InlineData("9876543210", "Password#123", "not-an-email")]     // Malformed email rejected
    public void RegisterAdminRequest_ValidationMatchesBackendRulesExactly(string mobile, string password, string email)
    {
        var dto = new AdminRegistrationController.RegisterAdminRequest
        {
            Name = "Dr. Test",
            Email = email,
            MobileNumber = mobile,
            Password = password,
            AcceptTerms = true
        };

        var results = new List<ValidationResult>();
        var valid = Validator.TryValidateObject(dto, new ValidationContext(dto), results, validateAllProperties: true);
        Assert.False(valid);
    }

    [Fact]
    public async Task Register_RecordsServerTimestampPreservesExistingUsersAndDetectsDuplicates()
    {
        using var fixture = new TestCmsFixture();
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // Pre-existing legacy user must remain preserved with null consent columns.
        db.Users.Add(new User
        {
            Name = "Legacy Admin",
            Email = "legacy@clinic.test",
            MobileNumber = "9111111111",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("LegacyPass#1"),
            Role = "Admin",
            IsActive = true,
            EmailVerified = true,
            MustChangePassword = false
        });
        await db.SaveChangesAsync();

        var emailHelper = new CapturingEmailHelper(new ConfigurationBuilder().Build());
        var controller = CreateController(
            db,
            emailHelper,
            new Dictionary<string, string?> { ["LegalPolicy:Version"] = "2026-12" });

        var beforeUtc = DateTime.UtcNow.AddSeconds(-2);
        var createResult = await controller.Register(new AdminRegistrationController.RegisterAdminRequest
        {
            Name = "New Admin",
            Email = "NewAdmin@Clinic.Test",
            MobileNumber = "9876543210",
            Password = "Password#123",
            AcceptTerms = true
        });
        var afterUtc = DateTime.UtcNow.AddSeconds(2);

        Assert.Equal(201, TestCmsFixture.StatusCodeOf(createResult));

        var legacy = await db.Users.AsNoTracking().SingleAsync(x => x.Email == "legacy@clinic.test");
        Assert.Null(legacy.TermsAcceptedAtUtc);
        Assert.Null(legacy.AcceptedPolicyVersion);

        var created = await db.Users.AsNoTracking().SingleAsync(x => x.Email == "newadmin@clinic.test");
        Assert.False(created.EmailVerified);
        Assert.NotNull(created.TermsAcceptedAtUtc);
        Assert.InRange(created.TermsAcceptedAtUtc!.Value, beforeUtc, afterUtc);
        Assert.Equal("2026-12", created.AcceptedPolicyVersion);

        // Duplicate email (different casing) and duplicate mobile rejected cleanly with 409 Conflict.
        var dupEmail = await controller.Register(new AdminRegistrationController.RegisterAdminRequest
        {
            Name = "Dup Email",
            Email = "newadmin@clinic.test",
            MobileNumber = "9999999999",
            Password = "Password#123",
            AcceptTerms = true
        });
        Assert.Equal(409, TestCmsFixture.StatusCodeOf(dupEmail));

        var dupMobile = await controller.Register(new AdminRegistrationController.RegisterAdminRequest
        {
            Name = "Dup Mobile",
            Email = "other@clinic.test",
            MobileNumber = "9876543210",
            Password = "Password#123",
            AcceptTerms = true
        });
        Assert.Equal(409, TestCmsFixture.StatusCodeOf(dupMobile));
    }

    [Fact]
    public async Task Register_RollsBackUserAndOtpWhenSmtpDeliveryFails()
    {
        using var fixture = new TestCmsFixture();
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var emailHelper = new CapturingEmailHelper(new ConfigurationBuilder().Build())
        {
            FailNextSend = true
        };
        var controller = CreateController(db, emailHelper);

        var result = await controller.Register(new AdminRegistrationController.RegisterAdminRequest
        {
            Name = "Smtp Rollback",
            Email = "rollback@clinic.test",
            MobileNumber = "9876500001",
            Password = "Password#123",
            AcceptTerms = true
        });

        Assert.Equal(503, TestCmsFixture.StatusCodeOf(result));
        Assert.False(await db.Users.AnyAsync(x => x.Email == "rollback@clinic.test"));
        Assert.False(await db.OtpVerifications.AnyAsync(x => x.Email == "rollback@clinic.test"));
    }

    [Fact]
    public async Task OtpLifecycle_EnforcesHashingExpirationSingleUseAndBackendResendCooldown()
    {
        using var fixture = new TestCmsFixture();
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var emailHelper = new CapturingEmailHelper(new ConfigurationBuilder().Build());
        var controller = CreateController(db, emailHelper);

        var reg = await controller.Register(new AdminRegistrationController.RegisterAdminRequest
        {
            Name = "Otp Security",
            Email = "otpsec@clinic.test",
            MobileNumber = "9876500002",
            Password = "Password#123",
            AcceptTerms = true
        });
        Assert.Equal(201, TestCmsFixture.StatusCodeOf(reg));
        var firstOtp = emailHelper.SentOtps.Single().Otp;

        // OTP stored as SHA-256 hash, never plaintext.
        var otpEntity = await db.OtpVerifications.SingleAsync(x => x.Email == "otpsec@clinic.test");
        Assert.NotEqual(firstOtp, otpEntity.Otp);

        // Immediate resend blocked cleanly by 30-second backend cooldown without deleting valid OTP.
        var earlyResend = await controller.ResendOtp(new AdminRegistrationController.ResendAdminOtpRequest
        {
            Email = "otpsec@clinic.test"
        });
        Assert.Equal(429, TestCmsFixture.StatusCodeOf(earlyResend));
        Assert.True(controller.Response.Headers.ContainsKey("Retry-After"));
        var earlyBody = TestCmsFixture.JsonBodyOf(earlyResend);
        Assert.True(earlyBody.GetProperty("retryAfterSeconds").GetInt32() > 0);

        // Wrong OTP fails cleanly.
        var wrongVerify = await controller.VerifyOtp(new AdminRegistrationController.VerifyAdminOtpRequest
        {
            Email = "otpsec@clinic.test",
            Otp = firstOtp == "000000" ? "111111" : "000000"
        });
        Assert.Equal(400, TestCmsFixture.StatusCodeOf(wrongVerify));

        // Simulate cooldown elapsed -> resend issues fresh OTP cleanly.
        otpEntity.CreatedAt = DateTime.UtcNow.AddSeconds(-(AdminRegistrationController.ResendCooldownSeconds + 5));
        await db.SaveChangesAsync();

        var resendOk = await controller.ResendOtp(new AdminRegistrationController.ResendAdminOtpRequest
        {
            Email = "otpsec@clinic.test"
        });
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(resendOk));
        var secondOtp = emailHelper.SentOtps.Last().Otp;

        // Expired OTP fails cleanly.
        var currentOtpEntity = await db.OtpVerifications.SingleAsync(x => x.Email == "otpsec@clinic.test");
        currentOtpEntity.ExpiryTime = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        var expiredVerify = await controller.VerifyOtp(new AdminRegistrationController.VerifyAdminOtpRequest
        {
            Email = "otpsec@clinic.test",
            Otp = secondOtp
        });
        Assert.Equal(400, TestCmsFixture.StatusCodeOf(expiredVerify));

        // Restore valid expiry -> verify succeeds, marks IsUsed, prevents resend after verification.
        currentOtpEntity.ExpiryTime = DateTime.UtcNow.AddMinutes(5);
        await db.SaveChangesAsync();

        var validVerify = await controller.VerifyOtp(new AdminRegistrationController.VerifyAdminOtpRequest
        {
            Email = "otpsec@clinic.test",
            Otp = secondOtp
        });
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(validVerify));

        var verifiedUser = await db.Users.AsNoTracking().SingleAsync(x => x.Email == "otpsec@clinic.test");
        Assert.True(verifiedUser.EmailVerified);
        Assert.True((await db.OtpVerifications.AsNoTracking().SingleAsync(x => x.Id == currentOtpEntity.Id)).IsUsed);

        var resendAfterVerified = await controller.ResendOtp(new AdminRegistrationController.ResendAdminOtpRequest
        {
            Email = "otpsec@clinic.test"
        });
        Assert.Equal(409, TestCmsFixture.StatusCodeOf(resendAfterVerified));
    }

    [Fact]
    public async Task RefreshToken_IssuesUpdatedHospitalIdFromDatabaseAndUnlocksUserPermissions()
    {
        using var fixture = new TestCmsFixture();
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var hospital = new Hospital
        {
            Name = "Refresh Test Clinic",
            Email = "refreshclinic@pulseleef.test",
            Phone = "9876543200",
            IsActive = true
        };
        db.Hospitals.Add(hospital);
        await db.SaveChangesAsync();

        var unverifiedAdmin = new User
        {
            Name = "Unverified Admin",
            Email = "unverified.refresh@pulseleef.test",
            MobileNumber = "9876500010",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("Password#123"),
            Role = "Admin",
            HospitalId = hospital.Id,
            IsActive = true,
            EmailVerified = false,
            MustChangePassword = false
        };
        var verifiedAdmin = new User
        {
            Name = "Verified Admin",
            Email = "verified.refresh@pulseleef.test",
            MobileNumber = "9876500011",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("Password#123"),
            Role = "Admin",
            HospitalId = hospital.Id,
            IsActive = true,
            EmailVerified = true,
            MustChangePassword = false
        };
        db.Users.AddRange(unverifiedAdmin, verifiedAdmin);
        await db.SaveChangesAsync();

        var jwtConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "unit-test-signing-key-at-least-32-bytes-long!"
            })
            .Build();
        var jwtHelper = new JwtHelper(jwtConfig);
        var emailHelper = new CapturingEmailHelper(jwtConfig);
        var authService = new AuthService(
            db,
            jwtHelper,
            emailHelper,
            new HttpContextAccessor(),
            NullLogger<AuthService>.Instance);

        AuthController BuildAuthController(User actor, string? forgedHospitalClaim = null)
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, actor.Id.ToString()),
                new(ClaimTypes.Role, actor.Role ?? "Admin")
            };
            if (!string.IsNullOrWhiteSpace(forgedHospitalClaim))
                claims.Add(new Claim("HospitalId", forgedHospitalClaim));

            return new AuthController(authService, db, jwtHelper, NullLogger<AuthController>.Instance)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"))
                    }
                }
            };
        }

        // Unverified Admin cannot refresh token.
        var unverifiedResult = await BuildAuthController(unverifiedAdmin).RefreshToken();
        Assert.Equal(403, TestCmsFixture.StatusCodeOf(unverifiedResult));

        // Even if the incoming token claims another HospitalId, refreshed JWT embeds DB-assigned HospitalId only.
        var verifiedResult = await BuildAuthController(verifiedAdmin, forgedHospitalClaim: "99999").RefreshToken();
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(verifiedResult));
        var payload = TestCmsFixture.JsonBodyOf(verifiedResult);
        Assert.Equal(hospital.Id, payload.GetProperty("hospitalId").GetInt32());
        var refreshedJwt = payload.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(refreshedJwt));

        var parsed = new JwtSecurityTokenHandler().ReadJwtToken(refreshedJwt);
        Assert.Equal(hospital.Id.ToString(), parsed.Claims.First(c => c.Type == "HospitalId").Value);

        // Using the refreshed claims unlocks GET /api/user-permissions/me cleanly.
        var permissionsController = new UserPermissionsController(db)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(parsed.Claims, "Bearer"))
                }
            }
        };
        var permsResult = await permissionsController.GetMyPermissions();
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(permsResult));
    }

    [Fact]
    public void SuperAdmin_RemainsAuthorizedOutOfHospitalAdminOnlyEndpoints()
    {
        foreach (var controllerType in new[]
                 {
                     typeof(ReportsCompatibilityController),
                     typeof(ClinicController),
                     typeof(UsersController)
                 })
        {
            var auth = controllerType.GetCustomAttribute<AuthorizeAttribute>();
            Assert.NotNull(auth);
            Assert.Equal("Admin", auth!.Roles);
        }
    }

    [Fact]
    public async Task Logout_UpdatesLoginAuditSessionAcrossPreSubscriptionAdminSubscribedAdminAndOtherRoles()
    {
        using var fixture = new TestCmsFixture();
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var hospital = new Hospital
        {
            Name = "Audit Logout Clinic",
            Email = "audit.logout.clinic@pulseleef.test",
            Phone = "9876543219",
            IsActive = true
        };
        db.Hospitals.Add(hospital);
        await db.SaveChangesAsync();

        var preClinicAdmin = new User
        {
            Name = "Pre Clinic Admin",
            Email = "preclinic.logout@pulseleef.test",
            MobileNumber = "9876500101",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("Password#123"),
            Role = "Admin",
            IsActive = true,
            EmailVerified = true,
            MustChangePassword = false
        };
        var subscribedAdmin = new User
        {
            Name = "Subscribed Admin",
            Email = "subscribed.logout@pulseleef.test",
            MobileNumber = "9876500102",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("Password#123"),
            Role = "Admin",
            HospitalId = hospital.Id,
            IsActive = true,
            EmailVerified = true,
            MustChangePassword = false
        };
        var superAdmin = new User
        {
            Name = "Super Admin",
            Email = "superadmin.logout@pulseleef.test",
            MobileNumber = "9876500103",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("Password#123"),
            Role = "SuperAdmin",
            IsActive = true,
            EmailVerified = true,
            MustChangePassword = false
        };
        var doctor = new User
        {
            Name = "Dr. Audit",
            Email = "doctor.logout@pulseleef.test",
            MobileNumber = "9876500104",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("Password#123"),
            Role = "Doctor",
            HospitalId = hospital.Id,
            IsActive = true,
            EmailVerified = true,
            MustChangePassword = false
        };
        db.Users.AddRange(preClinicAdmin, subscribedAdmin, superAdmin, doctor);
        await db.SaveChangesAsync();

        var jwtConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "unit-test-signing-key-at-least-32-bytes-long!"
            })
            .Build();
        var jwtHelper = new JwtHelper(jwtConfig);
        var emailHelper = new CapturingEmailHelper(jwtConfig);
        var authService = new AuthService(
            db,
            jwtHelper,
            emailHelper,
            new HttpContextAccessor(),
            NullLogger<AuthService>.Instance);

        foreach (var email in new[]
                 {
                     preClinicAdmin.Email!,
                     subscribedAdmin.Email!,
                     superAdmin.Email!,
                     doctor.Email!
                 })
        {
            var loginResult = await authService.LoginAsync(new DTOs.LoginDto
            {
                Email = email,
                Password = "Password#123"
            });
            Assert.NotNull(loginResult);
        }

        List<Claim> BuildActorClaims(User actor)
        {
            var actorRole = actor.Role ?? "Admin";
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, actor.Id.ToString()),
                new(ClaimTypes.Name, actor.Name ?? string.Empty),
                new(ClaimTypes.Role, actorRole),
                new("role", actorRole)
            };
            if (actor.HospitalId.HasValue)
                claims.Add(new Claim("HospitalId", actor.HospitalId.Value.ToString()));
            return claims;
        }

        foreach (var actor in new[] { preClinicAdmin, subscribedAdmin, superAdmin, doctor })
        {
            var controller = new AuthController(authService, db, jwtHelper, NullLogger<AuthController>.Instance)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(BuildActorClaims(actor), "Bearer"))
                    }
                }
            };

            var logoutResult = await controller.Logout();
            Assert.Equal(200, TestCmsFixture.StatusCodeOf(logoutResult));

            var auditEntry = await db.AuditLogs
                .OrderByDescending(x => x.Id)
                .FirstAsync(x => x.UserId == actor.Id);
            Assert.False(auditEntry.IsOnline);
            Assert.NotNull(auditEntry.LogoutTime);
            Assert.Equal("Logout", auditEntry.Action);
            Assert.Equal("User Logged Out", auditEntry.SystemAction);
        }

        // Subscribed Admin and SuperAdmin retain AuditLogsController write authorization.
        AuditLogsController BuildAuditController(User actor) =>
            new(db)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(BuildActorClaims(actor), "Bearer"))
                    }
                }
            };

        var adminAuditResult = await BuildAuditController(subscribedAdmin).Create(new AuditLog
        {
            Action = "Subscribed Admin logged out",
            SystemAction = "Logout"
        });
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(adminAuditResult));

        var superAdminAuditResult = await BuildAuditController(superAdmin).Create(new AuditLog
        {
            Action = "Super Admin logged out",
            SystemAction = "Logout"
        });
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(superAdminAuditResult));
    }
}
