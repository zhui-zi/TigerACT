namespace TigerACT.Parser;

internal sealed class DutyWipeTracker
{
    private int directorWipe;

    internal void ObserveDirector(DateTimeOffset time, string raw, string formatted, bool import)
    {
        if (!import && raw.StartsWith("33|", StringComparison.Ordinal) &&
            raw.Split('|', 5) is [_, _, _, "40000005" or "40000010" or "40000006", ..])
            Interlocked.Exchange(ref directorWipe, 1);
    }
    private bool wipePending;
    private bool wasPartyWiped;

    public bool Observe(bool trackDutyAttempt, bool inCombat, bool partyWiped)
    {
        if (!trackDutyAttempt)
        {
            Reset();
            return false;
        }

        if (Interlocked.Exchange(ref directorWipe, 0) != 0) wipePending = true;
        if (partyWiped && !wasPartyWiped)
        {
            wipePending = true;
        }
        wasPartyWiped = partyWiped;

        if (inCombat || !wipePending)
        {
            return false;
        }

        wipePending = false;
        return true;
    }

    public void Reset(bool partyWiped = false)
    {
        Interlocked.Exchange(ref directorWipe, 0);
        wipePending = false;
        wasPartyWiped = partyWiped;
    }
}
