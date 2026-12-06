namespace Chronicle.Core.Models;

/// <summary>
/// One of the ways a person's name or alias can be written (see <see cref="Helpers.PersonNameKeys"/>), kept so that everyone a
/// new credit might be can be found with an indexed lookup. Rows are added whenever a person is named or given an alias and are
/// not removed on a rename: a former name is still a way of finding them.
/// </summary>
public class PersonNameKey
{
    public int    PersonItemId { get; set; }
    public string Key          { get; set; } = string.Empty;

    public MediaItem? Person { get; set; }
}
