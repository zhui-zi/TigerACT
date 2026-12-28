using System;

namespace RainbowMage.OverlayPlugin
{
    /// <summary>
    /// The local character's real name, from the host application. ACT's own name for the
    /// player is "YOU", which says nothing to an overlay waiting for ChangePrimaryPlayer; when
    /// the parser's combatant list is still empty at startup, this is the only source.
    /// </summary>
    public static class OverlayPrimaryPlayer
    {
        /// <summary>Returns the character's name, or null or empty when nobody is logged in.</summary>
        public static Func<string>? NameProvider { get; set; }

        public static string? Name
        {
            get
            {
                try
                {
                    return NameProvider?.Invoke();
                }
                catch (Exception)
                {
                    // Startup must not fail over a name; the event is sent on the next log line.
                    return null;
                }
            }
        }
    }
}
