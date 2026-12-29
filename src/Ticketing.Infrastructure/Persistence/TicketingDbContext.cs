using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Abstractions;
using Ticketing.Domain.Admin;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Idempotency;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Organizations;
using Ticketing.Domain.Partners;
using Ticketing.Domain.Payments;
using Ticketing.Domain.Pricing;
using Ticketing.Domain.Reconciliation;
using Ticketing.Domain.Reporting;
using Ticketing.Domain.Sharding;
using Ticketing.Domain.Tickets;
using Ticketing.Domain.Venues;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Infrastructure.Persistence;

/// <summary>
/// Write-side data access. Hot paths (holds, redemption, availability) bypass this and use
/// Dapper with hand-written SQL instead (CLAUDE.md).
/// </summary>
public sealed class TicketingDbContext : DbContext
{
    private readonly ITenantContext _tenantContext;

    /// <param name="options">Provider options supplied by dependency injection.</param>
    /// <param name="tenantContext">The organization the current caller acts for.</param>
    public TicketingDbContext(DbContextOptions<TicketingDbContext> options, ITenantContext tenantContext)
        : base(options)
    {
        _tenantContext = tenantContext;
    }

    /// <summary>Tenants.</summary>
    public DbSet<Organization> Organizations => Set<Organization>();

    /// <summary>Venues.</summary>
    public DbSet<Venue> Venues => Set<Venue>();

    /// <summary>Routes to market. Every sale belongs to one (spec section 8).</summary>
    public DbSet<Channel> Channels => Set<Channel>();

    /// <summary>Resellers that sell through their own channel (spec section 12.6).</summary>
    public DbSet<Partner> Partners => Set<Partner>();

    /// <summary>Events owed to subscribers, with their retry state (spec section 8).</summary>
    public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();

    /// <summary>Daily sales summaries that reports read instead of the order tables.</summary>
    public DbSet<SalesRollup> SalesRollups => Set<SalesRollup>();

    /// <summary>Reconciliation discrepancies awaiting Finance (spec section 12.7).</summary>
    public DbSet<ReconciliationFinding> ReconciliationFindings => Set<ReconciliationFinding>();

    /// <summary>Sellable products.</summary>
    public DbSet<Product> Products => Set<Product>();

    /// <summary>Admission categories, with base prices, belonging to products.</summary>
    public DbSet<TicketType> TicketTypes => Set<TicketType>();

    /// <summary>Dated occurrences of products.</summary>
    public DbSet<Slot> Slots => Set<Slot>();

    /// <summary>Sellable units per slot, with their held and sold counters.</summary>
    /// <remarks>
    /// Read through here; never counter-updated through here. Invariant 1 routes every change
    /// through <c>InventoryRepository</c>'s conditional SQL, and the mapping forbids EF Core from
    /// writing the counters on update at all.
    /// </remarks>
    public DbSet<InventoryPool> InventoryPools => Set<InventoryPool>();

    /// <summary>Short-lived claims on a slot's units.</summary>
    public DbSet<Hold> Holds => Set<Hold>();

    /// <summary>Administrator-configured pricing rules, per product.</summary>
    public DbSet<PriceRule> PriceRules => Set<PriceRule>();

    /// <summary>Uses of promotional codes, one row per order that used one.</summary>
    public DbSet<PromoCodeRedemption> PromoCodeRedemptions => Set<PromoCodeRedemption>();

    /// <summary>Shopping baskets, each owning the holds protecting its items.</summary>
    public DbSet<Cart> Carts => Set<Cart>();

    /// <summary>Orders, with prices frozen at checkout.</summary>
    public DbSet<Order> Orders => Set<Order>();

    /// <summary>Payments at external providers. Never card data.</summary>
    public DbSet<Payment> Payments => Set<Payment>();

    /// <summary>Cancelled slots and how far their clean-up has got (spec section 11).</summary>
    public DbSet<SlotCancellation> SlotCancellations => Set<SlotCancellation>();

    /// <summary>Admissions moved between slots (spec section 11).</summary>
    public DbSet<Exchange> Exchanges => Set<Exchange>();

    /// <summary>Money returned for specific tickets (spec section 11).</summary>
    public DbSet<Refund> Refunds => Set<Refund>();

    /// <summary>Issued admissions, one row per unit.</summary>
    public DbSet<Ticket> Tickets => Set<Ticket>();

    /// <summary>Every scan, accepted or not (spec section 10).</summary>
    public DbSet<Redemption> Redemptions => Set<Redemption>();

    /// <summary>Per-organization barcode signing keys (ADR 0008).</summary>
    public DbSet<OrganizationSigningKey> OrganizationSigningKeys => Set<OrganizationSigningKey>();

    /// <summary>Received provider events, deduplicated by the provider's event id.</summary>
    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

    /// <summary>What each person may do inside the organization.</summary>
    public DbSet<AppUser> AppUsers => Set<AppUser>();

    /// <summary>Append-only audit log.</summary>
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    /// <summary>Events awaiting dispatch by the worker.</summary>
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    /// <summary>Stored responses for replayed idempotent requests.</summary>
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    /// <summary>What orders here are still waiting for from other databases.</summary>
    public DbSet<ShardTask> ShardTasks => Set<ShardTask>();

    /// <summary>What was carried out here for orders in other databases.</summary>
    public DbSet<ShardTaskReceipt> ShardTaskReceipts => Set<ShardTaskReceipt>();

    /// <summary>
    /// The organization scoping every query. Read by the global query filters, which EF Core
    /// evaluates against the live context rather than capturing the value at model build
    /// time.
    /// </summary>
    internal Guid CurrentOrganizationId => _tenantContext.OrganizationId;

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(TicketingDbContext).Assembly);

        // Tenant scoping is enforced here, in the data layer, rather than in controllers, so
        // a forgotten Where clause cannot leak another organization's rows
        // (docs/design/phase1.md section 5).
        //
        // The filters close over `this`, so EF re-reads CurrentOrganizationId on every query
        // instead of baking the value in when the model is built.
        //
        // With no authenticated tenant the id is Guid.Empty, which matches no rows. Failing
        // closed is deliberate: cross-tenant jobs such as the outbox dispatcher must opt out
        // explicitly with IgnoreQueryFilters(), and if they forget, they process nothing
        // rather than processing everything.
        modelBuilder.Entity<Organization>().HasQueryFilter(o => o.Id == CurrentOrganizationId);
        modelBuilder.Entity<Venue>().HasQueryFilter(v => v.OrganizationId == CurrentOrganizationId);

        // Channels are filtered for administration. Resolving the channel a caller's token names
        // deliberately bypasses it, because the selling paths include ones with no ambient
        // tenant; that query binds the organization explicitly instead (see ChannelRepository).
        modelBuilder.Entity<Channel>().HasQueryFilter(c => c.OrganizationId == CurrentOrganizationId);

        // Partners are filtered for administration. Reading one's webhook for delivery bypasses
        // it, because the worker has no tenant; that query binds the organization explicitly.
        modelBuilder.Entity<Partner>().HasQueryFilter(p => p.OrganizationId == CurrentOrganizationId);

        // Webhook deliveries are filtered for the admin API. The worker's fan-out and dispatch
        // passes bypass it deliberately -- they run for every tenant at once and carry the
        // organization on each row, so nothing downstream has to infer it.
        modelBuilder.Entity<WebhookDelivery>()
            .HasQueryFilter(d => d.OrganizationId == CurrentOrganizationId);

        // Rollups are filtered for anything that reads them through EF. The reports and the
        // rebuild are hand-written SQL on their own connections and scope by an explicit
        // parameter, as every other Dapper path in this system does.
        modelBuilder.Entity<SalesRollup>()
            .HasQueryFilter(r => r.OrganizationId == CurrentOrganizationId);

        // Findings are filtered for the admin read. The daily job bypasses it deliberately: it
        // compares every tenant's records against the provider in one pass, and attributes each
        // finding from the row it came from.
        modelBuilder.Entity<ReconciliationFinding>()
            .HasQueryFilter(f => f.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<Product>().HasQueryFilter(p => p.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<TicketType>().HasQueryFilter(t => t.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<Slot>().HasQueryFilter(s => s.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<InventoryPool>().HasQueryFilter(p => p.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<Hold>().HasQueryFilter(h => h.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<PriceRule>().HasQueryFilter(r => r.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<PromoCodeRedemption>().HasQueryFilter(r => r.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<Cart>().HasQueryFilter(c => c.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<Order>().HasQueryFilter(o => o.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<Payment>().HasQueryFilter(p => p.OrganizationId == CurrentOrganizationId);

        // Tickets are tenant-filtered like everything else a client reads. The gate's own lookup
        // deliberately bypasses this: a scanner presents a code and no tenant, so the redemption
        // statement resolves the organization *from* the ticket rather than requiring it up
        // front. That path is raw SQL in TicketRepository, which is also what invariant 2 needs.
        modelBuilder.Entity<Ticket>().HasQueryFilter(t => t.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<Refund>().HasQueryFilter(r => r.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<Exchange>().HasQueryFilter(e => e.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<SlotCancellation>()
            .HasQueryFilter(c => c.OrganizationId == CurrentOrganizationId);

        // Signing keys are filtered for ordinary reads, but verification deliberately bypasses
        // it: a gate presents a token carrying a key id and no tenant, so the key is resolved
        // before the organization is known. A forged key id simply fails the signature check,
        // which is what grants anything here (ADR 0008).
        modelBuilder.Entity<OrganizationSigningKey>()
            .HasQueryFilter(k => k.OrganizationId == CurrentOrganizationId);

        // Redemptions are not tenant-filtered. A scan that matched no ticket has no tenant to
        // attribute it to, so the row carries Guid.Empty, and filtering would make those rows
        // invisible to the gate report they exist for. Reads for a tenant filter explicitly.
        modelBuilder.Entity<Redemption>().HasQueryFilter(null);

        // InboxMessage has no tenant filter, and deliberately so: a provider webhook arrives
        // authenticated by signature rather than by a tenant token, so which organization it
        // concerns is not known until its payment is looked up. Filtering it would mean deciding
        // the tenant before the data says what it is.
        modelBuilder.Entity<AppUser>().HasQueryFilter(u => u.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<AuditEntry>().HasQueryFilter(a => a.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<OutboxMessage>().HasQueryFilter(m => m.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<ShardTask>().HasQueryFilter(t => t.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<ShardTaskReceipt>().HasQueryFilter(r => r.OrganizationId == CurrentOrganizationId);
        modelBuilder.Entity<IdempotencyRecord>().HasQueryFilter(r => r.OrganizationId == CurrentOrganizationId);

        base.OnModelCreating(modelBuilder);
    }

    /// <inheritdoc />
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        // CLAUDE.md: money is decimal(19,4), never float. Setting it as a convention means a
        // new decimal property cannot silently land on the provider default.
        configurationBuilder.Properties<decimal>().HavePrecision(19, 4);

        // Strings default to a bounded length so nothing becomes nvarchar(max) by accident.
        configurationBuilder.Properties<string>().HaveMaxLength(256);

        base.ConfigureConventions(configurationBuilder);
    }
}
