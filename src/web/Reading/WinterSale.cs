namespace HeroesWatch.Web.Reading;

public sealed record WinterOffer(string Title, string Url, decimal Regular, int Discount, decimal Price);

// The editors' Romanian storefront snapshot. Regional prices and bundles can vary.
public static class WinterSale
{
    private static WinterOffer Steam(int app, string title, decimal regular, int discount, decimal price) =>
        new(title, $"https://store.steampowered.com/app/{app}/", regular, discount, price);

    private static WinterOffer Gog(string slug, string title, decimal regular, int discount, decimal price) =>
        new(title, $"https://www.gog.com/en/game/{slug}", regular, discount, price);

    public static IReadOnlyList<WinterOffer> SteamHeroes { get; } =
    [
        Steam(3105440, "Heroes of Might and Magic: Olden Era", 39.99m, 27, 29.19m),
        Steam(4921760, "Heroes of Might & Magic III", 9.99m, 75, 2.49m),
        Steam(297000, "Heroes III – HD Edition", 14.99m, 75, 3.74m),
        Steam(15170, "Heroes of Might & Magic V", 9.99m, 75, 2.49m),
        Steam(15380, "Heroes V: Hammers of Fate", 9.99m, 75, 2.49m),
        Steam(15370, "Heroes V: Tribes of the East", 9.99m, 75, 2.49m),
        Steam(48220, "Might & Magic: Heroes VI", 9.99m, 75, 2.49m),
        Steam(321960, "Might & Magic: Heroes VII Deluxe", 39.99m, 75, 9.99m),
        Steam(445310, "Heroes VII: Trial by Fire", 29.99m, 75, 7.49m)
    ];

    public static IReadOnlyList<WinterOffer> SteamAdventures { get; } =
    [
        Steam(2100, "Dark Messiah of Might & Magic", 4.99m, 75, 1.24m),
        Steam(238750, "Might & Magic X – Legacy Digital Deluxe", 29.99m, 80, 5.99m),
        Steam(2213300, "Might & Magic: Clash of Heroes – Definitive Edition", 17.99m, 50, 8.99m)
    ];

    public static IReadOnlyList<WinterOffer> GogAdventures { get; } =
    [
        Gog("might_magic_bundle", "Might & Magic Bundle", 17.19m, 78, 3.79m),
        Gog("might_and_magic_6_limited_edition", "Might and Magic 6-Pack Limited Edition", 9.99m, 50, 4.99m),
        Gog("might_and_magic_7_for_blood_and_honor", "Might and Magic VII: For Blood and Honor", 5.99m, 80, 1.19m),
        Gog("might_and_magic_8_day_of_the_destroyer", "Might and Magic VIII: Day of the Destroyer", 4.99m, 80, .99m),
        Gog("might_and_magic_9", "Might and Magic IX", 5.99m, 80, 1.19m),
        Gog("crusaders_of_might_and_magic", "Crusaders of Might and Magic", 4.99m, 75, 1.25m)
    ];

    public static IReadOnlyList<WinterOffer> GogHeroes { get; } =
    [
        Gog("heroes_of_might_and_magic", "Heroes of Might and Magic", 9.99m, 50, 4.99m),
        Gog("heroes_of_might_and_magic_2_gold_edition", "Heroes II: Gold", 9.99m, 50, 4.99m),
        Gog("heroes_of_might_and_magic_3_complete_edition", "Heroes III: Complete", 9.09m, 50, 4.55m),
        Gog("heroes_of_might_and_magic_4_complete", "Heroes IV: Complete", 9.09m, 50, 4.55m),
        Gog("heroes_of_might_and_magic_5_bundle", "Heroes V: Bundle", 18.25m, 50, 9.15m),
        Gog("heroes_chronicles_all_chapters", "Heroes Chronicles: All Chapters", 9.99m, 50, 4.99m),
        Gog("heroes_bundle", "Heroes of Might & Magic Bundle", 43.05m, 50, 21.55m)
    ];
}
