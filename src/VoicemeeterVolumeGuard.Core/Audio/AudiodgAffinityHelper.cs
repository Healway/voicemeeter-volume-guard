using System.Numerics;

namespace VoicemeeterVolumeGuard.Core.Audio;

public static class AudiodgAffinityHelper
{
    public static nint CalculateSingleCoreMask(int requestedCoreIndex, int processorCount)
    {
        var count = Math.Clamp(processorCount, 1, 64);
        var core = Math.Clamp(requestedCoreIndex, 0, count - 1);
        return (nint)(1L << core);
    }

    public static nint CalculateAllCoresMask(int processorCount)
    {
        var count = Math.Clamp(processorCount, 1, 64);
        return count >= 64 ? unchecked((nint)(-1L)) : (nint)((1L << count) - 1L);
    }

    public static int CoreIndexFromLegacyMask(long affinityMask, int defaultCoreIndex = 2)
    {
        if (affinityMask == 0)
        {
            return Math.Clamp(defaultCoreIndex, 0, 63);
        }

        return Math.Clamp(BitOperations.TrailingZeroCount((ulong)affinityMask), 0, 63);
    }
}
