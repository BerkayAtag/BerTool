using BerTool.Shared.Contracts;

namespace BerTool.TrayAgent.Models;

/// <summary>Durum penceresindeki simge ve renkler.</summary>
internal static class CheckLevelStyle
{
    public static string GetIcon(CheckLevel level) => level switch
    {
        CheckLevel.Ok => "✔",
        CheckLevel.Warning => "!",
        CheckLevel.Ignored => "–",
        _ => "✖"
    };

    public static Color GetColor(CheckLevel level) => level switch
    {
        CheckLevel.Ok => Color.ForestGreen,
        CheckLevel.Warning => Color.DarkGoldenrod,
        CheckLevel.Ignored => Color.DimGray,
        _ => Color.Firebrick
    };
}
