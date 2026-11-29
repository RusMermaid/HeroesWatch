namespace HeroesWatch.Web.Pages;

public sealed record ReferenceEntry(string Slug, string Title, int Emblem, string Description)
{
    public bool Matches(string? slug) =>
        string.Equals(Slug, slug, StringComparison.OrdinalIgnoreCase);
}

public static class ReferenceCatalog
{
    public static IReadOnlyList<ReferenceEntry> Media { get; } =
    [
        new("might-and-magic", "Might & Magic", 8, "The role-playing games in the wider Might and Magic series."),
        new("books", "Books", 9, "Novels and other books related to Heroes and Might and Magic."),
        new("board-games", "Board Games", 10, "Tabletop adaptations of Heroes of Might and Magic."),
        new("expansions", "Expansions", 11, "Add-ons and expansions for the Heroes games.")
    ];

    public static IReadOnlyList<ReferenceEntry> Concepts { get; } =
    [
        new("realms", "Realms", 12, "Kingdoms and other realms across the Heroes settings."),
        new("worlds", "Worlds", 13, "The worlds in which the games and their stories take place."),
        new("factions", "Factions", 14, "Playable factions and their towns across the Heroes games."),
        new("heroes", "Heroes", 15, "The series’ heroes, from campaign protagonists to recruitable commanders."),
        new("creatures", "Creatures", 16, "The creatures and units that appear in the Heroes games."),
        new("artifacts", "Artifacts", 17, "Items that heroes can find, equip, and use across the series.")
    ];
}
