using System;

namespace RainbowMage.OverlayPlugin
{
    /// <summary>
    /// The zone name overlays are shown. ACT builds for a localized client report zone names in
    /// that client's language and overlays written for them print the name as it arrives, while
    /// this parser always reports the English name. The host application supplies the
    /// translation; without one the parser's name passes through.
    /// </summary>
    public static class OverlayZoneNames
    {
        /// <summary>Maps a parser zone name to the name to show. Null leaves names alone.</summary>
        public static Func<string, string>? Localizer { get; set; }

        public static string ForOverlay(string zoneName)
        {
            var localizer = Localizer;
            if (localizer == null || string.IsNullOrWhiteSpace(zoneName))
            {
                return zoneName;
            }

            try
            {
                var localized = localizer(zoneName);
                return string.IsNullOrWhiteSpace(localized) ? zoneName : localized;
            }
            catch (Exception)
            {
                // Combat data is rebuilt every second; a failing lookup must not cost overlays
                // the whole update, so the parser's name is shown instead.
                return zoneName;
            }
        }
    }
}
