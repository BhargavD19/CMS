using System;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using AuthDemo.Controllers;
using AuthDemo.Data;
using AuthDemo.Helpers;
using AuthDemo.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AuthDemo.Tests;

public sealed class AdminManagementStatusTests
{
    private static ClaimsPrincipal MakeSuperAdmin(int userId = 1, string email = "superadmin@pulseleef.com") =>
        new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Name, "Platform Super Admin"),
            new Claim(ClaimTypes.Email, email),
            new Claim(ClaimTypes.Role, "SuperAdmin"),
        }, "TestAuth"));

    private static AdminManagementController CreateController(
        AppDbContext db,
        TestCmsFixture fixture,
        ClaimsPrincipal? user = null)
    {
        var httpContext = new DefaultHttpContext
        {
            User = user ?? MakeSuperAdmin()
        };

        return new AdminManagementController(
            db,
            new EmailHelper(fixture.Configuration),
            NullLogger<AdminManagementController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            }
        };
    }

    private static JsonElement ToJsonElement(IActionResult result)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        var json = JsonSerializer.Serialize(objectResult.Value);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task UpdateStatus_DeactivatesAndReactivatesAdmin_ViaQueryAndBody_AndWritesAuditLog()
    {
        using var fixture = new TestCmsFixture();
        int adminId;
        int hospitalId;

        using (var seedScope = fixture.CreateScope())
        {
            var seed = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hospital = new Hospital
            {
                Name = "Hospitrix Clinic",
                Address = "Hyderabad",
                Phone = "9876543210",
                Email = "clinic@hospitrix.com",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            seed.Hospitals.Add(hospital);
            await seed.SaveChangesAsync();
            hospitalId = hospital.Id;

            var admin = new User
            {
                Name = "Ajay",
                Email = "ajay.corporate09@gmail.com",
                MobileNumber = "8787879970",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("Pass@1234"),
                Role = "Admin",
                HospitalId = hospitalId,
                IsActive = true,
                EmailVerified = true,
                MustChangePassword = false
            };
            seed.Users.Add(admin);
            await seed.SaveChangesAsync();
            adminId = admin.Id;
        }

        // 1. Deactivate via query parameter with empty body (PATCH /api/admins/{id}/status?status=Inactive)
        using (var scope = fixture.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var controller = CreateController(db, fixture);
            var deactivateResult = await controller.UpdateStatus(adminId, status: "Inactive", dto: null);
            var body = ToJsonElement(deactivateResult);
            Assert.False(body.GetProperty("isActive").GetBoolean());
            Assert.Equal("Inactive", body.GetProperty("status").GetString());
        }

        // Verify persisted IsActive=false, GetAllAdmins status, and Deactivate AuditLog
        using (var verifyScope = fixture.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var reloaded = await verifyDb.Users.AsNoTracking().SingleAsync(x => x.Id == adminId);
            Assert.False(reloaded.IsActive);

            var audit = await verifyDb.AuditLogs.AsNoTracking().OrderByDescending(x => x.Id).FirstAsync();
            Assert.Equal("Deactivate Admin", audit.Action);
            Assert.Equal(hospitalId, audit.ClinicId);
        }

        using (var listScope = fixture.CreateScope())
        {
            var db = listScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var controller = CreateController(db, fixture);
            var allAdminsJson = ToJsonElement(await controller.GetAllAdmins());
            var row = Assert.Single(allAdminsJson.EnumerateArray());
            Assert.Equal("inactive", row.GetProperty("status").GetString());
            Assert.False(row.GetProperty("isActive").GetBoolean());
        }

        // 2. Reactivate via JSON body status field
        using (var reactivateScope = fixture.CreateScope())
        {
            var db = reactivateScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var controller = CreateController(db, fixture);
            var activateResult = await controller.UpdateStatus(
                adminId,
                status: null,
                dto: new AdminManagementController.UpdateAdminStatusDto { Status = "Active" });
            var body = ToJsonElement(activateResult);
            Assert.True(body.GetProperty("isActive").GetBoolean());
            Assert.Equal("Active", body.GetProperty("status").GetString());
        }

        using (var verifyActiveScope = fixture.CreateScope())
        {
            var verifyActiveDb = verifyActiveScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var reloaded = await verifyActiveDb.Users.AsNoTracking().SingleAsync(x => x.Id == adminId);
            Assert.True(reloaded.IsActive);
            var latestAudit = await verifyActiveDb.AuditLogs.AsNoTracking().OrderByDescending(x => x.Id).FirstAsync();
            Assert.Equal("Activate Admin", latestAudit.Action);
        }

        // 3. Deactivate via boolean IsActive body property (for PUT / PATCH JSON callers)
        using (var boolScope = fixture.CreateScope())
        {
            var db = boolScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var controller = CreateController(db, fixture);
            var result = await controller.UpdateStatus(
                adminId,
                status: null,
                dto: new AdminManagementController.UpdateAdminStatusDto { IsActive = false });
            var body = ToJsonElement(result);
            Assert.False(body.GetProperty("isActive").GetBoolean());
            Assert.Equal("Inactive", body.GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task UpdateStatus_ValidatesInputs_TargetsOnlyAdmins_AndExposesSuperAdminRoutes()
    {
        var authorize = typeof(AdminManagementController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorize);
        Assert.Equal("SuperAdmin", authorize!.Roles);

        var method = typeof(AdminManagementController).GetMethod(nameof(AdminManagementController.UpdateStatus));
        Assert.NotNull(method);
        var methods = method!
            .GetCustomAttributes<HttpMethodAttribute>()
            .SelectMany(attr => attr.HttpMethods.Select(httpMethod => (httpMethod, attr.Template)))
            .ToList();
        Assert.Contains(("PATCH", "{id:int}/status"), methods);
        Assert.Contains(("PUT", "{id:int}/status"), methods);

        using var fixture = new TestCmsFixture();
        int doctorUserId;

        using (var seedScope = fixture.CreateScope())
        {
            var seed = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var doctorUser = new User
            {
                Name = "Dr User",
                Email = "doctor@pulseleef.com",
                MobileNumber = "9876543211",
                PasswordHash = "hash",
                Role = "Doctor",
                IsActive = true
            };
            seed.Users.Add(doctorUser);
            await seed.SaveChangesAsync();
            doctorUserId = doctorUser.Id;
        }

        using var actionScope = fixture.CreateScope();
        var actionDb = actionScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var controller = CreateController(actionDb, fixture);

        var notFound = await controller.UpdateStatus(99999, "Inactive");
        Assert.IsType<NotFoundObjectResult>(notFound);

        var nonAdmin = await controller.UpdateStatus(doctorUserId, "Inactive");
        Assert.IsType<NotFoundObjectResult>(nonAdmin);

        var admin = new User
        {
            Name = "Valid Admin",
            Email = "valid.admin@gmail.com",
            MobileNumber = "9876543212",
            PasswordHash = "hash",
            Role = "Admin",
            IsActive = true
        };
        actionDb.Users.Add(admin);
        await actionDb.SaveChangesAsync();

        var badStatus = await controller.UpdateStatus(admin.Id, "Suspended");
        Assert.IsType<BadRequestObjectResult>(badStatus);

        var missingStatus = await controller.UpdateStatus(admin.Id, null, null);
        Assert.IsType<BadRequestObjectResult>(missingStatus);
    }
}
