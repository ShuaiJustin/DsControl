using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DsControl.Core.Scheduling;

public static class OccurrenceKey
{
    public static string Create(
        Guid scheduleId,
        long revision,
        DateOnly effectiveLocalDate,
        DesiredDoorState state,
        int segmentBeginSeconds)
    {
        return Create(scheduleId, revision, effectiveLocalDate, state, segmentBeginSeconds, 0);
    }

    /// <summary>
    /// occurrenceIndex separates repeats of the same local-time label. During a fall-back
    /// transition the wall clock shows e.g. 01:00 twice; without the index the second pass
    /// of a segment would deduplicate against the completed first pass and the door would
    /// stay in the segment-end state while the schedule expects the segment-begin state.
    /// Non-repeated times always use index 0, so existing keys are unchanged.
    /// </summary>
    public static string Create(
        Guid scheduleId,
        long revision,
        DateOnly effectiveLocalDate,
        DesiredDoorState state,
        int segmentBeginSeconds,
        int occurrenceIndex)
    {
        if (scheduleId == Guid.Empty)
        {
            throw new ArgumentException("Schedule id is required.", nameof(scheduleId));
        }

        if (revision < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(revision));
        }

        if (segmentBeginSeconds is < 0 or > 86_400)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentBeginSeconds));
        }

        if (occurrenceIndex is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(occurrenceIndex));
        }

        var value = string.Create(
            CultureInfo.InvariantCulture,
            $"{scheduleId:N}|{revision}|{effectiveLocalDate:yyyy-MM-dd}|{state}|{segmentBeginSeconds}");
        if (occurrenceIndex == 1)
        {
            value += "|1";
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
