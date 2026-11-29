using KSC.MeetingManagement.Application.Tenants;
using KSC.MeetingManagement.Domain.Audit;
using KSC.MeetingManagement.Domain.Identity;
using KSC.MeetingManagement.Domain.Tenants;
using KSC.MeetingManagement.Domain.Notifications;
using KSC.MeetingManagement.Domain.Meetings;
using Microsoft.EntityFrameworkCore;

namespace KSC.MeetingManagement.Infrastructure.Persistence;

public sealed class KscDbContext(DbContextOptions<KscDbContext> options, ITenantContext tenant) : DbContext(options)
{
    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<MembershipRow> Memberships => Set<MembershipRow>();

    public DbSet<User> Users => Set<User>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<Meeting> Meetings => Set<Meeting>();

    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();

    public DbSet<PresenceRecord> PresenceRecords => Set<PresenceRecord>();

    public DbSet<ProcessedMediaEvent> ProcessedMediaEvents => Set<ProcessedMediaEvent>();

    public DbSet<RoomEntry> RoomEntries => Set<RoomEntry>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();

    public DbSet<ActionItem> ActionItems => Set<ActionItem>();

    public DbSet<Resolution> Resolutions => Set<Resolution>();

    public DbSet<Minutes> Minutes => Set<Minutes>();

    public DbSet<AgendaItem> AgendaItems => Set<AgendaItem>();

    public DbSet<MeetingAttachment> Attachments => Set<MeetingAttachment>();

    public DbSet<Committee> Committees => Set<Committee>();

    public DbSet<MeetingNumberCounter> NumberCounters => Set<MeetingNumberCounter>();

    public DbSet<MeetingParticipant> Participants => Set<MeetingParticipant>();

    public DbSet<SearchIndexChange> SearchIndexChanges => Set<SearchIndexChange>();

    // Evaluated per context instance. Guid.Empty (no tenant resolved) matches nothing.
    private Guid CurrentTenantId => tenant.Tenant?.Id ?? Guid.Empty;

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        QueueSearchChanges();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        QueueSearchChanges();
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void QueueSearchChanges()
    {
        var pendingChanges = ChangeTracker.Entries()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToArray();
        foreach (var entry in pendingChanges)
        {
            if (!IsSearchableEntity(entry.Entity)) continue;
            var change = ToSearchChange(entry);
            if (change.TenantId == Guid.Empty || change.MeetingId == Guid.Empty) continue;
            SearchIndexChanges.Add(new SearchIndexChange { Id = Guid.NewGuid(), TenantId = change.TenantId, MeetingId = change.MeetingId });
        }
    }

    private static bool IsSearchableEntity(object entity) => entity is Meeting or Domain.Meetings.Minutes or MinutesVersion or MeetingAttachment;

    private (Guid TenantId, Guid MeetingId) ToSearchChange(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry)
    {
        var tenantProperty = entry.Metadata.FindProperty("TenantId");
        if (tenantProperty is null) return (Guid.Empty, Guid.Empty);
        var tenantValue = entry.Property("TenantId");
        var tenantId = (Guid)(tenantValue.CurrentValue ?? tenantValue.OriginalValue ?? Guid.Empty);
        var meetingId = entry.Entity switch
        {
            Meeting meeting => meeting.Id,
            Domain.Meetings.Minutes minutes => minutes.MeetingId,
            MinutesVersion version => TryGetTrackedMinutes(version.MinutesId)?.MeetingId ?? Guid.Empty,
            MeetingAttachment attachment => attachment.MeetingId,
            _ => Guid.Empty,
        };
        return (tenantId, meetingId);
    }

    private Domain.Meetings.Minutes? TryGetTrackedMinutes(Guid minutesId) => ChangeTracker.Entries<Domain.Meetings.Minutes>()
        .Select(entry => entry.Entity)
        .FirstOrDefault(minutes => minutes.Id == minutesId);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        // Identity tables are global (no tenant filter): they are what tenant resolution and sign-in are built from.
        modelBuilder.Entity<Tenant>(b =>
        {
            b.ToTable("tenants");
            b.HasKey(t => t.Id);
            b.Property(t => t.Id).ValueGeneratedNever();
            b.Property(t => t.Slug).HasMaxLength(100).IsRequired();
            b.Property(t => t.Name).HasMaxLength(300).IsRequired();
            b.Property(t => t.TimeZoneId).HasMaxLength(100).IsRequired();
            b.Property(t => t.Status).HasConversion<string>().HasMaxLength(20);
            b.HasIndex(t => t.Slug).IsUnique();
            b.Ignore(t => t.IsActive);
        });

        modelBuilder.Entity<MembershipRow>(b =>
        {
            b.ToTable("memberships");
            b.HasKey(m => new { m.TenantId, m.UserId });
            b.Property(m => m.Roles).HasMaxLength(500).IsRequired();
            b.Property(m => m.Status).HasConversion<string>().HasMaxLength(20);
            b.HasIndex(m => m.UserId);
        });

        modelBuilder.Entity<User>(b =>
        {
            b.ToTable("users");
            b.HasKey(u => u.Id);
            b.Property(u => u.Id).ValueGeneratedNever();
            b.Property(u => u.Email).HasMaxLength(User.MaxEmailLength).IsRequired();
            b.Property(u => u.DisplayName).HasMaxLength(User.MaxNameLength).IsRequired();
            b.Property(u => u.PasswordHash).HasMaxLength(300).IsRequired();
            b.Property(u => u.IsActive);
            b.Property(u => u.FailedLoginCount);
            b.Property(u => u.LockedUntilUtc);
            b.Property(u => u.CreatedAtUtc);
            b.Property(u => u.LastLoginAtUtc);
            b.HasIndex(u => u.Email).IsUnique();
        });

        modelBuilder.Entity<RefreshToken>(b =>
        {
            b.ToTable("refresh_tokens");
            b.HasKey(t => t.Id);
            b.Property(t => t.Id).ValueGeneratedNever();
            b.Property(t => t.UserId);
            b.Property(t => t.TokenHash).HasMaxLength(64).IsRequired();
            b.Property(t => t.CreatedAtUtc);
            b.Property(t => t.ExpiresAtUtc);
            b.Property(t => t.RevokedAtUtc);
            b.Property(t => t.Replaced);
            b.HasIndex(t => t.TokenHash).IsUnique();
            b.HasIndex(t => t.UserId);
        });

        modelBuilder.Entity<Meeting>(b =>
        {
            b.ToTable("meetings");
            b.HasKey(m => m.Id);
            b.Property(m => m.TenantId).IsRequired();
            b.Property(m => m.OrganizerId).IsRequired();
            b.Property(m => m.Title).HasMaxLength(300).IsRequired();
            b.Property(m => m.Description).HasMaxLength(RichTextContent.MaxStoredLength(Meeting.MaxDescriptionLength));
            b.Property(m => m.CancellationReason).HasMaxLength(RichTextContent.MaxStoredLength(Meeting.MaxCancellationReasonLength));
            b.Property(m => m.Mode).HasConversion<string>().HasMaxLength(20);
            b.Property(m => m.Status).HasConversion<string>().HasMaxLength(20);
            b.Property(m => m.Version).IsConcurrencyToken();
            b.Property(m => m.AgendaRevision).IsConcurrencyToken();
            b.HasIndex(m => new { m.TenantId, m.CommitteeId });
            b.Property(m => m.Number).HasMaxLength(32);
            b.HasIndex(m => new { m.TenantId, m.Number }).IsUnique();
            b.HasIndex(m => new { m.TenantId, m.StartUtc });
            b.HasIndex(m => new { m.TenantId, m.Status });

            // Defence in depth: tenant filtering never replaces authorization checks.
            b.HasQueryFilter(m => m.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<ChatMessage>(b =>
        {
            b.ToTable("chat_messages");
            b.HasKey(m => m.Id);
            b.Property(m => m.TenantId).IsRequired();
            b.Property(m => m.MeetingId).IsRequired();
            b.Property(m => m.Sequence);
            b.Property(m => m.SenderUserId);
            b.Property(m => m.Text).HasMaxLength(ChatMessage.MaxTextLength).IsRequired();
            b.Property(m => m.SentAtUtc);
            b.Property(m => m.Status).HasConversion<string>().HasMaxLength(20);
            b.Property(m => m.DeletedByUserId);
            b.Property(m => m.DeletedAtUtc);
            b.HasIndex(m => new { m.TenantId, m.MeetingId, m.Sequence }).IsUnique();
            b.HasQueryFilter(m => m.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<PresenceRecord>(b =>
        {
            b.ToTable("presence_records");
            b.HasKey(p => p.Id);
            b.Property(p => p.TenantId).IsRequired();
            b.Property(p => p.MeetingId).IsRequired();
            b.Property(p => p.Identity).HasMaxLength(128).IsRequired();
            b.Property(p => p.DisplayName).HasMaxLength(RoomEntry.MaxNameLength).IsRequired();
            b.Property(p => p.JoinedAtUtc);
            b.Property(p => p.LeftAtUtc);
            b.Ignore(p => p.IsOpen);
            b.HasIndex(p => new { p.TenantId, p.MeetingId, p.Identity });
            b.HasQueryFilter(p => p.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<ProcessedMediaEvent>(b =>
        {
            b.ToTable("processed_media_events");
            b.HasKey(p => p.Id);
            b.Property(p => p.TenantId).IsRequired();
            b.Property(p => p.EventId).HasMaxLength(128).IsRequired();
            b.Property(p => p.Type).HasMaxLength(40).IsRequired();
            b.Property(p => p.ReceivedAtUtc);
            b.HasIndex(p => new { p.TenantId, p.EventId }).IsUnique();
            b.HasQueryFilter(p => p.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<RoomEntry>(b =>
        {
            b.ToTable("room_entries");
            b.HasKey(e => e.Id);
            b.Property(e => e.TenantId).IsRequired();
            b.Property(e => e.MeetingId).IsRequired();
            b.Property(e => e.Identity).HasMaxLength(128).IsRequired();
            b.Property(e => e.Kind).HasConversion<string>().HasMaxLength(20);
            b.Property(e => e.DisplayName).HasMaxLength(RoomEntry.MaxNameLength).IsRequired();
            b.Property(e => e.Status).HasConversion<string>().HasMaxLength(20);
            b.Property(e => e.RequestedAtUtc);
            b.Property(e => e.DecidedAtUtc);
            b.Property(e => e.DecidedByUserId);
            b.Property(e => e.DecisionVersion).IsConcurrencyToken();
            b.HasIndex(e => new { e.TenantId, e.MeetingId, e.Identity }).IsUnique();
            b.HasQueryFilter(e => e.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<OutboxMessage>(b =>
        {
            b.ToTable("outbox_messages");
            b.HasKey(m => m.Id);
            b.Property(m => m.TenantId).IsRequired();
            b.Property(m => m.Kind).HasConversion<string>().HasMaxLength(30);
            b.Property(m => m.RecipientType).HasConversion<string>().HasMaxLength(20);
            b.Property(m => m.RecipientUserId);
            b.Property(m => m.RecipientAddress).HasMaxLength(320);
            b.Property(m => m.RecipientName).HasMaxLength(200);
            b.Property(m => m.Subject).HasMaxLength(200).IsRequired();
            b.Property(m => m.ProtectedBody).IsRequired();
            b.Property(m => m.DedupeKey).HasMaxLength(200).IsRequired();
            b.Property(m => m.CreatedAtUtc);
            b.Property(m => m.NextAttemptAtUtc);
            b.Property(m => m.Attempts);
            b.Property(m => m.Status).HasConversion<string>().HasMaxLength(20);
            b.Property(m => m.LockedUntilUtc);
            b.Property(m => m.SentAtUtc);
            b.Property(m => m.LastError).HasMaxLength(OutboxMessage.MaxErrorLength);
            b.Property(m => m.ClaimVersion).IsConcurrencyToken();
            b.HasIndex(m => new { m.TenantId, m.DedupeKey }).IsUnique();
            b.HasIndex(m => new { m.Status, m.NextAttemptAtUtc });
            b.HasQueryFilter(m => m.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<AuditEvent>(b =>
        {
            b.ToTable("audit_events");
            b.HasKey(e => e.Id);
            b.Property(e => e.TenantId).IsRequired();
            b.Property(e => e.OccurredAtUtc);
            b.Property(e => e.ActorType).HasConversion<string>().HasMaxLength(20);
            b.Property(e => e.ActorId);
            b.Property(e => e.Action).HasMaxLength(AuditEvent.MaxActionLength).IsRequired();
            b.Property(e => e.ResourceType).HasMaxLength(AuditEvent.MaxResourceTypeLength).IsRequired();
            b.Property(e => e.ResourceId);
            b.Property(e => e.Outcome).HasConversion<string>().HasMaxLength(20);
            b.Property(e => e.CorrelationId).HasMaxLength(64);
            b.Property(e => e.Detail).HasMaxLength(AuditEvent.MaxDetailLength);
            b.HasIndex(e => new { e.TenantId, e.OccurredAtUtc });
            b.HasIndex(e => new { e.TenantId, e.ResourceId });
            b.HasIndex(e => new { e.TenantId, e.ActorId });
            b.HasQueryFilter(e => e.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<ActionItem>(b =>
        {
            b.ToTable("action_items");
            b.HasKey(a => a.Id);
            b.Property(a => a.TenantId).IsRequired();
            b.Property(a => a.MeetingId).IsRequired();
            b.Property(a => a.ResolutionId);
            b.Property(a => a.Title).HasMaxLength(ActionItem.MaxTitleLength).IsRequired();
            b.Property(a => a.Description).HasMaxLength(RichTextContent.MaxStoredLength(ActionItem.MaxDescriptionLength));
            b.Property(a => a.Status).HasConversion<string>().HasMaxLength(20);
            b.Property(a => a.Note).HasMaxLength(RichTextContent.MaxStoredLength(ActionItem.MaxNoteLength));
            b.Property(a => a.LockVersion).IsConcurrencyToken();
            b.Ignore(a => a.IsActive);
            b.HasIndex(a => new { a.TenantId, a.MeetingId });
            b.HasIndex(a => new { a.TenantId, a.OwnerUserId, a.Status });
            b.HasIndex(a => new { a.TenantId, a.Status, a.DueDate });
            b.HasQueryFilter(a => a.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<Resolution>(b =>
        {
            b.ToTable("resolutions");
            b.HasKey(r => r.Id);
            b.Property(r => r.TenantId).IsRequired();
            b.Property(r => r.MeetingId).IsRequired();
            b.Property(r => r.Number);
            b.Property(r => r.Text).HasMaxLength(RichTextContent.MaxStoredLength(Resolution.MaxTextLength)).IsRequired();
            b.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
            b.Property(r => r.RevocationReason).HasMaxLength(RichTextContent.MaxStoredLength(Resolution.MaxReasonLength));
            b.Property(r => r.LockVersion).IsConcurrencyToken();
            b.HasIndex(r => new { r.TenantId, r.MeetingId, r.Number }).IsUnique();
            b.HasIndex(r => r.AgendaItemId);
            b.HasQueryFilter(r => r.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<Minutes>(b =>
        {
            b.ToTable("minutes");
            b.HasKey(m => m.Id);
            b.Property(m => m.TenantId).IsRequired();
            b.Property(m => m.MeetingId).IsRequired();
            b.Property(m => m.Status).HasConversion<string>().HasMaxLength(20);
            b.Property(m => m.LockVersion).IsConcurrencyToken();
            b.Ignore(m => m.CurrentVersion);
            b.HasIndex(m => new { m.TenantId, m.MeetingId }).IsUnique();
            b.HasMany(m => m.Versions).WithOne().HasForeignKey(v => v.MinutesId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(m => m.Transitions).WithOne().HasForeignKey(t => t.MinutesId).OnDelete(DeleteBehavior.Cascade);
            b.Navigation(m => m.Versions).UsePropertyAccessMode(PropertyAccessMode.Field);
            b.Navigation(m => m.Transitions).UsePropertyAccessMode(PropertyAccessMode.Field);
            b.HasQueryFilter(m => m.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<MinutesVersion>(b =>
        {
            b.ToTable("minutes_versions");
            b.HasKey(v => new { v.MinutesId, v.Number });
            b.Property(v => v.TenantId).IsRequired();
            b.Property(v => v.Content).IsRequired();
            b.Property(v => v.AuthorUserId);
            b.Property(v => v.CreatedAtUtc);
            b.HasQueryFilter(v => v.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<MinutesTransition>(b =>
        {
            b.ToTable("minutes_transitions");
            b.HasKey(t => t.Id);

            // Ids are created by the application; without this EF treats a child added to a loaded parent as existing and tries to UPDATE it.
            b.Property(t => t.Id).ValueGeneratedNever();
            b.Property(t => t.TenantId).IsRequired();
            b.Property(t => t.From).HasConversion<string>().HasMaxLength(20);
            b.Property(t => t.To).HasConversion<string>().HasMaxLength(20);
            b.Property(t => t.Comment).HasMaxLength(RichTextContent.MaxStoredLength(Domain.Meetings.Minutes.MaxCommentLength));
            b.Property(t => t.VersionNumber);
            b.Property(t => t.ActorUserId);
            b.Property(t => t.AtUtc);
            b.HasQueryFilter(t => t.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<AgendaItem>(b =>
        {
            b.ToTable("agenda_items");
            b.HasKey(i => i.Id);
            b.Property(i => i.TenantId).IsRequired();
            b.Property(i => i.MeetingId).IsRequired();
            b.Property(i => i.Order);
            b.Property(i => i.Title).HasMaxLength(AgendaItem.MaxTitleLength).IsRequired();
            b.Property(i => i.Description).HasMaxLength(RichTextContent.MaxStoredLength(AgendaItem.MaxDescriptionLength));
            b.HasIndex(i => new { i.TenantId, i.MeetingId, i.Order });
            b.HasQueryFilter(i => i.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<MeetingAttachment>(b =>
        {
            b.ToTable("meeting_attachments");
            b.HasKey(a => a.Id);
            b.Property(a => a.TenantId).IsRequired();
            b.Property(a => a.MeetingId).IsRequired();
            b.Property(a => a.FileName).HasMaxLength(200).IsRequired();
            b.Property(a => a.ContentType).HasMaxLength(150).IsRequired();
            b.Property(a => a.SizeBytes);
            b.Property(a => a.Sha256).HasMaxLength(64).IsRequired();
            b.Property(a => a.StorageKey).HasMaxLength(100).IsRequired();
            b.Property(a => a.UploadedBy);
            b.Property(a => a.UploadedAtUtc);
            b.HasIndex(a => new { a.TenantId, a.MeetingId });
            b.HasQueryFilter(a => a.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<Committee>(b =>
        {
            b.ToTable("committees");
            b.HasKey(c => c.Id);
            b.Property(c => c.TenantId).IsRequired();
            b.Property(c => c.Name).HasMaxLength(200).IsRequired();
            b.Property(c => c.Description).HasMaxLength(RichTextContent.MaxStoredLength(Committee.MaxDescriptionLength));
            b.HasIndex(c => new { c.TenantId, c.Name });
            b.HasMany(c => c.Members).WithOne().HasForeignKey(m => m.CommitteeId).OnDelete(DeleteBehavior.Cascade);
            b.Navigation(c => c.Members).UsePropertyAccessMode(PropertyAccessMode.Field);
            b.HasQueryFilter(c => c.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<CommitteeMember>(b =>
        {
            b.ToTable("committee_members");
            b.HasKey(m => new { m.CommitteeId, m.UserId });
            b.Property(m => m.TenantId).IsRequired();
            b.Property(m => m.Role).HasConversion<string>().HasMaxLength(20);
            b.HasQueryFilter(m => m.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<MeetingNumberCounter>(b =>
        {
            b.ToTable("meeting_number_counters");
            b.HasKey(c => new { c.TenantId, c.Year });
            b.Property(c => c.LastValue).IsConcurrencyToken();
        });

        modelBuilder.Entity<SearchIndexChange>(b =>
        {
            b.ToTable("search_index_changes");
            b.HasKey(change => change.Id);
            b.Property(change => change.TenantId).IsRequired();
            b.Property(change => change.MeetingId).IsRequired();
            b.HasIndex(change => new { change.TenantId, change.Id });
            b.HasQueryFilter(change => change.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<MeetingParticipant>(b =>
        {
            b.ToTable("meeting_participants");
            b.HasKey(p => p.Id);
            b.Property(p => p.TenantId).IsRequired();
            b.Property(p => p.MeetingId).IsRequired();
            b.Property(p => p.Kind).HasConversion<string>().HasMaxLength(20);
            b.Property(p => p.Status).HasConversion<string>().HasMaxLength(20);
            b.Property(p => p.WhiteboardPermissionGranted).IsRequired();
            b.Property(p => p.MicrophonePermissionGranted).IsRequired();
            b.Property(p => p.ScreenSharePermissionGranted).IsRequired();
            b.Property(p => p.FileSharePermissionGranted).IsRequired();
            b.Property(p => p.GuestName).HasMaxLength(200);
            b.Property(p => p.GuestEmail).HasMaxLength(320);
            b.Property(p => p.InviteTokenHash).HasMaxLength(64);
            b.HasIndex(p => new { p.TenantId, p.MeetingId });
            b.HasQueryFilter(p => p.TenantId == CurrentTenantId);
        });
    }
}
