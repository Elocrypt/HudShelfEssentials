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
/// <c>ModConfig/hudshelfessentials/hudshelfessentials-dialogs.json</c>.
/// Lives in Essentials' own ModConfig subfolder, next to
/// <c>hudshelfessentials/hudshelfessentials.json</c>, so users aren't
/// hunting for our files among dozens of flat JSONs. Deliberately NOT
/// inside the <c>hudshelf/</c> library folder — this is Essentials' own
/// data and the HudShelf library does not read it.
///
/// Earlier builds wrote a flat <c>ModConfig/hudshelfessentials-dialogs.json</c>.
/// The constructor relocates that into the subfolder on first run and
/// deletes the stray flat file (see <c>LegacyFileName</c> handling).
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
///         "alignment":    "None",
///         "fixedX":       742.0,
///         "fixedY":       560.0,
///         "fixedOffsetX": 0.0,
///         "fixedOffsetY": 0.0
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
/// We persist <c>Alignment</c> + <c>fixedX</c> + <c>fixedY</c> +
/// <c>fixedOffsetX</c> + <c>fixedOffsetY</c> as a unit, but the capture
/// path (<see cref="DialogPositionPatches"/>.CaptureEntry) deliberately
/// NORMALIZES every saved entry to an absolute position: <c>fixedX/Y</c>
/// hold the dialog's absolute on-screen location (<c>absX/scale</c>),
/// <c>Alignment</c> is forced to <c>None</c>, and the offsets are zeroed.
///
/// This normalization is load-bearing, not incidental. An earlier version
/// kept the dialog's compose-time <c>Alignment</c> alongside the absolute
/// <c>fixedX</c>; on restore, <c>CalcWorldBounds</c> re-added that
/// alignment's offset on top of the already-absolute coordinate, so any
/// dialog with a non-None compose alignment (tool-mode select, clayform
/// mode select, freshly-placed containers) walked one alignment-offset
/// further off-screen on every open. Storing absolute + None makes the
/// round-trip idempotent. The <c>Alignment</c> field is retained in the
/// schema only for forward/backward JSON compatibility and to let the
/// restore path auto-heal legacy non-None entries — it is not a knob.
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
    // Lives in its own ModConfig subfolder (alongside the main config)
    // so users aren't hunting for our files among dozens of flat JSONs.
    // LegacyFileName is the pre-folder flat path; the constructor migrates
    // it into the folder on first run, then deletes the stray flat file.
    private const string FileName       = "hudshelfessentials/hudshelfessentials-dialogs.json";
    private const string LegacyFileName = "hudshelfessentials-dialogs.json";

    // Data-format version. Bumped to 2 when capture was changed to store
    // absolute positions with Alignment.None: v1 entries carried the
    // dialog's compose-time alignment, which the restore path re-applied
    // on top of an already-absolute fixedX and walked dialogs off-screen.
    // v1 data is unreliable, so the constructor discards it on first load
    // after update (see migration in the ctor). Positions re-save cleanly
    // on the next dialog close.
    private const int    CurrentVersion  = 2;

    private readonly ICoreClientAPI _capi;
    private          PersistedFile  _data;

    // True when LoadFromDisk fell back to the pre-folder flat path, so the
    // ctor knows to write the data into the new folder and delete the old
    // file even if no version migration is otherwise needed.
    private bool _loadedFromLegacyPath;

    public DialogPositionStore(ICoreClientAPI capi)
    {
        _capi = capi;
        _data = LoadFromDisk();

        // One-shot data migration: any file written before CurrentVersion
        // may hold drift-corrupted positions, so clear them and re-stamp.
        // Flushed immediately (to the new folder path) so a crash before
        // the first dialog-close doesn't re-trigger this next launch.
        if (_data.Version < CurrentVersion)
        {
            int from = _data.Version;
            _data.Dialogs.Clear();
            _data.Version = CurrentVersion;
            SaveToDisk();
            PatchLogger.Info(
                $"DialogPositionStore: migrated dialog store v{from} → v{CurrentVersion}; " +
                $"cleared legacy dialog positions (alignment-drift fix). " +
                $"Positions will re-save as dialogs are closed.");
        }
        else if (_loadedFromLegacyPath)
        {
            // Up-to-date data, just sitting at the old flat path — copy it
            // into the folder without clearing anything.
            SaveToDisk();
        }

        // Whether we relocated via clear-migration or a clean copy, remove
        // the now-duplicate flat file so the ModConfig root stays tidy.
        if (_loadedFromLegacyPath) DeleteLegacyFile();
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
        else if (composerMap.TryGetValue(composerName, out var existing) && SamePosition(existing, entry))
        {
            // Closing a window that wasn't moved: nothing to write.
            return;
        }
        composerMap[composerName] = entry;

        SaveToDisk();
    }

    private static bool SamePosition(DialogPositionEntry a, DialogPositionEntry b) =>
        string.Equals(a.Alignment, b.Alignment, StringComparison.Ordinal) &&
        Math.Abs(a.FixedX - b.FixedX) < 0.01 &&
        Math.Abs(a.FixedY - b.FixedY) < 0.01 &&
        Math.Abs(a.FixedOffsetX - b.FixedOffsetX) < 0.01 &&
        Math.Abs(a.FixedOffsetY - b.FixedOffsetY) < 0.01;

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
        PersistedFile? file = TryLoad(FileName);

        // Folder migration: nothing at the new path yet, but a pre-folder
        // flat file may exist. Load it and flag so the ctor relocates it.
        if (file == null)
        {
            file = TryLoad(LegacyFileName);
            if (file != null) _loadedFromLegacyPath = true;
        }

        if (file == null)
        {
            return new PersistedFile { Version = CurrentVersion, Dialogs = new() };
        }

        // Forward-compatible: unknown version is read as-is. The ctor
        // handles data-version migration; here we only normalize nulls.
        file.Dialogs ??= new Dictionary<string, Dictionary<string, DialogPositionEntry>>();
        return file;
    }

    private PersistedFile? TryLoad(string path)
    {
        try
        {
            return _capi.LoadModConfig<PersistedFile>(path);
        }
        catch (Exception ex)
        {
            // Corrupt file: log and treat as absent rather than crash. The
            // next successful save overwrites the broken JSON.
            PatchLogger.Warn($"DialogPositionStore: load failed for {path}, ignoring", ex);
            return null;
        }
    }

    /// <summary>
    /// Delete the pre-folder flat <c>ModConfig/hudshelfessentials-dialogs.json</c>
    /// after its contents have been relocated into the subfolder, so the
    /// ModConfig root doesn't keep a stale duplicate. Best-effort: any
    /// failure (file locked, already gone) is logged and ignored.
    /// </summary>
    private static void DeleteLegacyFile()
    {
        try
        {
            var path = System.IO.Path.Combine(
                Vintagestory.API.Config.GamePaths.ModConfig, LegacyFileName);
            if (System.IO.File.Exists(path))
            {
                System.IO.File.Delete(path);
                PatchLogger.Info($"DialogPositionStore: relocated into hudshelfessentials/ and removed legacy {LegacyFileName}.");
            }
        }
        catch (Exception ex)
        {
            PatchLogger.Warn("DialogPositionStore: could not delete legacy dialog file (non-fatal)", ex);
        }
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
