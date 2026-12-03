using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Promo codes (<see cref="PromoCodes"/>). Staff: the list with who each code was given to and who redeemed it,
/// generating a batch, editing who it was given to, deleting an unused one, and the discount setting. Anyone: checking
/// a code (rate limited). A signed-in customer: redeeming a code on their account (after signing up) and seeing it.
/// The Kitchen Design booking redeems one too (<see cref="KitchenBookingEndpoints"/>).
/// </summary>
public static class PromoCodeEndpoints
{
    /// <summary>Checking codes: enough for typos, too few to guess codes (887 million of them).</summary>
    public const string RateLimitPolicy = "promo";

    public const int MaxBatch = 500;

    public static void AddPromoRateLimit(this RateLimiterOptions options) =>
        options.AddPolicy(RateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(15) }));

    public static IEndpointRouteBuilder MapPromoCodeEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/promo-codes/check", CheckAsync)
            .WithTags("Promo codes")
            .RequireRateLimiting(RateLimitPolicy)
            .WithName("CheckPromoCode")
            .WithSummary("Whether a promo code can be used, and the discount it gives");

        var mine = endpoints.MapGroup("/api/me/promo-code").WithTags("Promo codes").RequireAuthorization();
        mine.MapGet("/", GetMineAsync).WithName("GetMyPromoCode").WithSummary("The promo code on your account, if any");
        mine.MapPost("/", RedeemMineAsync).RequireRateLimiting(RateLimitPolicy).WithName("RedeemPromoCode").WithSummary("Use a promo code on your account");

        var staff = endpoints.MapGroup("/api/promo-codes").WithTags("Promo codes").RequireAuthorization(AuthPolicies.Staff);
        staff.MapGet("/", ListAsync).WithName("ListPromoCodes").WithSummary("Promo codes, newest first");
        staff.MapGet("/summary", SummaryAsync).WithName("GetPromoCodeSummary").WithSummary("How many codes are unused, given out and redeemed, and the discount");
        staff.MapPost("/generate", GenerateAsync).WithName("GeneratePromoCodes").WithSummary($"Create new unique codes (up to {MaxBatch} at once)");
        staff.MapPut("/{id:guid}", UpdateAsync).WithName("UpdatePromoCode").WithSummary("Who the code was given to, and a note");
        staff.MapDelete("/{id:guid}", DeleteAsync).WithName("DeletePromoCode").WithSummary("Delete an unused code");

        var settings = endpoints.MapGroup("/api/settings").WithTags("Promo codes").RequireAuthorization(AuthPolicies.Staff);
        settings.MapGet("/promo", GetSettingsAsync).WithName("GetPromoSettings").WithSummary("The discount a promo code gives");
        settings.MapPut("/promo", UpdateSettingsAsync).WithName("UpdatePromoSettings").WithSummary("Set the discount a promo code gives (codes already redeemed keep theirs)");

        return endpoints;
    }

    private static async Task<Ok<PromoCheckResponse>> CheckAsync(string? code, AppDbContext db, CancellationToken cancellationToken)
    {
        var error = await PromoCodes.CheckAsync(db, code, cancellationToken);
        return TypedResults.Ok(new PromoCheckResponse(error is null, error, PromoCodes.Normalize(code), await PromoCodes.DiscountCentsAsync(db, cancellationToken)));
    }

    private static async Task<Ok<MyPromoCodeResponse>> GetMineAsync(
        ClaimsPrincipal principal, UserManager<AppUser> userManager, AppDbContext db, CancellationToken cancellationToken)
    {
        var customerId = (await userManager.GetUserAsync(principal))?.CustomerId;
        var promo = customerId is null
            ? null
            : await db.PromoCodes.AsNoTracking().FirstOrDefaultAsync(candidate => candidate.CustomerId == customerId, cancellationToken);
        return TypedResults.Ok(new MyPromoCodeResponse(customerId is not null, promo?.Code, promo?.DiscountCents, promo?.RedeemedAt));
    }

    private static async Task<Results<Ok<MyPromoCodeResponse>, ValidationProblem>> RedeemMineAsync(
        RedeemPromoCodeRequest request,
        ClaimsPrincipal principal,
        UserManager<AppUser> userManager,
        AppDbContext db,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var customerId = (await userManager.GetUserAsync(principal))?.CustomerId;
        if (customerId is null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["code"] = ["Promo codes are for customer accounts."] });
        }

        var result = await PromoCodes.RedeemAsync(db, request.Code, customerId.Value, PromoCodes.ViaSignUp, cancellationToken);
        if (result.Promo is not { } promo)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["code"] = [result.Error!] });
        }

        loggerFactory.CreateLogger("PromoCodes").LogInformation("Promo code {Code} was redeemed on a customer's account.", promo.Code);
        return TypedResults.Ok(new MyPromoCodeResponse(true, promo.Code, promo.DiscountCents, promo.RedeemedAt));
    }

    private static async Task<Ok<PagedResult<PromoCodeResponse>>> ListAsync(
        AppDbContext db,
        string? search,
        string? status,
        int? page,
        int? pageSize,
        CancellationToken cancellationToken)
    {
        var query = db.PromoCodes.AsNoTracking();
        query = status switch
        {
            "available" => query.Where(promo => promo.CustomerId == null && promo.AssignedName == null && promo.AssignedPhone == null && promo.AssignedEmail == null),
            "given" => query.Where(promo => promo.CustomerId == null && (promo.AssignedName != null || promo.AssignedPhone != null || promo.AssignedEmail != null)),
            "redeemed" => query.Where(promo => promo.CustomerId != null),
            _ => query
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            var pattern = $"%{text}%";
            var code = PromoCodes.Normalize(text);
            query = query.Where(promo =>
                (code != null && promo.Code.Contains(code)) ||
                (promo.AssignedName != null && EF.Functions.ILike(promo.AssignedName, pattern)) ||
                (promo.AssignedEmail != null && EF.Functions.ILike(promo.AssignedEmail, pattern)) ||
                (promo.AssignedPhone != null && promo.AssignedPhone.Contains(text)) ||
                (promo.Note != null && EF.Functions.ILike(promo.Note, pattern)) ||
                (promo.Customer != null && EF.Functions.ILike(promo.Customer.Name, pattern)));
        }

        var result = await query
            .OrderByDescending(promo => promo.CreatedAt).ThenBy(promo => promo.Code)
            .Select(promo => new PromoCodeResponse(
                promo.Id,
                promo.Code,
                promo.AssignedName,
                promo.AssignedPhone,
                promo.AssignedEmail,
                promo.Note,
                promo.CreatedAt,
                promo.CreatedBy,
                promo.CustomerId,
                promo.Customer == null ? null : promo.Customer.Name,
                promo.RedeemedAt,
                promo.RedeemedVia,
                promo.DiscountCents))
            .ToPagedResultAsync(page, pageSize, cancellationToken);
        return TypedResults.Ok(result);
    }

    private static async Task<Ok<PromoSummaryResponse>> SummaryAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var total = await db.PromoCodes.CountAsync(cancellationToken);
        var redeemed = await db.PromoCodes.CountAsync(promo => promo.CustomerId != null, cancellationToken);
        var given = await db.PromoCodes.CountAsync(
            promo => promo.CustomerId == null && (promo.AssignedName != null || promo.AssignedPhone != null || promo.AssignedEmail != null), cancellationToken);
        return TypedResults.Ok(new PromoSummaryResponse(total, total - redeemed - given, given, redeemed, await PromoCodes.DiscountCentsAsync(db, cancellationToken)));
    }

    private static async Task<Ok<GeneratePromoCodesResponse>> GenerateAsync(
        GeneratePromoCodesRequest request,
        ClaimsPrincipal principal,
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        // Random codes, checked against each other and the ones already stored (a clash is rare but possible).
        var existing = (await db.PromoCodes.Select(promo => promo.Code).ToListAsync(cancellationToken)).ToHashSet();
        var codes = new HashSet<string>();
        while (codes.Count < request.Count)
        {
            var code = PromoCodes.NewCode();
            if (!existing.Contains(code))
            {
                codes.Add(code);
            }
        }

        // Same time for the batch, so it lists together (ordered by code within it).
        var now = DateTimeOffset.UtcNow;
        db.PromoCodes.AddRange(codes.Select(code => new PromoCode { Code = code, CreatedAt = now, CreatedBy = principal.Identity?.Name }));
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Ok(new GeneratePromoCodesResponse(codes.Count));
    }

    private static async Task<Results<Ok<PromoCodeResponse>, NotFound>> UpdateAsync(
        Guid id, UpdatePromoCodeRequest request, AppDbContext db, CancellationToken cancellationToken)
    {
        var promo = await db.PromoCodes.Include(candidate => candidate.Customer).FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
        if (promo is null)
        {
            return TypedResults.NotFound();
        }

        promo.AssignedName = Clean(request.AssignedName);
        promo.AssignedPhone = Clean(request.AssignedPhone) is { } phone ? PhoneNumbers.Normalize(phone) ?? phone : null;
        promo.AssignedEmail = Clean(request.AssignedEmail);
        promo.Note = Clean(request.Note);
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Ok(new PromoCodeResponse(
            promo.Id, promo.Code, promo.AssignedName, promo.AssignedPhone, promo.AssignedEmail, promo.Note, promo.CreatedAt, promo.CreatedBy,
            promo.CustomerId, promo.Customer?.Name, promo.RedeemedAt, promo.RedeemedVia, promo.DiscountCents));
    }

    private static async Task<Results<NoContent, NotFound, Conflict<string>>> DeleteAsync(Guid id, AppDbContext db, CancellationToken cancellationToken)
    {
        var promo = await db.PromoCodes.FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
        if (promo is null)
        {
            return TypedResults.NotFound();
        }

        if (promo.CustomerId is not null)
        {
            return TypedResults.Conflict("This code has been redeemed, so it's kept with the customer's discount.");
        }

        db.PromoCodes.Remove(promo);
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<PromoSettingsResponse>> GetSettingsAsync(AppDbContext db, CancellationToken cancellationToken) =>
        TypedResults.Ok(new PromoSettingsResponse(await PromoCodes.DiscountCentsAsync(db, cancellationToken)));

    private static async Task<Ok<PromoSettingsResponse>> UpdateSettingsAsync(
        PromoSettingsRequest request, ClaimsPrincipal principal, AppDbContext db, CancellationToken cancellationToken)
    {
        var setting = await db.SiteSettings.FirstOrDefaultAsync(candidate => candidate.Key == SiteSetting.PromoDiscountCents, cancellationToken);
        if (setting is null)
        {
            setting = new SiteSetting { Key = SiteSetting.PromoDiscountCents, Value = "0" };
            db.SiteSettings.Add(setting);
        }

        setting.Value = request.DiscountCents.ToString(CultureInfo.InvariantCulture);
        setting.UpdatedAt = DateTimeOffset.UtcNow;
        setting.UpdatedBy = principal.Identity?.Name;
        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Ok(new PromoSettingsResponse(request.DiscountCents));
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary><see cref="Code"/>: the code as stored ("JOE-7KQ4M2"); <see cref="Error"/>: why it can't be used.</summary>
public sealed record PromoCheckResponse(bool Valid, string? Error, string? Code, long DiscountCents);

/// <summary><see cref="IsCustomer"/>: this login can use a promo code (a customer's).</summary>
public sealed record MyPromoCodeResponse(bool IsCustomer, string? Code, long? DiscountCents, DateTimeOffset? RedeemedAt);

public sealed record RedeemPromoCodeRequest
{
    [Required]
    [MaxLength(40)]
    public required string Code { get; init; }
}

public sealed record PromoCodeResponse(
    Guid Id,
    string Code,
    string? AssignedName,
    string? AssignedPhone,
    string? AssignedEmail,
    string? Note,
    DateTimeOffset CreatedAt,
    string? CreatedBy,
    Guid? CustomerId,
    string? CustomerName,
    DateTimeOffset? RedeemedAt,
    string? RedeemedVia,
    long? DiscountCents);

/// <summary>Counts: <see cref="Available"/> (unused, not given to anyone), <see cref="Given"/> (unused, given out), <see cref="Redeemed"/>.</summary>
public sealed record PromoSummaryResponse(int Total, int Available, int Given, int Redeemed, long DiscountCents);

public sealed record GeneratePromoCodesRequest
{
    [Range(1, PromoCodeEndpoints.MaxBatch, ErrorMessage = "Generate from 1 to 500 codes at once.")]
    public int Count { get; init; }
}

public sealed record GeneratePromoCodesResponse(int Created);

public sealed record UpdatePromoCodeRequest
{
    [MaxLength(200)]
    public string? AssignedName { get; init; }

    [MaxLength(30)]
    public string? AssignedPhone { get; init; }

    [EmailAddress]
    [MaxLength(320)]
    public string? AssignedEmail { get; init; }

    [MaxLength(1000)]
    public string? Note { get; init; }
}

public sealed record PromoSettingsResponse(long DiscountCents);

public sealed record PromoSettingsRequest
{
    /// <summary>At most $100,000; $0 is allowed (codes then give nothing).</summary>
    [Range(0, 10_000_000, ErrorMessage = "Enter an amount from $0 to $100,000.")]
    public long DiscountCents { get; init; }
}
