using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Promo codes (<see cref="PromoCodes"/>). Staff: the list with who each code was given to and how often it was used,
/// who used one, generating a batch, editing who it was given to (one code, or many from a spreadsheet), deleting an
/// unused one, and the discount setting. Anyone: checking a code (rate limited). A signed-in customer: using a code on
/// their account (after signing up) and seeing it.
/// The Kitchen Design booking redeems one too (<see cref="KitchenBookingEndpoints"/>).
/// </summary>
public static class PromoCodeEndpoints
{
    /// <summary>Checking codes: enough for typos, too few to guess codes (887 million of them).</summary>
    public const string RateLimitPolicy = "promo";

    public const int MaxBatch = 500;

    public const int MaxImportRows = 5000;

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
        staff.MapGet("/{id:guid}/uses", UsesAsync).WithName("ListPromoCodeUses").WithSummary("Who used a code, latest first");
        staff.MapPut("/{id:guid}/uses/{customerId:guid}/paid", SetPaidAsync).WithName("SetPromoCodeUsePaid")
            .WithSummary("Tick (or untick) a customer as paid for to whoever the code was given to");
        staff.MapPost("/import", ImportAsync).WithName("ImportPromoCodes").WithSummary("Update who codes were given to from a spreadsheet's rows");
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
        var promo = customerId is null ? null : await PromoCodes.FindForCustomerAsync(db, customerId.Value, cancellationToken);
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
        if (result.Code is null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["code"] = [result.Error!] });
        }

        loggerFactory.CreateLogger("PromoCodes").LogInformation("Promo code {Code} was used on a customer's account.", result.Code);
        return TypedResults.Ok(new MyPromoCodeResponse(true, result.Code, result.DiscountCents, result.RedeemedAt));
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
            "available" => query.Where(promo => !promo.Redemptions.Any() && promo.AssignedName == null && promo.AssignedPhone == null && promo.AssignedEmail == null),
            "given" => query.Where(promo => !promo.Redemptions.Any() && (promo.AssignedName != null || promo.AssignedPhone != null || promo.AssignedEmail != null)),
            "used" => query.Where(promo => promo.Redemptions.Any()),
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
                promo.Redemptions.Any(use => EF.Functions.ILike(use.Customer!.Name, pattern)));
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
                promo.Redemptions.Count,
                promo.Redemptions.Max(use => (DateTimeOffset?)use.RedeemedAt),
                promo.Redemptions.OrderByDescending(use => use.RedeemedAt).Select(use => use.Customer!.Name).FirstOrDefault(),
                promo.Redemptions.Count(use => db.KitchenBookings.Any(booking => booking.PromoCode == promo.Code
                    && booking.CustomerId == use.CustomerId && Booked.Contains(booking.Status))),
                promo.Redemptions.Count(use => use.PaidAt != null)))
            .ToPagedResultAsync(page, pageSize, cancellationToken);
        return TypedResults.Ok(result);
    }

    private static async Task<Ok<PromoSummaryResponse>> SummaryAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var total = await db.PromoCodes.CountAsync(cancellationToken);
        var used = await db.PromoCodes.CountAsync(promo => promo.Redemptions.Any(), cancellationToken);
        var given = await db.PromoCodes.CountAsync(
            promo => !promo.Redemptions.Any() && (promo.AssignedName != null || promo.AssignedPhone != null || promo.AssignedEmail != null), cancellationToken);
        var uses = await db.PromoCodeRedemptions.CountAsync(cancellationToken);
        return TypedResults.Ok(new PromoSummaryResponse(total, total - used - given, given, used, uses, await PromoCodes.DiscountCentsAsync(db, cancellationToken)));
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
        var promo = await db.PromoCodes.FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
        if (promo is null)
        {
            return TypedResults.NotFound();
        }

        promo.AssignedName = Clean(request.AssignedName);
        promo.AssignedPhone = CleanPhone(request.AssignedPhone);
        promo.AssignedEmail = Clean(request.AssignedEmail);
        promo.Note = Clean(request.Note);
        await db.SaveChangesAsync(cancellationToken);
        var uses = await db.PromoCodeRedemptions.Where(use => use.PromoCodeId == id)
            .OrderByDescending(use => use.RedeemedAt)
            .Select(use => new
            {
                use.RedeemedAt,
                use.Customer!.Name,
                Booked = db.KitchenBookings.Any(booking => booking.PromoCode == promo.Code && booking.CustomerId == use.CustomerId && Booked.Contains(booking.Status)),
                Paid = use.PaidAt != null
            })
            .ToListAsync(cancellationToken);
        return TypedResults.Ok(new PromoCodeResponse(
            promo.Id, promo.Code, promo.AssignedName, promo.AssignedPhone, promo.AssignedEmail, promo.Note, promo.CreatedAt, promo.CreatedBy,
            uses.Count, uses.FirstOrDefault()?.RedeemedAt, uses.FirstOrDefault()?.Name, uses.Count(use => use.Booked), uses.Count(use => use.Paid)));
    }

    private static async Task<Results<Ok<List<PromoCodeUseResponse>>, NotFound>> UsesAsync(Guid id, AppDbContext db, CancellationToken cancellationToken)
    {
        if (!await db.PromoCodes.AnyAsync(promo => promo.Id == id, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        return TypedResults.Ok(await UsesQuery(db, id).ToListAsync(cancellationToken));
    }

    /// <summary>
    /// The people who used a code, latest first, each with the kitchen design visits they booked with it (all of them,
    /// unpaid and declined ones too, for the details) and whether whoever gave out the code was paid for them.
    /// </summary>
    private static IQueryable<PromoCodeUseResponse> UsesQuery(AppDbContext db, Guid id, Guid? customerId = null) =>
        db.PromoCodeRedemptions.AsNoTracking()
            .Where(use => use.PromoCodeId == id && (customerId == null || use.CustomerId == customerId))
            .OrderByDescending(use => use.RedeemedAt)
            .Select(use => new PromoCodeUseResponse(
                use.CustomerId,
                use.Customer!.Name,
                use.Customer.Email,
                use.Customer.Phone == null ? null : use.Customer.Phone.Number,
                use.RedeemedAt,
                use.Via,
                use.DiscountCents,
                use.PaidAt,
                use.PaidBy,
                db.KitchenBookings
                    .Where(booking => booking.PromoCode == use.PromoCode!.Code && booking.CustomerId == use.CustomerId)
                    .OrderByDescending(booking => booking.AppointmentDate).ThenByDescending(booking => booking.AppointmentTime)
                    .Select(booking => new PromoCodeBookingResponse(
                        booking.Id, booking.AppointmentDate, booking.AppointmentTime, booking.Status,
                        booking.StreetAddress, booking.City, booking.State, booking.ZipCode, booking.CreatedAt))
                    .ToList()));

    private static async Task<Results<Ok<PromoCodeUseResponse>, NotFound>> SetPaidAsync(
        Guid id, Guid customerId, PromoCodeUsePaidRequest request, ClaimsPrincipal principal, AppDbContext db, CancellationToken cancellationToken)
    {
        var use = await db.PromoCodeRedemptions.FirstOrDefaultAsync(candidate => candidate.PromoCodeId == id && candidate.CustomerId == customerId, cancellationToken);
        if (use is null)
        {
            return TypedResults.NotFound();
        }

        if (request.Paid != (use.PaidAt is not null))
        {
            use.PaidAt = request.Paid ? DateTimeOffset.UtcNow : null;
            use.PaidBy = request.Paid ? principal.Identity?.Name : null;
            await db.SaveChangesAsync(cancellationToken);
        }

        return TypedResults.Ok(await UsesQuery(db, id, customerId).FirstAsync(cancellationToken));
    }

    /// <summary>
    /// Who codes were given to, from a spreadsheet (the website reads the CSV): each row names a code and only the
    /// <see cref="ImportPromoCodesRequest.Columns"/> the file had are changed (an empty cell clears that field). Unknown
    /// codes and rows with a bad email or phone are skipped and reported; the rest are saved together.
    /// </summary>
    private static async Task<Results<Ok<ImportPromoCodesResponse>, ValidationProblem>> ImportAsync(
        ImportPromoCodesRequest request, AppDbContext db, CancellationToken cancellationToken)
    {
        var columns = request.Columns.Select(column => column.Trim().ToLowerInvariant()).ToHashSet();
        var unknownColumns = columns.Except(ImportColumns).ToList();
        if (unknownColumns.Count > 0)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["columns"] = [$"Unknown columns: {string.Join(", ", unknownColumns)}."] });
        }

        if (request.Rows.Count > MaxImportRows)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["rows"] = [$"Upload at most {MaxImportRows} rows at once."] });
        }

        var wanted = request.Rows.Select(row => PromoCodes.Normalize(row.Code)).OfType<string>().Distinct().ToList();
        var stored = await db.PromoCodes.Where(promo => wanted.Contains(promo.Code)).ToDictionaryAsync(promo => promo.Code, cancellationToken);

        var problems = new List<ImportProblem>();
        var updated = new HashSet<string>();
        var unchanged = 0;
        var email = new EmailAddressAttribute();
        foreach (var row in request.Rows)
        {
            var code = PromoCodes.Normalize(row.Code);
            if (code is null)
            {
                problems.Add(new ImportProblem(row.Line, row.Code, "No code in this row."));
                continue;
            }

            if (!stored.TryGetValue(code, out var promo))
            {
                problems.Add(new ImportProblem(row.Line, code, "There's no such code."));
                continue;
            }

            var name = Clean(row.AssignedName);
            var phone = CleanPhone(row.AssignedPhone);
            var mail = Clean(row.AssignedEmail);
            var note = Clean(row.Note);
            string? problem = null;
            if (columns.Contains("assignedphone") && phone is not null && (PhoneNumbers.Normalize(phone) is null || phone.Length > 30))
            {
                problem = $"\"{phone}\" isn't a phone number.";
            }
            else if (columns.Contains("assignedemail") && mail is not null && (!email.IsValid(mail) || mail.Length > 320))
            {
                problem = $"\"{mail}\" isn't an email address.";
            }
            else if (name?.Length > 200 || note?.Length > 1000)
            {
                problem = "The name (200 characters) or the note (1000) is too long.";
            }

            if (problem is not null)
            {
                problems.Add(new ImportProblem(row.Line, code, problem));
                continue;
            }

            var before = (promo.AssignedName, promo.AssignedPhone, promo.AssignedEmail, promo.Note);
            if (columns.Contains("assignedname")) promo.AssignedName = name;
            if (columns.Contains("assignedphone")) promo.AssignedPhone = phone;
            if (columns.Contains("assignedemail")) promo.AssignedEmail = mail;
            if (columns.Contains("note")) promo.Note = note;
            if (before == (promo.AssignedName, promo.AssignedPhone, promo.AssignedEmail, promo.Note))
            {
                unchanged++;
            }
            else
            {
                updated.Add(code);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Ok(new ImportPromoCodesResponse(updated.Count, unchanged, problems));
    }

    private static async Task<Results<NoContent, NotFound, Conflict<string>>> DeleteAsync(Guid id, AppDbContext db, CancellationToken cancellationToken)
    {
        var promo = await db.PromoCodes.FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
        if (promo is null)
        {
            return TypedResults.NotFound();
        }

        if (await db.PromoCodeRedemptions.AnyAsync(use => use.PromoCodeId == id, cancellationToken))
        {
            return TypedResults.Conflict("This code has been used, so it's kept with the customers' discounts.");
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

    /// <summary>Visits that count as booked: waiting for the office's decision or approved (not unpaid, expired or declined).</summary>
    private static readonly KitchenBookingStatus[] Booked = [KitchenBookingStatus.Pending, KitchenBookingStatus.Approved];

    private static readonly string[] ImportColumns = ["assignedname", "assignedphone", "assignedemail", "note"];

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>A phone as stored: E.164 when it's a phone number, else as typed.</summary>
    private static string? CleanPhone(string? value) => Clean(value) is { } phone ? PhoneNumbers.Normalize(phone) ?? phone : null;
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
    int UseCount,
    DateTimeOffset? LastUsedAt,
    string? LastUsedBy,
    int BookedCount,
    int PaidCount);

/// <summary>
/// A customer who used a code, the kitchen design visits they booked with it, and whether they were ticked as paid for
/// (<see cref="PaidAt"/>, <see cref="PaidBy"/>).
/// </summary>
public sealed record PromoCodeUseResponse(
    Guid CustomerId,
    string Name,
    string? Email,
    string? Phone,
    DateTimeOffset RedeemedAt,
    string Via,
    long DiscountCents,
    DateTimeOffset? PaidAt,
    string? PaidBy,
    List<PromoCodeBookingResponse> Bookings);

public sealed record PromoCodeBookingResponse(
    Guid Id,
    DateOnly Date,
    string Time,
    KitchenBookingStatus Status,
    string StreetAddress,
    string City,
    string State,
    string ZipCode,
    DateTimeOffset CreatedAt);

public sealed record PromoCodeUsePaidRequest
{
    public bool Paid { get; init; }
}

/// <summary>
/// Codes: <see cref="Available"/> (unused, not given to anyone), <see cref="Given"/> (unused, given out), <see cref="Used"/>
/// (used at least once); <see cref="Uses"/>: how many times codes were used in all.
/// </summary>
public sealed record PromoSummaryResponse(int Total, int Available, int Given, int Used, int Uses, long DiscountCents);

/// <summary>
/// <see cref="Columns"/>: which fields the spreadsheet had (assignedName, assignedPhone, assignedEmail, note); only those
/// are changed.
/// </summary>
public sealed record ImportPromoCodesRequest
{
    public List<string> Columns { get; init; } = [];

    public List<ImportPromoCodeRow> Rows { get; init; } = [];
}

/// <summary>A spreadsheet row; <see cref="Line"/> is its line in the file, for the report.</summary>
public sealed record ImportPromoCodeRow
{
    public int Line { get; init; }

    public string? Code { get; init; }

    public string? AssignedName { get; init; }

    public string? AssignedPhone { get; init; }

    public string? AssignedEmail { get; init; }

    public string? Note { get; init; }
}

public sealed record ImportProblem(int Line, string? Code, string Message);

/// <summary><see cref="Updated"/>: codes changed; <see cref="Unchanged"/>: rows that matched what was stored; <see cref="Problems"/>: rows skipped.</summary>
public sealed record ImportPromoCodesResponse(int Updated, int Unchanged, List<ImportProblem> Problems);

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
