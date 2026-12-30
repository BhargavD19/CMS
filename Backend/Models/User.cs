namespace AuthDemo.Models;

public class User
{
    public int Id
    { get; set; }

    // =====================================================
    // BASIC DETAILS
    // =====================================================

    public string? Name
    { get; set; }

    public string? MobileNumber
    { get; set; }

    public string? Email
    { get; set; }

    // =====================================================
    // AUTH
    // =====================================================

    public string? PasswordHash
    { get; set; }

    public string? Role
    { get; set; }

    // =====================================================
    // DOCTOR LINK
    // =====================================================

    public int? DoctorId
    { get; set; }

    // =====================================================
    // MULTI HOSPITAL
    // =====================================================

    public int? HospitalId
    { get; set; }

    public Hospital? Hospital
    { get; set; }
    public int? BranchId { get; set; }

    public Branch? Branch { get; set; }

    // =====================================================
    // STATUS
    // =====================================================

    public bool IsActive
    { get; set; }
        = true;

    // Existing accounts remain verified by default; self-registered Admins are
    // explicitly created with EmailVerified=false until registration OTP succeeds.
    public bool EmailVerified { get; set; } = true;

    // Server-generated UTC timestamp when the account accepted legal terms/privacy.
    // Existing users remain null unless explicitly accepted.
    public DateTime? TermsAcceptedAtUtc { get; set; }

    public string? AcceptedPolicyVersion { get; set; }

    // =====================================================
    // CREATED DATE
    // =====================================================

    public DateTime CreatedAt
    { get; set; }
        = DateTime.UtcNow;
    //password//
    public bool MustChangePassword
    {
        get;
        set;
    } = true;
}