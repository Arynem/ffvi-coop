using System;
using System.IO;
using HarmonyLib;
using Last.Management;

namespace FfviCoop;

/// Co-op keeps its own saves, so solo saves are never touched. Only the host really saves; each
/// guest gets a throwaway copy because the game also keeps its settings there.
[HarmonyPatch(typeof(SaveSlotManager), nameof(SaveSlotManager.GetSavePath))]
static class Saves {
    static string from, to;
    /// Where the host keeps what belongs to each guest.
    internal static string Players => Path.Combine(Path.GetDirectoryName((to ?? throw new IOException("no co-op saves")).TrimEnd('/', '\\')), "players");


    static void Postfix(ref string __result) {
        if (!Plugin.Cfg.Host && !Plugin.Cfg.Guest || string.IsNullOrEmpty(__result)) return;
        if (from != __result) {
            from = __result;
            to = null;
            try { to = Folder(from); }
            catch (Exception e) { Plugin.Out.LogError("could not set up co-op saves, so co-op will not start: " + e); Coop.Blocked = "could not create co-op saves"; }
        }
        if (to != null) __result = to;
    }

    static string Folder(string solo) {
        bool slash = solo.EndsWith('/') || solo.EndsWith('\\');
        // Solo saves are in <game>/Steam/<account>/, which Steam Cloud uploads; <game>/coop/ is left alone.
        var game = Path.GetDirectoryName(Path.GetDirectoryName(solo.TrimEnd('/', '\\')));
        var dir = Path.Combine(game ?? throw new IOException("unexpected save folder " + solo), "coop");
        var hosted = Path.Combine(dir, "host");
        var source = Plugin.Cfg.Guest && Directory.Exists(hosted) ? hosted : solo;
        dir = Plugin.Cfg.Guest ? Path.Combine(dir, "guest" + Plugin.Cfg.Player) : hosted;
        if (Plugin.Cfg.Guest && Directory.Exists(dir)) Directory.Delete(dir, true);
        if (!Directory.Exists(dir)) {
            // Copy to a temporary name first so an interrupted copy isn't mistaken for a finished one.
            var tmp = dir + ".tmp";
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            foreach (var f in Directory.GetFiles(source)) File.Copy(f, Path.Combine(tmp, Path.GetFileName(f)));
            Directory.Move(tmp, dir);
            Plugin.Out.LogInfo($"copied {source} to {dir}");
        }
        return slash ? dir + solo[^1] : dir;
    }
}
