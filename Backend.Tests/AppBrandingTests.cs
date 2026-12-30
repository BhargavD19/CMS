using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Controllers;
using AuthDemo.Data;
using AuthDemo.DTOs;
using AuthDemo.Helpers;
using AuthDemo.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AuthDemo.Tests;

public sealed class AppBrandingTests
{
    [Fact]
    public async Task SettingsController_GetPublic_AllowsAnonymousAndExposesOnlyAppName()
    {
        var controllerType = typeof(SettingsController);
        var classAuthorize = controllerType.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(classAuthorize);
        Assert.Equal("SuperAdmin", classAuthorize!.Roles);

        var publicMethod = controllerType.GetMethod(nameof(SettingsController.GetPublic));
        Assert.NotNull(publicMethod);
        Assert.NotNull(publicMethod!.GetCustomAttribute<AllowAnonymousAttribute>());

        using var fixture = new TestCmsFixture();
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var controller = new SettingsController(db);

        // Fallback when Settings table is empty.
        var emptyResult = await controller.GetPublic(CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(emptyResult));
        var emptyBody = TestCmsFixture.JsonBodyOf(emptyResult);
        var emptyProps = emptyBody.EnumerateObject().ToList();
        Assert.Single(emptyProps);
        Assert.Equal("appName", emptyProps[0].Name);
        Assert.Equal(AppBrandingHelper.DefaultApplicationName, emptyProps[0].Value.GetString());

        // Configured setting exposes only appName and hides sensitive SMTP/SMS/Payment secrets.
        db.Settings.Add(new Setting
        {
            ApplicationName = "Acme Health Clinic",
            SmtpPassword = "top-secret-smtp-password",
            SecretKey = "cfsk_live_top_secret",
            SmsApiSecret = "sms-secret",
            ConfigurationNotes = "Internal superadmin notes",
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var configuredResult = await controller.GetPublic(CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(configuredResult));
        var configuredBody = TestCmsFixture.JsonBodyOf(configuredResult);
        var configuredProps = configuredBody.EnumerateObject().ToList();
        Assert.Single(configuredProps);
        Assert.Equal("appName", configuredProps[0].Name);
        Assert.Equal("Acme Health Clinic", configuredProps[0].Value.GetString());
    }

    [Theory]
    [InlineData("CMS")]
    [InlineData("cms")]
    [InlineData("CMS Platform")]
    [InlineData("Clinic Management System")]
    [InlineData("CMS Care Management System")]
    [InlineData("")]
    [InlineData(null)]
    public async Task EnsureDefaultBrandingAsync_UpgradesLegacyDefaultsWithoutOverwritingHospitals(string? initialName)
    {
        using var fixture = new TestCmsFixture();
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        db.Hospitals.Add(new Hospital { Name = "Sunrise Heart Institute", IsActive = true });
        db.Settings.Add(new Setting
        {
            ApplicationName = initialName,
            Timezone = "Asia/Kolkata",
            Currency = "INR",
            GeneralStatus = "Active",
            UpdatedAt = DateTime.UtcNow.AddDays(-5)
        });
        await db.SaveChangesAsync();

        await AppBrandingHelper.EnsureDefaultBrandingAsync(db);
        await AppBrandingHelper.EnsureDefaultBrandingAsync(db); // Idempotent second pass.

        var setting = await db.Settings.SingleAsync();
        Assert.Equal(AppBrandingHelper.DefaultApplicationName, setting.ApplicationName);

        var hospital = await db.Hospitals.SingleAsync();
        Assert.Equal("Sunrise Heart Institute", hospital.Name);
    }

    [Fact]
    public async Task EnsureDefaultBrandingAsync_PreservesCustomAppNameAndSeedsWhenEmpty()
    {
        using var emptyFixture = new TestCmsFixture();
        using (var scope = emptyFixture.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await AppBrandingHelper.EnsureDefaultBrandingAsync(db);
            await AppBrandingHelper.EnsureDefaultBrandingAsync(db);

            var seeded = await db.Settings.SingleAsync();
            Assert.Equal(AppBrandingHelper.DefaultApplicationName, seeded.ApplicationName);
        }

        using var customFixture = new TestCmsFixture();
        using (var scope = customFixture.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Settings.Add(new Setting
            {
                ApplicationName = "Custom Care Hub",
                Timezone = "Asia/Kolkata",
                Currency = "INR",
                GeneralStatus = "Active",
                UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();

            await AppBrandingHelper.EnsureDefaultBrandingAsync(db);

            var setting = await db.Settings.SingleAsync();
            Assert.Equal("Custom Care Hub", setting.ApplicationName);
        }
    }

    [Fact]
    public async Task SettingsController_UpsertGeneral_ReflectsInPublicBranding()
    {
        using var fixture = new TestCmsFixture();
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var controller = new SettingsController(db);

        await AppBrandingHelper.EnsureDefaultBrandingAsync(db);

        var updateResult = await controller.UpdateGeneral(new GeneralSettingsRequest
        {
            AppName = "Pulseleef Diagnostics",
            Timezone = "Asia/Kolkata",
            Currency = "INR",
            Status = "Active",
            ConfigurationNotes = "Updated via System Settings"
        });
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(updateResult));

        var publicResult = await controller.GetPublic(CancellationToken.None);
        var publicBody = TestCmsFixture.JsonBodyOf(publicResult);
        Assert.Equal("Pulseleef Diagnostics", publicBody.GetProperty("appName").GetString());
    }

    [Fact]
    public void EmailHelper_BuildTemplates_UsePulseleefDefaultAndRespectConfiguredAppName()
    {
        var (otpSubjDefault, otpHtmlDefault) = EmailHelper.BuildPasswordVerificationEmail(null, "123456");
        Assert.Equal("Pulseleef - Password Verification OTP", otpSubjDefault);
        Assert.Contains("Pulseleef - Password Verification", otpHtmlDefault);
        Assert.Contains("Pulseleef Team", otpHtmlDefault);
        Assert.DoesNotContain("Clinic Management", otpSubjDefault, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Clinic Management", otpHtmlDefault, StringComparison.OrdinalIgnoreCase);

        var (adminOtpSubj, adminOtpHtml) = EmailHelper.BuildAdminRegistrationOtpEmail("CMS", "654321");
        Assert.Equal("Verify your Pulseleef Admin account", adminOtpSubj);
        Assert.Contains("Verify your Pulseleef Admin account", adminOtpHtml);
        Assert.DoesNotContain("CMS", adminOtpSubj, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CMS", adminOtpHtml, StringComparison.OrdinalIgnoreCase);

        var (adminCredSubj, adminCredHtml) = EmailHelper.BuildAdminCredentialsEmail(
            "Care & Co",
            "admin@example.com",
            "Temp#1234",
            "https://pulseleef.com/login");
        Assert.Equal("Welcome to Care & Co", adminCredSubj);
        Assert.Contains("Welcome to Care &amp; Co", adminCredHtml);
        Assert.Contains("Care &amp; Co Team", adminCredHtml);
        Assert.Contains("https://pulseleef.com/login", adminCredHtml);

        var (staffSubj, staffHtml) = EmailHelper.BuildStaffCredentialsEmail(
            "Pulseleef",
            "doc@example.com",
            "Dr. Rao",
            "Doctor",
            "Staff#1234");
        Assert.Equal("Doctor account created - Pulseleef", staffSubj);
        Assert.Contains("Welcome to Pulseleef", staffHtml);
        Assert.Contains("Pulseleef Team", staffHtml);
    }
}
