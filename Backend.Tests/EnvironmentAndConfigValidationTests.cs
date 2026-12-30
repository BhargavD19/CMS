using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Controllers;
using AuthDemo.Data;
using AuthDemo.Helpers;
using AuthDemo.Models;
using AuthDemo.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using MySqlConnector;
using Xunit;

namespace AuthDemo.Tests;

public sealed class EnvironmentAndConfigValidationTests
{
    private static string BackendDir => Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Backend"));

    [Fact]
    public void AppsettingsPrecedence_LocalDefaultAndProduction_MatchExpectedWorkerTable()
    {
        var baseJson = Path.Combine(BackendDir, "appsettings.json");
        var prodJson = Path.Combine(BackendDir, "appsettings.Production.json");
        Assert.True(File.Exists(baseJson));
        Assert.True(File.Exists(prodJson));

        var devConfig = new ConfigurationBuilder()
            .AddJsonFile(baseJson, optional: false)
            .Build();

        Assert.False(devConfig.GetValue<bool>("HospitalReconciliationWorker:Enabled"));
        Assert.Equal(5, devConfig.GetValue<int>("HospitalReconciliationWorker:IntervalMinutes"));
        Assert.False(devConfig.GetValue<bool>("HospitalReconciliationWorker:PaymentLinkRecoveryEnabled"));
        Assert.False(devConfig.GetValue<bool>("HospitalReconciliationWorker:CancellationRecoveryEnabled"));
        Assert.False(devConfig.GetValue<bool>("HospitalPaymentRecovery:AutomaticAllocationEnabled"));
        Assert.False(devConfig.GetValue<bool>("Payments:CmsWebhookRetry:Enabled"));
        Assert.False(devConfig.GetValue<bool>("Payments:AllowLiveInDevelopment"));
        Assert.Equal("http://localhost:3000/login", devConfig["App:AdminLoginUrl"]);

        var prodConfig = new ConfigurationBuilder()
            .AddJsonFile(baseJson, optional: false)
            .AddJsonFile(prodJson, optional: false)
            .Build();

        Assert.True(prodConfig.GetValue<bool>("HospitalReconciliationWorker:Enabled"));
        Assert.Equal(5, prodConfig.GetValue<int>("HospitalReconciliationWorker:IntervalMinutes"));
        Assert.True(prodConfig.GetValue<bool>("HospitalReconciliationWorker:PaymentLinkRecoveryEnabled"));
        Assert.True(prodConfig.GetValue<bool>("HospitalReconciliationWorker:CancellationRecoveryEnabled"));
        Assert.True(prodConfig.GetValue<bool>("HospitalPaymentRecovery:AutomaticAllocationEnabled"));
        Assert.True(prodConfig.GetValue<bool>("Payments:CmsWebhookRetry:Enabled"));
        Assert.True(prodConfig.GetValue<bool>("Payments:AppointmentCashfree:Enabled"));
        Assert.Equal("Live", prodConfig["Payments:Cashfree:WebhookMode"]);
        Assert.Equal("Live", prodConfig["Payments:CmsOwner:WebhookMode"]);
        Assert.Equal("https://pulseleef.com/login", prodConfig["App:AdminLoginUrl"]);
    }

    [Fact]
    public void PaymentModePolicy_DevelopmentWithoutSandboxIsolation_FailsClosedForBothTestAndLive()
    {
        using var conn = new MySqlConnection("Server=localhost;Port=3306;Database=cmsdb;User ID=test;Password=test;");
        Assert.Equal("localhost", conn.DataSource);
        Assert.Equal("cmsdb", conn.Database);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Payments:AllowLiveInDevelopment"] = "true"
            })
            .Build();

        var devEnv = new TestHostEnvironment(Environments.Development);
        Assert.False(PaymentModePolicy.IsFinancialEnvironmentAllowed(config, conn, PaymentModePolicy.TestMode, devEnv));
        Assert.False(PaymentModePolicy.IsFinancialEnvironmentAllowed(config, conn, PaymentModePolicy.LiveMode, devEnv));
        Assert.False(PaymentModePolicy.IsFinancialEnvironmentConfigured(config, PaymentModePolicy.TestMode, devEnv));
        Assert.False(PaymentModePolicy.IsFinancialEnvironmentConfigured(config, PaymentModePolicy.LiveMode, devEnv));
    }

    [Fact]
    public void PaymentModePolicy_DevelopmentWithMatchingSandboxIsolation_PermitsTestAndBlocksLiveByDefault()
    {
        using var conn = new MySqlConnection("Server=localhost;Port=3306;Database=cmsdb;User ID=test;Password=test;");
        var devEnv = new TestHostEnvironment(Environments.Development);

        var sandboxOnly = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Payments:SandboxIsolation:Server"] = "localhost",
                ["Payments:SandboxIsolation:Database"] = "cmsdb",
                ["Payments:AllowLiveInDevelopment"] = "false"
            })
            .Build();

        Assert.True(PaymentModePolicy.IsFinancialEnvironmentAllowed(sandboxOnly, conn, PaymentModePolicy.TestMode, devEnv));
        Assert.False(PaymentModePolicy.IsFinancialEnvironmentAllowed(sandboxOnly, conn, PaymentModePolicy.LiveMode, devEnv));

        using var wrongDbConn = new MySqlConnection("Server=prod-db.internal;Port=3306;Database=cmsdb;User ID=test;Password=test;");
        Assert.False(PaymentModePolicy.IsFinancialEnvironmentAllowed(sandboxOnly, wrongDbConn, PaymentModePolicy.TestMode, devEnv));
        Assert.False(PaymentModePolicy.IsFinancialEnvironmentAllowed(sandboxOnly, wrongDbConn, PaymentModePolicy.LiveMode, devEnv));

        var prodEnv = new TestHostEnvironment(Environments.Production);
        var prodConfig = new ConfigurationBuilder().Build();
        Assert.False(PaymentModePolicy.IsFinancialEnvironmentAllowed(prodConfig, conn, PaymentModePolicy.TestMode, prodEnv));
        Assert.True(PaymentModePolicy.IsFinancialEnvironmentAllowed(prodConfig, conn, PaymentModePolicy.LiveMode, prodEnv));
    }

    [Fact]
    public void StartupConfigurationValidator_EnforcesSafeDevelopmentAndProductionInvariants()
    {
        var baseJson = Path.Combine(BackendDir, "appsettings.json");
        var prodJson = Path.Combine(BackendDir, "appsettings.Production.json");
        var prodEnv = new TestHostEnvironment(Environments.Production);
        var devEnv = new TestHostEnvironment(Environments.Development);
        var validOrigins = new[] { "https://pulseleef.com", "https://www.pulseleef.com" };

        // 1. Valid production config passes
        var validProdConfig = new ConfigurationBuilder()
            .AddJsonFile(baseJson, optional: false)
            .AddJsonFile(prodJson, optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Server=host.docker.internal;Port=3306;Database=cmsdb;User ID=cmsdbuser;Password=StrongUnitTestPassword!1;",
                ["Jwt:Key"] = "unit-test-jwt-signing-key-with-at-least-32-bytes"
            })
            .Build();
        StartupConfigurationValidator.Validate(validProdConfig, prodEnv, validOrigins);

        // 2. Placeholder DB password fails fast
        var placeholderDbConfig = new ConfigurationBuilder()
            .AddJsonFile(baseJson, optional: false)
            .AddJsonFile(prodJson, optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "unit-test-jwt-signing-key-with-at-least-32-bytes"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            StartupConfigurationValidator.Validate(placeholderDbConfig, prodEnv, validOrigins));

        // 3. SandboxIsolation in Production fails fast
        var sandboxInProd = new ConfigurationBuilder()
            .AddJsonFile(baseJson, optional: false)
            .AddJsonFile(prodJson, optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Server=localhost;Port=3306;Database=cmsdb;User ID=u;Password=StrongUnitTestPassword!1;",
                ["Jwt:Key"] = "unit-test-jwt-signing-key-with-at-least-32-bytes",
                ["Payments:SandboxIsolation:Server"] = "localhost",
                ["Payments:SandboxIsolation:Database"] = "cmsdb"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            StartupConfigurationValidator.Validate(sandboxInProd, prodEnv, validOrigins));

        // 4. Test webhook mode in Production fails fast
        var testWebhookInProd = new ConfigurationBuilder()
            .AddJsonFile(baseJson, optional: false)
            .AddJsonFile(prodJson, optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Server=localhost;Port=3306;Database=cmsdb;User ID=u;Password=StrongUnitTestPassword!1;",
                ["Jwt:Key"] = "unit-test-jwt-signing-key-with-at-least-32-bytes",
                ["Payments:Cashfree:WebhookMode"] = "Test"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            StartupConfigurationValidator.Validate(testWebhookInProd, prodEnv, validOrigins));

        // 5. Partial SandboxIsolation fails fast in Development too
        var partialSandboxDev = new ConfigurationBuilder()
            .AddJsonFile(baseJson, optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Server=localhost;Port=3306;Database=cmsdb;User ID=u;Password=StrongUnitTestPassword!1;",
                ["Jwt:Key"] = "unit-test-jwt-signing-key-with-at-least-32-bytes",
                ["Payments:SandboxIsolation:Server"] = "localhost"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            StartupConfigurationValidator.Validate(partialSandboxDev, devEnv, new[] { "http://localhost:3000" }));
    }

    [Fact]
    public async Task DisabledBackgroundWorkers_ExitImmediatelyWithoutProcessing()
    {
        using var fixture = new TestCmsFixture("Test", extraConfig: new Dictionary<string, string?>
        {
            ["HospitalReconciliationWorker:Enabled"] = "false",
            ["Payments:CmsWebhookRetry:Enabled"] = "false"
        });

        var worker = new HospitalReconciliationDiscoveryWorker(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.Configuration,
            NullLogger<HospitalReconciliationDiscoveryWorker>.Instance,
            fixture.HostEnvironment);

        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        await worker.StopAsync(CancellationToken.None);

        var webhookWorker = new CmsWebhookRetryBackgroundService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.Configuration,
            NullLogger<CmsWebhookRetryBackgroundService>.Instance,
            fixture.HostEnvironment);

        await webhookWorker.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        await webhookWorker.StopAsync(CancellationToken.None);

        Assert.Empty(fixture.HttpHandler.Requests);
    }

    [Fact]
    public async Task OrderStatusEndpoints_RespectConfiguredEnvironmentForCanResumePayment()
    {
        using var fixture = new TestCmsFixture("Test");
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, "ENV1", 500m, "OP");
        var (_, cred) = fixture.SeedSharedCredentials(db, hosp.Id);

        var order = new HospitalPaymentOrder
        {
            LocalOrderId = Guid.NewGuid().ToString("N"),
            HospitalId = hosp.Id,
            BillingId = bill.Id,
            PatientId = patient.Id,
            BranchId = branch.Id,
            Amount = 500m,
            Currency = "INR",
            Mode = "Test",
            CashfreeCredentialId = cred.Id,
            GatewayOrderId = "cf_ord_resume_1",
            PaymentSessionId = "session_resume_ok_1",
            Status = "Pending",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(20)
        };
        db.HospitalPaymentOrders.Add(order);
        await db.SaveChangesAsync();

        var admin = TestCmsFixture.MakeUser(901, "Admin", hosp.Id, branch.Id);
        var payCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, admin);
        var statusRes = await payCtrl.GetOrderStatus(order.LocalOrderId);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(statusRes));
        Assert.True(TestCmsFixture.JsonBodyOf(statusRes).GetProperty("canResumePayment").GetBoolean());

        var qrCtrl = TestCmsFixture.CreateHospitalPaymentQrsController(scope.ServiceProvider, admin);
        var qrStatusRes = await qrCtrl.GetOrderStatus(order.LocalOrderId, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(qrStatusRes));
        Assert.True(TestCmsFixture.JsonBodyOf(qrStatusRes).GetProperty("canResumePayment").GetBoolean());
    }

    [Fact]
    public void DeploymentArtifacts_EnforceGitIgnoredEnvAndComposeRequiredVariablesWithoutSecrets()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(BackendDir, ".."));
        var gitignorePath = Path.Combine(repoRoot, ".gitignore");
        var composePath = Path.Combine(repoRoot, "docker-compose.yml");
        var envExamplePath = Path.Combine(repoRoot, ".env.example");

        Assert.True(File.Exists(gitignorePath));
        Assert.True(File.Exists(composePath));
        Assert.True(File.Exists(envExamplePath));

        var gitignore = File.ReadAllText(gitignorePath);
        Assert.Contains("**/.env", gitignore);
        Assert.Contains("**/.env.*", gitignore);
        Assert.Contains("!**/.env.example", gitignore);

        var compose = File.ReadAllText(composePath);
        Assert.Contains("${DB_PASSWORD:?Set DB_PASSWORD in .env}", compose);
        Assert.Contains("${JWT_KEY:?Set JWT_KEY in .env}", compose);
        Assert.Contains("DATA_PROTECTION_KEYS_PATH: /var/lib/adminclinic/dataprotection", compose);

        var envExampleLines = File.ReadAllLines(envExamplePath);
        var envExampleMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in envExampleLines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith("#", StringComparison.Ordinal))
                continue;
            var eq = line.IndexOf('=');
            Assert.True(eq > 0, $"Invalid .env.example line: {line}");
            envExampleMap[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }

        Assert.Contains("replace_with_", envExampleMap["DB_PASSWORD"]);
        Assert.Contains("replace_with_", envExampleMap["JWT_KEY"]);
        Assert.Contains("replace_with_", envExampleMap["SMTP_EMAIL"]);
        Assert.Contains("replace_with_", envExampleMap["SMTP_PASSWORD"]);
    }

    [Fact]
    public void JwtHelper_ProductionKeyFromEnvironment_SignsAndValidatesCompatiblyWithJwtBearer()
    {
        var prodJson = Path.Combine(BackendDir, "appsettings.Production.json");
        var baseJson = Path.Combine(BackendDir, "appsettings.json");
        const string sampleKey = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        var config = new ConfigurationBuilder()
            .AddJsonFile(baseJson, optional: false)
            .AddJsonFile(prodJson, optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Server=host.docker.internal;Port=3306;Database=cmsdb;User ID=cmsdbuser;Password=StrongUnitTestPassword!1;SslMode=Preferred",
                ["Jwt:Key"] = sampleKey
            })
            .Build();

        StartupConfigurationValidator.Validate(
            config,
            new TestHostEnvironment(Environments.Production),
            new[] { "https://pulseleef.com", "https://www.pulseleef.com" });

        var helper = new JwtHelper(config);
        var token = helper.GenerateToken(new User
        {
            Id = 42,
            Name = "Pulseleef Admin",
            Email = "admin@pulseleef.com",
            Role = "Admin",
            HospitalId = 7
        });

        var validationParams = new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(sampleKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero
        };

        var principal = new JwtSecurityTokenHandler().ValidateToken(token, validationParams, out _);
        Assert.Equal("42", principal.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal("admin@pulseleef.com", principal.FindFirstValue(ClaimTypes.Email));
        Assert.Equal("Admin", principal.FindFirstValue(ClaimTypes.Role));
    }
}
