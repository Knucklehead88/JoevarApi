/// <summary>
/// A kind of promo code ("Referral", "Spring flyer"): the discount its codes give, how many times each of its codes can
/// be used and until when. Staff create types and generate any number of codes for each.
/// </summary>
public sealed class PromoCodeType
{
    public Guid Id { get; set; }

    public required string Name { get; set; }

    /// <summary>Off the customer's project price, in cents; each use keeps the amount it gave.</summary>
    public long DiscountCents { get; set; }

    /// <summary>How many customers can use each code of this type; null: unlimited.</summary>
    public int? MaxUses { get; set; }

    /// <summary>The last day its codes can be used (Chicago's date); null: they never expire.</summary>
    public DateOnly? ExpiresOn { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public string? CreatedBy { get; set; }

    public List<PromoCode> Codes { get; set; } = [];
}

/// <summary>
/// A promo code (e.g. "JOE-7KQ4M2") of a <see cref="PromoCodeType"/>, worth that type's discount on the customer's
/// project. Staff generate codes in batches and note who each was given to (by hand or from a spreadsheet); customers
/// use it when signing up (their profile) or booking a kitchen design visit. A code can be used by as many customers as
/// its type allows (<see cref="Redemptions"/>), until its type expires; each customer can use one code.
/// </summary>
public sealed class PromoCode
{
    public Guid Id { get; set; }

    public Guid TypeId { get; set; }

    public PromoCodeType? Type { get; set; }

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
