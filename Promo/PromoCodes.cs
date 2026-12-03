using System.Globalization;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

/// <summary>Promo code rules shared by the endpoints: the code format, the discount setting, checking and redeeming.</summary>
public static class PromoCodes
{
    /// <summary>The discount when the office hasn't set one: $500.</summary>
    public const long DefaultDiscountCents = 50_000;

    public const string ViaSignUp = "Sign-up";

    public const string ViaKitchenBooking = "Kitchen booking";

    private const string Prefix = "JOE";

    // No look-alikes (0/O, 1/I/L), so a code read aloud or from paper is typed right.
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    public const string NotFoundMessage = "This promo code isn't valid. Check it and try again.";

    public const string UsedMessage = "This promo code has already been used.";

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

    /// <summary>The discount a code gives when redeemed now, in cents.</summary>
    public static async Task<long> DiscountCentsAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var value = await db.SiteSettings.Where(setting => setting.Key == SiteSetting.PromoDiscountCents)
            .Select(setting => setting.Value).FirstOrDefaultAsync(cancellationToken);
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cents) && cents >= 0 ? cents : DefaultDiscountCents;
    }

    /// <summary>Whether a code can be redeemed (exists and unused), without redeeming it: null when it can, else why not.</summary>
    public static async Task<string?> CheckAsync(AppDbContext db, string? typed, CancellationToken cancellationToken)
    {
        var code = Normalize(typed);
        var promo = code is null ? null : await db.PromoCodes.AsNoTracking().FirstOrDefaultAsync(candidate => candidate.Code == code, cancellationToken);
        return promo is null ? NotFoundMessage : promo.CustomerId is null ? null : UsedMessage;
    }

    /// <summary>
    /// Redeems a code for a customer, once: a code already theirs is fine (e.g. booking again after an unpaid
    /// checkout), a code someone else used isn't, and a customer who has another code can't add a second.
    /// </summary>
    public static async Task<RedeemResult> RedeemAsync(AppDbContext db, string? typed, Guid customerId, string via, CancellationToken cancellationToken)
    {
        var code = Normalize(typed);
        var promo = code is null ? null : await db.PromoCodes.AsNoTracking().FirstOrDefaultAsync(candidate => candidate.Code == code, cancellationToken);
        if (promo is null)
        {
            return RedeemResult.Failed(NotFoundMessage);
        }

        if (promo.CustomerId == customerId)
        {
            return RedeemResult.Redeemed(promo);
        }

        if (promo.CustomerId is not null)
        {
            return RedeemResult.Failed(UsedMessage);
        }

        var existing = await db.PromoCodes.AsNoTracking().Where(candidate => candidate.CustomerId == customerId)
            .Select(candidate => candidate.Code).FirstOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            return RedeemResult.Failed($"You already have a promo code ({existing}); only one can be used.");
        }

        // Conditional on the code still being unused, so two people redeeming it at once can't both get it.
        var discount = await DiscountCentsAsync(db, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        int changed;
        try
        {
            changed = await db.PromoCodes
                .Where(candidate => candidate.Id == promo.Id && candidate.CustomerId == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(candidate => candidate.CustomerId, customerId)
                    .SetProperty(candidate => candidate.RedeemedAt, now)
                    .SetProperty(candidate => candidate.RedeemedVia, via)
                    .SetProperty(candidate => candidate.DiscountCents, discount), cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The one-code-per-customer index: they redeemed another code at the same moment.
            return RedeemResult.Failed("You already have a promo code; only one can be used.");
        }

        if (changed == 0)
        {
            return RedeemResult.Failed(UsedMessage);
        }

        return RedeemResult.Redeemed(await db.PromoCodes.AsNoTracking().FirstAsync(candidate => candidate.Id == promo.Id, cancellationToken));
    }
}

/// <summary>A redeemed code, or why it couldn't be redeemed.</summary>
public sealed record RedeemResult(PromoCode? Promo, string? Error)
{
    public static RedeemResult Redeemed(PromoCode promo) => new(promo, null);

    public static RedeemResult Failed(string error) => new(null, error);
}
