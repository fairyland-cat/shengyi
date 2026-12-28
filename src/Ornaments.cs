// 0.20.0 · two complete hanging visual systems. Kept free of WPF types so _verify can assert
// defaults and normalisation of unknown values. The two ids are persisted in settings.json.
namespace Shengyi;

static class Ornaments
{
    public const string Botanical = "botanical"; // vine with leaves and perched butterflies
    public const string Linen = "linen";         // woven linen ribbon with brass petal clasps

    public static readonly string[] Names = { Botanical, Linen };

    public static string Normalize(string? id) => id switch
    {
        Linen => Linen,
        Botanical => Botanical,
        _ => Botanical,
    };

    // Main horizontal stroke: a fine vine stem or a 6px woven ribbon.
    public static double RopeThickness(string? id) => Normalize(id) == Linen ? 6.0 : 2.2;

    // Distance from the ornament top to the card top. Both systems share one slot per card;
    // the botanical system needs extra room for the butterfly above the card edge.
    public static double PegDrop(string? id) => Normalize(id) == Linen ? 20 : 34;

    // Bounding box of the per-card ornament.
    public static (double Width, double Height) Size(string? id) => Normalize(id) == Linen ? (14, 30) : (24, 24);

    public static bool HasFoliage(string? id) => Normalize(id) == Botanical;
}
