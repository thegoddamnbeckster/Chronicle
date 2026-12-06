using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Chronicle.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Chronicle.Services;

/// <summary>
/// Writes the name keys (<see cref="PersonNameKeys"/>) of the people and aliases that existed before the keys did; from then on
/// ChronicleDbContext keeps them current. Runs at startup, before anything can record a credit, because a person without keys
/// could be created a second time. Marked done in app_settings; a run cut short starts again and adds only what is missing.
/// </summary>
public sealed class PersonNameKeyBackfillService(
    IServiceScopeFactory scopeFactory,
    ILogger<PersonNameKeyBackfillService> logger)
{
    internal const string MarkerKey = "maintenance.person_name_keys";
    private const int BatchSize = 2000;

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChronicleDbContext>();
        if (await db.AppSettings.AnyAsync(s => s.Key == MarkerKey, ct)) return;

        var personTypes = await db.MediaTypes.Where(t => t.IsPersonType).Select(t => t.Id).ToListAsync(ct);
        int lastId = 0, people = 0, added = 0;
        while (personTypes.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await db.MediaItems.AsNoTracking()
                .Where(m => m.Id > lastId && personTypes.Contains(m.MediaTypeId))
                .OrderBy(m => m.Id).Take(BatchSize)
                .Select(m => new { m.Id, m.Name }).ToListAsync(ct);
            if (batch.Count == 0) break;
            var first = batch[0].Id;
            lastId = batch[^1].Id;

            var have = (await db.PersonNameKeys.AsNoTracking()
                    .Where(k => k.PersonItemId >= first && k.PersonItemId <= lastId)
                    .Select(k => new { k.PersonItemId, k.Key }).ToListAsync(ct))
                .Select(k => (k.PersonItemId, k.Key)).ToHashSet();
            var aliases = await db.MediaItemAliases.AsNoTracking()
                .Where(a => a.MediaItemId >= first && a.MediaItemId <= lastId)
                .Select(a => new { a.MediaItemId, a.Alias }).ToListAsync(ct);
            var ids = batch.Select(b => b.Id).ToHashSet();

            var names = batch.Select(b => (b.Id, b.Name))
                .Concat(aliases.Where(a => ids.Contains(a.MediaItemId)).Select(a => (Id: a.MediaItemId, Name: a.Alias)));
            foreach (var (id, name) in names)
                foreach (var key in PersonNameKeys.For(name))
                    if (have.Add((id, key)))
                    {
                        db.PersonNameKeys.Add(new PersonNameKey { PersonItemId = id, Key = key });
                        added++;
                    }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            people += batch.Count;
            if (people % 50000 < BatchSize)
                logger.LogInformation("Person name keys: {People} people done", people);
        }

        db.AppSettings.Add(new AppSetting { Key = MarkerKey, Value = DateTime.UtcNow.ToString("O") });
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Person name keys: {Added} key(s) written for {People} people", added, people);
    }
}
