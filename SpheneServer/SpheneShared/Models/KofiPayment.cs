using System.ComponentModel.DataAnnotations;

namespace SpheneShared.Models;

/// <summary>Audit + idempotency record for processed Ko-fi webhook payments.
/// The transaction id is the primary key, so retried webhook deliveries
/// cannot grant supporter credit twice.</summary>
public class KofiPayment
{
    [Key]
    [MaxLength(64)]
    public string KofiTransactionId { get; set; }

    public DateTime ProcessedUtc { get; set; }

    public ulong DiscordId { get; set; }

    [MaxLength(10)]
    public string? UserUID { get; set; }

    public decimal Amount { get; set; }

    [MaxLength(8)]
    public string? Currency { get; set; }

    [MaxLength(32)]
    public string? Type { get; set; }

    [MaxLength(128)]
    public string? FromName { get; set; }

    /// <summary>Supporter days credited by this payment.</summary>
    public int DaysGranted { get; set; }
}
