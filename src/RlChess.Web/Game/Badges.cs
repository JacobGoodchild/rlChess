using Microsoft.AspNetCore.Components;
using RlChess.Engine;

namespace RlChess.Web.Game;

/// <summary>How each game-review label looks: a short symbol in a coloured circle (our own design).</summary>
public static class Badges
{
    public static string Css(MoveLabel l) => "badge-" + l.ToString().ToLowerInvariant();

    public static string Glyph(MoveLabel l) => l switch
    {
        MoveLabel.Brilliant => "!!",
        MoveLabel.Great => "!",
        MoveLabel.Best => "★",
        MoveLabel.Excellent => "✓",
        MoveLabel.Good => "✓",
        MoveLabel.Book => "≡",
        MoveLabel.Inaccuracy => "?!",
        MoveLabel.Mistake => "?",
        MoveLabel.Miss => "✕",
        MoveLabel.Blunder => "??",
        _ => "",
    };

    /// <summary>
    /// The label's symbol as a bold white drawing that fills its circle (our own drawings, in the familiar
    /// chess style: !!, !, star, thumbs up, tick, book, ?!, ?, cross, ??). Scales with the badge.
    /// </summary>
    public static MarkupString Icon(MoveLabel l)
    {
        if (!Icons.TryGetValue(l, out var body)) return new MarkupString("");
        return new MarkupString($"<svg class=\"badge-icon\" viewBox=\"0 0 20 20\" aria-hidden=\"true\">{body}</svg>");
    }

    private static string Bang(double c, double w = 3.4) =>
        $"<rect x=\"{F(c - w / 2)}\" y=\"3\" width=\"{F(w)}\" height=\"9.6\" rx=\"{F(w / 2)}\"/><circle cx=\"{F(c)}\" cy=\"15.7\" r=\"{F(w * .58)}\"/>";

    private static string Query(double c, double hw, double sw = 3.2) =>
        $"<path d=\"M{F(c - hw)} 7 C{F(c - hw)} 3.2 {F(c + hw)} 3 {F(c + hw)} 6.6 C{F(c + hw)} 9.3 {F(c)} 9.4 {F(c)} 12.2\" " +
        $"fill=\"none\" stroke=\"currentColor\" stroke-width=\"{F(sw)}\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/>" +
        $"<circle cx=\"{F(c)}\" cy=\"15.9\" r=\"{F(sw * .58)}\"/>";

    private static string F(double v) => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private static readonly Dictionary<MoveLabel, string> Icons = new()
    {
        [MoveLabel.Brilliant] = Bang(6.6, 3.2) + Bang(13.4, 3.2),
        [MoveLabel.Great] = Bang(10, 3.6),
        [MoveLabel.Best] = "<path d=\"M10 2.2 12.4 7.3 17.9 7.9 13.8 11.6 15 17.1 10 14.3 5 17.1 6.2 11.6 2.1 7.9 7.6 7.3Z\" stroke=\"currentColor\" stroke-width=\"1\" stroke-linejoin=\"round\"/>",
        [MoveLabel.Excellent] = "<rect x=\"2.6\" y=\"8.6\" width=\"3.6\" height=\"8.6\" rx=\"1\"/>" +
            "<path d=\"M7.4 8.8 10.6 3.2C12 3 13 4 12.7 5.4L12.1 7.8H16.2C17.4 7.8 18.2 8.9 17.9 10L16.6 15.8C16.4 16.6 15.7 17.2 14.9 17.2H7.4Z\"/>",
        [MoveLabel.Good] = "<path d=\"M4.6 10.6 8.3 14.2 15.6 5.8\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"3.4\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/>",
        [MoveLabel.Book] = "<path d=\"M10 5.4C8 3.9 5.4 3.6 2.6 4.1V15.6C5.4 15.1 8 15.4 10 16.9 12 15.4 14.6 15.1 17.4 15.6V4.1C14.6 3.6 12 3.9 10 5.4Z\"/>" +
            "<path d=\"M10 5.6V16.6\" stroke=\"rgba(0,0,0,.28)\" stroke-width=\"1.1\"/>",
        [MoveLabel.Inaccuracy] = Query(6.8, 3.2, 2.9) + Bang(15, 3),
        [MoveLabel.Mistake] = Query(10, 4, 3.4),
        [MoveLabel.Miss] = "<path d=\"M5.2 5.2 14.8 14.8M14.8 5.2 5.2 14.8\" stroke=\"currentColor\" stroke-width=\"3.4\" stroke-linecap=\"round\"/>",
        [MoveLabel.Blunder] = Query(6, 3, 2.9) + Query(14, 3, 2.9),
    };

    /// <summary>One line explaining the label (tooltips and the summary).</summary>
    public static string Meaning(MoveLabel l) => l switch
    {
        MoveLabel.Brilliant => "A sound sacrifice: gives up material and is still the best move or close to it",
        MoveLabel.Great => "The only good move: every other move was much worse",
        MoveLabel.Best => "The engine's top choice",
        MoveLabel.Excellent => "Almost as good as the best move",
        MoveLabel.Good => "A decent move that gives away a little",
        MoveLabel.Book => "A known opening move",
        MoveLabel.Inaccuracy => "Gives away some of your chances",
        MoveLabel.Mistake => "Gives away a lot",
        MoveLabel.Miss => "The opponent made an error and this move didn't take the chance",
        MoveLabel.Blunder => "Throws away a big part of your chances",
        _ => "",
    };

    /// <summary>Order in the summary table.</summary>
    public static readonly MoveLabel[] Order =
    [
        MoveLabel.Brilliant, MoveLabel.Great, MoveLabel.Best, MoveLabel.Excellent, MoveLabel.Good, MoveLabel.Book,
        MoveLabel.Inaccuracy, MoveLabel.Mistake, MoveLabel.Miss, MoveLabel.Blunder,
    ];
}
