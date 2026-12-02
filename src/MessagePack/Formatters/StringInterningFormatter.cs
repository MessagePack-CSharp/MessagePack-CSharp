namespace MessagePack.Formatters;

// MsgPack104 steers formatters to the resolver-configured string formatter; this IS that customization.
#pragma warning disable MsgPack104

/// <summary>
/// Reads strings through an intern pool so that repeated payload strings share one instance.
/// Created by <see cref="StringInterningFormatterFactory"/>, which owns the pool: the pool holds strong references
/// and grows for every distinct string it ever sees, so use it where the value space is known to be small
/// (column names, enum-like tags), or clear it through the factory.
/// </summary>
public sealed partial class StringInterningFormatter<TWriteBuffer, TReadBuffer> : IMessagePackFormatter<TWriteBuffer, TReadBuffer, string?>
{
    readonly StringInternPool pool;

    internal StringInterningFormatter(StringInternPool pool)
    {
        this.pool = pool;
    }

    public void Initialize(MessagePackFormatterResolver resolver)
    {
    }

    public void Serialize(ref TWriteBuffer buffer, ref SerializeState state, string? value)
    {
        buffer.WriteString(value);
    }

    public void Deserialize(ref TReadBuffer buffer, ref DeserializeState state, ref string? value)
    {
        if (buffer.TryReadNil())
        {
            value = null;
            return;
        }

        var byteCount = buffer.ReadStringHeader();
        if (byteCount == 0)
        {
            value = string.Empty; // already the canonical instance
            return;
        }
        if (!buffer.TryGetSpan(byteCount, out var utf8Value))
        {
            throw new MessagePackSerializationException("Truncated MessagePack data reading string.");
        }

        // The pool is keyed by the UTF-8 bytes themselves, so a hit decodes nothing; a miss decodes once and keeps
        // its own copy of the bytes, so the (possibly stitched) span may die at the Advance.
        value = pool.Intern(utf8Value.Slice(0, byteCount));
        buffer.Advance(byteCount);
    }
}
