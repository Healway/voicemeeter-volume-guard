namespace VoicemeeterVolumeGuard.Core.Audio;

public static class VolumeCurve
{
    public static double PercentToGainDb(
        int volumePercent,
        double gainMinDb,
        double gainMaxDb,
        bool limitToZeroDb,
        bool linearScale)
    {
        var pct = Math.Clamp(volumePercent, 0, 100);
        var minDb = Math.Clamp(gainMinDb, -80.0, 12.0);
        var rawMax = Math.Clamp(gainMaxDb, -80.0, 12.0);
        if (rawMax < minDb)
        {
            (minDb, rawMax) = (rawMax, minDb);
        }

        var maxDb = limitToZeroDb ? Math.Min(rawMax, 0.0) : rawMax;
        if (maxDb < minDb)
        {
            minDb = maxDb;
        }

        if (pct == 0) return minDb;
        if (pct == 100) return maxDb;

        var normalized = pct / 100.0;
        if (linearScale)
        {
            return Math.Round(minDb + (maxDb - minDb) * normalized, 2);
        }

        // Logarithmic loudness curve matching perceived volume scaling.
        const double exponent = 2.0;
        var curved = 1.0 - Math.Pow(1.0 - normalized, exponent);
        var db = minDb + (maxDb - minDb) * curved;
        return Math.Round(Math.Clamp(db, minDb, maxDb), 2);
    }
}
