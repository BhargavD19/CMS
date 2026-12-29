using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using MySqlConnector;

namespace AuthDemo.Services;

/// <summary>
/// Fails fast at startup if required environment configuration is missing,
/// contains unreplaced template placeholders, or mixes Sandbox/Development
/// payment settings into Production.
/// </summary>
public static class StartupConfigurationValidator
{
    private static readonly string[] PlaceholderTokens =
    {
        "SET_IN_ENV",
        "replace_with_"
    };

    public static void Validate(
        IConfiguration configuration,
        IHostEnvironment environment,
        IReadOnlyCollection<string> allowedOrigins)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(allowedOrigins);

        ValidateConnectionString(configuration);
        ValidateJwtKey(configuration);
        ValidateSmtpPlaceholders(configuration);
        ValidatePaymentSettings(configuration, environment, allowedOrigins);
        ValidateWorkerSettings(configuration);
    }

    private static void ValidateConnectionString(IConfiguration configuration)
    {
        var connStr = configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connStr))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection must be configured.");
        }

        if (ContainsPlaceholder(connStr))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection contains an unreplaced placeholder value. " +
                "Configure valid MySQL credentials in .env or appsettings.Development.json.");
        }

        MySqlConnectionStringBuilder builder;
        try
        {
            builder = new MySqlConnectionStringBuilder(connStr);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection is not a valid MySQL connection string.", ex);
        }

        if (string.IsNullOrWhiteSpace(builder.Server) || string.IsNullOrWhiteSpace(builder.Database))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection must specify both Server and Database.");
        }
    }

    private static void ValidateJwtKey(IConfiguration configuration)
    {
        var jwtKey = configuration["Jwt:Key"];
        if (string.IsNullOrWhiteSpace(jwtKey) ||
            Encoding.UTF8.GetByteCount(jwtKey) < 32)
        {
            throw new InvalidOperationException(
                "Jwt:Key must contain at least 32 UTF-8 bytes.");
        }

        if (ContainsPlaceholder(jwtKey))
        {
            throw new InvalidOperationException(
                "Jwt:Key contains an unreplaced placeholder value. Set a strong random key of at least 32 bytes.");
        }
    }

    private static void ValidateSmtpPlaceholders(IConfiguration configuration)
    {
        var keys = new[]
        {
            "EmailSettings:Email",
            "EmailSettings:Password",
            "Smtp:Username",
            "Smtp:Password"
        };

        foreach (var key in keys)
        {
            var value = configuration[key];
            if (!string.IsNullOrWhiteSpace(value) && ContainsPlaceholder(value))
            {
                throw new InvalidOperationException(
                    $"Configuration key '{key}' contains an unreplaced placeholder value.");
            }
        }
    }

    private static void ValidatePaymentSettings(
        IConfiguration configuration,
        IHostEnvironment environment,
        IReadOnlyCollection<string> allowedOrigins)
    {
        var sandboxServer = configuration["Payments:SandboxIsolation:Server"]?.Trim();
        var sandboxDatabase = configuration["Payments:SandboxIsolation:Database"]?.Trim();
        var hasServer = !string.IsNullOrWhiteSpace(sandboxServer);
        var hasDatabase = !string.IsNullOrWhiteSpace(sandboxDatabase);

        if (hasServer != hasDatabase)
        {
            throw new InvalidOperationException(
                "Partial Payments:SandboxIsolation configuration is invalid. Specify both Server and Database or omit both.");
        }

        if (!environment.IsDevelopment())
        {
            if (hasServer)
            {
                throw new InvalidOperationException(
                    "Payments:SandboxIsolation cannot be configured outside Development.");
            }

            if (configuration.GetValue<bool>(PaymentModePolicy.AllowLiveInDevelopmentKey))
            {
                throw new InvalidOperationException(
                    "Payments:AllowLiveInDevelopment cannot be enabled outside Development.");
            }

            ValidateNotTestMode(configuration["Payments:Cashfree:WebhookMode"], "Payments:Cashfree:WebhookMode");
            ValidateNotTestMode(configuration["Payments:CmsOwner:WebhookMode"], "Payments:CmsOwner:WebhookMode");

            if (allowedOrigins.Count == 0)
            {
                throw new InvalidOperationException(
                    "At least one valid CORS origin must be configured outside Development.");
            }

            var adminLoginUrl = configuration["App:AdminLoginUrl"]?.Trim();
            if (!string.IsNullOrWhiteSpace(adminLoginUrl) &&
                (!Uri.TryCreate(adminLoginUrl, UriKind.Absolute, out var loginUri) ||
                 (loginUri.Scheme != Uri.UriSchemeHttp && loginUri.Scheme != Uri.UriSchemeHttps)))
            {
                throw new InvalidOperationException(
                    "App:AdminLoginUrl must be an absolute HTTP or HTTPS URL when configured.");
            }

            ValidateHttpsUrl(configuration["Payments:Cashfree:WebhookUrl"], "Payments:Cashfree:WebhookUrl");
            ValidateHttpsTemplate(configuration["Payments:CmsOwner:WebhookUrlTemplate"], "Payments:CmsOwner:WebhookUrlTemplate");
            ValidateHttpsTemplate(configuration["Payments:CmsOwner:ReturnUrlTemplate"], "Payments:CmsOwner:ReturnUrlTemplate");
            ValidateHttpsTemplate(configuration["Payments:Hospital:WebhookUrlTemplate"], "Payments:Hospital:WebhookUrlTemplate");
            ValidateHttpsTemplate(configuration["Payments:Hospital:ReturnUrlTemplate"], "Payments:Hospital:ReturnUrlTemplate");
        }
    }

    private static void ValidateWorkerSettings(IConfiguration configuration)
    {
        if (configuration.GetValue<bool>("HospitalReconciliationWorker:Enabled"))
        {
            var intervalSeconds = configuration.GetValue<int?>("HospitalReconciliationWorker:IntervalSeconds");
            if (intervalSeconds.HasValue && intervalSeconds.Value <= 0)
            {
                throw new InvalidOperationException(
                    "HospitalReconciliationWorker:IntervalSeconds must be positive when configured.");
            }

            var intervalMinutes = configuration.GetValue<int?>("HospitalReconciliationWorker:IntervalMinutes");
            if (intervalMinutes.HasValue && intervalMinutes.Value <= 0)
            {
                throw new InvalidOperationException(
                    "HospitalReconciliationWorker:IntervalMinutes must be positive when configured.");
            }

            var batchSize = configuration.GetValue<int?>("HospitalReconciliationWorker:BatchSize");
            if (batchSize.HasValue && batchSize.Value <= 0)
            {
                throw new InvalidOperationException(
                    "HospitalReconciliationWorker:BatchSize must be positive when configured.");
            }
        }

        var maxAttempts = configuration.GetValue<int?>("HospitalPaymentRecovery:MaximumAttempts");
        if (maxAttempts.HasValue && maxAttempts.Value <= 0)
        {
            throw new InvalidOperationException(
                "HospitalPaymentRecovery:MaximumAttempts must be positive when configured.");
        }
    }

    private static void ValidateNotTestMode(string? mode, string key)
    {
        if (string.Equals(mode?.Trim(), PaymentModePolicy.TestMode, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{key} cannot be set to 'Test' outside Development.");
        }
    }

    private static void ValidateHttpsUrl(string? value, string key)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{key} must be a valid HTTPS URL in Production.");
        }
    }

    private static void ValidateHttpsTemplate(string? template, string key)
    {
        var trimmed = template?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return;

        var sample = trimmed
            .Replace("{mode}", "Live", StringComparison.OrdinalIgnoreCase)
            .Replace("{order_id}", "sample_order", StringComparison.OrdinalIgnoreCase);

        ValidateHttpsUrl(sample, key);
    }

    private static bool ContainsPlaceholder(string value)
    {
        foreach (var token in PlaceholderTokens)
        {
            if (value.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
