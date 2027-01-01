using System;
using System.Collections.Generic;
using System.Linq;

namespace SwissTechKnife.Core
{
    /// <summary>Pure rules for updates that install on their own, and for what the user is told about them afterwards.</summary>
    public static class AutoUpdate
    {
        /// <summary>The module's own switch; until the user flips it, the SwissTechKnife setting.</summary>
        public static bool IsOn(InstalledModule module, bool hostSetting) => module?.AutoUpdate ?? hostSetting;

        /// <summary>A disabled module waits for the user, and so does a version that already failed to start on this PC.</summary>
        public static bool Allows(InstalledModule module, string offeredVersion, bool hostSetting) =>
            module != null && module.Enabled && IsOn(module, hostSetting)
            && VersionText.IsNewer(offeredVersion, module.Version)
            && (module.FailedVersion == null || VersionText.IsNewer(offeredVersion, module.FailedVersion));

        /// <summary>The version the user last knew about: several automatic updates in a row count as one.</summary>
        public static string UpdatedFrom(string unseenFrom, string replacedVersion, bool automatic) =>
            unseenFrom ?? (automatic ? replacedVersion : null);

        /// <summary>An automatic update the user has not looked at yet.</summary>
        public static bool IsUnseen(string updatedFrom, string version) => updatedFrom != null && VersionText.IsNewer(version, updatedFrom);

        /// <summary>Notes of every version after <paramref name="from"/> up to <paramref name="to"/>, newest first.</summary>
        public static IReadOnlyList<ReleaseNote> NotesBetween(IEnumerable<ReleaseNote> notes, string from, string to)
        {
            Version after = VersionText.ParseOrZero(from);
            Version last = VersionText.ParseOrZero(to);
            return (notes ?? new ReleaseNote[0])
                .Where(n => n != null && VersionText.TryParse(n.Version, out Version v) && v > after && v <= last)
                .OrderByDescending(n => VersionText.ParseOrZero(n.Version))
                .ToList();
        }
    }
}
