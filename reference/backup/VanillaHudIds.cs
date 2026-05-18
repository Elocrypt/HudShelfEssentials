namespace HudShelf.Essentials.Util;

/// <summary>
/// Stable identifiers for vanilla HUDs registered with HudShelf.
/// These keys land in <c>ModConfig/hudshelf/positions.json</c>, so they
/// must NEVER change between versions — doing so would orphan saved positions.
/// </summary>
internal static class VanillaHudIds
{
    public const string Hotbar      = "hudshelfessentials:hotbar";
    public const string Health      = "hudshelfessentials:health";
    public const string Coordinates = "hudshelfessentials:coordinates";
}
