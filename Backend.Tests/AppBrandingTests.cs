using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Controllers;
using AuthDemo.Data;
using AuthDemo.DTOs;
using AuthDemo.Helpers;
using AuthDemo.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace AuthDemo.Tests;

public sealed class AppBrandingTests
{
    private static readonly string[] ForbiddenSensitivePublicKeys =
    {
        "smtpHost",
        "smtpUsername",
        "smtpPassword",
        "fromEmail",
        "secretKey",
        "publicKey",
        "merchantId",
        "smsApiKey",
        "smsApiSecret",
        "configurationNotes",
        "paymentConfigurationNotes",
        "smsConfigurationNotes",
        "emailConfigurationNotes"
    };

    private static readonly HashSet<string> AllowedPublicKeys =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "appName",
            "appFullName",
            "appTagline",
            "browserTitle",
            "logoUrl",
            "faviconUrl",
            "footerBrandName",
            "copyrightText",
            "headerBrandName",
            "headerTagline",
            "heroBadgeText",
            "heroHeading",
            "heroDescription",
            "staffPortalButtonText",
            "patientRegisterButtonText",
            "dashboardPreviewBrandName",
            "featuresSectionHeading",
            "featuresSectionDescription",
            "modulesSectionHeading",
            "modulesSectionDescription",
            "rolesSectionHeading",
            "rolesSectionDescription",
            "footerHeading",
            "footerDescription",
            "loginHeading",
            "loginWelcomeMessage",
            "loginButtonText",
            "loginRegistrationButtonText",
            "loginSecurityMessage",
            "loginFooterText",
            "registerHeading",
            "registerWelcomeMessage",
            "forgotPasswordHeading",
            "resetPasswordHeading",
            "patientPortalBranding",
            "dashboardBranding",
            "supportEmail",
            "supportPhone",
            "address",
            "updatedAt"
        };

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "AuthDemo.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Testing";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath();
    }

    [Fact]
    public async Task SettingsController_GetPublic_AllowsAnonymousAndExposesOnlyPublicBrandingAndApprovedContact()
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
        Assert.Equal(AppBrandingHelper.DefaultApplicationName, emptyBody.GetProperty("appName").GetString());
        Assert.Equal("Pulseleef Care Management System", emptyBody.GetProperty("appFullName").GetString());
        Assert.Equal("Care Management System", emptyBody.GetProperty("appTagline").GetString());
        Assert.Equal("Pulseleef", emptyBody.GetProperty("browserTitle").GetString());
        Assert.Equal("Pulseleef Login", emptyBody.GetProperty("loginHeading").GetString());
        Assert.Equal("Welcome back to Pulseleef", emptyBody.GetProperty("loginWelcomeMessage").GetString());
        Assert.Equal("Pulseleef Care Management System", emptyBody.GetProperty("footerBrandName").GetString());

        // Configured setting exposes public branding and approved contact fields,
        // while hiding sensitive SMTP/SMS/Payment secrets.
        db.Settings.Add(new Setting
        {
            ApplicationName = "Acme Health Clinic",
            SupportEmail = "support@acme.example",
            SupportPhone = "+91 98765 43210",
            Address = "42 Health Avenue, Bengaluru",
            SmtpHost = "smtp.internal.example",
            SmtpUsername = "mailer@internal.example",
            SmtpPassword = "top-secret-smtp-password",
            FromEmail = "noreply@internal.example",
            PublicKey = "rzp_live_public",
            SecretKey = "cfsk_live_top_secret",
            MerchantId = "merchant_123",
            SmsApiKey = "sms-key",
            SmsApiSecret = "sms-secret",
            ConfigurationNotes = "Internal superadmin notes",
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var configuredResult = await controller.GetPublic(CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(configuredResult));
        var configuredBody = TestCmsFixture.JsonBodyOf(configuredResult);
        Assert.Equal("Acme Health Clinic", configuredBody.GetProperty("appName").GetString());
        Assert.Equal("Acme Health Clinic Login", configuredBody.GetProperty("loginHeading").GetString());
        Assert.Equal("Welcome back to Acme Health Clinic", configuredBody.GetProperty("loginWelcomeMessage").GetString());
        Assert.Equal("support@acme.example", configuredBody.GetProperty("supportEmail").GetString());
        Assert.Equal("+91 98765 43210", configuredBody.GetProperty("supportPhone").GetString());
        Assert.Equal("42 Health Avenue, Bengaluru", configuredBody.GetProperty("address").GetString());

        var exposedNames = configuredBody.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(AllowedPublicKeys, key =>
            Assert.True(exposedNames.Contains(key), $"Public settings response is missing approved key '{key}'."));
        Assert.All(exposedNames, key =>
            Assert.True(AllowedPublicKeys.Contains(key), $"Public settings response contains unapproved key '{key}'."));
        foreach (var forbidden in ForbiddenSensitivePublicKeys)
        {
            Assert.DoesNotContain(forbidden, exposedNames);
        }
    }

    [Fact]
    public void SettingsController_BrandingMutationEndpoints_RequireSuperAdminAuthorization()
    {
        var controllerType = typeof(SettingsController);
        var classAuthorize = controllerType.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(classAuthorize);
        Assert.Equal("SuperAdmin", classAuthorize!.Roles);

        var protectedMethods = new[]
        {
            nameof(SettingsController.GetBranding),
            nameof(SettingsController.CreateOrUpdateBranding),
            nameof(SettingsController.UpdateBranding),
            nameof(SettingsController.ResetBranding),
            nameof(SettingsController.UploadBrandingAsset)
        };

        foreach (var methodName in protectedMethods)
        {
            var method = controllerType.GetMethod(methodName);
            Assert.NotNull(method);
            Assert.Null(method!.GetCustomAttribute<AllowAnonymousAttribute>());
        }
    }

    [Fact]
    public async Task SettingsController_BrandingUpdates_PreserveCustomFieldsAndPersistAcrossScopes()
    {
        using var fixture = new TestCmsFixture();
        using (var scope = fixture.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await AppBrandingHelper.EnsureDefaultBrandingAsync(db);
            var controller = new SettingsController(db);

            // Customize specific landing & login copy while leaving placeholder-based fields templated.
            var saveResult = await controller.UpdateBranding(new BrandingSettingsPayload
            {
                AppName = "MedSphere",
                AppFullName = "{{appName}} Care Management System",
                AppTagline = "Care Management System",
                BrowserTitle = "{{appName}}",
                FooterBrandName = "{{appName}} Care Management System",
                HeroHeading = "Connected Specialty Care Across Every Branch",
                LoginHeading = "Clinical Portal Access",
                LoginWelcomeMessage = "Welcome back to {{appName}}",
                RegisterHeading = "New Patient Enrollment",
                ForgotPasswordHeading = "Recover Account Access",
                ResetPasswordHeading = "Choose New Password",
                PatientPortalBranding = "{{appName}} Patient Care",
                DashboardBranding = "{{appName}} HQ"
            });
            Assert.Equal(200, TestCmsFixture.StatusCodeOf(saveResult));

            // Subsequent AppName update via General Settings updates templated text without overwriting customized headings.
            var generalResult = await controller.UpdateGeneral(new GeneralSettingsRequest
            {
                AppName = "ApexCare",
                Timezone = "Asia/Kolkata",
                Currency = "INR",
                Status = "Active"
            });
            Assert.Equal(200, TestCmsFixture.StatusCodeOf(generalResult));
        }

        // Fresh scope / DbContext simulates persistence across backend restarts.
        using (var verifyScope = fixture.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var verifyController = new SettingsController(verifyDb);

            var publicResult = await verifyController.GetPublic(CancellationToken.None);
            Assert.Equal(200, TestCmsFixture.StatusCodeOf(publicResult));
            var publicBody = TestCmsFixture.JsonBodyOf(publicResult);

            Assert.Equal("ApexCare", publicBody.GetProperty("appName").GetString());
            Assert.Equal("ApexCare Care Management System", publicBody.GetProperty("appFullName").GetString());
            Assert.Equal("ApexCare", publicBody.GetProperty("browserTitle").GetString());
            Assert.Equal("Welcome back to ApexCare", publicBody.GetProperty("loginWelcomeMessage").GetString());
            Assert.Equal("ApexCare Patient Care", publicBody.GetProperty("patientPortalBranding").GetString());
            Assert.Equal("ApexCare HQ", publicBody.GetProperty("dashboardBranding").GetString());
            // Explicitly customized non-placeholder fields stay intact.
            Assert.Equal("Connected Specialty Care Across Every Branch", publicBody.GetProperty("heroHeading").GetString());
            Assert.Equal("Clinical Portal Access", publicBody.GetProperty("loginHeading").GetString());
            Assert.Equal("New Patient Enrollment", publicBody.GetProperty("registerHeading").GetString());
        }
    }

    [Fact]
    public async Task SettingsController_ResetBranding_RestoresDefaultsAndPreservesHospitalsAndOtherSettings()
    {
        using var fixture = new TestCmsFixture();
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        db.Hospitals.Add(new Hospital { Name = "Lotus Multi-Specialty Hospital", IsActive = true });
        db.Settings.Add(new Setting
        {
            ApplicationName = "CustomBrand",
            Timezone = "Asia/Kolkata",
            Currency = "INR",
            GeneralStatus = "Active",
            SmtpHost = "smtp.clinic.test",
            SmtpPort = 587,
            BrandingConfigJson = "{\"heroHeading\":\"Custom Hero\",\"loginHeading\":\"Custom Login\"}",
            UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var controller = new SettingsController(db);
        var resetResult = await controller.ResetBranding();
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(resetResult));

        var saved = await db.Settings.AsNoTracking().SingleAsync();
        Assert.Equal(AppBrandingHelper.DefaultApplicationName, saved.ApplicationName);
        Assert.Null(saved.BrandingConfigJson);
        Assert.Equal("smtp.clinic.test", saved.SmtpHost);
        Assert.Equal(587, saved.SmtpPort);

        var hospital = await db.Hospitals.AsNoTracking().SingleAsync();
        Assert.Equal("Lotus Multi-Specialty Hospital", hospital.Name);
    }

    [Fact]
    public async Task SettingsController_UploadBrandingAsset_ValidatesSignatureAndCleansSupersededFiles()
    {
        var tempWebRoot = Path.Combine(Path.GetTempPath(), $"pulseleef-branding-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWebRoot);

        try
        {
            using var fixture = new TestCmsFixture();
            using var scope = fixture.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var env = new StubWebHostEnvironment { WebRootPath = tempWebRoot };
            var controller = new SettingsController(db, env);

            // Reject SVG files to prevent active script payloads.
            await using (var svgStream = new MemoryStream(Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'></svg>")))
            {
                var svgFile = new FormFile(svgStream, 0, svgStream.Length, "file", "logo.svg");
                var svgResult = await controller.UploadBrandingAsset(svgFile, "logo");
                Assert.Equal(400, TestCmsFixture.StatusCodeOf(svgResult));
            }

            // Reject mismatched signature bytes disguised as PNG.
            await using (var fakeStream = new MemoryStream(Encoding.UTF8.GetBytes("not-a-real-png-binary")))
            {
                var fakeFile = new FormFile(fakeStream, 0, fakeStream.Length, "file", "logo.png");
                var fakeResult = await controller.UploadBrandingAsset(fakeFile, "logo");
                Assert.Equal(400, TestCmsFixture.StatusCodeOf(fakeResult));
            }

            // Upload two valid PNGs cleanly and confirm superseded file deletion on branding save.
            var validPngHeader = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00 };
            string firstUrl;
            await using (var pngStream1 = new MemoryStream(validPngHeader))
            {
                var pngFile1 = new FormFile(pngStream1, 0, pngStream1.Length, "file", "logo1.png");
                var upload1 = await controller.UploadBrandingAsset(pngFile1, "logo");
                Assert.Equal(200, TestCmsFixture.StatusCodeOf(upload1));
                firstUrl = TestCmsFixture.JsonBodyOf(upload1).GetProperty("url").GetString()!;
            }

            var saveFirst = await controller.UpdateBranding(new BrandingSettingsPayload
            {
                AppName = "Pulseleef",
                LogoUrl = firstUrl
            });
            Assert.Equal(200, TestCmsFixture.StatusCodeOf(saveFirst));

            var firstDiskPath = Path.Combine(tempWebRoot, firstUrl.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(firstDiskPath));

            string secondUrl;
            await using (var pngStream2 = new MemoryStream(validPngHeader))
            {
                var pngFile2 = new FormFile(pngStream2, 0, pngStream2.Length, "file", "logo2.png");
                var upload2 = await controller.UploadBrandingAsset(pngFile2, "logo");
                Assert.Equal(200, TestCmsFixture.StatusCodeOf(upload2));
                secondUrl = TestCmsFixture.JsonBodyOf(upload2).GetProperty("url").GetString()!;
            }

            var saveSecond = await controller.UpdateBranding(new BrandingSettingsPayload
            {
                AppName = "Pulseleef",
                LogoUrl = secondUrl
            });
            Assert.Equal(200, TestCmsFixture.StatusCodeOf(saveSecond));

            var secondDiskPath = Path.Combine(tempWebRoot, secondUrl.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            Assert.False(File.Exists(firstDiskPath));
            Assert.True(File.Exists(secondDiskPath));
        }
        finally
        {
            if (Directory.Exists(tempWebRoot))
            {
                Directory.Delete(tempWebRoot, recursive: true);
            }
        }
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
