namespace Chronicle.API.DTOs
{
    /// <summary>One row on the catalog-wide People grid (PeopleLibraryPage), or one row on a
    /// single title's own cast/crew section (MediaController.GetPeople) -- see
    /// docs/plans/2026-08-28-people-section-design.md Section 5. Roles is the distinct set of
    /// media_credits.Role values this person has across every credit, used for the card's
    /// "positions" line (e.g. "Actor, Executive Producer"). CharacterName only ever has a real
    /// value from GetPeople (a single title's own Actor-role credit for this person) -- the
    /// catalog-wide grid has no single title to attribute a character to, so it's always null
    /// there.</summary>
    public record PersonListItemDto(
        int? Id,   // null: a credit still waiting for its person, shown as a name only
        string Name,
        string? PosterUrl,
        DateTime? BirthDate,
        DateTime? DeathDate,
        List<string> Roles,
        string? CharacterName = null
    );

    /// <summary>One credited title, for the person detail page's role-grouped credits section
    /// (Section 6). CharacterName is null for non-acting roles.</summary>
    public record PersonCreditDto(
        int MediaItemId,
        string Name,
        string? PosterUrl,
        int? Year,
        string MediaTypeName,
        string? CharacterName
    );

    /// <summary>A credit on the "every credit" view: MediaItemId is null for a title that is not in the
    /// library (display-only card).</summary>
    public record PersonFullCreditDto(
        int? MediaItemId,
        string Name,
        string? PosterUrl,
        int? Year,
        string MediaTypeName,
        string? CharacterName
    );

    /// <summary>The "every credit" response. Incomplete is true when the provider filmography could not be
    /// obtained, so the groups are only what the library itself holds.</summary>
    public record PersonAllCreditsDto(
        List<PersonFullCreditGroupDto> Groups,
        bool Incomplete
    );

    public record PersonFullCreditGroupDto(
        string Role,
        List<PersonFullCreditDto> Items
    );

    public record PersonCreditGroupDto(
        string Role,
        List<PersonCreditDto> Items
    );

    /// <summary>One accumulated photo for a person (person_headshots), for the photo-picker
    /// section of the person detail page. IsCurrent marks whichever one is presently resolved
    /// onto the person's own PosterUrl (either an explicit pin via the standard _overrides
    /// mechanism, or -- absent a pin -- the most-recently-discovered headshot).</summary>
    public record PersonHeadshotDto(
        int Id,
        string Url,
        string? ThumbnailUrl,
        string Source,
        DateTime FirstSeenAt,
        bool IsCurrent,
        bool IsHidden = false
    );
}
