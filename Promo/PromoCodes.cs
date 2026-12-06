using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

/// <summary>Promo code rules shared by the endpoints: the code format, the types' limits, checking and redeeming.</summary>
public static class PromoCodes
{
    public const string ViaSignUp = "Sign-up";

    public const string ViaKitchenBooking = "Kitchen booking";

    private const string Prefix = "JOE";

    // No look-alikes (0/O, 1/I/L), so a code read aloud or from paper is typed right.
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public const string NotFoundMessage = "This promo code isn't valid. Check it and try again.";

    /// <summary>A new random code, "JOE-7KQ4M2" (31^6 ≈ 887 million possibilities).</summary>
    public static string NewCode() =>
        $"{Prefix}-{string.Concat(Enumerable.Range(0, 6).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]))}";

    /// <summary>
    /// What was typed, as stored: upper case, spaces and dashes ignored ("joe 7kq4m2" → "JOE-7KQ4M2"). Null when
    /// nothing is left.
    /// </summary>
    public static string? Normalize(string? typed)
    {
        var compact = new string((typed ?? "").Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        if (compact.Length == 0)
        {
            return null;
        }

        return compact.StartsWith(Prefix, StringComparison.Ordinal) && compact.Length > Prefix.Length
            ? $"{Prefix}-{compact[Prefix.Length..]}"
            : compact;
    }

    /// <summary>Chicago's date: codes expire at the end of their last day there.</summary>
    public static DateOnly Today() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, LocalTimeZone).DateTime);

    private static readonly TimeZoneInfo LocalTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");

    /// <summary>Why a code of this type, used this many times, can't be used by someone new; null when it can.</summary>
    public static string? Problem(PromoCodeType type, int uses) =>
        type.ExpiresOn is { } last && last < Today() ? ExpiredMessage
        : type.MaxUses is { } max && uses >= max ? UsedUpMessage
        : null;

    public const string ExpiredMessage = "This promo code has expired.";

    public const string UsedUpMessage = "This promo code has already been used as many times as it can be.";

    /// <summary>
    /// Whether a code can be used by someone new: <see cref="PromoCheck.Error"/> is null when it can, else why not; the
    /// discount is its type's (0 for an unknown code).
    /// </summary>
    public static async Task<PromoCheck> CheckAsync(AppDbContext db, string? typed, CancellationToken cancellationToken)
    {
        var code = Normalize(typed);
        var found = code is null ? null : await db.PromoCodes.AsNoTracking()
            .Where(candidate => candidate.Code == code)
            .Select(candidate => new { candidate.Type, Uses = candidate.Redemptions.Count })
            .FirstOrDefaultAsync(cancellationToken);
        return found?.Type is null
            ? new PromoCheck(NotFoundMessage, 0)
            : new PromoCheck(Problem(found.Type, found.Uses), found.Type.DiscountCents);
    }

    /// <summary>
    /// Uses a code for a customer. Each customer uses one code: the code they already used is fine again (e.g. booking
    /// again, even after it expired or filled up), another one isn't. A new use needs the code's type to allow it (not
    /// expired, not used as many times as it can be); codes with a limit are locked while counting, so two customers
    /// can't both take its last use.
    /// </summary>
    public static async Task<RedeemResult> RedeemAsync(AppDbContext db, string? typed, Guid customerId, string via, CancellationToken cancellationToken)
    {
        var code = Normalize(typed);
        var promo = code is null ? null : await db.PromoCodes.AsNoTracking().Include(candidate => candidate.Type)
            .FirstOrDefaultAsync(candidate => candidate.Code == code, cancellationToken);
        if (promo?.Type is null)
        {
            return RedeemResult.Failed(NotFoundMessage);
        }

        if (await FindForCustomerAsync(db, customerId, cancellationToken) is { } existing)
        {
            return existing.Code == promo.Code
                ? existing
                : RedeemResult.Failed($"You already have a promo code ({existing.Code}); only one can be used.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (promo.Type.MaxUses is not null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($@"SELECT 1 FROM ""PromoCodes"" WHERE ""Id"" = {promo.Id} FOR UPDATE", cancellationToken);
        }

        var uses = await db.PromoCodeRedemptions.CountAsync(use => use.PromoCodeId == promo.Id, cancellationToken);
        if (Problem(promo.Type, uses) is { } problem)
        {
            return RedeemResult.Failed(problem);
        }

        var use = new PromoCodeRedemption
        {
            PromoCodeId = promo.Id,
            CustomerId = customerId,
            Via = via,
            DiscountCents = promo.Type.DiscountCents
        };
        db.PromoCodeRedemptions.Add(use);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The one-code-per-customer index: they used a code at the same moment (maybe this one, in another tab).
            await transaction.RollbackAsync(cancellationToken);
            db.Entry(use).State = EntityState.Detached;
            return await FindForCustomerAsync(db, customerId, cancellationToken) is { } now && now.Code == promo.Code
                ? now
                : RedeemResult.Failed("You already have a promo code; only one can be used.");
        }

        return new RedeemResult(promo.Code, use.DiscountCents, use.RedeemedAt, null);
    }

    /// <summary>The code a customer used, if any.</summary>
    public static Task<RedeemResult?> FindForCustomerAsync(AppDbContext db, Guid customerId, CancellationToken cancellationToken) =>
        db.PromoCodeRedemptions.AsNoTracking()
            .Where(use => use.CustomerId == customerId)
            .Select(use => new RedeemResult(use.PromoCode!.Code, use.DiscountCents, use.RedeemedAt, null))
            .FirstOrDefaultAsync(cancellationToken)!;
}

/// <summary>A used code (<see cref="Code"/>, the discount it gave and when), or why it couldn't be used.</summary>
public sealed record RedeemResult(string? Code, long DiscountCents, DateTimeOffset? RedeemedAt, string? Error)
{
    public static RedeemResult Failed(string error) => new(null, 0, null, error);
}

/// <summary>A code's check: <see cref="Error"/> is null when it can be used; <see cref="DiscountCents"/> is its type's.</summary>
public sealed record PromoCheck(string? Error, long DiscountCents);
