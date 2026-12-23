namespace HeroesWatch.Web.Reading;

public static partial class EditorialCatalog
{
    internal const string WinterImages = "/images/winter-2026/";
    public const string SteamSlug = "might-and-magic-steam-winter-sale-2026";
    public const string GogSlug = "might-and-magic-gog-winter-sale-2026";
    public const string DragonsSlug = "olden-era-mega-dragons-update-0-82-24";

    private static EditorialArticle Dragons => new(
        Slug: DragonsSlug,
        Title: "Olden Era reveals its Mega Dragon line-up!",
        ShortTitle: "Four Mega Dragons",
        Kicker: "Olden Era",
        Category: "News",
        PublishedOn: new DateOnly(2026, 12, 23),
        Summary: "Unfrozen’s final major update of 2026 brings four new Tier 8 dragons to Heroes of Might and Magic: Olden Era. Hiring one costs 30,000 gold. Keeping the Frost Dragon from killing your own troops is another matter.",
        SearchDescription: "Meet Olden Era’s four Tier 8 dragons in update 0.82.24. Where to hire them, how Talents unlock Elite Classes and why the Frost Dragon might turn on you.",
        Image: WinterImages + "olden-era-mega-dragons.webp",
        ImageWidth: 1536, ImageHeight: 864,
        SmallImage: WinterImages + "olden-era-mega-dragons-small.webp",
        Thumbnail: WinterImages + "olden-era-mega-dragons-thumb.webp",
        ImageAlt: "Fata Morgana, the Temporal Dragon, the Mystic Dragon and the Frost Dragon side by side in Olden Era.",
        GameCodes: ["HOMM8"],
        BodyPartial: "_OldenEraDragons",
        Paragraphs: [],
        SourceLabel: "Unfrozen’s December update",
        SourceUrl: "https://unfrozen.studio/news/final-update-of-2026-new-dragons-maps-mythical-artifacts-elite-class-rework/",
        Videos: [Devlog("4tps3_gTe9Q", "Unfrozen’s December update", "10:12", "december-update")]);

    private static EditorialArticle GogWinterSale => new(
        Slug: GogSlug,
        Title: "Might and Magic GOG Winter Sale 2026",
        ShortTitle: "Nine RPGs for €3.79",
        Kicker: "GOG Winter Sale",
        Category: "News",
        PublishedOn: new DateOnly(2026, 12, 23),
        Summary: "The first nine Might and Magic RPGs for €3.79! That’s €1.20 less than the first six alone. Add Heroes III: Complete for €4.55 and you can spend the holidays exploring Erathia on foot and leading armies across it for €8.34.",
        SearchDescription: "GOG’s Winter Sale has the first nine Might and Magic RPGs for €3.79. Compare Heroes bundles, offline installers and the free Horn of the Abyss expansion.",
        Image: WinterImages + "gog-winter-sale.webp",
        ImageWidth: 1254, ImageHeight: 1254,
        SmallImage: WinterImages + "gog-winter-sale-small.webp",
        Thumbnail: WinterImages + "gog-winter-sale-thumb.webp",
        ImageAlt: "GOG Winter Sale with artwork from Heroes III, Heroes IV, Might and Magic VII and the Might and Magic 6-Pack.",
        GameCodes: ["HOMM1", "HOMM2", "HOMM3", "HOMM4", "HOMM5"],
        BodyPartial: "_GogWinterSale",
        Paragraphs: [],
        SourceLabel: "GOG Winter Sale",
        SourceUrl: "https://www.gog.com/en/news/gog_winter_sale_is_here",
        Videos: [new("EzMVhuAvxfc", "Heroes III: Horn of the Abyss · GOG trailer",
            Poster: WinterImages + "horn-of-the-abyss.webp", Duration: "1:04")]);

    private static EditorialArticle SteamWinterSale => new(
        Slug: SteamSlug,
        Title: "Might and Magic Steam Winter Sale 2026",
        ShortTitle: "Heroes III + V · €9.96",
        Kicker: "Steam Winter Sale",
        Category: "News",
        PublishedOn: new DateOnly(2026, 12, 23),
        Summary: "Heroes of Might and Magic: Olden Era is down to €29.19 and you can play Beltway and Tale of Two Lands again. Heading back to Ashan instead? Heroes V and both expansions cost €7.47 together. Add the original Heroes III and you get both games and all four expansions for €9.96!",
        SearchDescription: "Heroes III and Heroes V with all four expansions cost €9.96 in the Steam Winter Sale. Compare editions, Olden Era and the best Might and Magic deals.",
        Image: WinterImages + "steam-winter-sale.webp",
        ImageWidth: 905, ImageHeight: 905,
        SmallImage: WinterImages + "steam-winter-sale-small.webp",
        Thumbnail: WinterImages + "steam-winter-sale-thumb.webp",
        ImageAlt: "Steam Winter Sale with artwork from Olden Era, Tribes of the East, Dark Messiah and Heroes III.",
        GameCodes: ["HOMM3", "HOMM5", "HOMM6", "HOMM7", "HOMM8"],
        BodyPartial: "_SteamWinterSale",
        Paragraphs: [],
        SourceLabel: "Steam’s Might & Magic catalogue",
        SourceUrl: "https://store.steampowered.com/franchise/MightandMagicFranchise/?l=english",
        Videos: [Devlog("9KG2oKJkxnA", "Olden Era: Introducing Alliances! · Unfrozen", "7:15", "introducing-alliances")]);

    private static EditorialVideo Devlog(string id, string title, string duration, string poster) =>
        new(id, title, WinterImages + poster + ".webp", Duration: duration,
            PosterSizes: [(768, WinterImages + poster + "-small.webp"), (1280, WinterImages + poster + ".webp")]);
}
