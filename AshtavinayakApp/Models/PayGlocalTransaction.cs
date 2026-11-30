using System.ComponentModel.DataAnnotations.Schema;

namespace AshtavinayakAPP.Models;

/// <summary>
/// Stores every PayGlocal payment callback result.
/// Used to verify payment success before confirming a booking.
/// </summary>
public class PayGlocalTransaction
{
    public int    Id               { get; set; }

    /// <summary>PayGlocal global transaction ID (gid). Unique per payment.</summary>
    public string Gid              { get; set; } = null!;

    /// <summary>Our transaction ID sent in the payment initiation request.</summary>
    public string MerchantTxnId   { get; set; } = null!;

    /// <summary>SUCCESS | FAILED | PENDING | DECLINED | REQUEST_ERROR</summary>
    public string Status           { get; set; } = null!;

    /// <summary>PayGlocal reason code e.g. GL-200-001 (success), GL-400-xxx (failure).</summary>
    public string? ReasonCode      { get; set; }

    /// <summary>User-facing error message from PayGlocal (null on success).</summary>
    public string? ErrorMessage    { get; set; }

    /// <summary>Amount in INR as reported by PayGlocal.</summary>
    [Column(TypeName = "decimal(18,2)")]
    public decimal? Amount         { get; set; }

    /// <summary>Payment method used: UPI | CARD | etc.</summary>
    public string? PaymentMethod   { get; set; }

    /// <summary>When PayGlocal posted the callback to us.</summary>
    public DateTime ReceivedAt     { get; set; } = DateTime.UtcNow;

    /// <summary>Raw decrypted JSON from callback (for audit/debugging).</summary>
    public string? RawPayload      { get; set; }
}
