namespace HeroesWatch.Web.Reading;

public static partial class EditorialCatalog
{
    private static IReadOnlyList<EditorialArticle> Entries =>
    [
        Dragons, GogWinterSale, SteamWinterSale,
        new(
            Slug: "day-of-reckoning-gameplay-showcase",
            Title: "DoR reveals Palace and Forge",
            Category: "News",
            Kicker: "Day of Reckoning",
            ShortTitle: "Palace and Forge",
            SearchDescription: "See Palace’s town screen and Forge’s Foot Soldiers in two official Heroes III: Day of Reckoning videos, alongside the team’s earlier unit preview.",
            PublishedOn: new DateOnly(2026, 11, 29),
            Summary: "The Day of Reckoning team released the first gameplay showcase for its Heroes III fan expansion on 21 November. In just under ten minutes we see the Snow Elves at home in Palace and Forge’s army fighting on the polluted Barrens.",
            Image: "/images/hwwoam-reckoning.webp",
            Thumbnail: "/images/hwwoam-reckoning-thumb.webp",
            ImageAlt: "A winding road crosses snow, stone and volcanic terrain on the Day of Reckoning gameplay showcase poster.",
            GameCodes: ["HOMM3"],
            Paragraphs:
            [
                new("On the building screen for Einar’s Watch, look for the curved arrow on the Festive Cottage. Its prompt reads “View alternative building”. In Tower, the same system gives you a choice at tier seven. Build for Astral Simurghs and you trade the Titans’ ranged attack for a third flying stack."),
                new("Forge’s riflemen are easier to appreciate with something to shoot at. In ",
                    new("Grunt & Foot Soldier", "https://www.youtube.com/watch?v=f2ynoEuoWD0"),
                    ", the team’s January 2025 preview, Forge’s level-one Grunt and its upgrade appeared one at a time on a round plinth. Forge Battle, posted on 22 November, is a 28-second excerpt from the showcase. A stack of Foot Soldiers fires across the field and the combat log counts the Gnoll Marauders they bring down."),
                new("The footage in the ",
                    new("team’s showcase announcement", "https://www.celestialheavens.com/forum/topic/17431?p=396558#p396558"),
                    " is marked alpha. In their gameplay FAQ, the developers say parts of the interface are missing or don’t quite line up. Forge has come a long way since that little plinth. I can’t wait to field my own stack of Foot Soldiers.")
            ],
            SourceLabel: "Day of Reckoning team on YouTube",
            SourceUrl: "https://www.youtube.com/@homm3dor",
            Videos:
            [
                new("eWg-Seertzc", "HoMM 3: Day of Reckoning - Gameplay Showcase", Duration: "9:38",
                    PosterSizes: [(480, "/images/hwwoam-reckoning-480.webp"), (768, "/images/hwwoam-reckoning-768.webp"),
                        (960, "/images/hwwoam-reckoning-960.webp"), (1280, "/images/hwwoam-reckoning.webp")]),
                new("7ShiZQzdN3g", "Forge Battle - Heroes of Might and Magic 3: Day of Reckoning",
                    Poster: "/images/hwwoam-forge-battle.webp", IsShort: true, Duration: "0:28")
            ])
    ];
}
