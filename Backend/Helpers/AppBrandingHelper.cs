using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Data;
using AuthDemo.DTOs;
using AuthDemo.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AuthDemo.Helpers;

public static class AppBrandingHelper
{
    public const string DefaultApplicationName = "Pulseleef";
    public const int MaxAssetSizeBytes = 2 * 1024 * 1024; // 2 MB
    public const string BrandingUploadPrefix = "/uploads/branding/";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly Regex AppNameTokenRegex = new(@"\{\{\s*appName\s*\}\}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex YearTokenRegex = new(@"\{\{\s*year\s*\}\}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> LegacyDefaultNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CMS",
        "CMS Platform",
        "Clinic Management System",
        "CMS Care Management System"
    };

    private static readonly HashSet<string> LogoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png",
        ".jpg",
        ".jpeg",
        ".webp"
    };

    private static readonly HashSet<string> FaviconExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png",
        ".jpg",
        ".jpeg",
        ".webp",
        ".ico"
    };

    public static bool IsLegacyDefaultAppName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return true;

        return LegacyDefaultNames.Contains(value.Trim());
    }

    public static string ResolvePublicAppName(string? configuredName)
    {
        if (IsLegacyDefaultAppName(configuredName))
            return DefaultApplicationName;

        return configuredName!.Trim();
    }

    public static async Task<string> ResolveAppNameAsync(
        AppDbContext? context,
        CancellationToken cancellationToken = default)
    {
        if (context == null)
            return DefaultApplicationName;

        var configured = await context.Settings
            .AsNoTracking()
            .Select(s => s.ApplicationName)
            .FirstOrDefaultAsync(cancellationToken);

        return ResolvePublicAppName(configured);
    }

    public static async Task EnsureDefaultBrandingAsync(
        AppDbContext context,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var setting = await context.Settings.FirstOrDefaultAsync(cancellationToken);
        if (setting == null)
        {
            context.Settings.Add(new Setting
            {
                ApplicationName = DefaultApplicationName,
                Timezone = "Asia/Kolkata",
                Currency = "INR",
                GeneralStatus = "Active",
                UpdatedAt = DateTime.UtcNow
            });

            await context.SaveChangesAsync(cancellationToken);
            logger?.LogInformation("Seeded default {AppName} application setting.", DefaultApplicationName);
            return;
        }

        if (IsLegacyDefaultAppName(setting.ApplicationName))
        {
            setting.ApplicationName = DefaultApplicationName;
            setting.UpdatedAt = DateTime.UtcNow;
            await context.SaveChangesAsync(cancellationToken);
            logger?.LogInformation("Migrated legacy default application name to {AppName}.", DefaultApplicationName);
        }
    }

    public static BrandingSettingsPayload BuildDefaultBrandingTemplate(string? appName = null)
    {
        return new BrandingSettingsPayload
        {
            AppName = ResolvePublicAppName(appName),
            AppFullName = "{{appName}} Care Management System",
            AppTagline = "Care Management System",
            BrowserTitle = "{{appName}}",
            LogoUrl = "",
            FaviconUrl = "",
            FooterBrandName = "{{appName}} Care Management System",
            CopyrightText = "© {{year}} {{appName}}. All rights reserved.",

            HeaderBrandName = "{{appName}}",
            HeaderTagline = "",
            HeroBadgeText = "CONNECTED CARE OPERATIONS",
            HeroHeading = "One Workspace, From Booking to Billing.",
            HeroDescription = "Bring administration, reception, doctors, nurses, laboratory staff, pharmacists, and patients together throughout every visit.",
            StaffPortalButtonText = "Access Staff Portal",
            PatientRegisterButtonText = "Register New Patient",
            DashboardPreviewBrandName = "{{appName}}",
            FeaturesSectionHeading = "Keep Operations in View",
            FeaturesSectionDescription = "Administrators manage branches and staff, review patient appointments, and use billing and revenue reports to follow daily operations.",
            ModulesSectionHeading = "A Workspace for Each Role",
            ModulesSectionDescription = "Follow the work handled by each role. Available screens and actions depend on account permissions and setup.",
            RolesSectionHeading = "Dedicated Role Portals",
            RolesSectionDescription = "Role-based workflows for doctors, receptionists, nurses, lab technicians, pharmacists, and administrators on {{appName}}.",
            FooterHeading = "Appointments | Consultations | Lab | Pharmacy | Billing",
            FooterDescription = "Connected clinical operations powered by {{appName}}.",

            LoginHeading = "{{appName}} Login",
            LoginWelcomeMessage = "Welcome back to {{appName}}",
            LoginButtonText = "Login",
            LoginRegistrationButtonText = "Create Account",
            LoginSecurityMessage = "Your data is secure with us",
            LoginFooterText = "Version 1.0.0",

            RegisterHeading = "Patient Registration",
            RegisterWelcomeMessage = "Register with {{appName}} to book appointments and access your records.",
            ForgotPasswordHeading = "Forgot Password",
            ResetPasswordHeading = "Reset Password",
            PatientPortalBranding = "{{appName}} Patient Portal",
            DashboardBranding = "{{appName}}"
        };
    }

    public static BrandingSettingsPayload ParseStoredBranding(Setting? setting)
    {
        var appName = ResolvePublicAppName(setting?.ApplicationName);
        var template = BuildDefaultBrandingTemplate(appName);

        if (setting == null || string.IsNullOrWhiteSpace(setting.BrandingConfigJson))
            return template;

        try
        {
            var stored = JsonSerializer.Deserialize<BrandingSettingsPayload>(setting.BrandingConfigJson, JsonOptions);
            if (stored == null)
                return template;

            MergeStoredTemplate(template, stored);
        }
        catch
        {
            // Keep default templates if legacy/malformed JSON is encountered.
        }

        template.AppName = appName;
        return template;
    }

    public static BrandingSettingsPayload? NormalizeIncomingBranding(
        BrandingSettingsPayload? incoming,
        string fallbackAppName,
        out string? validationError)
    {
        validationError = null;
        if (incoming == null)
        {
            validationError = "Branding settings payload is required.";
            return null;
        }

        var context = new ValidationContext(incoming);
        var results = new List<ValidationResult>();
        if (!Validator.TryValidateObject(incoming, context, results, validateAllProperties: true))
        {
            validationError = results.FirstOrDefault()?.ErrorMessage ?? "Invalid branding settings.";
            return null;
        }

        if (!TrySanitizeAssetUrl(incoming.LogoUrl, out var safeLogoUrl, out var logoError))
        {
            validationError = logoError;
            return null;
        }

        if (!TrySanitizeAssetUrl(incoming.FaviconUrl, out var safeFaviconUrl, out var faviconError))
        {
            validationError = faviconError;
            return null;
        }

        var defaults = BuildDefaultBrandingTemplate(
            string.IsNullOrWhiteSpace(incoming.AppName) ? fallbackAppName : incoming.AppName);

        var normalized = new BrandingSettingsPayload
        {
            AppName = string.IsNullOrWhiteSpace(incoming.AppName)
                ? ResolvePublicAppName(fallbackAppName)
                : ResolvePublicAppName(incoming.AppName),
            AppFullName = PickRequiredText(incoming.AppFullName, defaults.AppFullName!),
            AppTagline = PickOptionalText(incoming.AppTagline, defaults.AppTagline!),
            BrowserTitle = PickRequiredText(incoming.BrowserTitle, defaults.BrowserTitle!),
            LogoUrl = safeLogoUrl,
            FaviconUrl = safeFaviconUrl,
            FooterBrandName = PickRequiredText(incoming.FooterBrandName, defaults.FooterBrandName!),
            CopyrightText = PickOptionalText(incoming.CopyrightText, defaults.CopyrightText!),

            HeaderBrandName = PickRequiredText(incoming.HeaderBrandName, defaults.HeaderBrandName!),
            HeaderTagline = PickOptionalText(incoming.HeaderTagline, defaults.HeaderTagline!),
            HeroBadgeText = PickOptionalText(incoming.HeroBadgeText, defaults.HeroBadgeText!),
            HeroHeading = PickRequiredText(incoming.HeroHeading, defaults.HeroHeading!),
            HeroDescription = PickRequiredText(incoming.HeroDescription, defaults.HeroDescription!),
            StaffPortalButtonText = PickRequiredText(incoming.StaffPortalButtonText, defaults.StaffPortalButtonText!),
            PatientRegisterButtonText = PickRequiredText(incoming.PatientRegisterButtonText, defaults.PatientRegisterButtonText!),
            DashboardPreviewBrandName = PickRequiredText(incoming.DashboardPreviewBrandName, defaults.DashboardPreviewBrandName!),
            FeaturesSectionHeading = PickRequiredText(incoming.FeaturesSectionHeading, defaults.FeaturesSectionHeading!),
            FeaturesSectionDescription = PickRequiredText(incoming.FeaturesSectionDescription, defaults.FeaturesSectionDescription!),
            ModulesSectionHeading = PickRequiredText(incoming.ModulesSectionHeading, defaults.ModulesSectionHeading!),
            ModulesSectionDescription = PickRequiredText(incoming.ModulesSectionDescription, defaults.ModulesSectionDescription!),
            RolesSectionHeading = PickRequiredText(incoming.RolesSectionHeading, defaults.RolesSectionHeading!),
            RolesSectionDescription = PickRequiredText(incoming.RolesSectionDescription, defaults.RolesSectionDescription!),
            FooterHeading = PickRequiredText(incoming.FooterHeading, defaults.FooterHeading!),
            FooterDescription = PickRequiredText(incoming.FooterDescription, defaults.FooterDescription!),

            LoginHeading = PickRequiredText(incoming.LoginHeading, defaults.LoginHeading!),
            LoginWelcomeMessage = PickRequiredText(incoming.LoginWelcomeMessage, defaults.LoginWelcomeMessage!),
            LoginButtonText = PickRequiredText(incoming.LoginButtonText, defaults.LoginButtonText!),
            LoginRegistrationButtonText = PickOptionalText(incoming.LoginRegistrationButtonText, defaults.LoginRegistrationButtonText!),
            LoginSecurityMessage = PickOptionalText(incoming.LoginSecurityMessage, defaults.LoginSecurityMessage!),
            LoginFooterText = PickOptionalText(incoming.LoginFooterText, defaults.LoginFooterText!),

            RegisterHeading = PickRequiredText(incoming.RegisterHeading, defaults.RegisterHeading!),
            RegisterWelcomeMessage = PickOptionalText(incoming.RegisterWelcomeMessage, defaults.RegisterWelcomeMessage!),
            ForgotPasswordHeading = PickRequiredText(incoming.ForgotPasswordHeading, defaults.ForgotPasswordHeading!),
            ResetPasswordHeading = PickRequiredText(incoming.ResetPasswordHeading, defaults.ResetPasswordHeading!),
            PatientPortalBranding = PickRequiredText(incoming.PatientPortalBranding, defaults.PatientPortalBranding!),
            DashboardBranding = PickRequiredText(incoming.DashboardBranding, defaults.DashboardBranding!)
        };

        return normalized;
    }

    public static string SerializeBranding(BrandingSettingsPayload template)
    {
        // Keep Settings.ApplicationName as single source of truth; do not duplicate AppName in JSON.
        var toStore = new BrandingSettingsPayload
        {
            AppName = null,
            AppFullName = template.AppFullName,
            AppTagline = template.AppTagline,
            BrowserTitle = template.BrowserTitle,
            LogoUrl = template.LogoUrl,
            FaviconUrl = template.FaviconUrl,
            FooterBrandName = template.FooterBrandName,
            CopyrightText = template.CopyrightText,

            HeaderBrandName = template.HeaderBrandName,
            HeaderTagline = template.HeaderTagline,
            HeroBadgeText = template.HeroBadgeText,
            HeroHeading = template.HeroHeading,
            HeroDescription = template.HeroDescription,
            StaffPortalButtonText = template.StaffPortalButtonText,
            PatientRegisterButtonText = template.PatientRegisterButtonText,
            DashboardPreviewBrandName = template.DashboardPreviewBrandName,
            FeaturesSectionHeading = template.FeaturesSectionHeading,
            FeaturesSectionDescription = template.FeaturesSectionDescription,
            ModulesSectionHeading = template.ModulesSectionHeading,
            ModulesSectionDescription = template.ModulesSectionDescription,
            RolesSectionHeading = template.RolesSectionHeading,
            RolesSectionDescription = template.RolesSectionDescription,
            FooterHeading = template.FooterHeading,
            FooterDescription = template.FooterDescription,

            LoginHeading = template.LoginHeading,
            LoginWelcomeMessage = template.LoginWelcomeMessage,
            LoginButtonText = template.LoginButtonText,
            LoginRegistrationButtonText = template.LoginRegistrationButtonText,
            LoginSecurityMessage = template.LoginSecurityMessage,
            LoginFooterText = template.LoginFooterText,

            RegisterHeading = template.RegisterHeading,
            RegisterWelcomeMessage = template.RegisterWelcomeMessage,
            ForgotPasswordHeading = template.ForgotPasswordHeading,
            ResetPasswordHeading = template.ResetPasswordHeading,
            PatientPortalBranding = template.PatientPortalBranding,
            DashboardBranding = template.DashboardBranding
        };

        return JsonSerializer.Serialize(toStore, JsonOptions);
    }

    public static string ResolvePlaceholders(string? template, string appName)
    {
        if (string.IsNullOrEmpty(template))
            return string.Empty;

        var brand = ResolvePublicAppName(appName);
        var year = DateTime.UtcNow.Year.ToString(CultureInfo.InvariantCulture);

        var resolved = AppNameTokenRegex.Replace(template, brand);
        resolved = YearTokenRegex.Replace(resolved, year);
        return resolved;
    }

    public static BrandingSettingsPayload ResolveBrandingPayload(BrandingSettingsPayload template)
    {
        var appName = ResolvePublicAppName(template.AppName);
        return new BrandingSettingsPayload
        {
            AppName = appName,
            AppFullName = ResolvePlaceholders(template.AppFullName, appName),
            AppTagline = ResolvePlaceholders(template.AppTagline, appName),
            BrowserTitle = ResolvePlaceholders(template.BrowserTitle, appName),
            LogoUrl = template.LogoUrl ?? "",
            FaviconUrl = template.FaviconUrl ?? "",
            FooterBrandName = ResolvePlaceholders(template.FooterBrandName, appName),
            CopyrightText = ResolvePlaceholders(template.CopyrightText, appName),

            HeaderBrandName = ResolvePlaceholders(template.HeaderBrandName, appName),
            HeaderTagline = ResolvePlaceholders(template.HeaderTagline, appName),
            HeroBadgeText = ResolvePlaceholders(template.HeroBadgeText, appName),
            HeroHeading = ResolvePlaceholders(template.HeroHeading, appName),
            HeroDescription = ResolvePlaceholders(template.HeroDescription, appName),
            StaffPortalButtonText = ResolvePlaceholders(template.StaffPortalButtonText, appName),
            PatientRegisterButtonText = ResolvePlaceholders(template.PatientRegisterButtonText, appName),
            DashboardPreviewBrandName = ResolvePlaceholders(template.DashboardPreviewBrandName, appName),
            FeaturesSectionHeading = ResolvePlaceholders(template.FeaturesSectionHeading, appName),
            FeaturesSectionDescription = ResolvePlaceholders(template.FeaturesSectionDescription, appName),
            ModulesSectionHeading = ResolvePlaceholders(template.ModulesSectionHeading, appName),
            ModulesSectionDescription = ResolvePlaceholders(template.ModulesSectionDescription, appName),
            RolesSectionHeading = ResolvePlaceholders(template.RolesSectionHeading, appName),
            RolesSectionDescription = ResolvePlaceholders(template.RolesSectionDescription, appName),
            FooterHeading = ResolvePlaceholders(template.FooterHeading, appName),
            FooterDescription = ResolvePlaceholders(template.FooterDescription, appName),

            LoginHeading = ResolvePlaceholders(template.LoginHeading, appName),
            LoginWelcomeMessage = ResolvePlaceholders(template.LoginWelcomeMessage, appName),
            LoginButtonText = ResolvePlaceholders(template.LoginButtonText, appName),
            LoginRegistrationButtonText = ResolvePlaceholders(template.LoginRegistrationButtonText, appName),
            LoginSecurityMessage = ResolvePlaceholders(template.LoginSecurityMessage, appName),
            LoginFooterText = ResolvePlaceholders(template.LoginFooterText, appName),

            RegisterHeading = ResolvePlaceholders(template.RegisterHeading, appName),
            RegisterWelcomeMessage = ResolvePlaceholders(template.RegisterWelcomeMessage, appName),
            ForgotPasswordHeading = ResolvePlaceholders(template.ForgotPasswordHeading, appName),
            ResetPasswordHeading = ResolvePlaceholders(template.ResetPasswordHeading, appName),
            PatientPortalBranding = ResolvePlaceholders(template.PatientPortalBranding, appName),
            DashboardBranding = ResolvePlaceholders(template.DashboardBranding, appName)
        };
    }

    public static object BuildPublicBranding(Setting? setting)
    {
        var template = ParseStoredBranding(setting);
        var resolved = ResolveBrandingPayload(template);

        return new
        {
            appName = resolved.AppName,
            appFullName = resolved.AppFullName,
            appTagline = resolved.AppTagline,
            browserTitle = resolved.BrowserTitle,
            logoUrl = resolved.LogoUrl,
            faviconUrl = resolved.FaviconUrl,
            footerBrandName = resolved.FooterBrandName,
            copyrightText = resolved.CopyrightText,

            headerBrandName = resolved.HeaderBrandName,
            headerTagline = resolved.HeaderTagline,
            heroBadgeText = resolved.HeroBadgeText,
            heroHeading = resolved.HeroHeading,
            heroDescription = resolved.HeroDescription,
            staffPortalButtonText = resolved.StaffPortalButtonText,
            patientRegisterButtonText = resolved.PatientRegisterButtonText,
            dashboardPreviewBrandName = resolved.DashboardPreviewBrandName,
            featuresSectionHeading = resolved.FeaturesSectionHeading,
            featuresSectionDescription = resolved.FeaturesSectionDescription,
            modulesSectionHeading = resolved.ModulesSectionHeading,
            modulesSectionDescription = resolved.ModulesSectionDescription,
            rolesSectionHeading = resolved.RolesSectionHeading,
            rolesSectionDescription = resolved.RolesSectionDescription,
            footerHeading = resolved.FooterHeading,
            footerDescription = resolved.FooterDescription,

            loginHeading = resolved.LoginHeading,
            loginWelcomeMessage = resolved.LoginWelcomeMessage,
            loginButtonText = resolved.LoginButtonText,
            loginRegistrationButtonText = resolved.LoginRegistrationButtonText,
            loginSecurityMessage = resolved.LoginSecurityMessage,
            loginFooterText = resolved.LoginFooterText,

            registerHeading = resolved.RegisterHeading,
            registerWelcomeMessage = resolved.RegisterWelcomeMessage,
            forgotPasswordHeading = resolved.ForgotPasswordHeading,
            resetPasswordHeading = resolved.ResetPasswordHeading,
            patientPortalBranding = resolved.PatientPortalBranding,
            dashboardBranding = resolved.DashboardBranding,

            supportEmail = setting?.SupportEmail,
            supportPhone = setting?.SupportPhone,
            address = setting?.Address,
            updatedAt = setting?.UpdatedAt
        };
    }

    public static object BuildAdminBranding(Setting? setting)
    {
        var template = ParseStoredBranding(setting);
        var resolved = ResolveBrandingPayload(template);
        var defaults = BuildDefaultBrandingTemplate(template.AppName);

        return new
        {
            appName = template.AppName,
            appFullName = template.AppFullName,
            appTagline = template.AppTagline,
            browserTitle = template.BrowserTitle,
            logoUrl = template.LogoUrl,
            faviconUrl = template.FaviconUrl,
            footerBrandName = template.FooterBrandName,
            copyrightText = template.CopyrightText,

            headerBrandName = template.HeaderBrandName,
            headerTagline = template.HeaderTagline,
            heroBadgeText = template.HeroBadgeText,
            heroHeading = template.HeroHeading,
            heroDescription = template.HeroDescription,
            staffPortalButtonText = template.StaffPortalButtonText,
            patientRegisterButtonText = template.PatientRegisterButtonText,
            dashboardPreviewBrandName = template.DashboardPreviewBrandName,
            featuresSectionHeading = template.FeaturesSectionHeading,
            featuresSectionDescription = template.FeaturesSectionDescription,
            modulesSectionHeading = template.ModulesSectionHeading,
            modulesSectionDescription = template.ModulesSectionDescription,
            rolesSectionHeading = template.RolesSectionHeading,
            rolesSectionDescription = template.RolesSectionDescription,
            footerHeading = template.FooterHeading,
            footerDescription = template.FooterDescription,

            loginHeading = template.LoginHeading,
            loginWelcomeMessage = template.LoginWelcomeMessage,
            loginButtonText = template.LoginButtonText,
            loginRegistrationButtonText = template.LoginRegistrationButtonText,
            loginSecurityMessage = template.LoginSecurityMessage,
            loginFooterText = template.LoginFooterText,

            registerHeading = template.RegisterHeading,
            registerWelcomeMessage = template.RegisterWelcomeMessage,
            forgotPasswordHeading = template.ForgotPasswordHeading,
            resetPasswordHeading = template.ResetPasswordHeading,
            patientPortalBranding = template.PatientPortalBranding,
            dashboardBranding = template.DashboardBranding,

            resolved,
            defaults,
            updatedAt = setting?.UpdatedAt
        };
    }

    public static async Task<object> ResolvePublicBrandingAsync(
        AppDbContext? context,
        CancellationToken cancellationToken = default)
    {
        if (context == null)
            return BuildPublicBranding(null);

        var setting = await context.Settings
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);

        return BuildPublicBranding(setting);
    }

    public static bool TrySanitizeAssetUrl(string? raw, out string sanitized, out string? error)
    {
        sanitized = "";
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
            return true;

        var trimmed = raw.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('<') ||
            trimmed.Contains('>') ||
            trimmed.Contains('"') ||
            trimmed.Contains('\'') ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            error = "Branding asset URL contains unsafe characters.";
            return false;
        }

        if (trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            sanitized = trimmed;
            return true;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            sanitized = uri.ToString();
            return true;
        }

        error = "Branding asset URL must be an application relative path or an http/https URL.";
        return false;
    }

    public static bool ValidateUploadedAsset(
        IFormFile? file,
        string? rawAssetType,
        out string normalizedAssetType,
        out string extension,
        out string? error)
    {
        normalizedAssetType = string.Equals(rawAssetType?.Trim(), "favicon", StringComparison.OrdinalIgnoreCase)
            ? "favicon"
            : "logo";
        extension = "";
        error = null;

        if (file == null || file.Length <= 0)
        {
            error = "Please select a valid image file.";
            return false;
        }

        if (file.Length > MaxAssetSizeBytes)
        {
            error = "Image size cannot exceed 2 MB.";
            return false;
        }

        extension = Path.GetExtension(file.FileName ?? string.Empty).ToLowerInvariant();
        var allowed = normalizedAssetType == "favicon" ? FaviconExtensions : LogoExtensions;
        if (!allowed.Contains(extension))
        {
            error = normalizedAssetType == "favicon"
                ? "Favicon must be a PNG, JPG, JPEG, WEBP, or ICO image."
                : "Logo must be a PNG, JPG, JPEG, or WEBP image.";
            return false;
        }

        Span<byte> header = stackalloc byte[12];
        int bytesRead;
        using (var stream = file.OpenReadStream())
        {
            bytesRead = stream.Read(header);
        }

        if (!MatchesImageSignature(extension, header[..bytesRead]))
        {
            error = "Uploaded file content does not match a supported image format.";
            return false;
        }

        return true;
    }

    public static void CleanupSupersededUploadedAsset(string webRootPath, string? previousUrl, string? currentUrl)
    {
        if (string.IsNullOrWhiteSpace(webRootPath) ||
            string.IsNullOrWhiteSpace(previousUrl) ||
            string.Equals(previousUrl, currentUrl, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var normalizedPrev = previousUrl.Trim();
        if (!normalizedPrev.StartsWith(BrandingUploadPrefix, StringComparison.OrdinalIgnoreCase))
            return;

        var brandingDir = Path.GetFullPath(Path.Combine(webRootPath, "uploads", "branding"));
        var fileName = Path.GetFileName(normalizedPrev);
        if (string.IsNullOrWhiteSpace(fileName))
            return;

        var candidate = Path.GetFullPath(Path.Combine(brandingDir, fileName));
        if (!candidate.StartsWith(brandingDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return;

        if (File.Exists(candidate))
        {
            try
            {
                File.Delete(candidate);
            }
            catch
            {
                // Non-fatal cleanup failure.
            }
        }
    }

    private static bool MatchesImageSignature(string extension, ReadOnlySpan<byte> bytes)
    {
        switch (extension)
        {
            case ".png":
                return bytes.Length >= 8 &&
                       bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
                       bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

            case ".jpg":
            case ".jpeg":
                return bytes.Length >= 3 &&
                       bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

            case ".webp":
                return bytes.Length >= 12 &&
                       bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
                       bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50;

            case ".ico":
                return bytes.Length >= 4 &&
                       bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0x01 && bytes[3] == 0x00;

            default:
                return false;
        }
    }

    private static void MergeStoredTemplate(BrandingSettingsPayload target, BrandingSettingsPayload stored)
    {
        if (stored.AppFullName != null) target.AppFullName = PickRequiredText(stored.AppFullName, target.AppFullName!);
        if (stored.AppTagline != null) target.AppTagline = stored.AppTagline.Trim();
        if (stored.BrowserTitle != null) target.BrowserTitle = PickRequiredText(stored.BrowserTitle, target.BrowserTitle!);
        if (stored.LogoUrl != null && TrySanitizeAssetUrl(stored.LogoUrl, out var safeLogo, out _)) target.LogoUrl = safeLogo;
        if (stored.FaviconUrl != null && TrySanitizeAssetUrl(stored.FaviconUrl, out var safeFavicon, out _)) target.FaviconUrl = safeFavicon;
        if (stored.FooterBrandName != null) target.FooterBrandName = PickRequiredText(stored.FooterBrandName, target.FooterBrandName!);
        if (stored.CopyrightText != null) target.CopyrightText = stored.CopyrightText.Trim();

        if (stored.HeaderBrandName != null) target.HeaderBrandName = PickRequiredText(stored.HeaderBrandName, target.HeaderBrandName!);
        if (stored.HeaderTagline != null) target.HeaderTagline = stored.HeaderTagline.Trim();
        if (stored.HeroBadgeText != null) target.HeroBadgeText = stored.HeroBadgeText.Trim();
        if (stored.HeroHeading != null) target.HeroHeading = PickRequiredText(stored.HeroHeading, target.HeroHeading!);
        if (stored.HeroDescription != null) target.HeroDescription = PickRequiredText(stored.HeroDescription, target.HeroDescription!);
        if (stored.StaffPortalButtonText != null) target.StaffPortalButtonText = PickRequiredText(stored.StaffPortalButtonText, target.StaffPortalButtonText!);
        if (stored.PatientRegisterButtonText != null) target.PatientRegisterButtonText = PickRequiredText(stored.PatientRegisterButtonText, target.PatientRegisterButtonText!);
        if (stored.DashboardPreviewBrandName != null) target.DashboardPreviewBrandName = PickRequiredText(stored.DashboardPreviewBrandName, target.DashboardPreviewBrandName!);
        if (stored.FeaturesSectionHeading != null) target.FeaturesSectionHeading = PickRequiredText(stored.FeaturesSectionHeading, target.FeaturesSectionHeading!);
        if (stored.FeaturesSectionDescription != null) target.FeaturesSectionDescription = PickRequiredText(stored.FeaturesSectionDescription, target.FeaturesSectionDescription!);
        if (stored.ModulesSectionHeading != null) target.ModulesSectionHeading = PickRequiredText(stored.ModulesSectionHeading, target.ModulesSectionHeading!);
        if (stored.ModulesSectionDescription != null) target.ModulesSectionDescription = PickRequiredText(stored.ModulesSectionDescription, target.ModulesSectionDescription!);
        if (stored.RolesSectionHeading != null) target.RolesSectionHeading = PickRequiredText(stored.RolesSectionHeading, target.RolesSectionHeading!);
        if (stored.RolesSectionDescription != null) target.RolesSectionDescription = PickRequiredText(stored.RolesSectionDescription, target.RolesSectionDescription!);
        if (stored.FooterHeading != null) target.FooterHeading = PickRequiredText(stored.FooterHeading, target.FooterHeading!);
        if (stored.FooterDescription != null) target.FooterDescription = PickRequiredText(stored.FooterDescription, target.FooterDescription!);

        if (stored.LoginHeading != null) target.LoginHeading = PickRequiredText(stored.LoginHeading, target.LoginHeading!);
        if (stored.LoginWelcomeMessage != null) target.LoginWelcomeMessage = PickRequiredText(stored.LoginWelcomeMessage, target.LoginWelcomeMessage!);
        if (stored.LoginButtonText != null) target.LoginButtonText = PickRequiredText(stored.LoginButtonText, target.LoginButtonText!);
        if (stored.LoginRegistrationButtonText != null) target.LoginRegistrationButtonText = stored.LoginRegistrationButtonText.Trim();
        if (stored.LoginSecurityMessage != null) target.LoginSecurityMessage = stored.LoginSecurityMessage.Trim();
        if (stored.LoginFooterText != null) target.LoginFooterText = stored.LoginFooterText.Trim();

        if (stored.RegisterHeading != null) target.RegisterHeading = PickRequiredText(stored.RegisterHeading, target.RegisterHeading!);
        if (stored.RegisterWelcomeMessage != null) target.RegisterWelcomeMessage = stored.RegisterWelcomeMessage.Trim();
        if (stored.ForgotPasswordHeading != null) target.ForgotPasswordHeading = PickRequiredText(stored.ForgotPasswordHeading, target.ForgotPasswordHeading!);
        if (stored.ResetPasswordHeading != null) target.ResetPasswordHeading = PickRequiredText(stored.ResetPasswordHeading, target.ResetPasswordHeading!);
        if (stored.PatientPortalBranding != null) target.PatientPortalBranding = PickRequiredText(stored.PatientPortalBranding, target.PatientPortalBranding!);
        if (stored.DashboardBranding != null) target.DashboardBranding = PickRequiredText(stored.DashboardBranding, target.DashboardBranding!);
    }

    private static string PickRequiredText(string? candidate, string fallback)
    {
        return string.IsNullOrWhiteSpace(candidate) ? fallback : candidate.Trim();
    }

    private static string PickOptionalText(string? candidate, string fallback)
    {
        return candidate == null ? fallback : candidate.Trim();
    }
}
