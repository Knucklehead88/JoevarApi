/// <summary>
/// A promo code (e.g. "JOE-7KQ4M2") worth a discount on the customer's project (the amount set in the staff app, $500 by
/// default, kept with each use as it was then). Staff generate codes in batches and note who each was given to (by hand
/// or from a spreadsheet); customers use it when signing up (their profile) or booking a kitchen design visit. A code
/// can be used any number of times, by different customers (<see cref="Redemptions"/>); each customer can use one code.
/// </summary>
public sealed class PromoCode
{
    public Guid Id { get; set; }

    /// <summary>Upper case, unique.</summary>
    public required string Code { get; set; }

    /// <summary>Who staff gave the code to (a note; anyone holding the code can use it).</summary>
    public string? AssignedName { get; set; }

    public string? AssignedPhone { get; set; }

    public string? AssignedEmail { get; set; }

    public string? Note { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public string? CreatedBy { get; set; }

    public List<PromoCodeRedemption> Redemptions { get; set; } = [];
}

/// <summary>One use of a <see cref="PromoCode"/> by a customer (at most one per customer).</summary>
public sealed class PromoCodeRedemption
{
    public Guid Id { get; set; }

    public Guid PromoCodeId { get; set; }

    public PromoCode? PromoCode { get; set; }

    public Guid CustomerId { get; set; }

    public Customer? Customer { get; set; }

    public DateTimeOffset RedeemedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>"Sign-up" (a customer's account) or "Kitchen booking".</summary>
    public required string Via { get; set; }

    /// <summary>The discount it gave, in cents (the setting when it was used).</summary>
    public long DiscountCents { get; set; }

    /// <summary>
    /// When staff ticked this customer as paid for: whoever the code was given to is paid per person they bring in who
    /// books a kitchen design visit. Null while not ticked.
    /// </summary>
    public DateTimeOffset? PaidAt { get; set; }

    public string? PaidBy { get; set; }
}
