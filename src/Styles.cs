using System;

namespace Shengyi;

// 0.14.0 · line and peg style ids. Kept free of WPF types so _verify can assert the
// defaults and the normalisation of unknown values. The ids are persisted in settings.json;
// adding a new style means appending to Names so existing saves keep their meaning.
static class LineStyles
{
    public const string Hemp = "hemp";
    public const string Thread = "thread";
    public const string Dashed = "dashed";
    public static readonly string[] Names = { Hemp, Thread, Dashed };

    public static string Normalize(string? id) =>
        Array.IndexOf(Names, id ?? "") >= 0 ? id! : Hemp;

    // Stroke geometry only; the rope's Bezier and the card positions never depend on this.
    public static double Thickness(string? id) => Normalize(id) switch
    {
        Thread => 1.1,
        Dashed => 1.4,
        _ => 1.8,
    };

    public static bool IsDashed(string? id) => Normalize(id) == Dashed;
}

static class PegStyles
{
    public const string Wood = "wood";
    public const string Metal = "metal";
    public const string Dot = "dot";
    public static readonly string[] Names = { Wood, Metal, Dot };

    public static string Normalize(string? id) =>
        Array.IndexOf(Names, id ?? "") >= 0 ? id! : Wood;

    // PegDrop stays 10 for every style, so cards hang at exactly the same height.
    public static (double Width, double Height) Size(string? id) => Normalize(id) switch
    {
        Metal => (8, 22),
        Dot => (8, 8),
        _ => (10, 22),
    };
}
