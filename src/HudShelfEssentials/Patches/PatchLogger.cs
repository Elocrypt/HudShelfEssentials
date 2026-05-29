using System;
using Vintagestory.API.Common;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Centralized "patch failed" logging. Every patch wraps its work in a
/// try/catch that funnels here so a vanilla-side refactor never crashes
/// the client — we just lose the integration for that one element.
/// </summary>
internal static class PatchLogger
{
    private static ILogger? _logger;

    public static void Init(ILogger logger) => _logger = logger;

    public static void Warn(string patchName, Exception ex)
    {
        _logger?.Warning(
            "[HudShelfEssentials] Patch '{0}' failed: {1}. " +
            "This element will fall back to vanilla behavior. " +
            "If you just updated Vintage Story, please report this on the issue tracker.",
            patchName, ex.Message);

        // Full stack at debug level only — most users don't need to see it.
        _logger?.Debug("[HudShelfEssentials] Patch '{0}' stack:\n{1}", patchName, ex);
    }

    public static void Info(string message) =>
        _logger?.Notification("[HudShelfEssentials] {0}", message);

    /// <summary>
    /// Dev-time diagnostics. Routed to the debug log so they're available
    /// for troubleshooting without spamming the notification log at release.
    /// </summary>
    public static void Debug(string message) =>
        _logger?.Debug("[HudShelfEssentials] {0}", message);
}
