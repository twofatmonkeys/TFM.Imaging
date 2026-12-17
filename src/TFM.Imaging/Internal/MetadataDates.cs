namespace TFM.Imaging.Internal;

/// <summary>
/// Builds the dates metadata records, from parts that come out of untrusted files: a clock time
/// and an offset from UTC that each parsed, but that together need not make a date
/// <see cref="DateTimeOffset"/> can hold.
/// </summary>
internal static class MetadataDates
{
    private static readonly TimeSpan MaxOffset = TimeSpan.FromHours(14);

    /// <summary>
    /// The clock time at the offset, or <see langword="null"/> when the offset is beyond the 14
    /// hours a time zone can be, or the instant would fall outside the calendar.
    /// </summary>
    public static DateTimeOffset? Create(DateTime local, TimeSpan offset)
    {
        if (offset < -MaxOffset || offset > MaxOffset)
            return null;

        long utcTicks = local.Ticks - offset.Ticks;
        if (utcTicks < DateTime.MinValue.Ticks || utcTicks > DateTime.MaxValue.Ticks)
            return null;

        return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), offset);
    }
}
