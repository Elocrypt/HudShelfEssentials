using System;
using HudShelf.Essentials.Patches;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace HudShelf.Essentials.Config;

/// <summary>
/// User-facing client config for Hud Shelf: Essentials. Lives in
/// <c>ModConfig/hudshelfessentials.json</c> and is written on first run
/// with default values, so users can edit it without having to look up
/// what the available flags are.
///
/// Reloads only happen at <c>StartClientSide</c> — changes take effect
/// after a game restart.
/// </summary>
public sealed class HudShelfEssentialsConfig
{
    /// <summary>
    /// When true (default), HudUI's edge bars (health, saturation,
    /// oxygen, temporal stability, thirst) are split out of the
    /// HudHotbar cluster into individual <c>HudStandaloneBar</c>
    /// dialogs, each independently draggable through HudShelf.
    ///
    /// When false, bars stay inside the HudHotbar cluster and move as
    /// a unit when the cluster is dragged. Useful for players who
    /// prefer the original HudUI layout.
    ///
    /// Has no effect when HudUI is not installed or is older than 1.1.1.
    /// </summary>
    public bool StandaloneBars { get; set; } = true;

    /// <summary>
    /// When true (default), the mod installs the
    /// <see cref="Patches.DialogPositionPatches"/> Harmony patches so
    /// moveable dialogs (inventory, character sheet, chests, crafting
    /// tables, looted entities, etc.) remember where they were last
    /// positioned across sessions via
    /// <c>ModConfig/hudshelfessentials-dialogs.json</c>.
    ///
    /// When false, the patches are skipped entirely and dialogs use
    /// vanilla defaults each open. Useful for players who want the
    /// rest of Hud Shelf: Essentials (hotbar, statbars, coords, etc.)
    /// without the dialog-persistence layer.
    /// </summary>
    public bool PersistDialogPositions { get; set; } = true;

    /// <summary>
    /// Direction the spawn-style dialog cascade wraps when a column
    /// runs out of vertical room (chests, crafting tables, looted
    /// entity inventories — anything without a hotkey toggle).
    ///
    /// <c>Left</c> (default) suits ultrawide setups where the saved
    /// anchor typically lives toward screen-right — new columns grow
    /// toward the inventory rather than off the right edge.
    /// <c>Right</c> mirrors the behavior for anchors on the left.
    ///
    /// Stored as a string in JSON via <c>StringEnumConverter</c> so
    /// users can read and edit the field without consulting enum
    /// integer values.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public CascadeWrapDirection CascadeWrapDirection { get; set; } = CascadeWrapDirection.Left;

    private const string FileName = "hudshelfessentials.json";

    /// <summary>
    /// Loads the config from disk, or creates a default one if missing
    /// or corrupted. Always writes the config back to disk after load
    /// so newly-introduced flags appear in the file on first run with
    /// the new version. Migrates the legacy <c>RehomeAllBars</c> key
    /// from v0.4.0-rc and earlier to the current <c>StandaloneBars</c>.
    /// </summary>
    public static HudShelfEssentialsConfig LoadOrCreate(ICoreClientAPI capi)
    {
        HudShelfEssentialsConfig cfg;
        try
        {
            cfg = capi.LoadModConfig<HudShelfEssentialsConfig>(FileName)
                  ?? new HudShelfEssentialsConfig();

            // Pre-rename builds used a flag called RehomeAllBars with
            // identical semantics. If the raw JSON still has that key,
            // copy its value over so users who explicitly turned the
            // feature off don't silently get reset to the default.
            try
            {
                var raw = capi.LoadModConfig<JObject>(FileName);
                if (raw != null
                    && raw.TryGetValue("RehomeAllBars", out var token)
                    && token.Type == JTokenType.Boolean)
                {
                    cfg.StandaloneBars = token.Value<bool>();
                    PatchLogger.Info(
                        $"Config: migrated legacy 'RehomeAllBars'={cfg.StandaloneBars} → 'StandaloneBars'.");
                }
            }
            catch (Exception ex)
            {
                PatchLogger.Warn("Legacy config migration failed (non-fatal)", ex);
            }
        }
        catch (Exception ex)
        {
            PatchLogger.Warn($"Config load failed for {FileName}, using defaults", ex);
            cfg = new HudShelfEssentialsConfig();
        }

        try { capi.StoreModConfig(cfg, FileName); }
        catch (Exception ex) { PatchLogger.Warn($"Config store failed for {FileName}", ex); }

        return cfg;
    }
}
