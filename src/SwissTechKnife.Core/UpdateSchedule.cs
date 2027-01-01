using System;
using System.Globalization;

namespace SwissTechKnife.Core
{
    /// <summary>When the catalog should be checked again for updates, from the user's frequency setting.</summary>
    public static class UpdateSchedule
    {
        /// <summary>The default: as soon as the update service announces it, or every 2 minutes while it can't be reached.</summary>
        public const string Frequent = "frequent";
        public const string Daily = "daily";
        public const string Weekly = "weekly";
        public const string Monthly = "monthly";
        public const string Never = "never";

        /// <summary>The shortest interval: also how often a running app looks at the schedule.</summary>
        public static readonly TimeSpan FrequentInterval = TimeSpan.FromMinutes(2);

        /// <summary>Replaces <see cref="FrequentInterval"/> while updates are announced: only a safety net.</summary>
        public static readonly TimeSpan ListeningInterval = TimeSpan.FromHours(1);

        public static string Normalize(string frequency)
        {
            switch (frequency)
            {
                case Daily:
                case Weekly:
                case Monthly:
                case Never:
                    return frequency;
                default:
                    return Frequent;
            }
        }

        /// <summary>Null for "never".</summary>
        public static TimeSpan? Interval(string frequency)
        {
            switch (Normalize(frequency))
            {
                case Daily: return TimeSpan.FromDays(1);
                case Weekly: return TimeSpan.FromDays(7);
                case Monthly: return TimeSpan.FromDays(30);
                case Never: return null;
                default: return FrequentInterval;
            }
        }

        public static DateTime? ParseUtc(string text) =>
            DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime value) ? value : (DateTime?)null;

        public static string FormatUtc(DateTime utc) => utc.ToString("o", CultureInfo.InvariantCulture);

        /// <summary>True when an automatic check should run now.</summary>
        /// <param name="listening">Updates are being announced (<see cref="UpdateListener.IsConnected"/>).</param>
        public static bool IsDue(string frequency, string lastCheckUtc, DateTime nowUtc, bool listening = false)
        {
            TimeSpan? interval = Interval(frequency);
            if (interval == null)
            {
                return false;
            }
            if (listening && Normalize(frequency) == Frequent)
            {
                interval = ListeningInterval;
            }
            DateTime? last = ParseUtc(lastCheckUtc);
            return last == null || nowUtc - last.Value >= interval.Value || last.Value > nowUtc.AddMinutes(5);
        }
    }
}
