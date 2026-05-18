namespace HudShelf.Essentials.Util;

/// <summary>
/// Stable identifiers for vanilla HUDs registered with HudShelf. These keys
/// land in <c>ModConfig/hudshelf/positions.json</c>, so they must never
/// change between versions — doing so would orphan saved positions.
/// </summary>
/// <remarks>
/// Key migration history (kept for context — old keys remain orphaned in
/// existing positions.json files but are harmless and can be removed
/// manually):
/// <list type="bullet">
///   <item>
///     The single <c>hudshelfessentials:health</c> key once represented the
///     combined health + oxygen + saturation composer. The bars are now
///     registered independently below; any saved offset under the old key
///     is ignored.
///   </item>
///   <item>
///     The hotbar key was bumped from <c>:hotbar</c> to <c>:hotbar.v2</c>
///     when the registration switched from targeting the outer FlatCopy
///     wrapper to targeting the inner dialogBounds, so the HudShelf
///     outline matches visible content. Reusing the old key would shift
///     content roughly 22.5 physical pixels from the user's drag location
///     at the standard 1.5× GUI scale.
///   </item>
/// </list>
/// </remarks>
internal static class VanillaHudIds
{
    public const string Hotbar         = "hudshelfessentials:hotbar.v2";
    public const string Coordinates    = "hudshelfessentials:coordinates";
    public const string Minimap        = "hudshelfessentials:minimap";
    public const string Chat           = "hudshelfessentials:chat";

    // Statbars register independently so each can be dragged to its own spot.
    public const string HealthBar      = "hudshelfessentials:statbar.health";
    public const string OxygenBar      = "hudshelfessentials:statbar.oxygen";
    public const string SaturationBar  = "hudshelfessentials:statbar.saturation";

    // The block-info dialog: title + details that appears at the top of the
    // screen when the player looks at a block or entity.
    public const string BlockInfo      = "hudshelfessentials:blockinfo";

    // Temporal stability gear: the cyan/red gear vanilla draws at bottom
    // centre over the hotbar. Rendered via a custom shader inside
    // HudHotbar.renderGear rather than through the composer system, which
    // is why it needs its own bespoke patch (see SanityGearPatches).
    public const string SanityGear     = "hudshelfessentials:sanitygear";
}
