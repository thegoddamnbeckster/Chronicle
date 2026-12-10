using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Services;
using Chronicle.Services.Plugins;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace Chronicle.Tests.Unit.Services;

/// <summary>
/// The scan's name-matching tier reads only Id, Name and Year of its candidates (not their MetadataJson, which made it take 90s
/// per group on a large library); the one matched row is then loaded in full. The match must still reach the real row, keep what
/// providers stored on it, and not create a duplicate.
/// </summary>
public sealed class NameMatchKeepsMetadataTests
{
    [Fact]
    public async Task AGroupMatchedByName_UpdatesTheStoredItem_AndKeepsProviderMetadata()
    {
        await using var db = new ChronicleDbContext(
            new DbContextOptionsBuilder<ChronicleDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.MediaTypes.Add(new MediaType { Id = 2, Name = "movies", DisplayName = "Movies", HierarchyLevels = 1, CreatedAt = DateTime.UtcNow });
        db.MediaItems.Add(new MediaItem
        {
            Id = 10, MediaTypeId = 2, HierarchyLevel = 0, Name = "Some Film", Year = 2001, IsStub = true,
            MetadataJson = "{\"chronicle.plugin.tmdb\":{\"title\":\"Some Film\"}}",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        db.MediaItems.Add(new MediaItem
        {
            Id = 11, MediaTypeId = 2, HierarchyLevel = 0, Name = "Another Film", Year = 2005,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var registry = new Mock<IPluginRegistry>();
        registry.Setup(r => r.GetMetadataProviderEntries()).Returns([]);
        var svc = new FileScanService(db, registry.Object, null!, null!, new ImportProgressService(), null!);

        var group = new ScanGroupImport("Some Film (2001)", 2001, null, [], ["H:/Movies/Some Film (2001)/Some Film.mkv"], "H:/Movies/Some Film (2001)");
        await svc.ImportGroupsAsync(new ImportGroupsRequest([group], 2), [1], manageProgress: false);

        var items = await db.MediaItems.Where(m => m.MediaTypeId == 2).ToListAsync();
        Assert.Equal(2, items.Count);
        var matched = items.Single(m => m.Id == 10);
        Assert.False(matched.IsStub);
        Assert.Contains("chronicle.plugin.tmdb", matched.MetadataJson);
        Assert.Contains("fileScanner", matched.MetadataJson);
    }
}
