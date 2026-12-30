using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Data;
using AuthDemo.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AuthDemo.Helpers;

/// <summary>
/// Centralizes default application branding and safe database resolution.
/// </summary>
public static class AppBrandingHelper
{
    public const string DefaultApplicationName = "Pulseleef";

    private static readonly HashSet<string> LegacyDefaultNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CMS",
        "CMS Platform",
        "Clinic Management System",
        "CMS Care Management System"
    };

    /// <summary>
    /// Returns true when the stored application name matches a legacy default brand name.
    /// </summary>
    public static bool IsLegacyDefaultAppName(string? value)
    {
        return string.IsNullOrWhiteSpace(value) || LegacyDefaultNames.Contains(value.Trim());
    }

    /// <summary>
    /// Resolves the public-facing application name with a safe fallback when unset or legacy.
    /// </summary>
    public static string ResolvePublicAppName(string? configuredAppName)
    {
        if (string.IsNullOrWhiteSpace(configuredAppName) || LegacyDefaultNames.Contains(configuredAppName.Trim()))
        {
            return DefaultApplicationName;
        }

        return configuredAppName.Trim();
    }

    /// <summary>
    /// Reads the configured application name from System Settings without exposing sensitive settings.
    /// </summary>
    public static async Task<string> ResolveAppNameAsync(
        AppDbContext? context,
        CancellationToken cancellationToken = default)
    {
        if (context == null)
        {
            return DefaultApplicationName;
        }

        var setting = await context.Settings
            .AsNoTracking()
            .OrderBy(s => s.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return ResolvePublicAppName(setting?.ApplicationName);
    }

    /// <summary>
    /// Safely upgrades legacy default Settings.ApplicationName entries (or seeds defaults on an empty table)
    /// without altering custom application names or hospital/clinic names.
    /// </summary>
    public static async Task EnsureDefaultBrandingAsync(
        AppDbContext context,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var settings = await context.Settings
            .OrderBy(s => s.Id)
            .ToListAsync(cancellationToken);

        if (settings.Count == 0)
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
            logger?.LogInformation("Seeded default application branding '{AppName}' in Settings.", DefaultApplicationName);
            return;
        }

        var updatedCount = 0;
        var now = DateTime.UtcNow;

        foreach (var setting in settings)
        {
            if (IsLegacyDefaultAppName(setting.ApplicationName))
            {
                setting.ApplicationName = DefaultApplicationName;
                setting.UpdatedAt = now;
                updatedCount++;
            }
        }

        if (updatedCount > 0)
        {
            await context.SaveChangesAsync(cancellationToken);
            logger?.LogInformation(
                "Updated {Count} legacy application branding row(s) to '{AppName}'.",
                updatedCount,
                DefaultApplicationName);
        }
    }
}
