using Chronicle.Core.Helpers;
using Chronicle.Core.Models;
using Chronicle.Data;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Chronicle.Services;
using Chronicle.Services.Plugins;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Chronicle.Tests.Unit.Services;

/// <summary>
/// The one gate every automatic path goes through: a credit joins the person already in Chronicle, a new person is created only
/// when it is certain none of the existing ones is them, and anything in between waits with no person at all.
/// </summary>
public sealed class PersonMatchingRulesTests : IDisposable
{
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly ChronicleDbContext _db;
    private readonly PersonResolutionService _svc;
    private readonly Mock<IMetadataProvider> _provider = new();
    private readonly int _title;
    private readonly int _otherTitle;

    public PersonMatchingRulesTests()
    {
        RegistryFixtures.LoadBuiltIns();
        _conn.Open();
        _db = new ChronicleDbContext(new DbContextOptionsBuilder<ChronicleDbContext>().UseSqlite(_conn).Options);
        _db.Database.EnsureCreated();
        if (!_db.MediaTypes.Any(t => t.Name == "people"))
            _db.MediaTypes.Add(new MediaType { Name = "people", IsPersonType = true, DisplayName = "People", HierarchyLevels = 1, CreatedAt = DateTime.UtcNow });
        _db.SaveChanges();
        _title = Title("First Film");
        _otherTitle = Title("Second Film");

        _provider.Setup(p => p.GetSupportedMediaTypes()).Returns([new MediaTypeSupport { MediaTypeName = "people" }]);
        _provider.Setup(p => p.GetPersonCreditsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var registry = new Mock<IPluginRegistry>();
        registry.Setup(r => r.GetMetadataProviderEntries()).Returns([("chronicle.plugin.tmdb", _provider.Object, null)]);
        _svc = new PersonResolutionService(registry.Object, Mock.Of<IMetadataResolutionService>(), NullLogger<PersonResolutionService>.Instance);
    }

    public void Dispose() { _db.Dispose(); _conn.Dispose(); }

    private int Title(string name)
    {
        var movies = _db.MediaTypes.Single(t => t.Name == "movies");
        var t = new MediaItem { Name = name, MediaTypeId = movies.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        _db.MediaItems.Add(t);
        _db.SaveChanges();
        return t.Id;
    }

    private MediaItem Person(string name, DateTime? born = null, params (string Source, string Id)[] ids)
    {
        var peopleType = _db.MediaTypes.Single(t => t.Name == "people").Id;
        var p = new MediaItem
        {
            Name = name, MediaTypeId = peopleType, BirthDate = born, IsStub = true,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        _db.MediaItems.Add(p);
        _db.SaveChanges();
        foreach (var (s, x) in ids) _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = p.Id, Source = s, ExternalId = x });
        _db.SaveChanges();
        return p;
    }

    private void Credited(MediaItem person, int titleId, string source, string role, string? character = null)
    {
        _db.MediaCredits.Add(new MediaCredit
        {
            MediaItemId = titleId, PersonMediaItemId = person.Id, PersonName = person.Name, Source = source,
            Role = role, CharacterName = character,
        });
        _db.SaveChanges();
    }

    private async Task<MediaCredit> Credit(string name, string? id, string role = "Actor", string? character = null,
        int? title = null, string source = "tmdb", string? photo = null)
    {
        await _svc.ResolveAndRecordCreditsAsync(_db, title ?? _title, [new CreditToRecord(name, id, photo, role, character, 0)], source);
        await _db.SaveChangesAsync();
        return await _db.MediaCredits.AsNoTracking().OrderByDescending(c => c.Id).FirstAsync();
    }

    private int People => _db.MediaItems.Count(m => m.MediaType!.IsPersonType);

    /// <summary>The provider's record of a person, answered under the form the provider itself writes a person id in.</summary>
    private void ProviderRecord(string id, string name, string? birthDate = null, params ProviderPersonCredit[] films) =>
        ProviderAnswers(id, name, birthDate is null ? null : new { birthDate }, films);

    private void ProviderAnswers(string id, string name, object? extendedData, params ProviderPersonCredit[] films)
    {
        var asked = ExternalIdPolicies.AsProviderWrites("tmdb", id);
        var extended = extendedData is null ? (System.Text.Json.JsonElement?)null
            : System.Text.Json.JsonSerializer.SerializeToElement(extendedData);
        _provider.Setup(p => p.GetByIdAsync(asked, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaMetadata { ExternalId = asked, Source = "tmdb", Title = name, ExtendedData = extended });
        _provider.Setup(p => p.GetPersonCreditsAsync(asked, It.IsAny<CancellationToken>())).ReturnsAsync(films);
    }

    private async Task<MediaCredit> Reload(MediaCredit c) => await _db.MediaCredits.AsNoTracking().SingleAsync(x => x.Id == c.Id);

    /// <summary>Matching may not rest on any one plugin, so its code may not know any by name.</summary>
    [Theory]
    [InlineData("src/Chronicle.Services/PersonResolutionService.cs")]
    [InlineData("src/Chronicle.Services/PersonResolutionService.Gate.cs")]
    [InlineData("src/Chronicle.Core/Helpers/PersonNameKeys.cs")]
    public void TheMatchingCode_NamesNoPlugin(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ports.json"))) dir = dir.Parent;
        var root = dir?.FullName ?? Directory.GetCurrentDirectory();
        var code = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Path.Combine(root, file)), @"//.*", "");

        code.ToLowerInvariant().Should().NotContainAny(
            "imdb", "tmdb", "simkl", "hardcover", "musicbrainz", "discogs", "wikipedia", "trakt", "tvmaze", "thetvdb", "fanart");
    }

    [Theory]
    [InlineData("Sam Jones Jr.", "Sam Jones")]
    [InlineData("Sam Jones (2)", "Sam Jones")]
    [InlineData("Sam Q. Jones", "Sam Jones")]
    [InlineData("Jones Sam", "Sam Jones")]
    [InlineData("Jones, Sam", "Sam Jones")]
    [InlineData("Sám Jones", "Sam Jones")]
    public async Task AnyWideKeyMatch_PreventsCreation_ButDoesNotLinkACreditWithAnId(string credit, string existing)
    {
        Person(existing);

        var row = await Credit(credit, "tmdb:1");

        People.Should().Be(1);
        row.PersonMediaItemId.Should().BeNull();
        row.PersonName.Should().Be(credit);
    }

    [Fact]
    public async Task NoCandidates_CreatesThePerson()
    {
        Person("Somebody Else");

        var row = await Credit("Sam Jones", "tmdb:1");

        People.Should().Be(2);
        row.PersonMediaItemId.Should().NotBeNull();
    }

    [Fact]
    public async Task CreditWithNoId_OneExactCandidate_Links()
    {
        var sam = Person("Sam Jones");

        (await Credit("Sam Jones", null)).PersonMediaItemId.Should().Be(sam.Id);
    }

    [Fact]
    public async Task CreditWithNoId_SeveralCandidates_Waits()
    {
        Person("Sam Jones");
        Person("Sam Jones");

        var row = await Credit("Sam Jones", null);

        People.Should().Be(2);
        row.PersonMediaItemId.Should().BeNull();
    }

    [Fact]
    public async Task CreditWithNoId_OnlyAWideCandidate_Waits()
    {
        Person("Sam Q. Jones");

        (await Credit("Sam Jones", null)).PersonMediaItemId.Should().BeNull();
        People.Should().Be(1);
    }

    [Fact]
    public async Task AnAliasCountsAsAName()
    {
        var p = Person("Samuel Longname");
        _db.MediaItemAliases.Add(new MediaItemAlias { MediaItemId = p.Id, Alias = "Sam Jones", Source = "merge", CreatedAt = DateTime.UtcNow });
        await _db.SaveChangesAsync();

        (await Credit("Sam Jones", null)).PersonMediaItemId.Should().Be(p.Id);
    }

    [Fact]
    public async Task ARenamedPerson_IsStillFoundUnderTheFormerName()
    {
        var p = Person("Sam Jones");
        p.Name = "Samuel Longname";
        await _db.SaveChangesAsync();

        (await Credit("Sam Jones", "tmdb:1")).PersonMediaItemId.Should().BeNull();
        People.Should().Be(1);
    }

    [Fact]
    public async Task SamePhotograph_Links_AndRecordsTheId()
    {
        var sam = Person("Sam Jones");
        _db.PersonHeadshots.Add(new PersonHeadshot { PersonMediaItemId = sam.Id, Url = "https://img.example/a.jpg", Source = "imdb" });
        await _db.SaveChangesAsync();

        var row = await Credit("Sam Jones", "tmdb:1", photo: "https://img.example/a.jpg");

        row.PersonMediaItemId.Should().Be(sam.Id);
        (await _db.MediaExternalIds.AnyAsync(e => e.MediaItemId == sam.Id && e.ExternalId == "tmdb:1")).Should().BeTrue();
    }

    [Fact]
    public async Task TwoCandidatesBothProven_Waits()
    {
        var a = Person("Sam Jones");
        var b = Person("Sam Jones");
        Credited(a, _title, "imdb", "Actor", "Hero");
        Credited(b, _title, "omdb", "Actor", "Hero");

        (await Credit("Sam Jones", "tmdb:1", character: "Hero")).PersonMediaItemId.Should().BeNull();
        People.Should().Be(2);
    }

    [Fact]
    public async Task SameNameOnTheTitleInAnotherRole_Waits()
    {
        var producer = Person("Pat Doe", ids: ("imdb", "imdb:nm0000009"));
        Credited(producer, _title, "imdb", "Producer");

        (await Credit("Pat Doe", "tmdb:77")).PersonMediaItemId.Should().BeNull();
        People.Should().Be(1);
    }

    [Fact]
    public async Task DifferentIdFromTheSameProvider_WaitsUntilTheRecordHasBeenCompared_ThenCreatesAndDismisses()
    {
        var first = Person("Sam Jones", ids: ("tmdb", "tmdb:1"));
        var row = await Credit("Sam Jones", "tmdb:2");
        row.PersonMediaItemId.Should().BeNull();
        People.Should().Be(1);

        ProviderRecord("tmdb:2", "Sam Jones");
        await _svc.GatherEvidenceAsync(_db, 10, default);
        await _svc.RetryWaitingCreditsAsync(_db, null, default);

        People.Should().Be(2);
        var created = (await Reload(row)).PersonMediaItemId!.Value;
        created.Should().NotBe(first.Id);
        (await _db.MediaItemDuplicateDismissals.AnyAsync(d => d.ItemAId == first.Id && d.ItemBId == created)).Should().BeTrue();
    }

    [Fact]
    public async Task DisagreeingBirthDatesInTheRecord_CreatesAndDismisses()
    {
        Person("Sam Jones", new DateTime(1943, 5, 1));
        var row = await Credit("Sam Jones", "tmdb:2");

        ProviderRecord("tmdb:2", "Sam Jones", "1970-02-03");
        await _svc.GatherEvidenceAsync(_db, 10, default);
        await _svc.RetryWaitingCreditsAsync(_db, null, default);

        People.Should().Be(2);
        (await Reload(row)).PersonMediaItemId.Should().NotBeNull();
        (await _db.MediaItemDuplicateDismissals.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task MatchingBirthDateInTheRecord_Links()
    {
        var sam = Person("Sam Jones", new DateTime(1970, 2, 3));
        var row = await Credit("Sam Jones", "tmdb:2");

        ProviderRecord("tmdb:2", "Sam Jones", "1970-02-03");
        await _svc.GatherEvidenceAsync(_db, 10, default);
        await _svc.RetryWaitingCreditsAsync(_db, null, default);

        (await Reload(row)).PersonMediaItemId.Should().Be(sam.Id);
        People.Should().Be(1);
    }

    [Fact]
    public async Task OverlappingFilmography_Links()
    {
        var sam = Person("Sam Jones");
        Credited(sam, _otherTitle, "imdb", "Actor");
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = _otherTitle, Source = "tmdb", ExternalId = "movie:603" });
        await _db.SaveChangesAsync();
        var row = await Credit("Sam Jones", "tmdb:2");

        ProviderRecord("tmdb:2", "Sam Jones", null, new ProviderPersonCredit("tmdb", "movie:603", "movies", "Second Film", null, null, "Actor"));
        await _svc.GatherEvidenceAsync(_db, 10, default);
        await _svc.RetryWaitingCreditsAsync(_db, null, default);

        (await Reload(row)).PersonMediaItemId.Should().Be(sam.Id);
    }

    [Fact]
    public async Task ARecordIsFetchedOnlyOnce()
    {
        Person("Sam Jones");
        await Credit("Sam Jones", "tmdb:2");
        ProviderRecord("tmdb:2", "Sam Jones");

        await _svc.GatherEvidenceAsync(_db, 10, default);
        await _svc.GatherEvidenceAsync(_db, 10, default);

        _provider.Verify(p => p.GetByIdAsync("person:2", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AFailedFetch_LeavesTheCreditWaiting_AndIsTriedAgain()
    {
        Person("Sam Jones", ids: ("tmdb", "tmdb:1"));
        var row = await Credit("Sam Jones", "tmdb:2");
        _provider.Setup(p => p.GetByIdAsync("person:2", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));

        await _svc.GatherEvidenceAsync(_db, 10, default);
        await _svc.RetryWaitingCreditsAsync(_db, null, default);

        (await Reload(row)).PersonMediaItemId.Should().BeNull();
        ProviderRecord("tmdb:2", "Sam Jones");
        await _svc.GatherEvidenceAsync(_db, 10, default);
        await _svc.RetryWaitingCreditsAsync(_db, null, default);
        (await Reload(row)).PersonMediaItemId.Should().NotBeNull();
    }

    [Fact]
    public async Task ANewCreditOnTheTitle_ReleasesAWaitingOne()
    {
        var sam = Person("Sam Jones");
        var row = await Credit("Sam Jones", "tmdb:2", character: "Hero");
        row.PersonMediaItemId.Should().BeNull();

        Credited(sam, _title, "imdb", "Actor", "Hero");
        await _svc.RetryWaitingCreditsAsync(_db, [_title], default);

        (await Reload(row)).PersonMediaItemId.Should().Be(sam.Id);
    }

    [Fact]
    public async Task AWaitingCreditKeepsItsPhoto_AndThePersonGetsItWhenLinked()
    {
        var sam = Person("Sam Jones");
        var row = await Credit("Sam Jones", "tmdb:2", character: "Hero", photo: "https://img.example/new.jpg");
        row.ProfileImageUrl.Should().Be("https://img.example/new.jpg");

        Credited(sam, _title, "imdb", "Actor", "Hero");
        await _svc.RetryWaitingCreditsAsync(_db, [_title], default);

        (await _db.PersonHeadshots.AnyAsync(h => h.PersonMediaItemId == sam.Id && h.Url == "https://img.example/new.jpg")).Should().BeTrue();
    }

    [Fact]
    public async Task AnotherProvidersFilmographyOfTheCandidate_PlacesACreditFromAProviderThatCanSayNothing()
    {
        var sam = Person("Sam Jones", ids: ("tmdb", "tmdb:1"));
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = _title, Source = "tmdb", ExternalId = "movie:11" });
        await _db.SaveChangesAsync();
        var row = await Credit("Sam Jones", "silent:5", source: "silent");
        row.PersonMediaItemId.Should().BeNull();

        ProviderRecord("tmdb:1", "Sam Jones", null, new ProviderPersonCredit("tmdb", "movie:11", "movies", "First Film", null, null, "Actor"));
        await _svc.GatherEvidenceAsync(_db, 10, default);
        await _svc.RetryWaitingCreditsAsync(_db, null, default);

        (await Reload(row)).PersonMediaItemId.Should().Be(sam.Id);
    }

    [Fact]
    public async Task ACrossReferenceInTheCreditsRecord_FindsThePersonUnderAnyName()
    {
        var sam = Person("The Stage Name", ids: ("other", "other:9"));
        Person("Sam Jones");
        var row = await Credit("Sam Jones", "tmdb:2");

        ProviderAnswers("tmdb:2", "Sam Jones", new { ids = new { other = "9" } });
        await _svc.GatherEvidenceAsync(_db, 10, default);
        await _svc.RetryWaitingCreditsAsync(_db, null, default);

        (await Reload(row)).PersonMediaItemId.Should().Be(sam.Id);
    }

    [Fact]
    public async Task ACrossReferenceStoredOnThePerson_PlacesTheCreditWithNothingFetched()
    {
        var sam = Person("Sam Jones");
        sam.MetadataJson = """{"chronicle.plugin.other":{"extendedData":{"ids":{"third":"7"}}}}""";
        await _db.SaveChangesAsync();

        (await Credit("Sam Jones", "third:7", source: "third")).PersonMediaItemId.Should().Be(sam.Id);
    }

    [Fact]
    public async Task ARecordThatBearsNoneOfThePersonsNames_IsNotTakenForThem()
    {
        // A provider whose person ids look like its title ids answered with a film.
        Person("Sam Jones", ids: ("tmdb", "tmdb:1"));
        var row = await Credit("Sam Jones", "tmdb:2");
        ProviderAnswers("tmdb:2", "Some Unrelated Film", null);

        await _svc.GatherEvidenceAsync(_db, 10, default);
        await _svc.RetryWaitingCreditsAsync(_db, null, default);

        (await _db.PersonEvidenceRecords.CountAsync()).Should().Be(0);
        (await _db.MediaItemAliases.CountAsync()).Should().Be(0);
        (await Reload(row)).PersonMediaItemId.Should().BeNull();
        People.Should().Be(1);
    }

    [Fact]
    public async Task ACrossReferenceToAPerson_IsNotWrittenAsATitleId()
    {
        // The target provider writes cross-referenced titles "tv:5"; on a person the same number is the person's credit id.
        var sam = Person("Sam Jones");
        sam.MetadataJson = """{"chronicle.plugin.other":{"extendedData":{"ids":{"tmdb":5}}}}""";
        await _db.SaveChangesAsync();

        (await Credit("Sam Jones", "tmdb:5")).PersonMediaItemId.Should().Be(sam.Id);
    }

    [Fact]
    public async Task ACrossReferencedIdWithCapitals_FindsItsHolder()
    {
        var sam = Person("The Stage Name", ids: ("other", "other:Q9"));
        var row = await Credit("Sam Jones", "tmdb:2", character: "Hero");
        // Made before anything was known; undo it so only the record can lead to the holder.
        _db.MediaItems.Remove(await _db.MediaItems.SingleAsync(m => m.Id == row.PersonMediaItemId));
        await _db.SaveChangesAsync();
        ProviderAnswers("tmdb:2", "Sam Jones", new { ids = new { other = "Q9" } });
        _db.PersonEvidenceRecords.Add(new PersonEvidenceRecord
        {
            Source = "tmdb", ExternalId = "tmdb:2",
            RecordJson = System.Text.Json.JsonSerializer.Serialize(await _provider.Object.GetByIdAsync("person:2", default)),
        });
        await _db.SaveChangesAsync();

        await _svc.RetryWaitingCreditsAsync(_db, null, default);

        (await Reload(row)).PersonMediaItemId.Should().Be(sam.Id);
        People.Should().Be(1);
    }

    [Theory]
    [InlineData("1970-02-04")]   // a day out
    [InlineData("1970-09-30")]   // the same year
    public async Task BirthDatesThatDifferWithoutBeingYearsApart_NeitherLinkNorCreate(string theirs)
    {
        Person("Sam Jones", new DateTime(1970, 2, 3), ("tmdb", "tmdb:1"));
        var row = await Credit("Sam Jones", "tmdb:2");

        ProviderRecord("tmdb:2", "Sam Jones", theirs);
        await _svc.GatherEvidenceAsync(_db, 10, default);
        await _svc.RetryWaitingCreditsAsync(_db, null, default);

        (await Reload(row)).PersonMediaItemId.Should().BeNull();
        People.Should().Be(1);
    }

    [Fact]
    public async Task AnOrdinaryCreditOnTheTitle_IsNotAFilmographyOfASimilarName()
    {
        var other = Person("Jones Sam");
        _db.MediaExternalIds.Add(new MediaExternalId { MediaItemId = _title, Source = "tmdb", ExternalId = "movie:11" });
        await _db.SaveChangesAsync();
        Credited(other, _title, "imdb", "Actor", "Villain");

        (await Credit("Sam Jones", "silent:5", character: "Hero", source: "silent")).PersonMediaItemId.Should().BeNull();
    }

    [Fact]
    public async Task ReRecordingATitle_KeepsAnIdlessCreditWithItsPerson()
    {
        var a = Person("Sam Jones");
        Person("Sam Jones");
        Credited(a, _title, "omdb", "Actor", "Hero");

        _db.MediaCredits.RemoveRange(_db.MediaCredits.Where(c => c.MediaItemId == _title && c.Source == "omdb"));
        var row = await Credit("Sam Jones", null, character: "Hero", source: "omdb");

        row.PersonMediaItemId.Should().Be(a.Id);
    }

    [Fact]
    public async Task ATitleThatCannotBeSaved_DoesNotStopTheRetry()
    {
        var sam = Person("Sam Jones");
        var ann = Person("Ann Smith");
        var stuck = await Credit("Sam Jones", "tmdb:2", character: "Hero");
        var fine = await Credit("Ann Smith", "tmdb:3", character: "Nurse", title: _otherTitle);
        Credited(sam, _title, "imdb", "Actor", "Hero");
        Credited(ann, _otherTitle, "imdb", "Actor", "Nurse");
        await _db.Database.ExecuteSqlRawAsync(
            $"CREATE TRIGGER stuck BEFORE UPDATE ON media_credits WHEN old.id = {stuck.Id} BEGIN SELECT RAISE(ABORT, 'stuck'); END");
        _db.ChangeTracker.Clear();

        var linked = await _svc.RetryWaitingCreditsAsync(_db, null, default);

        linked.Should().Be(1);
        (await Reload(fine)).PersonMediaItemId.Should().Be(ann.Id);
        (await Reload(stuck)).PersonMediaItemId.Should().BeNull();
        _db.ChangeTracker.Entries().Should().NotContain(e => e.State != EntityState.Unchanged && e.State != EntityState.Detached);
    }

    [Fact]
    public async Task PersonOnlyResolution_GoesThroughTheSameGate()
    {
        Person("Sam Jones", ids: ("tmdb", "tmdb:1"));

        var person = await _svc.ResolvePersonOnlyAsync(_db, "Sam Jones", "tmdb:2", "tmdb", default);

        person.Should().BeNull();
        People.Should().Be(1);
    }
}
