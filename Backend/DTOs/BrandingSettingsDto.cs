using System.ComponentModel.DataAnnotations;

namespace AuthDemo.DTOs;

public sealed class BrandingSettingsPayload
{
    [MaxLength(120)]
    public string? AppName { get; set; }

    [MaxLength(200)]
    public string? AppFullName { get; set; }

    [MaxLength(160)]
    public string? AppTagline { get; set; }

    [MaxLength(160)]
    public string? BrowserTitle { get; set; }

    [MaxLength(500)]
    public string? LogoUrl { get; set; }

    [MaxLength(500)]
    public string? FaviconUrl { get; set; }

    [MaxLength(200)]
    public string? FooterBrandName { get; set; }

    [MaxLength(240)]
    public string? CopyrightText { get; set; }

    // Landing Page Settings
    [MaxLength(120)]
    public string? HeaderBrandName { get; set; }

    [MaxLength(160)]
    public string? HeaderTagline { get; set; }

    [MaxLength(160)]
    public string? HeroBadgeText { get; set; }

    [MaxLength(240)]
    public string? HeroHeading { get; set; }

    [MaxLength(600)]
    public string? HeroDescription { get; set; }

    [MaxLength(100)]
    public string? StaffPortalButtonText { get; set; }

    [MaxLength(100)]
    public string? PatientRegisterButtonText { get; set; }

    [MaxLength(120)]
    public string? DashboardPreviewBrandName { get; set; }

    [MaxLength(200)]
    public string? FeaturesSectionHeading { get; set; }

    [MaxLength(500)]
    public string? FeaturesSectionDescription { get; set; }

    [MaxLength(200)]
    public string? ModulesSectionHeading { get; set; }

    [MaxLength(500)]
    public string? ModulesSectionDescription { get; set; }

    [MaxLength(200)]
    public string? RolesSectionHeading { get; set; }

    [MaxLength(500)]
    public string? RolesSectionDescription { get; set; }

    [MaxLength(200)]
    public string? FooterHeading { get; set; }

    [MaxLength(500)]
    public string? FooterDescription { get; set; }

    // Login Page Settings
    [MaxLength(160)]
    public string? LoginHeading { get; set; }

    [MaxLength(240)]
    public string? LoginWelcomeMessage { get; set; }

    [MaxLength(100)]
    public string? LoginButtonText { get; set; }

    [MaxLength(100)]
    public string? LoginRegistrationButtonText { get; set; }

    [MaxLength(200)]
    public string? LoginSecurityMessage { get; set; }

    [MaxLength(160)]
    public string? LoginFooterText { get; set; }

    // Additional Page Settings
    [MaxLength(160)]
    public string? RegisterHeading { get; set; }

    [MaxLength(240)]
    public string? RegisterWelcomeMessage { get; set; }

    [MaxLength(160)]
    public string? ForgotPasswordHeading { get; set; }

    [MaxLength(160)]
    public string? ResetPasswordHeading { get; set; }

    [MaxLength(160)]
    public string? PatientPortalBranding { get; set; }

    [MaxLength(160)]
    public string? DashboardBranding { get; set; }
}
