namespace LogHarbor.Core.Events.Otlp;

/// <summary>
/// Caps what one request may multiply. OTLP sends a resource once for many records, but every
/// stored row carries its own copy, so a 5 MB request could otherwise grow to hundreds of
/// gigabytes while each record stays under MaxEventBytes.
/// </summary>
internal sealed class ResourceCopyBudget
{
    public const long MaxSize = 64L * 1024 * 1024;

    // An empty record is two bytes on the wire but still a row with its timestamps and index
    // entries. Charging each one this much caps a request at 262,144 rows.
    public const int RowOverhead = 256;

    private long _remaining = MaxSize;

    public bool TrySpend(long size)
    {
        if (size > _remaining)
        {
            return false;
        }
        _remaining -= size;
        return true;
    }
}
