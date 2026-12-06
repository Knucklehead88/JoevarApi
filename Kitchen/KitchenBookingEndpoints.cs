using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http.HttpResults;

/// <summary>
/// The Kitchen Design page's "Schedule your free blueprint": anyone can book an on-site design visit with their
/// chosen options. The booking is saved as Pending, then emailed to the office (the customer as Reply-To); staff
/// approve or decline it (<see cref="KitchenBookingStaffEndpoints"/>).
/// </summary>
public static class KitchenBookingEndpoints
{
    /// <summary>The visit times offered (Joevar's local time), as on the old site.</summary>
    public static readonly string[] TimeSlots = ["09:00", "10:00", "11:00", "13:00", "14:00", "15:00", "16:00"];

    /// <summary>Visits are booked at least this many days ahead.</summary>
    public const int LeadDays = 5;

    // Joevar is in Forest Park, Illinois: "today" is Chicago's date, not the server's.
    private static readonly TimeZoneInfo LocalTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");

    /// <summary>Today's date in Joevar's time zone.</summary>
    public static DateOnly Today() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, LocalTimeZone).DateTime);

    /// <summary>A slot such as "13:00" as people write it: "1:00 PM".</summary>
    public static string DisplayTime(string slot) => TimeOnly.ParseExact(slot, "HH:mm").ToString("h:mm tt");

    /// <summary>The selections as an indented email list, or <paramref name="none"/>.</summary>
    public static string SelectionList(KitchenBooking booking, string none) =>
        booking.Selections.Count > 0
            ? string.Join(Environment.NewLine, booking.Selections.Select(selection => $"  - {selection}"))
            : $"  {none}";

    public static IEndpointRouteBuilder MapKitchenBookingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/kitchen-bookings", CreateBookingAsync)
            .WithTags("Kitchen")
            .RequireRateLimiting(ContactEndpoints.RateLimitPolicy)
            .WithName("CreateKitchenBooking")
            .WithSummary("Book a free on-site kitchen design visit with the chosen options");

        return endpoints;
    }

    private static async Task<Results<Ok<KitchenBookingCheckout>, NoContent, ValidationProblem, ProblemHttpResult>> CreateBookingAsync(
        KitchenBookingRequest request,
        HttpContext httpContext,
        AppDbContext db,
        UsCityDirectory cities,
        KitchenPayments payments,
        OfficeEmailSender emailSender,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();

        var phone = PhoneNumbers.Normalize(request.Phone);
        if (phone is null)
        {
            errors["phone"] = ["Phone must be a valid phone number, e.g. +17735550100."];
        }

        var earliest = Today().AddDays(LeadDays);
        if (request.Date < earliest)
        {
            errors["date"] = [$"Choose a date at least {LeadDays} days ahead ({earliest:MMMM d} or later)."];
        }

        if (!TimeSlots.Contains(request.Time))
        {
            errors["time"] = [$"Choose one of: {string.Join(", ", TimeSlots)}."];
        }

        var state = UsCityDirectory.FindState(request.State);
        var city = request.City.Trim();
        if (state is null)
        {
            errors["state"] = ["Choose a US state."];
        }
        else
        {
            // Unknown when the city service is down: accepted as typed rather than refusing the booking.
            var found = await cities.FindCityAsync(state, city, cancellationToken);
            if (found == "")
            {
                errors["city"] = [$"Choose a city in {state}."];
            }
            else if (found is not null)
            {
                city = found;
            }
        }

        // A promo code is checked before anything is saved, then redeemed for the booking's customer record.
        var promoTyped = string.IsNullOrWhiteSpace(request.PromoCode) ? null : request.PromoCode;
        if (promoTyped is not null && (await PromoCodes.CheckAsync(db, promoTyped, cancellationToken)).Error is { } promoProblem
            && promoProblem == PromoCodes.NotFoundMessage)
        {
            errors["promoCode"] = [promoProblem];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        RedeemResult? promo = null;
        Guid? customerId = null;
        if (promoTyped is not null)
        {
            var customer = await payments.FindOrCreateCustomerAsync(request.Name.Trim(), request.Email.Trim(), phone, cancellationToken);
            var redeemed = await PromoCodes.RedeemAsync(db, promoTyped, customer.Id, PromoCodes.ViaKitchenBooking, cancellationToken);
            if (redeemed.Code is null)
            {
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["promoCode"] = [redeemed.Error!] });
            }

            promo = redeemed;
            customerId = customer.Id;
        }
        else
        {
            // A customer who used a code earlier (e.g. at sign-up) and didn't type it again: the booking still counts
            // for whoever gave them the code, and keeps their discount.
            foreach (var known in new[]
            {
                (await payments.FindCustomerAsync(request.Email.Trim(), phone, cancellationToken))?.Id,
                await payments.FindLoginCustomerIdAsync(request.Email, phone, cancellationToken)
            })
            {
                if (known is { } id && await PromoCodes.FindForCustomerAsync(db, id, cancellationToken) is { } theirs)
                {
                    promo = theirs;
                    customerId = id;
                    break;
                }
            }
        }

        // With a deposit (set in the staff app, and Stripe set up), the booking waits for payment: staff only see it,
        // and the emails only go out, once Stripe says it's paid (KitchenPayments).
        var deposit = await payments.DepositCentsAsync(cancellationToken);
        var booking = new KitchenBooking
        {
            Name = request.Name.Trim(),
            Email = request.Email.Trim(),
            Phone = phone!,
            StreetAddress = request.StreetAddress.Trim(),
            City = city,
            State = state!,
            ZipCode = request.ZipCode.Trim(),
            AppointmentDate = request.Date,
            AppointmentTime = request.Time,
            Selections = request.Selections.Select(selection => $"{selection.Category.Trim()}: {selection.Option.Trim()}").ToList(),
            Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
            Status = deposit > 0 ? KitchenBookingStatus.AwaitingPayment : KitchenBookingStatus.Pending,
            DepositCents = deposit > 0 ? deposit : null,
            CustomerId = customerId,
            PromoCode = promo?.Code,
            PromoDiscountCents = promo?.DiscountCents
        };
        db.KitchenBookings.Add(booking);
        if (request.Push is { } push && push.HasKnownPushService())
        {
            db.WebPushSubscriptions.Add(new WebPushSubscription
            {
                Endpoint = push.Endpoint,
                P256dh = push.P256dh,
                Auth = push.Auth,
                KitchenBookingId = booking.Id
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        var logger = loggerFactory.CreateLogger("KitchenBooking");

        if (deposit > 0)
        {
            try
            {
                var checkoutUrl = await payments.StartCheckoutAsync(booking, payments.ReturnOrigin(httpContext), cancellationToken);
                logger.LogInformation("Kitchen booking {Id} is waiting for its deposit.", booking.Id);
                return TypedResults.Ok(new KitchenBookingCheckout(booking.Id, checkoutUrl, deposit));
            }
            catch (Stripe.StripeException exception)
            {
                logger.LogError(exception, "Stripe couldn't open the checkout for kitchen booking {Id}.", booking.Id);
                booking.Status = KitchenBookingStatus.Expired;
                await db.SaveChangesAsync(cancellationToken);
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status502BadGateway,
                    title: "The payment page couldn't be opened. Please try again.");
            }
        }

        logger.LogInformation("A kitchen design booking was received.");
        await SendReceivedEmailsAsync(booking, emailSender, logger, cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// "New booking" to the office and "we received your request" to the customer: when a booking is saved without a
    /// deposit, or when its deposit is paid. Mail problems are only logged; the booking stands.
    /// </summary>
    public static async Task SendReceivedEmailsAsync(KitchenBooking booking, OfficeEmailSender emailSender, ILogger logger, CancellationToken cancellationToken)
    {
        var deposit = booking is { PaidAt: not null, DepositCents: { } cents }
            ? $"{KitchenPayments.Money(cents)} paid on {booking.PaidAt:MMMM d, yyyy} (Stripe {booking.StripePaymentIntentId})"
            : null;
        try
        {
            var time = DisplayTime(booking.AppointmentTime);
            var selections = SelectionList(booking, "(none chosen)");
            await emailSender.SendAsync(
                $"Kitchen design booking: {booking.Name}, {booking.AppointmentDate:ddd MMM d} at {time}{(deposit is null ? "" : " (deposit paid)")}",
                $"""
                New "Schedule your free blueprint" booking from the Kitchen Design page.

                Visit: {booking.AppointmentDate:dddd, MMMM d, yyyy} at {time}
                Deposit: {deposit ?? "none"}
                Promo code: {PromoLine(booking) ?? "none"}

                Name:  {booking.Name}
                Email: {booking.Email}
                Phone: {booking.Phone}
                Address: {booking.AddressLine}

                Selections:
                {selections}

                Notes:
                {booking.Notes ?? "-"}

                Approve or decline it in the staff Calendar{(deposit is null ? "" : " (declining refunds the deposit)")}. Reply to this email to answer {booking.Name}.
                """,
                booking.Name,
                booking.Email,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Kitchen booking {Id} was saved but could not be emailed.", booking.Id);
        }

        // The customer's copy: what they asked for, the deposit they paid, and that the office will confirm the visit.
        try
        {
            await emailSender.SendToCustomerAsync(
                booking.Name,
                booking.Email,
                deposit is null ? "We received your kitchen design request" : "Your deposit is paid: we received your kitchen design request",
                CustomerEmail(booking, deposit),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Kitchen booking {Id} was saved but the customer's email could not be sent.", booking.Id);
        }
    }

    /// <summary>"JOE-7KQ4M2 ($500 off the project)", or null without a promo code.</summary>
    public static string? PromoLine(KitchenBooking booking) =>
        booking.PromoCode is null ? null : $"{booking.PromoCode} ({KitchenPayments.Money(booking.PromoDiscountCents ?? 0)} off the project)";

    private static string CustomerEmail(KitchenBooking booking, string? deposit)
    {
        var time = DisplayTime(booking.AppointmentTime);
        var selections = SelectionList(booking, "(none chosen yet; we'll go through the options with you at the visit)");
        var payment = deposit is null
            ? ""
            : $"""

              Payment confirmation
              Deposit: {deposit}
              If we can't schedule your visit, the deposit is refunded in full.

              """;
        return $"""
            Hi {booking.Name},

            Thank you for your kitchen design request. We've received it and will contact you shortly to confirm
            your appointment.
            {payment}
            Requested visit: {booking.AppointmentDate:dddd, MMMM d, yyyy} at {time}
            Address: {booking.AddressLine}{(PromoLine(booking) is { } promoLine ? $"{Environment.NewLine}Promo code: {promoLine}" : "")}

            Your selections:
            {selections}

            Your notes:
            {booking.Notes ?? "-"}

            This is not yet a confirmation of your appointment; you'll receive one from us once it's scheduled.
            To change anything, just reply to this email.

            Joevar
            """;
    }
}

/// <summary>A booking waiting for its deposit: send the customer to <see cref="CheckoutUrl"/> (Stripe's page).</summary>
public sealed record KitchenBookingCheckout(Guid BookingId, string CheckoutUrl, long DepositCents);

public sealed record KitchenBookingRequest
{
    [Required]
    [MaxLength(200)]
    public required string Name { get; init; }

    [Required]
    [EmailAddress]
    [MaxLength(320)]
    public required string Email { get; init; }

    [Required]
    [MaxLength(30)]
    public required string Phone { get; init; }

    /// <summary>Where the visit is: street and number, e.g. "1114 Circle Ave".</summary>
    [Required]
    [MaxLength(200)]
    public required string StreetAddress { get; init; }

    [Required]
    [MaxLength(100)]
    public required string City { get; init; }

    /// <summary>A US state's full name, e.g. "Illinois".</summary>
    [Required]
    [MaxLength(40)]
    public required string State { get; init; }

    /// <summary>A US ZIP code, "60130" or "60130-1234".</summary>
    [Required]
    [RegularExpression(@"^\s*\d{5}(-\d{4})?\s*$", ErrorMessage = "Enter a 5-digit ZIP code, e.g. 60130.")]
    public required string ZipCode { get; init; }

    /// <summary>The visit date, e.g. "2026-11-03".</summary>
    public required DateOnly Date { get; init; }

    /// <summary>One of the offered slots, e.g. "09:00".</summary>
    [Required]
    [MaxLength(5)]
    public required string Time { get; init; }

    [MaxLength(20)]
    public List<KitchenSelection> Selections { get; init; } = [];

    [MaxLength(4000)]
    public string? Notes { get; init; }

    /// <summary>
    /// This device's push subscription, when the customer asked to be notified of the decision on this booking. An
    /// unusable one is ignored rather than refusing the booking.
    /// </summary>
    public PushSubscriptionRequest? Push { get; init; }

    /// <summary>A promo code (<see cref="PromoCodes"/>), redeemed for this customer; 400 <c>promoCode</c> when it can't be.</summary>
    [MaxLength(40)]
    public string? PromoCode { get; init; }
}

public sealed record KitchenSelection
{
    /// <summary>The slider, e.g. "Quartz Countertops".</summary>
    [Required]
    [MaxLength(100)]
    public required string Category { get; init; }

    /// <summary>The chosen option's name.</summary>
    [Required]
    [MaxLength(200)]
    public required string Option { get; init; }
}
