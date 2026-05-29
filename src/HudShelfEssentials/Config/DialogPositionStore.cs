using System;
using System.Collections.Generic;
using HudShelf.Essentials.Patches;
using Newtonsoft.Json;
using Vintagestory.API.Client;

namespace HudShelf.Essentials.Persistence;

/// <summary>
/// On-disk store for persisted positions of moveable dialogs (inventory,
/// character sheet, macro editor, block-entity dialogs, etc.).
///
/// This is a complement to HudShelf's <c>positions.json</c>, not a
/// duplicate. HudShelf owns HUD elements (hotbar, statbars, coords,
/// minimap, chat) — passive overlays we explicitly register through
/// <c>ShelfBridge</c>. This store covers the OTHER kind of moveable UI:
/// title-bar dialogs that VS already lets the user drag, but whose
/// position vanilla discards on close.
///
/// Storage path
/// ============
///
/// <c>ModConfig/hudshelfessentials-dialogs.json</c>. Sits at the same
/// level as <c>hudshelfessentials.json</c>; deliberately NOT inside the
/// <c>hudshelf/</c> namespace folder, because this is Essentials' own
/// data and the HudShelf library does not read it.
///
/// Schema
/// ======
///
/// <code>
/// {
///   "version": 1,
///   "dialogs": {
///     "inventorydialog": {
///       "maininventory": {
///         "alignment":    "CenterBottom",
///         "fixedX":       0.0,
///         "fixedY":       0.0,
///         "fixedOffsetX": 124.0,
///         "fixedOffsetY": -50.0
///       }
///     },
///     "Vintagestory.GameContent.GuiDialogBlockEntityInventory": {
///       "...": { ... }
///     }
///   }
/// }
/// </code>
///
/// The outer key is the dialog identifier
/// (<see cref="DialogPositionPatches.ResolveDialogKey"/>); the inner key
/// is the composer name within that dialog (vanilla uses <c>Composers</c>
/// as an ordered name→composer dict).
///
/// Why the full bounds quintuple
/// =============================
///
/// We capture <c>Alignment</c> + <c>fixedX</c> + <c>fixedY</c> +
/// <c>fixedOffsetX</c> + <c>fixedOffsetY</c> rather than just an (x, y)
/// pair. The vanilla title-bar drag updates these in combinations that
/// vary by dialog — some shift <c>fixedOffsetX/Y</c> while keeping the
/// original <c>Alignment</c>; others rewrite <c>fixedX/Y</c> with
/// <c>Alignment.None</c>. By round-tripping the full quintuple we
/// preserve whatever positioning model vanilla chose, instead of forcing
/// every restored dialog into one canonical scheme that might not match
/// what the dialog's compose path expects on re-open.
///
/// Synchronous writes
/// ==================
///
/// Writes go through <c>capi.StoreModConfig</c> on every save. At dialog-
/// close cadence (a handful per session) this is well under any perf
/// concern, and it removes the failure mode where an unflushed in-memory
/// store loses positions on crash or alt-F4. No batching, no Dispose
/// hook required.
///
/// Threading
/// =========
///
/// Patches run on the main thread (Harmony postfixes inside the GUI
/// event flow), so no locking is needed.
/// </summary>
internal sealed class DialogPositionStore
{
    private const string FileName        = "hudshelfessentials-dialogs.json";
    private const int    CurrentVersion  = 1;

    private readonly ICoreClientAPI _capi;
    private          PersistedFile  _data;

    public DialogPositionStore(ICoreClientAPI capi)
    {
        _capi = capi;
        _data = LoadFromDisk();
    }

    /// <summary>
    /// Look up a saved entry for the given dialog + composer pair, or
    /// null if no entry exists. Callers should treat null as "leave the
    /// composer at vanilla defaults".
    /// </summary>
    public DialogPositionEntry? Get(string dialogKey, string composerName)
    {
        if (string.IsNullOrEmpty(dialogKey) || string.IsNullOrEmpty(composerName))
            return null;

        if (_data.Dialogs.TryGetValue(dialogKey, out var composerMap)
            && composerMap.TryGetValue(composerName, out var entry))
        {
            return entry;
        }
        return null;
    }

    /// <summary>
    /// Store a captured position for the given dialog + composer pair
    /// and flush to disk immediately. Overwrites any previous entry.
    /// </summary>
    public void Set(string dialogKey, string composerName, DialogPositionEntry entry)
    {
        if (string.IsNullOrEmpty(dialogKey) || string.IsNullOrEmpty(composerName) || entry == null)
            return;

        if (!_data.Dialogs.TryGetValue(dialogKey, out var composerMap))
        {
            composerMap = new Dictionary<string, DialogPositionEntry>();
            _data.Dialogs[dialogKey] = composerMap;
        }
        composerMap[composerName] = entry;

        SaveToDisk();
    }

    /// <summary>
    /// Drop a previously-saved entry. Used by the eventual "reset
    /// position" UI affordance; not called by the current patch flow.
    /// </summary>
    public void Clear(string dialogKey, string composerName)
    {
        if (string.IsNullOrEmpty(dialogKey)) return;

        if (_data.Dialogs.TryGetValue(dialogKey, out var composerMap))
        {
            if (string.IsNullOrEmpty(composerName))
            {
                _data.Dialogs.Remove(dialogKey);
            }
            else
            {
                composerMap.Remove(composerName);
                if (composerMap.Count == 0) _data.Dialogs.Remove(dialogKey);
            }
            SaveToDisk();
        }
    }

    // ---- disk I/O -----------------------------------------------------------

    private PersistedFile LoadFromDisk()
    {
        PersistedFile? file;
        try
        {
            file = _capi.LoadModConfig<PersistedFile>(FileName);
        }
        catch (Exception ex)
        {
            // Corrupt file: log and start fresh rather than crash. The
            // next successful save overwrites the broken JSON.
            PatchLogger.Warn($"DialogPositionStore: load failed for {FileName}, using empty store", ex);
            file = null;
        }

        if (file == null)
        {
            return new PersistedFile { Version = CurrentVersion, Dialogs = new() };
        }

        // Forward-compatible: unknown version is read as-is. We'll add
        // explicit migration paths here if/when the schema changes.
        file.Dialogs ??= new Dictionary<string, Dictionary<string, DialogPositionEntry>>();
        return file;
    }

    private void SaveToDisk()
    {
        try
        {
            _data.Version = CurrentVersion;
            _capi.StoreModConfig(_data, FileName);
        }
        catch (Exception ex)
        {
            PatchLogger.Warn($"DialogPositionStore: store failed for {FileName}", ex);
        }
    }

    /// <summary>
    /// JSON root. Public-ish only so Newtonsoft can deserialize it; not
    /// part of any API surface.
    /// </summary>
    private sealed class PersistedFile
    {
        [JsonProperty("version")]
        public int Version { get; set; }

        [JsonProperty("dialogs")]
        public Dictionary<string, Dictionary<string, DialogPositionEntry>> Dialogs { get; set; }
            = new();
    }
}

/// <summary>
/// One saved position for one composer inside one dialog. Captures the
/// full <see cref="ElementBounds"/> positioning quintuple so vanilla's
/// chosen positioning model (alignment-based vs absolute fixed) survives
/// a round-trip through the store. See class remarks on
/// <see cref="DialogPositionStore"/> for the reasoning.
/// </summary>
internal sealed class DialogPositionEntry
{
    /// <summary>
    /// String form of <c>EnumDialogArea</c>. Stored as a string so the
    /// JSON stays human-readable and survives enum value renumbering
    /// across VS versions.
    /// </summary>
    [JsonProperty("alignment")]
    public string Alignment { get; set; } = "None";

    [JsonProperty("fixedX")]
    public double FixedX { get; set; }

    [JsonProperty("fixedY")]
    public double FixedY { get; set; }

    [JsonProperty("fixedOffsetX")]
    public double FixedOffsetX { get; set; }

    [JsonProperty("fixedOffsetY")]
    public double FixedOffsetY { get; set; }
}
