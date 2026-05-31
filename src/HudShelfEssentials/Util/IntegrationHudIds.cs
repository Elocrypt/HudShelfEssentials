namespace HudShelf.Essentials.Util;

/// <summary>
/// Stable identifiers for HUDs owned by OTHER mods that Hud Shelf:
/// Essentials bridges into HudShelf when the owning mod is installed.
/// Sibling to <see cref="VanillaHudIds"/>, kept separate so that file
/// stays true to its name (engine elements only) while third-party
/// integration keys live here.
///
/// As with <see cref="VanillaHudIds"/>, these keys land in
/// <c>ModConfig/hudshelf/positions.json</c> and must NEVER change between
/// versions — doing so would orphan saved positions. Each integration's
/// HUD only registers when its owning mod is present; the id outlives the
/// integration regardless.
///
/// Integration history:
///
///   * 0.5.1: RedSpecsTrashSlot's trash slot — a <c>HudElement</c> that
///     parks itself just right of the hotbar at compose time. Bridged by
///     <c>TrashSlotPatches</c> via reflection against
///     <c>RedSpecsTrashSlot.src.TrashSlotGui</c>; absent (and inert) when
///     that mod isn't installed.
/// </summary>
internal static class IntegrationHudIds
{
    public const string TrashSlot = "hudshelfessentials:trashslot";
}
