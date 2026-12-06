using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : IdentityDbContext<AppUser>(options)
{
    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<Project> Projects => Set<Project>();

    public DbSet<ProjectItem> ProjectItems => Set<ProjectItem>();

    public DbSet<ProjectActivity> ProjectActivity => Set<ProjectActivity>();

    public DbSet<Contractor> Contractors => Set<Contractor>();

    public DbSet<ContactPhone> ContactPhones => Set<ContactPhone>();

    public DbSet<SmsConsent> SmsConsents => Set<SmsConsent>();

    public DbSet<Message> Messages => Set<Message>();

    public DbSet<ContactMessage> ContactMessages => Set<ContactMessage>();

    public DbSet<KitchenBooking> KitchenBookings => Set<KitchenBooking>();

    public DbSet<ContractorApplication> ContractorApplications => Set<ContractorApplication>();

    public DbSet<BathroomRequest> BathroomRequests => Set<BathroomRequest>();

    public DbSet<CustomerStage> CustomerStages => Set<CustomerStage>();

    public DbSet<CustomerStageCompletion> CustomerStageCompletions => Set<CustomerStageCompletion>();

    public DbSet<SiteSetting> SiteSettings => Set<SiteSetting>();

    public DbSet<PromoCodeType> PromoCodeTypes => Set<PromoCodeType>();

    public DbSet<PromoCode> PromoCodes => Set<PromoCode>();

    public DbSet<PromoCodeRedemption> PromoCodeRedemptions => Set<PromoCodeRedemption>();

    public DbSet<WebPushSubscription> WebPushSubscriptions => Set<WebPushSubscription>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<Customer>(customer =>
        {
            customer.Property(c => c.Name).HasMaxLength(200);
            customer.Property(c => c.Email).HasMaxLength(320);
            customer.Property(c => c.StripeCustomerId).HasMaxLength(64);
        });

        builder.Entity<CustomerStage>(stage =>
        {
            stage.Property(s => s.Name).HasMaxLength(100);
            stage.Property(s => s.Key).HasMaxLength(40);
            stage.HasIndex(s => s.Key).IsUnique();
            // The four stages the office started with; more are added in the staff app.
            stage.HasData(
                new CustomerStage { Id = new Guid("5a1f0c1e-0001-4000-8000-000000000001"), Name = "Paid Deposit", Position = 0, Key = CustomerStage.DepositKey, CreatedAt = new DateTimeOffset(2026, 11, 23, 0, 0, 0, TimeSpan.Zero) },
                new CustomerStage { Id = new Guid("5a1f0c1e-0002-4000-8000-000000000002"), Name = "Received Blueprint", Position = 1, CreatedAt = new DateTimeOffset(2026, 11, 23, 0, 0, 0, TimeSpan.Zero) },
                new CustomerStage { Id = new Guid("5a1f0c1e-0003-4000-8000-000000000003"), Name = "Installed Cabinets", Position = 2, CreatedAt = new DateTimeOffset(2026, 11, 23, 0, 0, 0, TimeSpan.Zero) },
                new CustomerStage { Id = new Guid("5a1f0c1e-0004-4000-8000-000000000004"), Name = "Installed Countertop", Position = 3, CreatedAt = new DateTimeOffset(2026, 11, 23, 0, 0, 0, TimeSpan.Zero) });
        });

        builder.Entity<CustomerStageCompletion>(completion =>
        {
            completion.HasKey(c => new { c.CustomerId, c.StageId });
            completion.Property(c => c.CompletedBy).HasMaxLength(256);
            completion.HasOne<Customer>().WithMany(c => c.StageCompletions).HasForeignKey(c => c.CustomerId).OnDelete(DeleteBehavior.Cascade);
            completion.HasOne(c => c.Stage).WithMany().HasForeignKey(c => c.StageId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<PromoCodeType>(type =>
        {
            type.Property(t => t.Name).HasMaxLength(100);
            type.Property(t => t.CreatedBy).HasMaxLength(256);
            type.HasIndex(t => t.CreatedAt);
        });

        builder.Entity<PromoCode>(promo =>
        {
            promo.HasOne(p => p.Type).WithMany(t => t.Codes).HasForeignKey(p => p.TypeId).OnDelete(DeleteBehavior.Restrict);
            promo.Property(p => p.Code).HasMaxLength(20);
            promo.HasIndex(p => p.Code).IsUnique();
            promo.Property(p => p.AssignedName).HasMaxLength(200);
            promo.Property(p => p.AssignedPhone).HasMaxLength(30);
            promo.Property(p => p.AssignedEmail).HasMaxLength(320);
            promo.Property(p => p.Note).HasMaxLength(1000);
            promo.Property(p => p.CreatedBy).HasMaxLength(256);
            promo.HasIndex(p => p.CreatedAt);
        });

        builder.Entity<PromoCodeRedemption>(use =>
        {
            use.Property(u => u.Via).HasMaxLength(40);
            use.Property(u => u.PaidBy).HasMaxLength(256);
            // One code per customer; a code itself can be used by any number of customers.
            use.HasIndex(u => u.CustomerId).IsUnique();
            use.HasIndex(u => new { u.PromoCodeId, u.RedeemedAt });
            use.HasOne(u => u.PromoCode).WithMany(p => p.Redemptions).HasForeignKey(u => u.PromoCodeId).OnDelete(DeleteBehavior.Restrict);
            use.HasOne(u => u.Customer).WithMany().HasForeignKey(u => u.CustomerId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<SiteSetting>(setting =>
        {
            setting.HasKey(s => s.Key);
            setting.Property(s => s.Key).HasMaxLength(100);
            setting.Property(s => s.Value).HasMaxLength(2000);
            setting.Property(s => s.UpdatedBy).HasMaxLength(256);
        });

        builder.Entity<Project>(project =>
        {
            project.Property(p => p.Name).HasMaxLength(200);
            project.Property(p => p.Address).HasMaxLength(500);
            project.Property(p => p.Status).HasConversion<string>().HasMaxLength(20);
            project.PrimitiveCollection(p => p.Types).ElementType().HasConversion<string>();
            project.HasOne(p => p.Customer).WithMany(c => c.Projects).OnDelete(DeleteBehavior.Restrict);
            project.HasOne(p => p.Owner).WithMany().HasForeignKey(p => p.OwnerId).OnDelete(DeleteBehavior.SetNull);
            project.HasMany(p => p.Contributors).WithMany().UsingEntity(join => join.ToTable("ProjectContributors"));
            project.HasIndex(p => p.LastActivityAt);
            project.ToTable(table => table.HasCheckConstraint(
                "CK_Projects_Timeline",
                "\"EndsAt\" IS NULL OR \"StartsAt\" IS NULL OR \"EndsAt\" >= \"StartsAt\""));
        });

        builder.Entity<ProjectItem>(item =>
        {
            item.Property(i => i.Work).HasMaxLength(500);
            item.Property(i => i.Type).HasConversion<string>().HasMaxLength(20);
            item.Property(i => i.Status).HasConversion<string>().HasMaxLength(20);
            item.HasOne(i => i.Project).WithMany(p => p.Items).OnDelete(DeleteBehavior.Cascade);
            item.HasMany(i => i.Assignees).WithMany().UsingEntity(join => join.ToTable("ProjectItemAssignees"));
            item.HasIndex(i => new { i.ProjectId, i.CreatedAt });
        });

        builder.Entity<ProjectActivity>(activity =>
        {
            activity.Property(a => a.Kind).HasConversion<string>().HasMaxLength(20);
            activity.Property(a => a.AuthorName).HasMaxLength(200);
            activity.Property(a => a.Text).HasMaxLength(4000);
            activity.HasOne(a => a.Project).WithMany(p => p.Activity).OnDelete(DeleteBehavior.Cascade);
            activity.HasOne<AppUser>().WithMany().HasForeignKey(a => a.AuthorUserId).OnDelete(DeleteBehavior.SetNull);
            activity.HasIndex(a => new { a.ProjectId, a.CreatedAt });
            activity.HasIndex(a => a.CreatedAt);
        });

        builder.Entity<Contractor>(contractor =>
        {
            contractor.Property(c => c.Name).HasMaxLength(200);
            contractor.Property(c => c.CompanyName).HasMaxLength(200);
            contractor.Property(c => c.Email).HasMaxLength(320);
            contractor.PrimitiveCollection(c => c.Trades).ElementType().HasConversion<string>();
        });

        builder.Entity<ContactPhone>(phone =>
        {
            phone.Property(p => p.Number).HasMaxLength(20);
            phone.HasIndex(p => p.Number);
            // One phone per customer or contractor (unique FK indexes).
            phone.HasOne(p => p.Customer).WithOne(c => c.Phone).HasForeignKey<ContactPhone>(p => p.CustomerId).OnDelete(DeleteBehavior.Cascade);
            phone.HasOne(p => p.Contractor).WithOne(c => c.Phone).HasForeignKey<ContactPhone>(p => p.ContractorId).OnDelete(DeleteBehavior.Cascade);
            phone.ToTable(table => table.HasCheckConstraint(
                "CK_ContactPhones_SingleOwner",
                "(\"CustomerId\" IS NULL) <> (\"ContractorId\" IS NULL)"));
        });

        builder.Entity<SmsConsent>(consent =>
        {
            consent.Property(c => c.Status).HasConversion<string>().HasMaxLength(20);
            consent.Property(c => c.Source).HasConversion<string>().HasMaxLength(20);
            consent.Property(c => c.PhoneNumber).HasMaxLength(20);
            consent.Property(c => c.Evidence).HasMaxLength(2000);
            consent.Property(c => c.EvidenceVersion).HasMaxLength(40);
            consent.Property(c => c.SourceUrl).HasMaxLength(500);
            consent.Property(c => c.IpAddress).HasMaxLength(45);
            consent.HasIndex(c => new { c.PhoneNumber, c.RecordedAt });
            consent.HasIndex(c => new { c.ContactPhoneId, c.RecordedAt });
            consent.HasOne(c => c.ContactPhone).WithMany(p => p.Consents).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ContractorApplication>(application =>
        {
            application.Property(a => a.Email).HasMaxLength(320);
            application.Property(a => a.FullName).HasMaxLength(200);
            application.Property(a => a.CompanyName).HasMaxLength(200);
            application.PrimitiveCollection(a => a.Professions).ElementType().HasConversion<string>();
            application.Property(a => a.State).HasMaxLength(40);
            application.Property(a => a.City).HasMaxLength(100);
            application.Property(a => a.StreetAddress).HasMaxLength(200);
            application.Property(a => a.ZipCode).HasMaxLength(10);
            application.HasIndex(a => a.CreatedAt);
        });

        builder.Entity<WebPushSubscription>(subscription =>
        {
            subscription.Property(s => s.Endpoint).HasMaxLength(1000);
            subscription.Property(s => s.P256dh).HasMaxLength(200);
            subscription.Property(s => s.Auth).HasMaxLength(100);
            subscription.HasIndex(s => s.Endpoint);
            subscription.HasOne<AppUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            subscription.HasOne<KitchenBooking>().WithMany().HasForeignKey(s => s.KitchenBookingId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<KitchenBooking>(booking =>
        {
            booking.Property(b => b.Name).HasMaxLength(200);
            booking.Property(b => b.Email).HasMaxLength(320);
            booking.Property(b => b.Phone).HasMaxLength(20);
            booking.Property(b => b.StreetAddress).HasMaxLength(200);
            booking.Property(b => b.City).HasMaxLength(100);
            booking.Property(b => b.State).HasMaxLength(40);
            booking.Property(b => b.ZipCode).HasMaxLength(10);
            booking.Property(b => b.PromoCode).HasMaxLength(20);
            booking.Property(b => b.AppointmentTime).HasMaxLength(5);
            booking.Property(b => b.Notes).HasMaxLength(4000);
            booking.Property(b => b.Status).HasConversion<string>().HasMaxLength(20);
            booking.Property(b => b.DecidedBy).HasMaxLength(256);
            booking.Property(b => b.StripeCheckoutSessionId).HasMaxLength(255);
            booking.Property(b => b.StripePaymentIntentId).HasMaxLength(255);
            booking.HasOne<Customer>().WithMany().HasForeignKey(b => b.CustomerId).OnDelete(DeleteBehavior.SetNull);
            booking.HasIndex(b => b.StripeCheckoutSessionId);
            booking.HasIndex(b => b.Status);
            booking.HasIndex(b => b.AppointmentDate);
            booking.HasIndex(b => b.CreatedAt);
        });

        builder.Entity<BathroomRequest>(request =>
        {
            request.Property(r => r.Package).HasMaxLength(40);
            request.Property(r => r.PackageName).HasMaxLength(100);
            request.Property(r => r.Name).HasMaxLength(200);
            request.Property(r => r.Email).HasMaxLength(320);
            request.Property(r => r.Phone).HasMaxLength(20);
            request.Property(r => r.StreetAddress).HasMaxLength(200);
            request.Property(r => r.City).HasMaxLength(100);
            request.Property(r => r.State).HasMaxLength(40);
            request.Property(r => r.ZipCode).HasMaxLength(10);
            request.Property(r => r.LengthFeet).HasPrecision(5, 1);
            request.Property(r => r.WidthFeet).HasPrecision(5, 1);
            request.Property(r => r.Timeline).HasMaxLength(40);
            request.Property(r => r.Goals).HasMaxLength(4000);
            request.HasMany(r => r.Photos).WithOne().HasForeignKey(p => p.BathroomRequestId).OnDelete(DeleteBehavior.Cascade);
            request.HasIndex(r => r.CreatedAt);
        });

        builder.Entity<BathroomRequestPhoto>(photo =>
        {
            photo.Property(p => p.FileName).HasMaxLength(200);
            photo.Property(p => p.ContentType).HasMaxLength(20);
            photo.ToTable("BathroomRequestPhotos");
        });

        builder.Entity<ContactMessage>(contact =>
        {
            contact.Property(c => c.Name).HasMaxLength(200);
            contact.Property(c => c.Email).HasMaxLength(320);
            contact.Property(c => c.Phone).HasMaxLength(20);
            contact.Property(c => c.Body).HasMaxLength(4000);
            contact.HasIndex(c => c.CreatedAt);
        });

        builder.Entity<Message>(message =>
        {
            message.Property(m => m.Direction).HasConversion<string>().HasMaxLength(20);
            message.Property(m => m.From).HasMaxLength(20);
            message.Property(m => m.To).HasMaxLength(20);
            message.Property(m => m.TwilioSid).HasMaxLength(64);
            message.Property(m => m.Status).HasMaxLength(30);
            message.HasIndex(m => m.TwilioSid).IsUnique();
            message.HasIndex(m => new { m.ContactPhoneId, m.CreatedAt });
            message.HasOne(m => m.ContactPhone).WithMany().OnDelete(DeleteBehavior.SetNull);
            message.HasOne(m => m.Project).WithMany().OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<AppUser>(user =>
        {
            user.Property(u => u.DisplayName).HasMaxLength(200);
            user.HasOne(u => u.Customer).WithMany().OnDelete(DeleteBehavior.SetNull);
            user.HasOne(u => u.Contractor).WithMany().OnDelete(DeleteBehavior.SetNull);
        });

        // Fixed IDs and stamps keep the seed stable, so migrations don't re-insert roles.
        builder.Entity<IdentityRole>().HasData(AppRoles.All.Select(role => new IdentityRole
        {
            Id = $"role-{role.ToLowerInvariant()}",
            Name = role,
            NormalizedName = role.ToUpperInvariant(),
            ConcurrencyStamp = $"role-{role.ToLowerInvariant()}"
        }));
    }
}
