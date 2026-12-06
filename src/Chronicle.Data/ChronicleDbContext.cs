using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace Chronicle.Data
{
    public class ChronicleDbContext : DbContext
    {
        public ChronicleDbContext(DbContextOptions<ChronicleDbContext> options)
            : base(options)
        {
        }

        // ── NormalizedName sync ──────────────────────────────────────────────────
        // Confirmed directly (2026-08-03): NormalizedName was populated on 1 of 40,709
        // existing media_items rows. It was only ever set by a handful of call sites that
        // remembered to do it (MediaService.CreateAsync, MergeService, two spots in
        // FileScanService) out of 20+ places across the codebase that set or change a
        // MediaItem's Name — every other call site silently left it stale or null, which
        // is exactly why FindByTitleAsync's own NormalizedName fallback tier, and the
        // collection-stub dedup check in MovieCollectionService, could never rely on it.
        // Rather than track down and fix every current and future call site (an
        // unwinnable game — the next new creation path would just reintroduce the same
        // gap), this keeps it in sync centrally: any MediaItem that's Added or Modified
        // gets NormalizedName recomputed from its current Name right before the write
        // actually happens, no matter which service/controller/plugin touched it.
        //
        // NormalizedNameLoose (2026-09-03) rides along on the exact same hook and for the
        // exact same reason — PersonResolutionService.ResolvePersonOnlyAsync's loose-name
        // fallback (added to catch "Cee Lo Green" vs. "CeeLo Green") needs it kept in sync
        // for every MediaItem, not just people, without a second call-site hunt.
        //
        // UpdatedAt (2026-09-18) rides along here too, for a related reason: it was only ever
        // given HasDefaultValueSql("CURRENT_TIMESTAMP") — applied on INSERT only, never touched
        // again by any of the 20+ call sites that modify a MediaItem afterward, so the column
        // had been silently lying (still showing creation time) for every item ever updated
        // since it was first added. This is the same "unwinnable game of hunting down every
        // call site" NormalizedName already solved centrally, and it's now load-bearing: the
        // Kodi scraper addons' refresh-push feature (kodi-refresh-signal) compares this against
        // each device's own kodi_library_ids.UpdatedAt (already bumped on every ordinary scrape
        // via report-kodi-id) to decide whether a device's already-scraped copy is stale.
        public override int SaveChanges(bool acceptAllChangesOnSuccess)
        {
            SyncMediaItemBookkeeping();
            SyncPersonNameKeys();
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }

        public override Task<int> SaveChangesAsync(
            bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            SyncMediaItemBookkeeping();
            SyncPersonNameKeys();
            return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }

        /// <summary>
        /// Keeps <see cref="PersonNameKeys"/> current for every person named, renamed or given an alias, whichever code did it,
        /// in the same save. A missing key would let a second record be created for someone already here.
        /// </summary>
        private void SyncPersonNameKeys()
        {
            var named = ChangeTracker.Entries<MediaItem>()
                .Where(e => e.State == EntityState.Added ||
                            (e.State == EntityState.Modified && e.Property(m => m.Name).IsModified))
                .Select(e => e.Entity).ToList();
            var aliases = ChangeTracker.Entries<MediaItemAlias>()
                .Where(e => e.State is EntityState.Added or EntityState.Modified)
                .Select(e => e.Entity).ToList();
            if (named.Count == 0 && aliases.Count == 0) return;

            var personTypes = MediaTypes.Where(t => t.IsPersonType).Select(t => t.Id).ToHashSet();
            foreach (var t in ChangeTracker.Entries<MediaType>().Where(e => e.Entity.IsPersonType))
                personTypes.Add(t.Entity.Id);
            bool IsPerson(MediaItem m) => m.MediaType?.IsPersonType ?? personTypes.Contains(m.MediaTypeId);

            var pending = ChangeTracker.Entries<PersonNameKey>().Select(e => e.Entity).ToList();

            void Add(MediaItem? person, int personId, string name)
            {
                var wanted = Core.Helpers.PersonNameKeys.For(name);
                if (wanted.Count == 0) return;
                var have = pending.Where(k => person is not null ? ReferenceEquals(k.Person, person) || (personId > 0 && k.PersonItemId == personId)
                                                                : k.PersonItemId == personId)
                    .Select(k => k.Key).ToHashSet(StringComparer.Ordinal);
                var stored = person is null || Entry(person).State != EntityState.Added;
                if (stored && personId > 0)
                    have.UnionWith(Set<PersonNameKey>().AsNoTracking().Where(k => k.PersonItemId == personId).Select(k => k.Key));
                foreach (var key in wanted.Where(k => !have.Contains(k)))
                {
                    var row = person is null ? new PersonNameKey { PersonItemId = personId, Key = key } : new PersonNameKey { Person = person, Key = key };
                    Set<PersonNameKey>().Add(row);
                    pending.Add(row);
                }
            }

            foreach (var item in named.Where(IsPerson))
                Add(item, Entry(item).State == EntityState.Added ? 0 : item.Id, item.Name);

            foreach (var alias in aliases)
            {
                var item = alias.MediaItem ?? MediaItems.Local.FirstOrDefault(m => m.Id == alias.MediaItemId);
                if (item is not null)
                {
                    if (IsPerson(item)) Add(item, Entry(item).State == EntityState.Added ? 0 : item.Id, alias.Alias);
                }
                else if (MediaItems.Any(m => m.Id == alias.MediaItemId && personTypes.Contains(m.MediaTypeId)))
                    Add(null, alias.MediaItemId, alias.Alias);
            }
        }

        private void SyncMediaItemBookkeeping()
        {
            foreach (var entry in ChangeTracker.Entries<MediaItem>())
            {
                if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;

                var normalized = MediaItemNormalizer.NormalizeName(entry.Entity.Name);
                if (entry.Entity.NormalizedName != normalized)
                    entry.Entity.NormalizedName = normalized;

                var normalizedLoose = MediaItemNormalizer.NormalizeNameLoose(entry.Entity.Name);
                if (entry.Entity.NormalizedNameLoose != normalizedLoose)
                    entry.Entity.NormalizedNameLoose = normalizedLoose;

                // Modified only -- a brand-new item has nothing for a device to have already
                // scraped yet, so it can never legitimately need a "refresh" push; leaving
                // UpdatedAt at its own CURRENT_TIMESTAMP insert default (rather than setting it
                // again here, redundantly, to the same effective moment) keeps this block's own
                // job singular: catching CHANGES to something that already existed.
                if (entry.State == EntityState.Modified)
                    entry.Entity.UpdatedAt = DateTime.UtcNow;
            }
        }

        public DbSet<User> Users => Set<User>();
        public DbSet<UserContact> UserContacts => Set<UserContact>();
        public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
        public DbSet<Notification> Notifications => Set<Notification>();
        public DbSet<MediaItemRelatedFile> MediaItemRelatedFiles => Set<MediaItemRelatedFile>();
        public DbSet<MediaType> MediaTypes => Set<MediaType>();
        public DbSet<MediaItem> MediaItems => Set<MediaItem>();
        public DbSet<MediaExternalId> MediaExternalIds => Set<MediaExternalId>();
        public DbSet<MediaItemKnownFileName> MediaItemKnownFileNames => Set<MediaItemKnownFileName>();
        public DbSet<UserLibrary> UserLibraries => Set<UserLibrary>();
        public DbSet<InteractionEvent> InteractionEvents => Set<InteractionEvent>();
        public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
        public DbSet<Plugin> Plugins => Set<Plugin>();
        public DbSet<MediaList> MediaLists => Set<MediaList>();
        public DbSet<MediaListItem> MediaListItems => Set<MediaListItem>();
        public DbSet<DeviceAuthCode> DeviceAuthCodes => Set<DeviceAuthCode>();
        public DbSet<AppSetting> AppSettings => Set<AppSetting>();
        public DbSet<BackgroundTask> BackgroundTasks => Set<BackgroundTask>();
        public DbSet<ScanFolder> ScanFolders => Set<ScanFolder>();
        public DbSet<MediaItemEnrichment> MediaEnrichments { get; set; } = null!;
        public DbSet<MediaCredit> MediaCredits { get; set; } = null!;
        public DbSet<MediaItemAlias> MediaItemAliases { get; set; } = null!;
        public DbSet<MediaItemMerge> MediaItemMerges { get; set; } = null!;
        public DbSet<MediaItemDuplicateCandidate> MediaItemDuplicateCandidates { get; set; } = null!;
        public DbSet<MediaItemDuplicateDismissal> MediaItemDuplicateDismissals { get; set; } = null!;
        public DbSet<PersonHeadshot> PersonHeadshots { get; set; } = null!;
        public DbSet<PersonNameKey> PersonNameKeys { get; set; } = null!;
        public DbSet<PersonEvidenceRecord> PersonEvidenceRecords { get; set; } = null!;
        public DbSet<ProviderRecord> ProviderRecords { get; set; } = null!;
        public DbSet<ProviderRecordVersion> ProviderRecordVersions { get; set; } = null!;
        public DbSet<ProviderRecordGroup> ProviderRecordGroups { get; set; } = null!;
        public DbSet<ProviderRecordGroupMember> ProviderRecordGroupMembers { get; set; } = null!;
        public DbSet<PluginAccountOwner> PluginAccountOwners { get; set; } = null!;
        public DbSet<PluginAccountRecord> PluginAccountRecords { get; set; } = null!;
        public DbSet<PersonProviderCredit> PersonProviderCredits { get; set; } = null!;
        public DbSet<KodiDevice> KodiDevices { get; set; } = null!;
        public DbSet<KodiLibraryId> KodiLibraryIds { get; set; } = null!;
        public DbSet<KodiScanAck> KodiScanAcks { get; set; } = null!;
        public DbSet<UserGameOwnership> UserGameOwnerships { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<User>(entity =>
            {
                entity.ToTable("users");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.Username).IsUnique();
                entity.HasIndex(e => e.Email).IsUnique();
                entity.Property(e => e.Username).IsRequired().HasMaxLength(50);
                entity.Property(e => e.PasswordHash).IsRequired();
                entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.Property(u => u.PreferencesJson)
                    .HasColumnName("preferences_json")
                    .HasDefaultValue("{}");
                entity.Property(e => e.FirstName).HasMaxLength(100);
                entity.Property(e => e.LastName).HasMaxLength(100);
                entity.Property(e => e.Handle).HasMaxLength(50);
                // Not unique: a handle is a display convenience, not a credential, and forcing
                // uniqueness would fail the migration on any existing duplicate.
                entity.HasIndex(e => e.Handle);
            });

            modelBuilder.Entity<UserContact>(entity =>
            {
                entity.ToTable("user_contacts");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => new { e.UserId, e.Kind });
                entity.Property(e => e.Kind).IsRequired().HasMaxLength(40);
                entity.Property(e => e.Label).HasMaxLength(80);
                entity.Property(e => e.Value).IsRequired().HasMaxLength(500);
                entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

                entity.HasOne(e => e.User)
                    .WithMany(u => u.Contacts)
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<MediaItemRelatedFile>(entity =>
            {
                entity.ToTable("media_item_related_files");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => new { e.MediaItemId, e.Path }).IsUnique();
                entity.Property(e => e.Path).IsRequired().HasMaxLength(1000);
                entity.Property(e => e.Kind).IsRequired().HasMaxLength(20);
                entity.HasOne(e => e.MediaItem)
                    .WithMany()
                    .HasForeignKey(e => e.MediaItemId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<Notification>(entity =>
            {
                entity.ToTable("notifications");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => new { e.UserId, e.ReadAt, e.CreatedAt });
                entity.HasIndex(e => new { e.UserId, e.Kind, e.DedupeKey });
                entity.Property(e => e.Kind).IsRequired().HasMaxLength(40);
                entity.Property(e => e.Title).IsRequired().HasMaxLength(200);
                entity.Property(e => e.Body).HasMaxLength(1000);
                entity.Property(e => e.Link).HasMaxLength(300);
                entity.Property(e => e.DedupeKey).HasMaxLength(200);
                entity.HasOne(e => e.User)
                    .WithMany()
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<PasswordResetToken>(entity =>
            {
                entity.ToTable("password_reset_tokens");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.TokenHash).IsUnique();
                entity.HasIndex(e => e.UserId);
                entity.Property(e => e.TokenHash).IsRequired().HasMaxLength(64);
                entity.Property(e => e.Delivery).IsRequired().HasMaxLength(20);
                entity.HasOne(e => e.User)
                    .WithMany()
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<MediaType>(entity =>
            {
                entity.ToTable("media_types");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.Name).IsUnique();
                entity.Property(e => e.Name).IsRequired().HasMaxLength(50);
                entity.Property(e => e.DisplayName).IsRequired();
                entity.Property(e => e.InteractionVerb).HasDefaultValue("watched");
                entity.Property(e => e.ProgressUnit).HasDefaultValue("minutes");
                entity.Property(e => e.IsTrackable).HasDefaultValue(true);
                entity.Property(e => e.ScanStrategy).HasMaxLength(30);
                entity.Property(e => e.IsUserModified).HasDefaultValue(false);
                entity.Property(e => e.ScanHintsJson).HasMaxLength(4000);
                entity.Property(e => e.ProviderFamily).HasMaxLength(30);
                entity.Property(e => e.CastHeading).HasMaxLength(40);
                entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

                // Seed: built-in media types (their definitions live in BuiltInMediaTypes)
                entity.HasData(BuiltInMediaTypes.Seed());
                entity.Property(e => e.IsPersonType).HasDefaultValue(false);
                entity.Property(e => e.IsDefaultType).HasDefaultValue(false);
                entity.Property(e => e.IsFamilyDefault).HasDefaultValue(false);
                entity.Property(e => e.CastAreActors).HasDefaultValue(false);
                entity.Property(e => e.Aliases).HasMaxLength(300);
                entity.Property(e => e.ImportShape).HasMaxLength(30);
            });

            modelBuilder.Entity<MediaItem>(entity =>
            {
                entity.ToTable("media_items");
                entity.HasKey(e => e.Id);
                // (MediaTypeId first: every query that starts from a media type still seeks on it. ParentId and IsStub follow so "the roots
                // of the trackable types" is answered from the index alone: 0.64 s -> 0.009 s on a 330,000-row stand-in, because ~99% of
                // the rows are people, which are roots too and used to be read one by one only to be thrown away.)
                entity.HasIndex(e => new { e.MediaTypeId, e.ParentId, e.IsStub });
                // The People list's freshness stamp (count + newest UpdatedAt of one type) is answered from this index alone. Without it
                // the stamp read every one of the 320,000 people rows: 0.5 s warm, 17 s on a cold cache, on every People page request.
                entity.HasIndex(e => new { e.MediaTypeId, e.UpdatedAt });
                entity.HasIndex(e => e.Name);
                // Covers the title search ("level 0 whose lower(name) contains ..."): the scan reads this narrow index instead of every
                // wide item row. Measured on a 150,000-row stand-in: 0.09 s -> 0.012 s; ~0.5 s -> ~0.07 s on the live table.
                // It must hold EVERY column the search reads (name, normalized name, hierarchy level, media type): once the search also
                // matched the normalized name this index stopped covering it, SQLite went back to reading every wide item row (~24 KB
                // of metadata each, 410,000 rows), and a search took 1.2 s warm and minutes on a cold or busy database (2026-11-07).
                // A narrow table with the same columns scans in 0.05 s.
                entity.HasIndex(e => new { e.HierarchyLevel, e.Name, e.NormalizedName, e.MediaTypeId });
                entity.HasIndex(e => e.ParentId);
                entity.Property(e => e.Name).IsRequired();
                entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

                entity.HasOne(e => e.MediaType)
                    .WithMany()
                    .HasForeignKey(e => e.MediaTypeId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.HasOne(e => e.Parent)
                    .WithMany(e => e.Children)
                    .HasForeignKey(e => e.ParentId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<MediaExternalId>(entity =>
            {
                entity.ToTable("media_external_ids");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => new { e.MediaItemId, e.Source });
                entity.HasIndex(e => new { e.Source, e.ExternalId });
                entity.Property(e => e.Source).IsRequired().HasMaxLength(50);
                entity.Property(e => e.ExternalId).IsRequired();

                entity.HasOne(e => e.MediaItem)
                    .WithMany(e => e.ExternalIds)
                    .HasForeignKey(e => e.MediaItemId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<MediaItemKnownFileName>(entity =>
            {
                entity.ToTable("media_item_known_file_names");
                entity.HasKey(e => e.Id);
                // Non-unique: two different real files can share an exact basename in
                // different folders (see this model's own doc) -- a lookup can and does
                // legitimately return more than one row for the same FileName.
                entity.HasIndex(e => e.FileName);
                entity.HasIndex(e => new { e.MediaItemId, e.FileName }).IsUnique();
                // NOCASE -- the LIKE scan this table replaces was case-insensitive for ASCII by
                // SQLite's own default LIKE behavior, and Kodi's own filename casing can't be
                // relied on to match exactly; both the index above and equality lookups against
                // this column need to preserve that same case-insensitivity.
                entity.Property(e => e.FileName).IsRequired().UseCollation("NOCASE");

                entity.HasOne(e => e.MediaItem)
                    .WithMany(e => e.KnownFileNames)
                    .HasForeignKey(e => e.MediaItemId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<UserLibrary>(entity =>
            {
                entity.ToTable("user_libraries");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => new { e.UserId, e.MediaItemId }).IsUnique();
                entity.HasIndex(e => e.Status);
                entity.Property(e => e.Status).HasConversion<string>();
                entity.Property(e => e.AddedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

                entity.HasOne(e => e.User)
                    .WithMany()
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(e => e.MediaItem)
                    .WithMany()
                    .HasForeignKey(e => e.MediaItemId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<UserGameOwnership>(entity =>
            {
                entity.ToTable("user_game_ownership");
                entity.HasKey(e => e.Id);
                // One row per (user, platform, platform's own id): the importer's idempotency key.
                entity.HasIndex(e => new { e.UserId, e.Source, e.SourceId }).IsUnique();
                entity.HasIndex(e => e.MediaItemId);
                entity.Property(e => e.Source).IsRequired().HasMaxLength(50);
                entity.Property(e => e.SourceId).IsRequired().HasMaxLength(200);
                entity.Property(e => e.Platform).IsRequired().HasMaxLength(50);
                entity.Property(e => e.ImportStatusApplied).HasConversion<string>();
                entity.Property(e => e.FirstSeenAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

                entity.HasOne(e => e.User)
                    .WithMany()
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                // SET NULL, not cascade: a row whose item was deleted is the tombstone that stops a re-import recreating it.
                entity.HasOne(e => e.MediaItem)
                    .WithMany()
                    .HasForeignKey(e => e.MediaItemId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<InteractionEvent>(entity =>
            {
                entity.ToTable("interaction_events");
                entity.HasKey(e => e.Id);
                // (UserId alone is the leading column of both composites below; a separate index only slowed every insert.)
                entity.HasIndex(e => e.MediaItemId);
                entity.HasIndex(e => e.Timestamp);
                entity.HasIndex(e => new { e.UserId, e.Timestamp });
                // Idempotency guard: prevent duplicate scrobbles for the same user/item/time.
                entity.HasIndex(e => new { e.UserId, e.MediaItemId, e.Timestamp }).IsUnique();
                entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

                entity.HasOne(e => e.User)
                    .WithMany()
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(e => e.MediaItem)
                    .WithMany()
                    .HasForeignKey(e => e.MediaItemId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ApiToken>(entity =>
            {
                entity.ToTable("api_tokens");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.Token).IsUnique();
                entity.HasIndex(e => e.UserId);
                entity.Property(e => e.Token).IsRequired();
                entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
                entity.Property(e => e.Scope).IsRequired().HasMaxLength(20).HasDefaultValue("full");
                entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

                entity.HasOne(e => e.User)
                    .WithMany()
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<Plugin>(entity =>
            {
                entity.ToTable("plugins");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.PluginId).IsUnique();
                entity.Property(e => e.PluginId).IsRequired().HasMaxLength(200);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
                entity.Property(e => e.Version).IsRequired().HasMaxLength(50);
                entity.Property(e => e.Author).IsRequired().HasMaxLength(200);
                entity.Property(e => e.DllPath).IsRequired();
                entity.Property(e => e.FilesSha256).HasMaxLength(64);
                entity.Property(e => e.PreviousFilesSha256).HasMaxLength(64);
                entity.Property(e => e.InstalledAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            });

            modelBuilder.Entity<MediaList>(entity =>
            {
                entity.ToTable("media_lists");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.UserId);
                entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
                entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

                entity.HasOne(e => e.User)
                    .WithMany()
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<MediaListItem>(entity =>
            {
                entity.ToTable("media_list_items");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => new { e.ListId, e.MediaItemId }).IsUnique();
                entity.Property(e => e.AddedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

                entity.HasOne(e => e.List)
                    .WithMany(e => e.Items)
                    .HasForeignKey(e => e.ListId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(e => e.MediaItem)
                    .WithMany()
                    .HasForeignKey(e => e.MediaItemId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<AppSetting>(e =>
            {
                e.ToTable("app_settings");
                e.HasKey(s => s.Key);
                e.Property(s => s.Key).HasMaxLength(200);
                e.Property(s => s.Value).IsRequired();
            });

            modelBuilder.Entity<BackgroundTask>(e =>
            {
                e.ToTable("background_tasks");
                e.HasKey(t => t.TaskId);
                e.Property(t => t.TaskId).HasMaxLength(100);
                e.Property(t => t.DisplayName).IsRequired();
                e.Property(t => t.Description).IsRequired();
                e.Property(t => t.CronExpression).IsRequired();
                e.HasOne(t => t.Plugin)
                 .WithMany()
                 .HasForeignKey(t => t.PluginId)
                 .HasPrincipalKey(p => p.PluginId)
                 .OnDelete(DeleteBehavior.Cascade)
                 .IsRequired(false);
            });

            modelBuilder.Entity<ScanFolder>(e =>
            {
                e.ToTable("scan_folders");
                e.HasKey(f => f.Id);
                e.Property(f => f.Path).IsRequired().HasMaxLength(1000);
                e.Property(f => f.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
                e.HasOne(f => f.MediaType)
                 .WithMany()
                 .HasForeignKey(f => f.MediaTypeId)
                 .IsRequired(false)
                 .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<DeviceAuthCode>(entity =>
            {
                entity.ToTable("device_auth_codes");
                entity.HasKey(e => e.Id);
                entity.HasIndex(e => e.Code).IsUnique();
                entity.HasIndex(e => e.Status);
                entity.HasIndex(e => e.ExpiresAt);
                entity.Property(e => e.Code).IsRequired().HasMaxLength(32);
                entity.Property(e => e.DisplayCode).IsRequired().HasMaxLength(9);
                entity.Property(e => e.Status).HasConversion<string>();
                entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

                entity.HasOne(e => e.User)
                    .WithMany()
                    .HasForeignKey(e => e.UserId)
                    .OnDelete(DeleteBehavior.SetNull);

                entity.HasOne(e => e.ApiToken)
                    .WithMany()
                    .HasForeignKey(e => e.ApiTokenId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<MediaItemEnrichment>(e =>
            {
                e.ToTable("media_enrichment");
                e.HasKey(x => x.Id);
                e.HasIndex(x => new { x.MediaItemId, x.PluginId }).IsUnique();
                // Every enrichment pass, every "anything still pending?" check and the per-plugin counts on the Background
                // Tasks page ask "rows of this plugin in this status". With 1.5M rows and no index for that, each of them
                // scanned the whole table (the wide rows carry DiagnosticsJson): 2-4 s apiece under load, run several times
                // per pass and again on every refresh of the page. MediaItemId is last so the common "which items" query is
                // answered from the index alone.
                e.HasIndex(x => new { x.PluginId, x.Status, x.MediaItemId }).HasDatabaseName("IX_media_enrichment_PluginId_Status_MediaItemId");
                e.Property(x => x.Status).HasConversion<string>();
                e.HasOne(x => x.MediaItem)
                 .WithMany()
                 .HasForeignKey(x => x.MediaItemId)
                 .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<MediaCredit>(e =>
            {
                e.ToTable("media_credits");
                e.HasKey(c => c.Id);
                e.Property(c => c.Id).HasColumnName("id");
                e.Property(c => c.MediaItemId).HasColumnName("media_item_id");
                e.Property(c => c.PersonName).HasColumnName("person_name");
                e.Property(c => c.Role).HasColumnName("role");
                e.Property(c => c.CharacterName).HasColumnName("character_name");
                e.Property(c => c.BillingOrder).HasColumnName("billing_order");
                e.Property(c => c.Source).HasColumnName("source");
                e.Property(c => c.ExternalPersonId).HasColumnName("external_person_id");
                e.Property(c => c.ProfileImageUrl).HasColumnName("profile_image_url");
                e.Property(c => c.CreatedAt).HasColumnName("created_at");

                e.Property(c => c.PersonMediaItemId).HasColumnName("person_media_item_id");

                e.HasOne(c => c.MediaItem)
                 .WithMany()
                 .HasForeignKey(c => c.MediaItemId)
                 .OnDelete(DeleteBehavior.Cascade);

                // Nullable long-term (see MediaCredit.PersonMediaItemId's own doc) -- SetNull,
                // not Cascade, so deleting a resolved person never takes the credit row itself
                // (and its provenance: PersonName/ExternalPersonId) down with it.
                e.HasOne(c => c.PersonMediaItem)
                 .WithMany()
                 .HasForeignKey(c => c.PersonMediaItemId)
                 .OnDelete(DeleteBehavior.SetNull);

                e.HasIndex(c => c.MediaItemId).HasDatabaseName("idx_media_credits_item");
                e.HasIndex(c => c.PersonName).HasDatabaseName("idx_media_credits_person");
                e.HasIndex(c => c.PersonMediaItemId).HasDatabaseName("idx_media_credits_person_item");
                // Covers PeopleController's role-filtered semi-join (Role, then PersonMediaItemId
                // for the Select/Distinct that follows) entirely from the index, no row lookups
                // needed -- see that query's own comment for the ~20x speedup this and the query
                // rewrite together confirmed live.
                e.HasIndex(c => new { c.Role, c.PersonMediaItemId }).HasDatabaseName("idx_media_credits_role");
            });

            modelBuilder.Entity<PersonHeadshot>(e =>
            {
                e.ToTable("person_headshots");
                e.HasKey(h => h.Id);
                e.Property(h => h.Id).HasColumnName("id");
                e.Property(h => h.PersonMediaItemId).HasColumnName("person_media_item_id");
                e.Property(h => h.Url).HasColumnName("url").IsRequired();
                e.Property(h => h.ThumbnailUrl).HasColumnName("thumbnail_url");
                e.Property(h => h.Source).HasColumnName("source").IsRequired();
                e.Property(h => h.FirstSeenAt).HasColumnName("first_seen_at");
                e.Property(h => h.IsHidden).HasColumnName("is_hidden").HasDefaultValue(false);

                e.HasOne(h => h.PersonMediaItem)
                 .WithMany()
                 .HasForeignKey(h => h.PersonMediaItemId)
                 .OnDelete(DeleteBehavior.Cascade);

                // Rows are inserted, never overwritten -- INSERT OR IGNORE on this pair (see
                // PersonHeadshot's own doc) is what makes re-discovering the same URL on
                // re-enrichment a no-op instead of a duplicate row.
                e.HasIndex(h => new { h.PersonMediaItemId, h.Url }).IsUnique()
                 .HasDatabaseName("idx_person_headshots_unique");
            });

            modelBuilder.Entity<PersonProviderCredit>(e =>
            {
                e.ToTable("person_provider_credits");
                e.HasKey(c => c.Id);
                e.Property(c => c.Id).HasColumnName("id");
                e.Property(c => c.PersonMediaItemId).HasColumnName("person_media_item_id");
                e.Property(c => c.Source).HasColumnName("source").IsRequired();
                e.Property(c => c.ExternalId).HasColumnName("external_id").IsRequired();
                e.Property(c => c.MediaType).HasColumnName("media_type").IsRequired();
                e.Property(c => c.Title).HasColumnName("title").IsRequired();
                e.Property(c => c.Year).HasColumnName("year");
                e.Property(c => c.PosterUrl).HasColumnName("poster_url");
                e.Property(c => c.Role).HasColumnName("role").IsRequired();
                e.Property(c => c.CharacterName).HasColumnName("character_name");
                e.Property(c => c.FetchedAt).HasColumnName("fetched_at");

                e.HasOne(c => c.PersonMediaItem)
                 .WithMany()
                 .HasForeignKey(c => c.PersonMediaItemId)
                 .OnDelete(DeleteBehavior.Cascade);

                e.HasIndex(c => new { c.PersonMediaItemId, c.Source, c.ExternalId, c.Role }).IsUnique()
                 .HasDatabaseName("idx_person_provider_credits_unique");
            });

            // NormalizedName on MediaItem
            modelBuilder.Entity<MediaItem>(e =>
            {
                e.Property(x => x.NormalizedName).HasColumnName("normalized_name");
                // (The name-only indexes are the leading column of the composites below, which serve the same lookups.)
                e.Property(x => x.NormalizedNameLoose).HasColumnName("normalized_name_loose");

                // Confirmed live (2026-09-18): ScraperController.ResolveCastThumbnailsAsync's
                // WHERE MediaTypeId == peopleTypeId && normalizedNames.Contains(NormalizedName)
                // -- run on EVERY movies/details and tv/details call, once per cast member name
                // -- was choosing IX_media_items_MediaTypeId (294k+ matching "people" rows) over
                // the far more selective normalized_name index, then filtering that whole result
                // set in memory for the handful of names actually being looked up. EXPLAIN QUERY
                // PLAN confirmed it: ~470ms per call this way, ~10ms once a composite index lets
                // SQLite seek on (NormalizedName, MediaTypeId) directly -- this alone accounts
                // for the 500-800ms per-item cost that made a full-library Kodi scan take far
                // longer than it should. NormalizedName leads the composite (highly selective,
                // used in the IN-list) with MediaTypeId as a covering second column so the
                // MediaTypeId check never needs a separate row lookup.
                e.HasIndex(x => new { x.NormalizedName, x.MediaTypeId })
                 .HasDatabaseName("idx_media_items_normalized_name_mediatypeid");
                // The loose-name twin of the index above. Without it, PersonResolutionService's
                // loose-name step (reached by every person not matched otherwise, so by every new
                // person) let SQLite pick the MediaTypeId index and walk all ~300,000 people:
                // measured ~800 ms per lookup on the live library (2026-10-02), the root cause of
                // credits being recorded at 2-5 a second.
                e.HasIndex(x => new { x.NormalizedNameLoose, x.MediaTypeId })
                 .HasDatabaseName("idx_media_items_normalized_name_loose_mediatypeid");
            });

            modelBuilder.Entity<PersonNameKey>(e =>
            {
                e.ToTable("person_name_keys");
                e.HasKey(x => new { x.PersonItemId, x.Key });
                e.Property(x => x.PersonItemId).HasColumnName("person_item_id");
                e.Property(x => x.Key).HasColumnName("key").IsRequired();
                e.HasIndex(x => x.Key).HasDatabaseName("idx_person_name_keys_key");
                e.HasOne(x => x.Person).WithMany().HasForeignKey(x => x.PersonItemId).OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<PersonEvidenceRecord>(e =>
            {
                e.ToTable("person_evidence_records");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.Source).HasColumnName("source").IsRequired();
                e.Property(x => x.ExternalId).HasColumnName("external_id").IsRequired();
                e.Property(x => x.RecordJson).HasColumnName("record_json").IsRequired();
                e.Property(x => x.CreditsJson).HasColumnName("credits_json").IsRequired();
                e.Property(x => x.FetchedAt).HasColumnName("fetched_at");
                e.HasIndex(x => new { x.Source, x.ExternalId }).IsUnique().HasDatabaseName("idx_person_evidence_unique");
            });

            modelBuilder.Entity<ProviderRecord>(e =>
            {
                e.ToTable("provider_records");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.PluginId).HasColumnName("plugin_id").IsRequired();
                e.Property(x => x.Key).HasColumnName("key").IsRequired();
                e.Property(x => x.Kind).HasColumnName("kind").IsRequired();
                e.Property(x => x.SubjectKey).HasColumnName("subject_key");
                e.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
                e.Property(x => x.State).HasColumnName("state").IsRequired();
                e.Property(x => x.Priority).HasColumnName("priority");
                e.Property(x => x.DueAt).HasColumnName("due_at");
                e.Property(x => x.Attempts).HasColumnName("attempts");
                e.Property(x => x.LastError).HasColumnName("last_error");
                e.Property(x => x.RefreshAfterSeconds).HasColumnName("refresh_after_seconds");
                e.Property(x => x.GroupKey).HasColumnName("group_key");
                e.Property(x => x.Title).HasColumnName("title");
                e.Property(x => x.Url).HasColumnName("url");
                e.Property(x => x.SummaryJson).HasColumnName("summary_json");
                e.Property(x => x.SearchText).HasColumnName("search_text");
                e.Property(x => x.ReferencesJson).HasColumnName("references_json");
                e.Property(x => x.RequestedAt).HasColumnName("requested_at");
                e.Property(x => x.FetchedAt).HasColumnName("fetched_at");
                e.Property(x => x.ConfirmedAt).HasColumnName("confirmed_at");
                e.Property(x => x.GoneAt).HasColumnName("gone_at");
                e.Property(x => x.DelistedAt).HasColumnName("delisted_at");
                e.HasIndex(x => new { x.PluginId, x.Key }).IsUnique().HasDatabaseName("idx_provider_records_key");
                e.HasIndex(x => new { x.PluginId, x.State, x.Priority, x.DueAt }).HasDatabaseName("idx_provider_records_queue");
                e.HasIndex(x => new { x.PluginId, x.SubjectKey, x.Kind }).HasDatabaseName("idx_provider_records_subject");
                e.HasMany(x => x.Versions).WithOne(v => v.Record).HasForeignKey(v => v.RecordId).OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ProviderRecordVersion>(e =>
            {
                e.ToTable("provider_record_versions");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.RecordId).HasColumnName("record_id");
                e.Property(x => x.Content).HasColumnName("content").IsRequired();
                e.Property(x => x.ContentHash).HasColumnName("content_hash").IsRequired();
                e.Property(x => x.FetchedAt).HasColumnName("fetched_at");
                e.HasIndex(x => new { x.RecordId, x.FetchedAt }).HasDatabaseName("idx_provider_record_versions");
            });

            modelBuilder.Entity<ProviderRecordGroup>(e =>
            {
                e.ToTable("provider_record_groups");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.PluginId).HasColumnName("plugin_id").IsRequired();
                e.Property(x => x.GroupKey).HasColumnName("group_key").IsRequired();
                e.Property(x => x.SubjectKey).HasColumnName("subject_key");
                e.Property(x => x.State).HasColumnName("state").IsRequired();
                e.Property(x => x.Attempts).HasColumnName("attempts");
                e.Property(x => x.LastError).HasColumnName("last_error");
                e.Property(x => x.SharedKeysJson).HasColumnName("shared_keys_json");
                e.Property(x => x.ComposedAt).HasColumnName("composed_at");
                e.HasIndex(x => new { x.PluginId, x.GroupKey }).IsUnique().HasDatabaseName("idx_provider_record_groups_key");
                e.HasIndex(x => new { x.PluginId, x.State }).HasDatabaseName("idx_provider_record_groups_state");
            });

            modelBuilder.Entity<ProviderRecordGroupMember>(e =>
            {
                e.ToTable("provider_record_group_members");
                e.HasKey(x => new { x.GroupId, x.RecordId });
                e.Property(x => x.GroupId).HasColumnName("group_id");
                e.Property(x => x.RecordId).HasColumnName("record_id");
                e.HasOne(x => x.Group).WithMany(g => g.Members).HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
                e.HasOne(x => x.Record).WithMany().HasForeignKey(x => x.RecordId).OnDelete(DeleteBehavior.Cascade);
                e.HasIndex(x => x.RecordId).HasDatabaseName("idx_provider_record_group_members_record");
            });

            modelBuilder.Entity<PluginAccountOwner>(e =>
            {
                e.ToTable("plugin_account_owners");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.PluginId).HasColumnName("plugin_id").IsRequired();
                e.Property(x => x.UserId).HasColumnName("user_id");
                e.Property(x => x.BoundAt).HasColumnName("bound_at");
                e.HasIndex(x => x.PluginId).IsUnique().HasDatabaseName("idx_plugin_account_owners_plugin");
                e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<PluginAccountRecord>(e =>
            {
                e.ToTable("plugin_account_records");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.PluginId).HasColumnName("plugin_id").IsRequired();
                e.Property(x => x.UserId).HasColumnName("user_id");
                e.Property(x => x.Section).HasColumnName("section").IsRequired();
                e.Property(x => x.Content).HasColumnName("content").IsRequired();
                e.Property(x => x.ContentHash).HasColumnName("content_hash").IsRequired();
                e.Property(x => x.FetchedAt).HasColumnName("fetched_at");
                e.HasIndex(x => new { x.PluginId, x.UserId, x.Section, x.FetchedAt }).HasDatabaseName("idx_plugin_account_records_section");
                e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<MediaItemAlias>(e =>
            {
                e.ToTable("media_item_aliases");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.MediaItemId).HasColumnName("media_item_id").IsRequired();
                e.Property(x => x.Alias).HasColumnName("alias").IsRequired();
                e.Property(x => x.Source).HasColumnName("source").IsRequired();
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.HasIndex(x => x.MediaItemId).HasDatabaseName("idx_aliases_media_item_id");
                e.HasIndex(x => x.Alias).HasDatabaseName("idx_aliases_alias");
                e.HasOne(x => x.MediaItem).WithMany(m => m.Aliases)
                    .HasForeignKey(x => x.MediaItemId).OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<MediaItemMerge>(e =>
            {
                e.ToTable("media_item_merges");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.WinnerId).HasColumnName("winner_id").IsRequired();
                e.Property(x => x.LoserOriginalId).HasColumnName("loser_original_id").IsRequired();
                e.Property(x => x.LoserName).HasColumnName("loser_name").IsRequired();
                e.Property(x => x.LoserMediaTypeId).HasColumnName("loser_media_type_id").IsRequired();
                e.Property(x => x.LoserHierarchyLevel).HasColumnName("loser_hierarchy_level").IsRequired();
                e.Property(x => x.LoserParentId).HasColumnName("loser_parent_id");
                e.Property(x => x.LoserYear).HasColumnName("loser_year");
                e.Property(x => x.LoserNumber).HasColumnName("loser_number");
                e.Property(x => x.LoserSeriesPosition).HasColumnName("loser_series_position");
                e.Property(x => x.LoserExternalIdsJson).HasColumnName("loser_external_ids_json").HasDefaultValue("[]");
                e.Property(x => x.LoserChildIdsJson).HasColumnName("loser_child_ids_json").HasDefaultValue("[]");
                e.Property(x => x.LoserMetadataJson).HasColumnName("loser_metadata_json");
                e.Property(x => x.MergedAt).HasColumnName("merged_at");
                e.Property(x => x.MergedByUserId).HasColumnName("merged_by_user_id");
                e.HasIndex(x => x.WinnerId).HasDatabaseName("idx_merges_winner_id");
                e.HasOne(x => x.Winner).WithMany(m => m.MergesAsWinner)
                    .HasForeignKey(x => x.WinnerId).OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<MediaItemDuplicateCandidate>(e =>
            {
                e.ToTable("media_item_duplicate_candidates");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.ItemAId).HasColumnName("item_a_id").IsRequired();
                e.Property(x => x.ItemBId).HasColumnName("item_b_id").IsRequired();
                e.Property(x => x.DetectedAt).HasColumnName("detected_at");
                e.HasIndex(x => new { x.ItemAId, x.ItemBId }).IsUnique()
                    .HasDatabaseName("idx_dup_candidates_unique");
                e.HasOne(x => x.ItemA).WithMany().HasForeignKey(x => x.ItemAId)
                    .OnDelete(DeleteBehavior.Cascade);
                e.HasOne(x => x.ItemB).WithMany().HasForeignKey(x => x.ItemBId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<MediaItemDuplicateDismissal>(e =>
            {
                e.ToTable("media_item_duplicate_dismissals");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.ItemAId).HasColumnName("item_a_id").IsRequired();
                e.Property(x => x.ItemBId).HasColumnName("item_b_id").IsRequired();
                e.Property(x => x.DismissedAt).HasColumnName("dismissed_at");
                e.HasIndex(x => new { x.ItemAId, x.ItemBId }).IsUnique()
                    .HasDatabaseName("idx_dup_dismissals_unique");
                // Cascade-delete dismissals when either referenced item is deleted so they
                // don't accumulate as orphaned rows indefinitely.
                e.HasOne<MediaItem>().WithMany().HasForeignKey(x => x.ItemAId)
                    .OnDelete(DeleteBehavior.Cascade);
                e.HasOne<MediaItem>().WithMany().HasForeignKey(x => x.ItemBId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<KodiDevice>(e =>
            {
                e.ToTable("kodi_devices");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.UserId).HasColumnName("user_id").IsRequired();
                e.Property(x => x.ApiTokenId).HasColumnName("api_token_id").IsRequired();
                e.Property(x => x.Name).HasColumnName("name").IsRequired();
                e.Property(x => x.Host).HasColumnName("host").IsRequired();
                e.Property(x => x.Port).HasColumnName("port").IsRequired();
                e.Property(x => x.Username).HasColumnName("username");
                e.Property(x => x.Password).HasColumnName("password");
                e.Property(x => x.AddonId).HasColumnName("addon_id");
                e.Property(x => x.AddonName).HasColumnName("addon_name");
                e.Property(x => x.AddonVersion).HasColumnName("addon_version");
                e.Property(x => x.KodiVersion).HasColumnName("kodi_version");
                e.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
                e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("CURRENT_TIMESTAMP");
                // One device row per registering API token -- re-registration (a periodic
                // heartbeat, or a changed LAN IP) upserts this same row rather than growing a
                // new one every time. Cascades with the token so a revoked/deleted pairing
                // doesn't leave a stale, unreachable device Chronicle keeps trying to push to.
                e.HasIndex(x => x.ApiTokenId).IsUnique().HasDatabaseName("idx_kodi_devices_api_token");
                e.HasOne<ApiToken>().WithMany().HasForeignKey(x => x.ApiTokenId)
                    .OnDelete(DeleteBehavior.Cascade);
                e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<KodiScanAck>(e =>
            {
                e.ToTable("kodi_scan_acks");
                // Keyed directly by ApiTokenId, not KodiDeviceId -- see this model's own doc for
                // why it must NOT go through KodiDevice (registration there is gated on "Allow
                // remote control via HTTP", which this feature has no need of).
                e.HasKey(x => x.ApiTokenId);
                e.Property(x => x.ApiTokenId).HasColumnName("api_token_id").ValueGeneratedNever();
                e.Property(x => x.LastAckAt).HasColumnName("last_ack_at");
                e.HasOne<ApiToken>().WithMany().HasForeignKey(x => x.ApiTokenId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<KodiLibraryId>(e =>
            {
                e.ToTable("kodi_library_ids");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
                e.Property(x => x.KodiDeviceId).HasColumnName("kodi_device_id").IsRequired();
                e.Property(x => x.MediaItemId).HasColumnName("media_item_id").IsRequired();
                e.Property(x => x.Kind).HasColumnName("kind").IsRequired();
                e.Property(x => x.KodiId).HasColumnName("kodi_id").IsRequired();
                e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                e.HasIndex(x => new { x.KodiDeviceId, x.MediaItemId }).IsUnique()
                    .HasDatabaseName("idx_kodi_library_ids_unique");
                e.HasOne<KodiDevice>().WithMany().HasForeignKey(x => x.KodiDeviceId)
                    .OnDelete(DeleteBehavior.Cascade);
                e.HasOne<MediaItem>().WithMany().HasForeignKey(x => x.MediaItemId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

        }
    }
}
