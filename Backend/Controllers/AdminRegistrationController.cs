using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using AuthDemo.Data;
using AuthDemo.Helpers;
using AuthDemo.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using MySqlConnector;

namespace AuthDemo.Controllers;

[ApiController]
[Route("api/auth/admin")]
[AllowAnonymous]
[EnableRateLimiting("admin-registration")]
public sealed class AdminRegistrationController : ControllerBase
{
    public const int OtpExpiryMinutes = 10;
    public const int ResendCooldownSeconds = 30;

    private readonly AppDbContext _db;
    private readonly EmailHelper _email;
    private readonly ILogger<AdminRegistrationController> _logger;
    private readonly IConfiguration? _configuration;

    public AdminRegistrationController(
        AppDbContext db,
        EmailHelper email,
        ILogger<AdminRegistrationController> logger,
        IConfiguration? configuration = null)
    {
        _db = db;
        _email = email;
        _logger = logger;
        _configuration = configuration;
    }

    public sealed class RegisterAdminRequest
    {
        [Required, StringLength(150, MinimumLength = 2)]
        public string Name { get; set; } = "";

        [Required, EmailAddress, StringLength(200)]
        public string Email { get; set; } = "";

        [Required, RegularExpression("^[6-9][0-9]{9}$")]
        public string MobileNumber { get; set; } = "";

        [Required, MinLength(8), StringLength(100)]
        public string Password { get; set; } = "";

        [Range(typeof(bool), "true", "true", ErrorMessage = "You must accept the Terms & Conditions and Privacy Policy to register.")]
        public bool AcceptTerms { get; set; }
    }

    public sealed class VerifyAdminOtpRequest
    {
        [Required, EmailAddress]
        public string Email { get; set; } = "";

        [Required, RegularExpression("^[0-9]{6}$")]
        public string Otp { get; set; } = "";
    }

    public sealed class ResendAdminOtpRequest
    {
        [Required, EmailAddress]
        public string Email { get; set; } = "";
    }

    private static string Normalize(string email) => email.Trim().ToLowerInvariant();
    private static string HashOtp(string otp) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(otp)));

    private string? ResolveConfiguredPolicyVersion()
    {
        var configured = _configuration?["LegalPolicy:Version"]?.Trim();
        if (string.IsNullOrWhiteSpace(configured))
            return null;
        return configured.Length > 40 ? configured[..40] : configured;
    }

    private static bool IsDeadlockOrSerializationFailure(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is MySqlException mysqlEx && mysqlEx.Number is 1213 or 1205)
                return true;
            if (current.Message.Contains("Deadlock", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsDuplicateOrConcurrencyException(Exception ex)
    {
        if (IsDeadlockOrSerializationFailure(ex))
            return true;

        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is DbUpdateException || current is DbUpdateConcurrencyException)
                return true;
            if (current is MySqlException mysqlEx && mysqlEx.Number == 1062)
                return true;
        }
        return false;
    }

    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] RegisterAdminRequest? dto)
    {
        if (dto == null)
            return BadRequest(new { message = "Registration details are required." });

        if (!dto.AcceptTerms)
            return BadRequest(new
            {
                message = "You must accept the Terms & Conditions and Privacy Policy to register.",
                field = "acceptTerms"
            });

        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var trimmedName = dto.Name.Trim();
        if (trimmedName.Length < 2)
            return BadRequest(new { message = "Admin name must be at least 2 characters.", field = "name" });

        var email = Normalize(dto.Email);
        var mobile = dto.MobileNumber.Trim();
        var acceptedAtUtc = DateTime.UtcNow;
        var acceptedPolicyVersion = ResolveConfiguredPolicyVersion();

        User? createdUser = null;
        const int maxConcurrencyAttempts = 3;
        for (var attempt = 1; attempt <= maxConcurrencyAttempts; attempt++)
        {
            try
            {
                await using IDbContextTransaction? transaction = _db.Database.IsRelational()
                    ? await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable)
                    : null;

                if (await _db.Users.AsNoTracking().AnyAsync(x => x.Email != null && x.Email.ToLower() == email))
                    return Conflict(new { message = "An account with this email already exists." });

                if (await _db.Users.AsNoTracking().AnyAsync(x => x.MobileNumber == mobile))
                    return Conflict(new { message = "An account with this mobile number already exists." });

                var candidate = new User
                {
                    Name = trimmedName,
                    Email = email,
                    MobileNumber = mobile,
                    PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password),
                    Role = "Admin",
                    HospitalId = null,
                    BranchId = null,
                    IsActive = true,
                    EmailVerified = false,
                    MustChangePassword = false,
                    CreatedAt = acceptedAtUtc,
                    TermsAcceptedAtUtc = acceptedAtUtc,
                    AcceptedPolicyVersion = acceptedPolicyVersion
                };

                _db.Users.Add(candidate);
                await _db.SaveChangesAsync();

                if (transaction != null)
                    await transaction.CommitAsync();

                createdUser = candidate;
                break;
            }
            catch (Exception ex) when (IsDeadlockOrSerializationFailure(ex) && attempt < maxConcurrencyAttempts)
            {
                _logger.LogWarning(
                    ex,
                    "Concurrent Admin registration lock contention on attempt {Attempt}; retrying.",
                    attempt);
                _db.ChangeTracker.Clear();
                await Task.Delay(25 * attempt);
            }
            catch (Exception ex) when (IsDuplicateOrConcurrencyException(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Concurrent Admin registration conflicted with an existing or parallel registration.");
                _db.ChangeTracker.Clear();
                return Conflict(new { message = "An account with this email or mobile number already exists." });
            }
        }

        if (createdUser == null)
        {
            return Conflict(new { message = "An account with this email or mobile number already exists." });
        }

        var user = createdUser;

        var sent = await IssueOtpAsync(email);
        if (!sent)
        {
            _db.Users.Remove(user);
            await _db.SaveChangesAsync();
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "Unable to send verification email. Please retry registration." });
        }

        return StatusCode(StatusCodes.Status201Created, new
        {
            message = "Admin account created. Verify the email OTP to continue.",
            email,
            otpExpiryMinutes = OtpExpiryMinutes,
            resendCooldownSeconds = ResendCooldownSeconds,
            emailVerified = false,
            termsAcceptedAtUtc = user.TermsAcceptedAtUtc
        });
    }

    [HttpPost("verify-otp")]
    public async Task<IActionResult> VerifyOtp([FromBody] VerifyAdminOtpRequest? dto)
    {
        if (dto == null)
            return BadRequest(new { message = "Verification details are required." });

        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var email = Normalize(dto.Email);
        var now = DateTime.UtcNow;

        await using IDbContextTransaction? transaction = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable)
            : null;

        var user = await _db.Users.FirstOrDefaultAsync(x => x.Email == email && x.Role == "Admin" && x.IsActive);
        if (user == null)
            return NotFound(new { message = "Admin registration was not found." });

        if (user.EmailVerified)
            return Ok(new { message = "Email is already verified.", emailVerified = true });

        var activeRecords = await _db.OtpVerifications
            .Where(x => x.Email == email && x.Purpose == "AdminRegistration" && !x.IsUsed && x.ExpiryTime > now)
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync();

        var latestRecord = activeRecords.FirstOrDefault();
        if (latestRecord == null)
            return BadRequest(new { message = "Invalid or expired registration OTP." });

        var submittedBytes = Encoding.UTF8.GetBytes(HashOtp(dto.Otp.Trim()));
        var storedBytes = Encoding.UTF8.GetBytes(latestRecord.Otp ?? string.Empty);
        if (submittedBytes.Length != storedBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(submittedBytes, storedBytes))
        {
            return BadRequest(new { message = "Invalid or expired registration OTP." });
        }

        foreach (var item in activeRecords)
        {
            item.IsUsed = true;
        }
        user.EmailVerified = true;

        await _db.SaveChangesAsync();
        if (transaction != null)
            await transaction.CommitAsync();

        return Ok(new
        {
            message = "Email verified successfully. You can now log in and purchase a subscription.",
            emailVerified = true
        });
    }

    [HttpPost("resend-otp")]
    public async Task<IActionResult> ResendOtp([FromBody] ResendAdminOtpRequest? dto)
    {
        if (dto == null)
            return BadRequest(new { message = "Email address is required." });

        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var email = Normalize(dto.Email);
        var user = await _db.Users.FirstOrDefaultAsync(x => x.Email == email && x.Role == "Admin" && x.IsActive);
        if (user == null)
            return Ok(new { message = "If an unverified registration exists, a new OTP will be sent." });

        if (user.EmailVerified)
            return Conflict(new { message = "Email is already verified." });

        var latestOtp = await _db.OtpVerifications
            .AsNoTracking()
            .Where(x => x.Email == email && x.Purpose == "AdminRegistration")
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync();

        if (latestOtp != null)
        {
            var elapsedSeconds = (DateTime.UtcNow - latestOtp.CreatedAt).TotalSeconds;
            if (elapsedSeconds >= 0 && elapsedSeconds < ResendCooldownSeconds)
            {
                var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(ResendCooldownSeconds - elapsedSeconds));
                if (HttpContext?.Response?.Headers != null)
                    HttpContext.Response.Headers["Retry-After"] = retryAfterSeconds.ToString();

                return StatusCode(StatusCodes.Status429TooManyRequests, new
                {
                    message = $"Please wait {retryAfterSeconds} seconds before requesting a new OTP.",
                    retryAfterSeconds
                });
            }
        }

        if (!await IssueOtpAsync(email))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Unable to send OTP. Try again later." });

        return Ok(new
        {
            message = "A new verification OTP has been sent.",
            otpExpiryMinutes = OtpExpiryMinutes,
            resendCooldownSeconds = ResendCooldownSeconds
        });
    }

    private async Task<bool> IssueOtpAsync(string email)
    {
        var otp = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        var hashedOtp = HashOtp(otp);
        var now = DateTime.UtcNow;

        var old = await _db.OtpVerifications
            .Where(x => x.Email == email && x.Purpose == "AdminRegistration" && !x.IsUsed)
            .ToListAsync();
        _db.OtpVerifications.RemoveRange(old);

        var otpRecord = new OtpVerification
        {
            Email = email,
            Otp = hashedOtp,
            Purpose = "AdminRegistration",
            CreatedAt = now,
            ExpiryTime = now.AddMinutes(OtpExpiryMinutes),
            IsUsed = false
        };
        _db.OtpVerifications.Add(otpRecord);
        await _db.SaveChangesAsync();

        try
        {
            await _email.SendAdminRegistrationOtp(email, otp);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not deliver Admin registration OTP.");
            _db.OtpVerifications.Remove(otpRecord);
            await _db.SaveChangesAsync();
            return false;
        }
    }
}
