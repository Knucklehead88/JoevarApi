/// <summary>
/// A one-time promo code (e.g. "JOE-7KQ4M2") worth a discount on the customer's project (the amount set in the staff app,
/// $500 by default, kept as it was when the code was redeemed). Staff generate codes in batches and note who each was
/// given to; a customer redeems it when signing up (their profile) or booking a kitchen design visit. One code per
/// customer, one customer per code.
/// </summary>
public sealed class PromoCode
{
    public Guid Id { get; set; }

    /// <summary>Upper case, unique.</summary>
    public required string Code { get; set; }

    /// <summary>Who staff gave the code to (a note; anyone holding the code can redeem it).</summary>
    public string? AssignedName { get; set; }

    public string? AssignedPhone { get; set; }

    public string? AssignedEmail { get; set; }

    public string? Note { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public string? CreatedBy { get; set; }

    /// <summary>The customer who redeemed it; null while it's unused.</summary>
    public Guid? CustomerId { get; set; }

    public Customer? Customer { get; set; }

    public DateTimeOffset? RedeemedAt { get; set; }

    /// <summary>"Sign-up" (a customer's account) or "Kitchen booking".</summary>
    public string? RedeemedVia { get; set; }

    /// <summary>The discount it gave, in cents (the setting when it was redeemed).</summary>
    public long? DiscountCents { get; set; }
}
